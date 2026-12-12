using System.Text.Json;
using Vein.Compiler.Backends;
using Vein.Compiler.Diagnostics;
using Vein.Compiler.Ir;
using Vein.Compiler.Lexing;
using Vein.Compiler.Parsing;
using Vein.Compiler.Project;
using Vein.Compiler.Tooling;

// Library packages for a project with no build of its own (Vein.Bundles.Web, …): no file argument.
if (args.Length > 0 && args[0] is "add" or "remove" or "restore" or "packages") return PackageCommand.Run(args);

// `veinc vocab [words…]` — the shared vocabulary, searched; `veinc vocab propose …` asks for a new word (D32).
if (args.Length > 0 && args[0] == "vocab") return VocabCommand.Run(args);
// `veinc words` — .vein/WORDS.md: everything this project can write, by where it comes from.
if (args.Length > 0 && args[0] == "words") return WordsCommand.Run(args);
if (args.Length > 0 && args[0] == "keys") return KeysCommand.Run(args);
// `veinc resolve …` — VeinResolver: what to reuse before declaring (runs VeinAtlas's `veinatlas resolve`).
if (args.Length > 0 && args[0] == "resolve") return ResolveCommand.Run(args);

// `veinc lsp` — the editor protocol over stdio, what the VS Code extension starts (docs/EDITORS.md). Its
// stdout IS the protocol, so nothing else may print there; `--log <file>` records the traffic.
if (args.Length > 0 && args[0] == "lsp")
{
    int logAt = Array.IndexOf(args, "--log");
    using var log = logAt >= 0 && logAt + 1 < args.Length ? new StreamWriter(args[logAt + 1], append: true) : null;
    return new Vein.Compiler.Lsp.LspServer(Console.OpenStandardInput(), Console.OpenStandardOutput(), log).Run();
}

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: veinc <add|remove|restore|packages|lsp|vocab|words|resolve> …   or   veinc <new|check|lock|settings|connectome|test|tokens|ast|ir|render|serve|run|build|emit|graph|events|flow|formats|scaffold|symbols|exec> <file.vein|file.vss> [arg]");
    return 2;
}

// `new` scaffolds a project — its second arg is `bundle|app`, not a file, so handle it before the
// file-reading path below.
if (args[0] == "new") return NewCommand.Run(args);

// `test` takes a FOLDER as well as a file (`veinc test apps/tasks`), so it too runs before the file check.
if (args[0] == "test")
{
    if (TestRunner.FindProgram(args[1]) is not { } program)
    {
        Console.Error.WriteLine($"test: no program in {args[1]} — name a .vein file, or a folder holding one main .vein (or its app manifest).");
        return 2;
    }
    var results = TestRunner.RunAll(program);
    if (results.Count == 0)
    {
        Console.Error.WriteLine($"test: no cases in {Path.Combine(Path.GetDirectoryName(program)!, "tests")} — a case is a `name.out` file (plus optional .in / .args / .code / .err / .files/).");
        return 2;
    }
    Console.WriteLine(TestRunner.Report(results));
    return results.All(r => r.Passed) ? 0 : 1;
}

// The stdlib copy beside veinc.dll is read, never edited: read-only on disk (ProtectedSource). Not the repo's own
// stdlib/ — that one is the source, guarded by the tamper check (VS0378) instead.
ProtectedSource.Lock(Path.Combine(AppContext.BaseDirectory, "stdlib"));

string command = args[0];
string path = args[1];

if (!File.Exists(path))
{
    Console.Error.WriteLine($"file not found: {path}");
    return 2;
}

string source = File.ReadAllText(path);
var diagnostics = new DiagnosticBag();
int reportedDiagnostics = 0;   // link diagnostics already printed; the final sweep skips them.
int programExit = 0;           // what a program that RAN asked to exit with (`@Quit`, or 1 after an unheard error)

