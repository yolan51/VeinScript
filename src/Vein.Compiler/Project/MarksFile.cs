using Vein.Compiler.Lexing;

namespace Vein.Compiler.Project;

/// `vein.marks` — the PROJECT's marks on shards it cannot (or would rather not) edit (D20, the project's marks).
///
/// ```
/// # vein.marks
/// #Banned
///     spam.Bots.*              # every shard (and view, and bridge) of a bundle
///     you.Chat.Spammer         # one
/// #Gameplay
///     action.Moves.*
/// ```
///
/// A shard listed under `#M` carries #M from the start, exactly as if its declaration said `shard X #M` — so
/// `audience #M`, `audience not #M`, `mute #M` and `d.from carries #M` reach it, though its bundle is a library or
/// another author's. Before this a mark came only from code: declared in the shard's own bundle, or `mark !S #M`,
/// which reaches only its own bundle's shards. ONE FILE PER PROJECT, beside `.veinproj`, as `vein.settings` and
/// `vein.order` are. Marks are only added: the file never takes away a mark a bundle declares.
public sealed class MarksFile
{
    public const string FileName = "vein.marks";

    /// One shard (`Author.Bundle.Shard`) or bundle (`Author.Bundle.*`) given a mark, and its line (1-based).
    public sealed record Entry(string Mark, string Pattern, int Line);

    public string Path { get; }
    public IReadOnlyList<Entry> Entries { get; }
    /// Lines that are neither `#Mark`, a shard under one, a comment nor blank: (line, text).
    public IReadOnlyList<(int Line, string Text)> Malformed { get; }

    private MarksFile(string path, IReadOnlyList<Entry> entries, IReadOnlyList<(int, string)> malformed)
    {
        Path = path;
        Entries = entries;
        Malformed = malformed;
    }

    public static readonly MarksFile Empty = new("", Array.Empty<Entry>(), Array.Empty<(int, string)>());

    /// The project's file for a program in `startDir`: where `vein.settings` would be.
    public static string Locate(string startDir) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(SettingsFile.Locate(startDir)) ?? startDir, FileName);

    /// Read the project's file; empty when there is none.
    public static MarksFile Load(string startDir)
    {
        string path = Locate(startDir);
        string text;
        try { text = File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch (IOException) { text = ""; }
        return Parse(path, text);
    }

    public static MarksFile Parse(string path, string text)
    {
        var entries = new List<Entry>();
        var malformed = new List<(int, string)>();
        string? mark = null;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            // `#Banned` opens a mark; `# text` (a space, or nothing, after the #) is a comment, as is `… # text`.
            if (line.StartsWith('#') && line.Length > 1 && IsName(line[1..].Split(' ', '\t')[0]))
            {
                string name = line[1..].Split(' ', '\t')[0];
                string rest = line[(1 + name.Length)..].Trim();
                if (rest.Length > 0 && !rest.StartsWith('#')) { malformed.Add((i + 1, lines[i])); continue; }
                mark = name;
                continue;
            }
            if (line.IndexOf('#') is var hash and >= 0) line = line[..hash].Trim();
            if (line.Length == 0) continue;
            if (mark is null || !IsShard(line)) { malformed.Add((i + 1, lines[i])); continue; }
            entries.Add(new Entry(mark, line, i + 1));
        }
        return new MarksFile(path, entries, malformed);
    }

    /// The marks this file gives the shard `shardKey` (`Author.Bundle.Shard`): its own lines and its bundle's `*`.
    public IReadOnlyList<string> MarksFor(string shardKey)
    {
        string bundle = shardKey.LastIndexOf('.') is var dot and > 0 ? shardKey[..dot] + ".*" : "";
        return Entries.Where(e => e.Pattern == shardKey || e.Pattern == bundle).Select(e => e.Mark).Distinct().ToList();
    }

    /// Where line `line` of the file is, for a diagnostic.
    public SourceSpan At(int line) => new(Path, line, 1, 1);

    private static bool IsShard(string s)
    {
        var parts = s.Split('.');
        return parts.Length == 3 && IsName(parts[0]) && IsName(parts[1]) && (IsName(parts[2]) || parts[2] == "*");
    }

    private static bool IsName(string s) =>
        s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_') && s.All(c => char.IsLetterOrDigit(c) || c == '_');
}
