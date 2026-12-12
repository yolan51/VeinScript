using System.Text.RegularExpressions;
using Vein.Compiler.Ir;
using Vein.Compiler.Parsing;
using Vein.Compiler.Project;

namespace Vein.Compiler.Tooling;

/// THE VOCABULARY, SEARCHABLE (D32 stage 3): every shared shape, mark and event a project can reach — the stdlib, its
/// packages, its `.veinproj` Bundles folders (genesis.Core and the kits) — with its meaning (the `shared("…")`
/// sentence), its fields and who declares it. `veinc vocab` prints it; a search finds a word by its name, its meaning or
/// its fields, so "movement" finds `$Motion`, `$Speed` and `#Moving` though no name says movement.
///
/// Search before you create: a bundle that reuses a word speaks the same vocabulary as every other bundle that does,
/// and a word nobody has is asked for with `veinc vocab propose`.
public static class VocabCatalog
{
    /// The bundle that holds the game vocabulary (Vocabulary.GameBundle). The stdlib keeps the core one.
    public const string VocabularyBundle = Vocabulary.GameBundle;

    /// Kind is a word kind (`shape`, `mark`, `event`) or, from `LoadEverything`, a `builder`, an `fn` or a `format`.
    public sealed record Entry(string Kind, string Name, string Owner, string Key, string? Meaning, IReadOnlyList<string> Fields, bool Standard)
    {
        /// `$Health` / `#Dead` / `@Died` / `&Hero`; a function or a format by its bare name.
        public string Sigiled => Kind switch
        {
            "shape" => "$" + Name, "mark" => "#" + Name, "event" => "@" + Name, "builder" => "&" + Name, _ => Name,
        };

        /// Where it comes from, for a reader: `Registry`, `stdlib`, `package Kit 1.2.0`, `this project`, `built in`.
        public string Source { get; init; } = "";

        /// What a file writes before it can use the bare name: `need "Author.Bundle"`, or null (a registry word,
        /// a built-in format).
        public string? Use { get; init; }

        /// The marks a builder gives and the base it varies (`gives #Hero · from Hero`); a function's `return` type.
        public string? Detail { get; init; }

        /// The entry as a line of code: `$Health { hp: int }`, `&Hero(name: string, hp: int = 10)`, `fn clamp(x: float) return float`.
        public string Head => Kind switch
        {
            "builder" => Sigiled + "(" + string.Join(", ", Fields) + ")",
            "fn" => "fn " + Name + "(" + string.Join(", ", Fields) + ")" + (Detail is { } r ? " return " + r : ""),
            "format" => "format " + Name,
            _ => Sigiled + (Fields.Count > 0 ? " { " + string.Join(", ", Fields) + " }" : ""),
        };
    }

    /// Every word reachable from `startDir`, sorted by kind then name then owner.
    public static IReadOnlyList<Entry> Load(string? startDir) => Sorted(WordEntries(BundleIndex.For(startDir)));

