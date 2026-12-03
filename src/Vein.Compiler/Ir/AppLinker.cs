using Vein.Compiler.Diagnostics;
using Vein.Compiler.Lexing;
using Vein.Compiler.Parsing;
using Vein.Compiler.Project;

namespace Vein.Compiler.Ir;

/// Link an `app` manifest into ONE runnable module — the step that turns a list of bundles into a
/// program (docs/RUNTIME.md §5).
///
/// The shape it implements: an app has a **principal** bundle — the first `load`, which the scaffolder
/// has always marked "★ your principal bundle" — and that bundle's `start` is the app's single boot
/// event. Every other loaded bundle contributes its shards to the same runtime without booting: they are
/// capabilities, and a capability reacts rather than starts. Add a bundle, gain its reactions.
///
/// One runtime is the whole point. Before this, `veinc run` gave each bundle its own [Interp] — its own
/// handler table and its own event queue — so a `hear` in one bundle could never see an `emit` from
/// another, and three bundles were three programs that happened to share a file. Linking merges them, so
/// there is one queue, and an event propagates across bundle boundaries exactly as it does inside one.
///
/// Events unify BY NAME, which is what makes that work: `emit @Ready` in the principal reaches
/// `hear @Ready` in a capability bundle because the runtime has always matched on the bare event name
/// (a qualified `*A.B.@Ready` keeps its qualifier only for tooling). The same property is the hazard, so
/// two bundles declaring one event name with different fields is reported rather than silently unified.
public static class AppLinker
{
    /// A linked app: the merged module, plus who the principal was and what got folded in — the CLI
    /// prints these so "which bundles are actually running" is never a guess.
    public sealed record LinkedApp(
        IrModule Module,
        string AppName,
        string Principal,
        IReadOnlyList<string> Bundles,
        IReadOnlyDictionary<string, object?> BootOverrides)
    {
        /// The subset of `Bundles` that arrived through a `need` rather than a `load` line — so the
        /// linker's report can say which kits a manifest never had to mention.
        public IReadOnlyList<string> Needed { get; init; } = Array.Empty<string>();

        /// What the app's own bundles used from `bundles/`, as `vein.lock` lines — one lock per project.
        /// A kit linked from `bundles/` contributes nothing: its calls into another kit are its own.
        public IReadOnlyList<LockEntry> OutsideUses { get; init; } = Array.Empty<LockEntry>();

        /// Each bundle as it was lowered, BEFORE the merge, principal first. The merge qualifies a
        /// repeated shard name and forgets which bundle a shard came from; a tool drawing the app
        /// (`Tooling/EventFlow`) needs both.
        public IReadOnlyList<LinkedPart> Parts { get; init; } = Array.Empty<LinkedPart>();
    }

    /// One linked bundle: its own module, the file it was read from, and where its emits sit.
    public sealed record LinkedPart(BundleDecl Decl, string File, IrModule Module,
                                    IReadOnlyList<Lower.FlowSite> Sites, bool Needed)
    {
        /// Its looms and formats as checked (D23) — what the Formats tab and `veinc formats` show.
        public IReadOnlyList<LoomInfo> Looms { get; init; } = Array.Empty<LoomInfo>();
        public IReadOnlyList<FormatInfo> Formats { get; init; } = Array.Empty<FormatInfo>();
    }

