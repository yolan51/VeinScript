using Vein.Compiler.Project;

// `veinc new bundle <Name>` / `veinc new app <Name>` — scaffold a new VeinScript project on disk with a
// standard folder skeleton (see ProjectScaffold). Handled before the file-reading path in Program.cs
// because its second arg is `bundle|app`, not a `.vein` file.
internal static class NewCommand
{
    public static int Run(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: veinc new <bundle|app|scratch|format> <Name> [--author <A>] [-o <parentDir>] [--workload <cli|chat|site|site-bundles>]");
            return 2;
        }

        string kind = args[1];
        string name = args[2];
        string author = "you";
        string parentDir = Directory.GetCurrentDirectory();
        string? workload = null;   // a starting program (WorkloadTemplates): cli, chat, site, site-bundles
        for (int i = 3; i < args.Length; i++)
        {
            if (args[i] == "--author" && i + 1 < args.Length) author = args[++i];
            else if (args[i] == "--workload" && i + 1 < args.Length) workload = args[++i];
            else if (args[i] == "-o" && i + 1 < args.Length) parentDir = args[++i];
        }

        if (workload is not null && WorkloadTemplates.All.All(t => t.Key != workload))
        {
            Console.Error.WriteLine($"unknown workload '{workload}' (expected {string.Join(", ", WorkloadTemplates.All.Select(t => t.Key))}).");
            return 2;
        }

        try
        {
            switch (kind)
            {
                case "bundle":
                {
                    var (dir, main) = ProjectScaffold.NewBundle(parentDir, name, author, workload: workload);
                    Console.Error.WriteLine($"created bundle {name} at {dir}");
                    Console.Error.WriteLine($"  main: {main}");
                    Console.Error.WriteLine($"  folders: {string.Join(", ", ProjectScaffold.BundleFolders)}");
                    WordsQuiet(dir);
                    return 0;
                }
                case "app":
                {
                    var (dir, app) = ProjectScaffold.NewApp(parentDir, name, author, workload);
                    Console.Error.WriteLine($"created app {name} at {dir}");
                    Console.Error.WriteLine($"  manifest: {app}");
                    Console.Error.WriteLine($"  principal bundle: {Path.Combine(dir, name)}");
                    WordsQuiet(dir);
                    return 0;
                }
                case "scratch":
                {
                    // One folder, one file — the Workbench's "Scratch" structure.
                    var (dir, main) = ProjectScaffold.NewScratch(parentDir, name, author, workload);
                    Console.Error.WriteLine($"created {name} at {dir}");
                    Console.Error.WriteLine($"  main: {main}");
                    if (LibraryPackage.Packages(dir) is { Count: > 0 } packages)
                        Console.Error.WriteLine($"  packages: {string.Join(", ", packages.Select(p => p.Id))} (veinc restore if the feed lacked them)");
                    WordsQuiet(dir);
                    return 0;
                }
                case "format":
                {
                    // D23: a format is one file, formats/<Name>.vein, beside the bundle it belongs to. Every
                    // line of the vocabulary is written out commented, so the file teaches itself.
                    if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_') || !name.All(c => char.IsLetterOrDigit(c) || c == '_'))
                    {
                        Console.Error.WriteLine($"'{name}' is not a format name — letters, digits and _, starting with a letter.");
                        return 2;
                    }
                    string folder = Path.Combine(parentDir, BundleLoader.FormatsFolder);
                    string file = Path.Combine(folder, name + ".vein");
                    if (File.Exists(file))
                    {
                        Console.Error.WriteLine($"{file} already exists — not overwritten.");
                        return 1;
                    }
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(file, Vein.Compiler.Tooling.FormatCatalog.Template(name));
                    Console.Error.WriteLine($"created format {name} at {file}");
                    Console.Error.WriteLine($"  use it:  loom<{name}> X {{ $Shape }}   then   weave X(text)");
                    return 0;
                }
                default:
                    Console.Error.WriteLine($"unknown kind '{kind}' (expected 'bundle', 'app', 'scratch' or 'format').");
                    return 2;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            Console.Error.WriteLine($"new error: {ex.Message}");
            return 1;
        }
    }

    /// The new project's first .vein/WORDS.md — on stderr like the rest of what `new` says.
    private static void WordsQuiet(string dir)
    {
        try
        {
            if (Vein.Compiler.Tooling.VocabCatalog.WriteProject(dir) is { } file) Console.Error.WriteLine($"  words: {file} (what this project can use)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }
}
