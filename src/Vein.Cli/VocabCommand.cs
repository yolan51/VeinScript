using System.Text.Json;
using Vein.Compiler.Project;
using Vein.Compiler.Tooling;

/// `veinc vocab` — the shared vocabulary, searched before anyone declares a new word (D32 stage 3):
///
///   veinc vocab                          every shared shape, mark and event this project can reach
///   veinc vocab movement                 the words about movement — by name, meaning or field, best first (--all: past 20)
///   veinc vocab health --json            the same, as JSON (a catalogue page is built from it)
///   veinc vocab propose '$Shield' "Damage soaked before health." "hp: float = 0.0"
///                                        asks for a word nobody has: a proposal file in the vocabulary's
///                                        repo (vocabulary/proposals/), with the nearest words there are
///
/// The project is the current folder (its `.veinproj` Bundles folders, its packages, the stdlib); `--in <dir>` names
/// another. A proposal goes beside the bundle that holds the game vocabulary (genesis.Core) when the project can see
/// it, else under the current folder; `--to <dir>` names the folder.
static class VocabCommand
{
    public static int Run(string[] args)
    {
        var rest = args.Skip(1).ToList();
        string dir = Option(rest, "--in") ?? Directory.GetCurrentDirectory();
        bool json = rest.Remove("--json");
        bool every = rest.Remove("--all");
        var all = VocabCatalog.Load(dir);

        if (rest.Count > 0 && rest[0] == "propose") return Propose(rest.Skip(1).ToList(), all, dir);

        var found = VocabCatalog.Search(all, rest);
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(found.Select(e => new
            {
                kind = e.Kind, name = e.Name, owner = e.Owner, key = e.Key, meaning = e.Meaning, fields = e.Fields, standard = e.Standard,
            }), new JsonSerializerOptions { WriteIndented = true }));
        else if (found.Count == 0)
            Console.WriteLine($"No word for \"{string.Join(" ", rest)}\". Ask for one: veinc vocab propose '$Name' \"what it means\" \"field: type = default\" …");
        else if (rest.Count == 0)
            Console.Write(VocabCatalog.Render(found));
        else
        {
            // The best twenty: a word that only shares a stem with a meaning's verb is rarely the one wanted.
            Console.Write(VocabCatalog.Render(every ? found : found.Take(20).ToList(), grouped: false));
            if (!every && found.Count > 20) Console.WriteLine($"  … {found.Count - 20} more (--all)");
        }
        return 0;
    }

    private static int Propose(List<string> rest, IReadOnlyList<VocabCatalog.Entry> all, string dir)
    {
        string? to = Option(rest, "--to");
        if (rest.Count < 2 || rest[0].Length < 2 || rest[0][0] is not ('$' or '#' or '@'))
        {
            Console.Error.WriteLine("usage: veinc vocab propose <$Shape|#Mark|@Event> \"what it means\" [\"field: type = default\" …] [--to <dir>]");
            return 2;
        }
        string sigiled = rest[0], meaning = rest[1];
        string name = sigiled[1..];
        var fields = rest.Skip(2).ToList();

        // Already there, under this name: nothing to ask for.
        if (all.FirstOrDefault(e => e.Name == name && e.Sigiled[0] == sigiled[0]) is { } have)
        {
            Console.WriteLine($"{have.Sigiled} is already a word ({have.Owner}){(have.Meaning is { } m ? ": " + m : "")}");
            return 1;
        }

        var nearest = VocabCatalog.Nearest(all, name, meaning);
        string folder = to ?? Path.Combine(VocabularyRoot(dir) ?? dir, "vocabulary", "proposals");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, name + ".md");
        File.WriteAllText(file, VocabCatalog.Proposal(sigiled, meaning, fields, nearest, DateTime.Now.ToString("yyyy-MM-dd")));
        Console.WriteLine($"wrote {file}");
        if (nearest.Count > 0)
            Console.WriteLine("the nearest words there are: " + string.Join(", ", nearest.Select(e => e.Sigiled)) + " — say in the file why none of them does");
        return 0;
    }

    /// The repo that holds the game vocabulary: the folder above genesis.Core's `kits/` (VeinGenesis), when the
    /// project can see it.
    private static string? VocabularyRoot(string dir)
    {
        var index = BundleIndex.For(dir);
        if (!index.Owners.TryGetValue("genesis.Core", out var file)) return null;
        for (var d = Path.GetDirectoryName(file); d is not null; d = Path.GetDirectoryName(d))
            if (string.Equals(Path.GetFileName(d), "kits", StringComparison.OrdinalIgnoreCase)) return Path.GetDirectoryName(d);
        return null;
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
