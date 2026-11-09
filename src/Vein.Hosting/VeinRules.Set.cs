using System.Collections;
using System.Collections.Concurrent;
using System.Text.Json;
using Vein.Compiler.Diagnostics;

namespace Vein.Hosting;

/// One combination of kits, loaded once and kept warm. Its program is generated — `bundle Ask by rules { need … }`,
/// nothing but the kits' `need` lines — and each LANE is a booted world of it plus a checkpoint of that boot. A
/// request takes a lane and restores the checkpoint, so it starts from a fresh world without compiling again.
///
/// Lanes run on the interpreter: compiled code cannot checkpoint yet (VeinGame.Checkpoint returns null there).
internal sealed class RulesSet
{
    private readonly ConcurrentBag<RulesLane> _idle = new();
    private readonly SemaphoreSlim _gate;
    private readonly Dictionary<string, VeinDeclaration> _shapes;
    private readonly HashSet<string> _public;
    private readonly HashSet<string> _running;
    private readonly Dictionary<string, VeinDeclaration> _events;
    private readonly HashSet<string> _publicEvents;

    public RulesSet(string name, IReadOnlyList<string> bundles, IReadOnlyList<string> roots, string work, int lanes)
    {
        Name = name;
        string dir = Path.Combine(work, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".veinproj"), JsonSerializer.Serialize(new { Bundles = roots }));
        Program = Path.Combine(dir, "ask.vein");
        File.WriteAllText(Program, "// Written by the rules runner (VeinRules): the kits a request asked for, and nothing else.\nbundle Ask by rules {\n"
            + string.Concat(bundles.Select(b => $"    need \"{b}\"\n")) + "}\n");

