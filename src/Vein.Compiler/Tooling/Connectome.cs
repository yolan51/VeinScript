using System.Text;
using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Vein.Compiler.Parsing;
using Vein.Compiler.Project;

namespace Vein.Compiler.Tooling;

/// <summary>D39: the Connectome — every shard template (D27) a file can see, what each one hears, needs, refuses,
/// writes, gives and says, and how they relate. `veinc connectome &lt;file&gt; [--json]`.</summary>
/// <remarks>
/// <para><b>DISCOVERED, NOT DEMONSTRATED.</b> Everything here is read from the templates' source (the same analysis as
/// `veinc exec`, told the shapes the registry and needed bundles declare), matched by bare name. That two templates
/// fit by their words says nothing about whether they work together: that is what a composition that runs and checks
/// itself shows (vss/compositions, vss/registry.json). The two are kept apart on purpose; every relation carries
/// <see cref="Evidence"/>.</para>
/// <para><b>THE RELATIONS.</b> `feeds`: A says an event B hears, or gives a mark or shape B's `target` needs.
/// `stops`: A gives a mark B's `target` refuses (`not #Dead`). `may clash`: A and B write one field that has no fold —
/// a write clash if they meet on one identity. Those three are links between two named templates, in any words.</para>
/// <para>`alternative` (A and B produce the same thing) and `unproduced` (A needs or hears something no template
/// produces) are about CONTRACTS, so they speak only of the registry's words (D36), the ones every bundle shares.
/// Over every word they drowned: two templates that both ask a host to read a file are not two implementations of
/// anything, and a UI template's own marks are its program's to give, not a capability missing from the world.</para>
/// </remarks>
public static class Connectome
{
    public const string Evidence = "discovered (metadata, untested)";

    public sealed record Setting(string Name, string Type, string Default, string Doc);

    public sealed record Entry(
        string Path, string Author, string Bundle, string Publicator, string Name, string? Doc, string? File, int Line,
        IReadOnlyList<Setting> Settings,
        IReadOnlyList<string> Runs,      // each tick · settled · hear @Died …
        IReadOnlyList<string> Hears,     // @Died
        IReadOnlyList<string> Emits,     // @Arrived
        IReadOnlyList<string> Needs,     // what its targets require: $Position, #Moving
        IReadOnlyList<string> Refuses,   // what its targets exclude: #Dead
        IReadOnlyList<string> Reads,     // $Health.hp
        IReadOnlyList<string> Writes,    // $Position.x (folds sum)
        IReadOnlyList<string> Gives,     // #Dead, $Struck
        IReadOnlyList<string> Takes)     // #Moving (unmarked), $Struck (detached)
    {
        /// Each trigger block on its own (VeinContract facts, `FacultyFacts`): not in `--json`, which stays per template.
        public IReadOnlyList<Trigger> Triggers { get; init; } = Array.Empty<Trigger>();
    }

    /// One `hear` or schedule of a template. `Group` is the hear's D33 group as written in the source (the hear's, else
    /// its shard's, else 5); null for a schedule. `vein.order` files and `order @E { … }` chains are not applied here.
    public sealed record Trigger(string Runs, string? Hears, int? Group, bool Settled, IReadOnlyList<string> Emits, bool ChangesIdentity);

    public sealed record Relation(string Kind, string From, string? To, string Via)
    {
        public string Evidence => Connectome.Evidence;
    }

    public sealed record Result(string Seed, IReadOnlyList<Entry> Templates, IReadOnlyList<Relation> Relations);

    /// The templates visible from `path` (a file, or a folder), and their relations.
    public static Result For(string path) => For(path, includeSeed: false);

    /// `includeSeed`: also the templates written in `path`'s own folder, as a last root (additive: it shadows nothing),
    /// so a faculty's facts can be read from a lone file outside any project (`FacultyFacts`).
    public static Result For(string path, bool includeSeed)
    {
        string full = System.IO.Path.GetFullPath(path);
        string dir = Directory.Exists(full) ? full : System.IO.Path.GetDirectoryName(full) ?? ".";
        var roots = BundleIndex.SearchRoots(dir).ToList();
        if (includeSeed && !roots.Any(r => string.Equals(System.IO.Path.GetFullPath(r).TrimEnd('\\', '/'), dir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)))
            roots.Add(dir);
        var index = BundleIndex.For(roots);

        // The shapes a template may read by bare name: its own bundle's win (ExecutionModel), then the first root's.
        var outside = new Dictionary<string, List<FieldDecl>>(StringComparer.Ordinal);
        foreach (var shape in index.Shapes.Values) outside.TryAdd(shape.Name, shape.Members.OfType<FieldDecl>().ToList());

        var owners = new Dictionary<string, (BundleDecl Bundle, ExecutionModel Model)?>(StringComparer.Ordinal);
        var entries = new List<Entry>();
        foreach (var t in VssFile.Templates(index).OrderBy(t => t.Path, StringComparer.Ordinal))
        {
            if (!owners.TryGetValue(t.OwnerKey, out var owner))
                owners[t.OwnerKey] = owner = Load(t.OwnerKey, index, outside);
            var shard = owner?.Bundle.Members.OfType<PublicatorDecl>().Where(p => p.Name == t.Publicator)
                .SelectMany(p => p.Members).OfType<ShardDecl>().FirstOrDefault(s => s.Shared && s.Name == t.Name);
            entries.Add(Describe(t, shard, owner?.Model.UnitsOf(t.Name).ToList() ?? new List<ExecUnit>()));
        }
        return new Result(full, entries, Relate(entries, RegistryWords(index)));
    }

