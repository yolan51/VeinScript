using Vein.Compiler.Diagnostics;
using Vein.Compiler.Lexing;

namespace Vein.Compiler.Ir;

/// D33 — which ROUND each `hear` runs in. An event's ordinary hearers run in rounds: each round reads the payload as
/// the round before it left it, and inside one round D31 holds (every hearer its own copy, the writes folded). A hear's
/// round is a number on it, `@round(k)`, and no attribute means round 0; the runtimes only sort by it.
///
/// Two things give the number:
///   - the AUTOMATIC order: a bundle's hears run after the hears of the bundles it `need`s — its depth in the app's
///     need graph. Code that builds on another bundle has the later word. Only an app (a manifest, or a bundle
///     linked with what it needs) has depths; a bundle compiled alone is depth 0;
///   - `order @E { !A  *you.Kit.!B }`: the listed shards' hears of `@E` run one after another, after every automatic
///     round (`OrderBase` + their place). Lists from several bundles merge when they fit into exactly one chain, and
///     anything else is VS0416, never a silent pick: the PROJECT settles it in `vein.order` (Project/OrderFile),
///     whose list for an event wins over every bundle's.
public static class HearRounds
{
    /// Where an `order` chain starts inside a group: after any need depth an app can have.
    public const int OrderBase = 1000;

    /// Groups 1–10 (`hear @E group 2`, `shard X group 8`, `vein.order`'s `group N:`): every hear is in group 5, the
    /// middle, unless it says otherwise. One group spans `GroupSpan` rounds, so its depths and chain fit inside it.
    public const int DefaultGroup = 5, GroupSpan = 10000;

    /// The group a round number is in.
    public static int GroupOf(int round) => DefaultGroup + (int)Math.Floor((double)round / GroupSpan);

    /// The round a hear runs in (0 without `@round`).
    public static int RoundOf(IReadOnlyList<IrAttr> attrs) =>
        attrs.FirstOrDefault(a => a.Name == "round") is { Args: [var k] } ? Convert.ToInt32(k) : 0;

    /// The event a hear function hears, by its bare name (events unify by it at the link), or null.
    public static string? HeardEvent(IrFunction m) =>
        m.Attrs.FirstOrDefault(a => a.Name == "hear")?.Args.FirstOrDefault() is string ev ? Bare(ev) : null;

    public static string Bare(string key) => key[(key.LastIndexOf('.') + 1)..];

    /// A shard's key, `Author.Bundle.Name` (Lower's `@key`).
    public static string? KeyOf(IrShard s) => s.Attrs.FirstOrDefault(a => a.Name == "key")?.Args.FirstOrDefault() as string;

    /// How a shard key is written in an `order` list: `*Author.Bundle.!Name`.
    public static string Written(string key) =>
        key.LastIndexOf('.') is var dot and > 0 ? $"*{key[..dot]}.!{key[(dot + 1)..]}" : "!" + key;

