using ShardECS.Contracts.Components;
using ShardECS.SECS;
using ShardECS.SECS.Systems;

namespace Vein.Runtime.SECS;

/// The runtime the C# backend emits against — the adapter ROADMAP M5 calls the milestone's first task.
/// Generated code never touches [Secs] directly: it sees `World.Query<T>()`, `Contribute`, `Mark` and the
/// phase order, and this maps them onto the ShardECS world underneath.
///
/// Why an adapter rather than raw SECS calls: the semantics a VeinScript program relies on are not
/// SECS's. SECS gives entities, components and a parallel scheduler. VeinScript adds the FOLD rule — two
/// shards may write one field in a frame and the frame must still be order-independent — and the phase
/// boundary `settled` is defined against. Both live here, so the emitter stays a translator rather than a
/// second semantics engine, and the rule has one implementation to be right.
///
/// **Components are structs, and that is a performance decision.** An activation needs two values: the
/// snapshot it entered with, and the value it leaves. With class components each of those is a heap
/// allocation, so a frame allocated 2 × entities × systems objects and the GC dominated the profile. As
/// structs they are stack copies that cost nothing, and `Fold` is reached through a static abstract
/// interface member, so contributions never box either. SECS permits this: its stores constrain only
/// `where T : IComponent`, with no `class`.
public sealed class VeinWorld
{
    private readonly Secs _secs = new();

    /// The program's command-line arguments — what `args()` answers, as Interp.Args does. The host sets it.
    public IReadOnlyList<string> Args { get; set; } = Array.Empty<string>();

    /// `now()` pinned for a test, as Interp.FixedNow is; then `VEIN_NOW`; then the local clock to the second.
    public string? FixedNow { get; set; }

    public string Now() =>
        FixedNow is { Length: > 0 } pinned ? pinned
        : Environment.GetEnvironmentVariable("VEIN_NOW") is { Length: > 0 } fixedNow ? fixedNow
        : DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    /// Live entities, ascending. SECS's Query returns store order; a VeinScript run must be reproducible,
    /// so iteration is always by id — the same reason EntityStore uses SortedSet throughout.
    private readonly SortedSet<int> _alive = new();

    /// Structural changes queued during a phase and applied at the commit point, AFTER folds — so no
    /// unit in a phase can observe a half-changed world.
    private readonly List<Action> _commands = new();

    /// Where `@Print` goes. Settable so a test can capture it.
    public TextWriter Out { get; set; } = Console.Out;

    public IEnumerable<int> Alive => _alive;

    /// Whether an identity still exists — what a woven name lives as long as (Vein.Compiler.Ir.Weaver).
    public bool IsAlive(int entity) => _alive.Contains(entity);

    /// The same generator the interpreter carries — `Interp._rng = new Random(0)`. `chance 30%` lowers
    /// to a `random()` call, so a compiled run has to make the same draws in the same order or the two
    /// disagree on any program that branches probabilistically. Seeded rather than time-based for the
    /// same reason the interpreter is: a run has to be reproducible, and `tools/check-backend.sh` diffs
    /// the two outputs literally.
    ///
    /// A seeded `System.Random` sequence is stable across .NET versions by design (the seeded
    /// constructor keeps the legacy algorithm), which is what lets net8 and net9 agree here.
    private System.Random _rng = new(0);

    /// One draw in [0,1). Named for what it is to a Vein program, not for the BCL method it wraps.
    public double Random() => _rng.NextDouble();

    /// Start the draws over from `seed` — Interp.Reseed, so a host reseeding both runtimes gets the same draws.
    public void Reseed(int seed) => _rng = new System.Random(seed);

    /// Allocate an entity id.
    ///
    /// Ids line up with the interpreter's for free: SECS returns `Interlocked.Increment` on a field
    /// starting at 0, so its first id is 1 — the same convention VeinEntityRegistry uses, and for the
    /// same reason (0 means "no entity"). Reserving 0 here would shift every id by one and make generated
    /// output disagree with the interpreter's on the very first line.
    public int Spawn()
    {
        int id = _secs.CreateEntity();
        _alive.Add(id);   // carries nothing yet, so no query can change: nothing to stamp
        return id;
    }

    /// `attach $C to e { … }`. DEFERRED, like `Detach` below and like the interpreter's own
    /// `AddComponent`, which queues into `_commands` — applied at the commit point, AFTER the folds.
    ///
    /// It used to be immediate, and the note it carried explained why that survived: *"attaching only
    /// ever happened before the first query ran"*. True while `bring` was the only caller. It stopped
    /// being true for a re-attach inside a `target` loop — samples/dom_rewire.vein rewires a `$Handler`
    /// that already exists — and immediate application put the write BEFORE the fold commit, so the
    /// contribution taken from the pre-attach snapshot was reconciled back over it. The backend printed
    /// the old handler while the interpreter printed the new one, with no note and no error: exactly the
    /// silent disagreement docs/BACKEND-CONTRACT.md exists to forbid.
    ///
    /// The structural bump moves inside the deferred action with the write it belongs to: `Query<T>`
    /// matches on component PRESENCE, so the cache must be invalidated when the component actually
    /// arrives, not when the attach was requested.
    public void Attach<T>(int entity, T component) where T : struct, IVeinComponent<T> =>
        Defer(() => { _secs.Add(entity, component); Stamp(typeof(T), entity); Attached<T>(entity); PlaceChanged<T>(); });

    /// `unattach $C from e`. DEFERRED, like every other structural change and like the interpreter's own
    /// `RemoveComponent` — applied at the commit point so no unit in the phase sees a half-changed world.
    ///
    /// Ordering with folds is already right and worth stating: commands run AFTER the buckets commit, and
    /// `Bucket.Commit` skips any entity that no longer has the component. So contributions made earlier in
    /// the same phase reconcile onto the component and are then discarded with it — which is what the
    /// interpreter does, rather than losing the writes or resurrecting the component.
    public void Detach<T>(int entity) where T : struct, IVeinComponent<T> =>
        Defer(() =>
        {
            // D24: `unattach` of the shape that holds an owned collection ends what it owns.
            var owned = Collections is { } rules && CollectionHost?.ShapeOf(typeof(T)) is { } shape
                ? rules.Owned(CollectionHost, entity, shape) : null;
            _secs.Remove<T>(entity);
            Stamp(typeof(T), entity);
            PlaceChanged<T>();
            if (owned is not null) foreach (long id in owned) DestroyNow((int)id);
        });

    /// A component the RUNTIME owns, written straight through — NOT deferred.
    ///
    /// `Attach` is deferred like every other structural change, which is right for a program: no unit in
    /// a phase should see a world another half-changed. Composition is not a unit and not a program: it
    /// runs BETWEEN phases, and the whole reason it runs there is so `settled` reads the result. Going
    /// through `Attach` put `$World` in one commit late, so a parented crate's world position was a frame
    /// behind — which the backend check caught as a one-line-shifted diff, and which in a real game is a
    /// child that lags its parent by exactly one frame at every speed.
    ///
    /// The interpreter's `EntityStore.Publish` is the same thing for the same reason.
    public void Publish<T>(int entity, T component) where T : struct, IVeinComponent<T>
    {
        bool isNew = !_secs.Has<T>(entity);
        _secs.Add(entity, component);
        if (isNew) Stamp(typeof(T), entity);
        PlaceChanged<T>();
    }

    public bool Has<T>(int entity) where T : struct, IVeinComponent<T> => _secs.Has<T>(entity);
    public T Get<T>(int entity) where T : struct, IVeinComponent<T> => _secs.Get<T>(entity);

    // ---- marks are SECS IDENTITY TAGS -------------------------------------
    //
    // A `#Mark` used to be a name in a `Dictionary<string, SortedSet<int>>` here, beside SECS rather than
    // in it. That was VeinWorld modelling a concept the host runtime already has: `IIdentityTag :
    // IComponent`, so an identity tag IS a zero-data component, and an entity carries as many as it likes.
    //
    // Emitting them as types instead of strings buys three things. A mistyped mark stops compiling rather
    // than silently matching nothing — `Query<Health>("Mobb")` was legal and returned an empty list. The
    // engine can see them: VeinScript marks were invisible outside this class, and are now reachable from
    // engine-side C# as `GetEntitiesByIdentity<Mob>()`. And the query below can ask SECS about membership
    // instead of consulting a private dictionary.
    //
    // Structs, not the `record` the SECS docs suggest: this backend made components structs precisely
    // because class components cost 2 × entities × systems allocations a frame, and a tag is a component.
    // A zero-field struct allocates nothing, and `where T : struct` satisfies the `new()` AddIdentity wants.

    public void MarkAs<T>(int entity) where T : struct, IIdentityTag
    { _secs.AddIdentity<T>(entity); Stamp(typeof(T), entity); }

    public void UnmarkAs<T>(int entity) where T : struct, IIdentityTag
    { _secs.RemoveIdentity<T>(entity); Stamp(typeof(T), entity); }

    public bool MarkedAs<T>(int entity) where T : struct, IIdentityTag => _secs.HasIdentity<T>(entity);

    /// Queue a structural change for the commit point — applied immediately, it would let one unit see a
    /// world another unit had half-changed.
    public void Defer(Action change)
    {
        if (TrayNow is { } tray) tray.Ops.Add(new TrayOp(OpKind.Defer, null, change, null, 0));
        else _commands.Add(change);
    }

    public void Destroy(int entity) => Defer(() => Unmake(entity));

    /// `mark e #M` / `unmark e #M`: the identity is read NOW, when the statement runs, and the change lands at the
    /// commit. A lambda written around the expression read it at the commit instead: `unmark h.Hand.job #Claimed`
    /// then `h.Hand.job = 0` unmarked identity 0, and a farmhand's plot stayed claimed forever (VeinGenesis,
    /// farm.Hands) while the interpreter, which evaluates the target as the statement runs, freed it.
    public void MarkLater<T>(int entity) where T : struct, IIdentityTag => Defer(() => MarkAs<T>(entity));
    public void UnmarkLater<T>(int entity) where T : struct, IIdentityTag => Defer(() => UnmarkAs<T>(entity));

    /// Destroy at once — for a HOST between frames (Vein.Hosting's VeinGame.Destroy, a co-op mirror going
    /// away), where there is no commit point coming to apply a deferred one. Never from a unit. A dead or
    /// unknown id is left alone.
    public void DestroyNow(int entity)
    {
        if (_alive.Contains(entity)) Unmake(entity);
    }

    private void Unmake(int entity)
    {
        // D24: what it OWNS ends with it — read before its components go. A dead identity owns nothing, which is
        // also what stops a cycle of owners.
        var owned = Collections is { } rules && CollectionHost is { } host && _alive.Contains(entity)
            ? rules.Owned(host, entity, null) : null;
        _alive.Remove(entity);
        // Marks go with the entity: they are components now, so DestroyEntity takes them too.
        foreach (var type in _secs.DestroyEntityTypes(entity)) Stamp(type, entity);

        // SECS returns a destroyed id to a pool and hands it out again; EntityStore's ids are
        // monotonic and never reused, so there a stale id is inert while here it could alias a NEW
        // entity — the same reference silently meaning something else. Consuming the pooled id
        // restores monotonicity with no bookkeeping and no cost on the hot path: CreateEntity pops
        // the pool first, so this call takes back exactly the id just freed and drops it.
        _secs.CreateEntity();
        Places?.Moved();
        if (Collections is { } r && CollectionHost is { } h)
        {
            r.Forget(h, entity);   // no `~` collection is left naming it
            if (owned is not null) foreach (long id in owned) DestroyNow((int)id);
        }
    }

    // ---- `~` collections (D24): the interpreter's own rules (Vein.Compiler.Ir.CollectionRules) ------------

    /// The program's collection fields and their kinds, and typed access to them — set by the generated Create
    /// when the program declares any `~` field. Null: nothing here costs anything.
    public Vein.Compiler.Ir.CollectionRules? Collections { get; set; }
    public IVeinCollectionHost? CollectionHost { get; set; }

    /// `x.Shape.~field.add(v)` and the rest, at the commit (the emitted code defers it). False when an element
    /// that must carry a shape does not.
    public bool ChangeCollection(int entity, string shape, string field, string op, object? value, object? put = null) =>
        Collections is not { } rules || CollectionHost is not { } host || rules.Change(host, entity, shape, field, op, Id(value), Id(put));

    /// An identity as the rules keep it: a long, as the interpreter does.
    private static object? Id(object? v) => v is int i ? (long)i : v;

    private void Attached<T>(int entity) where T : struct, IVeinComponent<T>
    {
        if (Collections is { } rules && CollectionHost is { } host && host.ShapeOf(typeof(T)) is { } shape)
            rules.Attached(host, entity, shape);
    }

