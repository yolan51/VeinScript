namespace Vein.Compiler.Ir;

// WHY: the language has had entities, components, marks and `folds` since the beginning, and none of it
// ran — `veinc run samples/demo.vein` printed nothing. This is the identity runtime: entity ids, component
// tables, mark sets, the `target` query, and the fold reconciliation that makes a tick order-independent.
//
// Built in net8 inside Vein.Compiler on purpose: ShardECS.SECS has a real parallel scheduler, but it
// targets net9 and net9 references net8 rather than the reverse, so Interp cannot reach it.
//
// ── The fold rule, which is the whole point and the easy thing to get silently wrong ──────────────
//
// `self.Health.hp -= 1` lowers to `IrAssign(F, IrBinary(Sub, F, 1))` — a READ of the committed value then
// a write of `hp-1`. Treat that written value as a `sum` contribution and two shards give `2·hp − 2`
// instead of `hp − 2`. So a Sum field contributes its DELTA FROM THE SNAPSHOT taken when the activation
// first touched it, while every other reducer contributes the absolute value.
//
// Each activation (one schedule block over one entity) writes into a scratch overlay:
//   * reads inside the activation see the overlay, so you read back your own pending write;
//   * reads from any other unit see the committed value only — which is what makes the order not matter.
// EndActivation turns the overlay into contributions; Commit reduces them and applies.
public sealed class EntityStore
{
    private readonly VeinEntityRegistry _ids = new();
    private readonly SortedSet<long> _alive = new();

    // shape → entity → field → value. SortedSet/SortedDictionary throughout so iteration is ascending by
    // id and therefore stable across runs; determinism matters more here than a hash lookup.
    private readonly Dictionary<string, SortedDictionary<long, Dictionary<string, object?>>> _components =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, SortedSet<long>> _tags = new(StringComparer.Ordinal);

    /// Declared component types, for field defaults and each field's fold reducer.
    private readonly Dictionary<string, IrType> _types = new(StringComparer.Ordinal);

    public void Declare(IEnumerable<IrType> types)
    {
        foreach (var t in types)
            if (t.Kind == IrTypeKind.Component) _types[t.Name] = t;
        _rules = null;
    }

    // ---- D24: the collection rules, shared with the compiled world (CollectionRules) --------------------

    private CollectionRules? _rules;
    private CollectionRules Rules => _rules ??= new(_types.SelectMany(t =>
        t.Value.Fields.Where(f => f.Collection is not null).Select(f => (t.Key, f.Name, f.Collection!))));

    private Host? _host;
    private Host H => _host ??= new Host(this);

    /// The store as the rules see it: rows read and written directly, as the runtime's own changes are.
    private sealed class Host(EntityStore s) : ICollectionHost
    {
        public bool IsAlive(long id) => s._alive.Contains(id);
        public bool Has(long id, string shape) => s.Has(id, shape);
        public void Destroy(long id) => s.Destroy(id);
        public IEnumerable<long> Carriers(string shape) =>
            s._components.TryGetValue(shape, out var table) ? table.Keys : Enumerable.Empty<long>();
        public object? Get(long owner, string shape, string field) =>
            s._components.TryGetValue(shape, out var table) && table.TryGetValue(owner, out var row) && row.TryGetValue(field, out var v) ? v : null;
        public void Set(long owner, string shape, string field, object? value)
        {
            if (s._components.TryGetValue(shape, out var table) && table.TryGetValue(owner, out var row))
            {
                row[field] = value;
                s.Moved(owner, shape);
            }
        }
    }

    public int EntityCount => _alive.Count;

    // ---- D35: who is near (`on near(who, r)`), on a grid shared with the compiled world (PlaceGrid) -------------

    private PlaceGrid? _places;

    /// Made at the first `near`, so a program that never asks pays nothing — not even the bookkeeping below,
    /// which tells a grid that does not exist yet nothing.
    public PlaceGrid Places => _places ??= new PlaceGrid(PlacesNow);

    /// Every placed identity, ascending by id, where it stands committed: `$World` when it carries one (where it
    /// really is, after its parents), else `$Position` — the place a host draws it at.
    private IEnumerable<(long, double, double, double)> PlacesNow()
    {
        if (!_components.TryGetValue("Position", out var positions)) yield break;
        _components.TryGetValue("World", out var worlds);
        foreach (var (id, row) in positions)
        {
            if (!_alive.Contains(id)) continue;
            var at = worlds is not null && worlds.TryGetValue(id, out var w) ? w : row;
            yield return (id, AsDouble(at.GetValueOrDefault("x")), AsDouble(at.GetValueOrDefault("y")), AsDouble(at.GetValueOrDefault("z")));
        }
    }

