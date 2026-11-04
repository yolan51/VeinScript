using Vein.Compiler.Lexing;

namespace Vein.Compiler.Project;

/// `vein.order` — the PROJECT's order for the hears of an event (D33), when the automatic order (a bundle after what
/// it `need`s) and the bundles' own `order @E { … }` lists are not what this game wants, or collide.
///
/// ```
/// # vein.order
/// @HitLanded
///     action.Moves.Boost
///     action.Fighters.Armor
///     shield.Buffs.Absorb
///     action.Moves.Guard
/// ```
///
/// ONE FILE PER PROJECT, beside its `.veinproj` (else beside the program), as `vein.settings` is: two bundles only
/// meet in a project, so that is where their collisions are settled — including bundles whose source this project
/// cannot edit (a library unpacked from a package). An event listed here takes this list and no bundle's. Each
/// shard is its key, `Author.Bundle.Shard`. Deleting an event's lines gives it back the automatic order.
public sealed class OrderFile
{
    public const string FileName = "vein.order";

    /// One event's list; each shard with the line it is on (1-based), for a diagnostic to point at. `Groups`: its
    /// `group N: Author.Bundle.Shard` and `group N: Author.Bundle.*` lines — where a shard's hears of the event run.
    public sealed record Chain(string Event, IReadOnlyList<(string Key, int Line)> Shards, int Line)
    {
        public IReadOnlyList<(string Pattern, int Group, int Line)> Groups { get; init; } = Array.Empty<(string, int, int)>();

        /// The group this file puts `shardKey`'s hears of the event in: its own line, else its bundle's `*`; null: none.
        public int? GroupOf(string shardKey)
        {
            string bundle = shardKey.LastIndexOf('.') is var dot and > 0 ? shardKey[..dot] + ".*" : "";
            return Groups.LastOrDefault(g => g.Pattern == shardKey) is { Pattern: not null } own ? own.Group
                 : Groups.LastOrDefault(g => g.Pattern == bundle) is { Pattern: not null } all ? all.Group
                 : null;
        }
    }

    public string Path { get; }
    public IReadOnlyList<Chain> Chains { get; }
    /// Lines that are neither `@Event`, a shard key under one, a comment nor blank: (line, text).
    public IReadOnlyList<(int Line, string Text)> Malformed { get; }

    private OrderFile(string path, IReadOnlyList<Chain> chains, IReadOnlyList<(int, string)> malformed)
    {
        Path = path;
        Chains = chains;
        Malformed = malformed;
    }

    public static readonly OrderFile Empty = new("", Array.Empty<Chain>(), Array.Empty<(int, string)>());

    /// The project's file for a program in `startDir`: where `vein.settings` would be.
    public static string Locate(string startDir) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(SettingsFile.Locate(startDir)) ?? startDir, FileName);

    /// Read the project's file; empty when there is none.
    public static OrderFile Load(string startDir)
    {
        string path = Locate(startDir);
        string text;
        try { text = File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch (IOException) { text = ""; }
        return Parse(path, text);
    }

    public static OrderFile Parse(string path, string text)
    {
        var chains = new List<Chain>();
        var malformed = new List<(int, string)>();
        string? ev = null;
        int evLine = 0;
        var shards = new List<(string, int)>();
        var groups = new List<(string, int, int)>();
        void Close()
        {
            if (ev is not null) chains.Add(new Chain(ev, shards.ToList(), evLine) { Groups = groups.ToList() });
            shards.Clear();
            groups.Clear();
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.IndexOf('#') is var hash and >= 0) line = line[..hash];   // a comment, whole-line or after an entry
            line = line.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('@') && IsName(line[1..])) { Close(); ev = line[1..]; evLine = i + 1; continue; }
            // `group 3: shield.Buffs.*` / `group 9: action.Moves.Guard` — 1 to 10.
            if (ev is not null && line.StartsWith("group ", StringComparison.Ordinal) && line.IndexOf(':') is var colon and > 6
                && int.TryParse(line[6..colon].Trim(), out int group) && group is >= 1 and <= 10
                && line[(colon + 1)..].Trim() is var pattern && IsShard(pattern, allowAll: true))
            {
                groups.Add((pattern, group, i + 1));
                continue;
            }
            if (ev is null || !IsShard(line, allowAll: false)) { malformed.Add((i + 1, lines[i])); continue; }
            shards.Add((line, i + 1));
        }
        Close();
        return new OrderFile(path, chains, malformed);
    }

    /// Where line `line` of the file is, for a diagnostic.
    public SourceSpan At(int line) => new(Path, line, 1, 1);

    /// `Author.Bundle.Shard`, or `Author.Bundle.*` where every shard of the bundle is meant.
    private static bool IsShard(string s, bool allowAll)
    {
        var parts = s.Split('.');
        return parts.Length == 3 && IsName(parts[0]) && IsName(parts[1]) && (IsName(parts[2]) || (allowAll && parts[2] == "*"));
    }

    private static bool IsName(string s) =>
        s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_') && s.All(c => char.IsLetterOrDigit(c) || c == '_');
}
