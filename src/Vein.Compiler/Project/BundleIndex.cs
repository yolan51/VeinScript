using System.Collections.Concurrent;
using Vein.Compiler.Diagnostics;
using Vein.Compiler.Lexing;
using Vein.Compiler.Parsing;

namespace Vein.Compiler.Project;

// WHY: a cross-bundle reference resolves by IMPORTING the external declaration into the calling module at
// compile time — that is how `*Vein.Math.Scalars.clamp(…)` works with no link step. The index that backs
// it looked in exactly one place: a folder literally named `stdlib`, found by walking up from the CWD.
//
// So a bundle installed into `<app>/bundles/` was invisible to the compiler even though ProjectScaffold
// creates that folder, the app template documents it, and the Project Explorer lists what's in it. Worse,
// it failed inconsistently: the Dependencies tab passes a directory and would show the bundle as resolved
// while Lower emitted VS0213 for the very same reference.
//
// BundleIndex is that search generalised to an ordered list of ROOTS. `shared` remains the only thing that
// crosses a bundle boundary — this changes WHERE we look, never WHAT is visible.
public sealed class BundleIndex
{
    /// A parsed folder: every shared declaration in it, keyed `Author.Bundle[.Publicator].Name`.
    private sealed record FolderIndex(
        string Folder,
        long Stamp,
        IReadOnlyList<QualifiedSymbol> Symbols,
        IReadOnlyDictionary<string, BuilderDecl> Builders,
        IReadOnlyDictionary<string, ShapeDecl> Shapes,
        IReadOnlyDictionary<string, MarkDecl> Marks,
        IReadOnlyDictionary<string, EventDecl> Events,
        IReadOnlyDictionary<string, FuncDecl> Functions,
        IReadOnlyDictionary<string, string> Owners)   // "Author.Bundle" → the file that declared it
    {
        /// Unshared events, `author.Bundle.Name` (BundleIndex.UnsharedEvents).
        public IReadOnlySet<string> Unshared { get; init; } = new HashSet<string>();

        /// Shared formats (D23), keyed like the rest.
        public IReadOnlyDictionary<string, FormatDecl> Formats { get; init; } = new Dictionary<string, FormatDecl>();
    }

    /// One parse pass per folder, reused by every composite that includes it.
    private static readonly ConcurrentDictionary<string, FolderIndex> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// The merged view, keyed by the joined root list. Not optional: Lower does a linear suffix scan of
    /// Functions per external reference, so merging N folders on every call would be a real regression.
    private static readonly ConcurrentDictionary<string, BundleIndex> _composites = new(StringComparer.Ordinal);

    public required IReadOnlyList<string> Roots { get; init; }
    public required IReadOnlyList<QualifiedSymbol> Symbols { get; init; }

    /// `Author.Bundle` → the file that declares it. The folder indexes always built this; the merged view
    /// dropped it, so nothing outside could ask the question `need` has to ask — does this bundle EXIST —
    /// and a misspelled import was silent until each call site failed separately.
    public required IReadOnlyDictionary<string, string> Owners { get; init; }
    public required IReadOnlyDictionary<string, BuilderDecl> Builders { get; init; }

    /// Shared formats (D23) — a `formats/<Name>.vein` file, or `shared("…") format …` in a publicator — keyed
    /// `Author.Bundle[.Publicator].Name`, so `loom<Tsv>` resolves through `need` the way a builder does.
    public IReadOnlyDictionary<string, FormatDecl> Formats { get; init; } = new Dictionary<string, FormatDecl>();

    public required IReadOnlyDictionary<string, ShapeDecl> Shapes { get; init; }

    /// Shared marks, keyed like the rest. A `MarkDecl` carries no fields — the value is the declaration
    /// itself, so `ResolveUsed` can report WHERE a cross-bundle mark came from, not merely that it exists.
    public required IReadOnlyDictionary<string, MarkDecl> Marks { get; init; }

    /// Shared events, with their field lists — so tooling can scaffold an `emit` payload for an event
    /// this bundle never declared. `veinc scaffold` and the Workbench's `?` both need the fields, not
    /// just the name, which is why the declaration is the value.
    public required IReadOnlyDictionary<string, EventDecl> Events { get; init; }
    public required IReadOnlyDictionary<string, FuncDecl> Functions { get; init; }

    /// Events declared in a publicator WITHOUT `shared`, keyed `author.Bundle.Name`: not reachable from
    /// another bundle, and kept only so a `hear` of one can be told why it never runs (VS0363).
    public IReadOnlySet<string> UnsharedEvents { get; init; } = new HashSet<string>();

