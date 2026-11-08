using Vein.Hosting;
using Xunit;

namespace Vein.Tests;

// THE CATALOG (VeinGame.Catalog.cs): every shape and event a program can see, with field types, without running
// it — what a host speaking for the rules from outside them needs (VeinWagon's rules API) to tell an Entity field
// from an int. And Attach: a shape at its defaults, for a host that brings a shape with nothing to set.
public class CatalogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-catalog-" + Guid.NewGuid().ToString("N"));

    public CatalogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Write(string name, string source)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, source);
        return path;
    }

    private const string Farm = """
        bundle Farm by me {
            need "Vein.Transform"
            shape $Hand { speed: float = 2.0, job: Entity = 0 }
            shape $Tag { }
            mark #Tilled
            event @Used { who: Entity, what: Entity, times: int = 1 }
            shard Work { hear @Used as u { mark u.what #Tilled } }
        }
        """;

    [Fact]
    public void ShapesOf_lists_the_programs_and_the_needed_shapes_with_field_types()
    {
        var shapes = VeinGame.ShapesOf(Write("farm.vein", Farm));

        var hand = shapes.Single(s => s.Name == "Hand");
        Assert.Null(hand.Owner);
        Assert.Equal(new[] { "speed", "job" }, hand.Fields.Select(f => f.Name));
        Assert.Equal("Entity", hand.Field("job")!.Type);
        Assert.Equal("2", hand.Field("speed")!.Default);   // as the compiler renders it

        // A needed bundle's shared shape, by the name it links under.
        var position = shapes.Single(s => s.Name == "Position");
        Assert.Equal("Vein.Transform.Spatial", position.Owner);
        Assert.Equal("float", position.Field("x")!.Type);
    }

    [Fact]
    public void EventsOf_tells_an_entity_field_from_an_int()
    {
        var used = VeinGame.EventsOf(Write("farm.vein", Farm)).Single(e => e.Name == "Used");

        Assert.Equal("Entity", used.Field("who")!.Type);
        Assert.Equal("int", used.Field("times")!.Type);
        Assert.Equal("1", used.Field("times")!.Default);
    }

    [Fact]
    public void RunningShapes_include_a_needed_bundles_private_shape()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "lib", "Pens"));
        File.WriteAllText(Path.Combine(_dir, "lib", "Pens", "Pens.vein"), """
            bundle Pens by kit {
                publicator Api {
                    shared("An animal.")
                    shape $Animal { name: string = "hen" }
                }
                shape $Pen { x: float = 0.0, keeper: Entity = 0 }
                shard Keep { each tick { target $Animal as a { if not (a carries $Pen) { attach $Pen to a { } } } } }
            }
            """);
        File.WriteAllText(Path.Combine(_dir, ".veinproj"), """{ "Bundles": ["lib"] }""");
        string main = Write("main.vein", "bundle Main by me {\n    need \"kit.Pens\"\n}\n");

        // Private to Pens: not in the program's scope, but the running program attaches it all the same.
        Assert.DoesNotContain(VeinGame.ShapesOf(main), s => s.Name == "Pen");
        var game = VeinGame.Load(main, VeinRuntime.Interpreter);
        var pen = game.RunningShapes.Single(s => s.Name == "Pen");
        Assert.Equal("float", pen.Field("x")!.Type);
        Assert.Equal("Entity", pen.Field("keeper")!.Type);
        Assert.Contains(game.RunningShapes, s => s.Name == "Animal");
    }

    [Fact]
    public void Attach_puts_a_shape_on_at_its_defaults()
    {
        var game = VeinGame.Load(Write("farm.vein", Farm), VeinRuntime.Interpreter);
        long id = game.Spawn();

        Assert.True(game.Attach(id, "Hand"));
        Assert.True(game.Attach(id, "Tag"));
        Assert.False(game.Attach(id, "Nothing"));
        var e = game.EntityOf(id)!;
        Assert.Equal(2.0, e.Number("Hand", "speed"));
        Assert.True(e.Has("Tag"));
    }
}
