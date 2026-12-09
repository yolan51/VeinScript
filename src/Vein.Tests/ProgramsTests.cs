using System.Text.Json;
using Vein.Hosting;
using Xunit;

namespace Vein.Tests;

// stdlib Vein.Programs: a program starts another program — The Horizon's gates open the game behind them — but only
// one the player LISTED in programs.json, by name. A name is never a path, and nothing outside the list runs.
[Collection(ConsoleRuntime.Name)]
public class ProgramsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-programs-" + Guid.NewGuid().ToString("N"));

    public ProgramsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* a temp folder left behind is harmless */ }
    }

    private const string Gates = """
        bundle Gates by me {
            need "Vein.Programs"
            need "Vein.Console"
            event @Go { name: string, arg: string = "" }
            event @Halt { name: string }
            shard S {
                hear @Go as g { emit *Vein.Programs.Events.@StartProgram { name: g.name, arg: g.arg, tag: "gate" } }
                hear @Halt as h { emit *Vein.Programs.Events.@StopProgram { name: h.name, tag: "gate" } }
                hear *Vein.Programs.Events.@ProgramStarted as s { emit *Vein.Console.Io.@Print { text: "started " + s.name + " " + s.tag } }
                hear *Vein.Programs.Events.@ProgramEnded as e { emit *Vein.Console.Io.@Print { text: "ended " + e.name + " \(e.code)" } }
                hear *Vein.Programs.Events.@ProgramRefused as r { emit *Vein.Console.Io.@Print { text: "refused " + r.name + ": " + r.reason } }
            }
        }
        """;

    /// A program that exits with the code it is given: `exiter`, in programs.json beside the rules.
    private void ListExiter()
    {
        bool windows = OperatingSystem.IsWindows();
        var entry = new Dictionary<string, object>
        {
            ["path"] = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh",
            ["args"] = windows ? new[] { "/c", "exit", "{arg}" } : new[] { "-c", "exit \"$0\"", "{arg}" },
        };
        File.WriteAllText(Path.Combine(_dir, "programs.json"), JsonSerializer.Serialize(new Dictionary<string, object> { ["exiter"] = entry }));
    }

    private (VeinGame Game, List<string> Printed) Load()
    {
        string path = Path.Combine(_dir, "gates.vein");
        File.WriteAllText(path, Gates);
        var game = VeinGame.Load(path);
        Assert.True(game.Running, string.Join("\n", game.Diagnostics));
        var printed = new List<string>();
        game.Printed += (line, _) => printed.Add(line);
        return (game, printed);
    }

    [Fact]
    public void A_listed_program_starts_and_its_exit_code_comes_back_between_frames()
    {
        ListExiter();
        var (game, printed) = Load();
        Assert.True(game.Emit("Go", new Dictionary<string, object?> { ["name"] = "exiter", ["arg"] = "7" }));
        Assert.Contains("started exiter gate", printed);

        // The end is posted from the waiting thread and heard on the host's own, when it steps.
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!printed.Any(p => p.StartsWith("ended")) && DateTime.UtcNow < until) { game.Step(1.0 / 60); Thread.Sleep(10); }
        Assert.Contains("ended exiter 7", printed);
    }

    [Fact]
    public void A_name_the_list_does_not_have_is_refused_and_a_path_is_only_a_name()
    {
        ListExiter();
        var (game, printed) = Load();
        game.Emit("Go", new Dictionary<string, object?> { ["name"] = "notepad" });
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        game.Emit("Go", new Dictionary<string, object?> { ["name"] = cmd });
        Assert.Contains("refused notepad: programs.json lists no program called notepad", printed);
        Assert.Contains($"refused {cmd}: programs.json lists no program called {cmd}", printed);
        Assert.DoesNotContain(printed, p => p.StartsWith("started"));
    }

    private void ListScene() =>
        File.WriteAllText(Path.Combine(_dir, "programs.json"), """{ "farm": { "scene": "res://worlds/farm/main.tscn" } }""");

    [Fact]
    public void A_scene_with_no_game_window_to_open_it_is_refused()
    {
        ListScene();
        var (game, printed) = Load();
        game.Emit("Go", new Dictionary<string, object?> { ["name"] = "farm" });
        Assert.Contains("refused farm: a scene needs a game window to open in", printed);
    }

    [Fact]
    public void A_scene_goes_to_the_host_which_says_later_when_it_ended()
    {
        ListScene();
        var (game, printed) = Load();
        var asked = new List<string>();
        game.HostRequest = (name, request) => { asked.Add($"{name} {request["name"]} {request["scene"]} {request["tag"]}"); return true; };

        game.Emit("Go", new Dictionary<string, object?> { ["name"] = "farm" });
        Assert.Equal(new[] { "OpenScene farm res://worlds/farm/main.tscn gate" }, asked);
        Assert.Contains("started farm gate", printed);

        // The world closed: the window's host says so, as it answers a file dialog.
        Assert.True(game.Emit("ProgramEnded", new Dictionary<string, object?> { ["name"] = "farm", ["code"] = 0L, ["tag"] = "gate" }));
        Assert.Contains("ended farm 0", printed);
    }

    [Fact]
    public void A_program_it_started_stops_with_what_that_one_started_and_its_end_comes_back()
    {
        // `sleeper` is a shell that starts a long wait of its own: a keeper and its service, in small.
        bool windows = OperatingSystem.IsWindows();
        var entry = new Dictionary<string, object>
        {
            ["path"] = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh",
            ["args"] = windows ? new[] { "/c", "ping -n 120 127.0.0.1 >nul" } : new[] { "-c", "sleep 120" },
        };
        File.WriteAllText(Path.Combine(_dir, "programs.json"), JsonSerializer.Serialize(new Dictionary<string, object> { ["sleeper"] = entry }));
        var (game, printed) = Load();
        game.Emit("Go", new Dictionary<string, object?> { ["name"] = "sleeper" });
        Assert.Contains("started sleeper gate", printed);
        var began = DateTime.UtcNow;

        game.Emit("Halt", new Dictionary<string, object?> { ["name"] = "sleeper" });
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!printed.Any(p => p.StartsWith("ended")) && DateTime.UtcNow < until) { game.Step(1.0 / 60); Thread.Sleep(10); }
        Assert.Contains(printed, p => p.StartsWith("ended sleeper "));
        Assert.True(DateTime.UtcNow - began < TimeSpan.FromSeconds(15), "it waited for the program instead of stopping it");

        // Ended, it is no longer this program's to stop; nor is a name it never started.
        game.Emit("Halt", new Dictionary<string, object?> { ["name"] = "sleeper" });
        game.Emit("Halt", new Dictionary<string, object?> { ["name"] = "explorer" });
        Assert.Contains("refused sleeper: no program called sleeper was started by this one, or it has ended", printed);
        Assert.Contains("refused explorer: no program called explorer was started by this one, or it has ended", printed);
    }

    [Fact]
    public void With_no_list_nothing_starts()
    {
        var (game, printed) = Load();
        game.Emit("Go", new Dictionary<string, object?> { ["name"] = "exiter" });
        Assert.Single(printed, p => p.StartsWith("refused exiter: no programs.json"));
    }
}
