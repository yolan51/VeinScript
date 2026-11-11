using Vein.Compiler.Service;
using Vein.Compiler.Tooling;
using Xunit;

namespace Vein.Tests;

// D32 stage 3: the vocabulary, discoverable and growable. genesis.Core holds the game's words (the owner's decision,
// 2026-11-11); `veinc vocab` searches every shared word a project reaches by name, meaning or field; VS0411 says when
// a new shape copies one of genesis.Core's; `veinc vocab propose` writes the ask for a word nobody has.
public class VocabTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-vocab-" + Guid.NewGuid().ToString("N"));

    public VocabTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "kits", "core", "Core"));
        File.WriteAllText(Path.Combine(_dir, ".veinproj"), """{ "Bundles": ["kits"] }""");
        File.WriteAllText(Path.Combine(_dir, "kits", "core", "Core", "Core.vein"), """
            bundle Core by genesis {
                publicator Words {
                    shared("Hit points; damage and healing from many shards add up.")
                    shape $Health { hp: float folds sum = 100.0, max: float = 100.0 }
                    shared("World units per second a mover may reach.")
                    shape $Speed { value: float = 4.0 }
                    shared("Coins it holds.")
                    shape $Purse { coins: int folds sum = 0 }
                }
                publicator Space {
                    shared("Where it wants to go. It goes at its $Speed while #Moving.")
                    shape $Motion { x: float = 0.0, y: float = 0.0, z: float = 0.0 }
                    shared("On its way to its $Motion.")
                    mark #Moving
                }
            }
            """);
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
        Assert.Equal("#Moving", found[0]);   // a name hit, and the vocabulary's own word, first
    }

    [Fact]
    public void A_word_is_found_by_its_meaning_and_its_fields_and_says_who_declares_it()
    {
        var coins = VocabCatalog.Search(All(), new[] { "coins" });
        var purse = Assert.Single(coins, e => e.Name == "Purse");
        Assert.Equal("genesis.Core", purse.Owner);
        Assert.Contains("coins: int folds sum", purse.Fields);
        Assert.Contains(VocabCatalog.Search(All(), new[] { "hp" }), e => e.Name == "Health");
    }

    private IReadOnlyList<Vein.Compiler.Diagnostics.Diagnostic> Check(string source)
    {
        string path = Path.Combine(_dir, "game.vein");
        File.WriteAllText(path, source);
        return new VeinCompilerService().Compile(new CompileRequest("game.vein", source, ProjectDir: _dir, SourcePath: path)).Diagnostics;
    }

    [Fact]
    public void A_shape_that_copies_one_of_the_vocabularys_words_says_which()
    {
        var d = Assert.Single(Check("bundle Game by me {\n    need \"genesis.Core\"\n    shape $MyHealth { hp: float = 10.0 }\n}"), d => d.Code == "VS0411");
        Assert.Contains("'$Health'", d.Message);
        Assert.Contains("genesis.Core", d.Message);
    }

    [Fact]
    public void A_shape_with_its_own_word_is_quiet()
    {
        Assert.DoesNotContain(Check("bundle Game by me {\n    shape $HealthBar { width: float = 1.0 }\n    shape $Shield { hp: float = 0.0 }\n}"),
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
        Assert.Contains("`$Speed` (genesis.Core)", text);
        Assert.Contains("## Why none of these does", text);
    }
}
