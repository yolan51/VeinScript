using System.Text.Json;
using Vein.Compiler.Project;

namespace Vein.Compiler.Tooling;

/// The names VeinResolver's client cache already holds (`%LOCALAPPDATA%\VeinResolver\names.json`, written by VeinAtlas
/// beside its `cache.db` each time it keeps an answer), so completion can offer what exists elsewhere without waiting on
/// any server or reading SQLite. No file: nothing is offered, and nothing is asked for.
///
/// Read once per change of the file (path and write time), like `DiscoveryPolicy`: completion asks on every keystroke.
public static class AtlasNames
{
    public sealed record Name(string Id, string QualifiedName, string Kind, string Bare, string Bundle, string Purpose);

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VeinResolver", "names.json");

    private static readonly object Gate = new();
    private static (string Path, DateTime Stamp, IReadOnlyList<Name> Names)? _cached;

    /// Where completion reads from. Tests point it elsewhere; null: `DefaultPath`.
    public static string? PathOverride { get; set; }

    public static IReadOnlyList<Name> Load(string? path = null)
    {
        path ??= PathOverride ?? DefaultPath;
        DateTime stamp;
        try { if (!File.Exists(path)) return Array.Empty<Name>(); stamp = File.GetLastWriteTimeUtc(path); }
        catch (IOException) { return Array.Empty<Name>(); }
        lock (Gate)
        {
            if (_cached is { } c && c.Path == path && c.Stamp == stamp) return c.Names;
            IReadOnlyList<Name> names;
            try { names = Parse(File.ReadAllText(path)); }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { names = Array.Empty<Name>(); }
            _cached = (path, stamp, names);
            return names;
        }
    }

    public static IReadOnlyList<Name> Parse(string json)
    {
        var root = JsonDocument.Parse(json).RootElement;
        var arr = root.ValueKind == JsonValueKind.Array ? root : root.TryGetProperty("names", out var n) ? n : default;
        if (arr.ValueKind != JsonValueKind.Array) return Array.Empty<Name>();
        string S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        return arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => new Name(S(e, "id"), S(e, "qualifiedName"), S(e, "kind"), S(e, "name"), S(e, "bundle"), S(e, "purpose")))
            .Where(x => x.QualifiedName.Length > 0 && x.Bare.Length > 0)
            .ToList();
    }

    /// Names of `kind` starting with `prefix` (at least 2 characters: one letter matches too much to be news), that are
    /// not in `known` (what the project already offers), and that `vein.discovery` lets be listed. At most `limit`.
    public static IReadOnlyList<Name> Match(IReadOnlyList<Name> names, string kind, string prefix, ISet<string> known, DiscoveryPolicy policy, int limit = 5)
    {
        if (prefix.Length < 2) return Array.Empty<Name>();
        return names
            .Where(n => n.Kind == kind && n.Bare.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !known.Contains(n.Bare))
            .Where(n => Discoverable(n, policy))
            .DistinctBy(n => n.QualifiedName)
            .Take(limit)
            .ToList();
    }

    /// `*author.Bundle.Publicator.$Name` → the policy's answer for that author, bundle and publicator.
    private static bool Discoverable(Name n, DiscoveryPolicy policy)
    {
        var parts = n.QualifiedName.TrimStart('*').Split('.');
        if (parts.Length < 2) return true;
        return policy.IsDiscoverable(parts[0], parts.Length > 2 ? parts[1] : null, parts.Length > 3 ? parts[2] : null);
    }
}