    /// `$Position`, `#Dead`, `@Arrived` … — the words of the registry bundle (D36), sigil first.
    private static HashSet<string> RegistryWords(BundleIndex index)
    {
        string prefix = Vocabulary.RegistryBundle + ".";
        bool Ours(string key) => key.StartsWith(prefix, StringComparison.Ordinal);
        return index.Shapes.Where(kv => Ours(kv.Key)).Select(kv => "$" + kv.Value.Name)
            .Concat(index.Marks.Where(kv => Ours(kv.Key)).Select(kv => "#" + kv.Value.Name))
            .Concat(index.Events.Where(kv => Ours(kv.Key)).Select(kv => "@" + kv.Value.Name))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static (BundleDecl, ExecutionModel)? Load(string key, BundleIndex index, Dictionary<string, List<FieldDecl>> outside)
    {
        if (!index.Owners.TryGetValue(key, out var file)) return null;
        try
        {
            var bundle = BundleLoader.Load(file, new DiagnosticBag()).Bundles.FirstOrDefault(b => (b.Author ?? "local") + "." + b.Name == key);
            return bundle is null ? null : (bundle, ExecutionModel.Analyze(bundle, outside));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// Every shard written in `file`, shared or not, in a publicator or at the top of its bundle: a developer's own
    /// faculty, which no `.vss` can list (`FacultyFacts` on a file). A top-level shard's path has no publicator
    /// (`*me.Fishing.!Fishing`). The shapes other bundles declare are known, as in `For`.
    public static IReadOnlyList<Entry> Shards(string file)
    {
        string full = System.IO.Path.GetFullPath(file);
        var index = BundleIndex.For(System.IO.Path.GetDirectoryName(full));
        var outside = new Dictionary<string, List<FieldDecl>>(StringComparer.Ordinal);
        foreach (var shape in index.Shapes.Values) outside.TryAdd(shape.Name, shape.Members.OfType<FieldDecl>().ToList());
        IReadOnlyList<BundleDecl> bundles;
        try { bundles = BundleLoader.Load(full, new DiagnosticBag()).Bundles; }
        catch (IOException) { return Array.Empty<Entry>(); }
        catch (UnauthorizedAccessException) { return Array.Empty<Entry>(); }

        var entries = new List<Entry>();
        foreach (var bundle in bundles)
        {
            var model = ExecutionModel.Analyze(bundle, outside);
            string author = bundle.Author ?? "local";
            var placed = bundle.Members.OfType<ShardDecl>().Select(s => (Publicator: (string?)null, Shard: s))
                .Concat(bundle.Members.OfType<PublicatorDecl>().SelectMany(p => p.Members.OfType<ShardDecl>().Select(s => ((string?)p.Name, s))));
            foreach (var (publicator, shard) in placed)
            {
                var at = new SymbolLocation(shard.Span.File is { Length: > 0 } f && System.IO.Path.IsPathRooted(f) ? f : full, shard.Span.Line, shard.Span.Col);
                var t = new VssFile.Template(author, bundle.Name, publicator ?? "", shard.Name, shard.Doc, at);
                var entry = Describe(t, shard, model.UnitsOf(shard.Name).ToList());
                entries.Add(publicator is null ? entry with { Path = $"*{author}.{bundle.Name}.!{shard.Name}", Publicator = "" } : entry);
            }
        }
        return entries;
    }

    private static Entry Describe(VssFile.Template t, ShardDecl? shard, IReadOnlyList<ExecUnit> units)
    {
        var settings = (shard?.Members.OfType<VarDecl>() ?? Enumerable.Empty<VarDecl>())
            .Where(v => v.Tune && v.Init is not null)
            .Select(v => new Setting(v.Name, v.Type?.Name ?? Lower.SettingKind(v)?.ToString().ToLowerInvariant() ?? "",
                SettingsIndex.Spell(v.Init!), v.Doc ?? ""))
            .ToList();

        static IReadOnlyList<string> Set(IEnumerable<string> items) => items.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        static string Item(StateRef r) => r.Kind switch
        {
            StateKind.Shape => "$" + r.Name,
            StateKind.Mark => "#" + r.Name,
            StateKind.Field => $"${r.Name}.{r.Field}",
            _ => r.Resource,
        };

        var writes = units.SelectMany(u => u.Writes).ToList();
        return new Entry(t.Path, t.Author, t.Bundle, t.Publicator, t.Name, t.Doc, t.At?.File, t.At?.Line ?? 0, settings,
            Runs: units.Select(u => u.HearEvent is { } ev ? "hear @" + Bare(ev) : u.Trigger).Distinct(StringComparer.Ordinal).ToList(),
            Hears: Set(units.Where(u => u.HearEvent is not null).Select(u => "@" + Bare(u.HearEvent!))),
            Emits: Set(units.SelectMany(u => u.Emits).Select(e => "@" + Bare(e))),
            Needs: Set(units.SelectMany(u => u.Matches).Select(Item)),
            Refuses: Set(units.SelectMany(u => u.Excludes).Select(Item)),
            Reads: Set(units.SelectMany(u => u.Reads).Where(r => r.Kind is StateKind.Field).Select(Item)),
            Writes: Set(writes.Where(r => r.Kind is StateKind.Field).Select(r => Item(r) + (r.Fold is null ? "" : $" (folds {r.Fold})"))),
            Gives: Set(writes.Where(r => r.Kind is StateKind.Mark or StateKind.Shape && !r.Remove).Select(Item)),
            Takes: Set(writes.Where(r => r.Kind is StateKind.Mark or StateKind.Shape && r.Remove).Select(Item)
                .Concat(writes.Any(r => r.Kind is StateKind.Lifetime) ? new[] { "<entity> (destroys)" } : Array.Empty<string>())))
        {
            Triggers = units.Select(u =>
            {
                var hear = u.HearEvent is { } ev
                    ? shard?.Members.OfType<HearBlock>().FirstOrDefault(h => Bare(h.Event) == Bare(ev))
                    : null;
                return new Trigger(
                    u.HearEvent is { } e ? "hear @" + Bare(e) : u.Trigger,
                    u.HearEvent is { } h ? "@" + Bare(h) : null,
                    u.HearEvent is null ? null : hear?.Group ?? shard?.Group ?? 5,
                    hear?.Settled ?? false,
                    Set(u.Emits.Select(x => "@" + Bare(x))),
                    u.Writes.Any(r => r.IsIdentity));
            }).ToList(),
        };
    }

    /// `Vein.Files.Io.FileLoaded` → `FileLoaded`: relations match by bare name, as a `hear` after `need` does.
    private static string Bare(string name) => name[(name.LastIndexOf('.') + 1)..].TrimStart('@');

    private static IReadOnlyList<Relation> Relate(IReadOnlyList<Entry> all, IReadOnlySet<string> registry)
    {
        var relations = new List<Relation>();
        IEnumerable<string> Produces(Entry e) => e.Emits.Concat(e.Gives);
        IEnumerable<string> Consumes(Entry e) => e.Hears.Concat(e.Needs);

        foreach (var a in all)
            foreach (var b in all.Where(b => !ReferenceEquals(a, b)))
            {
                foreach (var x in Produces(a).Intersect(Consumes(b), StringComparer.Ordinal))
                    relations.Add(new Relation("feeds", a.Path, b.Path, x));
                foreach (var x in a.Gives.Intersect(b.Refuses, StringComparer.Ordinal))
                    relations.Add(new Relation("stops", a.Path, b.Path, x));
            }

        for (int i = 0; i < all.Count; i++)
            for (int j = i + 1; j < all.Count; j++)
            {
                var (a, b) = (all[i], all[j]);
                foreach (var x in Produces(a).Intersect(Produces(b), StringComparer.Ordinal).Where(registry.Contains))
                    relations.Add(new Relation("alternative", a.Path, b.Path, x));
                var unfolded = (Entry e) => e.Writes.Where(w => !w.Contains(" (folds ", StringComparison.Ordinal));
                foreach (var x in unfolded(a).Intersect(unfolded(b), StringComparer.Ordinal))
                    relations.Add(new Relation("may clash", a.Path, b.Path, x));
            }

        var produced = all.SelectMany(Produces).ToHashSet(StringComparer.Ordinal);
        foreach (var b in all)
            foreach (var x in Consumes(b).Where(x => registry.Contains(x) && !produced.Contains(x)))
                relations.Add(new Relation("unproduced", b.Path, null, x));
        return relations;
    }

    // ---- rendering ----------------------------------------------------------------------------------

    public static string Render(Result r)
    {
        var sb = new StringBuilder();
        var names = r.Templates.GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.Count());
        string Short(string path)
        {
            var t = r.Templates.FirstOrDefault(x => x.Path == path);
            return t is not null && names[t.Name] == 1 ? "!" + t.Name : path;
        }
        string Where(Entry t)
        {
            if (t.File is null) return "";
            string file = t.File;
            try
            {
                string rel = System.IO.Path.GetRelativePath(Environment.CurrentDirectory, file);
                if (!rel.StartsWith("..", StringComparison.Ordinal)) file = rel;
            }
            catch (ArgumentException) { }
            return $"{file}:{t.Line}";
        }
        void Line(string label, IEnumerable<string> items)
        {
            var list = items.ToList();
            if (list.Count > 0) sb.Append("    ").Append(label.PadRight(9)).AppendLine(string.Join("  ", list));
        }

        sb.AppendLine($"Connectome — {r.Templates.Count} template(s) visible from {System.IO.Path.GetFileName(r.Seed)}");
        sb.AppendLine("  List one in a .vss by name (`!Name`); its values go in vein.settings under the copy's name.");
        sb.AppendLine();
        foreach (var t in r.Templates)
        {
            sb.AppendLine($"  {t.Path}{(t.Doc is null ? "" : "  — " + t.Doc)}");
            Line("at", new[] { Where(t) }.Where(x => x.Length > 0));
            Line("settings", t.Settings.Select(s => $"{s.Name}: {s.Type} = {s.Default}"));
            Line("runs", t.Runs);
            Line("needs", t.Needs.Concat(t.Refuses.Select(x => "not " + x)));
            Line("reads", t.Reads);
            Line("writes", t.Writes);
            Line("gives", t.Gives);
            Line("takes", t.Takes);
            Line("emits", t.Emits);
            sb.AppendLine();
        }

        sb.AppendLine($"Relations — {Evidence}. What works together is what a composition that checks itself shows.");
        if (r.Relations.Count == 0) sb.AppendLine("  (none)");
        foreach (var rel in r.Relations.Where(x => x.Kind != "unproduced").OrderBy(x => Order(x.Kind)).ThenBy(x => x.From, StringComparer.Ordinal))
            sb.AppendLine(rel.Kind switch
            {
                "feeds" => $"  feeds        {Short(rel.From)} → {Short(rel.To!)}   {rel.Via}",
                "stops" => $"  stops        {Short(rel.From)} ⊣ {Short(rel.To!)}   {rel.Via} (refused by its target)",
                "alternative" => $"  alternative  {Short(rel.From)} ~ {Short(rel.To!)}   both produce {rel.Via}",
                _ => $"  may clash    {Short(rel.From)} × {Short(rel.To!)}   both write {rel.Via}, which has no fold",
            });
        // One line per registry word: who needs it. A host, the runtime or the program may produce it; no template does.
        foreach (var word in r.Relations.Where(x => x.Kind == "unproduced").GroupBy(x => x.Via).OrderBy(g => g.Key, StringComparer.Ordinal))
            sb.AppendLine($"  unproduced   {word.Key} — needed by {string.Join(", ", word.Select(x => Short(x.From)))}; no template produces it");
        return sb.ToString();

        static int Order(string kind) => kind switch { "feeds" => 0, "stops" => 1, "alternative" => 2, _ => 3 };
    }

    /// The shape `--json` prints: plain data, every relation with its evidence.
    public static object Json(Result r) => new
    {
        seed = r.Seed,
        evidence = Evidence,
        templates = r.Templates.Select(t => new
        {
            path = t.Path, author = t.Author, bundle = t.Bundle, publicator = t.Publicator, name = t.Name, doc = t.Doc,
            file = t.File, line = t.Line,
            settings = t.Settings.Select(s => new { name = s.Name, type = s.Type, @default = s.Default, doc = s.Doc }),
            runs = t.Runs, hears = t.Hears, emits = t.Emits, needs = t.Needs, refuses = t.Refuses,
            reads = t.Reads, writes = t.Writes, gives = t.Gives, takes = t.Takes,
        }),
        relations = r.Relations.Select(x => new { kind = x.Kind, from = x.From, to = x.To, via = x.Via, evidence = x.Evidence }),
    };
}
