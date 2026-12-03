using System.Text.RegularExpressions;
using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Vein.Compiler.Lexing;
using Vein.Compiler.Parsing;

namespace Vein.Compiler.Project;

/// <summary>D39: a `.vss` file (VeinScript Surfaces) is a composition and nothing else — one shared TEMPLATE (D27)
/// per line, by name. It reads as a bundle of `from` copies, so everything that compiles a `.vein` compiles it.</summary>
/// <remarks>
/// <para><b>WHAT A LINE MAY SAY.</b> `!Name` — the one shared template of that name the file can see — or
/// `*Author.Bundle.Publicator.!Name`, when two bundles share one name. A blank line, and `//` to the end of a line.
/// Nothing else: no logic, no values (those are `vein.settings`, D21), no `need`, no kits. New code lives beside it
/// in `shards/`, which BundleLoader merges into this bundle as it does for any bundle.</para>
/// <para><b>WHAT IT BECOMES.</b> `bundle &lt;Stem&gt; by you` (pit_walkers.vss → PitWalkers; the author `veinc new`
/// gives) holding, per line, `shard Name from *A.B.P.!Name`: the copy is named after its template, so its settings
/// are `[you.Stem]` / `Name.setting`. The bundle `need`s each template's bundle (its shared shapes and events) AND
/// that bundle's own `need`s — a copy reads as the bundle that copies it (D27), so without them a template's bare
/// names, which its own check resolved, fail in the copy (vss/COMPILER-LIMITS L1).</para>
/// <para><b>AMBIGUITY IS AN ERROR, NEVER A GUESS.</b> Two templates of one name: VS0433, listing both full paths.
/// No template of the name: VS0386 (the code a bad `from` gives), with the closest name.</para>
/// </remarks>
public static class VssFile
{
    public const string Extension = ".vss";

    /// The author of the bundle a `.vss` becomes — `veinc new`'s default, and the vision's `[you.Game]`.
    public const string Author = "you";

    public static bool Is(string? path) => path is not null && path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// One shard template a `.vss` can name.
    public sealed record Template(string Author, string Bundle, string Publicator, string Name, string? Doc, SymbolLocation? At)
    {
        public string OwnerKey => Author + "." + Bundle;
        public string Path => $"*{Author}.{Bundle}.{Publicator}.!{Name}";
    }

    /// Every shard template the index can see, once each (a bundle found in two roots is one bundle).
    public static IReadOnlyList<Template> Templates(BundleIndex index) =>
        index.Symbols.Where(s => s.Kind == SymbolKind.Shard && s.Publicator is not null)
            .Select(s => new Template(s.Author, s.Bundle, s.Publicator!, s.Name, s.Doc, s.At))
            .DistinctBy(t => t.Path).ToList();

    private static readonly Regex Bare = new(@"^!([A-Za-z_][A-Za-z0-9_]*)$");
    private static readonly Regex Full = new(@"^\*([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\.!([A-Za-z_][A-Za-z0-9_]*)$");

    /// The composition a `.vss` describes, or null when `path` is not a `.vss` (the caller parses it as VeinScript).
    /// `searchDir` is where its templates are looked for; by default the file's own folder.
    public static CompilationUnit? TryParse(string path, string text, DiagnosticBag diag, string? searchDir = null)
    {
        if (!Is(path)) return null;
        string file = System.IO.Path.GetFileName(path);
        var top = new SourceSpan(file, 1, 1, 0);

        string? name = BundleName(System.IO.Path.GetFileNameWithoutExtension(path));
        if (name is null)
        {
            diag.Error("VS0432", $"`{file}`: a .vss file's name becomes its bundle's name, so it must start with a letter " +
                "(pit_walkers.vss is the bundle PitWalkers).", top);
            name = "Composition";
        }

        string dir = searchDir ?? System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? ".";
        var index = BundleIndex.For(dir);
        var templates = Templates(index);

        var needs = new List<NeedDecl>();
        var needed = new HashSet<string>(StringComparer.Ordinal);
        var copies = new List<Decl>();
        var listed = new Dictionary<string, int>(StringComparer.Ordinal);
        var owners = new Dictionary<string, BundleDecl?>(StringComparer.Ordinal);

        void Need(NeedDecl n)
        {
            if (n.Malformed || n.Author is null || !needed.Add(n.Key)) return;
            needs.Add(n);
        }

        string[] lines = text.ReplaceLineEndings("\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string raw = lines[i];
            int cut = raw.IndexOf("//", StringComparison.Ordinal);
            string line = (cut >= 0 ? raw[..cut] : raw).Trim();
            if (line.Length == 0) continue;
            var span = new SourceSpan(file, i + 1, raw.IndexOf(line, StringComparison.Ordinal) + 1, line.Length);

            var template = Resolve(line, span, templates, index, diag);
            if (template is null) continue;

            if (listed.TryGetValue(template.Name, out int first))
            {
                diag.Error("VS0432", $"`{line}`: a copy is named after its template, and line {first} already copies a " +
                    $"template named {template.Name}. A .vss copies each name once.", span);
                continue;
            }
            listed[template.Name] = i + 1;

            // The template's bundle — its shared shapes and events — and the bundles IT needs, so its bare names
            // resolve in the copy as they did where it was written.
            Need(new NeedDecl(template.Author, template.Bundle, null, span));
            var owner = Owner(template.OwnerKey, index, owners);
            if (owner is not null)
            {
                foreach (var n in owner.Members.OfType<NeedDecl>())
                    Need(n with { Span = span });

                // A needed bundle that is linked runs its own shards (RULES 18) — behaviour this line did not ask for.
                if (index.Installed.Contains(template.OwnerKey) && Runs(owner) is { Count: > 0 } runs)
                    diag.Warning("VS0434", $"`{line}`: its bundle {template.OwnerKey} also runs {string.Join(", ", runs)}, which " +
                        "come along with it. A .vss means to bring templates only: keep templates in a bundle of their own.", span);
            }

            copies.Add(new TemplateUseDecl(false, template.Name,
                new[] { template.Author, template.Bundle, template.Publicator }, template.Name,
                Array.Empty<SlotFill>(), Array.Empty<Node>(), span));
        }

        var bundle = new BundleDecl(name, needs.Cast<Decl>().Concat(copies).ToList(), top) { Author = Author };
        return new CompilationUnit(new[] { bundle }, top);
    }