    private void Moved(long entity, string? shape)
    {
        if (shape is "Position" or "World") _places?.Moved();
        _changedAt[entity] = ++_version;
        if (shape is "Position" or "Parent" or null) _placeChanged.Add(entity);
        if (shape is "Parent" or null) _parentsChanged = true;
    }

    // ---- what changed: a host redraws, and composition re-places, only that ------------------------------------
    //
    // A world of 3,500 trees that never move cost 17 ms a frame (The Horizon, 2026-11-14): every frame composed
    // every `$World` and a host re-read every model, though nothing had moved. Each change now stamps its
    // identity; a reader keeps the stamp it read at and asks for what changed since.

    private long _version;
    private readonly Dictionary<long, long> _changedAt = new();
    private HashSet<long> _placeChanged = new();
    private bool _parentsChanged = true;

    /// Goes up with every change to any identity: a component attached, removed or set to a new value, a mark
    /// given or taken, a destroy.
    public long Version => _version;

    /// Every identity changed after `version` (a stamp read from Version), destroyed ones included.
    public IEnumerable<long> ChangedSince(long version)
    {
        foreach (var (id, at) in _changedAt)
            if (at > version) yield return id;
    }

    /// The identities whose `$Position` or `$Parent` changed (or that were destroyed) since the last call, and
    /// whether any `$Parent` did — what composition must redo. Taking them clears them.
    public (HashSet<long> Placed, bool Parents) TakePlaceChanges()
    {
        var taken = (_placeChanged, _parentsChanged);
        _placeChanged = new HashSet<long>();
        _parentsChanged = false;
        return taken;
    }

    /// Each identity carrying `shape`, with the value of its `field` — the parent of every `$Parent`, say.
    public IEnumerable<(long Id, object? Value)> Column(string shape, string field)
    {
        if (!_components.TryGetValue(shape, out var table)) yield break;
        foreach (var (id, row) in table) yield return (id, row.GetValueOrDefault(field));
    }

    /// One identity as it stands: its components with their field values, and its marks.
    public sealed record EntitySnapshot(
        long Entity,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> Components,
        IReadOnlyList<string> Marks);

    /// Every live identity, ascending by id.
    ///
    /// For LOOKING at the world, which is a different need from Query: a query asks "who has these
    /// components" because a body is about to run over them, and returns bare ids. This asks "what is
    /// there", and the answer has to carry the values — an entity browser that showed ids and component
    /// names would answer the easy half of the question.
    ///
    /// Copied, not referenced. The caller is a UI holding it across ticks, and handing out the live
    /// dictionaries would let it observe half-applied fold commits.
    public IReadOnlyList<EntitySnapshot> Snapshot()
    {
        var result = new List<EntitySnapshot>(_alive.Count);

        foreach (long entity in _alive)
        {
            var components = new SortedDictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
            foreach (var (shape, table) in _components)
                if (table.TryGetValue(entity, out var fields))
                    components[shape] = new Dictionary<string, object?>(fields, StringComparer.Ordinal);

            var marks = _tags.Where(t => t.Value.Contains(entity))
                             .Select(t => t.Key)
                             .OrderBy(m => m, StringComparer.Ordinal)
                             .ToList();

            result.Add(new EntitySnapshot(entity, components, marks));
        }

        return result;
    }

    // ---- lifetime ---------------------------------------------------------------------------

    /// Ids are monotonic and never reused, so a stale id is inert rather than aliasing a new entity.
    public long Spawn()
    {
        long id = _ids.Allocate();
        _alive.Add(id);
        return id;
    }

    public bool IsAlive(long entity) => _alive.Contains(entity);

    /// The id the next Spawn will return.
    public long NextId => _ids.Count + 1;

    /// Make the next Spawn return at least `next` — a host restoring a saved world, so ids carry on where
    /// they were rather than reusing the ones destroyed before the save.
    public void ReserveIds(long next) => _ids.SkipTo((int)next);

