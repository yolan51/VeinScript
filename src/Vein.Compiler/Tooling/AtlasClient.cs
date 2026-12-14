using System.Diagnostics;
using System.Text.Json;

namespace Vein.Compiler.Tooling;

/// VeinAtlas's resolver as a child process (`veinatlas --json resolve …`), for the CLI's `veinc resolve` and
/// `vocab gate --resolver`, and the Workbench's Resolver tab. The compiler never takes the atlas's SQLite in: it runs the
/// tool and reads its JSON. Everything it reads was written by other people: data to show, never to run.
public static class AtlasClient
{
    /// VEIN_ATLAS, else `<ancestor>/VeinAtlas/src/VeinAtlas.Cli/bin/<Release|Debug>/net8.0/veinatlas[.exe]` walking up
    /// from the running tool and from the working folder (the rule Vein.Cloud.VeinTools uses for the DNA tab).
    public static string? Find(string? from = null)
    {
        if (Environment.GetEnvironmentVariable("VEIN_ATLAS") is { Length: > 0 } env && File.Exists(env)) return env;
        string exe = OperatingSystem.IsWindows() ? "veinatlas.exe" : "veinatlas";
        foreach (string config in new[] { "Release", "Debug" })
            foreach (string? seed in new[] { from, AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
                for (var d = seed is null ? null : new DirectoryInfo(seed); d is not null; d = d.Parent)
                {
                    string candidate = Path.Combine(d.FullName, "VeinAtlas", "src", "VeinAtlas.Cli", "bin", config, "net8.0", exe);
                    if (File.Exists(candidate)) return candidate;
                }
        return null;
    }

    public sealed record Run(int Exit, string Output, string Error, bool TimedOut);

    /// Runs the tool, kills it when cancelled or past `timeout`. Never throws for the tool's own failure: the caller
    /// shows `Error` (a failure is said as a failure, never as "nothing found").
    public static async Task<Run> RunAsync(string exe, IEnumerable<string> args, TimeSpan timeout, CancellationToken cancel = default)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start " + exe);
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = p.StandardError.ReadToEndAsync(CancellationToken.None);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout);
        try { await p.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            cancel.ThrowIfCancellationRequested();
            return new Run(-1, "", $"no answer within {timeout.TotalSeconds:0} s", true);
        }
        return new Run(p.ExitCode, await output, await error, false);
    }

    /// `--public --json resolve search "<query>" --limit n`, `[--kind k]`.
    public static IReadOnlyList<string> SearchArgs(string query, string? kind = null, int limit = 30)
    {
        var a = new List<string> { "--public", "--json", "resolve", "search", query, "--limit", limit.ToString() };
        if (kind is not null) { a.Add("--kind"); a.Add(kind); }
        return a;
    }

    public static IReadOnlyList<string> ContractArgs(string id, int level = 2) =>
        new[] { "--public", "--json", "resolve", "contract", id, "--level", level.ToString(), "--max-chars", "12000" };

    public static IReadOnlyList<string> IntentArgs(string name, string description, IEnumerable<string> capabilities, int limit = 5)
    {
        var a = new List<string> { "--public", "--json", "resolve", "intent", name, "--describe", description, "--limit", limit.ToString() };
        foreach (var c in capabilities) { a.Add("--capability"); a.Add(c); }
        return a;
    }

    /// `--public --json resolve new <Name> --project <dir> --describe "…" --capability …… --yes`: New Developer Mode
    /// (VeinAtlas M5) — adds what fits to the project, writes the starter file if there is none, checks it compiles.
    public static IReadOnlyList<string> NewArgs(string name, string project, string description, IEnumerable<string> capabilities)
    {
        var a = new List<string> { "--public", "--json", "resolve", "new", name, "--project", project, "--describe", description };
        foreach (var c in capabilities) { a.Add("--capability"); a.Add(c); }
        a.Add("--yes");
        return a;
    }

