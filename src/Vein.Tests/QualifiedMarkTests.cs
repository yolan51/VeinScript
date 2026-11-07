using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Xunit;

namespace Vein.Tests;

// `*you.Bank.Talk.#Frozen` at a use site: the author says whose mark they mean. It must name a mark that bundle
// SHARES (VS0420), a shortened path two bundles answer is VS0306, and the use itself is the bare mark.
[Collection(ConsoleRuntime.Name)]
public class QualifiedMarkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-qualmark-" + Guid.NewGuid().ToString("N"));

    public QualifiedMarkTests() => Directory.CreateDirectory(Path.Combine(_dir, "bundles"));

    public void Dispose()
    {
        // Only ever the temp directory this test just created.
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string P(string expr) => "emit *Vein.Console.Io.@Print { text: " + expr + " }";

    // Bank shares #Frozen and freezes alice's account; Chat (when asked) shares a #Frozen of its own.
    private string Program(string game, bool bankShares = true, bool chat = false)
    {
        string frozen = bankShares ? "  publicator Talk { shared(\"d\") mark #Frozen\n  shared(\"d\") shape $Name { text: string } }\n"
                                   : "  publicator Talk { shared(\"d\") shape $Name { text: string } }\n  mark #Frozen\n";
        File.WriteAllText(Path.Combine(_dir, "bundles", "Bank.vein"),
            "bundle Bank by me {\n" + frozen +
            "  builder Account { $Name  mark #Frozen }\n" +
            "  shard Fraud { run once { bring Account(\"alice\") } }\n}");
        if (chat)
            File.WriteAllText(Path.Combine(_dir, "bundles", "Chat.vein"),
                "bundle Chat by me {\n  publicator Talk { shared(\"d\") mark #Frozen }\n}");
        string path = Path.Combine(_dir, "game.vein");
        File.WriteAllText(path, "bundle Game by me {\n  need \"me.Bank\"\n" + (chat ? "  need \"me.Chat\"\n" : "") +
            "  need \"Vein.Console\"\n" + game + "}");
        return path;
    }

    private static (string[] Output, DiagnosticBag Diag) Run(string path, int ticks = 2)
    {
        var diag = new DiagnosticBag();
        var linked = AppLinker.LinkNeeds(path, File.ReadAllText(path), diag);
        Assert.NotNull(linked);
        if (diag.HasErrors) return (Array.Empty<string>(), diag);
        var sw = new StringWriter();
        new Interp { Ticks = ticks }.Run(linked!.Module, new StringReader(""), sw);
        return (sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToArray(), diag);
    }

    [Fact]
    public void A_target_finds_the_identities_carrying_another_bundles_shared_mark()
    {
        var (output, diag) = Run(Program(
            "  shard Audit { each tick as t { target $Name *me.Bank.Talk.#Frozen as a { " + P("\"frozen \" + a.Name.text") + " } } }\n"));
        Assert.False(diag.HasErrors, string.Join("\n", diag.Items));
        Assert.Contains("frozen alice", output);
    }

    [Fact]
    public void Not_carries_and_unmark_take_it_too_and_a_shortened_path_is_enough()
    {
        var (output, diag) = Run(Program(
            "  shard Audit { each tick as t {\n" +
            "    target $Name *me.Bank.Talk.#Frozen as a {\n" +
            "      if a carries *Bank.Talk.#Frozen { " + P("\"carries \" + a.Name.text") + " }\n" +
            "      unmark a *me.Bank.Talk.#Frozen\n    }\n" +
            "    target $Name not *Bank.Talk.#Frozen as a { " + P("\"free \" + a.Name.text") + " }\n" +
            "  } }\n"));
        Assert.False(diag.HasErrors, string.Join("\n", diag.Items));
        Assert.Equal(new[] { "carries alice", "free alice" }, output);
    }

    [Fact]
    public void Audience_takes_a_qualified_mark_not_a_shard()
    {
        var (_, diag) = Run(Program(
            "  event @Ping { }\n  shard Door { hear @Ping as p audience not *me.Bank.Talk.#Frozen { } }\n"));
        Assert.False(diag.HasErrors, string.Join("\n", diag.Items));
    }

    [Fact]
    public void A_misspelt_mark_is_VS0420_not_a_new_mark()
    {
        var (_, diag) = Run(Program(
            "  shard Audit { each tick as t { target $Name *me.Bank.Talk.#Frozn as a { } } }\n"));
        Assert.Contains(diag.Items, d => d.Code == "VS0420" && d.Message.Contains("*me.Bank.Talk.#Frozn"));
    }

    [Fact]
    public void A_mark_the_bundle_keeps_private_is_VS0420()
    {
        var (_, diag) = Run(Program(
            "  shard Audit { each tick as t { target $Name *me.Bank.Talk.#Frozen as a { } } }\n", bankShares: false));
        Assert.Contains(diag.Items, d => d.Code == "VS0420");
    }

    [Fact]
    public void A_shortened_path_two_bundles_answer_is_VS0306()
    {
        var (_, diag) = Run(Program(
            "  shard Audit { each tick as t { target $Name *Talk.#Frozen as a { } } }\n", chat: true));
        var d = Assert.Single(diag.Items, d => d.Code == "VS0306");
        Assert.Contains("*me.Bank.Talk.#Frozen", d.Message);
        Assert.Contains("*me.Chat.Talk.#Frozen", d.Message);
    }

    [Fact]
    public void A_bundle_that_checks_its_marks_counts_a_qualified_one_as_declared()
    {
        // `mark #Mine` opts the game into VS0218; the qualified #Frozen is Bank's, so nothing is asked of it.
        var (_, diag) = Run(Program(
            "  mark #Mine\n  shard Audit { each tick as t { target $Name *me.Bank.Talk.#Frozen as a { mark a #Mine } } }\n"));
        Assert.DoesNotContain(diag.Items, d => d.Code == "VS0218");
    }

    [Fact]
    public void A_star_before_a_qualified_mark_is_not_a_product()
    {
        var (_, diag) = Run(Program(
            "  shard Audit { each tick as t {\n    let n = 2 * 3\n" +
            "    target $Name not *me.Bank.Talk.#Frozen as a { mark a *me.Bank.Talk.#Frozen }\n  } }\n"));
        Assert.False(diag.HasErrors, string.Join("\n", diag.Items));
    }
}
