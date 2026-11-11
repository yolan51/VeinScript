using Vein.Compiler.Backends;
using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Vein.Compiler.Service;
using Xunit;

namespace Vein.Tests;

// D36: the registry (vein-registry/Registry.vein) — words every bundle may use with no declaration and no `need`, and
// ONE memory per word: a hundred bundles that name `@Died` emit and hear the same event, mark the same `#Dead`, read
// the same `$Health`. A bundle's own copy of a registry word lands on the registry's (a note says to remove it); a copy
// whose fields do not fit stays the bundle's own (a note says so).
public class RegistryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-registry-" + Guid.NewGuid().ToString("N"));

    public RegistryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        // Only ever the temp directory this test just created.
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string P(string expr) => "emit *Vein.Console.Io.@Print { text: " + expr + " }";

    [Fact]
    public void A_bundle_uses_registry_words_with_no_declaration_and_no_need()
    {
        string src = string.Join("\n",
            "bundle Game by me {",
            "    shard S {",
            "        run once {",
            "            let a = spawn()",
            "            attach $Health to a { hp: 5.0 }",
            "            attach $Purse to a { coins: 3 }",
            "            mark a #Dead",
            "            emit @Died { who: a }",
            "        }",
            "        hear @Died as d {",
            "            target $Health $Purse #Dead on d.who as h { " + P("\"hp \" + h.Health.hp + \" coins \" + h.Purse.coins + \" killer \" + d.killer") + " }",
            "        }",
            "    }",
            "}");
        var r = new VeinCompilerService().Compile(new CompileRequest("game.vein", src, ProjectDir: _dir));
        Assert.True(r.Success, string.Join("\n", r.Diagnostics.Select(d => d.ToString())));
        Assert.DoesNotContain(r.Diagnostics, d => d.Severity != Severity.Info);
        var sw = new StringWriter();
        new Interp { Ticks = 2 }.Run(r.Modules[0], new StringReader(""), sw);
        Assert.Contains("hp 5 coins 3 killer 0", sw.ToString());   // killer: the registry's default
        Assert.True(new CSharpBackend().Emit(r.Modules[0]).Success);
    }

    private (string Output, DiagnosticBag Diag) Link(string a, string b)
    {
        // In `bundles/`, where a project's bundles are indexed: a shared event merges with the others the index has.
        Directory.CreateDirectory(Path.Combine(_dir, "bundles"));
        File.WriteAllText(Path.Combine(_dir, "bundles", "A.vein"), a);
        File.WriteAllText(Path.Combine(_dir, "bundles", "B.vein"), b);
        string app = Path.Combine(_dir, "Two.app.vein");
        File.WriteAllText(app, "app Two {\n load \"bundles/A.vein\"\n load \"bundles/B.vein\"\n}");
        var diag = new DiagnosticBag();
        var linked = AppLinker.Link(app, File.ReadAllText(app), diag);
        Assert.False(diag.HasErrors, string.Join("\n", diag.Items.Select(d => d.ToString())));
        var sw = new StringWriter();
        new Interp { Ticks = 3 }.Run(linked!.Module, new StringReader(""), sw);
        return (sw.ToString(), diag);
    }

    [Fact]
    public void Two_bundles_fall_on_one_memory_whether_they_declared_the_word_or_not()
    {
        // A declares its OWN #Usable and @Died (copies of the registry's); B declares neither.
        var (output, diag) = Link(string.Join("\n",
            "bundle A by me {",
            "    mark #Usable",
            "    event @Died { who: Entity, killer: Entity = 0 }",
            "    shard Kill { run once { let v = spawn()  attach $Health to v { hp: 0.0 }  mark v #Usable  emit @Died { who: v } } }",
            "}"), string.Join("\n",
            "bundle B by me {",
            "    shard Watch {",
            "        hear @Died as d { " + P("\"B heard a death\"") + " }",
            "        each tick { target $Health #Usable as h { " + P("\"B sees the mark\"") + " } }",
            "    }",
            "}"));
        Assert.Contains("B heard a death", output);
        Assert.Contains("B sees the mark", output);
    }

    [Fact]
    public void A_copy_says_remove_it_and_a_copy_that_does_not_fit_stays_its_own()
    {
        var notes = new VeinCompilerService().Compile(new CompileRequest("a.vein", string.Join("\n",
            "bundle A by me {",
            "    event @Died { who: Entity, killer: Entity = 0 }",
            "    event @Sold { item: string }",
            "    shape $Health { hp: int }",
            "}"), ProjectDir: _dir)).Diagnostics;
        Assert.Contains(notes, d => d.Code == "VS0424" && d.Message.StartsWith("@Died") && d.Severity == Severity.Info);
        Assert.Contains(notes, d => d.Code == "VS0425" && d.Message.StartsWith("@Sold") && d.Severity == Severity.Info);
        Assert.Contains(notes, d => d.Code == "VS0425" && d.Message.StartsWith("$Health") && d.Severity == Severity.Info);

        // A's @Sold has other fields: it is A's own, so a bundle hearing the registry's @Sold does not hear it.
        var (output, _) = Link(string.Join("\n",
            "bundle A by me {",
            "    event @Sold { item: string }",
            "    shard S { run once { emit @Sold { item: \"wheat\" } } }",
            "}"), string.Join("\n",
            "bundle B by me {",
            "    shard Watch { hear @Sold as s { " + P("\"B heard a sale\"") + " } }",
            "}"));
        Assert.DoesNotContain("B heard a sale", output);
    }

    [Fact]
    public void Muting_a_registry_mark_needs_no_declaration()
    {
        // genesis.Core's clock mutes #Daytime, which the kits' shards carry: the registry's mark is everybody's.
        var r = new VeinCompilerService().Compile(new CompileRequest("clock.vein",
            "bundle Clock by me {\n    shard Night { run once { mute #Daytime } }\n}", ProjectDir: _dir));
        Assert.DoesNotContain(r.Diagnostics, d => d.Code == "VS0354");
    }

    [Fact]
    public void Another_bundles_builder_of_registry_words_is_brought_with_none_declared()
    {
        // samples/three_devs: ann's Sheep builder names $Name and $Health, which neither ann nor cat declares.
        var (output, diag) = Link(string.Join("\n",
            "bundle A by me {",
            "    publicator Flock {",
            "        shared(\"A sheep.\")",
            "        builder Sheep { $Name $Health   mark #Sheep }",
            "        shared(\"A sheep of the flock.\")",
            "        mark #Sheep",
            "    }",
            "}"), string.Join("\n",
            "bundle B by me {",
            "    need \"me.A\"",
            "    shard Buy {",
            "        run once { bring Sheep(\"Polly\", 7.0, 10.0) }",
            "        each tick { target $Name $Health #Sheep as s { " + P("s.Name.text + \" \" + s.Health.hp") + " } }",
            "    }",
            "}"));
        Assert.Contains("Polly 7", output);
        Assert.DoesNotContain(diag.Items, d => d.Code is "VS0210" or "VS0204");
    }

    // Converging: two developers share `@Healed` the same afternoon, before the registry has it.
    private static string Healer(string author, string bundle, string fields, string body) => string.Join("\n",
        $"bundle {bundle} by {author} {{",
        "    publicator Care {",
        "        shared(\"Someone was healed.\")",
        $"        event @Healed {{ {fields} }}",
        "    }",
        $"    shard S {{ {body} }}",
        "}");

    [Fact]
    public void Two_bundles_that_share_an_event_whose_fields_fit_hear_each_other()
    {
        // B's has a field A's has not, with a default: one event, `@Healed { who, amount, crit = false }`.
        var (output, diag) = Link(
            Healer("alice", "A", "who: Entity, amount: float", "run once { emit @Healed { who: spawn(), amount: 4.0 } }"),
            Healer("bob", "B", "who: Entity, amount: float, crit: bool = false", "hear @Healed as h { " + P("\"B heard \" + h.amount + \" crit \" + h.crit") + " }"));
        Assert.Contains("B heard 4 crit false", output);
        Assert.DoesNotContain(diag.Items, d => d.Code == "VS0426");
    }

    [Fact]
    public void Shared_events_whose_fields_do_not_fit_stay_apart_and_say_so()
    {
        var (output, diag) = Link(
            Healer("alice", "A", "who: Entity, amount: float", "run once { emit @Healed { who: spawn(), amount: 4.0 } }"),
            Healer("bob", "B", "who: Entity, amount: int", "hear @Healed as h { " + P("\"B heard it\"") + " }"));
        Assert.DoesNotContain("B heard it", output);
        Assert.Contains(diag.Items, d => d.Code == "VS0426" && d.Severity == Severity.Info);
    }
}
