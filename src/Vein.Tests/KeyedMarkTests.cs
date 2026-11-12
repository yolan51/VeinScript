using Vein.Compiler.Backends;
using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Vein.Compiler.Service;
using Xunit;

namespace Vein.Tests;

// D37: keyed marks. `keyed("…") mark #AcmeKey` is a mark every bundle may READ (audience, carries, target), that only
// its own bundle GIVES (VS0427 anywhere else, vein.marks included), and only to a sender whose secret opens it
// (`h.secret opens #AcmeKey`, asked only by that bundle: VS0428). The secret lives in vein.keys and nowhere in code.
public class KeyedMarkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-keyed-" + Guid.NewGuid().ToString("N"));

    public KeyedMarkTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "bundles"));
        File.WriteAllText(Path.Combine(_dir, ".veinproj"), "{ \"Runs\": [] }");
    }

    public void Dispose()
    {
        // Only ever the temp directory this test just created.
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private const string Secret = "vk_test_5e1b7c0a93";

    private const string Shop = """
        bundle Shop by shop {
            publicator Keys {
                keyed("Acme's key.")
                mark #AcmeKey
            }
            publicator Talk {
                shared("A buyer shows its secret.")
                event @Hello { secret: string }
                shared("Let in.")
                event @Welcome { }
                shared("An order.")
                event @Order { qty: int }
                shared("Billed.")
                event @Billed { total: int }
            }
            shard Gate {
                hear @Hello as h {
                    if h.secret opens #AcmeKey {
                        mark h.from #AcmeKey
                        emit @Welcome { }
                    }
                }
            }
            shard Till {
                hear @Order as o audience #AcmeKey { emit @Billed { total: o.qty * 7 } }
            }
        }
        """;

    // The buyer reads its secret at run time (env), as a real one would: never a literal in its source.
    private static string Buyer(string variable) => $$"""
        bundle Acme by acme {
            need "shop.Shop"
            need "Vein.Console"
            shard Buyer {
                run once { emit @Hello { secret: env("{{variable}}") } }
                hear @Welcome as w { emit @Order { qty: 10 } }
                hear @Billed as b { emit *Vein.Console.Io.@Print { text: "billed " + b.total } }
            }
        }
        """;

    private (string Output, DiagnosticBag Diag, IrModule? Module) Link(string buyer, bool keys = true)
    {
        File.WriteAllText(Path.Combine(_dir, "bundles", "Shop.vein"), Shop);
        File.WriteAllText(Path.Combine(_dir, "bundles", "Acme.vein"), buyer);
        if (keys) File.WriteAllText(Path.Combine(_dir, "vein.keys"), $"# test\n#AcmeKey = \"{Secret}\"\n");
        string app = Path.Combine(_dir, "Two.app.vein");
        File.WriteAllText(app, "app Two {\n load \"bundles/Shop.vein\"\n load \"bundles/Acme.vein\"\n}");
        var diag = new DiagnosticBag();
        var linked = AppLinker.Link(app, File.ReadAllText(app), diag);
        if (diag.HasErrors) return ("", diag, null);
        var sw = new StringWriter();
        new Interp { Ticks = 3, BaseDirectory = _dir }.Run(linked!.Module, new StringReader(""), sw);
        return (sw.ToString(), diag, linked.Module);
    }

    [Fact]
    public void The_right_secret_gives_the_key_and_the_keyed_audience_hears_its_holder()
    {
        Environment.SetEnvironmentVariable("VEIN_TEST_ACME_RIGHT", Secret);
        var (output, diag, module) = Link(Buyer("VEIN_TEST_ACME_RIGHT"));
        Assert.False(diag.HasErrors, string.Join("\n", diag.Items.Select(d => d.ToString())));
        Assert.Contains("billed 70", output);
        // The secret is in vein.keys and nowhere else: not the IR, not the generated C#.
        Assert.DoesNotContain(Secret, IrPrinter.Print(module!));
        var cs = new CSharpBackend().Emit(module!);
        Assert.True(cs.Success);
        Assert.DoesNotContain(Secret, string.Join("\n", cs.Files.Select(f => f.Contents)));
    }

    [Fact]
    public void A_wrong_secret_gives_nothing()
    {
        Environment.SetEnvironmentVariable("VEIN_TEST_ACME_GUESS", "vk_guess");
        var (output, diag, _) = Link(Buyer("VEIN_TEST_ACME_GUESS"));
        Assert.False(diag.HasErrors);
        Assert.DoesNotContain("billed", output);
    }

    [Fact]
    public void Another_bundle_cannot_carry_mark_or_test_a_keyed_mark()
    {
        var (_, diag, _) = Link("""
            bundle Acme by acme {
                need "shop.Shop"
                shard Buyer #AcmeKey {
                    run once {
                        let e = spawn()
                        mark e #AcmeKey
                        if "x" opens #AcmeKey { emit @Order { qty: 1 } }
                    }
                }
            }
            """);
        Assert.Equal(2, diag.Items.Count(d => d.Code == "VS0427"));   // the shard carrying it, and the `mark`
        Assert.Contains(diag.Items, d => d.Code == "VS0428");        // `opens` outside the issuer
    }

    [Fact]
    public void Reading_a_keyed_mark_is_free_anywhere()
    {
        var (_, diag, _) = Link("""
            bundle Acme by acme {
                need "shop.Shop"
                shard Watch {
                    hear @Order as o audience #AcmeKey { }
                    hear @Billed as b { if b.from carries #AcmeKey { } }
                }
            }
            """);
        Assert.False(diag.HasErrors, string.Join("\n", diag.Items.Select(d => d.ToString())));
    }

    [Fact]
    public void The_project_cannot_give_a_keyed_mark_in_vein_marks()
    {
        File.WriteAllText(Path.Combine(_dir, "vein.marks"), "#AcmeKey\n    acme.Acme.Buyer\n");
        var (_, diag, _) = Link(Buyer("VEIN_TEST_UNUSED"));
        Assert.Contains(diag.Items, d => d.Code == "VS0427" && d.Message.Contains("vein.marks"));
    }

    [Fact]
    public void A_keyed_mark_with_no_secret_is_a_warning()
    {
        var r = new VeinCompilerService().Compile(new CompileRequest("shop.vein", Shop, ProjectDir: _dir));
        Assert.Contains(r.Diagnostics, d => d.Code == "VS0429" && d.Severity == Severity.Warning && d.Message.Contains("#AcmeKey"));
    }

    [Fact]
    public void Keyed_is_for_marks_and_a_sender_gets_only_a_keyed_one()
    {
        var shape = new VeinCompilerService().Compile(new CompileRequest("x.vein", """
            bundle X by me {
                publicator P {
                    keyed("not a mark")
                    shape $Key { id: int }
                }
            }
            """, ProjectDir: _dir));
        Assert.Contains(shape.Diagnostics, d => d.Code == "VS0430");

        var plain = new VeinCompilerService().Compile(new CompileRequest("y.vein", """
            bundle Y by me {
                mark #Plain
                event @Hi { }
                shard S { hear @Hi as h { mark h.from #Plain } }
            }
            """, ProjectDir: _dir));
        Assert.Contains(plain.Diagnostics, d => d.Code == "VS0428");
    }

    [Fact]
    public void A_secrets_file_reads_marks_skips_comments_and_compares_exactly()
    {
        var keys = Vein.Compiler.Project.KeysFile.Parse("vein.keys", "# a comment\n#AcmeKey = \"abc\"\nnonsense\n");
        Assert.True(keys.Has("AcmeKey"));
        Assert.True(keys.Opens("AcmeKey", "abc"));
        Assert.False(keys.Opens("AcmeKey", "abd"));
        Assert.False(keys.Opens("Other", "abc"));
        Assert.Single(keys.Malformed);
        Assert.StartsWith("vk_", Vein.Compiler.Project.KeysFile.NewSecret());
    }
}