    /// Everything a project can write, not only its words: the shared shapes, marks and events, and the shared builders
    /// (their parameters in binding order, as `bring X ?` writes them), functions and formats, plus the built-in
    /// formats. What `veinc vocab`, `.vein/WORDS.md` and the Workbench's Words tab list. `Load` stays words only:
    /// proposals, the publish gate and "did you mean" are about words.
    public static IReadOnlyList<Entry> LoadEverything(string? startDir)
    {
        var index = BundleIndex.For(startDir);
        var entries = WordEntries(index);
        var signatures = Signatures.For(null, startDir);
        foreach (var (key, b) in index.Builders)
        {
            var parts = key.Split('.');
            var sig = signatures.Builder(parts[..^1], parts[^1]).Hit;
            var fields = sig?.Fields.Select(f => f.Name + ": " + f.Type + (f.Required ? "" : " = " + f.Default)).ToList() ?? new List<string>();
            var detail = new List<string>();
            if (sig is { Marks.Count: > 0 }) detail.Add("gives " + string.Join(" ", sig.Marks.Select(m => "#" + m)));
            if (sig?.Generates is { } g && g.StartsWith('@')) detail.Add("emits " + g);
            if (b.Base is { } baseName) detail.Add("from " + baseName);
            entries.Add(Placed(index, new Entry("builder", b.Name, OwnerOf(key), key, b.Doc, fields, false)
                { Detail = detail.Count > 0 ? string.Join(" · ", detail) : null }));
        }
        foreach (var (key, f) in index.Functions)
            entries.Add(Placed(index, new Entry("fn", f.Name, OwnerOf(key), key, f.Doc,
                f.Params.Select(p => p.Name + ": " + Sig.TypeStr(p.Type)).ToList(), false)
                { Detail = f.Return is null ? null : Sig.TypeStr(f.Return) }));
        foreach (var (key, f) in index.Formats)
            entries.Add(Placed(index, new Entry("format", f.Name, OwnerOf(key), key, f.Doc, Array.Empty<string>(), false)
                { Detail = f.Base is { } fb ? "from " + fb : null }));
        foreach (var (name, label, example) in FormatCatalog.BuiltInFormats)
            entries.Add(new Entry("format", name, "built in", name, label + " — e.g. " + example, Array.Empty<string>(), true)
                { Source = BuiltIn });
        return Sorted(entries);
    }

    private static List<Entry> WordEntries(BundleIndex index)
    {
        var entries = new List<Entry>();
        foreach (var (key, s) in index.Shapes)
            entries.Add(Placed(index, new Entry("shape", s.Name, OwnerOf(key), key, s.Doc,
                s.Members.OfType<FieldDecl>().Select(FieldText).ToList(), Vocabulary.CoreShapes.ContainsKey(s.Name))));
        foreach (var (key, m) in index.Marks)
            entries.Add(Placed(index, new Entry("mark", m.Name, OwnerOf(key), key, m.Doc, Array.Empty<string>(), Vocabulary.StandardMarks.Contains(m.Name))));
        foreach (var (key, e) in index.Events)
            entries.Add(Placed(index, new Entry("event", e.Name, OwnerOf(key), key, e.Doc,
                e.Members.OfType<FieldDecl>().Select(FieldText).ToList(), false)));
        return entries;
    }

    private static List<Entry> Sorted(IEnumerable<Entry> entries) =>
        entries.OrderBy(e => KindOrder(e.Kind)).ThenBy(e => e.Name, StringComparer.Ordinal)
               .ThenBy(e => e.Owner, StringComparer.Ordinal).ToList();

    // ---- where a word comes from ------------------------------------------------------------------------

    public const string Registry = "Registry";
    public const string Stdlib = "stdlib";
    public const string ThisProject = "this project";
    public const string BuiltIn = "built in";

    /// Fills in `Source` and `Use`. A registry word needs no `need` (D36: inlined where code names it); anything
    /// else is reached by its bare name only after `need "Author.Bundle"` (NeedEdit, RULES 17b).
    private static Entry Placed(BundleIndex index, Entry e)
    {
        string source = SourceOf(index, e.Owner);
        return e with { Source = source, Use = source == Registry ? null : $"need \"{e.Owner}\"" };
    }

    private static string SourceOf(BundleIndex index, string owner)
    {
        if (owner == Vocabulary.RegistryBundle) return Registry;
        if (!index.Owners.TryGetValue(owner, out var file)) return Stdlib;
        string full;
        try { full = Path.GetFullPath(file); } catch { return Stdlib; }
        string? root = index.Roots
            .Select(r => { try { return Path.GetFullPath(r).TrimEnd('\\', '/'); } catch { return r; } })
            .Where(r => full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Length).FirstOrDefault();
        if (root is null) return ThisProject;
        if (BundleIndex.IsRegistryRoot(root)) return Registry;
        if (BundleIndex.IsStdlibRoot(root)) return Stdlib;
        if (BundleIndex.IsLibraryRoot(root))
        {
            // The marker VeinLibraries writes: "<Package> <version> — unpacked from its package; …".
            try
            {
                var words = File.ReadAllText(Path.Combine(root, BundleIndex.LibraryMarker)).Split(' ', 3);
                if (words.Length >= 2) return "package " + words[0] + " " + words[1];
            }
            catch (IOException) { }
            return "package " + Path.GetFileName(Path.GetDirectoryName(root) ?? root);
        }
        return BundleIndex.IsOwnRoot(root) ? ThisProject : "bundles " + root;
    }