    /// Spawn the identity with exactly this id — for a host carrying a world across a reload, where the
    /// rules may hold ids in their state. Ids are monotonic and never reused, so the ids below it that
    /// this store has not handed out yet are consumed (spawned and destroyed). Returns the id spawned:
    /// `id` itself, or the next free one when `id` is already taken or past.
    public long SpawnAt(long id)
    {
        long got;
        while ((got = Spawn()) < id) Destroy(got);
        return got;
    }

    public void Destroy(long entity)
    {
        bool wasAlive = _alive.Remove(entity);
        Moved(entity, null);
        // What it OWNS ends with it (D24) — read before its rows go. A dead identity owns nothing, which is
        // also what stops a cycle of owners.
        var owned = wasAlive ? Rules.Owned(H, entity, shape: null) : new List<long>();
        foreach (var table in _components.Values) table.Remove(entity);
        foreach (var set in _tags.Values) set.Remove(entity);
        Rules.Forget(H, entity);   // D24: no `~` collection is left naming it

        // Anything this phase contributed to a now-dead entity is meaningless.
        _contributions.RemoveAll(c => c.Entity == entity);
        foreach (var id in owned) if (_alive.Contains(id)) Destroy(id);
    }

    // ---- components and marks ---------------------------------------------------------------

    public void AddComponent(long entity, string shape, IReadOnlyDictionary<string, object?>? init = null)
    {
        if (!_alive.Contains(entity)) return;
        var table = Table(shape);
        if (!table.TryGetValue(entity, out var row)) table[entity] = row = new Dictionary<string, object?>(StringComparer.Ordinal);

        // Declared defaults first, then whatever the `attach` supplied.
        if (_types.TryGetValue(shape, out var t))
            foreach (var f in t.Fields)
                row[f.Name] = f.Default is IrLiteral lit ? lit.Value : Zero(f.Type.Name);

        if (init is not null) foreach (var (k, v) in init) row[k] = v;
        Moved(entity, shape);

        // A `~` collection keeps its kind's promise from the first value on: `bring Guild("g", [a, a])`
        // into a set holds `a` once (D24).
        if (t is not null) Rules.Attached(H, entity, shape);
    }

    /// A field the RUNTIME owns, written straight to the committed store.
    ///
    /// Not `Write`, and the difference is the point: `Write` is a CONTRIBUTION — it opens an overlay, is
    /// reconciled by the folds and competes with whatever else wrote that cell this phase. Composition
    /// is not competing with anything; it is publishing a fact the program asked to be told, the way a
    /// host publishes `$View`. Routing it through the fold machinery would also make `$World` show up as
    /// a contribution in a frame the program never wrote, which is exactly the sort of ghost that makes
    /// a fold rule impossible to reason about.
    public void Publish(long entity, string shape, string field, object? value)
    {
        if (!_alive.Contains(entity)) return;
        var table = Table(shape);
        if (!table.TryGetValue(entity, out var row)) table[entity] = row = new Dictionary<string, object?>(StringComparer.Ordinal);
        else if (row.TryGetValue(field, out var was) && was is ValueType or string && Equals(was, value)) return;   // the same fact again changes nothing
        row[field] = value;
        Moved(entity, shape);
    }

    public void RemoveComponent(long entity, string shape)
    {
        if (Has(entity, shape)) Moved(entity, shape);
        var owned = Rules.Owned(H, entity, shape);   // `unattach` of the shape that holds an owned collection ends what it owns
        Table(shape).Remove(entity);
        foreach (var id in owned) if (_alive.Contains(id)) Destroy(id);
    }

    public bool Has(long entity, string shape) => _components.TryGetValue(shape, out var t) && t.ContainsKey(entity);

    /// Whether the MODULE declares this component at all. The composition pass asks before doing any
    /// work: a program with no `$Position` has no hierarchy to compose, and should pay nothing for one.
    public bool Declared(string shape) => _types.ContainsKey(shape);

    public void AddTag(long entity, string mark)
    {
        if (_alive.Contains(entity) && Tag(mark).Add(entity)) _changedAt[entity] = ++_version;
    }

    public void RemoveTag(long entity, string mark)
    {
        if (Tag(mark).Remove(entity)) _changedAt[entity] = ++_version;
    }

    public bool HasTag(long entity, string mark) => _tags.TryGetValue(mark, out var s) && s.Contains(entity);

    // ---- query ------------------------------------------------------------------------------

