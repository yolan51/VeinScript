using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Vein.Compiler.Service;
using Xunit;

namespace Vein.Tests;

// D33: an event's hearers run in ROUNDS, each reading the payload as the round before it left it. A bundle's hears
// run after the hears of the bundles it `need`s; `order @E { … }` lists, and the project's `vein.order`, fix the rest.
// Inside one round D31 holds: every hearer reads the same payload and the writes fold.
[Collection(ConsoleRuntime.Name)]
public class HearOrderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-hearorder-" + Guid.NewGuid().ToString("N"));

    public HearOrderTests() => Directory.CreateDirectory(Path.Combine(_dir, "bundles"));

    public void Dispose()
    {
        // Only ever the temp directory this test just created.
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string P(string expr) => "emit *Vein.Console.Io.@Print { text: " + expr + " }";

    // Hits declares @Hit and prints what lands; Add (+20) needs Hits; Half (× 0.5) needs Add.
    private void Kits(string addExtra = "", string halfExtra = "")
    {
        File.WriteAllText(Path.Combine(_dir, "bundles", "Hits.vein"),
            "bundle Hits by me {\n  need \"Vein.Console\"\n" +
            "  publicator Signals { shared(\"d\") event @Hit { amount: float folds sum } }\n" +
            "  shard Land { hear @Hit settled as h { " + P("\"landed \" + h.amount") + " } }\n}");
        File.WriteAllText(Path.Combine(_dir, "bundles", "Add.vein"),
            "bundle Add by me {\n  need \"me.Hits\"\n" + addExtra +
            "  shard Plus { hear @Hit as h { h.amount += 20.0 } }\n}");
        File.WriteAllText(Path.Combine(_dir, "bundles", "Half.vein"),
            "bundle Half by me {\n  need \"me.Add\"\n  need \"me.Hits\"\n" + halfExtra +
            "  shard Halve { hear @Hit as h { h.amount = h.amount * 0.5 } }\n}");
    }

    private string Game(string extra = "")
    {
        string game = Path.Combine(_dir, "game.vein");
        File.WriteAllText(game, "bundle Game by me {\n  need \"me.Half\"\n  need \"me.Add\"\n  need \"me.Hits\"\n" + extra +
            "  shard Swing { run once { emit @Hit { amount: 100.0 } } }\n}");
        return game;
    }

    private static (string[] Output, DiagnosticBag Diag) Run(string path)
    {
        var diag = new DiagnosticBag();
        var linked = AppLinker.LinkNeeds(path, File.ReadAllText(path), diag);
        Assert.NotNull(linked);
        if (diag.HasErrors) return (Array.Empty<string>(), diag);
        var sw = new StringWriter();
        new Interp().Run(linked!.Module, new StringReader(""), sw);
        return (sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToArray(), diag);
    }

    [Fact]
    public void A_bundle_hears_after_the_bundles_it_needs()
    {
        Kits();
        // Add reads 100 and adds 20; Half needs Add, so it reads 120. (One round, as before: 100 + 20 − 50 = 70.)
        Assert.Equal(new[] { "landed 60" }, Run(Game()).Output);
    }

    [Fact]
    public void An_order_list_in_a_bundle_runs_after_the_automatic_rounds_in_its_order()
    {
        Kits();
        var (output, _) = Run(Game("  order @Hit { *me.Half.!Halve  *me.Add.!Plus }\n"));
        Assert.Equal(new[] { "landed 70" }, output);   // 100 × 0.5, then + 20
    }

    [Fact]
    public void The_projects_vein_order_wins_over_every_bundles_list()
    {
        Kits();
        File.WriteAllText(Path.Combine(_dir, "vein.order"), "# the project's say\n@Hit\n    me.Half.Halve\n    me.Add.Plus\n");
        var (output, _) = Run(Game("  order @Hit { *me.Add.!Plus  *me.Half.!Halve }\n"));
        Assert.Equal(new[] { "landed 70" }, output);
    }

    [Fact]
    public void Two_bundles_lists_that_contradict_are_VS0416_with_a_list_to_paste()
    {
        Kits(addExtra: "  order @Hit { !Plus  *me.Half.!Halve }\n", halfExtra: "  order @Hit { !Halve  *me.Add.!Plus }\n");
        var d = Assert.Single(Run(Game()).Diag.Items, x => x.Code == "VS0416");
        Assert.Contains("contradict", d.Message);
        Assert.Contains("vein.order", d.Message);
    }

    [Fact]
    public void A_contradiction_is_settled_by_vein_order()
    {
        Kits(addExtra: "  order @Hit { !Plus  *me.Half.!Halve }\n", halfExtra: "  order @Hit { !Halve  *me.Add.!Plus }\n");
        File.WriteAllText(Path.Combine(_dir, "vein.order"), "@Hit\n    me.Add.Plus\n    me.Half.Halve\n");
        var (output, diag) = Run(Game());
        Assert.DoesNotContain(diag.Items, x => x.Code == "VS0416");
        Assert.Equal(new[] { "landed 60" }, output);
    }

    [Fact]
    public void Lists_that_fit_into_one_chain_merge()
    {
        var chain = HearRounds.Merge(new[]
        {
            ("a", (IReadOnlyList<string>)new[] { "x.B.Boost", "x.F.Armor", "x.B.Guard" }),
            ("b", (IReadOnlyList<string>)new[] { "x.F.Armor", "x.S.Absorb", "x.B.Guard" }),
        }, out var problem);
        Assert.Null(problem);
        Assert.Equal(new[] { "x.B.Boost", "x.F.Armor", "x.S.Absorb", "x.B.Guard" }, chain);

        HearRounds.Merge(new[]
        {
            ("a", (IReadOnlyList<string>)new[] { "x.B.Boost" }),
            ("b", (IReadOnlyList<string>)new[] { "x.F.Armor" }),
        }, out problem);
        Assert.Contains("nothing says whether", problem);
    }

    [Fact]
    public void A_malformed_vein_order_line_is_VS0417()
    {
        Kits();
        File.WriteAllText(Path.Combine(_dir, "vein.order"), "@Hit\n    Plus\n");
        Assert.Single(Run(Game()).Diag.Items, x => x.Code == "VS0417");
    }

    // ---- one bundle --------------------------------------------------------------------------------------------

    private static IReadOnlyList<Diagnostic> Diags(string body) =>
        new VeinCompilerService().Compile(new CompileRequest("t.vein", "bundle T by me {\n" + body + "\n}")).Diagnostics;

    private static string[] RunOne(string body)
    {
        var r = new VeinCompilerService().Compile(new CompileRequest("t.vein", "bundle T by me {\n" + body + "\n}"));
        Assert.True(r.Success, string.Join("\n", r.Diagnostics.Select(d => d.ToString())));
        var sw = new StringWriter();
        new Interp().Run(r.Modules[0], new StringReader(""), sw);
        return sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToArray();
    }

    private const string Ping =
        "  event @Ping { score: int folds sum, note: string }\n" +
        "  shard Send { run once { emit @Ping { score: 10, note: \"sent\" } } }\n";

    [Fact]
    public void Without_an_order_one_bundle_is_one_round_as_before()
    {
        var output = RunOne(Ping +
            "  shard A { hear @Ping as p { " + P("\"A \" + p.score") + "  p.score += 1 } }\n" +
            "  shard B { hear @Ping as p { " + P("\"B \" + p.score") + "  p.score += 2 } }\n" +
            "  shard S { hear @Ping settled as p { " + P("\"end \" + p.score") + " } }");
        Assert.Equal(new[] { "A 10", "B 10", "end 13" }, output);

        var r = new VeinCompilerService().Compile(new CompileRequest("t.vein", "bundle T by me {\n" + Ping +
            "  shard A { hear @Ping as p { p.score += 1 } }\n}"));
        Assert.DoesNotContain(r.Modules[0].Shards.SelectMany(s => s.Methods).SelectMany(m => m.Attrs), a => a.Name == "round");
    }

    [Fact]
    public void An_order_in_one_bundle_chains_its_hears()
    {
        var output = RunOne(Ping +
            "  order @Ping { !B  !A }\n" +
            "  shard A { hear @Ping as p { " + P("\"A \" + p.score") + "  p.score += 1 } }\n" +
            "  shard B { hear @Ping as p { " + P("\"B \" + p.score") + "  p.score += 2 } }\n" +
            "  shard S { hear @Ping settled as p { " + P("\"end \" + p.score") + " } }");
        Assert.Equal(new[] { "B 10", "A 12", "end 13" }, output);
    }

    [Fact]
    public void Writers_in_different_rounds_are_no_VS0409()
    {
        const string writers =
            "  shard A { hear @Ping as p { p.note = \"a\" } }\n" +
            "  shard B { hear @Ping as p { p.note = \"b\" } }\n";
        Assert.Contains(Diags(Ping + writers), d => d.Code == "VS0409");
        Assert.DoesNotContain(Diags(Ping + "  order @Ping { !A  !B }\n" + writers), d => d.Code == "VS0409");
    }

    [Fact]
    public void An_order_naming_a_shard_without_the_hear_or_twice_is_VS0415()
    {
        Assert.Contains(Diags(Ping + "  order @Ping { !Send }\n"), d => d.Code == "VS0415");
        Assert.Contains(Diags(Ping + "  shard A { hear @Ping as p { p.score += 1 } }\n  order @Ping { !A  !A }\n"), d => d.Code == "VS0415");
        Assert.Contains(Diags(Ping + "  shard A { hear @Ping as p { p.score += 1 } }\n  order @Ping { !A }\n  order @Ping { !A }\n"), d => d.Code == "VS0415");
        Assert.Contains(Diags(Ping + "  order @Ping { !Nobody }\n"), d => d.Code == "VS0352");
    }

    [Fact]
    public void A_settled_hearer_cannot_write_the_payload_VS0407()
    {
        Assert.Contains(Diags(Ping + "  shard S { hear @Ping settled as p { p.score += 1 } }"), d => d.Code == "VS0407");
    }

    [Fact]
    public void Order_and_group_stay_names()
    {
        Assert.DoesNotContain(Diags(Ping + "  shard A { var order = 3\n var group = 2\n run once { order += group } }"), d => d.Severity == Severity.Error);
    }

    // ---- groups 1–10, 5 unless said ---------------------------------------------------------------------------

    [Fact]
    public void A_group_2_hear_runs_before_a_bundle_it_would_otherwise_follow()
    {
        Kits();
        // Plus (Add) is depth 1, Halve (Half) depth 2; put Halve in group 2 and it runs first: 100 × 0.5 + 20.
        File.WriteAllText(Path.Combine(_dir, "bundles", "Half.vein"),
            "bundle Half by me {\n  need \"me.Add\"\n  need \"me.Hits\"\n" +
            "  shard Halve { hear @Hit group 2 as h { h.amount = h.amount * 0.5 } }\n}");
        Assert.Equal(new[] { "landed 70" }, Run(Game()).Output);
    }

    [Fact]
    public void A_shards_group_applies_to_its_hears_and_a_hears_own_group_wins()
    {
        var output = RunOne(Ping +
            "  shard Late group 8 {\n    hear @Ping as p { " + P("\"late \" + p.score") + "  p.score += 1 }\n  }\n" +
            "  shard Early group 8 {\n    hear @Ping group 2 as p { " + P("\"early \" + p.score") + "  p.score += 2 }\n  }\n" +
            "  shard Middle { hear @Ping as p { " + P("\"middle \" + p.score") + "  p.score += 4 } }\n" +
            "  shard S { hear @Ping settled as p { " + P("\"end \" + p.score") + " } }");
        Assert.Equal(new[] { "early 10", "middle 12", "late 16", "end 17" }, output);
    }

    [Fact]
    public void Vein_order_moves_a_whole_bundle_or_one_shard_to_a_group()
    {
        Kits();
        File.WriteAllText(Path.Combine(_dir, "vein.order"), "@Hit\n    group 1: me.Half.*\n");
        Assert.Equal(new[] { "landed 70" }, Run(Game()).Output);

        File.WriteAllText(Path.Combine(_dir, "vein.order"), "@Hit\n    group 9: me.Add.Plus\n");
        Assert.Equal(new[] { "landed 70" }, Run(Game()).Output);   // Plus last: 100 × 0.5 + 20
    }

    [Fact]
    public void A_group_outside_1_to_10_or_on_a_settled_hear_is_VS0418()
    {
        Assert.Contains(Diags(Ping + "  shard A { hear @Ping group 11 as p { p.score += 1 } }"), d => d.Code == "VS0418");
        Assert.Contains(Diags(Ping + "  shard A group 0 { hear @Ping as p { p.score += 1 } }"), d => d.Code == "VS0418");
        Assert.Contains(Diags(Ping + "  shard A { hear @Ping group 3 settled as p { } }"), d => d.Code == "VS0418");
    }

    [Fact]
    public void A_chain_against_the_groups_is_VS0416()
    {
        Assert.Contains(Diags(Ping + "  order @Ping { !A  !B }\n" +
            "  shard A group 7 { hear @Ping as p { p.score += 1 } }\n  shard B group 3 { hear @Ping as p { p.score += 2 } }"),
            d => d.Code == "VS0416");
    }
}