    /// Link `appFilePath` if it is an app manifest. Returns null when the file declares no `app`, so the
    /// caller can fall through to its ordinary single-bundle path.
    public static LinkedApp? Link(string appFilePath, string source, DiagnosticBag diag)
    {
        // Probe on a THROWAWAY bag. Deciding "is this an app?" costs a parse, and the caller parses the
        // file again on the non-app path — so reporting into the real bag here would print every parse
        // error of every ordinary bundle twice.
        var probe = new DiagnosticBag();
        var unit = ParseUnit(appFilePath, source, probe);
        var app = unit.Apps.FirstOrDefault();
        if (app is null) return null;

        // It IS an app: this is the only place the manifest gets parsed, so its diagnostics are real.
        diag.AddRange(probe.Items);

        var span = app.Span;
        string baseDir = Path.GetDirectoryName(Path.GetFullPath(appFilePath)) ?? ".";

        // Which bundles, and in what order, is AppResolver's answer — the same one the editor's project
        // model reads, so what runs and what is shown cannot disagree. Inline bundles, then each `load`,
        // then everything they `need`, transitively; the principal is the first.
        var resolved = AppResolver.Resolve(app, unit, appFilePath, diag);

        if (resolved.Count == 0)
        {
            diag.Error("VS0334", $"app '{app.Name}' links no bundles — nothing to run.", span);
            return null;
        }

        // ONE LOWER PER BUNDLE. A single instance across the loop carried `_needed`, `_aliases` and
        // `_imported` from each bundle into the next — so a bundle that was VS0234 on its own compiled
        // and ran when linked after one that said `need "Vein.Console"`, and the first bundle's
        // imported functions were re-emitted into every later module, colliding in Merge as a VS0333
        // about a function neither declared. Whether a program is valid cannot depend on what was
        // loaded before it. The index behind a Lower is cached, so a fresh one costs nothing.
        var modules = new List<(string Name, IrModule Module, AppLoad? Load)>();
        var uses = new List<LockEntry>();
        var parts = new List<LinkedPart>();
        var payloadWriters = new List<(string Bundle, string Event, string Field, string Shard, SourceSpan At)>();
        foreach (var r in resolved)
        {
            var lower = new Lower(diag, baseDir);
            var module = lower.LowerBundle(r.Bundle);
            modules.Add((r.Bundle.Name, module, r.Load));
            uses.AddRange(lower.OutsideUses);
            parts.Add(new LinkedPart(r.Bundle, r.File, module, lower.FlowSites, r.Needed) { Looms = lower.Looms, Formats = lower.Formats });
            payloadWriters.AddRange(lower.PayloadWriters.Select(w => (r.Bundle.Name, w.Event, w.Field, w.Shard, w.At)));
        }

        // D33: every hear's round — a bundle after what it needs, then the `order` lists — stamped BEFORE the merge,
        // which forgets which bundle a shard came from.
        var keys = resolved.Select(r => (r.Bundle.Author ?? "local") + "." + r.Bundle.Name).ToList();
        var stamped = HearRounds.Link(resolved.Select((r, i) => (keys[i], modules[i].Module,
                (IReadOnlyList<string>)r.Bundle.Members.OfType<NeedDecl>().Select(n => n.Key).ToList())).ToList(),
            diag, OrderFile.Load(baseDir));
        for (int i = 0; i < modules.Count; i++)
        {
            modules[i] = (modules[i].Name, stamped[i], modules[i].Load);
            parts[i] = parts[i] with { Module = stamped[i] };
        }
        int RoundOf(string bundle, string shard, string ev)
        {
            int i = modules.FindIndex(m => m.Name == bundle);
            var s = i < 0 ? null : stamped[i].Shards.FirstOrDefault(x => HearRounds.KeyOf(x) == keys[i] + "." + shard);
            return s?.Methods.FirstOrDefault(m => HearRounds.HeardEvent(m) == ev) is { } h ? HearRounds.RoundOf(h.Attrs) : 0;
        }

        var principal = modules[0];
        var merged = Merge(app.Name, modules, principal.Name, diag, span);
        CheckPayloadWritersAcrossBundles(merged, payloadWriters, RoundOf, diag);
        var overrides = BootOverrides(principal.Load, diag, span);

        return new LinkedApp(merged, app.Name, principal.Name,
                             modules.Select(m => m.Name).ToList(), overrides)
        {
            Needed = resolved.Where(r => r.Needed).Select(r => r.Bundle.Name).ToList(),
            OutsideUses = uses,
            Parts = parts,
        };
    }