    // ---- queries ---------------------------------------------------------
    //
    // A `target` keeps its population between frames and is TOLD what changed, rather than being thrown
    // away and rebuilt whenever anything anywhere changed (docs/PERF.md, "Targets that update").
    //
    // Every structural change STAMPS the type it touched — a shape attached or detached, a mark given or
    // taken, every type a destroyed identity carried — and logs (identity, type). A query is still right while
    // none of the types it reads was stamped after it was last brought up to date; when some were, only the
    // identities logged against those types since then are looked at again, and each goes in or out of the
    // sorted list. One `#Flag` toggled a frame used to rescan every `$Pos #Mob` holder; it now costs nothing
    // to a target that does not read `#Flag`, and one re-test to a target that does.
    //
    // Structural changes are deferred to the commit point, so within a phase no stamp moves and a query
    // cannot change underneath it — which is what makes the cache correct rather than merely fast.
    //
    // The result is a materialised array, ascending by id, so a body may spawn, mark or destroy mid-iteration
    // with no dying-entity bookkeeping — the same guarantee EntityStore.Query gives, in the same order.

    /// The clock that orders stamps and the log: one tick per structural change.
    private long _clock;

    /// For each component or mark type, the clock of the last change to who carries it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Type, long> _stamps = new();

    /// (identity, type) per change, in clock order: entry i has clock `_logStart + i + 1`. Cleared when it
    /// grows past `MaxLog`; a query last brought up to date before that is rebuilt.
    private readonly List<(int Entity, Type Type)> _log = new();
    private long _logStart;
    private const int MaxLog = 1 << 16;

    /// Who carries `type` changed for `entity`. Every structural write in this class goes through here.
    private void Stamp(Type type, int entity)
    {
        if (_log.Count >= MaxLog) { _log.Clear(); _logStart = _clock; }
        _clock++;
        _stamps[type] = _clock;
        _log.Add((entity, type));
    }

    /// Concurrent: workers sharing a phase ask for queries at once (P4). Keyed by the query object itself —
    /// the backend emits one per distinct target, so two shards with the same target share one population.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<VeinQuery, Population> _populations = new();

    private sealed class Population
    {
        public readonly object Gate = new();
        public long At = -1;                       // the clock Ids was last right at (Volatile: read without the lock)
        public int[] Ids = Array.Empty<int>();     // ascending; never changed once handed out — replaced
    }

    /// Every entity the query matches, ascending by id.
    public int[] Query(VeinQuery q)
    {
        var pop = _populations.GetOrAdd(q, static _ => new Population());
        // Without the lock: At is written AFTER Ids and read BEFORE it, with barriers, so a worker that sees the
        // new clock sees the new array too — on ARM as on x86.
        long at = Volatile.Read(ref pop.At);
        if (at >= 0 && !Stale(q, at)) return Volatile.Read(ref pop.Ids);
        lock (pop.Gate)
        {
            if (pop.At >= 0 && !Stale(q, pop.At)) return pop.Ids;
            var ids = (pop.At < _logStart ? null : Update(q, pop)) ?? Rebuild(q);
            Volatile.Write(ref pop.Ids, ids);
            Volatile.Write(ref pop.At, _clock);
            return ids;
        }
    }

    private bool Stale(VeinQuery q, long at)
    {
        foreach (var t in q.Reads)
            if (_stamps.TryGetValue(t, out long s) && s > at) return true;
        return false;
    }

    /// Re-test only the identities logged against a type the query reads since `pop.At`, and merge the answers into
    /// the sorted list in ONE pass — an insert per change was a copy of the list per change: 10,000 changes into a
    /// million ids moved 40 GB a frame. Null when so many changed that a rebuild is cheaper.
    private int[]? Update(VeinQuery q, Population pop)
    {
        int from = (int)(pop.At - _logStart);   // log entries after pop.At
        var seen = new HashSet<int>();
        int limit = Math.Max(64, pop.Ids.Length / 8);
        for (int i = from; i < _log.Count; i++)
        {
            var (entity, type) = _log[i];
            if (!q.ReadsType(type) || !seen.Add(entity)) continue;
            if (seen.Count > limit) return null;
        }
        var changed = seen.ToArray();
        Array.Sort(changed);
        var old = pop.Ids;
        var merged = new List<int>(old.Length + changed.Length);
        int o = 0;
        foreach (int entity in changed)
        {
            while (o < old.Length && old[o] < entity) merged.Add(old[o++]);
            if (o < old.Length && old[o] == entity) o++;          // re-decided below
            if (_alive.Contains(entity) && q.Match(this, entity)) merged.Add(entity);
        }
        while (o < old.Length) merged.Add(old[o++]);
        return merged.ToArray();
    }

    /// From the smallest set the query requires — the interpreter seeds the same way (EntityStore.Query).
    private int[] Rebuild(VeinQuery q)
    {
        IEnumerable<int> seed = _alive;
        int best = int.MaxValue;
        foreach (var s in q.Seeds)
        {
            int n = s.Count(this);
            if (n < best) { best = n; seed = s.Ids(this); }
        }
        var ids = new List<int>();
        foreach (int id in seed)
            if (_alive.Contains(id) && q.Match(this, id)) ids.Add(id);
        ids.Sort();
        return ids.ToArray();
    }

    internal int CountOf<T>() where T : IComponent => _secs.Count<T>();
    internal IEnumerable<int> IdsOf<T>() where T : IComponent => _secs.Query<T>();

    // The typed forms, for engine-side C# and the backend's own helpers. One overload per mark count, because
    // `ComponentBuckets` is generic-only — there is no `Has(int, Type)`. A target in a program uses the
    // `VeinQuery` its backend emitted instead, which carries any number of shapes, marks and `not` marks.
    public int[] Query<T>() where T : struct, IVeinComponent<T> => Query(Q<T>.Of);

    public int[] Query<T, M1>() where T : struct, IVeinComponent<T> where M1 : struct, IIdentityTag =>
        Query(Q<T, M1>.Of);

    public int[] Query<T, M1, M2>() where T : struct, IVeinComponent<T>
        where M1 : struct, IIdentityTag where M2 : struct, IIdentityTag =>
        Query(Q<T, M1, M2>.Of);

    public int[] Query<T, M1, M2, M3>() where T : struct, IVeinComponent<T>
        where M1 : struct, IIdentityTag where M2 : struct, IIdentityTag where M3 : struct, IIdentityTag =>
        Query(Q<T, M1, M2, M3>.Of);

    private static class Q<T> where T : struct, IVeinComponent<T>
    {
        public static readonly VeinQuery Of = new(typeof(T).FullName!, [VeinQuery.Needs<T>()], [],
            static (w, id) => w.Has<T>(id));
    }
    private static class Q<T, M1> where T : struct, IVeinComponent<T> where M1 : struct, IIdentityTag
    {
        public static readonly VeinQuery Of = new(typeof(T).FullName + "|#" + typeof(M1).FullName,
            [VeinQuery.Needs<T>(), VeinQuery.Needs<M1>()], [],
            static (w, id) => w.Has<T>(id) && w.MarkedAs<M1>(id));
    }
    private static class Q<T, M1, M2> where T : struct, IVeinComponent<T>
        where M1 : struct, IIdentityTag where M2 : struct, IIdentityTag
    {
        public static readonly VeinQuery Of = new(typeof(T).FullName + "|#" + typeof(M1).FullName + "|#" + typeof(M2).FullName,
            [VeinQuery.Needs<T>(), VeinQuery.Needs<M1>(), VeinQuery.Needs<M2>()], [],
            static (w, id) => w.Has<T>(id) && w.MarkedAs<M1>(id) && w.MarkedAs<M2>(id));
    }
    private static class Q<T, M1, M2, M3> where T : struct, IVeinComponent<T>
        where M1 : struct, IIdentityTag where M2 : struct, IIdentityTag where M3 : struct, IIdentityTag
    {
        public static readonly VeinQuery Of = new(
            typeof(T).FullName + "|#" + typeof(M1).FullName + "|#" + typeof(M2).FullName + "|#" + typeof(M3).FullName,
            [VeinQuery.Needs<T>(), VeinQuery.Needs<M1>(), VeinQuery.Needs<M2>(), VeinQuery.Needs<M3>()], [],
            static (w, id) => w.Has<T>(id) && w.MarkedAs<M1>(id) && w.MarkedAs<M2>(id) && w.MarkedAs<M3>(id));
    }

    // ---- the fold rule ---------------------------------------------------

    private interface IBucket
    {
        void Commit(VeinWorld world);
        Type Component { get; }
        int Count { get; }
        List<(Vein.Compiler.Ir.WriteClash.Clash Clash, VeinUnit Second)> Clashes { get; }
    }

    /// Contributions to one component type this phase. Fully typed: the tuples hold `T`, not an
    /// interface, so nothing boxes between an activation and the fold.
    private sealed class Bucket<T>(VeinWorld world) : IBucket where T : struct, IVeinComponent<T>
    {
        /// This commit's contributions as RUNS, in the order they arrived: a tray's list handed over whole (P4 —
        /// emptying 100,000 contributions out of the trays one by one was main-thread time the workers waited
        /// on), or the direct ones gathered in a list of the bucket's own. Folded in that order, as one list.
        private readonly List<List<(int Entity, T Snapshot, T Current, VeinUnit? Unit)>> _runs = new();
        /// The direct run being filled; a handed-over run closes it, so order between the two is kept.
        private List<(int Entity, T Snapshot, T Current, VeinUnit? Unit)>? _open;
        /// Emptied runs, to hand out again rather than allocate.
        private readonly Stack<List<(int Entity, T Snapshot, T Current, VeinUnit? Unit)>> _spare = new();

        // The commit's working space — the bucket's OWN arrays, grown and kept, nothing per entity.
        //
        // Each entity used to have its own small list here, made when the shape was attached — the list a destroyed
        // entity had to be forgotten from, by every bucket, at every destroy. Kept, it made every frame of a long
        // game a little slower than the last (Vein Cards: 0.2 ms → 5 ms in 12,000 frames). With nothing per
        // entity, that cannot happen, and a destroy no longer visits every component type. (It was also suspected
        // of the folds running slower in parallel than alone; it was not that — docs/PERF.md.)
        private readonly Dictionary<int, int> _slotOf = new();   // entity → its slot, this commit
        /// The entities contributed to THIS commit, in the order first contributed — the only ones it visits.
        private readonly List<int> _dirty = new();
        private int[] _slots = Array.Empty<int>();                       // each contribution's slot, in arrival order
        private int[] _ends = new int[Pad + 2];                          // where each slot ends in _sorted
        private (T Snapshot, T Current)[] _sorted = Array.Empty<(T, T)>();   // grouped by slot, arrival order kept
        private VeinUnit?[] _units = Array.Empty<VeinUnit?>();              // who made each of _sorted

        /// What this commit's fold found two shards disagreeing about (WriteClash), and the second writer.
        public List<(Vein.Compiler.Ir.WriteClash.Clash Clash, VeinUnit Second)> Clashes { get; } = new();

        /// `_ends` is written once per contribution; its first Pad ints keep it off a cache line another
        /// bucket's array may share.
        private const int Pad = 16;

        public int Count { get; private set; }

        public Type Component => typeof(T);

        public void Add(int entity, T snapshot, T current, VeinUnit? unit)
        {
            if (_open is null) Arrive(_open = Rent());
            _open.Add((entity, snapshot, current, unit));
            Count++;
        }

        /// A tray's contributions, taken whole; the tray gets an empty list back. On the main thread, as every
        /// tray is emptied there.
        public List<(int Entity, T Snapshot, T Current, VeinUnit? Unit)> Hand(List<(int Entity, T Snapshot, T Current, VeinUnit? Unit)> items)
        {
            _open = null;
            Arrive(items);
            Count += items.Count;
            return Rent();
        }

        private void Arrive(List<(int Entity, T Snapshot, T Current, VeinUnit? Unit)> run)
        {
            // The first contribution since the last commit puts this bucket on the world's touched list.
            if (_runs.Count == 0) world._touched.Add(this);
            _runs.Add(run);
        }

        private List<(int Entity, T Snapshot, T Current, VeinUnit? Unit)> Rent() => _spare.Count > 0 ? _spare.Pop() : new();