    /// Declarations hidden because an earlier root declared the same qualified name.
    public required IReadOnlyList<(string Key, string Winner, string Loser)> Shadowed { get; init; }

    /// The same `Author.Bundle` declared in two different roots — two versions of one bundle cannot
    /// coexist, because `*Author.Bundle` carries no version and would silently resolve to one of them.
    public required IReadOnlyList<(string Bundle, string First, string Second)> Duplicates { get; init; }

    /// `Author.Bundle` for every bundle that came from a root OTHER than the standard library — what a
    /// project installed. These are the members `vein.lock` records: the stdlib ships with the compiler,
    /// so its signatures change only with a release, and recording them would churn on every upgrade.
    public IReadOnlySet<string> Installed { get; init; } = new HashSet<string>();

    /// The first root that is not the standard library — a project's `bundles/`. Null when there is none.
    public string? InstalledRoot { get; init; }

    /// The part of `Installed` found in the project's own bundle folders (`.veinproj` "Bundles"): linked like
    /// an installed bundle, never locked.
    public IReadOnlySet<string> Own { get; init; } = new HashSet<string>();

    /// The standard library is found by its folder NAME (`SearchRoots` asks `LocateNamed(…, "stdlib")`),
    /// so that is how it is recognised here too — including the copy `veinc build` unpacks beside an exe.
    public static bool IsStdlibRoot(string root) =>
        string.Equals(Path.GetFileName(root.TrimEnd('\\', '/')), "stdlib", StringComparison.OrdinalIgnoreCase);

    /// The registry (D36): the folder `vein-registry` beside the stdlib, found the same way. Vocabulary, like the
    /// stdlib: never installed, never linked as a bundle, its declarations inlined where code names them.
    public static bool IsRegistryRoot(string root) =>
        string.Equals(Path.GetFileName(root.TrimEnd('\\', '/')), Ir.Vocabulary.RegistryFolder, StringComparison.OrdinalIgnoreCase);

    /// The marker a library root carries (VeinLibraries writes it when it unpacks a package): installed
    /// bundles, but not this project's `bundles/`.
    public const string LibraryMarker = ".vein-library";

    public static bool IsLibraryRoot(string root) =>
        File.Exists(Path.Combine(root, LibraryMarker));

    public static BundleIndex For(string? startDir) => For(SearchRoots(startDir));

    public static BundleIndex For(IReadOnlyList<string> roots)
    {
        string key = string.Join("\0", roots);
        if (_composites.TryGetValue(key, out var cached) && roots.All(r => Fresh(r))) return cached;

        var symbols = new List<QualifiedSymbol>();
        var builders = new Dictionary<string, BuilderDecl>(StringComparer.Ordinal);
        var formats = new Dictionary<string, FormatDecl>(StringComparer.Ordinal);
        var shapes = new Dictionary<string, ShapeDecl>(StringComparer.Ordinal);
        var marks = new Dictionary<string, MarkDecl>(StringComparer.Ordinal);
        var events = new Dictionary<string, EventDecl>(StringComparer.Ordinal);
        var functions = new Dictionary<string, FuncDecl>(StringComparer.Ordinal);
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var shadowed = new List<(string, string, string)>();
        var duplicates = new List<(string, string, string)>();
        var installed = new HashSet<string>(StringComparer.Ordinal);
        var unshared = new HashSet<string>(StringComparer.Ordinal);
        var own = new HashSet<string>(StringComparer.Ordinal);
        string? installedRoot = null;

        foreach (var root in roots)
        {
            var folder = Folder(root);

            // First root wins. Later roots are additive only, so nothing downloaded can shadow the stdlib.
            void Merge<T>(IReadOnlyDictionary<string, T> from, Dictionary<string, T> into)
            {
                foreach (var (k, v) in from)
                    if (!into.ContainsKey(k)) into[k] = v;
                    else shadowed.Add((k, into[k]!.ToString() ?? "", root));
            }
            Merge(folder.Builders, builders);
            Merge(folder.Formats, formats);
            Merge(folder.Shapes, shapes);
            Merge(folder.Marks, marks);
            Merge(folder.Events, events);
            Merge(folder.Functions, functions);
            symbols.AddRange(folder.Symbols);
            unshared.UnionWith(folder.Unshared);

            bool stdlib = IsStdlibRoot(root) || IsRegistryRoot(root);   // the registry is vocabulary, as the stdlib is
            bool ownRoot = IsOwnRoot(root);
            // A LIBRARY is installed (linked, locked) but is not the project's own `bundles/`: the lock never
            // lives beside it — see SignatureLock.PathFor. Nor beside one of the project's own bundle folders.
            if (!stdlib && !ownRoot && !IsLibraryRoot(root)) installedRoot ??= root;
            foreach (var (bundle, file) in folder.Owners)
                if (owners.TryGetValue(bundle, out var first))
                {
                    if (!SameSource(first, file)) duplicates.Add((bundle, first, file));
                }
                else
                {
                    owners[bundle] = file;
                    if (!stdlib) installed.Add(bundle);
                    if (ownRoot) own.Add(bundle);
                }
        }

        var index = new BundleIndex
        {
            Roots = roots, Symbols = symbols, Builders = builders, Formats = formats, Shapes = shapes, Marks = marks, Events = events, Functions = functions,
            Owners = owners, Shadowed = shadowed, Duplicates = duplicates,
            Installed = installed, InstalledRoot = installedRoot, UnsharedEvents = unshared, Own = own,
        };
        _composites[key] = index;
        return index;
    }

