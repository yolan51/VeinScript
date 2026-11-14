using System.Text;
using Vein.Compiler.Ir;

namespace Vein.Hosting;

/// The rules on the interpreter — the whole language. What VeinGame was before it had a second runtime,
/// moved here unchanged: Boot/Frame, FireTicked, the named Fire* inputs, FireHost, AdvanceEvery, and the
/// EntityStore for reading.
internal sealed class InterpRuntime : IGameRuntime
{
    private readonly Interp _interp;
    private readonly IrModule _module;
    private readonly RuntimeSinks _sinks;

    public InterpRuntime(IrModule module, string baseDirectory, RuntimeSinks sinks, bool pure = false)
    {
        _module = module;
        _sinks = sinks;
        _interp = new Interp
        {
            Pure = pure,
            BaseDirectory = baseDirectory,
            Output = new LineWriter(line => sinks.Printed(line, false)),
            ErrorOutput = new LineWriter(line => sinks.Printed(line, true)),
        };
        _interp.Observed = (name, payload) => { if (sinks.WantsEvents()) sinks.Emitted(name, payload); };
    }

    public string Name => "interpreter";
    public string? FilesRoot { set => _interp.BaseDirectory = value; }
    public string? ReadFallback { set => _interp.ReadFallback = value; }
    public IReadOnlyList<string> Args { set => _interp.Args = value; }
    public int DrainCap { set => _interp.DrainCap = value; }
    /// The interpreter stays on one thread: it is the referee a parallel compiled run is checked against.
    public int Threads { set { } }
    public bool Running => !_interp.Stopped;
    public int Tick => _interp.Tick;
    public IReadOnlyList<string> MutedMarks => _interp.MutedMarks.OrderBy(m => m, StringComparer.Ordinal).ToList();
    public IReadOnlyList<string> MutedShards => _interp.MutedShards;

    public void Start()
    {
        _interp.UseInbox();   // before the boot: `@Listen` usually sits in `run once`
        using (Enter()) _interp.Boot(_module);
    }

    public void Step(double delta)
    {
        using (Enter())
        {
            _interp.Pump();   // what the network posted, on this (the engine's) thread, before the frame
            _interp.FireTicked(_interp.Tick + 1, delta);
            _interp.Frame();
            _interp.AdvanceEvery(delta);   // `every N` on the HOST's clock — there is no timer thread here
        }
    }

    public void Device(string name, IReadOnlyDictionary<string, object?> f)
    {
        // The interpreter's NAMED entry points, on purpose (Interp: "specific entry points, not a generic
        // Emit") — a host cannot fabricate a transport event through this.
        using (Enter())
            switch (name)
            {
                case "KeyDown": _interp.FireKeyDown(Text(f, "key")); break;
                case "KeyUp": _interp.FireKeyUp(Text(f, "key")); break;
                case "TextInput": _interp.FireTextInput(Text(f, "text")); break;
                case "MouseDown": _interp.FireMouseDown(Num(f, "x"), Num(f, "y"), (int)Num(f, "button")); break;
                case "MouseUp": _interp.FireMouseUp(Num(f, "x"), Num(f, "y"), (int)Num(f, "button")); break;
                case "MouseMove": _interp.FireMouseMove(Num(f, "x"), Num(f, "y")); break;
                case "MouseWorld": _interp.FireMouseWorld(Num(f, "x"), Num(f, "y"), Num(f, "z")); break;
                case "SoundEnded": _interp.FireSoundEnded((long)Num(f, "track")); break;
                case "AnimationEnded": _interp.FireAnimationEnded((long)Num(f, "entity"), Text(f, "name")); break;
                case "Collided": _interp.FireCollided((long)Num(f, "a"), (long)Num(f, "b")); break;
                case "Separated": _interp.FireSeparated((long)Num(f, "a"), (long)Num(f, "b")); break;
                case "Clicked": _interp.FireClicked((long)Num(f, "target")); break;
                case "ActionPressed": _interp.FireActionPressed(Text(f, "action"), Num(f, "strength"), (int)Num(f, "player")); break;
                case "ActionReleased": _interp.FireActionReleased(Text(f, "action"), (int)Num(f, "player")); break;
                case "ButtonDown": _interp.FireButtonDown((int)Num(f, "device"), Text(f, "button")); break;
                case "ButtonUp": _interp.FireButtonUp((int)Num(f, "device"), Text(f, "button")); break;
                case "AxisMoved": _interp.FireAxisMoved((int)Num(f, "device"), Text(f, "axis"), Num(f, "value")); break;
                default: throw new ArgumentException($"not a device event: {name}", nameof(name));
            }
    }

    public bool Raise(string name, IReadOnlyDictionary<string, object?>? fields)
    {
        using (Enter()) return _interp.FireHost(name, fields);
    }