        public void Commit(VeinWorld world)
        {
            if (_runs.Count == 0) return;

            // Group by entity in two passes (a counting sort), keeping each entity's contributions in the order
            // they arrived. Scanning the contributions once per entity instead is quadratic in the entity count
            // — precisely the axis a compiled backend exists to make large.
            _slotOf.Clear();
            _dirty.Clear();
            if (_slots.Length < Count) _slots = new int[Math.Max(Count, _slots.Length * 2)];
            int n = 0;
            foreach (var run in _runs)
                foreach (var (entity, _, _, _) in run)
                {
                    if (!_slotOf.TryGetValue(entity, out int slot))
                    {
                        _slotOf[entity] = slot = _dirty.Count;
                        _dirty.Add(entity);
                        if (_ends.Length < Pad + slot + 1) Array.Resize(ref _ends, (Pad + slot + 1) * 2);
                        _ends[Pad + slot] = 0;
                    }
                    _slots[n++] = slot;
                    _ends[Pad + slot]++;
                }
            // Counts into starts...
            for (int s = 0, at = 0; s < _dirty.Count; s++)
            {
                int count = _ends[Pad + s];
                _ends[Pad + s] = at;
                at += count;
            }
            if (_sorted.Length < n) { _sorted = new (T, T)[Math.Max(n, _sorted.Length * 2)]; _units = new VeinUnit?[_sorted.Length]; }
            n = 0;
            // ...and each start moves to its end as its slot fills: slot s is then [end of s - 1, _ends[s]).
            foreach (var run in _runs)
                foreach (var (_, snap, cur, unit) in run)
                {
                    int at = _ends[Pad + _slots[n++]]++;
                    _sorted[at] = (snap, cur);
                    _units[at] = unit;
                }

            // Straight to the STORE, not through `Secs`, and this is the hot path — it runs once per
            // entity per component per frame, for the life of the program.
            //
            // `Secs.Has` + `Secs.Get` + `Secs.Add` is four locked lookups where `TryGet` + `Add` is two:
            // each `Secs` call takes a ConcurrentDictionary lookup by Type, a ReaderWriterLockSlim and a
            // Dictionary<int,int>, and `Secs.Add` repeats the `Has` internally to decide added-vs-changed.
            //
            // Skipping `Secs.Add` also skips the tracker event it reports. That queue is a ConcurrentBag
            // drained only by `Secs.Reset()` or the SECS `World` tick, and VeinWorld runs neither — so
            // every fold write grew it, for the whole run. Nothing could ever read it: component-change
            // callbacks are a SECS feature and VeinScript has no syntax that subscribes to one.
            //
            // Attach/Detach deliberately stay on the tracked `Secs` path. They are structural, rare, and
            // outside the frame loop, and keeping them there leaves an engine-side listener working.
            for (int s = 0; s < _dirty.Count; s++)
            {
                int from = s == 0 ? 0 : _ends[Pad + s - 1], to = _ends[Pad + s];
                if (world._secs.Store.TryGet<T>(_dirty[s], out var committed))
                {
                    // Static abstract dispatch: no boxing, no virtual call through an instance.
                    var span = new ReadOnlySpan<(T Snapshot, T Current)>(_sorted, from, to - from);
                    world._secs.Store.Add(_dirty[s], T.Fold(committed!, span));
                    // Two shards that disagree about an unfolded field (WriteClash) — only an identity two
                    // contributions reached can have one, so the usual single writer costs nothing here.
                    if (to - from > 1) T.Clashes(_dirty[s], span, new ReadOnlySpan<VeinUnit?>(_units, from, to - from), Clashes);
                }
            }
            foreach (var run in _runs) { run.Clear(); _spare.Push(run); }
            _runs.Clear();
            _open = null;
            Count = 0;
        }
    }

    /// Concurrent: a worker's first contribution to a type makes its bucket (P4).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Type, IBucket> _buckets = new();

    /// The buckets contributed to since the last commit — the only ones a commit visits. A commit runs after EVERY
    /// event, and visiting every component type each time made a message cost more the bigger the program: with
    /// 200 shapes and 10,000 messages a frame, two million visits to empty buckets (docs/PERF.md).
    private readonly List<IBucket> _touched = new();

    private Bucket<T> Of<T>() where T : struct, IVeinComponent<T>
    {
        if (!_buckets.TryGetValue(typeof(T), out var b)) b = _buckets.GetOrAdd(typeof(T), static (_, w) => new Bucket<T>(w), this);
        return (Bucket<T>)b;
    }

    /// Record what one activation did to one component: the snapshot it copied on entry, and the value
    /// it mutated. Keeping both is what lets a `folds sum` field contribute its DELTA rather than its
    /// absolute value — the distinction that makes `hp -= 1` from two shards mean `hp − 2`, not `2·hp − 2`.
    public void Contribute<T>(int entity, T snapshot, T current) where T : struct, IVeinComponent<T>
    {
        if (T.Same(snapshot, current)) return;   // changed nothing: no effect at the commit, so no cost there (Same)
        if (TrayNow is { } tray) tray.StagedFor(Of<T>()).Items.Add((entity, snapshot, current, Unit));
        else Of<T>().Add(entity, snapshot, current, Unit);
    }

    // ---- lending: a unit's own writes, seen by the fn or SF it calls ------------------------------------------
    //
    // A binding works on its own copy of a component and contributes it when it ends. A fn or SF it calls that
    // binds the SAME identity's component used to read the committed value, so `a.Pos.x = 5  do peek(a)` showed
    // the old x in compiled code and the new one in the interpreter, whose bindings of one identity share their
    // pending writes (EntityStore.Write). Now the caller LENDS its working copies for the call: the callee's
    // bindings start from them (Bind) and hand their result back into them (Settle) instead of contributing, and
    // the caller takes them back. Only calls into code that binds anything lend, so a `sin` costs nothing.
    // Found by VeinTera (VEIN_NOTES 5).

    public int LentCount => L.Lent.Count;

    public void Lend<T>(int entity, T value) where T : struct, IVeinComponent<T> => L.Lent.Add((entity, typeof(T), value));

    /// Lend inside an expression (a fn call): passes `mark` through, so the lends chain in one expression.
    public int Lend<T>(int entity, T value, int mark) where T : struct, IVeinComponent<T>
    {
        L.Lent.Add((entity, typeof(T), value));
        return mark;
    }

    /// What the callee left in the copy lent at `index`.
    public T Lent<T>(int index) where T : struct, IVeinComponent<T> => (T)L.Lent[index].Value;

    public void Unlend(int mark)
    {
        var lent = L.Lent;
        lent.RemoveRange(mark, lent.Count - mark);
    }

    public TResult Unlend<TResult>(int mark, TResult result)
    {
        Unlend(mark);
        return result;
    }

    // A fn call inside an expression takes its lent copies BACK as `do sf(…)` does: what the fn wrote into the
    // caller's open bindings is in them after the call, so `reach(e, …)` that moves `e` and answers "arrived" moves
    // it in compiled code too. Without this the caller's own copy — unchanged — was contributed after the call and
    // overwrote the fn's write: the interpreter, whose bindings of one identity share their writes, moved the crow,
    // compiled code left it where it was (VeinGenesis, farm.Pests). Arguments run left to right, so `mark` is
    // taken, the copies are lent, the fn runs, and only then are they read back here.
    public TResult Back<TResult, T1>(int mark, TResult result, ref T1 c1)
        where T1 : struct, IVeinComponent<T1>
    {
        c1 = Lent<T1>(mark);
        Unlend(mark);
        return result;
    }

    public TResult Back<TResult, T1, T2>(int mark, TResult result, ref T1 c1, ref T2 c2)
        where T1 : struct, IVeinComponent<T1> where T2 : struct, IVeinComponent<T2>
    {
        c1 = Lent<T1>(mark);
        c2 = Lent<T2>(mark + 1);
        Unlend(mark);
        return result;
    }

    public TResult Back<TResult, T1, T2, T3>(int mark, TResult result, ref T1 c1, ref T2 c2, ref T3 c3)
        where T1 : struct, IVeinComponent<T1> where T2 : struct, IVeinComponent<T2> where T3 : struct, IVeinComponent<T3>
    {
        c1 = Lent<T1>(mark);
        c2 = Lent<T2>(mark + 1);
        c3 = Lent<T3>(mark + 2);
        Unlend(mark);
        return result;
    }

    public TResult Back<TResult, T1, T2, T3, T4>(int mark, TResult result, ref T1 c1, ref T2 c2, ref T3 c3, ref T4 c4)
        where T1 : struct, IVeinComponent<T1> where T2 : struct, IVeinComponent<T2>
        where T3 : struct, IVeinComponent<T3> where T4 : struct, IVeinComponent<T4>
    {
        c1 = Lent<T1>(mark);
        c2 = Lent<T2>(mark + 1);
        c3 = Lent<T3>(mark + 2);
        c4 = Lent<T4>(mark + 3);
        Unlend(mark);
        return result;
    }

    /// A binding inside a fn or SF: the caller's working copy when it lent one, else the committed value.
    public T Bind<T>(int entity) where T : struct, IVeinComponent<T>
    {
        var lent = L.Lent;
        for (int i = lent.Count - 1; i >= 0; i--)
            if (lent[i].Entity == entity && lent[i].Type == typeof(T)) return (T)lent[i].Value;
        return Get<T>(entity);
    }

    /// The end of such a binding: back into the caller's copy when it lent one, else an ordinary contribution.
    public void Settle<T>(int entity, T snapshot, T current) where T : struct, IVeinComponent<T>
    {
        var lent = L.Lent;
        bool back = false;
        for (int i = lent.Count - 1; i >= 0; i--)
            if (lent[i].Entity == entity && lent[i].Type == typeof(T)) { lent[i] = (entity, typeof(T), current); back = true; }
        if (!back) Contribute(entity, snapshot, current);
    }

    // ---- trays (the multithreading plan, P2) ---------------------------------------------------------------
    //
    // With Threads above one, the units of a phase (or the handlers of one event) are cut into runs of
    // neighbours, and everything a run sends OUT goes on its own tray instead of into the shared lists: fold
    // contributions, deferred changes, emits, prints and error lines, a quit. When the phase is over the trays
    // are emptied into the real lists in RUN order — which is unit order — and the commit runs as it always has.
    //
    // Run one after another, that changes nothing, and that is the point: it is the proof, made where a
    // difference is easy to find, that the runs may go to workers at once (P4: phases, P5: one event's
    // handlers) and still give the same world, the same queue and the same output, byte for byte —
    // check-backend runs every program at one thread and at four and diffs them. Nothing a unit can READ comes
    // from these lists, so holding its writes until the phase ends is invisible to it (RULES 11–13: no unit
    // sees another's changes before the commit anyway).

    private enum OpKind : byte { Defer, Emit, Out, Err, Quit, Sound, Observe }

    /// One thing a unit sent out, in the order it sent it. `Payload` is the command, the event's payload, or the
    /// quit's code; `Line` the emitting statement's line (or a sound's volume, as bits).
    private readonly record struct TrayOp(OpKind Kind, string? Text, object? Payload, VeinUnit? Site, long Line);

    private interface IStaged { void Replay(); }

    /// One tray's contributions to one component type, kept typed so nothing boxes.
    private sealed class Staged<T>(Bucket<T> bucket) : IStaged where T : struct, IVeinComponent<T>
    {
        public List<(int Entity, T Snapshot, T Current, VeinUnit? Unit)> Items = new();
        public void Replay() => Items = bucket.Hand(Items);   // handed over whole, not copied
    }

    private sealed class Tray
    {
        public readonly List<TrayOp> Ops = new();
        /// The component types contributed to, in the order first contributed — each staged list once.
        private readonly List<IStaged> _staged = new();
        private readonly Dictionary<object, IStaged> _byBucket = new(ReferenceEqualityComparer.Instance);
        private object? _lastBucket;
        private IStaged? _last;

        public Staged<T> StagedFor<T>(Bucket<T> bucket) where T : struct, IVeinComponent<T>
        {
            // A unit writes one shape over and over, so the last one answers almost every time.
            if (!ReferenceEquals(_lastBucket, bucket))
            {
                if (!_byBucket.TryGetValue(bucket, out var found)) _byBucket[bucket] = found = new Staged<T>(bucket);
                _lastBucket = bucket;
                _last = found;
            }
            var staged = (Staged<T>)_last!;
            if (staged.Items.Count == 0) _staged.Add(staged);
            return staged;
        }

        public void Replay(VeinWorld world)
        {
            foreach (var s in _staged) s.Replay();
            _staged.Clear();
            foreach (var op in Ops) world.Apply(op);
            Ops.Clear();
        }
    }

    // ---- lanes: what each worker keeps of its own (P4) ----------------------------------------------------
    //
    // A unit's code reads and writes a few things about ITSELF as it runs: its tray, which unit it is, the line
    // it is on, the shard it sends from, and those of the units outside it. One lane holds them for the main
    // thread; while a phase is shared, each worker has its own, and `Unit`, `Line` and `Sender` answer from the
    // lane of the thread asking. Two workers writing one `Line` would make a fault name another unit's line.

