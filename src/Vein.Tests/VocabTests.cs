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
}
