namespace Vein.Hosting;

/// Which engine runs the rules (VeinGame.Open).
public enum VeinRuntime
{
    /// Compiled when the whole program compiles with nothing missing; otherwise the interpreter, with
    /// `VeinGame.RuntimeNote` saying why. The default.
    Auto,
    /// The interpreter: the whole language, slower.
    Interpreter,
    /// Compiled C# (~14–25× the interpreter). A program that cannot be compiled without losing behaviour
    /// still runs — on the interpreter — and `RuntimeNote` says so: a game never refuses to start.
    Compiled,
}

/// One runtime behind VeinGame — the interpreter (InterpRuntime) or a compiled program (CompiledRuntime).
/// Everything VeinGame offers a host (Drawables, Camera, Entities, `$View`, …) is written ONCE against
/// this, which is what keeps the two runtimes giving the same answers.
///
/// Values come back the interpreter's way: `int` as long, `float` as double, an Entity as long.
internal interface IGameRuntime
{
    string Name { get; }
    /// Where a relative `@ReadFile` / `@WriteFile` path is anchored (VeinGame.FilesRoot).
    string? FilesRoot { set; }
    /// Where a relative READ looks when it finds nothing under FilesRoot: the program's own folder (VeinGame sets it).
    string? ReadFallback { set; }
    /// The program's command-line arguments, what `args()` answers (VeinGame.Args).
    IReadOnlyList<string> Args { set; }

    /// Events one drain may handle before it stops and reports (VeinGame.DrainCap).
    int DrainCap { set; }

    /// How many workers a phase is shared across (VeinGame.Threads). The interpreter, the reference, ignores it.
    int Threads { set; }
    bool Running { get; }
    int Tick { get; }
    IReadOnlyList<string> MutedMarks { get; }
    IReadOnlyList<string> MutedShards { get; }

    void Start();

    /// One frame: what the network brought since the last (`@Message`, `@Undelivered`), then the clock
    /// event (`@Ticked` with `delta`), every tick/frame/settled block, then any `every N` whose seconds
    /// have passed on this clock.
    void Step(double delta);

    /// Close what this runtime opened outside the program — its listening port — before another runtime
    /// replaces it (a reload) or the host closes the game.
    void Shutdown();

    /// Whether the program listens on the network right now (`@Listen` opened a port).
    bool Listening { get; }

    /// The port this program listened on (`@Listen`), 0 when it never did. Each game has its own network.
    int ListenPort { get; }

    /// A device event the runtime raises — KeyDown, MouseMove, SoundEnded, … — with its fields.
    void Device(string name, IReadOnlyDictionary<string, object?> fields);

    /// One of the program's own events, from the host. False when the program has no such event.
    bool Raise(string name, IReadOnlyDictionary<string, object?>? fields);

    // ---- reading (and the host's one kind of write) ----------------------------------------------

    bool Declared(string shape);
    IReadOnlyList<long> Ids(string shape);
    bool Has(long id, string shape);
    bool Carries(long id, string mark);
    object? Read(long id, string shape, string field);
    IReadOnlyList<VeinEntity> Snapshot();

    /// A committed write of one field, attaching the shape if needed — what keeps `$View` current.
    bool Publish(long id, string shape, string field, object? value);
    /// Attach a shape at its declared defaults, if the identity does not carry it yet (VeinGame.Bring).
    bool Attach(long id, string shape);
    long Spawn();

    // ---- carrying the world across an edit (VeinGame.Reload with keepState) -----------------------

    /// Set up without running `run once` or the boot — the state comes from the previous version.
    void Resume();
    /// Spawn with exactly this id (or the next free one, returned).
    long SpawnAt(long id);
    /// Put a mark on an identity now; false when the program has no such mark.
    bool SetMark(long id, string mark);
    /// Every shard's vars by shard key, values as the interpreter holds them (int as long, float as double).
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> ShardVars();
    /// Set one shard var; false when there is no such shard or var.
    bool SetShardVar(string shard, string name, object? value);
    /// Shards silenced by their own `mute Name`.
    IReadOnlyList<string> ShardsMutedByName { get; }
    /// Put back mutes, immediately.
    void RestoreMutes(IEnumerable<string> marks, IEnumerable<string> shardKeys);

    // ---- mirrors: a host writing the world (VeinGame.Mirror.cs) ---------------------------------

    /// Take a mark off an identity now; false when the program has no such mark.
    bool Unmark(long id, string mark);
    /// Destroy an identity now, between frames; a dead id is left alone.
    void Destroy(long id);
    /// Whether an identity is alive.
    bool Alive(long id);

    // ---- replicas (VeinGame.Replica.cs) ---------------------------------------------------------

    /// Start random(), pick and chance over from `seed`.
    void Reseed(int seed);
    /// Raise one of the program's events under a step budget (0: none) and say whether the work finished.
    VeinOutcome Execute(string name, IReadOnlyDictionary<string, object?>? fields, long budget);
    /// The id the next spawn returns, and making it at least `next`; null/false where not supported.
    long? NextId { get; }
    bool ReserveIds(long next);

    /// Goes up with every change to the world; null where the runtime cannot say what changed, and a host
    /// then re-reads every identity each frame.
    long? Version => null;
    /// What only the host can do, asked by the rules (VeinGame.HostRequest). Ignored where the runtime has no such seam.
    Func<string, IReadOnlyDictionary<string, object?>, bool>? HostRequest { set { } }
    /// The identities changed after `version` (one Version read earlier), destroyed ones included.
    IEnumerable<long> ChangedSince(long version) => Array.Empty<long>();
}

/// Where a runtime reports to — VeinGame's events.
internal sealed record RuntimeSinks(
    Action<string, bool> Printed,
    Action<string, double> Sound,
    Action<string, IReadOnlyDictionary<string, object?>> Emitted,
    Func<bool> WantsEvents);