    private sealed class Lane
    {
        public Tray? Tray;
        public VeinUnit? Unit;
        /// The working copies a unit has lent to the fn or SF it is calling (Lend): innermost last.
        public readonly List<(int Entity, Type Type, object Value)> Lent = new();
        public long Line;
        public VeinSystem? Sender;
        public readonly Stack<VeinSystem?> OuterSystems = new();
        public readonly Stack<long> OuterLines = new();
    }

    private readonly Lane _main = new();
    private readonly List<Lane> _workerLanes = new();
    [ThreadStatic] private static Lane? t_lane;
    /// True while workers run a phase: the lane is then the asking thread's own.
    private volatile bool _shared;
    private Lane L => _shared && t_lane is { } lane ? lane : _main;

    /// The tray of the run in progress on this thread; null outside one (one thread, a host's call, a commit),
    /// where everything goes straight through.
    private Tray? TrayNow { get => L.Tray; set => L.Tray = value; }
    private readonly List<Tray> _trays = new();
    /// Trays handed out and not yet emptied — those from `mark` up belong to the phase or event in progress.
    private int _trayCount;

    /// Where the trays of a phase or an event start. A phase that starts inside a running unit — only a host
    /// hook can do that — first empties every tray so far, in order: what it did before there were trays.
    private int BeginTrays(out Tray? suspended)
    {
        suspended = TrayNow;
        if (suspended is not null)
        {
            for (int i = 0; i < _trayCount; i++) _trays[i].Replay(this);
            TrayNow = null;
        }
        return _trayCount;
    }

    private void EndTrays(int mark, Tray? suspended)
    {
        for (int i = mark; i < _trayCount; i++) _trays[i].Replay(this);
        _trayCount = mark;
        if (suspended is not null) TrayNow = suspended;
    }

    private Tray NextTray()
    {
        if (_trayCount == _trays.Count) _trays.Add(new Tray());
        return _trays[_trayCount++];
    }

    /// How many workers a phase, or one event's handlers, is shared across. One — the default — runs every unit
    /// straight through, as before trays, and costs nothing. Above one, the units are cut into that many runs of
    /// NEIGHBOURS, each on its own tray: a run's tray is already in unit order, so emptying the trays in run order
    /// is unit order, and one tray per worker is enough rather than one per unit. (Copying every contribution of
    /// 100,000 activations through a tray of its own made a frame 40% slower — docs/PERF.md.)
    public int Threads { get; set; } = 1;

    /// The fewest shareable shards a phase, or events a batch, needs before it goes to the workers. Starting
    /// them costs tens of microseconds; a phase of a dozen shards is done sooner on one thread (VeinFarm ran
    /// 10% slower at eight threads than at one). Below it, the phase runs straight through, the events one by
    /// one — the same answers either way. check-backend sets it to 1, so small programs still test the workers.
    public int ShareFrom { get; set; } = 64;

    /// The systems that have a block in one phase, in registration order, and how a shared phase is cut into runs
    /// — worked out once and kept until a mute changes or Threads does, not every frame: walking 10,000 shards to
    /// ask each its mute and its lane cost 3 ms a frame in cache misses alone (docs/PERF.md).
    private sealed class PhaseSystems
    {
        public readonly List<VeinSystem> Systems = new();
        public int PlannedAt = -1, PlannedFor;
        /// The unmuted systems, and the runs over them in system order: `Shared` runs go to workers; a serial
        /// system is a run of its own, on this thread.
        public VeinSystem[] Units = Array.Empty<VeinSystem>();
        public (int From, int To, bool Shared)[] Runs = Array.Empty<(int, int, bool)>();
        public int SharedUnits;
    }

    /// Moves whenever who is muted might have changed — a system muted by name, a mark muted, a system's marks.
    private int _muteVersion;

    private void Plan(PhaseSystems phase, Func<VeinSystem, bool> shareable)
    {
        var units = new List<VeinSystem>(phase.Systems.Count);
        foreach (var s in phase.Systems) if (!IsMuted(s)) units.Add(s);
        // Each stretch of neighbours that may share is cut so each worker gets about four runs of it (a slow run
        // then does not hold the others up); each serial system is a run of its own.
        int shared = 0;
        var runs = new List<(int From, int To, bool Shared)>();
        for (int i = 0; i < units.Count;)
        {
            if (!shareable(units[i])) { runs.Add((i, i + 1, false)); i++; continue; }
            int end = i;
            while (end < units.Count && shareable(units[end])) end++;
            shared += end - i;
            int size = Math.Max(1, (end - i + Threads * 4 - 1) / (Threads * 4));
            for (; i < end; i += size) runs.Add((i, Math.Min(end, i + size), true));
        }
        phase.Units = units.ToArray();
        phase.Runs = runs.ToArray();
        phase.SharedUnits = shared;
        phase.PlannedAt = _muteVersion;
        phase.PlannedFor = Threads;
    }

    /// One phase of every unmuted system, in registration order — at one thread, straight through; above, each
    /// stretch of systems that may share it (`shareable`, the compiler's lane, Ir/Lanes.cs) on the workers
    /// together, and each serial system here, alone, IN ITS PLACE: after every system before it has finished and
    /// before any after it starts. Every run has its tray, and the trays empty in system order.
    ///
    /// In its place, not after the workers: a serial system may change a list in place that a later one reads
    /// (a list in a payload is shared by the sender and every hearer), and run after the workers, the reader would
    /// have read it before the change that one thread makes first.
    private void Phase(PhaseSystems phase, Func<VeinSystem, bool> shareable, Action<VeinSystem> run)
    {
        if (Threads <= 1)
        {
            foreach (var s in phase.Systems) if (!IsMuted(s)) run(s);
            return;
        }
        // Mutes change only at a commit, so who runs is known before anyone does.
        if (phase.PlannedAt != _muteVersion || phase.PlannedFor != Threads) Plan(phase, shareable);
        var units = phase.Units;
        var runs = phase.Runs;
        if (phase.SharedUnits < ShareFrom)   // too little to share: straight through, as at one thread
        {
            foreach (var s in units) run(s);
            return;
        }

        var trays = Array.Empty<Tray>();
        int mark = BeginTrays(out var suspended);
        try
        {
            if (suspended is not null)   // inside a unit (a host hook): straight through, as before trays
            {
                foreach (var s in units) run(s);
                return;
            }
            trays = new Tray[runs.Length];
            for (int k = 0; k < runs.Length; k++) trays[k] = NextTray();   // handed out in system order

            for (int k = 0; k < runs.Length;)
            {
                if (!runs[k].Shared)
                {
                    RunHere(k);
                    k++;
                    continue;
                }
                int end = k, count = 0;
                for (; end < runs.Length && runs[end].Shared; end++) count += runs[end].To - runs[end].From;
                if (count < ShareFrom) for (int r = k; r < end; r++) RunHere(r);   // a short stretch: here
                else Share(k, end);
                k = end;
            }
        }
        finally { EndTrays(mark, suspended); }

        void RunHere(int k)
        {
            var outer = TrayNow;
            TrayNow = trays[k];
            try { for (int i = runs[k].From; i < runs[k].To; i++) run(units[i]); }
            finally { TrayNow = outer; }
        }

        void Share(int from, int to)
        {
            while (_workerLanes.Count < to - from) _workerLanes.Add(new Lane());
            _shared = true;
            try
            {
                Parallel.For(from, to, new ParallelOptions { MaxDegreeOfParallelism = Threads }, k =>
                {
                    var lane = _workerLanes[k - from];
                    lane.Tray = trays[k];
                    var outer = t_lane;
                    t_lane = lane;
                    try { for (int i = runs[k].From; i < runs[k].To; i++) run(units[i]); }
                    finally { t_lane = outer; lane.Tray = null; }
                });
            }
            finally { _shared = false; }
        }
    }

    /// What a tray holds, put where it would have gone at once.
    private void Apply(in TrayOp op)
    {
        switch (op.Kind)
        {
            case OpKind.Defer: _commands.Add((Action)op.Payload!); break;
            case OpKind.Emit: _events.Enqueue((op.Text!, op.Payload!, op.Site, op.Line)); break;
            case OpKind.Out: Out.WriteLine(op.Text); break;
            case OpKind.Err: Err.WriteLine(op.Text); break;
            case OpKind.Quit: QuitNow((int)op.Line, op.Text!); break;
            case OpKind.Sound: Sound?.Invoke(op.Text!, BitConverter.Int64BitsToDouble(op.Line)); break;
            case OpKind.Observe: Observed?.Invoke(op.Text!, op.Payload!); break;
        }
    }

    /// A line for Err — on the running unit's tray when there is one, so it stays in order with its prints.
    private void ErrLine(string text)
    {
        if (TrayNow is { } tray) tray.Ops.Add(new TrayOp(OpKind.Err, text, null, null, 0));
        else Err.WriteLine(text);
    }

    /// Clashes already said (WriteClash.Key): once for the run, not once a frame.
    private readonly HashSet<string> _clashesSaid = new(StringComparer.Ordinal);

    /// WriteClash, as Interp.ReportClashes: the buckets folded each on its own (on workers, perhaps), so what they
    /// found is put in the one order both runtimes report in, then raised at the second writer's unit.
    private void ReportClashes(IBucket[] touched)
    {
        List<(Vein.Compiler.Ir.WriteClash.Clash Clash, VeinUnit Second)>? found = null;
        foreach (var b in touched)
            if (b.Clashes.Count > 0) { (found ??= new()).AddRange(b.Clashes); b.Clashes.Clear(); }
        if (found is null) return;
        foreach (var (clash, second) in Vein.Compiler.Ir.WriteClash.InOrder(found, c => c.Clash))
        {
            if (!_clashesSaid.Add(Vein.Compiler.Ir.WriteClash.Key(clash))) continue;
            string message = $"{second.Where}: {Vein.Compiler.Ir.WriteClash.Describe(clash)}";
            if (Diagnose is { } raise) raise(2, message, second);
            else { Faulted = true; ErrLine($"(error: {message})"); }
        }
    }

    /// How many contributions a commit needs before its folds go to workers.
    private const int ParallelFoldAt = 4096;

    /// The one point in a phase where the world changes: folds reconcile every contribution first, then
    /// the queued structural commands apply on top of the reconciled state.
    public void Commit()
    {
        if (_touched.Count > 0)
        {
            var touched = _touched.ToArray();
            _touched.Clear();
            // Each type's fold is its own — its contributions, its store bucket (locked per type) — so with
            // workers to spare they fold at once. Only for a commit worth it: one runs after EVERY event, and
            // starting workers for a handful of contributions costs more than folding them here.
            int work = 0;
            foreach (var b in touched) work += b.Count;
            if (Threads > 1 && touched.Length > 1 && work >= ParallelFoldAt)
                Parallel.For(0, touched.Length, new ParallelOptions { MaxDegreeOfParallelism = Threads }, i => touched[i].Commit(this));
            else if (Profiling)
                foreach (var b in touched) Profiled("(commit: fold)", b.GetType().GenericTypeArguments.FirstOrDefault()?.Name ?? "?", () => b.Commit(this));
            else
                foreach (var b in touched) b.Commit(this);
            if (Profiling) Profiled("(commit: clashes)", "", () => ReportClashes(touched));
            else ReportClashes(touched);
            if (Places is { } places)
                foreach (var b in touched)
                    if (PlaceTypes.Contains(b.Component)) { places.Moved(); break; }
        }

        if (_commands.Count == 0) return;
        var pending = _commands.ToList();
        _commands.Clear();
        if (Profiling) Profiled("(commit: structure)", "", () => { foreach (var change in pending) change(); });
        else foreach (var change in pending) change();
    }

    // ---- the frame -------------------------------------------------------

    private readonly List<VeinSystem> _systems = new();
    private readonly PhaseSystems _onces = new(), _ticks = new(), _settleds = new();

    /// Whether the system's class has its own `phase()` — the emitter overrides only the phases a shard declares.
    private static bool Declares(VeinSystem system, string phase) =>
        system.GetType().GetMethod(phase, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance, Type.EmptyTypes)?.DeclaringType != typeof(VeinSystem);

    /// Each system by the key `mute` names it with — `Author.Bundle.Name`, from the shard's `@key`.
    private readonly Dictionary<string, VeinSystem> _byKey = new(StringComparer.Ordinal);

