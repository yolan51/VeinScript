using System.Text.RegularExpressions;

namespace Vein.Compiler.Ir;

/// The standard shapes (D32, docs/VOCABULARY.md): names every domain shares, and that hosts, collision and Coop read
/// BY NAME. Shapes unify by bare name (RULES 15b), so a bundle that says `$Position` gets the one everyone reads. A
/// bundle that says `$Position2d` gets a new, unrelated component nothing else reads — its identity does not draw,
/// move or sync, and nothing said why. That second case is what `LookalikeOf` catches (VS0411).
///
/// The core layer only: it is in the stdlib today. The game layer (`$Health`, `$Mana` …) joins when it exists in
/// VeinScriptBundle (D32 stage 3), not before — a warning naming a standard that is not declared anywhere would send
/// the author looking for nothing.
public static class Vocabulary
{
    /// THE REGISTRY (D36, the owner, 2026-11-11): the words every bundle may use with no declaration and no `need` —
    /// `$Health`, `$Purse`, `#Dead`, `@Died` … — one definition and one meaning each, so a hundred bundles that name
    /// `@Died` emit and hear the same one. A bundle written `by Vein`, kept in a folder of this name beside the stdlib
    /// (VeinsScriptFirst/vein-registry, copied beside veinc and unpacked by Vein.Hosting). Declarations only, inlined
    /// where used, as the stdlib's are: nothing is linked that no code names.
    public const string RegistryBundle = "Vein.Registry";
    public const string RegistryFolder = "vein-registry";

    /// The game vocabulary is the registry's (D36 replaced D32 stage 3's genesis.Core, the same day).
    public const string GameBundle = RegistryBundle;

    /// Name → what it is, as the warning says it. Keep in step with the core table of docs/VOCABULARY.md.
    public static readonly IReadOnlyDictionary<string, string> CoreShapes = new Dictionary<string, string>
    {
        ["Name"] = "a display name",
        ["Owner"] = "the identity this one belongs to",
        ["Parent"] = "the tree parent",
        ["Place"] = "the order among siblings",
        ["Layer"] = "the sorting / rendering layer",
        ["Position"] = "the world position (local under a $Parent); a 2D game uses $Position with z = 0",
        ["World"] = "where the identity is after its parents, written by the runtime",
        ["Rotation"] = "the Euler angles, radians; a 2D game uses z",
        ["Scale"] = "the scale; a 2D game leaves z at 1",
        ["Velocity"] = "world units per second, folds sum; a 2D game uses z = 0",
        ["Rect"] = "screen / layout space, pixels",
        ["Text"] = "the text an identity shows",
        ["Image"] = "the picture an identity shows",
        ["Tint"] = "the colour multiplier",
        ["Collider"] = "the collision half-extents",
        ["Body"] = "the physical response",
        ["Amount"] = "money, in cents",
    };

    /// The standard marks (D32, docs/VOCABULARY.md): marks hosts read by name, or that many bundles declare on purpose
    /// as ONE mark (`#Gameplay` is how a pause reaches every bundle's shards). D32 stage 2 keeps every other mark a
    /// bundle declares without `shared` private to that bundle, so two bundles' private `#Frozen` stay apart; a
    /// standard one stays one mark however many bundles declare it. Keep in step with the marks table there.
    public static readonly IReadOnlySet<string> StandardMarks = new HashSet<string>(StringComparer.Ordinal)
    {
        "Hidden", "Disabled", "Selected", "Focused", "Hovered", "Pressed", "Dragging",
        "Pending", "Done", "Failed", "Dead",
        "Mine", "Mirror", "Authority", "Synced",
        "Player", "Enemy", "Solid", "Gameplay", "Walking",
        // UI marks the desktop runner reads.
        "Row", "Accent", "Flat", "Multiline", "StatusBar", "Draggable", "MenuBar", "MenuItem", "Menu", "Toolbar",
        "Switch", "Radio", "Badge",
    };

    /// Words that say "another copy of the same thing", not "a different thing". `$PoolSize` and `$WorkPool` carry a
    /// real second word and are left alone; `$MyPosition`, `$Position3D` and `$PositionData` do not.
    private static readonly HashSet<string> CopyWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "my", "new", "old", "base", "custom", "simple", "basic", "local", "the", "own",
        "data", "component", "comp", "info", "value", "val", "state", "type", "v",
    };

    // Camel words, with a digit run and its `d`/`D` as one word: Position2d -> Position | 2d, HTTPRect -> HTTP | Rect.
    private static readonly Regex Word = new(@"\d+[dD]?|[A-Z]+(?=[A-Z][a-z]|\d|_|$)|[A-Z]?[a-z]+", RegexOptions.Compiled);

    /// The standard shape `name` copies, or null. Whole camel words only — `$Player` holds the letters of `Layer`
    /// but not the word — and every other word must be a copy word, or a digit run (`2`, `2d`, `3D`; `V2` is `V` and `2`).
    public static string? LookalikeOf(string name) => LookalikeOf(name, CoreShapes);

    /// The same, against `standards` — the core shapes and, when a project can see it, the game vocabulary's
    /// (genesis.Core, D32 stage 3): `$MyHealth` and `$Health2` copy `$Health`.
    public static string? LookalikeOf(string name, IReadOnlyDictionary<string, string> standards)
    {
        if (standards.ContainsKey(name)) return null;
        var words = Word.Matches(name).Select(m => m.Value).ToList();
        if (words.Count < 2) return null;

        string? found = null;
        foreach (var w in words)
        {
            string cap = char.ToUpperInvariant(w[0]) + w[1..];
            if (found is null && standards.ContainsKey(cap)) { found = cap; continue; }
            if (CopyWords.Contains(w) || char.IsDigit(w[0])) continue;
            return null;
        }
        return found;
    }
}
