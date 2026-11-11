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

    public sealed record Entry(string Kind, string Name, string Owner, string Key, string? Meaning, IReadOnlyList<string> Fields, bool Standard)
    {
        /// `$Health` / `#Dead` / `@Died`.
        public string Sigiled => (Kind switch { "shape" => "$", "mark" => "#", _ => "@" }) + Name;
    }

    /// Every word reachable from `startDir`, sorted by kind then name then owner.
    public static IReadOnlyList<Entry> Load(string? startDir)
    {
        var index = BundleIndex.For(startDir);
        var entries = new List<Entry>();
        foreach (var (key, s) in index.Shapes)
            entries.Add(new Entry("shape", s.Name, OwnerOf(key), key, s.Doc,
                s.Members.OfType<FieldDecl>().Select(FieldText).ToList(), Vocabulary.CoreShapes.ContainsKey(s.Name)));
        foreach (var (key, m) in index.Marks)
            entries.Add(new Entry("mark", m.Name, OwnerOf(key), key, m.Doc, Array.Empty<string>(), Vocabulary.StandardMarks.Contains(m.Name)));
        foreach (var (key, e) in index.Events)
            entries.Add(new Entry("event", e.Name, OwnerOf(key), key, e.Doc,
                e.Members.OfType<FieldDecl>().Select(FieldText).ToList(), false));
        return entries.OrderBy(e => KindOrder(e.Kind)).ThenBy(e => e.Name, StringComparer.Ordinal)
                      .ThenBy(e => e.Owner, StringComparer.Ordinal).ToList();
    }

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
                sb.AppendLine(kind switch { "shape" => "SHAPES", "mark" => "MARKS", _ => "EVENTS" });
            }
            string fields = e.Fields.Count > 0 ? " { " + string.Join(", ", e.Fields) + " }" : "";
            sb.AppendLine($"  {e.Sigiled}{fields}   ({e.Owner}{(e.Standard ? ", standard" : "")})");
            if (!string.IsNullOrWhiteSpace(e.Meaning)) sb.AppendLine("      " + e.Meaning);
        }
        return sb.ToString();
    }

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

    private static int KindOrder(string kind) => kind switch { "shape" => 0, "mark" => 1, _ => 2 };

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