    /// Entities carrying every named component and every named mark — and none of the `excluded` marks
    /// (`target $S not #Hidden`, D25) — ascending by id.
    ///
    /// MATERIALISED to an array on purpose: the caller iterates it while the body may spawn, destroy or
    /// mark, and a snapshot makes all of that safe with no dying-entity bookkeeping.
    public long[] Query(IReadOnlyList<string> shapes, IReadOnlyList<string> tags,
                        string? orderShape = null, string? orderField = null, IReadOnlyList<string>? excluded = null)
    {
        IEnumerable<long>? seed = null;

        // Start from the smallest set — the intersection cannot be larger than it.
        foreach (var s in shapes)
        {
            if (!_components.TryGetValue(s, out var t)) return Array.Empty<long>();
            if (seed is null || t.Count < seed.Count()) seed = t.Keys;
        }
        foreach (var m in tags)
        {
            if (!_tags.TryGetValue(m, out var set)) return Array.Empty<long>();
            if (seed is null || set.Count < seed.Count()) seed = set;
        }
        seed ??= _alive;

        var matches = seed.Where(e => _alive.Contains(e)
                                   && shapes.All(s => Has(e, s))
                                   && tags.All(m => HasTag(e, m))
                                   && (excluded is null || !excluded.Any(m => HasTag(e, m))));

        // Spawn order unless asked otherwise. `.OrderBy` is STABLE, so ties keep spawn order and a
        // repeated run gives the same sequence — the property golden output depends on.
        if (orderShape is null || orderField is null)
            return matches.OrderBy(e => e).ToArray();

        return matches.OrderBy(e => Read(e, orderShape, orderField), OrderKey.Instance)
                      .ThenBy(e => e)
                      .ToArray();
    }

    /// Orders the loosely-typed values a component field can hold. Numbers compare numerically and
    /// strings ORDINALLY — never by culture, because the C# backend must produce the same sequence and
    /// a culture-sensitive comparison differs by machine. Numbers sort before strings when a field
    /// somehow holds both; nulls sort first.
    internal sealed class OrderKey : IComparer<object?>
    {
        public static readonly OrderKey Instance = new();

        public int Compare(object? a, object? b)
        {
            if (a is null) return b is null ? 0 : -1;
            if (b is null) return 1;

            bool na = a is long or int or double, nb = b is long or int or double;
            if (na && nb) return Convert.ToDouble(a).CompareTo(Convert.ToDouble(b));
            if (na) return -1;
            if (nb) return 1;
            return string.CompareOrdinal(a.ToString(), b.ToString());
        }
    }

    // ---- the activation overlay -------------------------------------------------------------

    private readonly record struct Cell(long Entity, string Shape, string Field);

    /// The pending writes of each open activation, innermost last. A `target` inside a `target` opens its own
    /// layer: a binding reads its own pending writes and its enclosing bindings', and nothing a SIBLING query
    /// wrote — that was contributed when the sibling ended, and like any contribution it lands at the commit
    /// (RULES 13). The two loops used to share one overlay, so the interpreter let a second inner query read
    /// what the first had just written, while compiled code (each binding a copy of its component) and the
    /// interpreter's own top-level queries read the value from before — found by samples/advanced/02.
    private readonly List<(long Entity, Dictionary<Cell, object?> Pending, Dictionary<Cell, object?> Snapshots)> _layers = new();

    /// `Writer` is the unit that made it, `Changed` whether it left the field other than it found it — what
    /// WriteClash needs, and all a compiled fold can see (it compares each copy with its snapshot).
    private sealed record Contribution(long Entity, string Shape, string Field, object? Value, FoldReducer? Fold, int Order,
                                       StoreWriter? Writer = null, bool Changed = true);
    private readonly List<Contribution> _contributions = new();
    private int _order;

    /// The unit running now, set by the runtime around each one: who a contribution came from.
    public StoreWriter? Writer { get; set; }

    /// What the last Commit found two shards disagreeing about (WriteClash), with the second writer — taken by the runtime.
    public List<(WriteClash.Clash Clash, StoreWriter Second)> Clashes { get; } = new();

    /// Begin one unit activation — a single schedule block running over a single entity — or a nested query
    /// inside one, which gets a layer of its own.
    public void BeginActivation(long entity = 0) =>
        _layers.Add((entity, new Dictionary<Cell, object?>(), new Dictionary<Cell, object?>()));

    /// A field read: the activation's own pending write if there is one, else the committed value.
    /// The fields a component type declares, so a caller can walk a whole component rather than naming
    /// each field — `toJson(r.Row)` needs the list, and nothing else exposes it.
    public IReadOnlyList<IrField>? FieldsOf(string shape) =>
        _types.TryGetValue(shape, out var t) ? t.Fields : null;

