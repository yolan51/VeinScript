using System.Diagnostics;

/// `veinc resolve …` and `veinc atlas-mcp …`: VeinResolver lives in VeinAtlas (C# tooling over the atlas's SQLite
/// index, which the compiler does not carry). This command finds `veinatlas` and runs it with the same arguments and the
/// same stdin/stdout, so `veinc resolve search "…" --json` and `veinatlas resolve search "…" --json` are one command.
internal static class ResolveCommand
{
    public static int Run(string[] args)
    {
        // `veinc resolve mcp …` is the MCP server; everything else is a resolve verb.
        var forwarded = args.Length > 1 && args[1] == "mcp" ? args.Skip(1).ToArray() : args;
        if (Tool() is not { } tool)
        {
            Console.Error.WriteLine("veinc resolve needs VeinAtlas (the declaration index) and none was found.");
            Console.Error.WriteLine("  Build it beside this repository (dotnet build -c Release in Desktop/VeinAtlas),");
            Console.Error.WriteLine("  or set VEIN_ATLAS to its veinatlas executable.");
            return 2;
        }
        var start = new ProcessStartInfo(tool) { UseShellExecute = false };   // inherits stdin, stdout and stderr
        foreach (var a in forwarded) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        p.WaitForExit();
        return p.ExitCode;
    }

    /// VEIN_ATLAS, else `<ancestor>/VeinAtlas/src/VeinAtlas.Cli/bin/<Release|Debug>/net8.0/veinatlas[.exe]` walking up
    /// from this tool and from the working folder: the rule the Workbench's Atlas tab uses (Vein.Cloud.VeinTools).
    internal static string? Tool()
    {
        if (Environment.GetEnvironmentVariable("VEIN_ATLAS") is { Length: > 0 } env && File.Exists(env)) return env;
        string exe = OperatingSystem.IsWindows() ? "veinatlas.exe" : "veinatlas";
        foreach (string config in new[] { "Release", "Debug" })
            foreach (string seed in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
                for (var d = new DirectoryInfo(seed); d is not null; d = d.Parent)
                {
                    string candidate = Path.Combine(d.FullName, "VeinAtlas", "src", "VeinAtlas.Cli", "bin", config, "net8.0", exe);
                    if (File.Exists(candidate)) return candidate;
                }
        return null;
    }
}
