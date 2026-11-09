using System.Text.Json.Nodes;
using Vein.Compiler.Ir;
using Vein.Compiler.Service;
using Vein.Hosting;
using Xunit;

namespace Vein.Tests;

// THE RULES RUNNER (VeinRules) and stdlib Vein.Rules, D34: kits answering a request from outside any game, the work
// VeinWagon's API does. Kits here are fixtures in a temp folder — a `core` kit of shared words, a `garden` kit with a
// rule bundle and a look bundle — never VeinGenesis. The request and answer are VeinWagon's docs/API.md JSON.
public class RulesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-rules-test-" + Guid.NewGuid().ToString("N"));

    public RulesTests()
    {
        Write("kits/core/Words/Words.vein", """
            bundle Words by fx {
                need "Vein.Transform"
                publicator Shared {
                    shared("A player.")
                    mark #Player
                    shared("Someone used something.")
                    event @Used { who: Entity, what: Entity }
                    shared("What could not happen, and why.")
                    event @Refused { who: Entity, what: Entity = 0, why: string }
                    shared("A colour no rule here reads.")
                    shape $Paint { hue: int = 0 }
                    shared("The hour, on the clock the core kit makes at boot.")
                    shape $Hour { h: int = 0 }
                }
                // The kit's own identity, made at boot as genesis.Core's calendar is: `kit:<n>` in an answer.
                shard Clock {
                    run once {
                        let c = spawn()
                        attach $Hour to c { h: 0 }
                    }
                    each tick { target $Hour as c { c.Hour.h += 1 } }
                }
            }
            """);
        Write("kits/garden/Beds/Beds.vein", """
            bundle Beds by garden {
                need "fx.Words"
                need "Vein.Transform"
                need "Vein.Math"
                publicator Roles {
                    shared("A bed's flower.")
                    shape $Bed { kind: string = "rose" }
                    shared("Grass, never dug.")
                    mark #Grass
                    shared("Dug and ready.")
                    mark #Dug
                    shared("A bed was dug.")
                    event @Dug { bed: Entity, who: Entity = 0 }
                    shared("A bed of grass to dig.")
                    builder Bed { $Bed *Vein.Transform.Spatial.$Position   mark #Grass }
                }
                // Private: how often it was dug. A kit's bookkeeping, never among an answer's changes.
                shape $Turns { count: int = 0 }
                // Private too: a kit's own step between its hears, never among an answer's events.
                event @Counted { bed: Entity }

                shard Dig {
                    hear *fx.Words.Shared.@Used as u {
                        target $Bed $Position on u.what as b {
                            target $Position on u.who as w {
                                let near = abs(w.Position.x - b.Position.x) + abs(w.Position.z - b.Position.z) <= 3.0
                                if b carries #Grass and near {
                                    unmark b #Grass
                                    mark b #Dug
                                    attach $Turns to b { count: 1 }
                                    emit @Dug { bed: b, who: u.who }
                                    emit @Counted { bed: b }
                                } else if near {
                                    emit *fx.Words.Shared.@Refused { who: u.who, what: b, why: "already dug" }
                                } else {
                                    emit *fx.Words.Shared.@Refused { who: u.who, what: b, why: "too far" }
                                }
                            }
                        }
                    }
                }
            }
            """);
        // A LOOK bundle (it needs Vein.Graphics): it runs in a game, never in the runner.
        Write("kits/garden/Looks/Looks.vein", """
            bundle Looks by garden {
                need "garden.Beds"
                need "Vein.Graphics"
                shard Show {
                    each tick { target $Bed as b { if not (b carries $Model) { attach $Model to b { source: "bed.tscn" } } } }
                }
            }
            """);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Write(string name, string source)
    {
        string path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, source);
    }

    private VeinRules Rules() => new(new[] { Path.Combine(_dir, "kits") }, lanes: 2);

    private const string Dig = """
        { "kits": ["garden"],
          "things": [ { "id": "bed_1", "role": "Bed", "fields": { "kind": "tulip" }, "at": [1, 0, 2] },
                      { "id": "hero", "shapes": { "Position": { "x": 1, "y": 0, "z": 3 } }, "marks": ["Player"] } ],
          "asks": [ { "event": "Used", "fields": { "who": "hero", "what": "bed_1" } } ] }
        """;

    private static JsonNode Json(RulesAnswer a) => JsonNode.Parse(a.Body)!;

    [Fact]
    public void A_kit_is_its_rule_bundles_and_its_look_bundles_are_listed_apart()
    {
        var rules = Rules();
        Assert.Equal(new[] { "core", "garden" }, rules.Kits.Keys);
        Assert.Equal(new[] { "garden.Beds" }, rules.Kits["garden"]);
        Assert.Equal(new[] { "garden.Looks" }, rules.Looks["garden"]);
    }

    [Fact]
    public void An_ask_answers_what_changed_in_the_games_own_ids_and_the_events_sent()
    {
        var answer = Rules().Ask(Dig, also: new[] { "core" });

        Assert.True(answer.Status == 200, answer.Body);
        var json = Json(answer);
        var changes = json["changes"]!.AsArray().Select(c => c!.ToJsonString()).ToList();
        Assert.Contains("""{"op":"mark","id":"bed_1","mark":"Dug"}""", changes);
        Assert.Contains("""{"op":"unmark","id":"bed_1","mark":"Grass"}""", changes);
        // Only the kits' shared events: the private @Counted is bookkeeping, like $Turns.
        var dug = Assert.Single(json["events"]!.AsArray())!;
        Assert.Equal("Dug", (string?)dug["event"]);
        Assert.Equal("bed_1", (string?)dug["fields"]!["bed"]);
        Assert.Equal("hero", (string?)dug["fields"]!["who"]);
        // The look bundle never ran (no $Model), and the kit's private $Turns is not among the changes.
        Assert.DoesNotContain("Model", json["changes"]!.ToJsonString());
        Assert.DoesNotContain("Turns", json["changes"]!.ToJsonString());
        // What a service meters.
        Assert.Equal("garden", answer.Kits);
        Assert.Equal(2, answer.Things);
    }

    // A bed already dug, sent back as a kept answer gives it: raw shapes, #Dug and no #Grass.
    private const string DigAgain = """
        { "kits": ["garden"],
          "things": [ { "id": "bed_1", "shapes": { "Bed": { "kind": "tulip" }, "Position": { "x": 1, "y": 0, "z": 2 } }, "marks": ["Dug"] },
                      { "id": "hero", "shapes": { "Position": { "x": 1, "y": 0, "z": 3 } }, "marks": ["Player"] } ],
          "asks": [ { "event": "Used", "fields": { "who": "hero", "what": "bed_1" } } ] }
        """;

    [Fact]
    public void What_cannot_happen_comes_back_refused_with_why()
    {
        var answer = Rules().Ask(DigAgain, also: new[] { "core" });

        Assert.True(answer.Status == 200, answer.Body);
        var no = Assert.Single(Json(answer)["refused"]!.AsArray())!;
        Assert.Equal("already dug", (string?)no["fields"]!["why"]);
        Assert.Equal("hero", (string?)no["fields"]!["who"]);
    }

    // `full`: every thing as it now stands, a kit's private shapes and its changed boot identities included, so a game
    // with no rules of its own keeps the world and sends it back. Time carries on, and the private shape goes back in.
    [Fact]
    public void A_world_kept_with_full_and_sent_back_carries_on()
    {
        var rules = Rules();
        var first = Json(rules.Ask(Dig.Replace("\"kits\": [\"garden\"],", "\"kits\": [\"garden\"], \"full\": true, \"ticks\": 3,"), also: new[] { "core" }));
        var things = first["things"]!.AsArray();
        var bed = things.First(t => (string?)t!["id"] == "bed_1")!;
        Assert.Equal(1, (int)bed["shapes"]!["Turns"]!["count"]!);                       // private, yet kept
        var clock = things.First(t => ((string?)t!["id"])!.StartsWith("kit:"))!;
        int h1 = (int)clock["shapes"]!["Hour"]!["h"]!;

        var again = new JsonObject
        {
            ["kits"] = new JsonArray("garden"), ["full"] = true, ["ticks"] = 2, ["things"] = things.DeepClone(),
        };
        var second = rules.Ask(again.ToJsonString(), also: new[] { "core" });
        Assert.True(second.Status == 200, second.Body);
        var later = Json(second)["things"]!.AsArray();
        Assert.Equal(h1 + 2, (int)later.First(t => (string?)t!["id"] == (string?)clock["id"])!["shapes"]!["Hour"]!["h"]!);
        Assert.Contains("\"Dug\"", later.First(t => (string?)t!["id"] == "bed_1")!["marks"]!.ToJsonString());
    }

    [Fact]
    public void A_request_the_rules_cannot_run_is_400_with_what_exists()
    {
        var rules = Rules();
        var unknown = rules.Ask("""{ "kits": ["orchard"] }""", also: new[] { "core" });
        Assert.Equal(400, unknown.Status);
        Assert.Contains("orchard", (string?)Json(unknown)["error"]);
        Assert.Contains("garden", Json(unknown)["detail"]!.ToJsonString());

        Assert.Equal(400, rules.Ask("not json").Status);
        var big = rules.Ask(Dig, also: new[] { "core" }, limits: new RulesLimits(MaxThings: 1));
        Assert.Equal(400, big.Status);
        Assert.Contains("at most 1 things", (string?)Json(big)["error"]);
    }

    // A STDLIB shape in scope that no rule uses is not in the running world: a stdlib bundle's declarations are
    // inlined into a program only where its code references them. So a host has nowhere to put it, and says so,
    // not that a field "could not be set". A kit's own shape is always there, used or not.
    [Fact]
    public void A_stdlib_shape_no_rule_uses_is_refused_with_why()
    {
        var rules = Rules();
        var paint = rules.Ask("""{ "kits": ["garden"], "things": [ { "id": "p", "shapes": { "Paint": { "hue": 3 } } } ] }""", also: new[] { "core" });
        Assert.True(paint.Status == 200, paint.Body);

        var scale = rules.Ask("""{ "kits": ["garden"], "things": [ { "id": "p", "shapes": { "Scale": { "x": 2 } } } ] }""", also: new[] { "core" });
        Assert.Equal(400, scale.Status);
        Assert.Contains("no rule of these kits uses 'Scale'", (string?)Json(scale)["error"]);
    }

    [Fact]
    public void A_rule_bundle_that_needs_a_look_bundle_is_refused_loudly()
    {
        Write("bad/broken/Draw/Draw.vein", "bundle Draw by broken {\n    need \"Vein.Graphics\"\n}\n");
        Write("bad/broken/Count/Count.vein", "bundle Count by broken {\n    need \"broken.Draw\"\n    shape $N { n: int = 0 }\n}\n");
        var rules = new VeinRules(new[] { Path.Combine(_dir, "bad") });

        var answer = rules.Ask("""{ "kits": ["broken"] }""");
        Assert.Equal(500, answer.Status);
        Assert.Contains("needs look bundle broken.Draw", (string?)Json(answer)["error"]);
    }

    [Fact]
    public void Describe_lists_each_kits_roles_events_and_looks()
    {
        var answer = Rules().Describe(new[] { "core" });
        Assert.True(answer.Status == 200, answer.Body);
        var garden = Json(answer)["kits"]!.AsArray().First(k => (string?)k!["name"] == "garden")!;
        Assert.Equal("Bed", (string?)garden["roles"]![0]!["name"]);
        Assert.Contains(garden["events"]!.AsArray(), e => (string?)e!["name"] == "Dug");
        Assert.Equal("garden.Looks", (string?)garden["looks"]![0]);
    }

    [Fact]
    public void Describe_one_kit_lists_that_kit_alone_and_names_the_kits_for_an_unknown_one()
    {
        var rules = Rules();
        var answer = rules.Describe(new[] { "core" }, "garden");
        Assert.True(answer.Status == 200, answer.Body);
        var kits = Json(answer)["kits"]!.AsArray();
        Assert.Equal("garden", (string?)Assert.Single(kits)!["name"]);

        var unknown = rules.Describe(new[] { "core" }, "orchard");
        Assert.Equal(400, unknown.Status);
        Assert.Contains("orchard", (string?)Json(unknown)["error"]);
        Assert.Contains(Json(unknown)["detail"]!["kits"]!.AsArray(), k => (string?)k == "garden");
    }

    // ---- stdlib Vein.Rules: a VeinScript program asks, the host answers in the same request ----------------------

    private const string Desk = """
        bundle Desk by me {
            need "Vein.Web"
            need "Vein.Rest"
            need "Vein.Rules"
            shard Serve {
                hear @Request as r {
                    if r.path == "/ask" { emit @AskRules { request: r.body, also: "core" } }
                    if r.path == "/kits" { emit @ListKits { also: "core" } }
                    if r.path == "/key" {
                        let key = *Vein.Rest.Headers.header(r.headers, "x-vein-key")
                        emit @Response { status: 200, body: key, headers: "Content-Type: application/json\nX-Test: yes" }
                    }
                }
                hear @RulesAnswered as a { emit @Response { status: 200, body: a.body, headers: "X-Vein-Ms: " + a.ms } }
                hear @RulesFailed as f { emit @Response { status: f.status, body: f.body } }
                hear @KitsListed as k { emit @Response { status: 200, body: k.body } }
            }
        }
        """;

    private static IrModule DeskModule()
    {
        var compiled = new VeinCompilerService().Compile(new CompileRequest("desk.vein", Desk));
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        return compiled.Modules[0];
    }

    private Interp.RenderResult Serve(IrModule module, VeinRules? rules, string path, string body = "", string headers = "")
    {
        var interp = Interp.Serving(_dir);
        if (rules is not null) interp.HostRequest = (name, payload) => VeinRules.Answer(interp, () => rules, name, payload);
        return interp.Render(module, path, new Dictionary<string, object?> { ["method"] = "POST", ["body"] = body, ["headers"] = headers });
    }

    [Fact]
    public void A_served_program_asks_the_kits_and_answers_with_their_json()
    {
        var module = DeskModule();
        var rules = Rules();

        var answered = Serve(module, rules, "/ask", Dig);
        Assert.True(answered.Status == 200, answered.Body);
        Assert.Contains("\"mark\":\"Dug\"", answered.Body);
        Assert.StartsWith("X-Vein-Ms: ", answered.Headers);

        var failed = Serve(module, rules, "/ask", """{ "kits": ["orchard"] }""");
        Assert.Equal(400, failed.Status);
        Assert.Contains("orchard", failed.Body);

        var kits = Serve(module, rules, "/kits");
        Assert.Contains("\"name\":\"garden\"", kits.Body);
    }

    [Fact]
    public void With_no_host_to_run_kits_an_ask_fails_at_once_with_503()
    {
        var answered = Serve(DeskModule(), rules: null, "/ask", Dig);
        Assert.Equal(503, answered.Status);
        Assert.Contains("no host runs kits here", answered.Body);
    }

    // `veinc serve` runs requests at once, each its own Interp. Two appending a line to one file collided — the second
    // open failed and its line was lost (VeinWagon's usage log: 5 lines for 8 asks). Every line lands now.
    [Fact]
    public void Requests_at_once_append_every_line_to_one_file()
    {
        var compiled = new VeinCompilerService().Compile(new CompileRequest("log.vein", """
            bundle Log by me {
                need "Vein.Web"
                need "Vein.Files"
                shard Note {
                    hear @Request as r {
                        emit @WriteFile { path: "log.txt", text: "one line\n", append: true }
                        emit @Response { status: 200, body: "ok" }
                    }
                }
            }
            """));
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        Parallel.For(0, 32, new ParallelOptions { MaxDegreeOfParallelism = 8 },
            _ => Assert.Equal("ok", Interp.Serving(_dir).Render(compiled.Modules[0], "/").Body));
        Assert.Equal(32, File.ReadAllLines(Path.Combine(_dir, "log.txt")).Length);
    }

    [Fact]
    public void A_request_carries_its_headers_and_a_response_its_own()
    {
        var answered = Serve(DeskModule(), rules: null, "/key", headers: "Host: localhost\nX-Vein-Key: dev-1\nAccept: */*");
        Assert.Equal("dev-1", answered.Body);
        Assert.Equal("Content-Type: application/json\nX-Test: yes", answered.Headers);
    }
}
