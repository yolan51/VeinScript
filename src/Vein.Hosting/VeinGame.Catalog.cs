using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Vein.Compiler.Project;
using Vein.Compiler.Tooling;

namespace Vein.Hosting;

/// One field of a shape or an event as declared: its name, its type as written (`int`, `float`, `string`, `bool`,
/// `Entity`), and its default as the compiler renders it (`2` for `2.0`; "" when it has none).
public sealed record VeinField(string Name, string Type, string Default);

/// A shape or an event a program can see, by the name it links under (`Position`, `Used`), with the
/// `Author.Bundle.Publicator` it comes from (null for the program's own) and its fields in declaration order.
public sealed record VeinDeclaration(string Name, string? Owner, IReadOnlyList<VeinField> Fields)
{
    public VeinField? Field(string name) => Fields.FirstOrDefault(f => f.Name == name);
}

/// THE CATALOG — every shape and event a program can see, with field types, read without running it. What a
/// host needs to speak for the rules from outside them: a rules API told `"who": "hero"` must know `who` is an
/// Entity, and an answer must not send identity 3 back as the number 3. Read by the compiler's own signature
/// lookup, the one RolesOf, `veinc scaffold` and `?` answer from.
public sealed partial class VeinGame
{
    /// Every shape in scope: the program's own and the shared ones of every bundle it `need`s, stdlib included.
    public static IReadOnlyList<VeinDeclaration> ShapesOf(string path) => Declared(path, SignatureKind.Shape);

    /// Every event in scope, the same way.
    public static IReadOnlyList<VeinDeclaration> EventsOf(string path) => Declared(path, SignatureKind.Event);

    /// Every shape the RUNNING program has, with field types: the in-scope ones and also each bundle's private ones,
    /// which ShapesOf leaves out (`farm.Fields`' own `$Growth`). A host that hands identities out as the rules left
    /// them, and takes them back (VeinWagon), meets every shape the rules attach. Empty before Start. Defaults are
    /// not rendered here ("").
    public IReadOnlyList<VeinDeclaration> RunningShapes => Linked(IrTypeKind.Component);

    /// Every event the running program has, the same way.
    public IReadOnlyList<VeinDeclaration> RunningEvents => Linked(IrTypeKind.Message);

    private IReadOnlyList<VeinDeclaration> Linked(IrTypeKind kind) =>
        _module is null ? Array.Empty<VeinDeclaration>()
            : _module.Types.Where(t => t.Kind == kind)
                .Select(t => new VeinDeclaration(t.Name, null, t.Fields.Select(f => new VeinField(f.Name, f.Type.ToString(), "")).ToList()))
                .ToList();

    private static IReadOnlyList<VeinDeclaration> Declared(string path, SignatureKind kind)
    {
        using var _ = BundleSearch.Scope(StdlibCache.Root);
        using var __ = BundleSearch.WithLibraries(VeinLibraries.Roots);
        var unit = BundleLoader.Load(path, new DiagnosticBag());
        string? dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        return Signatures.For(unit, dir).InScope(kind, includeNeeded: true)
            .Select(s => new VeinDeclaration(s.Name, s.Origin,
                s.Fields.Select(f => new VeinField(f.Name, f.Type, f.Default ?? "")).ToList()))
            .ToList();
    }
}