    public void Register(VeinSystem system, string? key = null, params string[] marks)
    {
        system.Attach(this);
        _systems.Add(system);
        // Each phase visits only the systems that have a block in it: 10,000 shards with no `settled` were 10,000
        // empty calls a frame — and, sharing the phase across workers, 10,000 serial runs (docs/PERF.md).
        if (Declares(system, nameof(VeinSystem.Once))) _onces.Systems.Add(system);
        if (Declares(system, nameof(VeinSystem.Tick))) _ticks.Systems.Add(system);
        if (Declares(system, nameof(VeinSystem.Settled))) _settleds.Systems.Add(system);
        system.Key = key;
        if (key is not null) _byKey[key] = system;
        system.Marks.UnionWith(marks);   // `shard X #M` — the marks it starts out carrying (D20)
        system.Subscribe();
    }

    /// `mute X` / `unmute X` (D18). Deferred to the commit, as `Interp` queues it: the system still
    /// finishes the event or phase in progress, so which of the two is registered first never matters.
    public void Mute(string key, bool mute)
    {
        if (_byKey.TryGetValue(key, out var system)) Defer(() => { system.Muted = mute; _muteVersion++; });
    }

    /// Marks under a standing `mute #M` (D20): any system carrying one is silent, whenever it got it.
    private readonly HashSet<string> _mutedMarks = new(StringComparer.Ordinal);

    /// `mute #M` / `unmute #M` (D20), deferred like `Mute`.
    public void MuteMark(string mark, bool mute) =>
        Defer(() => { if (mute) _mutedMarks.Add(mark); else _mutedMarks.Remove(mark); _muteVersion++; });

    /// `mark !X #M` / `unmark !X #M` (D20), deferred like `Mute`.
    public void MarkShard(string key, string mark, bool add)
    {
        if (_byKey.TryGetValue(key, out var system))
            Defer(() => { if (add) system.Marks.Add(mark); else system.Marks.Remove(mark); _muteVersion++; });
    }

    /// `secret opens #M` (D37), Interp's twin: vein.keys beside the project (or VEIN_KEYS), read on the first ask and
    /// compared in constant time. The secret is never in the generated program — only the mark's name is.
    public bool Opens(string mark, string? secret) =>
        (_keys ??= Vein.Compiler.Project.KeysFile.Load(BaseDirectory is { Length: > 0 } b ? b : Directory.GetCurrentDirectory()))
            .Opens(mark, secret);
    private Vein.Compiler.Project.KeysFile? _keys;

    /// `!S.name` (D28): a setting of a system, read as it stands.
    public T ShardSetting<T>(string key, string name) =>
        _byKey.TryGetValue(key, out var system) && system.GetSetting(name) is T value ? value : default!;

    /// `!S.name = v` (D28), deferred like `Mute`.
    public void SetShardSetting(string key, string name, object? value)
    {
        if (_byKey.TryGetValue(key, out var system)) Defer(() => system.SetSetting(name, value));
    }

    /// Interp.IsMuted, line for line: muted by name, or carrying a muted mark.
    private bool IsMuted(VeinSystem s) => s.Muted || (_mutedMarks.Count > 0 && s.Marks.Overlaps(_mutedMarks));

    // ---- carrying a running world across an edit (Vein.Hosting's state-keeping reload) -----------------

    /// Start WITHOUT `Once` — Interp.Resume's counterpart: a host restores the identities, shard state and
    /// mutes it saved from the previous version of the program, so nothing made at start is made twice.
    public void Resume()
    {
        Commit();
        Compose?.Invoke();
    }

    /// Spawn the identity with exactly this id (EntityStore.SpawnAt): ids below it not handed out yet are
    /// consumed, the way Destroy consumes a pooled id, so they are never reused.
    public int SpawnAt(int id)
    {
        int got;
        while ((got = Spawn()) < id)
        {
            _alive.Remove(got);
            _secs.DestroyEntity(got);
            _secs.CreateEntity();   // take the pooled id back and drop it — see Destroy
        }
        return got;
    }

    /// Each system by its key (`Author.Bundle.Name`) — a host reads and writes their `var`s (public fields
    /// of the generated shard classes) across a reload.
    public IReadOnlyDictionary<string, VeinSystem> Systems => _byKey;

    /// Systems silenced by their own `mute Name` (not by a muted mark) — Interp.ShardsMutedByName.
    public IReadOnlyList<string> ShardsMutedByName => _byKey.Where(kv => kv.Value.Muted).Select(kv => kv.Key).ToList();

    /// Put back what was muted, immediately — Interp.RestoreMutes.
    public void RestoreMutes(IEnumerable<string> marks, IEnumerable<string> keys)
    {
        _mutedMarks.UnionWith(marks);
        foreach (string key in keys) if (_byKey.TryGetValue(key, out var system)) system.Muted = true;
        _muteVersion++;
    }

    /// `run once` builds the world before anything else, so a query in a later phase finds it.
    /// The transform hierarchy's composition pass, when the program has one (RULES 13c).
    ///
    /// A hook rather than a `VeinSystem`, because it has to run BETWEEN the tick commit and `settled` and
    /// a system has no such phase. That ordering is the point: collision runs in `settled` precisely
    /// because positions are written during the tick and reconciled at its end, so composing after it
    /// would hand every collision pass a stale `$World` — a one-frame lag, invisible at 60fps and wrong
    /// at every speed.
    ///
    /// Set by generated code, which is the only thing that knows whether `Position`, `Parent` and
    /// `World` exist as types in this program. Null for a program with no positions, which then pays
    /// nothing.
    public Action? Compose;

    /// The frame clock, when the program hears one (`*Vein.Time.Clock.@Ticked`).
    ///
    /// A hook for the same reason `Compose` is one: the payload is a type the generated code declares
    /// and this runtime has never heard of. Set by generated code when the program declares `Ticked`,
    /// null otherwise, so a program that does not hear the clock pays nothing.
    ///
    /// Fired synchronously before each frame, matching `Interp.RunFrames` — N frames means N ticks, in
    /// both runtimes, or a game that moves on the clock moves differently compiled.
    public Action<int, double>? Ticked;

    /// The clock, as the host gives it before a frame: kept for `each tick as t` (D22), and passed on to a
    /// program that hears @Ticked. A host that never calls it still gives that block a frame number (the
    /// tick count) and the fixed 1/60 step, as the interpreter does.
    public void Clock(int frame, double delta)
    {
        _clockFrame = frame;
        _clockDelta = delta;
        Ticked?.Invoke(frame, delta);
    }

    private int _clockFrame;
    private double _clockDelta;

    /// `t.frame` and `t.delta` in an `each tick as t` block.
    public long FrameNumber => _clockFrame > 0 ? _clockFrame : Tick;
    public double FrameDelta => _clockFrame > 0 ? _clockDelta : 1.0 / 60.0;

    /// `target $T on near(who, r) as x` (D35): the grid both runtimes share (Vein.Compiler.Ir.PlaceGrid). Set by
    /// generated code, the only thing that knows the `Position` and `World` types, and only when the program asks
    /// `near` — any other program pays nothing. `PlaceTypes` are the components whose change moves something.
    public Vein.Compiler.Ir.PlaceGrid? Places { get; set; }
    public HashSet<Type> PlaceTypes { get; } = new();

    private void PlaceChanged<T>()
    {
        if (Places is { } places && PlaceTypes.Contains(typeof(T))) places.Moved();
    }

    /// Every identity within `radius` of `who` that carries T, ascending by id; the caller tests the marks, as for `One`.
    public int[] Near<T>(int who, double radius) where T : struct, IVeinComponent<T>
    {
        if (Places is not { } places) return Array.Empty<int>();
        var found = places.Near(who, radius);
        var result = new List<int>(found.Length);
        foreach (long id in found)
            if (_alive.Contains((int)id) && Has<T>((int)id)) result.Add((int)id);
        return result.ToArray();
    }

    /// `target $T on id as x` (D22): that one identity when it carries T, else nothing — looked at, not
    /// searched for. A struct enumerator, so a lookup in a hot loop allocates nothing.
    public OneEntity One<T>(int id) where T : struct, IVeinComponent<T> => new(id > 0 && Has<T>(id) ? id : 0);

    public readonly struct OneEntity
    {
        private readonly int _id;
        public OneEntity(int id) => _id = id;
        public Enumerator GetEnumerator() => new(_id);

        public struct Enumerator
        {
            private readonly int _id;
            private bool _done;
            public Enumerator(int id) { _id = id; _done = false; }
            public int Current => _id;
            public bool MoveNext()
            {
                if (_done || _id == 0) return false;
                _done = true;
                return true;
            }
        }
    }


    /// `boot`: the program's `start @Event`, queued after `run once` and before the drain — Interp's RunOnce,
    /// FireBoot, Drain — so it is heard after what `run once` emitted and before anything that emitted in turn.
    public void Start(Action? boot = null)
    {
        Phase(_onces, static s => s.ParallelOnce, static s => s.Once());
        Commit();
        Compose?.Invoke();   // so the first `settled` reads a composed world
        boot?.Invoke();
        Drain();   // Interp: RunOnce() then Drain() — events raised at boot are handled before frame 1
    }

    /// One frame, in the order docs/RUNTIME.md §4.1 defines: every tick block contributes, the phase
    /// commits, and only THEN does `settled` run — so a death check reads an hp every system has finished
    /// subtracting from. It commits again afterwards, so a mark made in `settled` is visible to the NEXT
    /// frame rather than to the middle of this one.
    /// Frames run since Start — Interp.Tick's counterpart, which a host reads to number its clock events.
    public int Tick { get; private set; }

    public void Frame()
    {
        if (TakeAnswers()) Drain();   // a request answered since the last frame is heard before this one
        Tick++;
        if (Profiling)
        {
            Phase(_ticks, static s => s.ParallelTick, static s => Profiled(s.Key, "tick", s.Tick));
            Profiled("(commit)", "", Commit);
            Compose?.Invoke();
            Phase(_settleds, static s => s.ParallelSettled, static s => Profiled(s.Key, "settled", s.Settled));
            Profiled("(commit)", "", Commit);
            Drain();
            return;
        }
        Phase(_ticks, static s => s.ParallelTick, static s => s.Tick());
        Commit();
        Compose?.Invoke();   // between the tick commit and `settled` — see the field
        Phase(_settleds, static s => s.ParallelSettled, static s => s.Settled());
        Commit();
        Drain();   // Interp.Frame: events from either phase are handled against a settled world
    }

    // ---- VEIN_PROFILE: where a frame's time goes ----------------------------------------------------------------
    //
    // A crowd test (VeinTera's 100 bot players) needs to know WHICH shard costs what, not only that a frame is slow.
    // With the environment variable VEIN_PROFILE set, every shard's tick and settled, every `hear` (by shard and
    // event) and every commit is timed, and Run prints the costliest when it ends. Off, it costs one bool a frame.
    // Measured on the calling thread: profile with one thread, where the numbers add up to the frame.

    public static readonly bool Profiling = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VEIN_PROFILE"));
    private static readonly Dictionary<string, (double Ms, long Calls)> s_profile = new(StringComparer.Ordinal);

