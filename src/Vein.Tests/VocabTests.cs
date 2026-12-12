using Vein.Compiler.Service;
using Vein.Compiler.Tooling;
using Xunit;

namespace Vein.Tests;

// The vocabulary, discoverable and growable: the registry (D36, vein-registry/Registry.vein) holds the words every
// bundle may use with no declaration; `veinc vocab` searches every shared word a project reaches by name, meaning or
// field; VS0411 says when a new shape copies one of the registry's; `veinc vocab propose` writes the ask for a word
// nobody has.
public class VocabTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-vocab-" + Guid.NewGuid().ToString("N"));

    public VocabTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, ".veinproj"), """{ "Bundles": [] }""");
    }

    public void Dispose()
    {
        // Only ever the temp directory this test just created.
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private IReadOnlyList<VocabCatalog.Entry> All() => VocabCatalog.Load(_dir);

    [Fact]
    public void Movement_finds_the_movement_words_though_no_name_says_movement()
    {
        var found = VocabCatalog.Search(All(), new[] { "movement" }).Select(e => e.Sigiled).ToList();
        Assert.Contains("$Motion", found);
        Assert.Contains("$Speed", found);
        Assert.Contains("#Moving", found);
        Assert.DoesNotContain("$Purse", found);
        Assert.Equal("#Moving", found[0]);   // a name hit, and the registry's own word, first
    }

    [Fact]
    public void A_word_is_found_by_its_meaning_and_its_fields_and_says_who_declares_it()
    {
        var purse = Assert.Single(VocabCatalog.Search(All(), new[] { "coins" }), e => e.Name == "Purse");
        Assert.Equal("Vein.Registry", purse.Owner);
        Assert.Contains("coins: int folds sum = 0", purse.Fields);   // the default is part of the word
        Assert.Contains(VocabCatalog.Search(All(), new[] { "hp" }), e => e.Name == "Health" && e.Owner == "Vein.Registry");
    }

    private IReadOnlyList<Vein.Compiler.Diagnostics.Diagnostic> Check(string source)
    {
        string path = Path.Combine(_dir, "game.vein");
        File.WriteAllText(path, source);
        return new VeinCompilerService().Compile(new CompileRequest("game.vein", source, ProjectDir: _dir, SourcePath: path)).Diagnostics;
    }

    [Fact]
    public void A_shape_that_copies_one_of_the_registrys_words_says_which()
    {
        var d = Assert.Single(Check("bundle Game by me {\n    shape $MyHealth { hp: float = 10.0 }\n}"), d => d.Code == "VS0411");
        Assert.Contains("'$Health'", d.Message);
        Assert.Contains("registry", d.Message);
    }

    [Fact]
    public void A_shape_with_its_own_word_is_quiet()
    {
        Assert.DoesNotContain(Check("bundle Game by me {\n    shape $HealthBar { width: float = 1.0 }\n    shape $Ward { hp: float = 0.0 }\n}"),
            d => d.Code == "VS0411");
    }

    [Fact]
    public void A_proposal_names_the_nearest_words_and_leaves_the_why_to_the_proposer()
    {
        var nearest = VocabCatalog.Nearest(All(), "Stamina", "Points a runner spends to sprint; it comes back at a speed of its own.");
        Assert.Contains(nearest, e => e.Name == "Speed");
        string text = VocabCatalog.Proposal("$Stamina", "Points a runner spends to sprint.", new[] { "points: float = 100.0" }, nearest, "2026-11-11");
        Assert.Contains("# Proposal: `$Stamina`", text);
        Assert.Contains("shape $Stamina { points: float = 100.0 }", text);
        Assert.Contains("`$Speed` (Vein.Registry)", text);
        Assert.Contains("## Why none of these does", text);
    }

    // ---- everything a project can write, and .vein/WORDS.md ---------------------------------------------

    /// A project with one bundle folder of its own, holding a shared builder and a variant of it.
    private string KitProject()
    {
        string dir = Path.Combine(_dir, "game");
        Directory.CreateDirectory(Path.Combine(dir, "kit"));
        File.WriteAllText(Path.Combine(dir, ".veinproj"), """{ "Bundles": ["kit"] }""");
        File.WriteAllText(Path.Combine(dir, "kit", "Kit.vein"), """
            bundle Kit by me {
                publicator Api {
                    shared("What a pick-up is worth, and the sound it makes.")
                    shape $Prize { value: int = 1, sound: string = "ping.wav" }
                    shared("Something a player picks up.")
                    mark #Coin
                    shared("A coin on the ground.")
                    builder Coin { $Prize   mark #Coin }
                    shared("A coin worth five.")
                    builder BigCoin from Coin { value = 5 }
                }
            }
            """);
        return dir;
    }

    [Fact]
    public void Everything_lists_builders_in_binding_order_with_what_they_give_and_the_need_they_take()
    {
        var all = VocabCatalog.LoadEverything(KitProject());

        var coin = Assert.Single(all, e => e.Kind == "builder" && e.Name == "Coin");
        Assert.Equal("&Coin(value: int = 1, sound: string = \"ping.wav\")", coin.Head);
        Assert.Equal("gives #Coin", coin.Detail);
        Assert.Equal(VocabCatalog.ThisProject, coin.Source);
        Assert.Equal("need \"me.Kit\"", coin.Use);

        // A variant: the fixed slot is gone, as `bring BigCoin(…)` takes it.
        var big = Assert.Single(all, e => e.Kind == "builder" && e.Name == "BigCoin");
        Assert.Equal("&BigCoin(sound: string = \"ping.wav\")", big.Head);
        Assert.Contains("from Coin", big.Detail);
    }

    [Fact]
    public void A_registry_word_needs_nothing_and_a_stdlib_member_names_its_need()
    {
        var all = VocabCatalog.LoadEverything(_dir);
        var health = Assert.Single(all, e => e.Kind == "shape" && e.Name == "Health" && e.Owner == "Vein.Registry");
        Assert.Equal(VocabCatalog.Registry, health.Source);
        Assert.Null(health.Use);

        var print = Assert.Single(all, e => e.Kind == "fn" && e.Name == "print" && e.Owner == "Vein.Console");
        Assert.Equal(VocabCatalog.Stdlib, print.Source);
        Assert.Equal("need \"Vein.Console\"", print.Use);
        Assert.Equal("fn print(text: string)", print.Head);

        Assert.Contains(all, e => e.Kind == "format" && e.Name == "Csv" && e.Source == VocabCatalog.BuiltIn && e.Use is null);
        Assert.DoesNotContain(VocabCatalog.Load(_dir), e => e.Kind is "builder" or "fn" or "format");   // words stay words
    }

    [Fact]
    public void Words_md_reads_registry_then_stdlib_then_the_project_and_is_rewritten_only_when_it_changes()
    {
        string dir = KitProject();
        string file = Assert.IsType<string>(VocabCatalog.WriteProject(dir));
        Assert.Equal(Path.Combine(dir, VocabCatalog.ProjectFile), file);

        string text = File.ReadAllText(file);
        int registry = text.IndexOf("## Registry — no `need`", StringComparison.Ordinal);
        int stdlib = text.IndexOf("## stdlib", StringComparison.Ordinal);
        int project = text.IndexOf("## this project", StringComparison.Ordinal);
        int builtIn = text.IndexOf("## built in", StringComparison.Ordinal);
        Assert.True(registry >= 0 && registry < stdlib && stdlib < project && project < builtIn, text[..Math.Min(400, text.Length)]);
        Assert.Contains("### me.Kit — `need \"me.Kit\"`", text);
        Assert.Contains("- `&Coin(value: int = 1, sound: string = \"ping.wav\")` · gives #Coin — A coin on the ground.", text);

        var written = File.GetLastWriteTimeUtc(file);
        File.SetLastWriteTimeUtc(file, written.AddMinutes(-5));
        VocabCatalog.WriteProject(dir);
        Assert.Equal(written.AddMinutes(-5), File.GetLastWriteTimeUtc(file));   // same words: not rewritten
    }
}
