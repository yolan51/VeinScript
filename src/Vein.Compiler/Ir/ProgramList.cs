using System.Text.Json;

namespace Vein.Compiler.Ir;

// The programs a VeinScript program may start (`@StartProgram`, stdlib Vein.Programs): a list the PLAYER keeps,
// programs.json, by name. The rules name an entry; only the list says what runs and with which arguments, so data
// from a network or a chain can pick among listed programs and never run anything else.
//
//     { "VeinFarm": { "path": "C:/Games/Godot.exe", "args": ["--path", "C:/Games/VeinFarm"] } }
//
// An entry may instead name a SCENE of the running game (`"scene": "res://worlds/veinfarm/game/main.tscn"`): a game
// window opens it in itself (The Horizon's gates) — a host's to do, so a run without one refuses it.
//
// A service an operator lists (a node's keeper, VeinChain host/node.vein) may also say where it runs and with what:
//     "cwd": "D:/vein/door"                       its working folder
//     "env": { "DOOR_NODE": "http://localhost:8546" }      environment variables
//     "envFiles": { "DOOR_FAUCET_KEYS": "D:/vein/keys/faucet.key" }   a variable read from a file when it starts, so a
//                                                 key is never written into the list itself
//     "log": "D:/vein/logs/door.log"              its output, appended to a file instead of the starter's console
public static class ProgramList
{
    public readonly record struct Entry(string? Path, IReadOnlyList<string>? Args, string? Error, string? Scene = null,
        string? Cwd = null, IReadOnlyDictionary<string, string>? Env = null, IReadOnlyDictionary<string, string>? EnvFiles = null, string? Log = null);

    /// The entry called `name` in the list at `listPath`, or why there is none.
    public static Entry Find(string name, string listPath)
    {
        if (name.Length == 0) return new(null, null, "no program named");
        if (!File.Exists(listPath)) return new(null, null, "no programs.json: list the programs this one may start (stdlib/Programs.vein)");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(listPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new(null, null, "programs.json is not an object of names");
            if (!doc.RootElement.TryGetProperty(name, out var entry) || entry.ValueKind != JsonValueKind.Object)
                return new(null, null, $"programs.json lists no program called {name}");
            if (entry.TryGetProperty("scene", out var scene))
                return scene.ValueKind == JsonValueKind.String && scene.GetString() is { Length: > 0 } s
                    ? new(null, null, null, s)
                    : new(null, null, $"{name}'s \"scene\" is not a scene's path");
            if (!entry.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String || path.GetString() is not { Length: > 0 } file)
                return new(null, null, $"{name} in programs.json has no \"path\" or \"scene\"");
            if (!File.Exists(file)) return new(null, null, $"{name}'s program is not there: {file}");
            var args = new List<string>();
            if (entry.TryGetProperty("args", out var list))
            {
                if (list.ValueKind != JsonValueKind.Array) return new(null, null, $"{name}'s \"args\" is not a list");
                foreach (var a in list.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.String) return new(null, null, $"{name}'s \"args\" holds something other than text");
                    args.Add(a.GetString()!);
                }
            }
            string? Text(string key) => entry.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            Dictionary<string, string>? Map(string key, out string? why)
            {
                why = null;
                if (!entry.TryGetProperty(key, out var m)) return null;
                if (m.ValueKind != JsonValueKind.Object) { why = $"{name}'s \"{key}\" is not an object of names"; return null; }
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var p in m.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.String) { why = $"{name}'s \"{key}\" holds something other than text"; return null; }
                    map[p.Name] = p.Value.GetString()!;
                }
                return map;
            }
            var env = Map("env", out string? envWhy);
            if (envWhy is not null) return new(null, null, envWhy);
            var envFiles = Map("envFiles", out string? filesWhy);
            if (filesWhy is not null) return new(null, null, filesWhy);
            string? cwd = Text("cwd");
            if (cwd is not null && !Directory.Exists(cwd)) return new(null, null, $"{name}'s \"cwd\" is not a folder: {cwd}");
            return new(file, args, null, null, cwd, env, envFiles, Text("log"));
        }
        catch (JsonException ex) { return new(null, null, "programs.json is not valid JSON: " + ex.Message); }
    }
}
