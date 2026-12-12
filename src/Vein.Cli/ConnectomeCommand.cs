using System.Text.Json;
using Vein.Compiler.Tooling;

/// `veinc connectome` — every shard template a file can see (D27), what each one needs, refuses, writes, gives and
/// says, and how they relate, as read from their source (D39). What a `.vss` can list, and what might fit with what.
///
///   veinc connectome game.vss            the templates, then the relations
///   veinc connectome game.vss --json     the same, as data
///   veinc connectome Trade.vein --faculty [!Trader !Escrow …] [--json]
///                                        VeinContract facts for a faculty made of those templates (none named: the
///                                        templates written in that file or folder): consumes, emits, modifies, when
///                                        it runs, how many commits one answer spans
///
/// Every relation is DISCOVERED from metadata and untested: a composition that runs and checks itself is what shows
/// that templates work together.
static class ConnectomeCommand
{
    public static int Run(string path, string[] args)
    {
        bool json = args.Contains("--json");
        int at = Array.IndexOf(args, "--faculty");
        if (at >= 0)
        {
            var names = args.Skip(at + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
            var facts = FacultyFacts.For(path, names);
            if (json) Console.WriteLine(JsonSerializer.Serialize(FacultyFacts.Json(facts), new JsonSerializerOptions { WriteIndented = true }));
            else Console.Write(FacultyFacts.Render(facts));
            if (facts.Templates.Count == 0) { Console.Error.WriteLine("No template found: a faculty is made of `shared` shard templates."); return 1; }
            return facts.Unknown.Count > 0 ? 1 : 0;
        }
        var result = Connectome.For(path);
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(Connectome.Json(result), new JsonSerializerOptions { WriteIndented = true }));
        else
            Console.Write(Connectome.Render(result));
        return 0;
    }
}