    public object? Read(long entity, string shape, string field)
    {
        var cell = new Cell(entity, shape, field);
        for (int i = _layers.Count - 1; i >= 0; i--)
            if (_layers[i].Pending.TryGetValue(cell, out var pending)) return pending;
        return Committed(cell);
    }

    /// A field write. Nothing is visible to another unit until Commit — that is what removes the
    /// intra-phase read/write race the execution analysis warns about.
    public void Write(long entity, string shape, string field, object? value)
    {
        var cell = new Cell(entity, shape, field);
        // A write with no activation around it (a hear handler touching an entity directly) is its own
        // one-write unit, contributed at once.
        if (_layers.Count == 0)
        {
            Contribute(cell, value, Committed(cell));
            return;
        }
        // Into the layer of the activation that OWNS this identity: `a.Fighter.ready = …` inside an inner query
        // is the outer binding's write, and the outer query reads it back after the inner one ends — as compiled
        // code does, where each binding writes its own copy. Any other identity's write is the innermost's.
        // The OUTERMOST binding of the identity, not the innermost: a nested `target … on a`, or an SF binding `a`,
        // is a binding of the same identity too, and writing into its own layer contributed its value separately —
        // the outer binding's contribution then landed over it, and the inner write was lost (shared_pending.vein).
        int owner = _layers.Count - 1;
        for (int i = 0; i < _layers.Count; i++)
            if (_layers[i].Entity == entity) { owner = i; break; }
        var (_, pending, snapshots) = _layers[owner];
        if (!snapshots.ContainsKey(cell)) snapshots[cell] = Read(entity, shape, field);
        pending[cell] = value;
    }

    /// Turn the innermost layer into contributions. Sum contributes the DELTA from the snapshot; everything
    /// else contributes the absolute value. See the header comment for why.
    public void EndActivation()
    {
        if (_layers.Count == 0) return;
        var (_, pending, snapshots) = _layers[^1];
        _layers.RemoveAt(_layers.Count - 1);
        foreach (var (cell, value) in pending) Contribute(cell, value, snapshots.GetValueOrDefault(cell));
    }

    private void Contribute(Cell cell, object? value, object? snapshot)
    {
        var fold = FoldOf(cell.Shape, cell.Field);
        object? contributed = fold == FoldReducer.Sum ? Subtract(value, snapshot) : value;
        _contributions.Add(new Contribution(cell.Entity, cell.Shape, cell.Field, contributed, fold, _order++,
                                            Writer, !PayloadFold.Same(value, snapshot)));
    }

    /// Reconcile every contribution from this phase and apply it. Sum/Min/Max/All/Any are
    /// order-independent by construction; Replace and First resolve by declaration order, which is what
    /// the language documents for an unfolded field.
    public void Commit()
    {
        if (_contributions.Count == 0) return;

        foreach (var group in _contributions.GroupBy(c => new Cell(c.Entity, c.Shape, c.Field)))
        {
            var cell = group.Key;
            if (!_alive.Contains(cell.Entity)) continue;
            var ordered = group.OrderBy(c => c.Order).ToList();
            var fold = ordered[0].Fold;

            // A write that left the field as its unit found it is no write: `yaw = yaw - 0 * turn` in one shard
            // used to land last and wipe another shard's real turn, so the answer depended on declaration order —
            // and disagreed with compiled code, which keeps only the copies that changed (VeinTera, VEIN_NOTES 2).
            var changed = ordered.Where(c => c.Changed).ToList();
            object? result = fold switch
            {
                FoldReducer.Sum => ordered.Aggregate(Committed(cell), (acc, c) => Add(acc, c.Value)),
                FoldReducer.Min => ordered.Select(c => c.Value).Aggregate((a, b) => Compare(a, b) <= 0 ? a : b),
                FoldReducer.Max => ordered.Select(c => c.Value).Aggregate((a, b) => Compare(a, b) >= 0 ? a : b),
                FoldReducer.All => ordered.All(c => Truthy(c.Value)),
                FoldReducer.Any => ordered.Any(c => Truthy(c.Value)),
                FoldReducer.First => (changed.Count > 0 ? changed[0] : ordered[0]).Value,
                _ => (changed.Count > 0 ? changed[^1] : ordered[^1]).Value,   // Replace, and an unfolded field: last writer wins
            };
            if (fold is null or FoldReducer.Replace or FoldReducer.First && ordered.Count > 1) FindClash(cell, ordered);

            var table = Table(cell.Shape);
            if (!table.TryGetValue(cell.Entity, out var row)) table[cell.Entity] = row = new Dictionary<string, object?>(StringComparer.Ordinal);
            else if (row.TryGetValue(cell.Field, out var was) && was is ValueType or string && Equals(was, result)) continue;   // unchanged: no stamp (a list may have changed inside, so it is always stamped)
            row[cell.Field] = result;
            Moved(cell.Entity, cell.Shape);
        }
        _contributions.Clear();
        _order = 0;
    }

