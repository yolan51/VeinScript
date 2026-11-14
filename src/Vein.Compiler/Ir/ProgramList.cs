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
public static class ProgramList
{
    public readonly record struct Entry(string? Path, IReadOnlyList<string>? Args, string? Error, string? Scene = null);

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
            return new(file, args, null);
        }
        catch (JsonException ex) { return new(null, null, "programs.json is not valid JSON: " + ex.Message); }
    }
}