// An `app` manifest declares `load`s, not bundles, so `unit.Bundles` is empty for one. Rather than
// iterating that empty list (which printed nothing and exited 0 — "it ran and produced no output", the
// most misleading answer the CLI can give), link the app into one module and run THAT.
static AppLinker.LinkedApp? LinkApp(string file, string src, DiagnosticBag diag, out int reported)
{
    reported = 0;
    // A manifest, or — RULES 18, a need links — one bundle that needs installed bundles (AppLinker.LinkNeeds).
    var linked = AppLinker.Link(file, src, diag) ?? AppLinker.LinkNeeds(file, src, diag);
    if (linked is null) return null;

    // Print link diagnostics NOW, not at exit. They are known before a single event fires, and
    // `veinc run` may never return — a console app blocks on input, so "printed at the end" means
    // "never printed" for exactly the composition mistakes this feature exists to surface.
    foreach (var d in diag.Items) Console.Error.WriteLine(d);
    reported = diag.Items.Count;

    // Loaded bundles by name; needed ones the same, so the report says what the manifest never had to.
    string needed = linked.Needed.Count == 0 ? ""
                  : $"; {linked.Needed.Count} of them by `need` [{string.Join(", ", linked.Needed)}]";
    Console.Error.WriteLine(
        $"app {linked.AppName}: principal '{linked.Principal}' boots; " +
        $"{linked.Bundles.Count} bundle(s) linked into one runtime [{string.Join(", ", linked.Bundles)}]{needed}");
    return linked;
}

// Anchor cross-bundle resolution at the file being compiled, so `<app>/bundles/` is found alongside
// the standard library rather than only whatever sits above the current working directory.
string? projectDir = Path.GetDirectoryName(Path.GetFullPath(path));