    /// Where to look, in priority order: the standard library, then this project's installed bundles.
    /// stdlib first is deliberate — an installed package must never shadow `*Vein.Console.Io.print`.
    /// THE SAME BUNDLE FOUND TWICE IS NOT TWO BUNDLES. VS0310 exists because a `*` reference carries no
    /// version and cannot choose between copies — and when every file of the two copies says the same
    /// thing, there is nothing to choose. That is a library's own source checkout beside the host that
    /// ships it (VeinDesktop's samples see `bundles/desktop/Ui` AND the copy embedded in veindesktop).
    /// The first root still wins; one character of difference in any file is still VS0310.
    private static bool SameSource(string first, string second)
    {
        try
        {
            var a = BundleLoader.SourceFiles(first);
            var b = BundleLoader.SourceFiles(second);
            if (a.Count != b.Count) return false;
            string dirA = Path.GetDirectoryName(a[0])!, dirB = Path.GetDirectoryName(b[0])!;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(Path.GetRelativePath(dirA, a[i]), Path.GetRelativePath(dirB, b[i]), StringComparison.OrdinalIgnoreCase))
                    return false;
                if (File.ReadAllText(a[i]).ReplaceLineEndings() != File.ReadAllText(b[i]).ReplaceLineEndings())
                    return false;
            }
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static IReadOnlyList<string> SearchRoots(string? startDir)
    {
        var roots = new List<string>();
        string? seed = startDir ?? BundleSearch.Current;

        if (LocateNamed(seed, "stdlib") is { } std) roots.Add(std);
        // The registry right after it (D36): its words are every bundle's, so nothing a project ships can shadow them.
        if (LocateNamed(seed, Ir.Vocabulary.RegistryFolder) is { } registry && !roots.Contains(registry, StringComparer.OrdinalIgnoreCase))
            roots.Add(registry);
        if (LocateNamed(seed, "bundles") is { } bundles && !roots.Contains(bundles, StringComparer.OrdinalIgnoreCase))
            roots.Add(bundles);
        foreach (string folder in OwnFolders(seed))
            if (!roots.Contains(folder, StringComparer.OrdinalIgnoreCase))
                roots.Add(folder);

        // LIBRARIES — reusable bundles shipped as packages and unpacked OUTSIDE the project, so a game's
        // folder holds only its own code. Last, so neither the stdlib nor a project's own `bundles/` can be
        // shadowed by something downloaded (a `bundles/` copy of a library bundle wins, and is VS0310).
        // From a host (`BundleSearch.WithLibraries`), and from the project's `.vein/libraries` list —
        // which a host writes, so `veinc` and the Workbench resolve `need "kit.Cameras"` as the game does.
        foreach (string library in BundleSearch.Libraries.Concat(ListedLibraries(seed)))
            if (Directory.Exists(library) && !roots.Contains(library, StringComparer.OrdinalIgnoreCase))
                roots.Add(library);

        return roots;
    }