    /// Registry, stdlib, the packages, other bundle folders, this project, the built-in formats: the order a reader
    /// meets them in `.vein/WORDS.md`.
    public static int SourceOrder(string source) => source switch
    {
        Registry => 0, Stdlib => 1, BuiltIn => 5, ThisProject => 4,
        _ when source.StartsWith("package ", StringComparison.Ordinal) => 2,
        _ => 3,
    };

    /// The entries matching every query word, best first: a word in the name counts most, then in the meaning, then
    /// in a field; the vocabulary's own words rank above a kit's. Words match by stem, so "moving", "mover" and "movement" find one another.
    public static IReadOnlyList<Entry> Search(IReadOnlyList<Entry> all, IReadOnlyList<string> words)
    {
        var stems = words.Select(w => Stem(w.TrimStart('$', '#', '@'))).Where(s => s.Length > 0).ToList();
        if (stems.Count == 0) return all;
        var scored = new List<(Entry Entry, int Score)>();
        foreach (var e in all)
        {
            var name = Words(e.Name).ToList();
            var meaning = Words(e.Meaning ?? "").ToList();
            var fields = e.Fields.SelectMany(f => Words(f.Split(':')[0])).ToList();
            int score = 0;
            bool every = true;
            foreach (var q in stems)
            {
                int s = name.Any(w => Like(w, q)) ? 10 : meaning.Any(w => Like(w, q)) ? 3 : fields.Any(w => Like(w, q)) ? 1 : 0;
                if (s == 0) every = false;
                score += s;
            }
            // The vocabulary itself first: genesis.Core's words and the stdlib's standard ones are the ones to reuse.
            if (every) scored.Add((e, score + (e.Standard || e.Owner == VocabularyBundle ? 4 : 0)));
        }
        return scored.OrderByDescending(x => x.Score).ThenBy(x => KindOrder(x.Entry.Kind))
                     .ThenBy(x => x.Entry.Name, StringComparer.Ordinal).Select(x => x.Entry).ToList();
    }

    /// The words nearest a name someone is about to declare — for a proposal, and for "did you mean".
    public static IReadOnlyList<Entry> Nearest(IReadOnlyList<Entry> all, string name, string? meaning, int take = 5)
    {
        var words = Words(name).Concat(Words(meaning ?? "")).Where(w => w.Length >= 3 && !Stop.Contains(w)).Distinct().ToList();
        return all.Select(e => (Entry: e, Hits: words.Count(w =>
                        Words(e.Name).Any(n => Like(n, w)) || Words(e.Meaning ?? "").Any(m => Like(m, w)))))
                  .Where(x => x.Hits > 0)
                  .OrderByDescending(x => x.Hits).ThenBy(x => x.Entry.Name, StringComparer.Ordinal)
                  .Take(take).Select(x => x.Entry).ToList();
    }

    /// The catalogue as text: one line per word — its sigiled name, who declares it, its fields, then its meaning.
    /// Grouped under SHAPES, MARKS, EVENTS for the whole list; a search's hits stay in their order, best first.
    public static string Render(IReadOnlyList<Entry> entries, bool grouped = true)
    {
        var sb = new System.Text.StringBuilder();
        string? kind = null;
        foreach (var e in entries)
        {
            if (grouped && e.Kind != kind)
            {
                kind = e.Kind;
                sb.AppendLine(KindTitle(kind));
            }
            string detail = e.Kind == "fn" || e.Detail is null ? "" : "   " + e.Detail;
            sb.AppendLine($"  {e.Head}{detail}   ({e.Owner}{(e.Standard ? ", standard" : "")})");
            if (!string.IsNullOrWhiteSpace(e.Meaning)) sb.AppendLine("      " + e.Meaning);
        }
        return sb.ToString();
    }