    /// RULES 18 — a `need` LINKS — for a single bundle, not only inside a manifest. A bundle that needs a
    /// bundle INSTALLED beside it (its project's `bundles/`, or a library a host supplies) is linked as the
    /// principal of an implicit `app <Name> { load "<it>" }`, so the needed bundles' shards run, as they
    /// would in a manifest. Without this, `need "kit.Cameras"` from a game's one file imported the camera
    /// library's shapes and left its behaviour — its shards — behind.
    ///
    /// Null when the file is itself a manifest, declares no bundle, or needs nothing installed (the stdlib
    /// declares no shards): the caller then compiles it alone, exactly as before. The bundle is read from
    /// DISK by the manifest's `load`, so this is for running; an editor's unsaved text is checked unlinked.
    public static LinkedApp? LinkNeeds(string bundlePath, string source, DiagnosticBag diag)
    {
        var unit = ParseUnit(bundlePath, source, new DiagnosticBag());
        if (unit.Apps.Count > 0 || unit.Bundles.Count != 1) return null;

        string full = Path.GetFullPath(bundlePath);
        string dir = Path.GetDirectoryName(full) ?? ".";
        var installed = BundleIndex.For(dir).Installed;
        var bundle = unit.Bundles[0];
        if (!bundle.Members.OfType<NeedDecl>().Any(n => installed.Contains(n.Key))) return null;

        // Named after the bundle, as a hand-written manifest would be (`app KitDemo { load "KitDemo.vein" }`).
        string manifest = Path.Combine(dir, Path.GetFileNameWithoutExtension(full) + ".implicit.app.vein");
        return Link(manifest, $"app {bundle.Name} {{ load \"{Path.GetFileName(full)}\" }}", diag);
    }

    /// VS0409 for hearers that only meet in an app: a payload field with no fold, written by hearers in different
    /// bundles. Each bundle already said it for its own hearers; what is left is what the link brought together —
    /// in a project of several bundles, the collisions nobody can see from one file. (A SHAPE field written by two
    /// shards is found while the program runs instead — WriteClash — since only then is it known whether the two
    /// writes reach one identity.)
    private static void CheckPayloadWritersAcrossBundles(
        IrModule merged, IReadOnlyList<(string Bundle, string Event, string Field, string Shard, SourceSpan At)> payloadWriters,
        Func<string, string, string, int> roundOf, DiagnosticBag diag)
    {
        // A payload's folds are its declaration's: the event as the merge kept it, by its bare name.
        var folds = merged.Types.Where(t => t.Kind == IrTypeKind.Message)
                                .GroupBy(t => t.Name[(t.Name.LastIndexOf('.') + 1)..], StringComparer.Ordinal)
                                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        // D33: writers meet only inside one round; in different rounds the later one reads the earlier one's result.
        foreach (var g in payloadWriters.GroupBy(w => (w.Event, w.Field, Round: roundOf(w.Bundle, w.Shard, w.Event))))
        {
            var writers = g.GroupBy(w => (w.Bundle, w.Shard)).Select(x => x.First()).ToList();
            if (writers.Select(w => w.Bundle).Distinct().Count() < 2) continue;
            if (folds.GetValueOrDefault(g.Key.Event)?.Fields.FirstOrDefault(f => f.Name == g.Key.Field)?.Fold is not FoldReducer.Only) continue;
            var (a, b) = (writers[0], writers.First(w => w.Bundle != writers[0].Bundle));
            diag.Warning("VS0409", $"`@{g.Key.Event}.{g.Key.Field}` has no fold and is written by {a.Bundle}.{a.Shard} and {b.Bundle}.{b.Shard}" +
                (writers.Count > 2 ? $" (and {writers.Count - 2} more)" : "") + ", in different bundles: two different values there are a " +
                $"conflict, and the field keeps what was sent. Give it a fold — `{g.Key.Field}: … folds sum`, `folds join \", \"`, " +
                "`folds append` — or let one shard write it.", b.At);
        }
    }

