using System.Security.Cryptography;
using System.Text;

namespace Vein.Compiler.Project;

/// `vein.keys` — the secrets that open keyed marks (D37). NEVER COMMITTED: `veinc keys new` writes it and adds it to
/// the project's `.gitignore`.
///
/// ```
/// # vein.keys
/// #AcmeKey = "pk_7f3a91c2e4b8…"
/// #BoltKey = "pk_19c2d8805b3e…"
/// ```
///
/// A keyed mark (`keyed("…") mark #AcmeKey`) is given only by its own bundle, and only to a sender whose string
/// `opens #AcmeKey` — equals the secret here. The compiler reads this file for nothing but VS0429 (a keyed mark with
/// no secret); the RUNTIMES read it when the program starts (Interp, VeinWorld.Opens), so a secret is never in the IR,
/// the generated C#, vein.lock or a log. ONE FILE PER PROJECT, beside `.veinproj`, as `vein.marks` is — or the file
/// the VEIN_KEYS environment variable names, which wins, so a deployment keeps its secrets out of the project folder.
public sealed class KeysFile
{
    public const string FileName = "vein.keys";

    public string Path { get; }
    private readonly IReadOnlyDictionary<string, string> _secrets;
    /// Lines that are neither `#Mark = "secret"`, a comment nor blank: (line, text).
    public IReadOnlyList<(int Line, string Text)> Malformed { get; }

    private KeysFile(string path, IReadOnlyDictionary<string, string> secrets, IReadOnlyList<(int, string)> malformed)
    {
        Path = path;
        _secrets = secrets;
        Malformed = malformed;
    }

    public static readonly KeysFile Empty = new("", new Dictionary<string, string>(), Array.Empty<(int, string)>());

    /// The project's file for a program in `startDir`: VEIN_KEYS when set, else where `vein.settings` would be.
    public static string Locate(string startDir) =>
        Environment.GetEnvironmentVariable("VEIN_KEYS") is { Length: > 0 } named
            ? named
            : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(SettingsFile.Locate(startDir)) ?? startDir, FileName);

    public static KeysFile Load(string startDir)
    {
        string path = Locate(startDir);
        string text;
        try { text = File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch (IOException) { text = ""; }
        return Parse(path, text);
    }

    public static KeysFile Parse(string path, string text)
    {
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        var malformed = new List<(int, string)>();
        int n = 0;
        foreach (var raw in text.Split('\n'))
        {
            n++;
            string line = raw.Trim();
            // Blank, or a comment: `# …` — a `#` NOT followed by a mark's name (`#AcmeKey`).
            if (line.Length == 0 || line[0] == '#' && (line.Length == 1 || !char.IsLetter(line[1]))) continue;
            if (ParseLine(line) is { } kv) secrets[kv.Mark] = kv.Secret;
            else malformed.Add((n, raw));
        }
        return new KeysFile(path, secrets, malformed);
    }

    /// `#Mark = "secret"` → (Mark, secret); null when the line is not one.
    public static (string Mark, string Secret)? ParseLine(string line)
    {
        int eq = line.IndexOf('=');
        if (!line.StartsWith('#') || eq < 2) return null;
        string mark = line[1..eq].Trim();
        string value = line[(eq + 1)..].Trim();
        if (mark.Length == 0 || !mark.All(c => char.IsLetterOrDigit(c) || c == '_')) return null;
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"') return null;
        return (mark, value[1..^1]);
    }

    public bool Has(string mark) => _secrets.ContainsKey(mark);

    /// Does `candidate` open #mark? Compared in constant time, so how long the answer takes says nothing about how
    /// much of a guess was right. False for a mark with no secret.
    public bool Opens(string mark, string? candidate) =>
        _secrets.TryGetValue(mark, out var secret) && candidate is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(candidate));

    /// A new secret: 32 random bytes as hex, prefixed `vk_` so a leaked one is easy to search for.
    public static string NewSecret() => "vk_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
}
