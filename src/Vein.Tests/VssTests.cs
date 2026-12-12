using Vein.Compiler.Diagnostics;
using Vein.Compiler.Project;
using Vein.Compiler.Tooling;
using Vein.Hosting;
using Xunit;

namespace Vein.Tests;

// D39 — a `.vss` is a list of shared templates (D27), one per line, by name. It reads as `bundle <Stem> by you` of
// `from` copies named after their templates, needing each template's bundle and that bundle's own needs; its own
// code merges in from shards/; its values are vein.settings' `[you.<Stem>]`. A name it cannot settle is an error,
// never a guess.
[Collection(ConsoleRuntime.Name)]
public class VssTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-vss-" + Guid.NewGuid().ToString("N"));

    public VssTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* a temp folder left behind is harmless */ }
    }

    private string Write(string relative, string text)
    {
        string path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    // A template that calls `sqrt` BARE: its own bundle needs Vein.Math, the copier never says so (L1).
    private const string Roots = """
        bundle Lib by t {
            need "Vein.Math"
            publicator P {
                shared("Copy it: says the root of x once.")
                shard Root {
                    tune("What to take the root of.")
                    var x: float = 4.0
                    run once { emit *Vein.Console.Io.@Print { text: "root " + sqrt(x) } }
                }
            }
        }
        """;

    /// A project `game/` whose `.veinproj` lists `lib/` as its bundles, with `game.vss` holding `lines`.
    private string Project(string lines, string? settings = null)
    {
        Write("lib/Lib/Lib.vein", Roots);
        Write("game/.veinproj", "{ \"Bundles\": [ \"../lib\" ] }");
        if (settings is not null) Write("game/vein.settings", settings);
        return Write("game/game.vss", lines);
    }

    private static List<string> Run(string path, int frames = 0)
    {
        var game = VeinGame.Open(path, VeinRuntime.Interpreter);
        var printed = new List<string>();
        game.Printed += (line, _) => printed.Add(line);
        Assert.True(game.Start(), string.Join("\n", game.Diagnostics));
        for (int i = 0; i < frames; i++) game.Step(1.0 / 60);
        return printed;
    }

    private static IReadOnlyList<Diagnostic> Check(string path) => VeinGame.Check(path, File.ReadAllText(path));

    // ---- what a line becomes ---------------------------------------------------------------------

    [Fact]
    public void A_line_copies_the_one_template_of_its_name_and_the_template_s_own_needs_come_along()
    {
        // `sqrt` resolves in the copy although nothing in game.vss needs Vein.Math: the composition carries Lib's needs.
        string game = Project("// a comment, then a blank line\n\n!Root   // the root of x\n");
        Assert.Equal("root 2", Assert.Single(Run(game)));
    }

    [Fact]
    public void A_hand_written_from_carries_the_template_s_needs_too()
    {
        // L1, closed: the same copy written in a .vein with no `need` line — not Lib's, not Vein.Math — resolves `sqrt`.
        Write("lib/Lib/Lib.vein", Roots);
        Write("game/.veinproj", "{ \"Bundles\": [ \"../lib\" ] }");
        string game = Write("game/game.vein", "bundle Game by you {\n    shard R from *t.Lib.P.!Root\n}\n");
        Assert.DoesNotContain(Check(game), d => d.Severity == Severity.Error);
        Assert.Equal("root 2", Assert.Single(Run(game)));
    }

    [Fact]
    public void A_copy_brings_its_template_s_builder_with_the_shapes_its_bundle_needs()
    {
        // The builder includes $Tint, Vein.Graphics's: Lib needs Graphics, the copier needs nothing. Its parameters are
        // Plot's two and Tint's four — six, not two (VS0204 "takes 2, got 6" before).
        Write("lib/Lib/Lib.vein", """
            bundle Lib by t {
                need "Vein.Graphics"
                publicator P {
                    shared("A plot of land.")
                    shape $Plot { col: int, row: int }
                    shared("A plot, tinted.")
                    mark #Plot
                    shared("Makes a tinted plot.")
                    builder Plot { $Plot $Tint   mark #Plot }
                    shared("Copy it: sows one plot and says its tint.")
                    shard Sow {
                        run once { bring Plot(1, 2, 0.25, 0.5, 0.75, 1.0) }
                        hear *Vein.Time.Clock.@Ticked as k {
                            if k.frame == 2 {
                                target $Plot #Plot as p { emit *Vein.Console.Io.@Print { text: "plot " + p.Plot.row + " red " + p.Tint.r } }
                            }
                        }
                    }
                }
            }
            """);
        Write("game/.veinproj", "{ \"Bundles\": [ \"../lib\" ] }");
        string game = Write("game/game.vein", "bundle Game by you {\n    shard S from *t.Lib.P.!Sow\n}\n");
        Assert.DoesNotContain(Check(game), d => d.Severity == Severity.Error);
        Assert.Equal("plot 2 red 0.25", Assert.Single(Run(game, frames: 3)));
    }

    [Fact]
    public void A_copy_reads_an_enum_its_template_s_shape_declares()
    {
        Write("lib/Lib/Lib.vein", """
            bundle Lib by t {
                publicator P {
                    shared("Where a match is.")
                    shape $Match {
                        enum Phase { Planning, Fighting }
                        phase: Phase = Phase.Planning
                    }
                    shared("Copy it: starts a match and says its phase.")
                    shard Start {
                        run once {
                            let m = spawn()
                            attach $Match to m { phase: Phase.Fighting }
                        }
                        hear *Vein.Time.Clock.@Ticked as k {
                            if k.frame == 2 {
                                target $Match as m { if m.Match.phase == Phase.Fighting { emit *Vein.Console.Io.@Print { text: "fighting" } } }
                            }
                        }
                    }
                }
            }
            """);
        Write("game/.veinproj", "{ \"Bundles\": [ \"../lib\" ] }");
        string game = Write("game/game.vein", "bundle Game by you {\n    shard S from *t.Lib.P.!Start\n}\n");
        Assert.DoesNotContain(Check(game), d => d.Severity == Severity.Error);
        Assert.Equal("fighting", Assert.Single(Run(game, frames: 3)));
    }

    [Fact]
    public void Its_values_are_vein_settings_under_you_and_the_file_s_name_keyed_by_the_template_s_name()
    {
        string game = Project("!Root\n", settings: "[you.Game]\nRoot.x = 9.0\n");
        Assert.Equal("root 3", Assert.Single(Run(game)));

        var root = Assert.Single(SettingsIndex.For(game).Settings, s => s.Key == "you.Game.Root.x");
        Assert.Equal(("4.0", "9.0"), (root.Default, root.Value));
        Assert.EndsWith("game.vss", root.File);
        Assert.Equal(1, root.Line);
    }

    [Fact]
    public void Shards_beside_it_merge_into_the_composition_and_reach_its_copies()
    {
        string game = Project("!Root\n");
        Write("game/shards/Hello.vein", """
            shard Hello {
                run once { emit *Vein.Console.Io.@Print { text: "hello, x is " + !Root.x } }
            }
            """);
        var printed = Run(game);
        Assert.Contains("hello, x is 4", printed);
        Assert.Contains("root 2", printed);
    }

    [Theory]
    [InlineData("pit_walkers", "PitWalkers")]
    [InlineData("my-game", "MyGame")]
    [InlineData("Game", "Game")]
    [InlineData("9lives", null)]
    public void The_bundle_is_named_after_the_file(string stem, string? bundle) =>
        Assert.Equal(bundle, VssFile.BundleName(stem));

    [Fact]
    public void A_fragment_beside_a_vss_belongs_to_it()
    {
        string game = Project("!Root\n");
        string hello = Write("game/shards/Hello.vein", "shard Hello { }\n");
        Assert.Equal(Path.GetFullPath(game), BundleLoader.LocateMainFile(hello));
    }

    // ---- what it refuses -------------------------------------------------------------------------

    [Fact]
    public void An_unknown_name_is_VS0386_with_the_closest_one()
    {
        string game = Project("!Root\n!Roo\n");
        var d = Assert.Single(Check(game), x => x.Severity == Severity.Error);
        Assert.Equal(("VS0386", 2), (d.Code, d.Span.Line));
        Assert.Contains("`!Root`", d.Message);
    }

    [Fact]
    public void Two_bundles_sharing_a_name_is_VS0433_and_a_full_line_chooses()
    {
        Write("lib/Other/Other.vein", """
            bundle Other by u {
                publicator Q {
                    shared("Another root.")
                    shard Root { run once { emit *Vein.Console.Io.@Print { text: "other root" } } }
                }
            }
            """);
        string game = Project("!Root\n");
        var d = Assert.Single(Check(game), x => x.Severity == Severity.Error);
        Assert.Equal("VS0433", d.Code);
        Assert.Contains("*t.Lib.P.!Root", d.Message);
        Assert.Contains("*u.Other.Q.!Root", d.Message);

        Write("game/game.vss", "*u.Other.Q.!Root\n");
        Assert.Equal("other root", Assert.Single(Run(game)));
    }

    [Theory]
    [InlineData("need \"Vein.Console\"")]
    [InlineData("tune x = 1.0")]
    [InlineData("!a b")]
    [InlineData("shard X { }")]
    [InlineData("Root")]
    public void A_line_that_names_no_template_is_VS0432(string line)
    {
        string game = Project("!Root\n" + line + "\n");
        var d = Assert.Single(Check(game), x => x.Severity == Severity.Error);
        Assert.Equal(("VS0432", 2), (d.Code, d.Span.Line));
    }

    [Fact]
    public void The_same_name_twice_is_VS0432()
    {
        string game = Project("!Root\n*t.Lib.P.!Root\n");
        var d = Assert.Single(Check(game), x => x.Severity == Severity.Error);
        Assert.Equal(("VS0432", 2), (d.Code, d.Span.Line));
        Assert.Contains("line 1", d.Message);
    }

    [Fact]
    public void A_template_whose_bundle_runs_shards_of_its_own_is_VS0434()
    {
        Write("lib/Busy/Busy.vein", """
            bundle Busy by t {
                publicator P {
                    shared("A template.")
                    shard Quiet { }
                }
                shard Noisy { run once { emit *Vein.Console.Io.@Print { text: "noisy" } } }
            }
            """);
        string game = Project("!Quiet\n");
        var d = Assert.Single(Check(game), x => x.Code == "VS0434");
        Assert.Equal((Severity.Warning, 1), (d.Severity, d.Span.Line));
        Assert.Contains("!Noisy", d.Message);
    }

    [Fact]
    public void A_settings_section_for_a_vss_beside_another_program_is_not_unknown()
    {
        string game = Project("!Root\n", settings: "[you.Game]\nRoot.x = 9.0\n");
        string other = Write("game/other.vein", "bundle Other by me { }\n");
        Assert.DoesNotContain(SettingsIndex.For(other).Problems, p => p.Code == "VS0357");
        Assert.Empty(SettingsIndex.For(game).Problems);
    }
}
