using Vein.Compiler.Ir;
using Xunit;

namespace Vein.Tests;

// programs.json (stdlib Vein.Programs): an operator's entry may say where a service runs and with what — its folder,
// variables, a variable read from a file (a key never written into the list), and a log — as a node's keeper does
// (VeinChain host/node.vein).
public class ProgramListTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vein-programs-" + Guid.NewGuid().ToString("N"));

    public ProgramListTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        // Only ever the temp directory this test just created.
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string List(string json)
    {
        string path = Path.Combine(_dir, "programs.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static string J(string s) => s.Replace("\\", "/");

    [Fact]
    public void An_entry_gives_its_folder_variables_key_files_and_log()
    {
        string exe = Environment.ProcessPath!;
        string list = List($$"""
            { "door": { "path": "{{J(exe)}}", "args": ["serve"], "cwd": "{{J(_dir)}}",
                        "env": { "DOOR_NODE": "http://localhost:8546" }, "envFiles": { "DOOR_FAUCET_KEYS": "{{J(_dir)}}/faucet.key" },
                        "log": "{{J(_dir)}}/door.log" } }
            """);
        var found = ProgramList.Find("door", list);
        Assert.Null(found.Error);
        Assert.Equal(J(_dir), found.Cwd);
        Assert.Equal("http://localhost:8546", found.Env!["DOOR_NODE"]);
        Assert.Equal(J(_dir) + "/faucet.key", found.EnvFiles!["DOOR_FAUCET_KEYS"]);
        Assert.Equal(J(_dir) + "/door.log", found.Log);
    }

    [Fact]
    public void A_folder_that_is_not_there_is_refused()
    {
        string list = List($$"""{ "door": { "path": "{{J(Environment.ProcessPath!)}}", "cwd": "{{J(_dir)}}/nowhere" } }""");
        Assert.Contains("is not a folder", ProgramList.Find("door", list).Error);
    }

    [Fact]
    public void Variables_must_be_text()
    {
        string list = List($$"""{ "door": { "path": "{{J(Environment.ProcessPath!)}}", "env": { "PORT": 5094 } } }""");
        Assert.Contains("holds something other than text", ProgramList.Find("door", list).Error);
    }

    [Fact]
    public void An_entry_with_none_of_them_is_as_before()
    {
        string list = List($$"""{ "game": { "path": "{{J(Environment.ProcessPath!)}}", "args": ["--path", "x"] } }""");
        var found = ProgramList.Find("game", list);
        Assert.Null(found.Error);
        Assert.Null(found.Cwd);
        Assert.Null(found.Env);
        Assert.Null(found.Log);
    }
}
