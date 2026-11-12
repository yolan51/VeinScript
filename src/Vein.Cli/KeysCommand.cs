using Vein.Compiler.Project;

/// `veinc keys` — the keyed marks (D37) and their secrets:
///
///   veinc keys                    every keyed mark this project can reach, who issues it, and whether vein.keys
///                                 has its secret (never the secret itself)
///   veinc keys new '#AcmeKey'     a strong new secret for #AcmeKey in vein.keys (replacing an old one: that is
///                                 how a key is revoked), printed ONCE to hand to the partner; vein.keys is added
///                                 to the project's .gitignore
///
/// The project is the current folder; `--in <dir>` names another. VEIN_KEYS, when set, names the file instead.
static class KeysCommand
{
    public static int Run(string[] args)
    {
        var rest = args.Skip(1).ToList();
        string dir = Path.GetFullPath(Option(rest, "--in") ?? Directory.GetCurrentDirectory());
        if (rest.Count >= 2 && rest[0] == "new") return New(rest[1], dir);
        if (rest.Count > 0)
        {
            Console.Error.WriteLine("usage: veinc keys [--in <dir>]   |   veinc keys new '#Mark' [--in <dir>]");
            return 2;
        }

        var keys = KeysFile.Load(dir);
        var keyed = BundleIndex.For(dir).Marks.Where(kv => kv.Value.Keyed).ToList();
        if (keyed.Count == 0) { Console.WriteLine("no keyed marks here — declare one in a publicator: keyed(\"…\") mark #Name"); return 0; }
        Console.WriteLine($"secrets: {keys.Path}");
        foreach (var (key, mark) in keyed.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            string issuer = string.Join(".", key.Split('.').Take(2));
            Console.WriteLine($"  #{mark.Name,-20} {issuer,-24} {(keys.Has(mark.Name) ? "secret set" : "NO SECRET — veinc keys new '#" + mark.Name + "'")}" +
                              (mark.Doc is { Length: > 0 } doc ? "   " + doc : ""));
        }
        foreach (var (line, text) in keys.Malformed)
            Console.WriteLine($"  {KeysFile.FileName}:{line}: `{text.Trim()}` is not `#Mark = \"secret\"`");
        return 0;
    }

    private static int New(string sigiled, string dir)
    {
        string mark = sigiled.TrimStart('#');
        if (mark.Length == 0 || !mark.All(c => char.IsLetterOrDigit(c) || c == '_'))
        {
            Console.Error.WriteLine($"'{sigiled}' is not a mark name: veinc keys new '#AcmeKey'");
            return 2;
        }
        string path = KeysFile.Locate(dir);
        string secret = KeysFile.NewSecret();
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList()
                                      : new List<string> { "# vein.keys — the secrets that open keyed marks (D37). Never commit this file." };
        int at = lines.FindIndex(l => KeysFile.ParseLine(l.Trim()) is { } kv && kv.Mark == mark);
        string line = $"#{mark} = \"{secret}\"";
        if (at >= 0) lines[at] = line; else lines.Add(line);
        File.WriteAllLines(path, lines);

        // Out of git, beside the file: a secret committed once is a secret for good.
        string ignore = Path.Combine(Path.GetDirectoryName(path)!, ".gitignore");
        if (!File.Exists(ignore) || !File.ReadAllLines(ignore).Any(l => l.Trim() == KeysFile.FileName))
            File.AppendAllText(ignore, (File.Exists(ignore) && !File.ReadAllText(ignore).EndsWith('\n') ? "\n" : "") + KeysFile.FileName + "\n");

        Console.WriteLine($"{(at >= 0 ? "replaced" : "wrote")} #{mark}'s secret in {path}{(at >= 0 ? " — the old one opens nothing now" : "")}");
        Console.WriteLine($"hand it to the partner, once, by a private channel (it is not shown again):\n  {secret}");
        return 0;
    }

    private static string? Option(List<string> rest, string name)
    {
        int at = rest.IndexOf(name);
        if (at < 0 || at + 1 >= rest.Count) return null;
        string value = rest[at + 1];
        rest.RemoveRange(at, 2);
        return value;
    }
}