    private static void Profiled(string? key, string what, Action body)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        try { body(); }
        finally
        {
            double ms = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            string name = what == "" ? key ?? "?" : $"{key ?? "?"} {what}";
            lock (s_profile)
            {
                s_profile.TryGetValue(name, out var was);
                s_profile[name] = (was.Ms + ms, was.Calls + 1);
            }
        }
    }

    /// The costliest entries so far, as lines: total ms, share of all measured, calls, ms per call.
    public static IReadOnlyList<string> ProfileReport(int top = 25)
    {
        lock (s_profile)
        {
            double all = s_profile.Values.Sum(v => v.Ms);
            return s_profile.OrderByDescending(kv => kv.Value.Ms).Take(top)
                .Select(kv => $"{kv.Value.Ms,10:F0} ms {100 * kv.Value.Ms / Math.Max(all, 1e-9),5:F1}%  {kv.Value.Calls,8} calls {kv.Value.Ms / Math.Max(kv.Value.Calls, 1),8:F3} ms/call  {kv.Key}")
                .Prepend($"VEIN_PROFILE: {all:F0} ms measured")
                .ToList();
        }
    }

    public void Run(int frames)
    {
        // `every N` keeps the wall clock in a standalone run, as `veinc run`'s timer threads do.
        var wall = System.Diagnostics.Stopwatch.StartNew();
        double last = 0;
        for (int i = 0; i < frames && !Stopped; i++)   // `quit` stops the run, as Interp.RunFrames does
        {
            Clock(i + 1, 1.0 / 60.0);   // before the frame, as Interp.RunFrames does
            Frame();
            if (_every.Count > 0)
            {
                double now = wall.Elapsed.TotalSeconds;
                AdvanceEvery(now - last);
                last = now;
            }
        }
        if (Profiling)
        {
            Err.WriteLine($"VEIN_PROFILE: {Tick} frames in {wall.Elapsed.TotalMilliseconds:F0} ms, {wall.Elapsed.TotalMilliseconds / Math.Max(Tick, 1):F2} ms a frame");
            foreach (var line in ProfileReport()) Err.WriteLine(line);
        }
    }

    // ---- `every N` (Interp.AdvanceEvery / FireEvery, the same rules) ---------------------------------------
    //
    // Defined in real seconds, so not part of a frame: a host steps it with its own clock (CompiledRuntime.Step
    // passes the frame's delta), a standalone run with the wall clock (Run). One firing is the shape of a frame:
    // the block contributes, the phase commits, the events it emitted drain.

    private readonly List<(VeinSystem System, double Seconds, Action Body)> _every = new();
    private readonly List<double> _everyWaited = new();

    /// An `every N` block, registered by its shard's Subscribe in declaration order.
    public void Every(VeinSystem system, double seconds, Action body)
    {
        if (!(seconds > 0)) return;
        _every.Add((system, seconds, body));
        _everyWaited.Add(0);
    }

    /// Let `seconds` pass: each block fires once per whole N elapsed, in declaration order, keeping the
    /// remainder — bounded, so a host that stalls for a minute does not fire a 0.1 s block six hundred times.
    public void AdvanceEvery(double seconds)
    {
        if (!(seconds > 0)) return;
        for (int i = 0; i < _every.Count; i++)
        {
            double n = _every[i].Seconds, waited = _everyWaited[i] + seconds;
            for (int fired = 0; waited >= n && fired < 8 && !Stopped; fired++)
            {
                waited -= n;
                FireEvery(i);
            }
            _everyWaited[i] = Math.Min(waited, n);
        }
    }

    /// Fire every block once — "one turn of the wall clock", as Interp.FireEvery.
    public void FireEvery()
    {
        for (int i = 0; i < _every.Count; i++) FireEvery(i);
    }

    private void FireEvery(int i)
    {
        var (system, _, body) = _every[i];
        if (IsMuted(system)) return;
        body();   // one unit: nothing to share across workers, so no tray
        Commit();
        Drain();
    }

    public void Print(string text)
    {
        if (TrayNow is { } tray) tray.Ops.Add(new TrayOp(OpKind.Out, text, null, null, 0));
        else Out.WriteLine(text);
    }

    // ---- the host's side of the transport events (Interp.HostEvents) ------------------------------
    //
    // `@Print` was the one bridged; `@PlaySound`, `@PrintError` and `@Quit` were refused with a note and
    // compiled to nothing, so a compiled game was silent, and could not end. Each now reaches the host the
    // way the interpreter's does: sound through a hook (AudioOut.Hook there), errors to Err, and quit
    // to an exit code the run loop stops on.

    /// `@PlaySound { source, volume }`. Null — a console run — drops it, as `veinc run` does.
    public Action<string, double>? Sound;
    public void PlaySound(string source, double volume)
    {
        double v = Math.Clamp(double.IsFinite(volume) ? volume : 1.0, 0.0, 1.0);
        if (TrayNow is { } tray) tray.Ops.Add(new TrayOp(OpKind.Sound, source, null, null, BitConverter.DoubleToInt64Bits(v)));
        else Sound?.Invoke(source, v);
    }

    // ---- files: `@ReadFile` / `@WriteFile` (Interp.DoReadFile / DoWriteFile, the same rules) -------------
    //
    // A request is an event and so is its answer; a failure is `@FileMissing` with the reason, never an
    // exception. Synchronous, with the answer QUEUED — heard in the same drain as any other event. The
    // answers reach the program through the hooks the generated program sets for the events it hears.

    /// Where a RELATIVE path is anchored — Interp.BaseDirectory's twin. Null: the process's current folder.
    public string? BaseDirectory { get; set; }

    /// `@FileLoaded { path, text, bytes, tag }`, set by the program when it hears it.
    public Action<string, string, string>? FileLoaded;
    /// `@FileWritten { path, bytes, tag }`.
    public Action<string, long, string>? FileWritten;
    /// `@FileMissing { path, reason, tag }`.
    public Action<string, string, string>? FileMissing;

    private string ResolvePath(string path) =>
        BaseDirectory is { Length: > 0 } b && !Path.IsPathRooted(path) ? Path.GetFullPath(Path.Combine(b, path)) : path;

    /// Interp.ReadFallback's twin: where a relative READ looks when nothing is there under BaseDirectory — the
    /// program's own folder, so a file shipped beside the rules (a level) is read while writes stay put.
    public string? ReadFallback { get; set; }

    private string ResolveRead(string path)
    {
        string resolved = ResolvePath(path);
        if (File.Exists(resolved) || ReadFallback is not { Length: > 0 } fallback || Path.IsPathRooted(path)) return resolved;
        string beside = Path.GetFullPath(Path.Combine(fallback, path));
        return File.Exists(beside) ? beside : resolved;
    }

    public void ReadFile(string path, string tag)
    {
        string text;
        try { text = File.ReadAllText(ResolveRead(path)); }
        catch (Exception ex) { FileMissing?.Invoke(path, ex.Message, tag); return; }
        FileLoaded?.Invoke(path, text, tag);
    }

    public void WriteFile(string path, string text, bool append, string tag)
    {
        try
        {
            string full = ResolvePath(path);
            if (Path.GetDirectoryName(Path.GetFullPath(full)) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            if (append) File.AppendAllText(full, text); else File.WriteAllText(full, text);
        }
        catch (Exception ex) { FileMissing?.Invoke(path, ex.Message, tag); return; }
        FileWritten?.Invoke(path, text.Length, tag);
    }

    // ---- the network: `@Listen` / `@Link` / `@Send` (Interp's rules, carried out by the HOST) ------------
    //
    // The sockets are the host's (Vein.Hosting wires NetBus here); this world only says what the program
    // asked and hears the answers. They arrive on the host's thread between frames, QUEUED like a file's.
    // With no host wired — `veinc emit` run bare — each request says so on Err rather than vanishing.

    /// `@Listen { as, at, key }`, `@Link { name, at, key }`, `@Send { to, text, fast }` — set by a host.
    public Action<string, long, string>? Listening;
    public Action<string, string, string>? Linking;
    public Action<string, string, bool>? Sending;

    public void Listen(string self, long port, string key)
    {
        if (Listening is null) { ErrLine("(@Listen failed: no network here — run this program in a host)"); return; }
        Listening(self, port, key);
    }

    public void Link(string name, string at, string key)
    {
        if (Linking is null) { ErrLine("(@Link failed: no network here — run this program in a host)"); return; }
        Linking(name, at, key);
    }

    public void Send(string to, string text, bool fast)
    {
        if (Sending is null) { ErrLine("(@Send failed: no network here — run this program in a host)"); return; }
        Sending(to, text, fast);
    }

    /// `@Fetch { url, method, body, headers }`: the request runs on a worker, by the interpreter's own NetHttp,
    /// and its answer — `@Fetched { url, status, body }`, or `@Failed { url, reason }` when the service never
    /// replied — waits here until the next frame takes it in, as Interp.DoFetch posts it to its inbox. A
    /// frame never waits on the network. `Fetched`/`Failed` are set by the program when it hears them.
    public Action<string, long, string>? Fetched;
    public Action<string, string>? Failed;
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _answers = new();

    public void Fetch(string url, string method, string body, string headers) =>
        new Thread(() =>
        {
            var r = Vein.Compiler.Ir.NetHttp.Fetch(url, method, body, headers);
            _answers.Enqueue(() =>
            {
                if (r.Error is { } why) Failed?.Invoke(url, why);
                else Fetched?.Invoke(url, r.Status, r.Body);
            });
        })
        { IsBackground = true, Name = "vein-fetch" }.Start();

    /// The answers that arrived since the last frame, turned into queued events. True when there were any.
    private bool TakeAnswers()
    {
        bool any = false;
        while (_answers.TryDequeue(out var answer)) { answer(); any = true; }
        return any;
    }

    /// `@Message { from, text }` and `@Undelivered { to, text }`, set by the program when it hears them.
    public Action<string, string, string>? Message;   // from, text, the sender's address
    public Action<string, string>? Undelivered;

    /// `@PrintError { text }` — stderr unless a host redirects it.
    public TextWriter Err { get; set; } = Console.Error;
    public void PrintError(string text) => ErrLine(text);

    /// `@Quit { code }`: the first code wins, as `Interp`'s `_quitCode ??=` does.
    public int? ExitCode { get; private set; }
    public bool Stopped => ExitCode is not null;
    public Action<int>? Quitting;
    public void Quit(int code)
    {
        string by = Unit is { } u ? $"{u.Shard} ({u.Phase}) at {u.File}:{Line}" : "the host";
        // On a tray, the quit lands when the phase does — in unit order, so the first unit to quit still wins.
        if (TrayNow is { } tray) tray.Ops.Add(new TrayOp(OpKind.Quit, by, null, null, code));
        else QuitNow(code, by);
    }

    private void QuitNow(int code, string by)
    {
        if (ExitCode is not null) return;
        ExitCode = code;
        QuitBy = by;
        // A game that closes itself says nothing — a quit is not an error — so finding WHICH `@Quit` closed
        // it (Vein Cards under Godot, compiled, in 5 runs of 7) meant guessing. Asked for, it is said.
        if (Environment.GetEnvironmentVariable("VEIN_TRACE_QUIT") is { Length: > 0 }) Err.WriteLine($"(quit {code} by {QuitBy}, frame {Tick})");
        Quitting?.Invoke(code);
    }

    /// Who asked to quit — the unit and line, or "the host" — once someone has.
    public string? QuitBy { get; private set; }

    /// What is paused right now — Interp.MutedMarks/MutedShards, for a host'"'"'s debugger.
    public IReadOnlyCollection<string> MutedMarks => _mutedMarks;
    public IReadOnlyList<string> MutedShards => _byKey.Where(kv => IsMuted(kv.Value)).Select(kv => kv.Key).ToList();

    /// Every event as Drain hands it out, by key, with its payload — Interp.Observed'"'"'s counterpart, for a
    /// host that acts on events the program emits for it. Transport events (Print, PlaySound, …) do not
    /// pass through the queue here; they reach the host through the hooks above.
    public Action<string, object>? Observed;

    // ---- the reactive half ------------------------------------------------
    //
    // Mirrors Interp's queue, not a variation on it: emit appends, Drain takes one event at a time,
    // hands it to every subscriber, and COMMITS after each one. The per-event commit is the load-bearing
    // part (docs/RULES.md 12b) — it is what makes "wire it in one event, read it in the next" work, and
    // a drain that committed once at the end would quietly break every program built on that.

    /// Each queued event with where it was emitted — the unit and its line — for DrainCapped to name.
    private readonly Queue<(string Name, object Payload, VeinUnit? Site, long Line)> _events = new();
    /// One `hear`: who owns it, what it runs, and what the drain must know before running it.
    private sealed class Hearer(VeinSystem? owner, Action<object> handler)
    {
        public readonly VeinSystem? Owner = owner;
        public readonly Action<object> Handler = handler;
        /// Its lane (Ir/Lanes.cs), and what it reads, writes and adds to (P6) — null: the event it hears goes alone.
        public bool Shareable;
        public Touches? Access;
        /// `hear @E settled`: after the ordinary hearers, reading the folded payload (docs/PAYLOAD-FOLDS.md).
        public bool Settled;
        /// Its unit — the shard a conflict names as a writer. Null for a host's handler.
        public VeinUnit? Unit;
        /// Its `audience` (D19), asked of the payload before it runs; null admits every sender.
        public Func<object, bool>? Gate;
        /// The order hearers were registered in: canonical order among one shard's hearers, as Interp's.
        public int Order;
        /// D33: its round — each round reads the payload as the round before it folded it (HearRounds).
        public int Round;
    }

    private readonly Dictionary<string, List<Hearer>> _handlers = new(StringComparer.Ordinal);
    private int _hearerCount;

    /// Register a `hear` handler. Called from a system's `Subscribe`, before the first phase runs, so a
    /// `run once` that emits is never racing a handler that has not subscribed yet.
    public void On(string @event, Action<object> handler) => On(@event, null, handler);

    /// The same, owned by `owner`: while it is muted the handler is skipped, and the event is dropped for
    /// it rather than held — Interp's rule.
    public void On(string @event, VeinSystem? owner, Action<object> handler) => On(@event, owner, handler, false);

    /// The same, with its lane (Ir/Lanes.cs): `shareable` lets it run on a worker; `access`, what it reads, writes
    /// and adds to, lets the event it hears join a batch (P6) — no access: alone. `settled`, `unit` and `gate`: a
    /// `hear … settled`, the hearer's unit, and its audience (docs/PAYLOAD-FOLDS.md); `round`, its round (D33).
    public void On(string @event, VeinSystem? owner, Action<object> handler, bool shareable, VeinAccess? access = null,
                   bool settled = false, VeinUnit? unit = null, Func<object, bool>? gate = null, int round = 0)
    {
        if (!_handlers.TryGetValue(@event, out var list)) _handlers[@event] = list = new();
        list.Add(new Hearer(owner, handler)
        {
            Shareable = shareable, Access = shareable && access is not null ? Intern(access) : null,
            Settled = settled, Unit = unit, Gate = gate, Order = _hearerCount++, Round = round,
        });
        _muteVersion++;   // who hears it changed: the event's batch plan is stale
    }

    /// `emit @E { … }`. Queued rather than dispatched, so an emit inside a handler is handled AFTER the
    /// current one finishes — the interpreter's order, and the reason a handler can emit without
    /// recursing into itself.
    public void Emit(string @event, object payload)
    {
        // The payload AS EMITTED (docs/PAYLOAD-FOLDS.md, Interp.Emit): a list the sender goes on changing is its own.
        if (payload is IVeinPayload sent) payload = sent.CopyPayload();
        // A diagnostic raised inside a unit — `do warn(…)` — says where, as Interp.Stamp makes it.
        if (@event == "DiagnosticRaised" && Unit is { } unit) StampDiagnostic?.Invoke(payload, unit);
        if (TrayNow is { } tray) tray.Ops.Add(new TrayOp(OpKind.Emit, @event, payload, Unit, Line));
        else _events.Enqueue((@event, payload, Unit, Line));
    }

    /// The guard is the interpreter's, for the same reason: a pair of handlers that emit each other's
    /// event is a live-lock, and stopping is better than hanging with no output — and, as there, stopping
    /// is SAID (DrainCapped).
    public void Drain()
    {
        int guard = 0;
        while (_events.Count > 0)
        {
            if (guard++ >= DrainCap) { DrainCapped(); break; }
            if (Threads > 1 && TryBatch(ref guard)) continue;   // two or more events handled at once (P6)
            var (name, payload, _, _) = _events.Dequeue();
            Observed?.Invoke(name, payload);
            _handlers.TryGetValue(name, out var hs);
            // A DIAGNOSTIC IS NEVER DROPPED (Interp.Drain): heard by an unmuted shard, or printed.
            if (name == "DiagnosticRaised" && (hs is null || hs.All(x => x.Owner is not null && IsMuted(x.Owner))))
            {
                if (DescribeDiagnostic?.Invoke(payload) is { } d)
                {
                    if (d.Severity >= 2) Faulted = true;
                    Err.WriteLine($"({(d.Severity switch { 0 => "info", 1 => "warning", _ => "error" })}: {DiagnosticText(d)})");
                }
                Commit();
                continue;
            }
            if (hs is not null)
            {
                string? outer = _draining;
                _draining = name;
                try { HearEvent(name, payload, hs); }
                finally { _draining = outer; }
            }
            Commit();
        }
    }

    private static void Hear(Hearer h, string name, object payload)
    {
        if (Profiling) Profiled(h.Owner?.Key, "hear @" + name, () => h.Handler(payload));
        else h.Handler(payload);
    }

    /// One event's hearers — Interp.Drain's rule, line for line (docs/PAYLOAD-FOLDS.md). With more than one
    /// ordinary hearer, or a `settled` one, each hearer gets its OWN copy of the payload as emitted: it reads its own
    /// writes, never another's. When all have run, the payload's fields fold what they left, in canonical order (the
    /// shard's key, then registration), a conflict reported as a fault of the second writer; then the `settled`
    /// hearers read the result. One hearer and no `settled`: it hears the emitted payload itself, at no cost.
    private void HearEvent(string name, object payload, List<Hearer> hs)
    {
        bool Admits(Hearer h) => (h.Owner is null || !IsMuted(h.Owner)) && (h.Gate is null || h.Gate(payload));
        int ordinary = 0;
        bool settled = false, oneRound = true;
        foreach (var h in hs)
        {
            if (!h.Settled && h.Round != hs[0].Round) oneRound = false;
            if (Admits(h)) { if (h.Settled) settled = true; else ordinary++; }
        }

        if ((ordinary < 2 && !settled && oneRound) || payload is not IVeinPayload emitted)
        {
            foreach (var h in hs.Where(h => !h.Settled).OrderBy(h => h.Round)) if (Admits(h)) Hear(h, name, payload);
            foreach (var h in hs) if (h.Settled && Admits(h)) Hear(h, name, payload);
            return;
        }

        // ROUNDS (D33): each round's hearers read the payload as the round before it folded it — Interp's loop.
        string ev = name[(name.LastIndexOf('.') + 1)..];
        var current = emitted;
        foreach (var round in hs.Where(h => !h.Settled).Select(h => h.Round).Distinct().Order())
        {
            var copies = new List<(Hearer H, IVeinPayload Copy)>();
            foreach (var h in hs)
            {
                if (h.Settled || h.Round != round || !Admits(h)) continue;
                var mine = current.CopyPayload();
                copies.Add((h, mine));
                Hear(h, name, mine);
            }
            if (copies.Count == 0) continue;
            var ordered = copies.OrderBy(c => c.H.Owner?.Key ?? "", StringComparer.Ordinal).ThenBy(c => c.H.Order).ToList();
            var conflicts = new List<Vein.Compiler.Ir.PayloadFold.Conflict>();
            current = current.FoldPayload(ordered.Select(c => (c.H.Unit?.Shard ?? "", c.Copy)).ToList(), conflicts);
            foreach (var c in conflicts)
            {
                var second = ordered.First(x => (x.H.Unit?.Shard ?? "") == c.SecondWriter).H;
                var unit = second.Unit ?? new VeinUnit("", "hear @" + ev, "", 0);
                string message = Vein.Compiler.Ir.PayloadFold.Describe(ev, c);
                if (name == "DiagnosticRaised") { Faulted = true; ErrLine($"(error: {unit.Where}: {message})"); }
                else Fault(unit, new InvalidOperationException(message));
            }
        }
        foreach (var h in hs)
            if (h.Settled && Admits(h)) Hear(h, name, current.CopyPayload());
    }

    // ---- batches of events (the multithreading plan, P6) ---------------------------------------------------
    //
    // One event at a time, each followed by its commit, is what makes "change it in one event, read it in the
    // next" work (RULES 12b) — and what kept 10,000 messages a frame on one core. A batch takes events from the
    // FRONT of the queue for as long as none of them reads what an earlier one in the batch changes (the access
    // the compiler wrote on each handler, Ir/Lanes.cs). Their handlers run on the workers, runs of neighbouring
    // EVENTS each on a tray; the trays empty in event order and one commit covers the batch. So:
    //
    //   * an event that would have read an earlier one's change is not in its batch — it starts the next one;
    //   * what the batch's handlers emit lands in the queue in exactly the order one at a time would put it;
    //   * an earlier event reading what a later one writes read the old value either way;
    //   * two writes of one value would land in event order — but a fold compares each write with what its
    //     writer saw, so that is not the same; two writes collide. Two ADDS to an int `folds sum` do not.
    //
    // An event with a handler the compiler could not measure, a serial one, or a @DiagnosticRaised, is handled
    // alone, as before.

    /// The name of something a handler touches, as a number, for the collision test.
    private sealed class Touches(int[] reads, int[] writes, int[] adds)
    {
        public readonly int[] Reads = reads, Writes = writes, Adds = adds;
    }

    private readonly Dictionary<string, int> _touchIds = new(StringComparer.Ordinal);
    private int TouchId(string name) => _touchIds.TryGetValue(name, out int id) ? id : _touchIds[name] = _touchIds.Count;
    private Touches Intern(VeinAccess a) => new(a.Reads.Select(TouchId).ToArray(), a.Writes.Select(TouchId).ToArray(), a.Adds.Select(TouchId).ToArray());

    /// Who hears one event now and what they touch together — kept until a mute or a subscription changes.
    private sealed class EventPlan
    {
        public int At = -1;
        public bool Alone;
        public List<Hearer>? Hearers;   // HearEvent decides who hears each payload: mutes, audiences, folds
        public int[] Reads = Array.Empty<int>(), Writes = Array.Empty<int>(), Adds = Array.Empty<int>();
    }

    private readonly Dictionary<string, EventPlan> _eventPlans = new(StringComparer.Ordinal);

    private EventPlan PlanOf(string name)
    {
        if (!_eventPlans.TryGetValue(name, out var plan)) _eventPlans[name] = plan = new EventPlan();
        if (plan.At == _muteVersion) return plan;
        plan.At = _muteVersion;
        plan.Alone = name == "DiagnosticRaised";
        var reads = new List<int>();
        var writes = new List<int>();
        var adds = new List<int>();
        if (_handlers.TryGetValue(name, out var hs))
            foreach (var h in hs)
            {
                if (h.Owner is not null && IsMuted(h.Owner)) continue;
                if (h.Access is not { } access) plan.Alone = true;
                else { reads.AddRange(access.Reads); writes.AddRange(access.Writes); adds.AddRange(access.Adds); }
            }
        plan.Hearers = hs;
        plan.Reads = reads.ToArray();
        plan.Writes = writes.ToArray();
        plan.Adds = adds.ToArray();
        return plan;
    }

    /// The most events one batch takes.
    private const int MaxBatch = 4096;

    /// For the collision test: the batch that last wrote, or added to, each name.
    private int[] _writtenIn = Array.Empty<int>(), _addedIn = Array.Empty<int>();
    private int _batchNo;

    /// Handle the events at the front of the queue as one batch, when two or more go together. `guard` already
    /// counts the first; the batch never takes more than the drain cap leaves.
    private bool TryBatch(ref int guard)
    {
        int limit = Math.Min(MaxBatch, DrainCap - guard + 1);
        if (limit < 2) return false;
        if (_writtenIn.Length < _touchIds.Count)
        {
            Array.Resize(ref _writtenIn, _touchIds.Count * 2);
            Array.Resize(ref _addedIn, _touchIds.Count * 2);
        }
        int b = ++_batchNo;
        var batch = new List<(string Name, object Payload, EventPlan Plan)>();
        foreach (var (name, payload, _, _) in _events)
        {
            if (batch.Count == limit) break;
            var plan = PlanOf(name);
            if (plan.Alone || Collides(plan, b)) break;
            foreach (int w in plan.Writes) _writtenIn[w] = b;
            foreach (int a in plan.Adds) _addedIn[a] = b;
            batch.Add((name, payload, plan));
        }
        if (batch.Count < Math.Max(2, ShareFrom)) return false;   // too few to be worth the workers: one by one

        for (int i = 0; i < batch.Count; i++) _events.Dequeue();
        guard += batch.Count - 1;
        string? outer = _draining;
        _draining = batch[0].Name;   // never @DiagnosticRaised: a fault in the batch becomes one, as it would alone
        try { RunBatch(batch); }
        finally { _draining = outer; }
        Commit();
        return true;
    }

    /// Would this event read, or overwrite, what an event already in batch `b` changes?
    private bool Collides(EventPlan plan, int b)
    {
        foreach (int r in plan.Reads) if (_writtenIn[r] == b || _addedIn[r] == b) return true;
        foreach (int w in plan.Writes) if (_writtenIn[w] == b || _addedIn[w] == b) return true;
        foreach (int a in plan.Adds) if (_writtenIn[a] == b) return true;
        return false;
    }

    private void RunBatch(List<(string Name, object Payload, EventPlan Plan)> batch)
    {
        int mark = BeginTrays(out var suspended);
        try
        {
            // Runs of neighbouring EVENTS — an event's handlers stay together, in the order they subscribed, so two
            // of one shard never run at once — about four per worker; every run its tray, in event order.
            int size = Math.Max(1, (batch.Count + Threads * 4 - 1) / (Threads * 4));
            int runs = (batch.Count + size - 1) / size;
            var trays = new Tray[runs];
            for (int k = 0; k < runs; k++) trays[k] = NextTray();
            while (_workerLanes.Count < runs) _workerLanes.Add(new Lane());
            _shared = true;
            try
            {
                Parallel.For(0, runs, new ParallelOptions { MaxDegreeOfParallelism = Threads }, k =>
                {
                    var lane = _workerLanes[k];
                    lane.Tray = trays[k];
                    var outerLane = t_lane;
                    t_lane = lane;
                    try
                    {
                        for (int i = k * size, to = Math.Min(batch.Count, i + size); i < to; i++)
                        {
                            var (name, payload, plan) = batch[i];
                            // What a host observes goes on the tray too, so it stays ahead of what the handlers print.
                            if (Observed is not null) lane.Tray.Ops.Add(new TrayOp(OpKind.Observe, name, payload, null, 0));
                            if (plan.Hearers is { } hs) HearEvent(name, payload, hs);
                        }
                    }
                    finally { t_lane = outerLane; lane.Tray = null; }
                });
            }
            finally { _shared = false; }
        }
        finally { EndTrays(mark, suspended); }
    }

    // ---- faults: the failure is a message (Interp.RunGuarded, line for line) --------------------------
    //
    // Each unit of work — a phase method or one `hear` handler — runs inside a guard the generated code
    // writes around it: `var outer = World.Enter(unit); try { … } catch (Exception e) { World.Fault(unit, e); }
    // finally { World.Leave(outer); }`. A fault stops THAT unit, becomes `@DiagnosticRaised`, and every other
    // unit runs. It used to escape the frame: a standalone program died, and inside a host every shard after
    // the failing one was skipped for the frame, with nothing for the program to hear.

    /// The unit running now, so a diagnostic raised inside it says where (StampDiagnostic).
    public VeinUnit? Unit { get => L.Unit; private set => L.Unit = value; }

    /// The line of the unit's statement running now — generated code sets it before each statement of a
    /// phase or `hear` body — so a fault names the line that failed, as Interp.RunUnit does; 0 before the
    /// first. A `fn`/`SF` body keeps no such bookkeeping, so a call stays as cheap as it was: a fault inside
    /// one is reported at the unit's statement that made the call, where the interpreter names the
    /// statement inside it and the calls between.
    public long Line { get => L.Line; set => L.Line = value; }

    /// Set the line and go on: a `while` condition is asked again at its own line every turn.
    public bool Here(long line)
    {
        Line = line;
        return true;
    }

    /// The shard whose unit is running — what an `emit` is FROM, including one inside an SF it called (the
    /// interpreter's rule: what an SF emits, its caller emits). Null outside any shard (a host's event).
    public VeinSystem? Sender { get => L.Sender; private set => L.Sender = value; }

    /// The sender's marks as they stand NOW — snapshotted into the event, as Interp.FromOf does (D20): a later
    /// `mark !X #M` does not rewrite what X already sent.
    public string[] SenderMarks() => Sender is { } s ? s.Marks.ToArray() : Array.Empty<string>();

    /// The lane keeps the senders and lines of the units outside the running one — units nest when a handler's
    /// drain runs another.
    public VeinUnit? Enter(VeinUnit unit, VeinSystem? system = null)
    {
        var lane = L;
        var outer = lane.Unit;
        lane.Unit = unit;
        lane.OuterSystems.Push(lane.Sender);
        lane.Sender = system ?? lane.Sender;
        lane.OuterLines.Push(lane.Line);
        lane.Line = 0;
        return outer;
    }

    public void Leave(VeinUnit? outer)
    {
        var lane = L;
        lane.Unit = outer;
        lane.Sender = lane.OuterSystems.Count > 0 ? lane.OuterSystems.Pop() : null;
        lane.Line = lane.OuterLines.Count > 0 ? lane.OuterLines.Pop() : 0;
    }

    /// The event whose handlers are running, while they run: a fault in a @DiagnosticRaised handler cannot
    /// become another one (a loop the queue guard would end at 10,000, the cause long buried).
    private string? _draining;

    /// An unheard ERROR, or a fault with nowhere to go — what makes a run's exit code 1.
    public bool Faulted { get; private set; }

    /// Set by a program that has @DiagnosticRaised: raise one for a fault (severity, message, unit).
    public Action<long, string, VeinUnit>? Diagnose;
    /// Set by such a program: fill an emitted @DiagnosticRaised's empty shard/phase/file/line from the unit.
    public Action<object, VeinUnit>? StampDiagnostic;
    /// Set by such a program: a @DiagnosticRaised payload's fields, for printing one nobody heard.
    public Func<object, VeinDiagnostic>? DescribeDiagnostic;

    /// A change queued for the commit that could not be made there (D24: an element not carrying its shape) —
    /// reported at the statement that ASKED for it, as Interp.CommitFault does: `asked` carries that line.
    public void CommitFault(VeinUnit asked, string message)
    {
        long saved = Line;
        Line = 0;
        Fault(asked, new InvalidOperationException(message));
        Line = saved;
    }

    public void Fault(VeinUnit unit, Exception ex)
    {
        // At the statement that failed (Line), once the unit reached one: `shard` and `phase` still name the
        // unit, `file` and `line` are the statement's — the interpreter's report, field for field.
        var at = Line > 0 ? unit with { Line = Line } : unit;
        if (_draining == "DiagnosticRaised")
        {
            Faulted = true;
            ErrLine($"(error in {at.Where} while reporting: {ex.Message})");
            return;
        }
        string message = $"{at.Where}: {ex.Message}";
        if (Diagnose is { } raise) raise(2, message, at);
        else { Faulted = true; ErrLine($"(error: {message})"); }
    }

    /// Set while DrainCapped's own diagnostic is handled, so a runaway there cannot report itself again.
    private bool _reportingDrainCap;

    /// Interp.DrainCapped: the queue handled 10,000 events in one drain. The drain still stops — a frame must
    /// end — and now says so, naming the event next in line and where it was emitted. The diagnostic is
    /// handled at once with the queued events set aside, which go back afterwards for the next drain.
    /// How many events one drain may handle before it stops and says so — a guard against events that cause each
    /// other forever. A simulation that legitimately sends more (10,000 shards each sending one a frame) raises it:
    /// the host's `VeinGame.DrainCap`, `--drain-cap N` on a standalone run. docs/PERF.md.
    public int DrainCap { get; set; } = 10_000;

    private void DrainCapped()
    {
        string what = DrainCap.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " events in one drain";
        if (_reportingDrainCap)
        {
            Faulted = true;
            Err.WriteLine($"(error: {what}, while reporting one — the events left wait for the next drain)");
            return;
        }

        var next = _events.Peek();
        var held = _events.ToArray();
        _events.Clear();
        var site = next.Site is { } u ? (next.Line > 0 ? u with { Line = next.Line } : u) : new VeinUnit("", "", "", 0);
        string message = $"{what} — @{next.Name[(next.Name.LastIndexOf('.') + 1)..]} is still being emitted, and the " +
                         "events still queued wait for the next drain. Events that cause each other never settle: give " +
                         "the cycle a condition that ends it. A batch that large is better walked with `target` than " +
                         "sent as an event per item. A program that really sends that many raises the cap (`--drain-cap N`, " +
                         "or the host's DrainCap).";
        if (Diagnose is { } raise) raise(2, message, site);
        else
        {
            Faulted = true;
            Err.WriteLine($"(error: {DiagnosticText(new VeinDiagnostic(2, message, site.Shard, site.Phase, site.File, site.Line))})");
        }
        _reportingDrainCap = true;
        try { Drain(); }
        finally
        {
            _reportingDrainCap = false;
            foreach (var e in held) _events.Enqueue(e);
        }
    }

    /// A diagnostic in a program that never hears @DiagnosticRaised: printed, with where it was raised —
    /// what Interp.Drain does with one nobody hears.
    public void Report(long severity, string message)
    {
        if (severity >= 2) Faulted = true;
        var u = Unit;
        var d = new VeinDiagnostic(severity, message, u?.Shard ?? "", u?.Phase ?? "", u?.File ?? "", u?.Line ?? 0);
        ErrLine($"({(severity switch { 0 => "info", 1 => "warning", _ => "error" })}: {DiagnosticText(d)})");
    }

    /// Interp.DiagnosticText: the message, and where unless it already says.
    private static string DiagnosticText(VeinDiagnostic d)
    {
        if (d.Shard.Length == 0 || d.Message.StartsWith(d.Shard + " (", StringComparison.Ordinal)) return d.Message;
        return $"{d.Message} — {new VeinUnit(d.Shard, d.Phase, d.File, d.Line).Where}";
    }
}

