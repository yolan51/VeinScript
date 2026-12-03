using System.Text.Json;
using Vein.Compiler.Tooling;
using Xunit;

namespace Vein.Tests;

// D39 — the Connectome: every shard template a file can see, read from its source, and how they relate by their
// words. Discovered, never demonstrated: every relation says so.
public class ConnectomeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-connectome-" + Guid.NewGuid().ToString("N"));

    public ConnectomeTests() => Directory.CreateDirectory(_dir);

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

    private static string Template(string bundle, string shard, string body) => $$"""
        bundle {{bundle}} by t {
            publicator P {
                shared("A {{shard}}.")
                shard {{shard}} {
        {{body}}
                }
            }
        }
        """;

    /// Four templates in the registry's words (D36): two movers, a death check, a door that opens on arrival.
    private Connectome.Result World()
    {
        Write("lib/Walk/Walk.vein", Template("Walk", "Walk", """
                    tune("How fast.")
                    var pace: float = 1.0
                    each tick {
                        target $Position $Motion #Moving not #Dead as m {
                            m.Position.x = m.Motion.x * pace
                            unmark m #Moving
                            emit @Arrived { who: m }
                        }
                    }
            """));
        Write("lib/Fly/Fly.vein", Template("Fly", "Fly", """
                    each tick {
                        target $Position $Motion as m {
                            m.Position.x = m.Motion.x
                            emit @Arrived { who: m }
                        }
                    }
            """));
        Write("lib/Life/Life.vein", Template("Life", "Death", """
                    settled {
                        target $Health not #Dead as h {
                            if h.Health.hp <= 0.0 {
                                mark h #Dead
                                emit @Died { who: h }
                            }
                        }
                    }
            """));
        Write("lib/Door/Door.vein", Template("Door", "Door", """
                    var opened = 0
                    hear @Arrived as a { opened += 1 }
            """));
        Write("game/.veinproj", "{ \"Bundles\": [ \"../lib\" ] }");
        return Connectome.For(Write("game/game.vss", "!Walk\n"));
    }

    [Fact]
    public void A_template_is_described_by_its_settings_and_what_it_needs_refuses_writes_and_says()
    {
        var walk = Assert.Single(World().Templates, t => t.Path == "*t.Walk.P.!Walk");
        Assert.Equal("A Walk.", walk.Doc);
        var pace = Assert.Single(walk.Settings);
        Assert.Equal(("pace", "float", "1.0", "How fast."), (pace.Name, pace.Type, pace.Default, pace.Doc));
        Assert.Equal(new[] { "each tick" }, walk.Runs);
        Assert.Equal(new[] { "#Moving", "$Motion", "$Position" }, walk.Needs);
        Assert.Equal(new[] { "#Dead" }, walk.Refuses);
        // Registry shapes' fields are state too, though Walk's bundle declares none of them.
        Assert.Equal(new[] { "$Motion.x" }, walk.Reads);
        Assert.Equal(new[] { "$Position.x" }, walk.Writes);
        Assert.Equal(new[] { "#Moving" }, walk.Takes);
        Assert.Equal(new[] { "@Arrived" }, walk.Emits);
        Assert.EndsWith("Walk.vein", walk.File);
    }

    [Fact]
    public void Templates_relate_by_their_words()
    {
        var r = World();
        bool Has(string kind, string from, string? to, string via) =>
            r.Relations.Any(x => x.Kind == kind && x.From == from && x.To == to && x.Via == via);

        Assert.True(Has("feeds", "*t.Walk.P.!Walk", "*t.Door.P.!Door", "@Arrived"));
        Assert.True(Has("stops", "*t.Life.P.!Death", "*t.Walk.P.!Walk", "#Dead"));
        Assert.True(Has("alternative", "*t.Fly.P.!Fly", "*t.Walk.P.!Walk", "@Arrived"));
        Assert.True(Has("may clash", "*t.Fly.P.!Fly", "*t.Walk.P.!Walk", "$Position.x"));
        Assert.True(Has("unproduced", "*t.Life.P.!Death", null, "$Health"));
        Assert.True(Has("unproduced", "*t.Walk.P.!Walk", null, "#Moving"));
        // Death gives #Dead: it is produced, so nothing that refuses or needs it is "unproduced".
        Assert.DoesNotContain(r.Relations, x => x.Kind == "unproduced" && x.Via == "#Dead");
        Assert.All(r.Relations, x => Assert.Equal(Connectome.Evidence, x.Evidence));
    }

    [Fact]
    public void Alternatives_and_unproduced_speak_only_of_the_registry_s_words()
    {
        Write("lib/Ask/Ask.vein", """
            bundle Ask by t {
                publicator P {
                    shared("Something asked.")
                    event @Ask { }
                    shared("Asks.")
                    shard One { run once { emit @Ask { } } }
                    shared("Asks too.")
                    shard Two { run once { emit @Ask { } } }
                }
            }
            """);
        var r = World();
        Assert.DoesNotContain(r.Relations, x => x.Kind == "alternative" && x.Via == "@Ask");
    }

    [Fact]
    public void The_text_and_the_json_say_what_the_relations_are_worth()
    {
        var r = World();
        string text = Connectome.Render(r);
        Assert.Contains("*t.Walk.P.!Walk", text);
        Assert.Contains("pace: float = 1.0", text);
        Assert.Contains("discovered (metadata, untested)", text);
        Assert.Contains("stops        !Death ⊣ !Walk   #Dead", text);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Connectome.Json(r)));
        var root = json.RootElement;
        Assert.Equal(Connectome.Evidence, root.GetProperty("evidence").GetString());
        var walk = root.GetProperty("templates").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "Walk");
        Assert.Equal("pace", walk.GetProperty("settings")[0].GetProperty("name").GetString());
        Assert.Equal("#Dead", walk.GetProperty("refuses")[0].GetString());
        Assert.All(root.GetProperty("relations").EnumerateArray(),
            x => Assert.Equal(Connectome.Evidence, x.GetProperty("evidence").GetString()));
    }
}