        _gate = new SemaphoreSlim(lanes, lanes);
        var first = RulesLane.Open(Program);
        _idle.Add(first);
        Bundles = bundles;
        Roles = first.Game.Roles;
        Settings = first.Game.Settings;
        // In scope first (owners, defaults), then what the running program has besides: the kits' private shapes,
        // which come back in `full` things and must be taken back (NOTES W7), but never in `changes` (W10).
        var inScope = VeinGame.ShapesOf(Program);
        _public = inScope.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        _running = first.Game.RunningShapes.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        _shapes = Index(inScope.Concat(first.Game.RunningShapes));
        _publicEvents = VeinGame.EventsOf(Program).Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        _events = Index(VeinGame.EventsOf(Program).Concat(first.Game.RunningEvents));
    }

    public string Name { get; }
    public string Program { get; }
    public IReadOnlyList<string> Bundles { get; }
    public IReadOnlyList<VeinRole> Roles { get; }
    public IReadOnlyList<VeinGame.Setting> Settings { get; }
    public IEnumerable<VeinDeclaration> Events => _events.Values;

    // Shapes and events unify by their bare name (RULES 15b): the first declaration of a name stands for all.
    private static Dictionary<string, VeinDeclaration> Index(IEnumerable<VeinDeclaration> all)
    {
        var index = new Dictionary<string, VeinDeclaration>(StringComparer.Ordinal);
        foreach (var d in all) index.TryAdd(d.Name, d);
        return index;
    }

    public AskAnswer Ask(AskRequest request)
    {
        _gate.Wait();
        var lane = _idle.TryTake(out var idle) ? idle : RulesLane.Open(Program);
        try
        {
            return new Asking(this, lane, request).Run();
        }
        finally
        {
            lane.Heard = null;
            _idle.Add(lane);
            _gate.Release();
        }
    }

    // ---- one request ------------------------------------------------------------------------------------------

    private sealed class Asking(RulesSet set, RulesLane lane, AskRequest request)
    {
        private readonly VeinGame _game = lane.Game;
        private readonly Dictionary<string, long> _ids = new(StringComparer.Ordinal);    // game id → identity
        private readonly Dictionary<long, string> _names = new();                       // identity → game id

        public AskAnswer Run()
        {
            if (!_game.Restore(lane.Boot)) throw new InvalidOperationException("the world could not be restored");
            _game.Reseed(request.Seed);
            foreach (var (key, value) in request.Settings) Tune(key, value);

            // Two passes: every thing exists before any field names another.
            foreach (var thing in request.Things) Make(thing);
            foreach (var thing in request.Things) Fill(thing);
            var before = _game.Entities.ToDictionary(e => e.Id);

            lane.Heard = new();
            for (int i = 0; i < request.Warm; i++) _game.Step(request.Step);
            foreach (var ask in request.Asks) Raise(ask);
            for (int i = 0; i < request.Ticks; i++) _game.Step(request.Step);
            var after = _game.Entities.ToDictionary(e => e.Id);

            // What the rules made gets `new:1`, `new:2` … — never an id this request already uses, so a game that
            // keeps a made thing under its `new:` id and sends it back is never confused with the next one made.
            var made = after.Keys.Where(id => !before.ContainsKey(id) && !lane.BootIds.Contains(id)).OrderBy(id => id).ToList();
            int n = 0;
            foreach (long id in made)
            {
                string name;
                do name = "new:" + ++n; while (_ids.ContainsKey(name));
                _names[id] = name;
            }

            var changes = new List<Dictionary<string, object?>>();
            foreach (var thing in request.Things)
            {
                long id = _ids[thing.Id];
                if (!after.TryGetValue(id, out var now)) { changes.Add(Op("destroy", thing.Id)); continue; }
                Compare(thing.Id, before[id], now, changes);
            }
            // What the rules made. A kit's own boot-time identities (styles, moves) are not the game's to hear of, nor
            // a thing made only of a kit's private shapes (fight.Moves' contacts and cooldowns): its bookkeeping.
            foreach (long id in made)
            {
                var shapes = ShapesOut(after[id], publicOnly: true);
                if (shapes.Count == 0) continue;
                var spawn = Op("spawn", NameOf(id)!);
                spawn["shapes"] = shapes;
                spawn["marks"] = after[id].Marks.OrderBy(m => m, StringComparer.Ordinal).ToList();
                changes.Add(spawn);
            }

            var events = new List<Heard>();
            var refused = new List<Heard>();
            foreach (var (name, fields) in lane.Heard)
            {
                // What the RULES sent: not the asks this request raised, nor the clock's ticks (both from the runtime).
                if (FromRuntime(fields)) continue;
                string bare = Bare(name);
                // A kit's private event is its own step between hears, as a private shape is its bookkeeping (W10).
                if (!set._publicEvents.Contains(bare)) continue;
                set._events.TryGetValue(bare, out var decl);
                // The event's declared fields only; the runtime's own (`from`, `trail`, `cause`…) stay home.
                var declared = decl?.Fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                var heard = new Heard(bare, new SortedDictionary<string, object?>(
                    fields.Where(f => declared is null || declared.Contains(f.Key))
                          .ToDictionary(f => f.Key, f => Out(decl?.Field(f.Key)?.Type, f.Value)), StringComparer.Ordinal));
                if (bare == "Refused") refused.Add(heard);
                else if (request.Hear.Count == 0 || request.Hear.Contains(bare)) events.Add(heard);
            }

            // `full`: every thing as it now stands — the request's still alive, the ones made, and every kit identity
            // that is no longer as it booted (the calendar's hour) — for a game that keeps no rules of its own and
            // sends this back next time. Without the calendar, every call would start at the same hour.
            List<ThingOut>? things = null;
            if (request.Full)
            {
                var sent = request.Things.Select(t => _ids[t.Id]).ToList();
                var moved = lane.BootIds.Where(id => !sent.Contains(id) && after.TryGetValue(id, out var now) && !SameEntity(lane.BootState[id], now)).OrderBy(id => id);
                things = sent.Concat(made).Concat(moved).Where(after.ContainsKey)
                    .Select(id => new ThingOut(NameOf(id)!, ShapesOut(after[id]), after[id].Marks.OrderBy(m => m, StringComparer.Ordinal).ToList()))
                    .ToList();
            }
            return new AskAnswer(changes, events, refused) { Things = things };
        }

        // ---- building the posted world -------------------------------------------------------------------------

        private void Make(ThingIn thing)
        {
            if (thing.Id.Length == 0) throw new RulesError("every thing needs an id");
            if (_ids.ContainsKey(thing.Id)) throw new RulesError($"thing id '{thing.Id}' is used twice");
            long id;
            // A kit's own identity, as a `full` answer gave it (the calendar): it already exists; this updates it.
            if (thing.Id.StartsWith("kit:", StringComparison.Ordinal))
            {
                if (!long.TryParse(thing.Id[4..], out id) || !lane.BootIds.Contains(id) || thing.Role is not null)
                    throw new RulesError($"'{thing.Id}' is no kit identity (send it back as an answer gave it)");
                _ids[thing.Id] = id;
                _names[id] = thing.Id;
                return;
            }
            if (thing.Role is { } name)
            {
                var role = RoleOf(name);
                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (field, value) in thing.Fields)
                {
                    var f = FieldsOf(role).FirstOrDefault(x => x.Name == field)
                        ?? throw new RulesError($"role '{name}' has no field '{field}'", new { fields = FieldsOf(role).Select(x => x.Name) });
                    if (f.Type != "Entity") values[field] = In(f.Type, value, $"{thing.Id}.{field}");
                }
                if (thing.At is { Length: >= 2 } at)
                {
                    values["x"] = at[0];
                    values["y"] = at[1];
                    values["z"] = at.Length > 2 ? at[2] : 0.0;
                }
                id = _game.Bring(role.Name, values);
                if (id < 0) throw new RulesError($"role '{name}' could not be brought");
            }
            else id = _game.Spawn();
            _ids[thing.Id] = id;
            _names[id] = thing.Id;
        }

        private void Fill(ThingIn thing)
        {
            long id = _ids[thing.Id];
            if (thing.Role is { } name)
            {
                var role = RoleOf(name);
                foreach (var (field, value) in thing.Fields)
                    if (FieldsOf(role).First(x => x.Name == field) is { Type: "Entity" } f)
                        _game.Set(id, f.Shape, field, EntityIn(value, $"{thing.Id}.{field}"));
            }
            foreach (var (shape, fields) in thing.Shapes)
            {
                var decl = set._shapes.GetValueOrDefault(shape) ?? throw new RulesError($"no shape '{shape}' in these kits");
                // In scope is not enough: a running world has only the shapes some rule uses (VeinWagon NOTES W11).
                if (!set._running.Contains(shape))
                    throw new RulesError($"no rule of these kits uses '{shape}', so the world they run has none to give '{thing.Id}'");
                if (fields.Count == 0 && !_game.Attach(id, shape)) throw new RulesError($"'{shape}' could not be attached to '{thing.Id}'");
                foreach (var (field, value) in fields)
                {
                    var f = decl.Field(field) ?? throw new RulesError($"shape '{shape}' has no field '{field}'", new { fields = decl.Fields.Select(x => x.Name) });
                    if (!_game.Set(id, shape, field, In(f.Type, value, $"{thing.Id}.{shape}.{field}")))
                        throw new RulesError($"'{thing.Id}.{shape}.{field}' could not be set");
                }
            }
            foreach (string mark in thing.Marks)
                if (!_game.Mark(id, mark.TrimStart('#'))) throw new RulesError($"no mark '{mark}' in these kits");
            // A kit identity carries exactly the marks sent back: the calendar's #Night replaces its boot-time #Day.
            if (thing.Id.StartsWith("kit:", StringComparison.Ordinal))
                foreach (string mark in _game.EntityOf(id)!.Marks.Except(thing.Marks.Select(m => m.TrimStart('#'))).ToList())
                    _game.Unmark(id, mark);
        }

        private VeinRole RoleOf(string name) =>
            set.Roles.FirstOrDefault(r => r.Label == name) ?? set.Roles.FirstOrDefault(r => r.Name == name)
            ?? throw new RulesError($"no role '{name}' in these kits", new { roles = set.Roles.Select(r => r.Name) });

        // A variant's own list leaves out what it fixes; the types are its base's.
        private IReadOnlyList<VeinRoleField> FieldsOf(VeinRole role) =>
            role.Base is { } b && set.Roles.FirstOrDefault(r => r.Name == b) is { } root ? root.Fields : role.Fields;

        private void Tune(string key, JsonElement value)
        {
            string k = key.Replace(':', '.');
            var s = set.Settings.FirstOrDefault(x => x.Key == k)
                ?? throw new RulesError($"no setting '{key}' in these kits", new { settings = set.Settings.Select(x => x.Key) });
            object? v = value.ValueKind switch
            {
                JsonValueKind.Number => value.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => value.GetString(),
                _ => null,
            };
            if (!_game.Tune(s.Key, v)) throw new RulesError($"setting '{key}' takes a {s.Type}");
        }

        private void Raise(AskIn ask)
        {
            string name = Bare(ask.Event);
            if (name is "ActionPressed" or "ActionReleased")
            {
                string action = ask.Fields.TryGetValue("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()!
                    : throw new RulesError($"{name} needs an \"action\"");
                int player = ask.Fields.TryGetValue("player", out var p) && p.TryGetInt32(out int pl) ? pl : 0;
                if (name == "ActionPressed")
                    _game.ActionPressed(action, ask.Fields.TryGetValue("strength", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : 1, player);
                else _game.ActionReleased(action, player);
                return;
            }
            var decl = set._events.GetValueOrDefault(name) ?? throw new RulesError($"no event '{ask.Event}' in these kits");
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (field, value) in ask.Fields)
            {
                var f = decl.Field(field) ?? throw new RulesError($"event '{name}' has no field '{field}'", new { fields = decl.Fields.Select(x => x.Name) });
                fields[field] = In(f.Type, value, $"@{name}.{field}");
            }
            if (!_game.Emit(name, fields)) throw new RulesError($"the kits do not take '@{name}'");
        }

        // ---- values in and out ---------------------------------------------------------------------------------

        private object? In(string type, JsonElement v, string where)
        {
            try
            {
                return type switch
                {
                    "Entity" => EntityIn(v, where),
                    "int" => v.TryGetInt64(out long l) ? l : throw new RulesError($"'{where}' takes a whole number"),
                    "float" or "percent" => v.GetDouble(),
                    "bool" => v.GetBoolean(),
                    "string" => v.GetString(),
                    _ => throw new RulesError($"'{where}' is a {type}, which the API does not carry yet"),
                };
            }
            catch (InvalidOperationException)
            {
                throw new RulesError($"'{where}' takes a {type}");
            }
        }

        // A field that names a thing holds its id: one of the request's things, or `kit:<n>` for a kit's own.
        private long EntityIn(JsonElement v, string where)
        {
            if (v.ValueKind is JsonValueKind.Null || (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long zero) && zero == 0)) return 0;
            if (v.ValueKind != JsonValueKind.String) throw new RulesError($"'{where}' names a thing: give its id");
            string s = v.GetString()!;
            if (_ids.TryGetValue(s, out long id)) return id;
            if (s.StartsWith("kit:", StringComparison.Ordinal) && long.TryParse(s[4..], out long k) && lane.BootIds.Contains(k)) return k;
            throw new RulesError($"'{where}' names '{s}', which is no thing of this request");
        }

        private string? NameOf(long id) =>
            id == 0 ? null : _names.TryGetValue(id, out var n) ? n : lane.BootIds.Contains(id) ? "kit:" + id : "new:" + id;

        private object? Out(string? type, object? value) =>
            type == "Entity" && value is long l ? NameOf(l) : value;

        private object? FieldOut(string shape, string field, object? value) =>
            Out(set._shapes.GetValueOrDefault(shape)?.Field(field)?.Type, value);

        private SortedDictionary<string, SortedDictionary<string, object?>> ShapesOut(VeinEntity e, bool publicOnly = false) =>
            new(e.Shapes.Where(s => !publicOnly || set._public.Contains(s.Key))
                        .ToDictionary(s => s.Key, s => FieldsOut(s.Key, s.Value)), StringComparer.Ordinal);

        private SortedDictionary<string, object?> FieldsOut(string shape, IReadOnlyDictionary<string, object?> fields) =>
            new(fields.ToDictionary(f => f.Key, f => FieldOut(shape, f.Key, f.Value)), StringComparer.Ordinal);

        // ---- the diff -------------------------------------------------------------------------------------------

        private void Compare(string id, VeinEntity was, VeinEntity now, List<Dictionary<string, object?>> changes)
        {
            foreach (string shape in was.Shapes.Keys.Union(now.Shapes.Keys).Where(set._public.Contains).OrderBy(s => s, StringComparer.Ordinal))
            {
                bool had = was.Shapes.TryGetValue(shape, out var old), has = now.Shapes.TryGetValue(shape, out var cur);
                if (!had)
                {
                    var attach = Op("attach", id);
                    attach["shape"] = shape;
                    attach["fields"] = FieldsOut(shape, cur!);
                    changes.Add(attach);
                }
                else if (!has)
                {
                    var detach = Op("detach", id);
                    detach["shape"] = shape;
                    changes.Add(detach);
                }
                else
                    foreach (var (field, value) in cur!.OrderBy(f => f.Key, StringComparer.Ordinal))
                        if (!old!.TryGetValue(field, out var before) || !Same(before, value))
                        {
                            var change = Op("set", id);
                            change["shape"] = shape;
                            change["field"] = field;
                            change["value"] = FieldOut(shape, field, value);
                            changes.Add(change);
                        }
            }
            foreach (string mark in now.Marks.Except(was.Marks).OrderBy(m => m, StringComparer.Ordinal))
            {
                var change = Op("mark", id);
                change["mark"] = mark;
                changes.Add(change);
            }
            foreach (string mark in was.Marks.Except(now.Marks).OrderBy(m => m, StringComparer.Ordinal))
            {
                var change = Op("unmark", id);
                change["mark"] = mark;
                changes.Add(change);
            }
        }

        private static bool SameEntity(VeinEntity a, VeinEntity b) =>
            a.Marks.OrderBy(m => m, StringComparer.Ordinal).SequenceEqual(b.Marks.OrderBy(m => m, StringComparer.Ordinal))
            && a.Shapes.Count == b.Shapes.Count
            && a.Shapes.All(s => b.Shapes.TryGetValue(s.Key, out var other) && s.Value.Count == other.Count
                && s.Value.All(f => other.TryGetValue(f.Key, out var v) && Same(f.Value, v)));

        private static bool Same(object? a, object? b) => (a, b) switch
        {
            (IList x, IList y) => x.Count == y.Count && x.Cast<object?>().Zip(y.Cast<object?>()).All(p => Same(p.First, p.Second)),
            _ => Equals(a, b),
        };

        private static Dictionary<string, object?> Op(string op, string id) => new(StringComparer.Ordinal) { ["op"] = op, ["id"] = id };

        // An event's `from` says who raised it: a shard, or the runtime itself (the host's asks, the clock's ticks).
        private static bool FromRuntime(IReadOnlyDictionary<string, object?> fields) =>
            fields.TryGetValue("from", out var from) && from switch
            {
                IReadOnlyDictionary<string, object?> d => d.TryGetValue("kind", out var k) && k as string == "Runtime",
                IDictionary d => d.Contains("kind") && d["kind"] as string == "Runtime",
                _ => false,
            };

        // `farm.Fields.Soil.@Tilled`, `@Tilled` or `Tilled` → `Tilled`.
        private static string Bare(string name) => name[(name.LastIndexOf('.') + 1)..].TrimStart('@');
    }
}