/// A unit of work's place: its shard, its phase (`once`, `tick`, `settled`, `hear @E`), and the file and line
/// it starts on. One static instance per unit in generated code, so entering one allocates nothing.
public sealed record VeinUnit(string Shard, string Phase, string File, long Line)
{
    public string Where => File.Length == 0 ? $"{Shard} ({Phase})" : $"{Shard} ({Phase}) at {File}:{Line}";
}

/// A @DiagnosticRaised's fields, as a host or the console reads them.
public readonly record struct VeinDiagnostic(long Severity, string Message, string Shard, string Phase, string File, long Line);

/// Every generated component implements this. `Fold` is generated per shape, because which fields are
/// `folds sum` is a fact about the shape declaration rather than something the runtime can infer.
///
/// Self-referencing (`T : IVeinComponent<T>`) with a *static abstract* member so the adapter can fold a
/// component without an instance and without boxing — the whole point of making components structs.
public interface IVeinComponent<T> : IComponent where T : struct, IVeinComponent<T>
{
    /// Apply this frame's contributions to `committed` and return the new value. A `folds sum` field
    /// accumulates each contribution's DELTA from its own snapshot; every other reducer takes the
    /// absolute value written.
    static abstract T Fold(T committed, ReadOnlySpan<(T Snapshot, T Current)> contributions);

