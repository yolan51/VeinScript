using ShardECS.Contracts.Components;

namespace Vein.Runtime.SECS;

/// One `target`'s question — "which identities carry these shapes and marks, and none of those" — as the C#
/// backend emits it: one static instance per distinct target in a program, so shards asking the same thing
/// share one population (VeinWorld.Query).
///
/// `Seeds` are the required shapes and marks, each able to say how many carry it and who: a rebuild starts
/// from the smallest. `Reads` is every type the answer depends on — required AND excluded, because gaining
/// `#Frozen` takes an identity OUT of `target $Pos not #Frozen`. `Match` is the whole test for one identity.
public sealed class VeinQuery
{
    public string Key { get; }
    internal readonly Seed[] Seeds;
    internal readonly Type[] Reads;
    internal readonly Func<VeinWorld, int, bool> Match;

    public VeinQuery(string key, Seed[] needs, Type[] excludes, Func<VeinWorld, int, bool> match)
    {
        Key = key;
        Seeds = needs;
        Reads = needs.Select(n => n.Type).Concat(excludes).Distinct().ToArray();
        Match = match;
    }

    internal bool ReadsType(Type t)
    {
        foreach (var r in Reads) if (r == t) return true;
        return false;
    }

    /// A shape or a mark the query requires.
    public static Seed Needs<T>() where T : IComponent =>
        new(typeof(T), static w => w.CountOf<T>(), static w => w.IdsOf<T>());

    public override string ToString() => Key;

    public sealed class Seed(Type type, Func<VeinWorld, int> count, Func<VeinWorld, IEnumerable<int>> ids)
    {
        public Type Type { get; } = type;
        internal readonly Func<VeinWorld, int> Count = count;
        internal readonly Func<VeinWorld, IEnumerable<int>> Ids = ids;
    }
}
