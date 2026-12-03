using System.Text.Json;
using Vein.Compiler.Tooling;

/// `veinc connectome` — every shard template a file can see (D27), what each one needs, refuses, writes, gives and
/// says, and how they relate, as read from their source (D39). What a `.vss` can list, and what might fit with what.
///
///   veinc connectome game.vss            the templates, then the relations
///   veinc connectome game.vss --json     the same, as data
///
/// Every relation is DISCOVERED from metadata and untested: a composition that runs and checks itself is what shows
/// that templates work together.
static class ConnectomeCommand
{
    public static int Run(string path, string[] args)
    {
        var result = Connectome.For(path);
        if (args.Contains("--json"))
            Console.WriteLine(JsonSerializer.Serialize(Connectome.Json(result), new JsonSerializerOptions { WriteIndented = true }));
        else
            Console.Write(Connectome.Render(result));
        return 0;
    }
}
