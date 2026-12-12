using System.Text;

namespace Vein.Compiler.Tooling;

/// <summary>VeinContract's facts: what a faculty — a set of shard templates — consumes, emits, modifies and refuses,
/// when it runs, and how many commits its answer to one outside event spans. `veinc connectome &lt;path&gt; --faculty
/// [templates…]`, and `FacultyFacts.For` for VeinAtlas (the faculty contract's `effects`).</summary>
/// <remarks>
/// <para><b>COMPUTED, NEVER TYPED.</b> Everything here comes from the Connectome (the execution model over the templates'
/// source). A person writes a faculty's guarantees; the compiler writes these, and a contract never lets one stand in
/// for the other.</para>
/// <para><b>COMMITS.</b> Every handled event is its own commit point, and `emit` queues until the event's handlers
/// finish (docs/ai/1-LANGUAGE.md, "hear, emit, the queue"). So a faculty whose whole answer to `@TradeRequested` is in
/// that event's handlers changes structure in ONE commit: no other faculty sees half of it. If it emits an event it
/// hears itself and changes identity state there too, the answer spans more than one, and what lands between them is
/// visible to everyone. Field writes are immediate either way: later hearers of the same event read them.</para>
/// <para><b>NOT HERE (yet).</b> `spawn` (the execution model does not record it), `vein.order` files and `order @E`
/// chains (the group shown is the one written on the hear or its shard).</para>
/// </remarks>
public static class FacultyFacts
{
    public const string Format = "vein-faculty-facts/1";

    /// An outside trigger and what follows from it inside the faculty. `Chain`: the events handled, the outside one
    /// first; `Commits`: how many of them change identity state (at least 1).
    public sealed record Run(string Trigger, int? Group, bool Settled, string Template, IReadOnlyList<string> Chain, int Commits);

    public sealed record Facts(
        IReadOnlyList<string> Templates,
        IReadOnlyList<string> Unknown,      // names asked for that are no template visible from the path (or more than one)
        IReadOnlyList<string> Consumes,     // events heard from outside the faculty
        IReadOnlyList<string> Emits,        // every event it says
        IReadOnlyList<string> Internal,     // events it both says and hears: a step inside its own answer
        IReadOnlyList<string> Modifies,     // shapes whose fields it writes, or that it attaches or detaches
        IReadOnlyList<string> Writes,       // fields, with the fold when there is one
        IReadOnlyList<string> Unfolded,     // fields it writes with no fold: where another writer would clash
        IReadOnlyList<string> Gives,        // marks and shapes it puts on
        IReadOnlyList<string> Takes,        // marks and shapes it removes
        bool Destroys,
        IReadOnlyList<string> Needs,        // what its targets require
        IReadOnlyList<string> Refuses,      // what its targets exclude
        IReadOnlyList<string> Reads,
        IReadOnlyList<Run> Runs,
        IReadOnlyList<Connectome.Setting> Settings)
    {
        /// The most commits any outside trigger's answer spans (0: it runs on nothing).
        public int MaxCommits => Runs.Count == 0 ? 0 : Runs.Max(r => r.Commits);
    }

    /// The faculty made of `templates` (a path `*a.B.P.!T`, or `!T` / `T` when one template visible from `path` has that
    /// name); none named: for a file, every shard written in it, shared or not (`Connectome.Shards`: a developer's own
    /// faculty counts, not only templates); for a folder, every template written under it.
    public static Facts For(string path, IReadOnlyList<string> templates)
    {
        if (templates.Count == 0 && File.Exists(path)) return Of(Connectome.Shards(path));
        var all = Connectome.For(path, includeSeed: true).Templates;
        var chosen = new List<Connectome.Entry>();
        var unknown = new List<string>();
        if (templates.Count == 0)
        {
            string full = Path.GetFullPath(path);
            chosen.AddRange(all.Where(t => t.File is { } f && (Path.GetFullPath(f) == full ||
                Path.GetFullPath(f).StartsWith(full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))));
        }
        foreach (var name in templates)
        {
            var hits = all.Where(t => t.Path == name).ToList();
            if (hits.Count == 0) hits = all.Where(t => t.Name == name.TrimStart('!')).ToList();
            if (hits.Count == 1) { if (!chosen.Contains(hits[0])) chosen.Add(hits[0]); }
            else unknown.Add(hits.Count == 0 ? name : $"{name} (one of {hits.Count}: name it by path)");
        }
        return Of(chosen) with { Unknown = unknown };
    }