    // ---- .vein/WORDS.md ----------------------------------------------------------------------------------

    /// Where a project's catalogue is written: beside `.vein/libraries`, regenerated, never edited.
    public const string ProjectFile = ".vein/WORDS.md";

    /// Everything the project at `projectDir` can write, as Markdown for a person, the Workbench or an AI agent: one
    /// section per source (Registry, stdlib, each package, other bundle folders, this project, built-in formats), one
    /// sub-section per bundle with the `need` line it takes, and inside it the shapes, marks, events, builders,
    /// functions and formats, each with its meaning.
    public static string RenderProject(string projectDir, IReadOnlyList<Entry> entries, string today)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"# What {Path.GetFileName(Path.GetFullPath(projectDir).TrimEnd('\\', '/'))} can use");
        sb.AppendLine();
        sb.AppendLine($"Written by `veinc words` on {today}, and again by `veinc restore`, `add` and `remove`, so it matches the");
        sb.AppendLine("installed packages. Regenerated: do not edit.");
        sb.AppendLine();
        sb.AppendLine("- **Search before you declare.** `veinc vocab <words>` finds a word by its name, its meaning or its fields.");
        sb.AppendLine("- **A Registry word needs nothing.** Every other bare name needs its bundle's `need` line, shown above it.");
        sb.AppendLine("- **A word nobody has:** `veinc vocab propose '$Name' \"what it means\" \"field: type = default\"`.");
        sb.AppendLine();
        var counts = entries.GroupBy(e => e.Kind).OrderBy(g => KindOrder(g.Key)).Select(g => $"{g.Count()} {KindTitle(g.Key).ToLowerInvariant()}");
        sb.AppendLine(string.Join(" · ", counts));

        foreach (var source in entries.GroupBy(e => e.Source).OrderBy(g => SourceOrder(g.Key)).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            sb.AppendLine();
            sb.AppendLine($"## {source.Key}{(source.Key is Registry or BuiltIn ? " — no `need`" : "")}");
            foreach (var bundle in source.GroupBy(e => e.Owner).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                if (source.Key is not (Registry or BuiltIn))
                {
                    sb.AppendLine();
                    sb.AppendLine($"### {bundle.Key} — `{bundle.First().Use}`");
                }
                foreach (var kind in bundle.GroupBy(e => e.Kind).OrderBy(g => KindOrder(g.Key)))
                {
                    sb.AppendLine();
                    sb.AppendLine($"**{KindTitle(kind.Key)[0]}{KindTitle(kind.Key)[1..].ToLowerInvariant()}**");
                    sb.AppendLine();
                    foreach (var e in kind.OrderBy(e => e.Name, StringComparer.Ordinal))
                    {
                        string detail = e.Kind == "fn" || e.Detail is null ? "" : $" · {e.Detail}";
                        string meaning = string.IsNullOrWhiteSpace(e.Meaning) ? "" : " — " + e.Meaning.Trim();
                        sb.AppendLine($"- `{e.Head}`{detail}{meaning}");
                    }
                }
            }
        }
        return sb.ToString();
    }

    /// Writes `.vein/WORDS.md` for the project holding `start` (the nearest `.veinproj` up from it, else `start`) when it
    /// changed — the date alone is not a change. Returns the file, or null when the folder cannot be written.
    public static string? WriteProject(string start)
    {
        string projectDir = LibraryPackage.ProjectDir(start);
        string file = Path.Combine(projectDir, ProjectFile);
        var entries = LoadEverything(projectDir);
        string text = RenderProject(projectDir, entries, DateTime.Now.ToString("yyyy-MM-dd"));
        try
        {
            if (File.Exists(file) && WithoutDate(File.ReadAllText(file)) == WithoutDate(text)) return file;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
            return file;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string WithoutDate(string text) => Regex.Replace(text, @"`veinc words` on \d{4}-\d{2}-\d{2}", "");

    /// The proposal for a new word, as a file a vocabulary's owner reads: what it is, its fields, the words that
    /// came nearest, and why they do not do — left for the proposer.
    public static string Proposal(string sigiled, string meaning, IReadOnlyList<string> fields, IReadOnlyList<Entry> nearest, string today)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"# Proposal: `{sigiled}`");
        sb.AppendLine();
        sb.AppendLine($"Proposed {today}. Accepted by adding it to the vocabulary bundle with `shared(\"…\")` and its meaning.");
        sb.AppendLine();
        sb.AppendLine("## What it means");
        sb.AppendLine();
        sb.AppendLine(meaning);
        sb.AppendLine();
        if (fields.Count > 0)
        {
            sb.AppendLine("## Fields");
            sb.AppendLine();
            sb.AppendLine("```vein");
            sb.AppendLine($"shape {sigiled} {{ {string.Join(", ", fields)} }}");
            sb.AppendLine("```");
            sb.AppendLine();
        }
        sb.AppendLine("## The nearest words there are");
        sb.AppendLine();
        if (nearest.Count == 0) sb.AppendLine("None came near.");
        foreach (var e in nearest)
            sb.AppendLine($"- `{e.Sigiled}` ({e.Owner}){(e.Meaning is { Length: > 0 } m ? ": " + m : "")}");
        sb.AppendLine();
        sb.AppendLine("## Why none of these does");
        sb.AppendLine();
        sb.AppendLine("(the proposer writes this)");
        return sb.ToString();
    }

    private static int KindOrder(string kind) => kind switch { "shape" => 0, "mark" => 1, "event" => 2, "builder" => 3, "fn" => 4, _ => 5 };

    private static string KindTitle(string kind) => kind switch
    {
        "shape" => "SHAPES", "mark" => "MARKS", "event" => "EVENTS", "builder" => "BUILDERS", "fn" => "FUNCTIONS", _ => "FORMATS",
    };

    /// `genesis.Core.Words.Health` → `genesis.Core`.
    private static string OwnerOf(string key)
    {
        var parts = key.Split('.');
        return parts.Length >= 2 ? parts[0] + "." + parts[1] : key;
    }

    // With its default when it is a literal: a field only one bundle has needs one (D32 rule 3), so it is part of the word.
    private static string FieldText(FieldDecl f) => RegistryClient.Field(f);

    /// Lower-case words of a name or a sentence: `MaxLevel` → max, level; "World units per second" → world, units…
    private static IEnumerable<string> Words(string text) =>
        Regex.Matches(text, "[A-Z]?[a-z]+|[A-Z]+(?![a-z])|[0-9]+").Select(m => Stem(m.Value)).Where(w => w.Length > 0);

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal) { "the", "and", "its", "for", "who", "one", "per", "that", "this", "with" };

    /// A word's stem: lower case, without the endings that make "movement", "moving" and "mover" one word.
    private static string Stem(string word)
    {
        string w = word.ToLowerInvariant();
        foreach (var end in new[] { "ments", "ment", "ings", "ing", "ions", "ion", "ers", "er", "ed", "es", "s", "e" })
            if (w.Length - end.Length >= 3 && w.EndsWith(end, StringComparison.Ordinal)) return w[..^end.Length];
        return w;
    }

    /// One stem is the other's start: "mov" is like "move". A short word (`hp`, `xp`) only as itself.
    private static bool Like(string a, string b) =>
        a.Length < 3 || b.Length < 3 ? a == b
        : a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);
}