    /// Fold every module into one. Types dedupe by name; shards and functions accumulate; only the
    /// principal's `start` survives.
    private static IrModule Merge(
        string appName,
        IReadOnlyList<(string Name, IrModule Module, AppLoad? Load)> modules,
        string principal, DiagnosticBag diag, SourceSpan span)
    {
        // KEYED BY NAME **AND KIND**. `$Switch` and `#Switch` are different things — different keyword,
        // different sigil — and RULES 14e says a shape and a mark may share a name. Keyed by name
        // alone, a module's own Component and Tag collided with each other, so linking a bundle
        // produced `'Switch' is declared differently in bundles 'Solo' and 'Solo'`: one bundle,
        // compared against itself, over two declarations that were never meant to unify.
        //
        // `Interp.Setup` and `EntityStore.Declare` both already draw this line, and `Lower` learned it
        // once too — its tag loop skips a name that a Component holds, under a comment about a shape
        // swallowing a mark. The linker was the last place still deduping on the name.
        var types = new Dictionary<(string Name, IrTypeKind Kind), (IrType Type, string Owner)>();
        var funcs = new Dictionary<string, (IrFunction Fn, string Owner)>(StringComparer.Ordinal);
        var shards = new List<IrShard>();
        var typeOrder = new List<(string Name, IrTypeKind Kind)>();
        var funcOrder = new List<string>();

        // A shard name repeated across bundles is ordinary — `Boot` is an obvious name for anyone to
        // pick — so names are qualified rather than rejected. It also makes the provenance log and
        // `veinc graph` say which bundle a reaction came from, which is most of what you want when
        // watching an event cross a boundary.
        var shardNames = modules.SelectMany(m => m.Module.Shards.Select(s => s.Name)).ToList();
        var duplicated = shardNames.GroupBy(n => n, StringComparer.Ordinal)
                                   .Where(g => g.Count() > 1).Select(g => g.Key)
                                   .ToHashSet(StringComparer.Ordinal);

        // A FUNCTION IS ITS BUNDLE'S OWN, as a shard is. Only `shared` crosses a bundle boundary (RULES 17),
        // and another bundle reaches a shared function through a copy it imported under a collision-proof
        // name (`Vein_Console_Io_print`), never by the bare one — so a bare name two bundles both declare is
        // two functions. The table below was keyed by that name and kept the first: with a `fn twice` in each
        // of two bundles, the second bundle's `twice(3)` ran the first's body, and VS0333 told the author to
        // rename; with a `shard Boot { fn label() … }` in each (both lowered `Boot__label`) the first bundle's
        // shard printed the SECOND's label, and nothing was reported at all. A repeated name is qualified
        // per bundle, as a repeated shard name is, and each bundle's calls are rewritten to its own.
        var repeatedFns = modules.SelectMany(m => OwnCallables(m.Module))
                                 .GroupBy(n => n, StringComparer.Ordinal)
                                 .Where(g => g.Count() > 1).Select(g => g.Key)
                                 .ToHashSet(StringComparer.Ordinal);
        modules = modules.Select(m => (m.Name, CallRename.Apply(m.Module,
                              OwnCallables(m.Module).Where(repeatedFns.Contains)
                                                    .ToDictionary(n => n, n => m.Name + "." + n, StringComparer.Ordinal),
                              f => ImportOrigin(f) is null, IsCallable), m.Load)).ToList();

        // A MARK A BUNDLE KEEPS FOR ITSELF IS ITS OWN (D32 stage 2). One that is `shared`, or standard (`#Gameplay`,
        // `#Dead` — Vocabulary.StandardMarks), is the app's one mark by its bare name, as before. A private one that
        // another linked bundle also names is qualified in its own bundle (`Weather.Frozen`), so the valley's
        // `#Frozen` and the wild mod's stop being one mark that either can unmark (VeinColony FRICTION F8). Only a
        // colliding name moves, as with functions: a mark no other bundle names keeps its spelling, so hosts and
        // diagnostics see what the author wrote.
        // By position, not name: two authors may each have a bundle `Combat` (their own marks stay apart too, so the
        // second takes its place in the list as well as its name).
        var tagsOf = modules.Select(m => m.Module.Types.Where(t => t.Kind == IrTypeKind.Tag).Select(t => t.Name)
                                          .ToHashSet(StringComparer.Ordinal)).ToList();
        modules = modules.Select((m, i) =>
        {
            bool twin = modules.Where((o, j) => j < i && o.Name == m.Name).Any();
            string prefix = twin ? m.Name + "_" + i : m.Name;
            var renames = m.Module.PrivateMarks
                .Where(mark => tagsOf.Where((_, j) => j != i).Any(o => o.Contains(mark)))
                .ToDictionary(mark => mark, mark => prefix + "." + mark, StringComparer.Ordinal);
            return renames.Count == 0 ? m : (m.Name, MarkRename.Apply(m.Module, renames), m.Load);
        }).ToList();

        foreach (var (name, module, _) in modules)
        {
            foreach (var t in module.Types)
            {
                if (types.TryGetValue((t.Name, t.Kind), out var seen))
                {
                    // AN IMPORTED COPY IS NOT A SECOND DECLARATION. A bundle that only `hear`s another's
                    // shared event carries a stand-in payload type so its handler can be typed, and the
                    // real declaration is in the bundle being heard. Comparing the two reported the
                    // LISTENER as having re-declared an event it never wrote, and a game hearing five
                    // kits got one error per kit. The real declaration always wins, in either order.
                    bool seenImported = IsImportedCopy(seen.Type);
                    bool nowImported = IsImportedCopy(t);

                    if (seenImported && !nowImported) types[(t.Name, t.Kind)] = (t, name);   // real replaces stand-in
                    if (seenImported || nowImported) continue;                               // never a clash

                    // AN EVENT IS MATCHED BY FIELD NAME, not position (RULES 20a: an event gaining a field is
                    // something no call can feel), and two declarations of one reach the link only when the
                    // runtime knows it by its bare name — the standard library's, and the runtime's own. There
                    // is one such event however many bundles declare it: Console's `@Send { to, text }` and
                    // Net's `@Send { to, text, fast = false }` are the same `@Send` `Interp.Drain` routes, and
                    // demanding identical field lists refused the standard library's own manifest (VS0332).
                    // So they unify into one carrying every field either declares — when the fields both
                    // have agree in type AND default, and every field only one has carries a default, which
                    // is what the other side's emits, leaving it out, will carry.
                    if (t.Kind == IrTypeKind.Message)
                    {
                        if (UnifyEvent(seen.Type, seen.Owner, t, name, out var union) is { } why)
                            diag.Error("VS0332",
                                $"event '@{t.Name}' is declared differently in bundles '{seen.Owner}' and '{name}': {why}. " +
                                "Both name ONE event in this app, so they must agree on every field they share, and a " +
                                "field only one of them declares needs a default — the other bundle's emits leave it " +
                                "out. Make the fields agree, or give the extra field a default.",
                                span);
                        else types[(t.Name, t.Kind)] = (union, seen.Owner);
                        continue;
                    }

                    // Unifying is deliberate — it is how a capability bundle hears the principal's
                    // events. Unifying two DIFFERENT declarations is not; that is a name clash wearing
                    // the costume of a shared vocabulary, and it would bind handlers to a payload whose
                    // fields they do not have.
                    // AN ERROR. It used to warn and link `seen.Owner`'s version, which means one bundle
                    // silently won and the other's shards read fields that are not on the component they
                    // were handed. Nothing about that is recoverable at runtime, and "the app links the
                    // first one" is a coin toss decided by module order — so the app does not link.
                    //
                    // D32 rule 3, ADDITIVE: a shape grows by fields added at the END, each with a default, so a
                    // bundle built against `$Health` v1 links with one built against v2 — the wider declaration is
                    // the app's, and v1's code, which never names the new field, gets its default.
                    if (WiderShape(seen.Type, t) is { } wider)
                        types[(t.Name, t.Kind)] = (wider, seen.Owner);
                    else
                        diag.Error("VS0332",
                            $"'{t.Name}' is declared differently in bundles '{seen.Owner}' and '{name}'. " +
                            "Unifying by name is deliberate — it is how a capability bundle sees the " +
                            "principal's data — but these two disagree, so one bundle's shards would read " +
                            "fields the component does not have. Rename one, give them matching fields, or grow " +
                            "one by adding fields at the end, each with a default (D32).",
                            span);
                    continue;
                }
                types[(t.Name, t.Kind)] = (t, name);
                typeOrder.Add((t.Name, t.Kind));
            }

            foreach (var f in module.Functions)
            {
                if (funcs.TryGetValue(f.Name, out var seen))
                {
                    // The same EXTERNAL declaration, imported by two bundles — `use Console` in both,
                    // and each carries its own `Vein_Console_Io_print`. One thing, not two; keep the
                    // first and say nothing.
                    if (ImportOrigin(f) is { } origin && ImportOrigin(seen.Fn) == origin) continue;

                    // Two real declarations of one name were qualified per bundle above, so nothing reaches
                    // here but an imported copy and a declaration that happen to share a spelling.
                    diag.Warning("VS0333",
                        $"function '{f.Name}' is declared in both '{seen.Owner}' and '{name}'; " +
                        $"the app links '{seen.Owner}'s. Qualify the call or rename one.", span);
                    continue;
                }
                funcs[f.Name] = (f, name);
                funcOrder.Add(f.Name);
            }

            foreach (var s in module.Shards)
                shards.Add(duplicated.Contains(s.Name) ? s with { Name = name + "." + s.Name } : s);

            // A capability bundle may legitimately declare a `start` — it is how that bundle runs on its
            // own. Composed into an app it does not fire, and saying so is the difference between a
            // documented rule and a mystery about why a bundle's boot code never ran.
            if (module.Start is not null && !string.Equals(name, principal, StringComparison.Ordinal))
                diag.Warning("VS0331",
                    $"bundle '{name}' declares `start @{module.Start.Event}`, which does NOT fire in app " +
                    $"'{appName}' — only the principal bundle '{principal}' boots. Its shards still run, " +
                    $"reacting to events others emit.", span);
        }

        // `audience not *you.Billing.!Invoicer` names another bundle's shard, which no single bundle's
        // compile can see — so this is the first place a misspelt one CAN be caught. Unchecked, it is the
        // silent kind of wrong: an excluded shard that matches nothing excludes nothing (D19).
        var keys = shards.Select(s => s.Attrs.FirstOrDefault(a => a.Name == "key")?.Args.FirstOrDefault() as string)
                         .OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var (name, module, load) in modules)
            foreach (var m in module.Shards.SelectMany(s => s.Methods))
                if (m.Attrs.FirstOrDefault(a => a.Name == "audience") is { Args.Count: 6 } aud)
                    foreach (var key in ((IReadOnlyList<string>)aud.Args[4]!).Concat((IReadOnlyList<string>)aud.Args[5]!))
                        if (!keys.Contains(key))
                            diag.Warning("VS0353",
                                $"bundle '{name}' names shard `{key}` in an `audience`, but no bundle in app " +
                                $"'{appName}' declares it — so it never matches. Check the spelling, or `load` " +
                                "the bundle that declares it.", load?.Span ?? span);