switch (command)
{
    case "tokens":
    {
        var tokens = new Lexer(source, Path.GetFileName(path), diagnostics).Tokenize();
        foreach (var t in tokens)
            Console.WriteLine($"{t.Span,-24} {t.Kind,-14} {Display(t)}");
        break;
    }

    case "ast":
    {
        var unit = BundleLoader.Load(path, diagnostics, editing: (path, source));
        Console.WriteLine(AstPrinter.Print(unit));
        break;
    }

    // `veinc check` — type-check a file and print every diagnostic, nothing else.
    //
    // It is the name every other toolchain uses and the first thing anyone tries, and it was missing:
    // `ir` was how you checked a file from the CLI. It also does something `ir` does NOT — `ir`'s
    // default renderer walks the AST and never calls Lower, which is where nearly every VS02xx is
    // raised, so `veinc ir` on a program with an unknown builder printed a tree and no complaint.
    // This runs Lower over every bundle so the same diagnostics an editor shows are what you get here.
    case "check":
    {
        // AN APP MANIFEST IS CHECKED BY LINKING IT, as `run` runs it. It declares `load`s, not bundles, so
        // the bundle path below found nothing to lower and said "ok" — for an app whose fragment held a
        // VS0321 error that `check` on the bundle itself reported. Linking loads every bundle with its
        // `publicators/` and `shards/` and lowers each, so their diagnostics land here.
        // `--pure`: also refuse what would make replicas disagree (Purity, VS0364) — the clock, the
        // environment, fresh randomness, files, network, consoles — in code a shard can reach.
        bool pure = args.Contains("--pure");
        void AddPurity(IrModule module)
        {
            foreach (var p in Purity.Check(module))
                diagnostics.Add(new Diagnostic(Severity.Error, "VS0364",
                    $"not allowed in a pure program — replicas would disagree: {p.What} (in {p.Where})",
                    new Vein.Compiler.Lexing.SourceSpan(path, 1, 1, 0)));
        }

        if ((AppLinker.Link(path, source, diagnostics) ?? AppLinker.LinkNeeds(path, source, diagnostics)) is { } linkedApp)
        {
            if (pure && !diagnostics.HasErrors) AddPurity(linkedApp.Module);
            SettingsCommand.AddProblems(path, diagnostics);
            foreach (var d in diagnostics.Items) Console.Error.WriteLine(d);
            int appErrors = diagnostics.Items.Count(d => d.Severity == Severity.Error);
            int appWarnings = diagnostics.Items.Count(d => d.Severity == Severity.Warning);
            Console.Error.WriteLine(appErrors == 0 && appWarnings == 0 ? "ok" : $"{appErrors} error(s), {appWarnings} warning(s)");
            return appErrors == 0 ? 0 : 1;
        }

        var unit = BundleLoader.Load(path, diagnostics, editing: (path, source));
        if (!diagnostics.HasErrors)
        {
            // One Lower per bundle — its state is per-bundle, and a shared one leaked each bundle's
            // `use` list into the next (see Lower.LowerBundle).
            foreach (var bundle in unit.Bundles)
            {
                var lowered = new Lower(diagnostics, projectDir).LowerBundle(bundle);
                if (pure && !diagnostics.HasErrors) AddPurity(lowered);
            }
        }
        SettingsCommand.AddProblems(path, diagnostics);

        foreach (var d in diagnostics.Items) Console.Error.WriteLine(d);
        int errors = diagnostics.Items.Count(d => d.Severity == Severity.Error);
        int warnings = diagnostics.Items.Count(d => d.Severity == Severity.Warning);
        Console.Error.WriteLine(errors == 0 && warnings == 0
            ? "ok"
            : $"{errors} error(s), {warnings} warning(s)");
        return errors == 0 ? 0 : 1;
    }

    // `veinc lock` — accept what the bundles in `bundles/` look like NOW. The one command that rewrites a
    // vein.lock line that changed; everything that runs a program only ever adds lines.
    case "lock":
        return LockCommand.Run(path, source, projectDir);

    // `veinc settings` — the program's `tune` settings and the project's vein.settings (D21).
    case "settings":
        return SettingsCommand.Run(path, args);

    // `veinc connectome` — every shard template this file can see, and how they relate by their words (D39).
    case "connectome":
        return ConnectomeCommand.Run(path, args);

    case "ir":
    {
        bool legacy = args.Contains("--ir=legacy");
        var opts = new IrTreeOptions(
            Unicode: args.Contains("--ir-unicode"),
            Spans: args.Contains("--ir-spans"),
            FullStrings: args.Contains("--ir-full-strings"));
        var unit = BundleLoader.Load(path, diagnostics, editing: (path, source));
        if (!diagnostics.HasErrors)
        {
            if (legacy)
            {
                foreach (var bundle in unit.Bundles)
                    Console.Write(IrPrinter.Print(new Lower(diagnostics, projectDir).LowerBundle(bundle)));
            }
            else
            {
                var roots = new AstTree(unit, opts.FullStrings).Roots(unit);
                Console.Write(IrTreeRenderer.Render(path.Replace('\\', '/'), roots, opts));

                // The tree above is rendered from the AST, so nothing here had run the semantic pass —
                // and almost every VS02xx is raised by Lower. `veinc ir` therefore reported a clean file
                // that `veinc graph` called out, which is a worse failure than not checking at all: it
                // looks like an answer. Lower for the DIAGNOSTICS and throw the module away; the tree
                // printed is still the AST one, unchanged.
                foreach (var bundle in unit.Bundles) new Lower(diagnostics, projectDir).LowerBundle(bundle);
            }
        }
        break;
    }

    case "render":
    {
        var linkedApp = LinkApp(path, source, diagnostics, out reportedDiagnostics);
        var unit = linkedApp is null ? BundleLoader.Load(path, diagnostics, editing: (path, source)) : null;
        if (!diagnostics.HasErrors)
        {
            // Positional arg = request path (legacy @Request); `--set k=v` overrides boot payload fields;
            // `--ticks N` advances N frames of the ECS clock after boot.
            string requestPath = "/";
            int ticks = 0;
            var inputs = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int i = 2; i < args.Length; i++)
            {
                var a = args[i];
                string? pair = a == "--set" && i + 1 < args.Length ? args[++i]
                             : a.StartsWith("--set=") ? a["--set=".Length..] : null;
                if (pair is not null) { var kv = pair.Split('=', 2); if (kv.Length == 2) inputs[kv[0]] = Coerce(kv[1]); }
                else if (Ticks(args, ref i) is { } t) ticks = t;
                else if (!a.StartsWith("--")) requestPath = a;
            }
            // An app is ONE module, so it renders once; a plain file still renders each bundle it holds.
            // A load-site `start { … }` override is laid down first, so an explicit --set still wins.
            var modules = new List<IrModule>();
            var uses = new List<LockEntry>();
            if (linkedApp is { } la)
            {
                foreach (var kv in la.BootOverrides) inputs.TryAdd(kv.Key, kv.Value);
                modules.Add(la.Module);
                uses.AddRange(la.OutsideUses);
            }
            else
            {
                foreach (var bundle in unit!.Bundles)
                {
                    var lower = new Lower(diagnostics, projectDir);
                    modules.Add(lower.LowerBundle(bundle));
                    uses.AddRange(lower.OutsideUses);
                }
            }

            // A LOWERING error stops the render, as it already stops ▶ and an app. Only parse errors
            // used to, so a VS0344 — a call whose arguments now bind to different parameters — rendered
            // anyway, which is the one outcome the error exists to prevent.
            if (diagnostics.HasErrors) break;
            LockCommand.Record(projectDir, uses);

            foreach (var module in modules)
            {
                var result = new Interp { Ticks = ticks, BaseDirectory = projectDir }.Render(module, requestPath, inputs);
                foreach (var line in result.Log) Console.Error.WriteLine($"  · {line}");
                if (result.Body is not null)
                    Console.WriteLine($"HTTP {result.Status}\n{result.Body}");
                else
                    Console.Error.WriteLine($"(no @Response emitted for {requestPath})");
            }
        }
        break;
    }

    case "serve":
    {
        // The same @Request → @Response pipeline `render` drives, with a real socket in front of it.
        int port = 8080;
        string host = "localhost";
        bool guest = false;
        long guestMb = 10;
        int workers = 0;   // 0: ServeCommand.DefaultWorkers
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out var p)) { port = p; i++; }
            // Requests answered at once (ServeCommand.DefaultWorkers says why there are many).
            else if (args[i] == "--workers" && i + 1 < args.Length && int.TryParse(args[i + 1], out var w)) { workers = w; i++; }
            else if (args[i].StartsWith("--workers=") && int.TryParse(args[i]["--workers=".Length..], out var w2)) workers = w2;
            else if (args[i].StartsWith("--port=") && int.TryParse(args[i]["--port=".Length..], out var p2)) port = p2;
            else if (args[i] == "--host" && i + 1 < args.Length) host = args[++i];
            else if (args[i].StartsWith("--host=")) host = args[i]["--host=".Length..];
            // A stranger's program (VeinHarbor's guests): see ServeCommand.GuestLimits.
            else if (args[i] == "--guest") guest = true;
            else if (args[i] == "--guest-mb" && i + 1 < args.Length && long.TryParse(args[i + 1], out var mb)) { guestMb = mb; guest = true; i++; }
        }
        return ServeCommand.Serve(path, source, port, host, guest ? ServeCommand.GuestLimits.Default(guestMb) : null, workers);
    }

    case "run":
    {
        // Console mode: boot the program, then pump stdin↔stdout via @Input/@Print. Ctrl+Z (Windows) /
        // Ctrl+D (Unix) ends input.
        var linkedRun = LinkApp(path, source, diagnostics, out reportedDiagnostics);
        var unit = linkedRun is null ? BundleLoader.Load(path, diagnostics, editing: (path, source)) : null;
        if (!diagnostics.HasErrors)
        {
            int ticks = 0;
            // Everything after `--` belongs to the PROGRAM (`args()`), not to veinc: `veinc run tasks.vein -- add "milk"`.
            int dashdash = Array.IndexOf(args, "--");
            string[] programArgs = dashdash < 0 ? Array.Empty<string>() : args[(dashdash + 1)..];
            int flagsEnd = dashdash < 0 ? args.Length : dashdash;
            int drainCap = 10_000;
            bool reverseHearers = false;   // docs/PAYLOAD-FOLDS.md: does an event's result depend on its hearers' order?
            for (int i = 2; i < flagsEnd; i++)
                if (Ticks(args, ref i) is { } t) ticks = t;
                else if (args[i] == "--reverse-hearers") reverseHearers = true;
                else if (args[i] == "--drain-cap" && i + 1 < flagsEnd && int.TryParse(args[i + 1], out var cap)) { drainCap = Math.Max(1, cap); i++; }

            // A live run of a program that opens windows would otherwise sit there drawing nothing. With
            // `--ticks` it is a test stepping the rules on purpose, and needs no note.
            if (ticks == 0 && DesktopProgram.Uses(unit)) Console.Error.WriteLine(DesktopProgram.HeadlessNote);

            if (linkedRun is { } la)
            {
                LockCommand.Record(projectDir, la.OutsideUses);
                // ONE interpreter for the whole app — one handler table and one event queue, which is
                // exactly what lets a `hear` in a capability bundle see an `emit` from the principal.
                // A relative `@WriteFile` path means the PROGRAM's folder, not the shell's — run the same
                // program from two directories and its saves used to land in two places, neither beside
                // the `.vein` that asked for them.
                var appInterp = new Interp { Ticks = ticks, FrameRate = ticks > 0 ? 0 : 60, BaseDirectory = projectDir, Args = programArgs, ErrorOutput = Console.Error, DrainCap = drainCap, ReverseHearers = reverseHearers };   // the live frame clock: see below
                appInterp
                    .Run(la.Module, Console.In, Console.Out, messaging: true);
                programExit = appInterp.ExitCode;
            }
            else
            {
                // Lower EVERY bundle before running any, and stop on a lowering error — as ▶ and an app
                // already do. Lowering and running were interleaved, so only a parse error stopped the
                // run, and a VS0344 (arguments now binding to different parameters) ran regardless.
                var lowered = new List<IrModule>();
                var uses = new List<LockEntry>();
                foreach (var bundle in unit!.Bundles)
                {
                    var lower = new Lower(diagnostics, projectDir);
                    lowered.Add(lower.LowerBundle(bundle));
                    uses.AddRange(lower.OutsideUses);
                }
                if (diagnostics.HasErrors) break;
                LockCommand.Record(projectDir, uses);

                foreach (var module in lowered)
                {
                    // A live run has a frame clock, at the 60 a second a built .exe has (BuildCommand): `each tick`
                    // ran in the .exe and never under `veinc run`, so the same program behaved differently by how
                    // it was started. With `--ticks` the run steps its own frames and needs no clock.
                    var interp = new Interp { Ticks = ticks, FrameRate = ticks > 0 ? 0 : 60, BaseDirectory = projectDir, Args = programArgs, ErrorOutput = Console.Error, DrainCap = drainCap, ReverseHearers = reverseHearers };
                    interp.Run(module, Console.In, Console.Out, messaging: true);
                    if (interp.ExitCode != 0) programExit = interp.ExitCode;
                    if (interp.Stopped) break;   // `@Quit` ends the program, not just this bundle
                }
            }
        }
        break;
    }

    case "emit":
    {
        // HIR → C# source (docs/BACKEND-CONTRACT.md §2). Separate from `build`, which publishes an exe
        // around the interpreter: these are two different products and conflating them under one verb
        // would make "did I get compiled code?" impossible to answer from the command line.
        string? outDir = null;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "-o" && i + 1 < args.Length) outDir = args[++i];
            else if (args[i].StartsWith("-o=")) outDir = args[i]["-o=".Length..];
        }
        // AN APP MANIFEST IS EMITTED AS THE ONE MODULE IT LINKS TO, exactly as `run` runs it. This used
        // to fall through `BundleLoader.Load`, which finds no `bundle` in a manifest and returns zero of
        // them — so the loop below ran zero times, `veinc emit KitDemo.app.vein` exited 0, wrote nothing
        // and said nothing. A kit-built game IS an app, so no kit-built game could be compiled at all,
        // and the interpreter's ceiling was the only ceiling such a game had.
        var linkedEmit = LinkApp(path, source, diagnostics, out reportedDiagnostics);
        var unit = linkedEmit is null ? BundleLoader.Load(path, diagnostics, editing: (path, source)) : null;
        if (diagnostics.HasErrors) break;

        var backend = new CSharpBackend();
        var toEmit = linkedEmit is { } la
            ? new[] { la.Module }
            : unit!.Bundles.Select(b => new Lower(diagnostics, projectDir).LowerBundle(b)).ToArray();

        foreach (var module in toEmit)
        {
            var result = backend.Emit(module);
            foreach (var note in result.Notes) Console.Error.WriteLine($"  note: {note}");
            foreach (var file in result.Files)
            {
                if (outDir is null) { Console.Write(file.Contents); continue; }
                Directory.CreateDirectory(outDir);
                string target = Path.Combine(outDir, file.RelativePath);
                File.WriteAllText(target, file.Contents);
                Console.Error.WriteLine($"wrote {target}");
            }
        }
        break;
    }

    case "build":
    {
        // Compile the program to a standalone console .exe (embeds the interpreter + source, then
        // `dotnet publish` self-contained). Returns the build's own exit code directly.
        string? outPath = null, rid = null;
        bool selfContained = true;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "-o" && i + 1 < args.Length) outPath = args[++i];
            else if (args[i] == "--rid" && i + 1 < args.Length) rid = args[++i];
            else if (args[i] == "--framework-dependent") selfContained = false;
        }
        return BuildCommand.Build(path, source, outPath, rid, selfContained);
    }

    case "graph":
    {
        var unit = BundleLoader.Load(path, diagnostics, editing: (path, source));
        if (!diagnostics.HasErrors)
        {
            string requestPath = args.Length > 2 ? args[2] : "/";
            foreach (var bundle in unit.Bundles)
            {
                var result = new Interp().Render(new Lower(diagnostics, projectDir).LowerBundle(bundle), requestPath);
                Console.WriteLine($"Vein First-Class graph — bundle {bundle.Name}");
                Console.WriteLine("  nodes:");
                foreach (var n in result.Nodes)
                    Console.WriteLine($"    {n.Kind,-10} {n.Name,-14} {n.Identity}");
                Console.WriteLine("  emit edges:");
                foreach (var e in result.Edges)
                    Console.WriteLine($"    {e.FromKind}.{e.FromName}  --@{e.Event}-->");
            }
        }
        break;
    }

    case "events":
    {
        var unit = BundleLoader.Load(path, diagnostics, editing: (path, source));
        if (!diagnostics.HasErrors)
        {
            var events = EventCatalog.Catalog(unit, projectDir);
            if (args.Contains("--json"))
                Console.WriteLine(JsonSerializer.Serialize(events, new JsonSerializerOptions { WriteIndented = true }));
            else
                Console.Write(EventCatalog.Render(events));
        }
        break;
    }

    // `veinc flow` — who emits what and who hears it, across every bundle the program links: the data the
    // Workbench's Flow tab draws. `--all` keeps the standard library's events (`@Print`, `@Ticked`, …).
    // `--author` draws every program under the current folder by the same author as this one — a game and
    // its tools — as the Flow tab's "Every bundle by this author" does.
    case "flow":
    {
        var flow = args.Contains("--author") && EventFlow.AuthorOf(path) is { } author
            ? EventFlow.ForAuthor(Directory.GetCurrentDirectory(), author, path)
            : EventFlow.For(path);
        if (args.Contains("--json"))
            Console.WriteLine(JsonSerializer.Serialize(flow, new JsonSerializerOptions { WriteIndented = true }));
        else
            Console.Write(flow.Render(includeStdlib: args.Contains("--all")));
        return flow.Problems.Count == 0 ? 0 : 1;
    }

    // `veinc formats` — every format the program can name (built in, Vein.Weaving, a needed bundle's, its own),
    // with an example and the looms that use it: the data the Workbench's Formats tab shows (D23).
    case "formats":
    {
        var catalog = FormatCatalog.For(path);
        if (args.Contains("--json"))
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                program = catalog.Program,
                formats = catalog.Formats.Select(f => new { f.Name, f.Group, f.File, f.Line, f.Base, f.Label, f.Example, f.Code, f.UsedBy, f.Editable }),
                looms = catalog.Looms.Select(l => new { l.Name, l.Format, l.File, l.Line, Params = l.Params.Select(p => new { p.Name, p.Type, p.Element, p.HasDefault }) }),
                catalog.Problems,
            }, new JsonSerializerOptions { WriteIndented = true }));
        else
            Console.Write(catalog.Render());
        return catalog.Problems.Count == 0 ? 0 : 1;
    }

    case "scaffold":
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: veinc scaffold <file.vein> <@Event | &Builder | $Shape | *Author.Bundle.Pub.@Event …> [--json]");
            return 2;
        }
        // The same signature the Workbench's `?` shows, as the text it would insert — for a member of this
        // file, of a needed bundle, or of any bundle by its path. A bare name tries event, builder, shape.
        var unit = BundleLoader.Load(path, diagnostics, editing: (path, source));
        if (!diagnostics.HasErrors)
        {
            var scaffold = Scaffolder.Render(unit, projectDir, args[2], path);   // the path as typed, so a suggested command can be re-run
            if (scaffold.Error is not null) { Console.Error.WriteLine(scaffold.Error); return 2; }
            Console.Write(args.Contains("--json") ? Scaffolder.Json(scaffold) + "\n" : scaffold.Text);
        }
        break;
    }

    case "symbols":
    {
        // Cross-bundle discovery: load the app + every bundle it loads, list qualified names, flag
        // collisions. `path` is the app file.
        var model = ProjectLoader.Load(path, diagnostics);
        if (args.Contains("--json"))
        {
            var payload = new
            {
                app = model.AppName,
                collisions = model.Collisions,
                starts = model.Starts.Select(b => new
                {
                    author = b.Author, bundle = b.Bundle, @event = b.Event,
                    fields = b.Fields.Select(f => new { name = f.Name, type = f.Type, required = f.Required })
                }),
                symbols = model.Symbols.Select(s => new
                {
                    qualified = s.QualifiedName,
                    author = s.Author, bundle = s.Bundle, publicator = s.Publicator,
                    kind = s.Kind.ToString(), name = s.Name
                })
            };
            Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        else Console.Write(model.Render());
        break;
    }

    case "exec":
    {
        // The derived execution model: when each trigger block runs, what identity state it touches, and
        // which blocks may run concurrently. Static analysis only — nothing is executed.
        var unit = BundleLoader.Load(path, diagnostics, editing: (path, source));
        if (!diagnostics.HasErrors)
        {
            var model = ExecutionModel.Analyze(unit);
            if (model is null) Console.Error.WriteLine("no bundle in file");
            else if (args.Contains("--json"))
                Console.WriteLine(JsonSerializer.Serialize(ExecutionReport.Json(model),
                    new JsonSerializerOptions { WriteIndented = true }));
            else
                Console.Write(ExecutionReport.Render(model, ascii: args.Contains("--ascii")));
        }
        break;
    }

    default:
        Console.Error.WriteLine($"unknown command: {command}");
        return 2;
}

foreach (var d in diagnostics.Items.Skip(reportedDiagnostics)) Console.Error.WriteLine(d);
return diagnostics.HasErrors ? 1 : programExit;

static string Display(Token t) =>
    t.Kind == TokenKind.Term ? "" :
    t.Value is not null ? $"{t.Text}  = {t.Value}" : t.Text;

// `--ticks N` / `--ticks=N`: frames of the ECS clock to advance after boot. Null when args[i] is not it.
static int? Ticks(string[] args, ref int i)
{
    string? n = args[i] == "--ticks" && i + 1 < args.Length ? args[++i]
              : args[i].StartsWith("--ticks=") ? args[i]["--ticks=".Length..] : null;
    return n is not null && int.TryParse(n, out var v) ? v : null;
}

// Coerce a `--set k=v` value to int/bool where it parses, else keep the string.
static object? Coerce(string v) =>
    long.TryParse(v, out var l) ? l : bool.TryParse(v, out var b) ? b : v;