    /// WriteClash: the first shard that changed the field, against the first other shard that changed it to
    /// something else. Writes by one shard are not compared: they run in the order written.
    private void FindClash(Cell cell, List<Contribution> ordered)
    {
        Contribution? first = null;
        foreach (var c in ordered)
        {
            if (!c.Changed || c.Writer is null) continue;
            if (first is null) { first = c; continue; }
            if (c.Writer.Shard == first.Writer!.Shard || PayloadFold.Same(c.Value, first.Value)) continue;
            Clashes.Add((new WriteClash.Clash(cell.Shape, cell.Entity, cell.Field, first.Writer.Shard, first.Value, c.Writer.Shard, c.Value), c.Writer));
            return;
        }
    }

    /// Did this phase do anything? Drives the run-until-quiescent loop.
    public bool HasPendingContributions => _contributions.Count > 0;

    // ---- internals --------------------------------------------------------------------------

    private object? Committed(Cell cell) =>
        _components.TryGetValue(cell.Shape, out var t) && t.TryGetValue(cell.Entity, out var row)
            && row.TryGetValue(cell.Field, out var v) ? v : null;

    private FoldReducer? FoldOf(string shape, string field) =>
        _types.TryGetValue(shape, out var t) ? t.Fields.FirstOrDefault(f => f.Name == field)?.Fold : null;

    private SortedDictionary<long, Dictionary<string, object?>> Table(string shape) =>
        _components.TryGetValue(shape, out var t) ? t : _components[shape] = new();

    private SortedSet<long> Tag(string mark) =>
        _tags.TryGetValue(mark, out var s) ? s : _tags[mark] = new();

    private static object? Zero(string typeName) => typeName switch
    {
        "int" or "Entity" => 0L, "float" => 0.0, "bool" => false, "string" => "", "list" => new List<object?>(), _ => null
    };

    // ---- ~ collections (D24) ----------------------------------------------------------------------------

    /// `.add` / `.remove` / `.clear` / `.put`, applied at the commit (D24). The value is COPIED and replaced,
    /// never changed in place — a list a program holds elsewhere is not changed under it (RULES 28h) — and
    /// the kind's promise is kept: a set holds a value once, a ring only its last N.
    ///
    /// An `owns` collection ends the identities that leave it — removed, cleared, trimmed off a ring,
    /// replaced in a map — and an add MOVES an identity out of whatever owned collection held it before.
    ///
    /// False when an identity does not carry the shape a `$Shape` element (or key) names: nothing changes,
    /// and the caller reports it with the place the change was written.
    public bool ChangeCollection(long entity, string shape, string field, string op, object? value, object? put = null) =>
        Rules.Change(H, entity, shape, field, op, value, put);

    // Arithmetic that keeps integers integral — a `folds sum` int field must not drift into doubles.
    private static object? Add(object? a, object? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        if (a is long x && b is long y) return x + y;
        return AsDouble(a) + AsDouble(b);
    }

    private static object? Subtract(object? a, object? b)
    {
        if (b is null) return a;
        if (a is long x && b is long y) return x - y;
        return AsDouble(a) - AsDouble(b);
    }

    private static int Compare(object? a, object? b) => AsDouble(a).CompareTo(AsDouble(b));

    private static double AsDouble(object? v) => v switch
    {
        long l => l, double d => d, bool b => b ? 1 : 0,
        // Invariant, as every other number↔text conversion in the runtime is: "1,5" is not 1.5 on one
        // machine and 15 on another.
        string s when double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p) => p,
        _ => 0
    };

    private static bool Truthy(object? v) => v switch
    {
        null => false, bool b => b, long l => l != 0, double d => d != 0, string s => s.Length > 0, _ => true
    };
}