    /// The own bundle folders (`.veinproj` "Bundles") of the nearest project above the seed, less the one the
    /// seed is inside. Without them a game kept in `game/` could not be needed by its own tests (VS0340):
    /// walking up finds only folders NAMED `stdlib` and `bundles`.
    private static IEnumerable<string> OwnFolders(string? seed)
    {
        if (string.IsNullOrEmpty(seed)) yield break;
        string full;
        try { full = Path.GetFullPath(seed).TrimEnd('\\', '/'); } catch { yield break; }
        for (var d = new DirectoryInfo(full); d is not null; d = d.Parent)
        {
            if (!File.Exists(Path.Combine(d.FullName, VeinProject.FileName))) continue;
            foreach (string root in OwnFoldersOf(d.FullName))
            {
                bool inside = full.Equals(root, StringComparison.OrdinalIgnoreCase)
                           || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                // Inside it is a reason to skip only when the folder IS one bundle (`game/`, with game.vein at its
                // top). A folder OF bundles (`action/Fighters`, `action/Moves` …) stays searched from inside one of
                // them, or its bundles could not `need` each other — VS0340 (VeinTera, VEIN_NOTES 1). That is how a
                // `bundles/` folder already behaves.
                if (Directory.Exists(root) && (!inside || !IsOneBundle(root))) yield return root;
            }
            yield break;
        }
    }

