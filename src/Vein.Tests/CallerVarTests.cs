using Vein.Compiler.Backends;
using Vein.Compiler.Diagnostics;
using Vein.Compiler.Service;
using Xunit;

namespace Vein.Tests;

/// An SF runs in its caller (RULES 20b), so a shard var it names is the calling shard's — in both runtimes now.
/// Compiled code emitted every SF as one static method with no shard, so such a program did not build and
/// silently ran interpreted (VeinTera, VEIN_NOTES 4). VS0412 is left for the case that cannot work anywhere:
/// a shard calling it without having the var. samples/sf_shard_vars.vein is the program, in check-backend.
public class CallerVarTests
{
    private const string Head = "bundle T by me {\n  need \"Vein.Console\"\n";

    private static IReadOnlyList<Diagnostic> Check(string body) =>
        new VeinCompilerService().Compile(new CompileRequest("t.vein", Head + body + "\n}")).Diagnostics;

    [Fact]
    public void An_SF_using_its_callers_var_is_fine_and_compiles_into_that_shard()
    {
        const string body =
            "  SF show() { do print(\"\" + spread) }\n" +
            "  shard Timeline { var spread: float = 0.1  run once { do show() } }";
        Assert.DoesNotContain(Check(body), x => x.Code == "VS0412");

        var r = new VeinCompilerService().Compile(new CompileRequest("t.vein", Head + body + "\n}"));
        string cs = new CSharpBackend().Emit(r.Modules[0]).Files[0].Contents;
        Assert.Contains("private void show()", cs);           // an instance method of the shard, where spread is a field
        Assert.DoesNotContain("public static void show()", cs);
    }

    [Fact]
    public void A_shard_calling_it_without_the_var_is_warned()
    {
        var d = Assert.Single(Check(
            "  SF show() { do print(\"\" + spread) }\n" +
            "  shard Timeline { var spread: float = 0.1  run once { do show() } }\n" +
            "  shard Other { run once { do show() } }"), x => x.Code == "VS0412");
        Assert.Equal(Severity.Warning, d.Severity);
        Assert.Contains("'show' uses 'spread', a shard var, and shard Other calls it without one", d.Message);
    }

    [Fact]
    public void A_parameter_or_local_of_that_name_is_its_own() =>
        Assert.DoesNotContain(Check(
            "  SF show(spread: float) { let rate = spread * 2.0  do print(\"\" + rate) }\n" +
            "  shard Timeline { var spread: float = 0.1  var rate: float = 1.0  run once { do show(spread) } }\n" +
            "  shard Other { run once { do show(1.0) } }"), x => x.Code == "VS0412");

    // A shard's vars are its own: another shard naming one read nothing, silently (VS0413).
    [Fact]
    public void A_shard_naming_another_shards_var_is_warned()
    {
        var found = Check(
            "  shard A { var gold: int = 5  run once { gold = gold + 1 } }\n" +
            "  shard C { run once { do print(\"\" + gold) } }").Where(x => x.Code == "VS0413").ToList();
        var d = Assert.Single(found);
        Assert.Contains("'gold' is a var of shard A, not of C", d.Message);
    }

    // A name that is nothing read as empty without a word, and compiled code could not build it (VS0431).
    [Fact]
    public void A_name_that_is_nothing_is_an_error()
    {
        var found = Check(
            "  shard A { run once {\n" +
            "    var cursor = \">\"\n" +
            "    do print(\"\" + at + \"x\")\n" +
            "  } }").Where(x => x.Code == "VS0431").ToList();
        var d = Assert.Single(found);
        Assert.Contains("'at' names nothing here", d.Message);
    }

    [Fact]
    public void Locals_params_loop_variables_binds_and_shard_vars_are_names()
    {
        var found = Check(
            "  fn twice(n: int) return int { let m = n * 2\n return m }\n" +
            "  SF show() { do print(\"\" + spread) }\n" +
            "  shard A { var spread: float = 0.1\n" +
            "    run once { repeat 3 as i { do print(\"\" + twice(i)) }\n" +
            "      target split(\"a,b\", \",\") as w { do print(w) }\n" +
            "      do show() }\n" +
            "    hear *Vein.Console.Io.@Input as p { spread = spread + 1.0 } }").Where(x => x.Code == "VS0431").ToList();
        Assert.Empty(found);
    }

    // A call names a function: a fn called like another shard's var is not that var (VS0412 said it was).
    [Fact]
    public void A_call_named_like_a_shard_var_is_a_call()
    {
        var found = Check(
            "  fn held(n: int) return int { return n + 1 }\n" +
            "  fn twice(n: int) return int { return held(n) * 2 }\n" +
            "  shard A { var held: int = 1  run once { do print(\"\" + held) } }\n" +
            "  shard B { run once { do print(\"\" + twice(3)) } }").Where(x => x.Code == "VS0412").ToList();
        Assert.Empty(found);
    }
}
