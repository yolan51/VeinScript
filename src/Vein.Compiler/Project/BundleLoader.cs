using Vein.Compiler.Diagnostics;
using Vein.Compiler.Lexing;
using Vein.Compiler.Parsing;

namespace Vein.Compiler.Project;

// WHY: a bundle used to be exactly one file, so `veinc new` laid down subfolders that nothing ever read —
// its own comment called them "organizational placeholders". This makes them real: a bundle is its main
// `.vein` file PLUS every fragment under `publicators/` and `shards/`.
//
// The folder declares the kind, which is the same API-vs-behaviour divide VS0108 already enforces for a
// shard inside a publicator:
//
//     publicators/<Name>.vein   the members of one publicator, named after the file (exported ⇒ `shared`
//                               works with no wrapper). An explicit `publicator X { … }` inside wins.
//     shards/<Name>.vein        shard / ShardView / bridge declarations at bundle level.
//
// A fragment has no `bundle` header, so parsing one as a compilation unit yields zero bundles and a
// VS0101 — which is why every consumer that reads a `.vein` file has to come through here.
//
// Fragments are merged BEFORE the main file's own members, so a shard declared last in the main file
// still runs last. See the note at the merge itself for why that direction and not the other.
public static class BundleLoader
{
    public const string PublicatorsFolder = "publicators";
    public const string ShardsFolder = "shards";

    /// `formats/<Name>.vein` — one `format` each, shared like an event and found through `need` (D23).
    public const string FormatsFolder = "formats";

    /// The folders whose contents are fragments rather than standalone bundles.
    public static readonly string[] FragmentFolders = { PublicatorsFolder, ShardsFolder, FormatsFolder };

    /// Parse `mainFile` and merge in every fragment beside it.
    ///
    /// `editing` is an unsaved buffer and the path it belongs to — the Workbench compiles text that is not
    /// on disk yet, and that text may be the main file OR any fragment. It wins for that one path; every
    /// other file is read from disk.
    public static CompilationUnit Load(string mainFile, DiagnosticBag diag, (string Path, string Source)? editing = null)
    {
        string text = Text(mainFile, editing) ?? "";
        // D39: a `.vss` is a list of templates; it becomes a bundle of copies, and its `shards/` merge in below.
        var unit = VssFile.TryParse(mainFile, text, diag)
            ?? new Parser(new Lexer(text, Path.GetFileName(mainFile), diag).Tokenize(), diag).ParseUnit();

        // `by Vein` belongs to the standard library alone (VS0377): a copied stdlib file is the copier's own.
        ProtectedSource.CheckAuthor(unit, mainFile, diag);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(mainFile));
        if (dir is null || unit.Bundles.Count == 0) return unit;

        // Fragments join the FIRST bundle in the main file — a fragment folder belongs to the bundle whose
        // folder it sits in, and a multi-bundle main file has no single owner to attach them to.
        var extra = new List<Decl>();
        extra.AddRange(Fragments(Path.Combine(dir, PublicatorsFolder), exported: true, editing, diag));
        extra.AddRange(Fragments(Path.Combine(dir, ShardsFolder), exported: false, editing, diag));
        extra.AddRange(FormatFragments(Path.Combine(dir, FormatsFolder), editing, diag));
        if (extra.Count == 0) return unit;

        // FRAGMENTS EXTEND; THE MAIN FILE CLOSES. Member order is the order shards run in, and the
        // language's one documented ordering idiom leans on it — samples/site.vein: "Kernel closes the
        // request phase (declared last, so @Render is queued after the fragments)". A bundle's closing
        // shard lives in its main file, because that is where its spine is.
        //
        // Appending fragments took that away the moment a route moved into `shards/`: the kernel's
        // trigger was queued before the fragment's `bring`s, so the view assembled an empty page and the
        // route 404'd with no diagnostic at all. Prepending keeps "declared last in the main file" meaning
        // "runs last", which is what every author already believes.
        //
        // A fragment therefore cannot close a phase. That is the deliberate half of the trade: the
        // extension point is for adding behaviour, and the bundle keeps the last word.
        // Duplicates are checked by Lower, once per bundle whether or not it has fragments (VS0320).
        var host = unit.Bundles[0];
        var merged = host with { Members = extra.Concat(host.Members).ToList() };