    private static bool IsOneBundle(string folder)
    {
        try { return Directory.EnumerateFiles(folder, "*.vein", SearchOption.TopDirectoryOnly).Any(); }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// Whether a root is one of its project's own bundle folders: the nearest `.veinproj` above it lists it.
    public static bool IsOwnRoot(string root)
    {
        string full;
        try { full = Path.GetFullPath(root).TrimEnd('\\', '/'); } catch { return false; }
        for (var d = new DirectoryInfo(full).Parent; d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, VeinProject.FileName)))
                return OwnFoldersOf(d.FullName).Contains(full, StringComparer.OrdinalIgnoreCase);
        return false;
    }

    private static IEnumerable<string> OwnFoldersOf(string project)
    {
        foreach (string folder in VeinProject.Load(project)?.Bundles ?? new List<string>())
        {
            string root;
            try { root = Path.GetFullPath(Path.Combine(project, folder)).TrimEnd('\\', '/'); } catch { continue; }
            yield return root;
        }
    }

    /// The project file listing library roots, one folder per line: `.vein/libraries`, the nearest one
    /// walking up from the seed.
    public const string LibrariesFile = ".vein/libraries";

    private static IEnumerable<string> ListedLibraries(string? seed)
    {
        foreach (var start in new[] { seed, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrEmpty(start)) continue;
            string full;
            try { full = Path.GetFullPath(start); } catch { continue; }
            for (var d = new DirectoryInfo(full); d is not null; d = d.Parent)
            {
                string file = Path.Combine(d.FullName, LibrariesFile);
                if (!File.Exists(file)) continue;
                string[] lines;
                try { lines = File.ReadAllLines(file); } catch { yield break; }
                foreach (string line in lines.Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')))
                    yield return line;
                yield break;
            }
        }
    }

    /// Walk up from the seed (then the CWD and the app base dir) for a folder of the given name holding
    /// `.vein` files. Same discovery shape as DiscoveryPolicy — a project is found by where it sits.
    public static string? LocateNamed(string? startDir, string folderName)
    {
        foreach (var seed in new[] { startDir, BundleSearch.Current, Directory.GetCurrentDirectory(), AppContext.BaseDirectory, BundleSearch.Fallback })
        {
            if (string.IsNullOrEmpty(seed)) continue;
            string full;
            try { full = Path.GetFullPath(seed); } catch { continue; }

            for (var d = new DirectoryInfo(full); d is not null; d = d.Parent)
            {
                string candidate = Path.Combine(d.FullName, folderName);
                try
                {
                    if (Directory.Exists(candidate) && Directory.EnumerateFiles(candidate, "*.vein", SearchOption.AllDirectories).Any())
                        return candidate;
                }
                catch { /* unreadable dir — keep walking */ }
            }
        }
        return null;
    }

    /// Drop one folder and only the merged views that actually include it — a global clear would stomp on
    /// unrelated compiles happening concurrently (the Workbench compiles while an install runs).
    public static void Invalidate(string folder)
    {
        _folders.TryRemove(folder, out _);
        foreach (var key in _composites.Keys)
            if (key.Split('\0').Contains(folder, StringComparer.OrdinalIgnoreCase))
                _composites.TryRemove(key, out _);
    }

    public static void InvalidateAll()
    {
        _folders.Clear();
        _composites.Clear();
    }

    // ---- per-folder parse ---------------------------------------------------------------------

    private static bool Fresh(string folder) =>
        _folders.TryGetValue(folder, out var f) && f.Stamp == Stamp(folder);

    /// Cheap change detection: newest write time across the folder's `.vein` files, plus their count so a
    /// deletion is noticed too.
    private static long Stamp(string folder)
    {
        try
        {
            long stamp = 0;
            int n = 0;
            foreach (var f in Directory.EnumerateFiles(folder, "*.vein", SearchOption.AllDirectories))
            {
                stamp = Math.Max(stamp, File.GetLastWriteTimeUtc(f).Ticks);
                n++;
            }
            return stamp * 31 + n;
        }
        catch { return -1; }
    }

    private static FolderIndex Folder(string folder)
    {
        if (_folders.TryGetValue(folder, out var cached) && cached.Stamp == Stamp(folder)) return cached;

        var symbols = new List<QualifiedSymbol>();
        var builders = new Dictionary<string, BuilderDecl>(StringComparer.Ordinal);
        var formats = new Dictionary<string, FormatDecl>(StringComparer.Ordinal);
        var shapes = new Dictionary<string, ShapeDecl>(StringComparer.Ordinal);
        var marks = new Dictionary<string, MarkDecl>(StringComparer.Ordinal);
        var unshared = new HashSet<string>(StringComparer.Ordinal);
        var events = new Dictionary<string, EventDecl>(StringComparer.Ordinal);
        var functions = new Dictionary<string, FuncDecl>(StringComparer.Ordinal);
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(folder, "*.vein", SearchOption.AllDirectories); }
        catch { files = Array.Empty<string>(); }

        foreach (var file in files)
        {
            if (Path.GetFileName(file).EndsWith(".app.vein", StringComparison.OrdinalIgnoreCase)) continue;   // a manifest, not a bundle

            // A fragment under publicators/ or shards/ has no `bundle` header — parsing it standalone
            // yields zero bundles and a VS0101. BundleLoader pulls it in via its OWNING main file below,
            // so skip it here rather than indexing a phantom empty bundle.
            if (BundleLoader.IsFragment(file)) continue;

            try
            {
                var diag = new DiagnosticBag();
                var unit = BundleLoader.Load(file, diag);
                var sources = BundleLoader.SourceFiles(file);
                foreach (var b in unit.Bundles)
                {
                    string author = b.Author ?? "local";
                    owners.TryAdd($"{author}.{b.Name}", file);
                    Collect(b.Members, author, b.Name, null, sources, symbols, builders, shapes, marks, events, functions, formats);
                    foreach (var p in b.Members.OfType<PublicatorDecl>())
                        foreach (var e in p.Members.OfType<EventDecl>().Where(e => !e.Shared))
                            unshared.Add($"{author}.{b.Name}.{e.Name}");
                }
            }
            catch { /* skip a malformed file rather than fail the whole index */ }
        }

        var index = new FolderIndex(folder, Stamp(folder), symbols, builders, shapes, marks, events, functions, owners) { Unshared = unshared, Formats = formats };
        _folders[folder] = index;
        return index;
    }

    /// `shared` is the whole gate: only these declarations exist outside their own bundle.
    ///
    /// `sources` is the bundle's files, so every symbol can carry where it is written — the one thing
    /// that lets an editor navigate to a declaration in another bundle rather than merely name it.
    private static void Collect(
        IEnumerable<Decl> members, string author, string bundle, string? pub,
        IReadOnlyList<string> sources,
        List<QualifiedSymbol> symbols,
        Dictionary<string, BuilderDecl> builders,
        Dictionary<string, ShapeDecl> shapes,
        Dictionary<string, MarkDecl> marks,
        Dictionary<string, EventDecl> events,
        Dictionary<string, FuncDecl> functions,
        Dictionary<string, FormatDecl> formats)
    {
        string Key(string name) => pub is null ? $"{author}.{bundle}.{name}" : $"{author}.{bundle}.{pub}.{name}";

        // Resolved per declaration rather than per bundle, because a bundle's declarations come from
        // several files: the main file and every fragment under publicators/ and shards/.
        SymbolLocation? At(Decl d) =>
            BundleLoader.PathOf(d.Span, sources) is { } path ? new SymbolLocation(path, d.Span.Line, d.Span.Col) : null;

        foreach (var m in members)
        {
            if (m is PublicatorDecl p)
            {
                Collect(p.Members, author, bundle, p.Name, sources, symbols, builders, shapes, marks, events, functions, formats);
                continue;
            }
            if (!m.Shared) continue;

            switch (m)
            {
                case ShapeDecl s:
                    shapes[Key(s.Name)] = s;
                    symbols.Add(new QualifiedSymbol(author, bundle, pub, SymbolKind.Shape, s.Name, Doc: s.Doc, At: At(s)));
                    break;
                // Keyed in its OWN dictionary rather than beside shapes: `$Enemy` and `#Enemy` share a
                // key under `Key(name)`, and one would overwrite the other.
                case MarkDecl md:
                    marks[Key(md.Name)] = md;
                    symbols.Add(new QualifiedSymbol(author, bundle, pub, SymbolKind.Mark, md.Name, Doc: md.Doc, At: At(md)));
                    break;
                case EventDecl e:
                    events[Key(e.Name)] = e;
                    symbols.Add(new QualifiedSymbol(author, bundle, pub, SymbolKind.Event, e.Name, Doc: e.Doc, At: At(e)));
                    break;
                case FormatDecl fm:
                    formats[Key(fm.Name)] = fm;
                    symbols.Add(new QualifiedSymbol(author, bundle, pub, SymbolKind.Format, fm.Name, Doc: fm.Doc, At: At(fm)));
                    break;
                case BuilderDecl bl:
                    builders[Key(bl.Name)] = bl;
                    symbols.Add(new QualifiedSymbol(author, bundle, pub, SymbolKind.Builder, bl.Name, Doc: bl.Doc, At: At(bl)));
                    break;
                case FuncDecl f:
                    functions[Key(f.Name)] = f;
                    symbols.Add(new QualifiedSymbol(author, bundle, pub, f.IsPure ? SymbolKind.SF : SymbolKind.Fn, f.Name, Doc: f.Doc, At: At(f)));
                    break;
                case ShardDecl sh:
                    symbols.Add(new QualifiedSymbol(author, bundle, pub, SymbolKind.Shard, sh.Name, Doc: sh.Doc, At: At(sh)));
                    break;
                case ViewDecl vw:
                    symbols.Add(new QualifiedSymbol(author, bundle, pub, SymbolKind.ShardView, vw.Name, Doc: vw.Doc, At: At(vw)));
                    break;
                case BridgeDecl br:
                    symbols.Add(new QualifiedSymbol(author, bundle, pub, SymbolKind.Bridge, br.Name, Doc: br.Doc, At: At(br)));
                    break;
            }
        }
    }
}