    public static Facts Of(IReadOnlyList<Connectome.Entry> chosen)
    {
        static IReadOnlyList<string> Set(IEnumerable<string> items) =>
            items.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

        var triggers = chosen.SelectMany(t => t.Triggers.Select(g => (Template: t, Trigger: g))).ToList();
        var emits = Set(chosen.SelectMany(t => t.Emits));
        var hears = Set(chosen.SelectMany(t => t.Hears));
        var inside = emits.Intersect(hears, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);

        var runs = new List<Run>();
        foreach (var (template, trigger) in triggers.Where(x => x.Trigger.Hears is null || !inside.Contains(x.Trigger.Hears)))
        {
            var chain = new List<string>();
            if (trigger.Hears is { } outside) chain.Add(outside);
            int commits = trigger.ChangesIdentity ? 1 : 0;
            var queue = new Queue<string>(trigger.Emits.Where(inside.Contains));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (queue.Count > 0)
            {
                string ev = queue.Dequeue();
                if (!seen.Add(ev)) continue;
                chain.Add(ev);
                var hearers = triggers.Where(x => x.Trigger.Hears == ev).Select(x => x.Trigger).ToList();
                if (hearers.Any(h => h.ChangesIdentity)) commits++;
                foreach (var next in hearers.SelectMany(h => h.Emits).Where(inside.Contains)) queue.Enqueue(next);
            }
            runs.Add(new Run(trigger.Runs, trigger.Group, trigger.Settled, template.Path, chain, Math.Max(1, commits)));
        }

        static string ShapeOf(string field) => field.Split('.')[0];
        var writes = Set(chosen.SelectMany(t => t.Writes));
        var gives = Set(chosen.SelectMany(t => t.Gives));
        var takes = Set(chosen.SelectMany(t => t.Takes).Where(x => !x.StartsWith('<')));
        return new Facts(
            Templates: chosen.Select(t => t.Path).ToList(),
            Unknown: Array.Empty<string>(),
            Consumes: Set(hears.Where(h => !inside.Contains(h))),
            Emits: emits,
            Internal: Set(inside),
            Modifies: Set(writes.Select(ShapeOf).Concat(gives.Concat(takes).Where(x => x.StartsWith('$')))),
            Writes: writes,
            Unfolded: Set(writes.Where(w => !w.Contains(" (folds ", StringComparison.Ordinal))),
            Gives: gives,
            Takes: takes,
            Destroys: chosen.Any(t => t.Takes.Any(x => x.StartsWith('<'))),
            Needs: Set(chosen.SelectMany(t => t.Needs)),
            Refuses: Set(chosen.SelectMany(t => t.Refuses)),
            Reads: Set(chosen.SelectMany(t => t.Reads)),
            Runs: runs,
            Settings: chosen.SelectMany(t => t.Settings).ToList());
    }

    /// The card a person or an LLM reads first: one line per fact.
    public static string Render(Facts f)
    {
        var sb = new StringBuilder();
        void Line(string label, IEnumerable<string> items)
        {
            var list = items.ToList();
            if (list.Count > 0) sb.Append("  ").Append(label.PadRight(10)).AppendLine(string.Join(" · ", list));
        }
        sb.AppendLine($"Faculty facts — {f.Templates.Count} template(s), computed by the compiler (never typed)");
        Line("templates", f.Templates);
        Line("consumes", f.Consumes);
        Line("emits", f.Emits);
        Line("inside", f.Internal);
        Line("modifies", f.Modifies);
        Line("writes", f.Writes);
        Line("gives", f.Gives);
        Line("takes", f.Takes.Concat(f.Destroys ? new[] { "destroys identities" } : Array.Empty<string>()));
        Line("needs", f.Needs.Concat(f.Refuses.Select(x => "not " + x)));
        Line("reads", f.Reads);
        foreach (var r in f.Runs)
            sb.Append("  ").Append("runs".PadRight(10)).AppendLine(
                r.Trigger + (r.Group is { } g ? $", group {g}" : "") + (r.Settled ? ", settled" : "") + ", " + Commits(r) +
                (r.Chain.Count > 1 ? "  (" + string.Join(" → ", r.Chain) + ")" : ""));
        if (f.Unfolded.Count > 0)
            sb.AppendLine($"  may clash {string.Join(" · ", f.Unfolded)}: written with no fold, so another writer of one identity clashes");
        Line("settings", f.Settings.Select(s => $"{s.Name}: {s.Type} = {s.Default}"));
        foreach (var u in f.Unknown) sb.AppendLine($"  unknown   {u}");
        return sb.ToString();
    }

    public static string Commits(Run r) => r.Commits == 1
        ? "one commit (its structural changes land together)"
        : $"spans {r.Commits} commits (other faculties can see the state between them)";

    /// The shape `--json` prints (and VeinAtlas stores): plain data.
    public static object Json(Facts f) => new
    {
        format = Format,
        evidence = "computed by the compiler from the templates' source",
        templates = f.Templates, unknown = f.Unknown,
        consumes = f.Consumes, emits = f.Emits, @internal = f.Internal,
        modifies = f.Modifies, writes = f.Writes, unfolded = f.Unfolded, gives = f.Gives, takes = f.Takes, destroys = f.Destroys,
        needs = f.Needs, refuses = f.Refuses, reads = f.Reads,
        runs = f.Runs.Select(r => new { trigger = r.Trigger, group = r.Group, settled = r.Settled, template = r.Template, chain = r.Chain, commits = r.Commits }),
        maxCommits = f.MaxCommits,
        settings = f.Settings.Select(s => new { name = s.Name, type = s.Type, @default = s.Default, doc = s.Doc }),
    };
}