    /// What `resolve new` did. `File` is absolute (the report gives it relative to the project).
    public sealed record NewFaculty(string Faculty, string Project, string File, bool Wrote, IReadOnlyList<string> Reused,
        IReadOnlyList<string> Unavailable, IReadOnlyList<string> ToWrite, bool Compiles, IReadOnlyList<string> Errors, string Summary);

    public static NewFaculty ParseNew(string json)
    {
        var d = JsonDocument.Parse(json).RootElement;
        IReadOnlyList<string> Strings(JsonElement e, string key) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array
                ? arr.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.ToString()).ToList()
                : new List<string>();
        string project = Str(d, "project"), file = Str(d, "file");
        string full = file.Length == 0 ? "" : Path.IsPathRooted(file) || project.Length == 0 ? file : Path.GetFullPath(Path.Combine(project, file));
        var check = d.TryGetProperty("check", out var c) ? c : default;
        return new NewFaculty(Str(d, "faculty"), project, full, Bool(d, "wrote"), Strings(d, "reused"), Strings(d, "unavailable"),
            Strings(d, "toWrite"), Bool(check, "ok"), Strings(check, "errors"), Str(d, "summary"));
    }

    /// One declaration found: the level-0 summary and why it matched.
    public sealed record Hit(string Id, string QualifiedName, string Kind, string Name, string Bundle, string Purpose,
        string Match, IReadOnlyList<string> Why, string Visibility, string Access);

    public sealed record Search(IReadOnlyList<Hit> Hits, int Total, bool Truncated);

    public static Search ParseSearch(string json)
    {
        var root = JsonDocument.Parse(json).RootElement;
        var hits = root.TryGetProperty("hits", out var h) ? h.EnumerateArray().Select(ParseHit).OfType<Hit>().ToList() : new List<Hit>();
        return new Search(hits, Int(root, "total") ?? hits.Count, Bool(root, "truncated"));
    }

    private static Hit? ParseHit(JsonElement h)
    {
        if (!h.TryGetProperty("decl", out var d)) return null;
        return new Hit(Str(d, "id"), Str(d, "qualifiedName"), Str(d, "kind"), Str(d, "name"), Str(d, "bundle"), Str(d, "purpose"),
            Str(h, "match"), h.TryGetProperty("why", out var w) ? w.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : new List<string>(),
            Str(d, "visibility"), Str(d, "access"));
    }

    /// A faculty that may already do it. `Id`: its contract (`fac:…`), whose card `CardArgs` asks for; empty for an owner's
    /// faculties.json entry, which has no contract.
    public sealed record Faculty(string Name, string Kind, string About, string Why, string Id = "");
    public sealed record Capability(string Need, string Status, IReadOnlyList<Hit> Candidates);
    public sealed record Intent(IReadOnlyList<Faculty> Faculties, IReadOnlyList<Capability> Capabilities);

    public static Intent ParseIntent(string json)
    {
        var root = JsonDocument.Parse(json).RootElement;
        var faculties = root.TryGetProperty("faculties", out var f)
            ? f.EnumerateArray().Select(x => new Faculty(Str(x, "name"), Str(x, "kind"), Str(x, "about"), Str(x, "why"), Str(x, "id"))).ToList()
            : new List<Faculty>();
        var caps = root.TryGetProperty("capabilities", out var c)
            ? c.EnumerateArray().Select(x => new Capability(Str(x, "need"), Str(x, "status"),
                x.TryGetProperty("candidates", out var cs) ? cs.EnumerateArray().Select(ParseHit).OfType<Hit>().ToList() : new List<Hit>())).ToList()
            : new List<Capability>();
        return new Intent(faculties, caps);
    }

    /// `--public --json resolve card <fac:id> --level 0`: a faculty's VeinContract card (VeinAtlas docs/VEINCONTRACT.md).
    public static IReadOnlyList<string> CardArgs(string id) =>
        new[] { "--public", "--json", "resolve", "card", id, "--level", "0" };

    /// The same request over everything indexed, private checkouts included: for a reader who is the owner of this
    /// machine. Every builder above asks for public checkouts only; what the answer then shows must not be pasted elsewhere.
    public static IReadOnlyList<string> Scope(IReadOnlyList<string> args, bool includePrivate) =>
        includePrivate ? args.Where(a => a != "--public").ToList() : args;

    /// `--public --json resolve catalog [words] [--domain d] --offset n --limit n`: every faculty, to browse by domain a
    /// page at a time (a thousand faculties are not read as one list).
    public static IReadOnlyList<string> CatalogArgs(string? words, string? domain, int offset = 0, int limit = 50)
    {
        var a = new List<string> { "--public", "--json", "resolve", "catalog" };
        if (!string.IsNullOrWhiteSpace(words)) a.Add(words.Trim());
        if (!string.IsNullOrEmpty(domain)) { a.Add("--domain"); a.Add(domain); }
        a.AddRange(new[] { "--offset", offset.ToString(), "--limit", limit.ToString() });
        return a;
    }

    /// A faculty in the catalog: enough to choose which card to open.
    public sealed record CatalogRow(string Id, string Name, string Domain, string Status, string About, bool Private,
        int Guarantees, int Tested, IReadOnlyList<string> Targets);
    public sealed record DomainCount(string Name, int Count);
    /// `Domains` counts what the words keep in every domain; `Total` counts the selected domain's.
    public sealed record Catalog(int Total, int Offset, IReadOnlyList<DomainCount> Domains, IReadOnlyList<CatalogRow> Faculties);

    public static Catalog ParseCatalog(string json)
    {
        var root = JsonDocument.Parse(json).RootElement;
        var domains = root.TryGetProperty("domains", out var ds)
            ? ds.EnumerateArray().Select(x => new DomainCount(Str(x, "name"), Int(x, "count") ?? 0)).ToList()
            : new List<DomainCount>();
        var rows = root.TryGetProperty("faculties", out var fs)
            ? fs.EnumerateArray().Select(x => new CatalogRow(Str(x, "id"), Str(x, "name"), Str(x, "domain"), Str(x, "status"), Str(x, "about"),
                Str(x, "visibility") != "public", Int(x, "guarantees") ?? 0, Int(x, "tested") ?? 0,
                x.TryGetProperty("targets", out var ts) ? ts.EnumerateArray().Select(t => t.GetString() ?? "").ToList() : new List<string>())).ToList()
            : new List<CatalogRow>();
        return new Catalog(Int(root, "total") ?? rows.Count, Int(root, "offset") ?? 0, domains, rows);
    }

    /// A faculty's card as lines: what it consumes, emits and modifies and how it runs (the compiler's), its guarantees
    /// each with its state (from its test), the runtimes it ran on, and any problem the contract has.
    public static IReadOnlyList<string> ParseCard(string json)
    {
        var d = JsonDocument.Parse(json).RootElement;
        var lines = new List<string> { $"{Str(d, "name")}  ·  {Str(d, "domain")}  ·  {Str(d, "status")}   {Str(d, "id")}" };
        if (Str(d, "description") is { Length: > 0 } about) lines.Add("  " + about);
        IEnumerable<string> List(string key) => d.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.ToString())
            : Enumerable.Empty<string>();
        void Line(string label, IEnumerable<string> items, string by)
        {
            var list = items.ToList();
            if (list.Count > 0) lines.Add($"  {label,-10} {string.Join(" · ", list)}   ({by})");
        }
        if (Str(d, "computed").Length == 0) lines.Add("  (no computed facts: no VeinScript template to compute them from)");
        Line("consumes", List("consumes"), "compiler");
        Line("emits", List("emits"), "compiler");
        Line("modifies", List("modifies"), "compiler");
        Line("gives", List("gives"), "compiler");
        Line("takes", List("takes").Concat(Bool(d, "destroys") ? new[] { "destroys identities" } : Array.Empty<string>()), "compiler");
        Line("refuses", List("refuses"), "compiler");
        foreach (var r in List("runs")) lines.Add($"  {"runs",-10} {r}   (compiler)");
        if (List("unfolded").ToList() is { Count: > 0 } unfolded)
            lines.Add($"  {"no fold",-10} {string.Join(" · ", unfolded)}: another writer of one identity clashes   (compiler)");
        if (d.TryGetProperty("guarantees", out var gs) && gs.ValueKind == JsonValueKind.Array)
            foreach (var g in gs.EnumerateArray())
            {
                string state = Str(g, "state");
                lines.Add($"  {"guarantee",-10} {(state == "tested" ? "✓" : state == "failing" ? "✗" : "·")} {Str(g, "name")}" +
                          (Str(g, "verifiedBy") is { Length: > 0 } t ? $"   ({state}: {t})" : "   (claimed: no test)"));
            }
        Line("targets", List("targets"), "run");
        foreach (var p in List("problems").Take(3)) lines.Add("  problem    " + p);
        return lines;
    }

    /// A contract as the Resolver tab shows it: plain lines, facts first (the compiler's), then people's words, then use.
    public sealed record Contract(string QualifiedName, string Kind, string Name, string Bundle, string Purpose, IReadOnlyList<string> Lines);

    public static Contract ParseContract(string json)
    {
        var d = JsonDocument.Parse(json).RootElement;
        var lines = new List<string>();
        lines.Add($"{Str(d, "kind")} {Str(d, "qualifiedName")}   ({Str(d, "access")}, {Str(d, "visibility")}{(Bool(d, "deprecated") ? ", deprecated" : "")})");
        if (d.TryGetProperty("source", out var src))
            lines.Add($"in {Str(src, "repo")}: {Str(src, "file")}:{Int(src, "startLine")}");
        if (Str(d, "version") is { Length: > 0 } v) lines.Add("version " + v);
        if (d.TryGetProperty("facts", out var facts))
        {
            void List(string key, string label)
            {
                if (facts.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                    lines.Add(label + ": " + string.Join(", ", arr.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Object ? Str(x, "text") is { Length: > 0 } t ? t : Str(x, "name") : x.ToString())));
            }
            List("fields", "fields");
            List("parameters", "parameters");
            if (Str(facts, "returns") is { Length: > 0 } r) lines.Add("returns: " + r);
            List("requires", "needs");
            List("emits", "emits");
            List("hears", "hears");
            List("reads", "reads");
            List("writes", "writes");
            List("marks", "marks");
        }
        if (d.TryGetProperty("about", out var about) && Str(about, "doc") is { Length: > 0 } doc) lines.Add("doc (written by people): " + doc);
        if (d.TryGetProperty("usage", out var usage))
        {
            if (Str(usage, "howToUse") is { Length: > 0 } how) lines.Add("how to use: " + how);
            lines.Add($"used by {Int(usage, "usedBy") ?? 0}" + (Int(usage, "copies") is > 0 and var n ? $", {n} copies elsewhere" : ""));
            if (usage.TryGetProperty("usedAt", out var at))
                foreach (var u in at.EnumerateArray().Take(8))
                    lines.Add($"  {Str(u, "relation")} by {Str(u, "qualifiedName")}  ({Str(u, "repo")} {Str(u, "file")}:{Int(u, "line")})");
        }
        if (Bool(d, "truncated")) lines.Add("(cut to the budget" + (Str(d, "cut") is { Length: > 0 } c ? ": " + c : "") + ")");
        return new Contract(Str(d, "qualifiedName"), Str(d, "kind"), Str(d, "name"), Str(d, "bundle"), Str(d, "purpose"), lines);
    }

    /// The word this project can already write for an atlas hit: same kind, name and bundle in `VocabCatalog`. Null:
    /// the project does not reach it (a package to add, or only in someone's checkout).
    public static VocabCatalog.Entry? Reachable(Hit hit, IEnumerable<VocabCatalog.Entry> words) =>
        words.FirstOrDefault(e => e.Kind == hit.Kind && e.Name == hit.Name && e.Owner == hit.Bundle);

    private static string Str(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int? Int(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static bool Bool(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
}
