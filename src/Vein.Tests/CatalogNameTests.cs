using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Vein.Compiler.Service;
using Xunit;

namespace Vein.Tests;

// What a catalogue of kits found, each a silence that cost a debugging session (VeinGenesis NOTES N7, N8):
// VS0422 — a bare `hear @E` of a shared event in a bundle it does not `need` listens for nothing;
// VS0423 — an event field named `source` or `origin` is taken by hosts for the envelope and dropped;
// (Two kits declaring one event name is the catalogue's rule, not the language's: events are owned, and two authors'
// `@Dispatch` are fine — VeinGenesis tests/names.sh checks its own kits.)
public class CatalogNameTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-catnames-" + Guid.NewGuid().ToString("N"));

    public CatalogNameTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        // Only ever the temp directory this test just created.
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Write(string rel, string text)
    {
        string path = Path.Combine(_dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private const string Blows = """
        bundle Blows by you {
            publicator Hits {
                shared("A blow.")
                event @Blow { amount: int }
            }
            shard Swing { run once { emit @Blow { amount: 3 } } }
        }
        """;

    private IReadOnlyList<Diagnostic> Check(string rel, string source)
    {
        Write(".veinproj", """{ "Bundles": ["lib"] }""");
        Write("lib/Blows/Blows.vein", Blows);
        string path = Write(rel, source);
        return new VeinCompilerService().Compile(new CompileRequest(Path.GetFileName(path), source, ProjectDir: _dir, SourcePath: path)).Diagnostics;
    }

    [Fact]
    public void A_hear_of_a_shared_event_from_a_bundle_not_needed_says_which_need_to_add()
    {
        var diags = Check("lib/Victim/Victim.vein", """
            bundle Victim by you {
                need "Vein.Console"
                shard Ouch { hear @Blow as b { do print("ouch " + b.amount) } }
            }
            """);
        var d = Assert.Single(diags, d => d.Code == "VS0422");
        Assert.Contains("need \"you.Blows\"", d.Message);
    }

    [Fact]
    public void The_same_hear_with_the_need_is_quiet_and_so_is_a_runtime_event()
    {
        var diags = Check("lib/Victim/Victim.vein", """
            bundle Victim by you {
                need "Vein.Console"
                need "you.Blows"
                shard Ouch { hear @Blow as b { do print("ouch " + b.amount) } }
                shard Tick { hear @Ticked as t { } }
            }
            """);
        Assert.DoesNotContain(diags, d => d.Code == "VS0422");
    }

    [Fact]
    public void An_event_field_named_source_or_origin_is_said_where_it_is_declared()
    {
        var r = new VeinCompilerService().Compile(new CompileRequest("t.vein", """
            bundle Loot by you {
                event @Found { who: Entity, source: Entity, qty: int = 1 }
                event @Moved { origin: Entity }
                event @PlaySound { source: string }
                event @Fine { who: Entity, what: Entity }
            }
            """));
        var hits = r.Diagnostics.Where(d => d.Code == "VS0423").Select(d => d.Message).ToList();
        Assert.Equal(2, hits.Count);
        Assert.Contains(hits, m => m.Contains("@Found.source"));
        Assert.Contains(hits, m => m.Contains("@Moved.origin"));
    }
}
