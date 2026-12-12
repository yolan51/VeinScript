using System.Text.Json;

namespace Vein.Compiler.Tooling;

/// What `veinc vocab gate --resolver` does with the atlas's verdicts (VeinResolver M7). Read from `resolver.json` in the
/// folder being gated; with no file, the defaults are the owner's rule: notes, never errors.
///
/// ```json
/// { "reusable": "warn", "partial": "warn", "atlas": "optional", "ignore": ["$Trout"] }
/// ```
///   reusable  an existing declaration is the same or holds more (compatible, superset): off | warn | block
///   partial   an existing declaration shares some fields (subset, partial): off | warn | block
///   atlas     optional: no VeinAtlas installed, the gate goes on; required: that blocks
///   ignore    words the owner already decided to keep as their own
public sealed record PublishPolicy
{
    public string Reusable { get; init; } = "warn";
    public string Partial { get; init; } = "warn";
    public string Atlas { get; init; } = "optional";
    public IReadOnlyList<string> Ignore { get; init; } = Array.Empty<string>();
    /// Where it was read from; null: the defaults.
    public string? From { get; init; }

    public const string FileName = "resolver.json";
    private static readonly string[] Actions = ["off", "warn", "block"];

    /// `resolver.json` in `folder`, else the defaults. A file that does not parse, or names an action that does not
    /// exist, is an error: a policy the owner wrote is never quietly replaced by the defaults.
    public static PublishPolicy Load(string folder)
    {
        string path = Path.Combine(folder, FileName);
        if (!File.Exists(path)) return new PublishPolicy();
        JsonElement root;
        try { root = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }).RootElement; }
        catch (JsonException e) { throw new InvalidDataException($"{path}: not JSON ({e.Message})"); }
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{path}: expected an object");
        string Action(string key, string fallback, string[] allowed)
        {
            if (!root.TryGetProperty(key, out var v)) return fallback;
            string s = v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            return allowed.Contains(s) ? s : throw new InvalidDataException($"{path}: \"{key}\" must be one of {string.Join(", ", allowed)}");
        }
        var ignore = root.TryGetProperty("ignore", out var ig) && ig.ValueKind == JsonValueKind.Array
            ? ig.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
            : new List<string>();
        foreach (var p in root.EnumerateObject())
            if (p.Name is not ("reusable" or "partial" or "atlas" or "ignore" or "$comment"))
                throw new InvalidDataException($"{path}: unknown setting \"{p.Name}\" (reusable, partial, atlas, ignore)");
        return new PublishPolicy
        {
            Reusable = Action("reusable", "warn", Actions), Partial = Action("partial", "warn", Actions),
            Atlas = Action("atlas", "optional", ["optional", "required"]), Ignore = ignore, From = path,
        };
    }

    /// One word's verdict at the gate.
    public sealed record Verdict(string Action, string Line, IReadOnlyList<(string Name, string Compat)> Others);

    /// Judges `veinatlas --json resolve duplicates …`'s answer for one word about to be published. Candidates in the
    /// word's own bundle are its own copies, not prior art. A mark has no fields: the same name elsewhere counts as the
    /// same. Returns null when there is nothing to say.
    public Verdict? Judge(string kind, string name, string sigiled, string owner, string duplicatesJson)
    {
        if (Ignore.Contains(sigiled) || Ignore.Contains(name)) return null;
        var root = JsonDocument.Parse(duplicatesJson).RootElement;
        var others = new List<(string Name, string Compat)>();
        if (root.TryGetProperty("candidates", out var cands) && cands.ValueKind == JsonValueKind.Array)
            foreach (var c in cands.EnumerateArray())
            {
                if (!c.TryGetProperty("hit", out var hit) || !hit.TryGetProperty("decl", out var decl)) continue;
                if (decl.TryGetProperty("bundle", out var b) && b.GetString() == owner) continue;
                string? verdict = c.TryGetProperty("compat", out var cp) && cp.ValueKind == JsonValueKind.Object && cp.TryGetProperty("verdict", out var v) ? v.GetString()
                    : kind == "mark" && decl.TryGetProperty("name", out var n) && n.GetString() == name ? "compatible" : null;
                if (verdict is "compatible" or "superset" or "subset" or "partial")
                    others.Add((decl.TryGetProperty("qualifiedName", out var q) ? q.GetString() ?? "?" : "?", verdict));
            }
        if (others.Count == 0) return null;
        bool reusable = others.Any(o => o.Compat is "compatible" or "superset");
        string action = reusable ? Reusable : Partial;
        if (action == "off") return null;
        string list = string.Join(", ", others.Take(3).Select(o => $"{o.Name} ({o.Compat})"));
        string line = action == "block"
            ? $"  BLOCK  {sigiled} ({owner}) {(reusable ? "exists already" : "partly exists")}: {list} — reuse it, or list it under \"ignore\" in {FileName}"
            : $"  atlas  {sigiled} ({owner}) {(reusable ? "may be" : "is partly")} {list}";
        return new Verdict(action, line, others);
    }
}