        var bundles = unit.Bundles.ToList();
        bundles[0] = merged;
        return new CompilationUnit(bundles, unit.Span) { Apps = unit.Apps };
    }

    /// Walk up from any file to the folder holding its bundle's main `.vein` — so "which bundle does this
    /// fragment belong to" has one answer everywhere. Returns the main file, or null when there is none.
    public static string? LocateMainFile(string path)
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".");

        // Editing a fragment: its parent folder is publicators/ or shards/, so the bundle is one level up.
        if (dir is not null && FragmentFolders.Contains(dir.Name, StringComparer.OrdinalIgnoreCase))
            dir = dir.Parent;

        if (dir is null) return null;
        try
        {
            // The main file is conventionally <folder>/<folder>.vein; otherwise the only .vein beside it.
            string byConvention = Path.Combine(dir.FullName, dir.Name + ".vein");
            if (File.Exists(byConvention)) return byConvention;

            var loose = Directory.EnumerateFiles(dir.FullName, "*.vein", SearchOption.TopDirectoryOnly).ToList();
            if (loose.Count > 0) return loose.Count == 1 ? loose[0] : null;

            // D39: no `.vein` here — a composition's `shards/` belong to its `.vss`, found the same two ways.
            string vss = Path.Combine(dir.FullName, dir.Name + VssFile.Extension);
            if (File.Exists(vss)) return vss;
            var lists = Directory.EnumerateFiles(dir.FullName, "*" + VssFile.Extension, SearchOption.TopDirectoryOnly).ToList();
            return lists.Count == 1 ? lists[0] : null;
        }
        catch { return null; }
    }

    /// True when this path is a fragment rather than a bundle's main file.
    public static bool IsFragment(string path)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        var name = parent is null ? null : Path.GetFileName(parent);
        return name is not null && FragmentFolders.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// Every file a `Load` of `mainFile` reads: the main file first, then its fragments in merge order.
    ///
    /// WHY THIS EXISTS. The lexer is handed `Path.GetFileName(file)` at both call sites above, so a
    /// declaration's `Span.File` reads `Movement.vein` — enough to say WHICH of a bundle's files
    /// declared it, and not enough to open that file. Deriving the path from the main file's directory
    /// would be wrong for every fragment, which is most of the API in a bundle that uses the folders at
    /// all. This is the list a span's name is resolved against, by `PathOf` below.
    ///
    /// Do not fix this by giving the lexer full paths instead: `SourceSpan.ToString` is `File:Line:Col`
    /// and every diagnostic renders through it, so that trades a tooling gap for a worse error message.
    public static IReadOnlyList<string> SourceFiles(string mainFile)
    {
        var files = new List<string> { Path.GetFullPath(mainFile) };

        string? dir = Path.GetDirectoryName(Path.GetFullPath(mainFile));
        if (dir is null) return files;

        files.AddRange(FragmentFiles(Path.Combine(dir, PublicatorsFolder)));
        files.AddRange(FragmentFiles(Path.Combine(dir, ShardsFolder)));
        files.AddRange(FragmentFiles(Path.Combine(dir, FormatsFolder)));
        return files;
    }

    /// The full path a span came from, resolved against the bundle's files. Null when it cannot be
    /// resolved to exactly one.
    ///
    /// AMBIGUITY RETURNS NULL DELIBERATELY. `publicators/Api.vein` and `shards/Api.vein` are both
    /// `Api.vein` to a span. Picking either would send an editor to a declaration that is not the one
    /// it asked about — silently, and plausibly enough to be believed. No location beats a wrong one.
    public static string? PathOf(SourceSpan span, IReadOnlyList<string> sourceFiles)
    {
        string? found = null;
        foreach (var f in sourceFiles)
        {
            if (!string.Equals(Path.GetFileName(f), span.File, StringComparison.OrdinalIgnoreCase)) continue;
            if (found is not null) return null;
            found = f;
        }
        return found;
    }

    /// Ordered by path: merged member order is load-bearing for `Replace`/`First` folds and for the
    /// order shards run in, so it must not depend on the filesystem's enumeration order.
    private static List<string> FragmentFiles(string folder)
    {
        if (!Directory.Exists(folder)) return new List<string>();
        try
        {
            return Directory.EnumerateFiles(folder, "*.vein", SearchOption.AllDirectories)
                            .OrderBy(p => p, StringComparer.Ordinal).ToList();
        }
        catch { return new List<string>(); }
    }

    /// `formats/` (D23): each file one `format`, SHARED with no `shared("…")` line — the folder says it is
    /// a public format, the way `publicators/` says its members are API. Anything else here is reported.
    private static IEnumerable<Decl> FormatFragments(string folder, (string Path, string Source)? editing, DiagnosticBag diag)
    {
        foreach (var file in FragmentFiles(folder))
        {
            string? text = Text(file, editing);
            if (text is null) continue;

            foreach (var d in new Parser(new Lexer(text, Path.GetFileName(file), diag).Tokenize(), diag).ParseFragment(exported: true))
            {
                if (d is FormatDecl f) { yield return f with { Shared = true, Exported = true }; continue; }
                diag.Error("VS0321", $"'{Describe(d)}' is not a format — {FormatsFolder}/ holds one `format Name {{ … }}` per file.", d.Span);
            }
        }
    }

    private static IEnumerable<Decl> Fragments(string folder, bool exported, (string Path, string Source)? editing, DiagnosticBag diag)
    {
        foreach (var file in FragmentFiles(folder))
        {
            string? text = Text(file, editing);
            if (text is null) continue;

            var decls = new Parser(new Lexer(text, Path.GetFileName(file), diag).Tokenize(), diag).ParseFragment(exported);
            if (decls.Count == 0) continue;

            if (!exported)
            {
                // The folder declares the kind: `shards/` is behaviour. An API primitive here belongs in
                // `publicators/`, where `shared` can actually be applied to it.
                foreach (var d in decls)
                {
                    if (d is ShardDecl or ViewDecl or BridgeDecl or FuncDecl) { yield return d; continue; }
                    diag.Error("VS0321",
                        $"'{Describe(d)}' is API, not behaviour — declare it in {PublicatorsFolder}/, not {ShardsFolder}/.",
                        d.Span);
                }
                continue;
            }

            // A publicators/ fragment is one publicator named after its file — unless it declares its own.
            if (decls.All(d => d is PublicatorDecl)) { foreach (var d in decls) yield return d; continue; }

            yield return new PublicatorDecl(Path.GetFileNameWithoutExtension(file), decls, decls[0].Span);
        }
    }

    /// One name declared twice in one bundle — across two fragments, or twice in a single file.
    ///
    /// This used to run only when a bundle HAD fragments, on the reasoning that a merge conflict was
    /// something "the single-file case could never produce". It can: two `builder Line { … }` in one file
    /// compiled, and the second silently replaced the first — `Lower` keeps one declaration per name. With
    /// different parameter counts the only symptom was a VS0228 describing the WRONG builder; with the same
    /// count there was no diagnostic at all. So it runs for every bundle now, from Lower.
    ///
    /// A builder or function gets one more sentence, because the reason somebody writes two of them is
    /// usually overloading, and VeinScript has none: a name means one declaration.
    internal static void CheckDuplicates(BundleDecl bundle, DiagnosticBag diag)
    {
        var seen = new Dictionary<string, SourceSpan>(StringComparer.Ordinal);

        void Check(string key, SourceSpan span)
        {
            if (!seen.TryGetValue(key, out var first)) { seen[key] = span; return; }

            string why = key.StartsWith('&')
                ? " VeinScript has no overloading, so the second would silently replace the first. Rename one, " +
                  "give a parameter a default, or derive a variant: `builder Short from " + key[1..] + " { … }`."
                : key.EndsWith("()")
                ? " VeinScript has no overloading, so the second would silently replace the first. Rename one."
                : "";
            diag.Error("VS0320", $"'{key}' is declared twice in bundle '{bundle.Name}' (first at {first}).{why}", span);
        }

        void Walk(IEnumerable<Decl> members)
        {
            foreach (var m in members)
                switch (m)
                {
                    case PublicatorDecl p: Walk(p.Members); break;
                    case ShapeDecl s: Check("$" + s.Name, s.Span); break;
                    case MarkDecl mk: Check("#" + mk.Name, mk.Span); break;
                    case EventDecl e: Check("@" + e.Name, e.Span); break;
                    case BuilderDecl b: Check("&" + b.Name, b.Span); break;
                    // A format shares the builders' name space: `loom<MeshList>` and `bring MeshList(…)` must
                    // never wonder which of two things a name means.
                    case FormatDecl fm: Check("&" + fm.Name, fm.Span); break;
                    case FuncDecl f: Check(f.Name + "()", f.Span); break;
                    case ShardDecl sh: Check("shard " + sh.Name, sh.Span); break;
                    case ViewDecl v: Check("view " + v.Name, v.Span); break;
                    case BridgeDecl br: Check("bridge " + br.Name, br.Span); break;
                }
        }
        Walk(bundle.Members);
    }

    private static string Describe(Decl d) => d switch
    {
        ShapeDecl s => "$" + s.Name,
        MarkDecl mk => "#" + mk.Name,
        EventDecl e => "@" + e.Name,
        BuilderDecl b => "&" + b.Name,
        PublicatorDecl p => "publicator " + p.Name,
        TypeDecl t => "type " + t.Name,
        EnumDecl en => "enum " + en.Name,
        StartDecl st => "start @" + st.Event,
        _ => d.GetType().Name
    };

    /// The unsaved buffer if it is this file, else the file's contents on disk.
    private static string? Text(string file, (string Path, string Source)? editing)
    {
        if (editing is { } e && Same(e.Path, file)) return e.Source;
        try { return File.ReadAllText(file); } catch { return null; }
    }

    private static bool Same(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }
}