    /// `pit_walkers` → `PitWalkers`, `my-game` → `MyGame`; null when no letter leads.
    public static string? BundleName(string stem)
    {
        string n = string.Concat(Regex.Split(stem, "[^A-Za-z0-9]+").Where(p => p.Length > 0)
            .Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
        return n.Length == 0 || !char.IsLetter(n[0]) ? null : n;
    }

    private static Template? Resolve(string line, SourceSpan span, IReadOnlyList<Template> templates, BundleIndex index, DiagnosticBag diag)
    {
        if (Bare.Match(line) is { Success: true } bare)
        {
            string name = bare.Groups[1].Value;
            var hits = templates.Where(t => t.Name == name).ToList();
            if (hits.Count == 1) return hits[0];
            if (hits.Count > 1)
            {
                diag.Error("VS0433", $"`!{name}` is a template in {hits.Count} bundles: {string.Join(", ", hits.Select(h => h.Path))}. " +
                    "Write the one you mean in full on this line.", span);
                return null;
            }
            diag.Error("VS0386", $"`!{name}`: no shared template of that name is visible from here.{Hint(name, templates)}", span);
            return null;
        }

        if (Full.Match(line) is { Success: true } full)
        {
            var (author, bundle, publicator, name) = (full.Groups[1].Value, full.Groups[2].Value, full.Groups[3].Value, full.Groups[4].Value);
            var hit = templates.FirstOrDefault(t => t.Author == author && t.Bundle == bundle && t.Publicator == publicator && t.Name == name);
            if (hit is not null) return hit;

            string why = !index.Owners.ContainsKey(author + "." + bundle)
                ? $" No bundle {author}.{bundle} is visible from here (a project's `.veinproj` \"Bundles\" lists the folders it looks in)."
                : templates.Where(t => t.Author == author && t.Bundle == bundle).Select(t => t.Path).ToList() is { Count: > 0 } theirs
                    ? $" {author}.{bundle} shares {string.Join(", ", theirs)}."
                    : $" {author}.{bundle} shares no template.";
            diag.Error("VS0386", $"`{line}`: no shared template there.{why}", span);
            return null;
        }

        diag.Error("VS0432", $"`{line}`: a .vss line names one template — `!Name`, or `*Author.Bundle.Publicator.!Name` when two " +
            "bundles share the name. Values go in vein.settings; new code goes in shards/ beside this file.", span);
        return null;
    }

    private static string Hint(string name, IReadOnlyList<Template> templates)
    {
        if (templates.Count == 0)
            return " None is: a project's `.veinproj` \"Bundles\" lists the folders templates are looked for in.";
        string? near = Lower.Nearest(name, templates.Select(t => t.Name));
        return (near is null ? "" : $" Did you mean `!{near}`?") + " `veinc connectome` lists every template this file can see.";
    }

    private static BundleDecl? Owner(string key, BundleIndex index, Dictionary<string, BundleDecl?> cache)
    {
        if (cache.TryGetValue(key, out var known)) return known;
        BundleDecl? found = null;
        if (index.Owners.TryGetValue(key, out var file))
        {
            try
            {
                found = BundleLoader.Load(file, new DiagnosticBag()).Bundles
                    .FirstOrDefault(b => (b.Author ?? "local") + "." + b.Name == key);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return cache[key] = found;
    }

    /// What a bundle runs of its own when linked: its top-level shards, views, bridges and copies.
    private static List<string> Runs(BundleDecl owner) =>
        owner.Members.Select(m => m switch
        {
            ShardDecl s => "!" + s.Name,
            ViewDecl v => "!" + v.Name,
            ViewOnDecl v => "!" + v.Name,
            BridgeDecl b => "!" + b.Name,
            TemplateUseDecl u => "!" + u.Name,
            _ => null,
        }).OfType<string>().ToList();
}