        var principalModule = modules.First(m => string.Equals(m.Name, principal, StringComparison.Ordinal)).Module;

        // THE HIERARCHY, WHEN ITS HALVES COME FROM TWO BUNDLES (RULES 13c). A game positions, a kit parents:
        // each bundle alone has one of `$Position` and `$Parent`, so neither lowering implied `$World`, and the
        // linked program — which has both — composed nothing. The same rule Lower applies to one bundle.
        var linkedTypes = typeOrder.Select(n => types[n].Type).ToList();
        if (Lower.ImpliedWorld(linkedTypes) is { } world) linkedTypes.Add(world);

        return new IrModule(
            appName,
            linkedTypes,
            funcOrder.Select(n => funcs[n].Fn).ToList(),
            shards)
        { Start = principalModule.Start };
    }

    /// The names a bundle declares that a call reaches by bare name: its own `fn`s and `SF`s — not the copies
    /// it imported, which are another bundle's under a collision-proof name — and its shard-local ones
    /// (`Boot__label`), which the runtime keeps in the same flat table (`Interp.Setup`).
    private static IEnumerable<string> OwnCallables(IrModule module) =>
        module.Functions.Where(f => ImportOrigin(f) is null).Select(f => f.Name)
              .Concat(module.Shards.SelectMany(s => s.Methods).Where(IsCallable).Select(m => m.Name))
              .Distinct(StringComparer.Ordinal);

    /// `Interp.Setup`'s rule for a shard method that is a function rather than a `hear` or a schedule block.
    private static bool IsCallable(IrFunction method) =>
        method.Attrs.Any(a => a.Name == "sf") || method.Return.Name != "void";

    /// Two declarations of one event as ONE: every field of the first, then each field only the second has.
    /// Null when they are one event; otherwise the reason they are not — a field both declare with another
    /// type or another default (the union has ONE default, so one side's emits would silently carry the
    /// other's), or a field only one declares with no default (the other's emits leave it out, and a handler
    /// reading it would get whatever the emitter happened to have in scope by that name).
    private static string? UnifyEvent(IrType seen, string seenOwner, IrType now, string nowOwner, out IrType union)
    {
        union = seen;
        var fields = seen.Fields.ToList();
        foreach (var f in now.Fields)
        {
            int at = fields.FindIndex(x => string.Equals(x.Name, f.Name, StringComparison.Ordinal));
            if (at < 0)
            {
                if (f.Default is null) return $"`{f.Name}` is only in {nowOwner}'s, and has no default";
                fields.Add(f);
                continue;
            }
            var mine = fields[at];
            if (!string.Equals(mine.Type.ToString(), f.Type.ToString(), StringComparison.Ordinal))
                return $"`{f.Name}` is {mine.Type} in {seenOwner}'s and {f.Type} in {nowOwner}'s";
            string? a = mine.Default is null ? null : IrPrinter.Expr(mine.Default);
            string? b = f.Default is null ? null : IrPrinter.Expr(f.Default);
            if (!string.Equals(a, b, StringComparison.Ordinal))
                return $"`{f.Name}` defaults to {a ?? "nothing"} in {seenOwner}'s and to {b ?? "nothing"} in {nowOwner}'s";
        }
        foreach (var f in seen.Fields)
            if (f.Default is null && !now.Fields.Any(x => string.Equals(x.Name, f.Name, StringComparison.Ordinal)))
                return $"`{f.Name}` is only in {seenOwner}'s, and has no default";

        union = seen with { Fields = fields };
        return null;
    }

    /// A stand-in payload type `Lower` emitted so a `hear` could be typed against another bundle's
    /// shared event — not a declaration this bundle wrote. `Lower.ImportedEvent` tags these.
    private static bool IsImportedCopy(IrType t) => t.Attrs.Any(a => a.Name == "imported");

    /// The qualified key an imported function was lowered from; null for one the bundle declared.
    private static string? ImportOrigin(IrFunction f) =>
        f.Attrs.FirstOrDefault(a => a.Name == "imported")?.Args.FirstOrDefault() as string;

    /// D32 rule 3: the declaration both bundles can live with, or null. One must be the other's fields in order —
    /// the same names and types, as SameShape compares them — followed by fields of its own, each with a default.
    /// Positional `bring` and attach bind fields in order, which is why the new ones go at the end, never between.
    /// It only relaxes VS0332: what linked before links the same.
    internal static IrType? WiderShape(IrType a, IrType b)
    {
        if (SameShape(a, b)) return a;
        var (narrow, wide) = a.Fields.Count <= b.Fields.Count ? (a, b) : (b, a);
        for (int i = 0; i < narrow.Fields.Count; i++)
            if (!string.Equals(narrow.Fields[i].Name, wide.Fields[i].Name, StringComparison.Ordinal)
                || !string.Equals(narrow.Fields[i].Type.Name, wide.Fields[i].Type.Name, StringComparison.Ordinal))
                return null;
        return wide.Fields.Skip(narrow.Fields.Count).All(f => f.Default is not null) ? wide : null;
    }

    /// Two declarations of one shape (or mark) are interchangeable when they carry the same fields in the
    /// same order with the same types — the only thing a component read actually depends on. Events are
    /// matched by field name instead (UnifyEvent).
    private static bool SameShape(IrType a, IrType b)
    {
        if (a.Fields.Count != b.Fields.Count) return false;
        for (int i = 0; i < a.Fields.Count; i++)
            if (!string.Equals(a.Fields[i].Name, b.Fields[i].Name, StringComparison.Ordinal) ||
                !string.Equals(a.Fields[i].Type.Name, b.Fields[i].Type.Name, StringComparison.Ordinal))
                return false;
        return true;
    }

    /// A load-site `start { … }` override (RUNTIME.md §3) becomes boot INPUTS, which is the mechanism
    /// `--set` already uses: FireBoot lays inputs over the start payload's named fields. Reusing it means
    /// the override needs no second code path and behaves identically to the CLI flag.
    private static IReadOnlyDictionary<string, object?> BootOverrides(
        AppLoad? load, DiagnosticBag diag, SourceSpan span)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (load is null || !load.HasStart) return result;

        if (load.Fill)
            diag.Error("VS0347", Lower.SavedQuestion("boot fields"), load.FillAt ?? load.Span);

        foreach (var f in load.Overrides)
        {
            // Literals only. An override is written at the composition site, where there is no shard, no
            // entity and no event in scope — so anything that needs evaluating has nothing to evaluate
            // against. Refusing it beats silently binding it to nothing.
            if (f.Value is LiteralExpr lit) result[f.Name] = lit.Value;
            else diag.Warning("VS0335",
                $"load-site start override '{f.Name}' is not a literal and was ignored; " +
                $"a composition-site override has no shard or event in scope to evaluate against.", span);
        }
        return result;
    }

    private static CompilationUnit ParseUnit(string file, string source, DiagnosticBag diag)
    {
        if (VssFile.TryParse(file, source, diag) is { } composition) return composition;   // D39
        var tokens = new Lexer(source, Path.GetFileName(file), diag).Tokenize();
        return new Parser(tokens, diag).ParseUnit();
    }
}
