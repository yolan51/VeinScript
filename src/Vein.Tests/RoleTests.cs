using Vein.Hosting;
using Xunit;

namespace Vein.Tests;

// ROLES (VeinGame.Roles.cs): what a no-code host places. `RolesOf` lists a program's identity builders without
// running it, as an inspector shows them before Play; `Bring` makes one exactly as `bring` would — the shapes at
// their defaults, the host's values, a variant's fixed ones, the marks — on both runtimes.
public class RoleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-roles-" + Guid.NewGuid().ToString("N"));

    public RoleTests() => Directory.CreateDirectory(_dir);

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

    public static IEnumerable<object[]> Runtimes => new[] { new object[] { VeinRuntime.Interpreter }, new object[] { VeinRuntime.Compiled } };

    private const string Farm = """
        bundle Farm by me {
            need "Vein.Transform"
            shape $Crop { kind: string = "wheat", growth: float = 0.0, needs: float = 12.0 }
            mark #Crop
            mark #Planted
            builder Wheat { $Crop *Vein.Transform.Spatial.$Position   mark #Crop #Planted }
            builder Corn from Wheat { kind = "corn" }
            builder Note { text: string   line = text }
            shard Grow { each tick { target $Crop #Planted as c { c.Crop.growth += 1.0 } } }
            shard Look { each tick { target $Position #Crop as p { p.Position.z += 0.0 } } }
        }
        """;

    [Fact]
    public void RolesOf_lists_identity_builders_with_their_fields_and_marks()
    {
        var roles = VeinGame.RolesOf(Write("farm.vein", Farm));

        // Note makes a @Print line, not an identity: it is no role.
        Assert.Equal(new[] { "Corn", "Wheat" }, roles.Select(r => r.Name).OrderBy(n => n));
        var wheat = roles.Single(r => r.Name == "Wheat");
        Assert.Equal(new[] { "kind", "growth", "needs", "x", "y", "z" }, wheat.Fields.Select(f => f.Name));
        Assert.Equal(new[] { "Crop", "Position" }, wheat.Shapes);
        Assert.Equal("\"wheat\"", wheat.Fields[0].Default);
        Assert.Equal(new[] { "Crop", "Planted" }, wheat.Marks);

        // A variant: its fixed parameter is not asked for again.
        var corn = roles.Single(r => r.Name == "Corn");
        Assert.DoesNotContain(corn.Fields, f => f.Name == "kind");
        Assert.Equal("\"corn\"", corn.Fixed["kind"]);
    }

    [Theory]
    [MemberData(nameof(Runtimes))]
    public void Bring_makes_the_identity_a_bring_would(VeinRuntime mode)
    {
        var game = VeinGame.Open(Write("farm.vein", Farm), mode);
        Assert.True(game.Start(), string.Join("\n", game.Diagnostics));

        long wheat = game.Bring("Wheat", new Dictionary<string, object?> { ["x"] = 3.0, ["needs"] = 20.0 });
        long corn = game.Bring("Corn");
        Assert.True(wheat > 0 && corn > 0);
        Assert.Equal(-1, game.Bring("Nothing"));

        var w = game.Entities.Single(e => e.Id == wheat);
        Assert.Equal(3.0, w.Number("Position", "x"));
        Assert.Equal(20.0, w.Number("Crop", "needs"));
        Assert.Equal("wheat", w.Text("Crop", "kind"));           // the default, not written
        Assert.True(w.Carries("Crop") && w.Carries("Planted"));
        Assert.Equal("corn", game.Entities.Single(e => e.Id == corn).Text("Crop", "kind"));

        // The kit's rules take it from there: it grows.
        game.Step(1.0 / 60);
        game.Step(1.0 / 60);
        Assert.True(game.Entities.Single(e => e.Id == wheat).Number("Crop", "growth") >= 1.0);
    }
}