    /// Whether two values differ in no field, by the comparisons Fold and Clashes skip unchanged fields with — so a
    /// contribution that is Same as its snapshot does nothing at the commit, and Contribute drops it. Generated per
    /// shape; false (always contribute) for a component written by hand.
    static virtual bool Same(T a, T b) => false;

    /// WriteClash: the first unit that changed an unfolded field against the first unit of ANOTHER shard that
    /// changed it to something else — one per field, into `into`. Generated for a shape with an unfolded field.
    static virtual void Clashes(int entity, ReadOnlySpan<(T Snapshot, T Current)> contributions, ReadOnlySpan<VeinUnit?> units,
                                List<(Vein.Compiler.Ir.WriteClash.Clash Clash, VeinUnit Second)> into) { }
}

/// Base for a generated shard. The emitter overrides only the phases the shard declares.
public abstract class VeinSystem
{
    protected VeinWorld World = null!;
    internal void Attach(VeinWorld world) => World = world;

    /// Set and cleared by `VeinWorld.Mute`, at a commit. While set, none of the phases below and none of
    /// this system's `hear` handlers run; its fields keep their values.
    public bool Muted { get; internal set; }

    /// The marks this system carries now — `shard X #M`, then any `mark !X #M` (D20).
    public HashSet<string> Marks { get; } = new(StringComparer.Ordinal);

    /// The key `mute` and `audience !X` name it by (`Author.Bundle.Name`), set by Register.
    public string? Key { get; internal set; }

    /// The shapes it is declared carrying (`@carries`) — what an `audience $Shape` asks of a sender.
    public virtual string[] CarriedShapes => Array.Empty<string>();

    /// Wire this system's `hear` handlers. Called by `Register`, so every subscription exists before any
    /// phase runs — a `run once` that emits must not outrun a handler that has not subscribed.
    public virtual void Subscribe() { }

    public virtual void Once() { }
    public virtual void Tick() { }
    public virtual void Settled() { }

    /// Whether each phase may run on a worker beside other systems' (the compiler's lane, Ir/Lanes.cs). False —
    /// the serial lane — unless the compiler found nothing in it whose order matters: always safe to leave false.
    public virtual bool ParallelOnce => false;
    public virtual bool ParallelTick => false;
    public virtual bool ParallelSettled => false;

    /// `!Boards.hideDone` (D28): this system's settings by name. The emitter overrides both for a shard with any.
    public virtual object? GetSetting(string name) => null;
    public virtual void SetSetting(string name, object? value) { }
}

/// What a compiled program gives the D24 collection rules: typed access to its own `~` fields (generated), and
/// which shape a component type is.
public interface IVeinCollectionHost : Vein.Compiler.Ir.ICollectionHost
{
    string? ShapeOf(Type component);
}

/// What one `hear` handler reads, writes and adds to (an int `folds sum` field it only adds to), by name — written
/// by the compiler (Ir/Lanes.cs) so the drain can handle events that do not collide in one batch (P6).
public sealed record VeinAccess(string[] Reads, string[] Writes, string[] Adds);

/// What a generated event payload gives the drain for payload folds (docs/PAYLOAD-FOLDS.md): a copy all the way
/// down, for each hearer and for the payload as emitted; and its fields folded from each ordinary hearer's copy —
/// through Vein.Compiler.Ir.PayloadFold, the interpreter's own rule. `hearers` come in canonical order, each with
/// its shard's name; a conflict is added to `conflicts`, and its field keeps the value this payload holds.
public interface IVeinPayload
{
    IVeinPayload CopyPayload();
    IVeinPayload FoldPayload(IReadOnlyList<(string Hearer, IVeinPayload Copy)> hearers, List<Vein.Compiler.Ir.PayloadFold.Conflict> conflicts);
}