/// The project directory for resolution sites too deep to thread a parameter through (Sig.Lookup is a
/// private static reached from ProjectLoader and BundleModel). AsyncLocal, not [ThreadStatic] — the
/// Workbench's install path is async and the value must flow across awaits.
public static class BundleSearch
{
    private static readonly AsyncLocal<string?> _dir = new();
    private static readonly AsyncLocal<IReadOnlyList<string>?> _libraries = new();
    private static readonly AsyncLocal<string?> _fallback = new();

    public static string? Current => _dir.Value;

    /// Where a HOST unpacked the stdlib (Vein.Hosting's StdlibCache) — searched after everything else by
    /// LocateNamed. Separate from `Current` because the editor's answers (EditorService) each set `Current`
    /// to the project being edited, and inside an engine that project has no stdlib above it: the Godot
    /// editor's completion, hover and `?` found nothing of `Vein.*` until the host's copy survived that.
    public static string? Fallback => _fallback.Value;

    /// Library roots a HOST supplies — folders of bundles shipped as packages and unpacked outside the
    /// project (Vein.Hosting's VeinLibraries). Searched after the stdlib and the project's `bundles/`.
    public static IReadOnlyList<string> Libraries => _libraries.Value ?? Array.Empty<string>();

    public static IDisposable Scope(string? dir) => new Restore(dir);

    public static IDisposable WithLibraries(IReadOnlyList<string> roots) => new RestoreLibraries(roots);

    public static IDisposable WithFallback(string? dir) => new RestoreFallback(dir);

    private sealed class RestoreFallback : IDisposable
    {
        private readonly string? _previous;
        public RestoreFallback(string? dir) { _previous = _fallback.Value; _fallback.Value = dir; }
        public void Dispose() => _fallback.Value = _previous;
    }

    private sealed class Restore : IDisposable
    {
        private readonly string? _previous;
        public Restore(string? dir) { _previous = _dir.Value; _dir.Value = dir; }
        public void Dispose() => _dir.Value = _previous;
    }

    private sealed class RestoreLibraries : IDisposable
    {
        private readonly IReadOnlyList<string>? _previous;
        public RestoreLibraries(IReadOnlyList<string> roots) { _previous = _libraries.Value; _libraries.Value = roots; }
        public void Dispose() => _libraries.Value = _previous;
    }
}
