using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Xunit;

namespace Vein.Tests;

// D32 stage 2: a mark a bundle declares without `shared` — and that is not standard — is that bundle's own. Two
// bundles' private `#Frozen` are two marks: one bundle's `unmark x #Frozen` cannot thaw the other's (VeinColony
// FRICTION F8, where a weather mod's sunrise thaw sent the valley's villagers to work through their cold snap).
// A shared mark, or a standard one (`#Gameplay`, `#Dead`), stays the app's one mark, as before.
public class PrivateMarkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-privmark-" + Guid.NewGuid().ToString("N"));

    public PrivateMarkTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        // Only ever the temp directory this test just created.
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string P(string expr) => "emit *Vein.Console.Io.@Print { text: " + expr + " }";

    /// Link the two bundles into one app and run it for a few ticks, returning what it printed and the module.
    private (string Output, IrModule Module, DiagnosticBag Diag) Link(string a, string b, int ticks = 3)
    {
        File.WriteAllText(Path.Combine(_dir, "A.vein"), a);
        File.WriteAllText(Path.Combine(_dir, "B.vein"), b);
        string app = Path.Combine(_dir, "Two.app.vein");
        File.WriteAllText(app, "app Two {\n load \"A.vein\"\n load \"B.vein\"\n}");
        var diag = new DiagnosticBag();
        var linked = AppLinker.Link(app, File.ReadAllText(app), diag);
        Assert.False(diag.HasErrors, string.Join("\n", diag.Items.Select(d => d.ToString())));
        Assert.NotNull(linked);
        var sw = new StringWriter();
        new Interp { Ticks = ticks }.Run(linked!.Module, new StringReader(""), sw);
        return (sw.ToString(), linked.Module, diag);
    }

    // A: freezes its own villagers and counts them each tick. B: thaws "whatever is frozen", the broad query a
    // weather mod writes. `freeze` and `thaw` say which mark each bundle declares.
    private static string Valley(string freeze) => string.Join("\n",
        "bundle A by t {",
        "    shape $Body { warm: int = 0 }",
        "    " + freeze,
        "    shard Seed {",
        "        run once {",
        "            let v = spawn()",
        "            attach $Body to v { }",
        "            mark v #Frozen",
        "        }",
        "    }",
        "    shard Count {",
        "        each tick {",
        "            var n = 0",
        "            target $Body #Frozen as v { n += 1 }",
        "            " + P("\"frozen \" + n"),
        "        }",
        "    }",
        "}");

    private static string Weather(string thaw) => string.Join("\n",
        "bundle B by t {",
        "    shape $Body { warm: int = 0 }",
        "    " + thaw,
        "    shard Sunrise { each tick { target $Body #Frozen as x { unmark x #Frozen } } }",
        "}");

    [Fact]
    public void Two_bundles_private_marks_of_one_name_stay_apart()
    {
        var (output, module, _) = Link(Valley("mark #Frozen"), Weather("mark #Frozen"));

        // B's thaw never reaches A's villager: it stays frozen every tick.
        Assert.DoesNotContain("frozen 0", output);
        Assert.Contains("frozen 1", output);
        // Two tag types now, each qualified by its bundle.
        Assert.Contains(module.Types, t => t.Kind == IrTypeKind.Tag && t.Name == "A.Frozen");
        Assert.Contains(module.Types, t => t.Kind == IrTypeKind.Tag && t.Name == "B.Frozen");
    }

    [Fact]
    public void Shared_marks_of_one_name_are_still_one_mark()
    {
        string shared(string what) => "publicator Words {\n shared(\"" + what + "\")\n mark #Frozen\n }";
        var (output, module, _) = Link(Valley(shared("A villager kept home.")), Weather(shared("Stiff with frost.")));

        // Both published the word, so it is one mark, and B's thaw reaches A's villager.
        Assert.Contains("frozen 0", output);
        Assert.Single(module.Types, t => t.Kind == IrTypeKind.Tag && t.Name.EndsWith("Frozen"));
    }

    [Fact]
    public void A_standard_mark_declared_privately_by_two_bundles_is_one_mark()
    {
        // #Dead is standard (D32): every bundle's `#Dead` is the same "out of play".
        string a = Valley("mark #Frozen").Replace("#Frozen", "#Dead");
        string b = Weather("mark #Frozen").Replace("#Frozen", "#Dead");
        var (output, module, _) = Link(a, b);

        Assert.Contains("frozen 0", output);
        Assert.Single(module.Types, t => t.Kind == IrTypeKind.Tag && t.Name == "Dead");
    }

    [Fact]
    public void A_private_mark_no_other_bundle_names_keeps_its_name()
    {
        string b = Weather("mark #Frozen").Replace("#Frozen", "#Thawed");
        var (output, module, _) = Link(Valley("mark #Frozen"), b);

        Assert.Contains("frozen 1", output);
        Assert.Contains(module.Types, t => t.Kind == IrTypeKind.Tag && t.Name == "Frozen");
        Assert.DoesNotContain(module.Types, t => t.Name.Contains('.') && t.Kind == IrTypeKind.Tag);
    }

    [Fact]
    public void Carries_reaches_only_the_bundles_own_mark()
    {
        // B asks `x carries #Frozen` of A's frozen villager: with two private marks, it does not.
        string b = """
            bundle B by t {
                shape $Body { warm: int = 0 }
                mark #Frozen
                shard Look {
                    each tick {
                        target $Body as x {
                            if x carries #Frozen {
            """ + P("\"B sees frozen\"") + """
                            }
                        }
                    }
                }
            }
            """;
        var (output, _, _) = Link(Valley("mark #Frozen"), b);

        Assert.Contains("frozen 1", output);
        Assert.DoesNotContain("B sees frozen", output);
    }

    [Fact]
    public void Muting_a_private_mark_group_mutes_only_that_bundles_shards()
    {
        // Each bundle has a #Busy group; A mutes its own at once. B's #Busy shard keeps counting.
        string a = """
            bundle A by t {
                mark #Busy
                shard Stop { run once { mute #Busy } }
                shard Work #Busy { each tick {
            """ + P("\"A works\"") + """
                } }
            }
            """;
        string b = """
            bundle B by t {
                mark #Busy
                shard Work #Busy { each tick {
            """ + P("\"B works\"") + """
                } }
            }
            """;
        var (output, _, _) = Link(a, b, ticks: 4);

        Assert.Contains("B works", output);
        Assert.DoesNotContain("A works", output);
    }
}
