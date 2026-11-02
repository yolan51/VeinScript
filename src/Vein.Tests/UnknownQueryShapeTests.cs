using Vein.Compiler.Diagnostics;
using Vein.Compiler.Service;
using Xunit;

namespace Vein.Tests;

/// VS0414: a `target` naming a shape nothing declares. It checked clean, the interpreter ran the loop zero times, and
/// the emitted C# did not build (CS0246) — VeinTera's load test wrote `target $Bandit $Position as b` where Bandit is
/// a MARK. Now it is an error at the query, naming the mark when one of that name exists.
public class UnknownQueryShapeTests
{
    private const string Head = "bundle T by me {\n  need \"Vein.Console\"\n  need \"Vein.Transform\"\n  mark #Bandit\n  shape $Spot { x: float = 0.0 }\n";

    private static IReadOnlyList<Diagnostic> Check(string body) =>
        new VeinCompilerService().Compile(new CompileRequest("t.vein", Head + body + "\n}")).Diagnostics;

    [Fact]
    public void A_mark_written_as_a_shape_is_an_error_that_names_the_mark()
    {
        var d = Assert.Single(Check("  shard S { run once { var n = 0  target $Bandit $Spot as b { n += 1 } } }"), x => x.Code == "VS0414");
        Assert.Equal(Severity.Error, d.Severity);
        Assert.Contains("No shape is called '$Bandit'", d.Message);
        Assert.Contains("#Bandit is a mark", d.Message);
    }

    [Fact]
    public void A_misspelt_shape_is_an_error_too() =>
        Assert.Single(Check("  shard S { run once { var n = 0  target $Spto as b { n += 1 } } }"), x => x.Code == "VS0414");

    [Fact]
    public void Its_own_shapes_and_a_needed_bundles_are_fine() =>
        Assert.DoesNotContain(Check(
            "  shard S { run once { var n = 0  target $Spot #Bandit as b { n += 1 }  target $Position as p { n += 1 } } }"),
            x => x.Code == "VS0414");
}
