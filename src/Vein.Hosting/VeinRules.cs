using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Vein.Compiler.Ir;
using Vein.Compiler.Project;

namespace Vein.Hosting;

/// The most a rules request may ask. The SERVICE chooses them (VeinWagon: its `vein.settings`, read in VeinScript)
/// and passes them with each ask; the runner only holds a request to them.
public sealed record RulesLimits(int MaxThings = 2000, int MaxAsks = 64, int MaxTicks = 100_000);

/// One answer of the rules runner: the HTTP status it means (200; 400 for a request it cannot run; 500 when the kits
/// themselves fail), the JSON body, and what a service meters — the kits asked for, the things sent, the frames run
/// (warm and ticks) and the milliseconds the rules took.
public sealed record RulesAnswer(int Status, string Body, string Kits, int Things, int Ticks, long Ms);

/// THE RULES RUNNER — kits answering a request from outside any game. A request is JSON: the things of a game's
/// world (each a kit's role, or raw shapes), what it wants to happen, how long to let it run. The answer is JSON
/// too: what changed, in the game's own ids, the events the rules sent, and what they refused, with why. One
/// request is one fresh world. Nothing is kept between requests but warm, checkpointed boots of each kit set.
///
/// It is what VeinWagon's API runs, and it lives HERE, not in VeinWagon: running worlds is a host's work (C#), and
/// the service around it — routes, keys, limits, usage — is a VeinScript program (`veinc serve`, stdlib
/// Vein.Rules). The JSON contract is VeinWagon's docs/API.md.
///
/// KITS are folders of bundles under the roots (`.veinproj` "Bundles" of the serving project): `kits/farm/…`. A
/// kit's bundles are RULE bundles or LOOK bundles, and a look bundle is one that needs Vein.Graphics, Vein.UI or
/// Vein.Audio (VeinGenesis docs/BOUNDARY.md). Only rule bundles ever run here: a look draws, and an answer has
/// nothing to draw on. A rule bundle that needs a look bundle is refused, loudly.
public sealed class VeinRules
{
    private static readonly Regex BundleHead = new(@"^\s*bundle\s+([A-Za-z_][A-Za-z0-9_]*)\s+by\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline);
    private static readonly Regex NeedLine = new(@"^\s*need\s+""([^""]+)""", RegexOptions.Multiline);

    /// What makes a bundle a look bundle: it needs one of these.
    public static readonly IReadOnlySet<string> LookNeeds = new HashSet<string>(StringComparer.Ordinal) { "Vein.Graphics", "Vein.UI", "Vein.Audio" };

    private static readonly JsonSerializerOptions ReadJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions WriteJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly int _lanes;
    private readonly string _work = Path.Combine(Path.GetTempPath(), "vein-rules", Guid.NewGuid().ToString("N")[..8]);
    private readonly ConcurrentDictionary<string, Lazy<RulesSet>> _sets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Kit, IReadOnlyList<string> Needs, bool Look)> _bundles = new(StringComparer.Ordinal);