    /// One bundle as it is lowered: its own `order` lists, and the project's `vein.order` over them. Every listed shard
    /// of THIS bundle must hear the event (VS0415) — checked here, once, for whichever list names it; another bundle's
    /// shard is the link's to check, where it can be seen.
    public static IrModule ApplyOwn(IrModule module, string ownerKey, DiagnosticBag diag, Project.OrderFile project)
    {
        var chains = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var o in module.Orders)
        {
            foreach (var key in o.Shards.Where(k => OwnedBy(k, ownerKey)))
                if (!Hears(module, key, o.Event))
                    diag.Error("VS0415", NoHear($"`order @{o.Event}` lists `!{Bare(key)}`", o.Event), o.Span);
            chains[o.Event] = o.Shards;
        }
        foreach (var c in project.Chains)
        {
            foreach (var (key, line) in c.Shards.Where(s => OwnedBy(s.Key, ownerKey)))
                if (!Hears(module, key, c.Event))
                    diag.Error("VS0415", NoHear($"{Project.OrderFile.FileName} lists `{key}` under @{c.Event}", c.Event), project.At(line));
            if (c.Shards.Count > 0) chains[c.Event] = c.Shards.Select(s => s.Key).ToList();
        }
        var stamped = Stamp(module, chains, depth: 0, project);
        CheckChainsAgainstGroups(new[] { stamped }, chains, module.Orders, diag);
        return stamped;
    }

    /// The parts of an app, principal first, each with its key (`Author.Bundle`) and what it `need`s: every hear
    /// stamped with its round. Called before the merge, which forgets which bundle a shard came from.
    public static IReadOnlyList<IrModule> Link(IReadOnlyList<(string Key, IrModule Module, IReadOnlyList<string> Needs)> parts,
                                               DiagnosticBag diag, Project.OrderFile project)
    {
        var depth = Depths(parts);

        // Every bundle's `order` list for an event, merged; the project's `vein.order` list for it, instead of them all.
        var chains = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var g in parts.SelectMany(p => p.Module.Orders.Select(o => (p.Key, Order: o))).GroupBy(x => x.Order.Event, StringComparer.Ordinal))
        {
            // Another bundle's shard in a list: its own lowering never saw this list, so it is checked here.
            foreach (var (owner, o) in g)
                foreach (var key in o.Shards.Where(k => !OwnedBy(k, owner)))
                    if (parts.FirstOrDefault(p => OwnedBy(key, p.Key)) is { Module: { } m } && !Hears(m, key, o.Event))
                        diag.Error("VS0415", NoHear($"`order @{o.Event}` lists `{Written(key)}`", o.Event), o.Span);
            if (project.Chains.Any(c => c.Event == g.Key && c.Shards.Count > 0)) continue;
            var chain = Merge(g.Select(x => (x.Key, x.Order.Shards)).ToList(), out var problem);
            if (problem is not null)
                diag.Error("VS0416", $"`order @{g.Key}` is written in {string.Join(" and ", g.Select(x => x.Key).Distinct())}, and {problem}. " +
                    $"Settle it for this project in {Project.OrderFile.FileName}, beside its .veinproj — a line `@{g.Key}`, then one shard a " +
                    $"line, which wins over every bundle's list; for example: @{g.Key}, " + string.Join(", ", chain) + ".", g.First().Order.Span);
            chains[g.Key] = chain;
        }
        foreach (var c in project.Chains.Where(c => c.Shards.Count > 0)) chains[c.Event] = c.Shards.Select(s => s.Key).ToList();
        foreach (var (line, text) in project.Malformed)
            diag.Warning("VS0417", $"{Project.OrderFile.FileName}: `{text.Trim()}` is neither `@Event`, a shard `Author.Bundle.Shard` " +
                "under one, nor `group N: Author.Bundle.Shard` (or `.*`, N from 1 to 10), so it orders nothing.", project.At(line));

        var stamped = parts.Select((p, i) => Stamp(p.Module, chains, depth[i], project)).ToList();
        CheckChainsAgainstGroups(stamped, chains, parts.SelectMany(p => p.Module.Orders).ToList(), diag);
        return stamped;
    }

    /// A chain runs its shards in its order, each in its group — so a chain that puts a later group's shard before an
    /// earlier group's says two things at once (VS0416).
    private static void CheckChainsAgainstGroups(IReadOnlyList<IrModule> modules, IReadOnlyDictionary<string, IReadOnlyList<string>> chains,
                                                 IReadOnlyList<IrOrder> orders, DiagnosticBag diag)
    {
        foreach (var (ev, chain) in chains)
        {
            var rounds = chain.Select(key => (key, round: modules.SelectMany(m => m.Shards).Where(s => KeyOf(s) == key)
                                  .SelectMany(s => s.Methods).Where(m => HeardEvent(m) == ev && !m.Attrs.Any(a => a.Name == "settled"))
                                  .Select(m => (int?)RoundOf(m.Attrs)).FirstOrDefault()))
                              .Where(x => x.round is not null).ToList();
            for (int i = 1; i < rounds.Count; i++)
                if (rounds[i].round < rounds[i - 1].round)
                {
                    var at = orders.FirstOrDefault(o => o.Event == ev)?.Span ?? default;
                    diag.Error("VS0416", $"The order for @{ev} puts {rounds[i - 1].key} (group {GroupOf(rounds[i - 1].round!.Value)}) before " +
                        $"{rounds[i].key} (group {GroupOf(rounds[i].round!.Value)}), but a lower group always runs first. Move one of them to " +
                        "the other's group, or change the order.", at);
                    break;
                }
        }
    }

    private static bool OwnedBy(string shardKey, string bundleKey) =>
        shardKey.Length > bundleKey.Length && shardKey.StartsWith(bundleKey, StringComparison.Ordinal) && shardKey[bundleKey.Length] == '.'
        && shardKey.IndexOf('.', bundleKey.Length + 1) < 0;

    private static string NoHear(string what, string ev) =>
        $"{what}, but that shard has no `hear @{ev}` — a place in the order is a place for its hears of @{ev}. " +
        "Add the hear, or take it off the list.";

    /// Each part's depth in the need graph: 0 for one that needs no other part, else one more than the deepest it
    /// needs. A cycle (refused elsewhere) counts as no edge.
    private static int[] Depths(IReadOnlyList<(string Key, IrModule Module, IReadOnlyList<string> Needs)> parts)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < parts.Count; i++) index.TryAdd(parts[i].Key, i);
        var depth = new int[parts.Count];
        var state = new int[parts.Count];   // 0 unseen, 1 on the path, 2 done
        int Visit(int i)
        {
            if (state[i] == 2) return depth[i];
            if (state[i] == 1) return -1;
            state[i] = 1;
            int d = 0;
            foreach (var n in parts[i].Needs)
                if (index.TryGetValue(n, out var j) && j != i && Visit(j) is var nd and >= 0) d = Math.Max(d, nd + 1);
            state[i] = 2;
            return depth[i] = d;
        }
        for (int i = 0; i < parts.Count; i++) Visit(i);
        return depth;
    }

    /// Lists that each say "this, then this": one chain when exactly one fits them all. Otherwise `problem` says why
    /// not, and the chain returned is a suggestion (first-listed first) for the message.
    public static IReadOnlyList<string> Merge(IReadOnlyList<(string Bundle, IReadOnlyList<string> Keys)> lists, out string? problem)
    {
        problem = null;
        var nodes = lists.SelectMany(l => l.Keys).Distinct(StringComparer.Ordinal).ToList();
        var after = nodes.ToDictionary(n => n, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        var before = nodes.ToDictionary(n => n, _ => 0, StringComparer.Ordinal);
        var said = new Dictionary<(string, string), string>();
        foreach (var (bundle, keys) in lists)
            for (int i = 1; i < keys.Count; i++)
            {
                said.TryAdd((keys[i - 1], keys[i]), bundle);
                if (after[keys[i - 1]].Add(keys[i])) before[keys[i]]++;
            }

        var chain = new List<string>();
        var left = new List<string>(nodes);
        while (left.Count > 0)
        {
            var ready = left.Where(n => before[n] == 0).ToList();
            if (ready.Count == 0)
            {
                var (a, b) = said.Keys.FirstOrDefault(e => left.Contains(e.Item1) && left.Contains(e.Item2) && said.ContainsKey((e.Item2, e.Item1)));
                if (a is null) (a, b) = said.Keys.First(e => left.Contains(e.Item1) && left.Contains(e.Item2));
                problem ??= said.TryGetValue((b, a), out var other)
                    ? $"they contradict: {said[(a, b)]} puts {Written(a)} before {Written(b)}, {other} puts it after"
                    : $"they go round in a circle through {Written(a)} and {Written(b)}";
                chain.AddRange(left);
                break;
            }
            if (ready.Count > 1)
                problem ??= $"nothing says whether {Written(ready[0])} or {Written(ready[1])} comes first";
            var next = ready[0];
            chain.Add(next);
            left.Remove(next);
            foreach (var n in after[next]) before[n]--;
        }
        return chain;
    }

    /// Whether `module` has the shard `key` with an ordinary (not settled) hear of `ev`.
    private static bool Hears(IrModule module, string key, string ev) =>
        module.Shards.Any(s => KeyOf(s) == key && s.Methods.Any(m => HeardEvent(m) == ev && !m.Attrs.Any(a => a.Name == "settled")));

    /// Every ordinary hear in `module` given its round: its shard's place in the event's chain, else `depth`.
    /// Every ordinary hear in `module` given its round: `(group − 5) × GroupSpan` plus, inside the group, its shard's
    /// place in the event's chain (after `OrderBase`), else `depth`. The group is the project's `vein.order` line for
    /// it, else the hear's `@group` (its own or its shard's), else 5 — so a program that names none keeps round 0.
    private static IrModule Stamp(IrModule module, IReadOnlyDictionary<string, IReadOnlyList<string>> chains, int depth,
                                  Project.OrderFile project)
    {
        var shards = module.Shards.Select(s =>
        {
            string? key = KeyOf(s);
            bool changed = false;
            var methods = s.Methods.Select(m =>
            {
                if (HeardEvent(m) is not { } ev || m.Attrs.Any(a => a.Name is "settled")) return m;
                int place = key is not null && chains.TryGetValue(ev, out var chain) ? IndexOf(chain, key) : -1;
                int group = (key is null ? null : project.Chains.LastOrDefault(c => c.Event == ev)?.GroupOf(key))
                            ?? (m.Attrs.FirstOrDefault(a => a.Name == "group") is { Args: [var g] } ? Convert.ToInt32(g) : DefaultGroup);
                int round = (group - DefaultGroup) * GroupSpan + (place >= 0 ? OrderBase + place : depth);
                var attrs = m.Attrs.Where(a => a.Name != "round").ToList();
                if (round != 0) attrs.Add(IrAttr.Of("round", round));
                if (attrs.Count == m.Attrs.Count && RoundOf(m.Attrs) == round) return m;
                changed = true;
                return m with { Attrs = attrs };
            }).ToList();
            return changed ? s with { Methods = methods } : s;
        }).ToList();
        return module with { Shards = shards };
    }

    private static int IndexOf(IReadOnlyList<string> chain, string key)
    {
        for (int i = 0; i < chain.Count; i++) if (chain[i] == key) return i;
        return -1;
    }
}
