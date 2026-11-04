using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Xunit;

namespace Vein.Tests;

// vein.marks (D20, the project's marks): the project gives marks to shards whose bundles it does not edit, and a
// listed shard carries the mark from the start — so `audience not #Banned` and `mute #M` reach it.
[Collection(ConsoleRuntime.Name)]
public class MarksFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-marksfile-" + Guid.NewGuid().ToString("N"));

    public MarksFileTests() => Directory.CreateDirectory(Path.Combine(_dir, "bundles"));

    public void Dispose()
    {
        // Only ever the temp directory this test just created.
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string P(string expr) => "emit *Vein.Console.Io.@Print { text: " + expr + " }";

    // Chat's Room hears `audience not #Banned`; Bots' Spammer and Friends' Alice each say one line.
    private string Program(string game = "")
    {
        File.WriteAllText(Path.Combine(_dir, "bundles", "Chat.vein"),
            "bundle Chat by me {\n  need \"Vein.Console\"\n" +
            "  publicator Talk { shared(\"d\") event @Say { who: string }\n  shared(\"d\") mark #Banned\n  shared(\"d\") mark #Gameplay }\n" +
            "  shard Room { hear @Say as s audience not #Banned { " + P("\"room \" + s.who") + " } }\n}");
        File.WriteAllText(Path.Combine(_dir, "bundles", "Bots.vein"),
            "bundle Bots by me {\n  need \"me.Chat\"\n" +
            "  shard Spammer { run once { emit @Say { who: \"bot\" } } }\n" +
            "  shard Echo { run once { emit @Say { who: \"echo\" } } }\n}");
        File.WriteAllText(Path.Combine(_dir, "bundles", "Friends.vein"),
            "bundle Friends by me {\n  need \"me.Chat\"\n  shard Alice { run once { emit @Say { who: \"alice\" } } }\n}");
        string path = Path.Combine(_dir, "game.vein");
        File.WriteAllText(path, "bundle Game by me {\n  need \"me.Chat\"\n  need \"me.Bots\"\n  need \"me.Friends\"\n" + game + "}");
        return path;
    }

    private static (string[] Output, DiagnosticBag Diag) Run(string path, int ticks = 0)
    {
        var diag = new DiagnosticBag();
        var linked = AppLinker.LinkNeeds(path, File.ReadAllText(path), diag);
        Assert.NotNull(linked);
        if (diag.HasErrors) return (Array.Empty<string>(), diag);
        var sw = new StringWriter();
        new Interp { Ticks = ticks }.Run(linked!.Module, new StringReader(""), sw);
        return (sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Order().ToArray(), diag);
    }

    private void Marks(string text) => File.WriteAllText(Path.Combine(_dir, "vein.marks"), text);

    [Fact]
    public void Without_the_file_the_room_hears_everyone()
    {
        Assert.Equal(new[] { "room alice", "room bot", "room echo" }, Run(Program()).Output);
    }

    [Fact]
    public void Vein_marks_bans_one_shard_of_a_bundle_the_project_does_not_edit()
    {
        var path = Program();
        Marks("#Banned\n    me.Bots.Spammer\n");
        Assert.Equal(new[] { "room alice", "room echo" }, Run(path).Output);
    }

    [Fact]
    public void A_bundles_star_marks_every_shard_of_it()
    {
        var path = Program();
        Marks("# the bots' whole bundle\n#Banned\n    me.Bots.*      # both of them\n");
        Assert.Equal(new[] { "room alice" }, Run(path).Output);
    }

    [Fact]
    public void Mute_reaches_a_shard_marked_by_the_file_and_VS0354_does_not_fire()
    {
        // The game talks every tick; the file puts Chat's Room in #Gameplay, which the game mutes once. A mute lands at
        // the next commit, so the room may hear the first frame — never the ones after it.
        var path = Program("  mark #Gameplay\n  shard Pause { run once { mute #Gameplay } }\n" +
                           "  shard Talk { each tick { emit @Say { who: \"game\" } } }\n");
        Marks("#Gameplay\n    me.Chat.Room\n");
        var (output, diag) = Run(path, ticks: 4);
        Assert.True(output.Count(l => l == "room game") <= 1, string.Join(", ", output));
        Assert.DoesNotContain(diag.Items, d => d.Code == "VS0354");

        File.Delete(Path.Combine(_dir, "vein.marks"));               // without the file, the room hears every frame
        Assert.True(Run(path, ticks: 4).Output.Count(l => l == "room game") >= 3);
    }

    [Fact]
    public void A_missing_shard_or_a_malformed_line_is_VS0419_once()
    {
        var path = Program();
        Marks("#Banned\n    me.Bots.Spamer\n    nonsense here\n");
        var diag = Run(path).Diag;
        var missing = Assert.Single(diag.Items, d => d.Code == "VS0419" && d.Message.Contains("Spamer"));
        Assert.Contains("Did you mean 'Spammer'", missing.Message);
        Assert.Single(diag.Items, d => d.Code == "VS0419" && d.Message.Contains("nonsense"));
    }

    [Fact]
    public void A_malformed_vein_order_line_is_reported_once_even_in_an_app()
    {
        var path = Program();
        File.WriteAllText(Path.Combine(_dir, "vein.order"), "@Say\n    oops\n");
        Assert.Single(Run(path).Diag.Items, d => d.Code == "VS0417");
    }
}
