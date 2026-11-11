using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Xunit;

namespace Vein.Tests;

// D32 rule 3: a shape grows by fields added at the END, each with a default. A bundle built against `$Health` v1
// links with one built against v2 — the wider declaration is the app's, and v1's code gets the new field's default.
// Anything else two bundles disagree on is still VS0332: a type, a field in between, or a new field with no default.
// (A differing default or fold on a shared field links as it always has: the rule only relaxes VS0332.)
public class AdditiveShapeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-additive-" + Guid.NewGuid().ToString("N"));

    public AdditiveShapeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        // Only ever the temp directory this test just created.
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private (string Output, DiagnosticBag Diag) Link(string v1, string v2)
    {
        File.WriteAllText(Path.Combine(_dir, "A.vein"), string.Join("\n",
            "bundle A by t {",
            "    " + v1,
            "    shard Seed { run once { let e = spawn()  attach $Health to e { hp: 7 } } }",
            "}"));
        File.WriteAllText(Path.Combine(_dir, "B.vein"), string.Join("\n",
            "bundle B by t {",
            "    " + v2,
            "    shard Read { each tick { target $Health as h { emit *Vein.Console.Io.@Print { text: \"hp \" + h.Health.hp } } } }",
            "}"));
        string app = Path.Combine(_dir, "Two.app.vein");
        File.WriteAllText(app, "app Two {\n load \"A.vein\"\n load \"B.vein\"\n}");
        var diag = new DiagnosticBag();
        var linked = AppLinker.Link(app, File.ReadAllText(app), diag);
        if (diag.HasErrors || linked is null) return ("", diag);
        var sw = new StringWriter();
        new Interp { Ticks = 2 }.Run(linked.Module, new StringReader(""), sw);
        return (sw.ToString(), diag);
    }

    [Fact]
    public void A_shape_grown_at_the_end_with_defaults_links_with_the_one_it_grew_from()
    {
        var (output, diag) = Link(
            "shape $Health { hp: int = 10 }",
            "shape $Health { hp: int = 10, regen: float = 0.5 }");
        Assert.DoesNotContain(diag.Items, d => d.Code == "VS0332");
        Assert.Contains("hp 7", output);
    }

    [Fact]
    public void The_newer_bundles_code_reads_the_new_field_at_its_default_on_what_the_older_one_attached()
    {
        File.WriteAllText(Path.Combine(_dir, "A.vein"), "bundle A by t {\n    shape $Health { hp: int = 10 }\n    shard Seed { run once { let e = spawn()  attach $Health to e { hp: 7 } } }\n}");
        File.WriteAllText(Path.Combine(_dir, "B.vein"), "bundle B by t {\n    shape $Health { hp: int = 10, regen: float = 0.5 }\n    shard Read { each tick { target $Health as h { emit *Vein.Console.Io.@Print { text: \"regen \" + h.Health.regen } } } }\n}");
        string app = Path.Combine(_dir, "Two.app.vein");
        File.WriteAllText(app, "app Two {\n load \"A.vein\"\n load \"B.vein\"\n}");
        var diag = new DiagnosticBag();
        var linked = AppLinker.Link(app, File.ReadAllText(app), diag);
        Assert.False(diag.HasErrors, string.Join("\n", diag.Items.Select(d => d.ToString())));
        var sw = new StringWriter();
        new Interp { Ticks = 2 }.Run(linked!.Module, new StringReader(""), sw);
        Assert.Contains("regen 0.5", sw.ToString());
    }

    [Theory]
    [InlineData("shape $Health { hp: float = 10.0 }", "a changed type")]
    [InlineData("shape $Health { regen: float = 0.5, hp: int = 10 }", "a field put in between")]
    [InlineData("shape $Health { hp: int = 10, regen: float }", "a new field with no default")]
    [InlineData("shape $Health { hp: int = 10, regen: float = 0.5, hp2: int }", "two new fields, one with no default")]
    public void Anything_else_two_bundles_disagree_on_is_still_VS0332(string v2, string what)
    {
        var (_, diag) = Link("shape $Health { hp: int = 10 }", v2);
        Assert.True(diag.Items.Any(d => d.Code == "VS0332"), what + " should not link");
    }
}
