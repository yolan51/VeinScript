namespace Vein.Compiler.Ir;

/// The value of a `~<map> scores: string | int` field (D24): keys in the order they were first put, each with
/// one value. Never changed in place — `With`/`Without`/`Cleared` return a new map, so a map a program holds
/// elsewhere is not changed under it, exactly as a list collection is copied and replaced (RULES 28h).
///
/// Keys compare as the store orders values (numbers numerically, strings ordinally, an identity by its id),
/// and a missing key reads as `Zero` — the value type's zero — so `b.Board.~scores["cy"]` is 0, not empty.
public sealed class VeinMap : System.Collections.ICollection
{
    private readonly List<KeyValuePair<object?, object?>> _entries;

    public VeinMap(object? zero = null) : this(new List<KeyValuePair<object?, object?>>(), zero) { }

    private VeinMap(List<KeyValuePair<object?, object?>> entries, object? zero) { _entries = entries; Zero = zero; }

    public object? Zero { get; }
    public int Count => _entries.Count;
    public IEnumerable<object?> Keys => _entries.Select(e => e.Key);
    public IEnumerable<object?> Values => _entries.Select(e => e.Value);
    public IReadOnlyList<KeyValuePair<object?, object?>> Entries => _entries;

    public bool ContainsKey(object? key) => IndexOf(key) >= 0;

    public bool TryGet(object? key, out object? value)
    {
        int i = IndexOf(key);
        value = i >= 0 ? _entries[i].Value : Zero;
        return i >= 0;
    }

    public object? this[object? key] => TryGet(key, out var v) ? v : Zero;

    /// The map with `key` set to `value` — in its old place when the key was there, last when it is new.
    public VeinMap With(object? key, object? value)
    {
        var copy = new List<KeyValuePair<object?, object?>>(_entries);
        int i = IndexOf(key);
        if (i >= 0) copy[i] = new(copy[i].Key, value);
        else copy.Add(new(key, value));
        return new VeinMap(copy, Zero);
    }

    public VeinMap Without(object? key) => Where(e => !Same(e.Key, key));

    public VeinMap Where(Func<KeyValuePair<object?, object?>, bool> keep) => new(_entries.Where(keep).ToList(), Zero);

    public VeinMap Cleared() => new(Zero);

    /// The same entries under another zero — a map brought in before its field's value type was known.
    public VeinMap WithZero(object? zero) => new(new List<KeyValuePair<object?, object?>>(_entries), zero);

    // LOOKING A KEY UP. The entries are a list (their order is the map's order), and a key was found by walking it:
    // fine for a board of scores, and 0.1 to 0.5 ms a lookup for a catalogue of 10,000 cards — which a card shop
    // asks for hundreds of times when a customer arrives (SyrupCollectathon, 2026-12-14: a quarter of a second each).
    //
    // So a map that is READ REPEATEDLY gets an index: key → place, built on its third lookup and kept, which is safe
    // because a map is never changed in place. The first two lookups still walk: a loop that puts and asks in turn
    // (`if not m.has(k) { m.put(k, v) }`) makes a new map each time round, and building an index for each of those
    // would cost more than the walk it replaces.
    private Dictionary<object, int>? _index;
    private int _lookups;

    private int IndexOf(object? key)
    {
        var index = _index;
        if (index is null)
        {
            if (_entries.Count < 16 || ++_lookups < 3) return _entries.FindIndex(e => Same(e.Key, key));
            index = new Dictionary<object, int>(_entries.Count);
            for (int i = 0; i < _entries.Count; i++) index.TryAdd(Canon(_entries[i].Key), i);   // the first of equal keys, as the walk found
            _index = index;
        }
        return index.TryGetValue(Canon(key), out int at) ? at : -1;
    }

    // One value for all keys that `Same` calls equal (EntityStore.OrderKey): every number as its double, anything else
    // as its text, nothing as itself. A number and a text never meet: a boxed double is never equal to a string.
    private static readonly object NoKey = new();
    private static object Canon(object? key) =>
        key is null ? NoKey : key is long or int or double ? Convert.ToDouble(key) : key.ToString() ?? "";

    private static bool Same(object? a, object? b) => EntityStore.OrderKey.Instance.Compare(a, b) == 0;

    // `has` compares loosely (Interp.LooseEq: by text unless both are numbers). For a map whose keys are all text or
    // all whole/real numbers that is the same answer as the index gives, so `has` may use it; any other map walks.
    private int _plainKeys;   // 0 not looked at yet, 1 all text, 2 all numbers, 3 neither
    internal bool TryHasFast(object? value, out bool has)
    {
        if (_plainKeys == 0)
        {
            bool text = true, numbers = true;
            foreach (var e in _entries) { if (e.Key is not string) text = false; if (e.Key is not (long or int or double)) numbers = false; }
            _plainKeys = _entries.Count == 0 ? 3 : text ? 1 : numbers ? 2 : 3;
        }
        has = false;
        if (_plainKeys == 1 && value is string || _plainKeys == 2 && value is long or int or double) { has = IndexOf(value) >= 0; return true; }
        return false;
    }

    /// A walk (`target b.Board.~scores as e`) sees each pair as a record, so `e.key` and `e.value` read the
    /// way a record's fields always do.
    public System.Collections.IEnumerator GetEnumerator() =>
        _entries.Select(e => (object?)new Dictionary<string, object?>(StringComparer.Ordinal) { ["key"] = e.Key, ["value"] = e.Value })
                .GetEnumerator();

    public void CopyTo(Array array, int index)
    {
        foreach (var item in this) array.SetValue(item, index++);
    }

    public bool IsSynchronized => false;
    public object SyncRoot => this;
}
