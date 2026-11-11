using System.Text.Json;
using Vein.Compiler.Project;
using Vein.Compiler.Tooling;

/// `veinc vocab` — the shared vocabulary, searched before anyone declares a new word (D32 stage 3):
///
///   veinc vocab                          every shared shape, mark and event this project can reach
///   veinc vocab movement                 the words about movement — by name, meaning or field, best first (--all: past 20)
///   veinc vocab health --json            the same, as JSON (a catalogue page is built from it)
///   veinc vocab --registry --json        the registry's words alone: the words.json the registry service publishes
///   veinc vocab gate <dir> [--propose]   before publishing: every word the bundles in <dir> share is the
///                                        registry's or asked for, or it blocks (exit 1)
///   veinc vocab propose '$Shield' "Damage soaked before health." "hp: float = 0.0" [--why "…"]
///                                        asks for a word nobody has: to the Registry service when VEIN_REGISTRY
///                                        names one (its key in VEIN_REGISTRY_KEY), else a proposal file in the
///                                        registry's proposals/ folder, with the nearest words there are
///
/// The project is the current folder (its `.veinproj` Bundles folders, its packages, the stdlib); `--in <dir>` names
/// another. A proposal goes into the registry's own proposals/ folder (D36), else under the current folder; `--to <dir>` names the folder.
/// With VEIN_REGISTRY set (`http://localhost:5090`, Desktop/VeinRegistry), a search also shows the words other developers
/// have asked for and not yet got: what is pending is what nobody should make twice.
static class VocabCommand
{
    public static int Run(string[] args)
    {
        var rest = args.Skip(1).ToList();
        string dir = Option(rest, "--in") ?? Directory.GetCurrentDirectory();
        bool json = rest.Remove("--json");
        bool every = rest.Remove("--all");
        bool registryOnly = rest.Remove("--registry");   // the registry's words alone (D36): what the registry service publishes
        var all = VocabCatalog.Load(dir);
        if (registryOnly) all = all.Where(e => e.Owner == Vein.Compiler.Ir.Vocabulary.RegistryBundle).ToList();

        if (rest.Count > 0 && rest[0] == "propose") return Propose(rest.Skip(1).ToList(), all, dir);
        if (rest.Count > 0 && rest[0] == "gate") return Gate(rest.Skip(1).ToList());

        var found = VocabCatalog.Search(all, rest);
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(found.Select(e => new
            {
                kind = e.Kind, name = e.Name, owner = e.Owner, key = e.Key, meaning = e.Meaning, fields = e.Fields, fieldsText = string.Join(", ", e.Fields), standard = e.Standard,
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
        if (!json && RegistryClient.Service() is { } service) ShowPending(service, rest);
        return 0;
    }

    /// The service's pending asks that match the query (all of them with none): asked for, not yet a word.
    private static void ShowPending(string service, List<string> query)
    {
        if (RegistryClient.PendingAsks(service, out var error) is not { } asks)
        {
            Console.Error.WriteLine($"(the Registry service at {service} did not answer: {error})");
            return;
        }
        var rows = asks.Where(p => query.Count == 0 || query.Any(q => (p.Name + " " + p.Meaning + " " + p.Fields).Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
        if (rows.Count == 0) return;
        Console.WriteLine();
        Console.WriteLine($"asked for, not yet in the registry ({service}) — support one rather than make your own:");
        foreach (var p in rows)
            Console.WriteLine($"  {p.Name}{(p.Fields.Length > 0 ? " { " + p.Fields + " }" : "")}  — {p.Meaning}  (support {p.Support}: veinc vocab propose '{p.Name}' …)");
    }

    private static int Propose(List<string> rest, IReadOnlyList<VocabCatalog.Entry> all, string dir)
    {
        string? to = Option(rest, "--to");
        string why = Option(rest, "--why") ?? "";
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

        if (to is null && RegistryClient.Service() is { } service) return ProposeTo(service, sigiled, meaning, fields, why);

        var nearest = VocabCatalog.Nearest(all, name, meaning);
        string folder = to ?? RegistryProposals(dir) ?? Path.Combine(dir, "vocabulary", "proposals");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, name + ".md");
        File.WriteAllText(file, VocabCatalog.Proposal(sigiled, meaning, fields, nearest, DateTime.Now.ToString("yyyy-MM-dd")));
        Console.WriteLine($"wrote {file}");
        if (nearest.Count > 0)
            Console.WriteLine("the nearest words there are: " + string.Join(", ", nearest.Select(e => e.Sigiled)) + " — say in the file why none of them does");
        return 0;
    }

    /// `veinc vocab gate <dir> [--propose]` — before a library is published (D36: writing is free, publishing is the
    /// gate). Every word the bundles in <dir> share is the registry's, asked for, or it blocks:
    ///   the registry has it with the same fields       ok — and the bundle's own copy can go (VS0424)
    ///   the registry has it with other fields          a warning only (the owner's rule): it stays the bundle's own
    ///   pending at the Registry service                ok
    ///   neither                                        blocks: propose it (`--propose` asks for each, with VEIN_REGISTRY set)
    /// Exit 1 when anything blocks.
    private static int Gate(List<string> rest)
    {
        bool proposeAll = rest.Remove("--propose");
        string folder = Path.GetFullPath(rest.FirstOrDefault() ?? Directory.GetCurrentDirectory());
        var all = VocabCatalog.Load(folder);
        var owners = Directory.EnumerateFiles(folder, "*.vein", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + ".vein" + Path.DirectorySeparatorChar))
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), @"^\s*bundle\s+(\w+)\s+by\s+(\w+)", System.Text.RegularExpressions.RegexOptions.Multiline))
            .Select(m => m.Groups[2].Value + "." + m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        string registry = Vein.Compiler.Ir.Vocabulary.RegistryBundle;
        var pending = RegistryClient.Service() is { } service
            ? (RegistryClient.PendingAsks(service, out var error) ?? Unanswered(service, error)).Select(p => p.Name).ToHashSet()
            : new HashSet<string>();
        int blocked = 0, warned = 0;
        foreach (var word in all.Where(e => owners.Contains(e.Owner) && e.Owner != registry && !e.Standard))
        {
            var theirs = all.FirstOrDefault(e => e.Owner == registry && e.Kind == word.Kind && e.Name == word.Name);
            if (theirs is not null && theirs.Fields.SequenceEqual(word.Fields))
                Console.WriteLine($"  note   {word.Sigiled} ({word.Owner}) is the registry's: remove your declaration");
            else if (theirs is not null)
            {
                Console.WriteLine($"  warn   {word.Sigiled} ({word.Owner}) has other fields than the registry's {{ {string.Join(", ", theirs.Fields)} }}: it stays yours");
                warned++;
            }
            else if (pending.Contains(word.Sigiled))
                Console.WriteLine($"  ok     {word.Sigiled} ({word.Owner}) is asked for at the registry");
            else if (proposeAll && RegistryClient.Service() is { } at && ProposeTo(at, word.Sigiled, word.Meaning ?? "", word.Fields.ToList(), "published by " + word.Owner) == 0)
                Console.WriteLine($"  ok     {word.Sigiled} ({word.Owner}) asked for now");
            else
            {
                Console.WriteLine($"  BLOCK  {word.Sigiled} ({word.Owner}) is not in the registry and not asked for: " +
                    $"veinc vocab propose '{word.Sigiled}' \"{word.Meaning}\"{string.Concat(word.Fields.Select(f => " \"" + f + "\""))}");
                blocked++;
            }
        }
        Console.WriteLine(blocked > 0 ? $"{blocked} word(s) block publishing{(RegistryClient.Service() is null ? " (set VEIN_REGISTRY to see what is asked for)" : "")}"
                                      : $"publishable{(warned > 0 ? $", {warned} warning(s)" : "")}");
        return blocked > 0 ? 1 : 0;
    }

    private static IReadOnlyList<RegistryClient.Pending> Unanswered(string service, string? error)
    {
        Console.Error.WriteLine($"(the Registry service at {service} did not answer: {error})");
        return Array.Empty<RegistryClient.Pending>();
    }

    /// The ask, posted: the service checks it and keeps it, or says why not. A pending name asked again is support.
    private static int ProposeTo(string service, string sigiled, string meaning, List<string> fields, string why)
    {
        var answer = RegistryClient.Propose(service, sigiled, meaning, fields, why);
        if (!answer.Ok)
        {
            Console.Error.WriteLine(answer.Message + (answer.Message.Contains("did not answer") ? "; --to <dir> writes the ask as a file instead" : ""));
            return 1;
        }
        Console.WriteLine(answer.Message);
        if (answer.Nearest.Count > 0) Console.WriteLine("the nearest words there are: " + string.Join(", ", answer.Nearest) + " — say in --why why none of them does");
        return 0;
    }

    /// Where the registry keeps its asks (D36): `proposals/` beside the `vein-registry` this project resolves.
    private static string? RegistryProposals(string dir) =>
        BundleIndex.SearchRoots(dir).FirstOrDefault(BundleIndex.IsRegistryRoot) is { } root ? Path.Combine(root, "proposals") : null;

    private static string? Option(List<string> rest, string name)
    {
        int at = rest.IndexOf(name);
        if (at < 0 || at + 1 >= rest.Count) return null;
        string value = rest[at + 1];
        rest.RemoveRange(at, 2);
        return value;
    }
}
