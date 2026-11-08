using System.Globalization;
using Vein.Compiler.Diagnostics;
using Vein.Compiler.Project;
using Vein.Compiler.Tooling;

namespace Vein.Hosting;

/// One field a role's identity is born with: its name, its type as written (`int`, `float`, `string`), the
/// default as written ("" when it has none), and the shape it belongs to.
public sealed record VeinRoleField(string Name, string Type, string Default, string Shape);

/// A ROLE: a builder that makes an identity (one with a `mark`), as an editor offers it. "Wheat", "Truck",
/// "Brute": what a host places in a scene without writing the `bring` itself. `Owner` is
/// `Author.Bundle.Publicator` for another bundle's shared builder, null for the program's own.
public sealed record VeinRole(
    string Name, string? Owner, string? Doc, IReadOnlyList<VeinRoleField> Fields, IReadOnlyList<string> Marks,
    IReadOnlyDictionary<string, string> Fixed)
{
    /// A variant's base (`builder Corn from Wheat`): the role whose fields the fixed values belong to.
    public string? Base { get; init; }

    /// The shapes the identity carries, in the order the builder binds them.
    public IReadOnlyList<string> Shapes => Fields.Select(f => f.Shape).Distinct(StringComparer.Ordinal).ToList();

    /// How the role is shown and asked for: `Wheat`, or `farm.Crops.Seeds ▸ Wheat` for another bundle's.
    public string Label => Owner is null ? Name : Owner + " ▸ " + Name;
}

/// ROLES — what a no-code host needs to place a kit's things: the program's identity builders, its own and the
/// shared ones of every bundle it `need`s, read by the compiler's own signature lookup (the one `veinc scaffold`
/// and `?` answer from), and `Bring`, which makes one exactly as a `bring` would: the same shapes at their
/// declared defaults, the values given, and the builder's marks.
public sealed partial class VeinGame
{
    /// The roles a program can bring, without running it — an editor's inspector lists them before Play.
    public static IReadOnlyList<VeinRole> RolesOf(string path)
    {
        // The same search a running game has: the stdlib from StdlibCache and the libraries beside the game. Without
        // it, from inside an engine, `need "Vein.Transform"` found nothing and a role lost every field of `$Position`.
        using var _ = BundleSearch.Scope(StdlibCache.Root);
        using var __ = BundleSearch.WithLibraries(VeinLibraries.Roots);
        var diag = new DiagnosticBag();
        var unit = BundleLoader.Load(path, diag);
        string? dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        return EventCatalog.Builders(unit, dir)
            .Where(b => b.Generates == "an identity")
            .Select(b => new VeinRole(b.Name, b.Owner, null,
                b.Fields.Where(f => f.OriginShape is not null)
                        .Select(f => new VeinRoleField(f.Name, f.Type, f.Default ?? "", BareShape(f.OriginShape!))).ToList(),
                b.Marks,
                b.Fixed) { Base = b.Base })
            .ToList();
    }

    /// A shape by the name it links under. A shared builder may include another bundle's shape by its path
    /// (`*Vein.Transform.Spatial.$Position`), but shapes unify by their bare name (RULES 15b): `Position`.
    private static string BareShape(string shape)
    {
        string s = shape.TrimStart('*');
        int dot = s.LastIndexOf('.');
        return (dot >= 0 ? s[(dot + 1)..] : s).TrimStart('$');
    }

    private IReadOnlyList<VeinRole>? _roles;

    /// This program's roles (read once).
    public IReadOnlyList<VeinRole> Roles => _roles ??= RolesOf(Path);

    /// Make an identity of `role` (its `Name`, or its `Label`): every shape it includes, attached at its
    /// declared defaults, then each value given (by field name), then the builder's marks. Like every mirror
    /// write it lands at once, between frames. -1 when nothing is running or no role has that name.
    public long Bring(string role, IReadOnlyDictionary<string, object?>? values = null)
    {
        if (!Running) return -1;
        var r = Roles.FirstOrDefault(x => x.Label == role) ?? Roles.FirstOrDefault(x => x.Name == role);
        if (r is null) return -1;

        // A variant fixes some of its base's fields, which its own list leaves out: their shapes come from the base.
        var all = r.Base is { } b && Roles.FirstOrDefault(x => x.Name == b) is { } root ? root.Fields : r.Fields;

        long id = _runtime!.Spawn();
        foreach (string shape in all.Select(f => f.Shape).Distinct(StringComparer.Ordinal)) _runtime.Attach(id, shape);
        // A variant's fixed parameters (`builder BigCoin from Coin { value = 5 }`), then what the host chose.
        foreach (var f in all)
        {
            object? value = null;
            if (r.Fixed.TryGetValue(f.Name, out var text)) value = Literal(text);
            else if (values is not null && values.TryGetValue(f.Name, out var given)) value = given;
            if (value is not null) _runtime.Publish(id, f.Shape, f.Name, value);
        }
        foreach (string mark in r.Marks) _runtime.SetMark(id, mark);
        Changed();
        return id;
    }

    /// A default or fixed value as written (`5`, `2.5`, `"wheat"`, `true`), as the rules hold it; null for an
    /// expression, which the shape's own default then covers.
    private static object? Literal(string text)
    {
        string t = text.Trim();
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"') return t[1..^1];
        if (t == "true") return true;
        if (t == "false") return false;
        if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)) return l;
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return d;
        return null;
    }
}