    public bool Declared(string shape) => _interp.World.Declared(shape);
    public IReadOnlyList<long> Ids(string shape) => _interp.World.Query(new[] { shape }, Array.Empty<string>());
    public bool Has(long id, string shape) => _interp.World.Has(id, shape);
    public bool Carries(long id, string mark) => _interp.World.HasTag(id, mark);
    public object? Read(long id, string shape, string field) => _interp.World.Read(id, shape, field);
    public long? Version => _interp.World.Version;
    public Func<string, IReadOnlyDictionary<string, object?>, bool>? HostRequest { set => _interp.HostRequest = value; }
    public IEnumerable<long> ChangedSince(long version) => _interp.World.ChangedSince(version);

    public IReadOnlyList<VeinEntity> Snapshot() =>
        _interp.World.Snapshot().Select(s => new VeinEntity(s.Entity, s.Marks, s.Components)).ToList();

    public bool Publish(long id, string shape, string field, object? value)
    {
        var store = _interp.World;
        if (!store.Declared(shape)) return false;
        if (!store.Has(id, shape)) store.AddComponent(id, shape);
        store.Publish(id, shape, field, value);
        return true;
    }

    public bool Attach(long id, string shape)
    {
        var store = _interp.World;
        if (!store.Declared(shape)) return false;
        if (!store.Has(id, shape)) store.AddComponent(id, shape);
        return true;
    }

    public long Spawn() => _interp.World.Spawn();

    public void Resume()
    {
        _interp.UseInbox();
        using (Enter()) _interp.Resume(_module);
    }

    public void Shutdown() => _interp.Shutdown();
    public bool Listening => _interp.Listening;
    public int ListenPort => _interp.ListenPort;

    public long SpawnAt(long id) => _interp.World.SpawnAt(id);

    public bool SetMark(long id, string mark)
    {
        _interp.World.AddTag(id, mark);
        return true;
    }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> ShardVars() => _interp.ShardStates();
    public bool SetShardVar(string shard, string name, object? value) => _interp.SetShardState(shard, name, value);
    public IReadOnlyList<string> ShardsMutedByName => _interp.ShardsMutedByName;
    public void RestoreMutes(IEnumerable<string> marks, IEnumerable<string> shardKeys) => _interp.RestoreMutes(marks, shardKeys);

    public bool Unmark(long id, string mark)
    {
        _interp.World.RemoveTag(id, mark);
        return true;
    }

    public void Destroy(long id) => _interp.World.Destroy(id);
    public bool Alive(long id) => _interp.World.IsAlive(id);

    public void Reseed(int seed) => _interp.Reseed(seed);

    /// FireHost under a budget. A fault in a handler fails the work too: the interpreter would carry on
    /// past it (a game must), but a host asking "did this finish" must hear no.
    public VeinOutcome Execute(string name, IReadOnlyDictionary<string, object?>? fields, long budget)
    {
        string? fault = null;
        var previous = _interp.Fault;
        _interp.Fault = f => { fault ??= $"{f.Owner} ({f.Kind}): {f.Exception.Message}"; previous?.Invoke(f); };
        _interp.Budget = budget;
        _interp.ResetGas();
        try
        {
            bool raised;
            using (Enter()) raised = _interp.FireHost(name, fields);
            if (!raised) return new VeinOutcome(false, _interp.GasUsed, $"the program has no event {name}");
            return fault is null ? new VeinOutcome(true, _interp.GasUsed, "") : new VeinOutcome(false, _interp.GasUsed, fault);
        }
        catch (OutOfGas ex) { return new VeinOutcome(false, _interp.GasUsed, ex.Message); }
        finally
        {
            _interp.Budget = 0;
            _interp.Fault = previous;
        }
    }

    public long? NextId => _interp.World.NextId;
    public bool ReserveIds(long next) { _interp.World.ReserveIds(next); return true; }

    private static string Text(IReadOnlyDictionary<string, object?> f, string k) => f.GetValueOrDefault(k)?.ToString() ?? "";
    private static double Num(IReadOnlyDictionary<string, object?> f, string k) =>
        f.GetValueOrDefault(k) switch { long l => l, int i => i, double d => d, float x => x, _ => 0 };

    /// `AudioOut.Hook` is process-wide, so it points at THIS game only while this game runs code — two
    /// games in one host (an editor preview and a play window) each hear their own sounds.
    private IDisposable Enter()
    {
        var previous = AudioOut.Hook;
        AudioOut.Hook = (source, volume) => _sinks.Sound(source, volume);
        return new Restore(() => AudioOut.Hook = previous);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}

/// A TextWriter that hands each finished line to the host.
internal sealed class LineWriter(Action<string> line) : TextWriter
{
    private readonly StringBuilder _buffer = new();
    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        if (value == '\n') { line(_buffer.ToString().TrimEnd('\r')); _buffer.Clear(); }
        else _buffer.Append(value);
    }

    public override void Flush()
    {
        if (_buffer.Length == 0) return;
        line(_buffer.ToString());
        _buffer.Clear();
    }
}