    /// The kits under these roots; `lanes` warm worlds per kit set answer at once.
    public VeinRules(IEnumerable<string> roots, int lanes = 4)
    {
        _lanes = Math.Max(1, lanes);
        Roots = roots.Select(Path.GetFullPath).Distinct().ToList();
        var kits = new SortedDictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var looks = new SortedDictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (string root in Roots.Where(Directory.Exists))
            foreach (string dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
            {
                string kit = Path.GetFileName(dir);
                if (kits.ContainsKey(kit) || looks.ContainsKey(kit)) continue;   // the first root's kit of a name wins
                foreach (string file in Directory.EnumerateFiles(dir, "*.vein", SearchOption.AllDirectories))
                {
                    string text = File.ReadAllText(file);
                    var head = BundleHead.Match(text);
                    if (!head.Success) continue;
                    var needs = NeedLine.Matches(text).Select(m => m.Groups[1].Value).Distinct().ToList();
                    _bundles.TryAdd(head.Groups[2].Value + "." + head.Groups[1].Value, (kit, needs, needs.Any(LookNeeds.Contains)));
                }
                var mine = _bundles.Where(b => b.Value.Kit == kit).ToList();
                var rules = mine.Where(b => !b.Value.Look).Select(b => b.Key).OrderBy(b => b, StringComparer.Ordinal).ToList();
                if (rules.Count > 0) kits[kit] = rules;
                looks[kit] = mine.Where(b => b.Value.Look).Select(b => b.Key).OrderBy(b => b, StringComparer.Ordinal).ToList();
            }
        Kits = kits;
        Looks = looks;
    }

    /// The kits a project's own bundle folders hold (`.veinproj` "Bundles", relative to the project).
    public static VeinRules ForProject(string projectDir, int lanes = 4) =>
        new((VeinProject.Load(projectDir)?.Bundles ?? new List<string>()).Select(b => Path.Combine(projectDir, b)), lanes);

    public IReadOnlyList<string> Roots { get; }

    /// Kit → its RULE bundles: `farm` → farm.Animals, farm.Barn, farm.Fields … The only ones that run here.
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Kits { get; }

    /// Kit → its LOOK bundles (`fight` → fight.Camera, fight.Looks): listed for the game, never run here.
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Looks { get; }

    /// Run one request (VeinWagon's `POST /v1/ask` body). `also` are kits every set includes, first (`core`);
    /// `limits` the most it may ask. Never throws for a bad request: the answer's status says what happened.
    public RulesAnswer Ask(string request, IReadOnlyList<string>? also = null, RulesLimits? limits = null)
    {
        var clock = Stopwatch.StartNew();
        AskRequest? ask = null;
        try
        {
            ask = JsonSerializer.Deserialize<AskRequest>(request, ReadJson)
                ?? throw new RulesError("the request is empty: send the JSON of docs/API.md");
            var o = limits ?? new RulesLimits();
            if (ask.Things.Count > o.MaxThings) throw new RulesError($"at most {o.MaxThings} things per request");
            if (ask.Asks.Count > o.MaxAsks) throw new RulesError($"at most {o.MaxAsks} asks per request");
            if (ask.Ticks < 0 || ask.Warm < 0 || ask.Ticks + ask.Warm > o.MaxTicks) throw new RulesError($"warm and ticks are 0 or more, at most {o.MaxTicks} together");
            if (ask.Step is <= 0 or > 60) throw new RulesError("step is a frame's seconds, above 0 and at most 60");

            var answer = Get(ask.Kits, also).Ask(ask);
            return Done(200, answer, ask, clock);
        }
        catch (JsonException e)
        {
            return Done(400, new { error = "the request is not the JSON the rules read (docs/API.md)", detail = e.Message }, ask, clock);
        }
        catch (RulesError e)
        {
            return Done(400, new { error = e.Message, detail = e.Detail }, ask, clock);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            // The kits themselves: one that does not compile, or breaks the line. Not the caller's to fix.
            return Done(500, new { error = "the kits could not run: " + e.Message }, ask, clock);
        }
    }

    /// Every kit (or only the one named), as VeinWagon's `GET /v1/kits` lists it: its rule bundles and its look bundles, its roles (what a
    /// game can send as a thing), its events (what it can ask, and may hear back) and its settings. Each kit is
    /// described from a set of it with the `also` kits.
    public RulesAnswer Describe(IReadOnlyList<string>? also = null, string? only = null)
    {
        var clock = Stopwatch.StartNew();
        var with = also ?? Array.Empty<string>();
        try
        {
            // One kit (`GET /v1/kits/farm`) loads that kit's set alone; all of them load every set once.
            if (!string.IsNullOrEmpty(only) && !Kits.ContainsKey(only))
                throw new RulesError($"no kit '{only}'", new { kits = Kits.Keys });
            var body = new
            {
                core = with.FirstOrDefault() ?? "",
                kits = Kits.Where(k => string.IsNullOrEmpty(only) || k.Key == only).Select(k =>
                {
                    var set = Get(with.Contains(k.Key) ? Array.Empty<string>() : new[] { k.Key }, with);
                    bool Mine(string? owner) => owner is not null && k.Value.Any(b => owner == b || owner.StartsWith(b + ".", StringComparison.Ordinal));
                    return new
                    {
                        name = k.Key,
                        bundles = k.Value,
                        looks = Looks.GetValueOrDefault(k.Key) ?? Array.Empty<string>(),
                        roles = set.Roles.Where(r => Mine(r.Owner)).Select(r => new
                        {
                            name = r.Name,
                            owner = r.Owner,
                            @base = r.Base,
                            marks = r.Marks,
                            fields = r.Fields.Select(f => new { name = f.Name, type = f.Type, @default = f.Default, shape = f.Shape }),
                            @fixed = r.Fixed,
                        }),
                        events = set.Events.Where(e => Mine(e.Owner)).OrderBy(e => e.Name, StringComparer.Ordinal).Select(e => new
                        {
                            name = e.Name,
                            owner = e.Owner,
                            fields = e.Fields.Select(f => new { name = f.Name, type = f.Type, @default = f.Default }),
                        }),
                        settings = set.Settings.Where(s => k.Value.Contains(s.Section)).Select(s => new
                        {
                            key = s.Key, type = s.Type, @default = s.Default, doc = s.Doc,
                        }),
                    };
                }).ToList(),
            };
            return Done(200, body, null, clock);
        }
        catch (RulesError e)
        {
            return Done(400, new { error = e.Message, detail = e.Detail }, null, clock);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            return Done(500, new { error = "the kits could not run: " + e.Message }, null, clock);
        }
    }

    /// Answers stdlib Vein.Rules in a running program: `@AskRules` and `@ListKits` run here, and the answer is raised
    /// in that program as @RulesAnswered, @KitsListed or @RulesFailed, heard in the same request. `veinc serve` sets
    /// it as the Interp's HostRequest; false for any other event, which is not the rules' to answer.
    public static bool Answer(Interp interp, Func<VeinRules> rules, string name, IReadOnlyDictionary<string, object?> payload)
    {
        if (name is not ("AskRules" or "ListKits")) return false;
        string tag = Str(payload.GetValueOrDefault("tag"));
        var also = Str(payload.GetValueOrDefault("also")).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        RulesAnswer answer;
        if (name == "ListKits") answer = rules().Describe(also, Str(payload.GetValueOrDefault("kit")));
        else
        {
            var limits = new RulesLimits(Int(payload, "maxThings", 2000), Int(payload, "maxAsks", 64), Int(payload, "maxTicks", 100_000));
            answer = rules().Ask(Str(payload.GetValueOrDefault("request")), also, limits);
        }
        if (answer.Status != 200)
        {
            string error = answer.Body;
            try { error = JsonDocument.Parse(answer.Body).RootElement.GetProperty("error").GetString() ?? error; } catch (JsonException) { }
            interp.FireHost("RulesFailed", new Dictionary<string, object?>
            {
                ["status"] = (long)answer.Status, ["error"] = error, ["body"] = answer.Body, ["tag"] = tag,
            });
        }
        else if (name == "ListKits") interp.FireHost("KitsListed", new Dictionary<string, object?> { ["body"] = answer.Body, ["tag"] = tag });
        else interp.FireHost("RulesAnswered", new Dictionary<string, object?>
        {
            ["body"] = answer.Body, ["kits"] = answer.Kits, ["things"] = (long)answer.Things, ["ticks"] = (long)answer.Ticks,
            ["ms"] = answer.Ms, ["tag"] = tag,
        });
        return true;
    }

    private static string Str(object? o) => o?.ToString() ?? "";

    private static int Int(IReadOnlyDictionary<string, object?> payload, string field, int fallback) =>
        payload.GetValueOrDefault(field) switch { long l => (int)l, int i => i, double d => (int)d, _ => fallback };

    private static RulesAnswer Done(int status, object body, AskRequest? ask, Stopwatch clock)
    {
        clock.Stop();
        return new RulesAnswer(status, JsonSerializer.Serialize(body, WriteJson), string.Join("+", ask?.Kits ?? new()),
            ask?.Things.Count ?? 0, ask is null ? 0 : ask.Warm + ask.Ticks, clock.ElapsedMilliseconds);
    }

    // The loaded set for these kits with the `also` ones, loading it on first use: `also` first, then the rest A–Z.
    private RulesSet Get(IReadOnlyList<string> asked, IReadOnlyList<string>? also)
    {
        var first = also ?? Array.Empty<string>();
        var unknown = first.Concat(asked).Where(k => !Kits.ContainsKey(k)).Distinct().ToList();
        if (unknown.Count > 0)
            throw new RulesError("no kit " + string.Join(", ", unknown.Select(k => $"'{k}'")), new { kits = Kits.Keys });
        var names = first.Concat(asked.Where(k => !first.Contains(k)).Distinct().OrderBy(k => k, StringComparer.Ordinal)).Distinct().ToList();
        string key = string.Join("+", names);
        return _sets.GetOrAdd(key, k => new Lazy<RulesSet>(() => new RulesSet(k, NeedsOf(names), Roots, _work, _lanes))).Value;
    }

    // The program's `need` lines: the kits' rule bundles, then every bundle those need (Vein.Transform …), so that what
    // the kits use is in the program's own scope — where ShapesOf and EventsOf look — not only theirs.
    private IReadOnlyList<string> NeedsOf(IReadOnlyList<string> kits)
    {
        var bundles = kits.SelectMany(k => Kits[k]).ToList();
        var needed = new List<string>();
        foreach (string b in bundles)
            foreach (string n in _bundles[b].Needs)
            {
                if (LookNeeds.Contains(n) || (_bundles.TryGetValue(n, out var other) && other.Look))
                    throw new InvalidOperationException($"rule bundle {b} needs look bundle {n}, and a rule never waits on a look (VeinGenesis docs/BOUNDARY.md)");
                if (!bundles.Contains(n) && !needed.Contains(n)) needed.Add(n);
            }
        return bundles.Concat(needed.OrderBy(n => n, StringComparer.Ordinal)).ToList();
    }
}
