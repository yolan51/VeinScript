using Vein.Compiler.Tooling;

/// `veinc words [dir] [--print]` — writes `.vein/WORDS.md`: everything the project can write (the Registry's words,
/// the stdlib's, each package's, its own), grouped by where it comes from, with the `need` line each bundle takes.
/// `veinc restore`, `add`, `remove` and `new` write it too, so it matches what is installed. `--print` prints it instead.
static class WordsCommand
{
    public static int Run(string[] args)
    {
        var rest = args.Skip(1).ToList();
        bool print = rest.Remove("--print");
        string dir = rest.FirstOrDefault() ?? Directory.GetCurrentDirectory();
        if (!Directory.Exists(dir))
        {
            Console.Error.WriteLine($"{dir} is not a folder. usage: veinc words [projectDir] [--print]");
            return 2;
        }
        if (print)
        {
            string project = Vein.Compiler.Project.LibraryPackage.ProjectDir(dir);
            Console.Write(VocabCatalog.RenderProject(project, VocabCatalog.LoadEverything(project), DateTime.Now.ToString("yyyy-MM-dd")));
            return 0;
        }
        if (VocabCatalog.WriteProject(dir) is not { } file)
        {
            Console.Error.WriteLine($"could not write {VocabCatalog.ProjectFile} in {dir}");
            return 1;
        }
        Console.WriteLine($"wrote {file}");
        return 0;
    }

    /// After a command that changes what a project can reach: rewrite the catalogue, saying so in one line. Never fails
    /// the command that called it.
    public static void Refresh(string dir)
    {
        try
        {
            if (VocabCatalog.WriteProject(dir) is { } file) Console.WriteLine($"words listed in {file}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"(could not write {VocabCatalog.ProjectFile}: {ex.Message})");
        }
    }
}