/// A booted world of a kit set, and the checkpoint of its boot that every request restores.
internal sealed class RulesLane
{
    private RulesLane(VeinGame game) => Game = game;

    public VeinGame Game { get; }
    public VeinCheckpoint Boot { get; private set; } = null!;

    /// The identities the kits made while booting (a fight style's moves, the calendar): theirs, not the game's, and
    /// each as it booted.
    public HashSet<long> BootIds { get; private set; } = new();
    public Dictionary<long, VeinEntity> BootState { get; private set; } = new();

    /// The events the rules sent during the request being run; null between requests.
    public List<(string Name, IReadOnlyDictionary<string, object?> Fields)>? Heard;

    public static RulesLane Open(string program)
    {
        var game = VeinGame.Open(program, VeinRuntime.Interpreter);
        var lane = new RulesLane(game);
        game.Emitted += lane.OnEmitted;
        game.Start();
        if (!game.Running)
            throw new InvalidOperationException("the kits do not run: "
                + string.Join(" | ", game.Diagnostics.Where(d => d.Severity == Severity.Error)));
        lane.Boot = game.Checkpoint() ?? throw new InvalidOperationException("the kits' world cannot be checkpointed");
        lane.BootState = game.Entities.ToDictionary(e => e.Id);
        lane.BootIds = lane.BootState.Keys.ToHashSet();
        return lane;
    }

    // Read, don't keep: the payload is the runtime's.
    private void OnEmitted(string name, IReadOnlyDictionary<string, object?> fields) =>
        Heard?.Add((name, fields.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal)));
}
