using Vein.Compiler.Diagnostics;
using Vein.Compiler.Lexing;
using Vein.Compiler.Parsing;
using Vein.Compiler.Project;

namespace Vein.Compiler.Ir;

/// Lowers the AST (docs/LANGUAGE.md) into the HIR (docs/IR-SPEC.md), folding in the IOP desugaring
/// (docs/DIALECTS.md §1): shape→component type, chance→if, mark/emit/destroy→runtime calls,
/// each tick/settled→shard methods that iterate the query, folds→field metadata.
///
/// This is the "source → IR" transform. Name/type *resolution* is a later pass; here we produce a
/// structurally complete IR.
public sealed partial class Lower
{
    private readonly DiagnosticBag _diag;
    private readonly SortedSet<string> _tags = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BuilderDecl> _builders = new(StringComparer.Ordinal);

    /// This bundle's formats (D23) — main file, publicators and `formats/` — by name.
    private readonly Dictionary<string, FormatDecl> _formats = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<FieldDecl>> _shapeFields = new(StringComparer.Ordinal);

    /// The declarations behind `_shapeFields`, for tooling that shows a shape's doc as well as its fields.
    private readonly Dictionary<string, ShapeDecl> _shapeDecls = new(StringComparer.Ordinal);

    /// The marks a shape brings with it — `shape $GameCamera { zoom: float, #CameraFollow }`.
    ///
    /// Held for shapes DECLARED here and for ones resolved through `use`, because the desugar below runs
    /// wherever the shape is attached and the declaring bundle is usually not this one.
    private readonly Dictionary<string, List<string>> _shapeMarks = new(StringComparer.Ordinal);

    /// Enum cases by the enum's BARE name — `State` → Kickoff, Play, Over — whether it was declared at
    /// bundle level or inside a shape, because both are written `State.Kickoff` at the use site.
    private readonly Dictionary<string, IReadOnlyList<string>> _enums = new(StringComparer.Ordinal);

    // Shared functions pulled in from another bundle by a qualified call, keyed by their mangled name.
    // Appended to the module so the interpreter can dispatch them like any local function.
    private readonly Dictionary<string, IrFunction> _imported = new(StringComparer.Ordinal);

    // The `target … as <bind>` names currently in scope. A reference to one of these is the identity
    // (`IrSelfRef`), not a local — see the NameExpr cases in LowerExpr. A stack, because targets nest.
    private readonly List<string> _targetBinds = new();

    /// `projectDir` anchors cross-bundle resolution: the standard library plus this project's installed
    /// `bundles/`. Null falls back to the ambient BundleSearch scope, then the CWD — which finds the
    /// stdlib but never a user project, so pass it wherever the source file's location is known.
    public Lower(DiagnosticBag diagnostics, string? projectDir = null)
    {
        _diag = diagnostics;
        _projectDir = projectDir;
    }

    private readonly string? _projectDir;

    private BundleIndex Index => _index ??= BundleIndex.For(_projectDir);
    private BundleIndex? _index;

    private bool IsTargetBind(string name) => _targetBinds.Contains(name, StringComparer.Ordinal);

    private TargetScope BindTarget(string bind) => new(_targetBinds, bind);

    /// Pops the binding when the target body is done lowering.
    private readonly struct TargetScope : IDisposable
    {
        private readonly List<string> _binds;
        public TargetScope(List<string> binds, string bind) { _binds = binds; binds.Add(bind); }
        public void Dispose() => _binds.RemoveAt(_binds.Count - 1);
    }

    private static readonly string[] OutputFields = { "markup", "code", "css", "line" };

    /// The built-in type names — what VS0392 accepts before it looks at declarations, and how VS0241 tells
    /// `int i = 0` (a C-style declaration this language does not have) from an ordinary stray identifier.
    ///
    /// Two of them name what `fromJson` gives back, whose shape the source does not say, so nothing about
    /// either is checked: `dictionary` is a parsed object — RULES 24b's own word for it, the counterpart of
    /// `list` for a parsed array — and `json` is a value whose kind the data decides (an object, a list, text,
    /// a number, a bool or nothing). Vein Cards needed both and the language named neither, so it wrote them
    /// anyway and nothing objected (VEIN_REPORT #13); they are the words it chose, 365 and 46 times.
    private static readonly HashSet<string> TypeNames = new(StringComparer.Ordinal)
        { "int", "float", "string", "bool", "percent", "void", "Entity", "Mark", "list", "map", "dictionary", "json" };

    /// `Author.Bundle` of the bundle being lowered — the first two segments of every event key it owns.
    ///
    /// AN EVENT IS IDENTIFIED BY WHERE IT COMES FROM, not by its name alone. Two authors both calling
    /// an event `@Dispatch` is not a mistake either of them made, and a queue keyed on the bare name
    /// makes them one event: matching payloads silently merge, differing ones are VS0332 and the app
    /// refuses to link at all. Neither is tolerable once a program is built from bundles written by
    /// people who have never met — which is the direction this language is going.
    ///
    /// So the routing key is `Author.Bundle.Name`. The publicator is deliberately NOT in it: it is a
    /// grouping inside a bundle, a bundle cannot declare one event name twice (VS0320), and leaving it
    /// out is what makes the local spelling and the imported `*A.B.P.@Name` spelling agree on one key.
    private string _ownerKey = "local";

    /// <summary>Where one `emit` sits, and which unit of work it is in.</summary>
    /// <remarks>
    /// For tooling that draws the event flow (`Tooling/EventFlow`). The IR keeps a unit's file and line
    /// (`@at`) and nothing at all on an emit, and putting a span on `Emit` would change every golden IR
    /// file for a fact only an editor reads. `Unit` is `Shard:index` for a shard member — its index in
    /// `IrShard.Methods` — and `fn:Name` for a function, named as the IR names it.
    /// </remarks>
    public sealed record FlowSite(string Unit, string Event, SourceSpan Span);

    /// Every emit this bundle lowered, in the order lowered. Read after `LowerBundle`.
    public IReadOnlyList<FlowSite> FlowSites => _flowSites;
    private readonly List<FlowSite> _flowSites = new();
    private string _unit = "";
    private void NoteEmit(string key, SourceSpan span) => _flowSites.Add(new FlowSite(_unit, key, span));

    /// Every shard, ShardView and bridge this bundle declares, by name → the kinds that use it. A name
    /// can be both a shard and a bridge (VS0320 keys them apart), which `mute` reports as VS0351.
    private readonly Dictionary<string, List<string>> _shardKinds = new(StringComparer.Ordinal);

    /// While an imported `fn`/`SF` is lowered: `Author.Bundle` of the bundle that wrote it. A `mute` in
    /// its body names a shard of THAT bundle, not of the one importing it.
    private string? _importOwner;

    /// Marks a shard of this bundle can carry: declared on it (`shard P #Gameplay`), given by a
    /// `mark !S #M`, or named by an `audience` — what VS0354 checks a `mute #M` against.
    private readonly HashSet<string> _shardMarks = new(StringComparer.Ordinal);

    /// Every `mute #M` / `unmute #M`, checked once all bodies are lowered (a `mark !S #M` may come later).
    private readonly List<(string Mark, SourceSpan Span)> _mutedMarkUses = new();

    private void HeardWithAudience(HearBlock hb)
    {
        _heardEvents.Add(hb.Event);
        _shardMarks.UnionWith(hb.AudienceMarks.Concat(hb.ExcludedMarks));
    }

    private void ShardKind(string name, string kind)
    {
        if (!_shardKinds.TryGetValue(name, out var kinds)) _shardKinds[name] = kinds = new List<string>();
        kinds.Add(kind);
    }

    /// Each shard's vars (D28): `!Boards.hideDone` may name a SETTING (Tune) and nothing else; ordinary state is
    /// kept only so the error can say so. Collected up front, like `_shardKinds`.
    private readonly Dictionary<string, Dictionary<string, VarDecl>> _shardVars = new(StringComparer.Ordinal);

    private void NoteSettings(string shard, IEnumerable<Node> members)
    {
        if (!_shardVars.TryGetValue(shard, out var vars)) _shardVars[shard] = vars = new(StringComparer.Ordinal);
        foreach (var v in members.OfType<VarDecl>()) vars[v.Name] = v;
    }

    /// The routing key a shard is muted by: `Author.Bundle.Name`. Its `Name` is no good for this — the
    /// app linker renames a duplicated one to `Bundle.Name` — so every shard carries this as `@key` and
    /// `mute` lowers to it, the way an event is keyed by `EventKey` rather than its bare name.
    private string ShardKey(string name) => _ownerKey + "." + name;

    /// `Author.Bundle` for each un-aliased `need`, in declaration order. A bare name that resolves
    /// nowhere locally is looked for in these — the widening half of what a `need` buys.
    ///
    /// AN ALIASED need is deliberately absent from this list — see `_aliases`.
    ///
    /// The author is part of the key, and that is the point of the string form. The old `use` matched on
    /// the bundle SEGMENT ALONE, so `use Combat` matched every author's `Combat` at once: two of them
    /// were indistinguishable and collapsed into VS0216, after which the reference resolved to nothing.
    private readonly List<string> _needed = new();

    /// `need "alice.Combat" as C` — the alias, to the `Author.Bundle` it names.
    ///
    /// AN ALIAS IMPORTS QUALIFIED, NOT BARE, and that is the whole point of it. A plain `need` widens
    /// bare names, so two needs that both export `Damage` is VS0216 — ambiguous, and the only escape
    /// was writing `*alice.Combat.Fx.Damage` at every use site. If an alias ALSO widened, aliasing both
    /// would leave bare `Damage` just as ambiguous and would have solved nothing.
    ///
    /// So it does not widen. It names the head of a `*` path instead: `*C.Fx.Damage` resolves as
    /// `*alice.Combat.Fx.Damage`, and two aliased bundles cannot collide because neither contributes a
    /// bare name. Same idea as `import numpy as np` — the alias is how you keep two vocabularies apart,
    /// not how you merge them.
    private readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);

    /// Locally declared `fn`/`SF` names. Needed only to tell "this bare call is local" from "this bare
    /// call resolves nowhere" — nothing tracked that before, because nothing needed to.
    private readonly HashSet<string> _localFuncs = new(StringComparer.Ordinal);

    /// Locally declared events and functions, kept as DECLARATIONS rather than names, so a call site or
    /// an `emit` can be checked against the signature it is supposed to match. `_localFuncs` above only
    /// ever answered "does this name exist", which is not enough to say "with how many arguments".
    private readonly Dictionary<string, EventDecl> _events = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FuncDecl> _funcDecls = new(StringComparer.Ordinal);

    /// Marks this bundle DECLARES (`mark #Enemy`), as opposed to `_tags`, which is every mark it USES.
    ///
    /// Empty means the bundle never opted in, and nothing is checked — the additive rule `use` was built
    /// on. Non-empty means the author asked for the names to be checked, so a used-but-undeclared mark is
    /// reported (VS0218).
    private readonly SortedSet<string> _declaredMarks = new(StringComparer.Ordinal);

    /// The declared marks a `shared("…")` line publishes. Every other declared mark that is not standard is this
    /// bundle's own (D32 stage 2): `IrModule.PrivateMarks`, which the app linker keeps apart from another bundle's
    /// mark of the same name.
    private readonly SortedSet<string> _sharedMarks = new(StringComparer.Ordinal);

    /// Where each mark was FIRST used, so VS0218 can point at the source rather than at the bundle.
    private readonly Dictionary<string, SourceSpan> _markUses = new(StringComparer.Ordinal);

    /// Record a mark use: it becomes a Tag type, and it is a candidate for the declared-mark check.
    /// Every place a `#Mark` can appear routes through here, which is what keeps the two in step.
    /// Marks that arrived with an IMPORTED builder — `bring *Vein.Rest.Db.&Connection(…)` carries that
    /// bundle's `mark #Connection`, which this bundle never wrote and should not be asked to declare.
    /// Without this VS0218 fired on a correct program and pointed the author at a line in stdlib source.
    private readonly HashSet<string> _importedMarks = new(StringComparer.Ordinal);

    private void UseMark(string name, SourceSpan span)
    {
        _tags.Add(name);
        if (!_markUses.ContainsKey(name)) _markUses[name] = span;
    }

    private bool _lowered;
    private string? _loweredName;

    // First pass: collect builders (for `bring`), shape fields (for `$Shape` include expansion), the
    // `need` list and local function names (both for bare-name resolution) — including inside
    // publicators. All of it has to exist before any body is lowered, because a bare reference may
    // appear above the declaration it resolves to.
    //
    // A method rather than a local of LowerBundle so the tooling scope (Lower.Signatures.cs) runs the
    // SAME pass — what `?` and hover resolve against is what binding resolves against.
    /// The enums inside the shared shapes of every bundle this one needs, by name, unless it declares one of that
    /// name itself. A copy needs its template's bundle (D27, D39), so `Phase.Planning` reads in the copy as it did
    /// where it was written — where it used to name nothing (VS0431).
    private void NeededEnums()
    {
        if (_needed.Count == 0) return;
        foreach (var kv in Index.Shapes)
        {
            var parts = kv.Key.Split('.');
            if (parts.Length < 3 || !_needed.Contains(parts[0] + "." + parts[1], StringComparer.Ordinal)) continue;
            foreach (var en in kv.Value.Members.OfType<EnumDecl>()) _enums.TryAdd(en.Name, en.Cases);
        }
    }

    private void CollectDecls(IEnumerable<Decl> ms)
    {
        foreach (var m in ms)
            switch (m)
            {
                case BuilderDecl bd: _builders[bd.Name] = bd; break;
                case FormatDecl fm: _formats[fm.Name] = fm; break;
                case ShapeDecl s:
                    _shapeFields[s.Name] = s.Members.OfType<FieldDecl>().ToList();
                    _shapeDecls[s.Name] = s;
                    if (ShapeMarksOf(s) is { Count: > 0 } sm) _shapeMarks[s.Name] = sm;
                    // An enum nested in a shape is written `State.Kickoff` at the use site, not
                    // `Match.State.Kickoff` — the shape scopes the TYPE name, not the spelling.
                    foreach (var en in s.Members.OfType<EnumDecl>()) _enums[en.Name] = en.Cases;
                    break;
                case EventDecl ed: _events[ed.Name] = ed; break;
                case FuncDecl fd: _localFuncs.Add(fd.Name); _funcDecls[fd.Name] = fd; break;
                case EnumDecl ed2: _enums[ed2.Name] = ed2.Cases; break;
                case TypeDecl td: _typeDecls.Add(td.Name); break;
                case MarkDecl md:
                    _declaredMarks.Add(md.Name);
                    if (md.Shared) _sharedMarks.Add(md.Name);
                    if (md.Keyed) _keyedOwn[md.Name] = md;
                    break;
                // `need "a.B"` widens bare names; `need "a.B" as C` does not — it binds the alias for
                // `*C.…` paths instead. One or the other, never both.
                case NeedDecl nd:
                    if (!CheckNeed(nd)) break;
                    if (nd.Alias is { } alias) _aliases[alias] = nd.Key;
                    else if (!_needed.Contains(nd.Key, StringComparer.Ordinal)) _needed.Add(nd.Key);
                    break;
                case PublicatorDecl pub: CollectDecls(pub.Members); break;

                // Every event this compilation HEARS, for VS0237. And every shard-like name, for `mute`:
                // collected up front because fragments lower first, so a fragment's `mute Kernel` is
                // lowered before the main file's `shard Kernel` is.
                case ShardDecl sh:
                    foreach (var hb in sh.Members.OfType<HearBlock>()) HeardWithAudience(hb);
                    ShardKind(sh.Name, "shard");
                    NoteSettings(sh.Name, sh.Members);
                    _shardMarks.UnionWith(sh.CarriedMarks);
                    _shardMarks.UnionWith(ProjectMarks.MarksFor(ShardKey(sh.Name)));
                    break;
                case ViewDecl vw:
                    foreach (var hb in vw.Members.OfType<HearBlock>()) HeardWithAudience(hb);
                    ShardKind(vw.Name, "ShardView");
                    NoteSettings(vw.Name, vw.Members);
                    _shardMarks.UnionWith(vw.CarriedMarks);
                    _shardMarks.UnionWith(ProjectMarks.MarksFor(ShardKey(vw.Name)));
                    break;
                case BridgeDecl br:
                    foreach (var hb in br.Members.OfType<HearBlock>()) _shardMarks.UnionWith(hb.AudienceMarks.Concat(hb.ExcludedMarks));
                    ShardKind(br.Name, "bridge");
                    NoteSettings(br.Name, br.Members);
                    _shardMarks.UnionWith(br.CarriedMarks);
                    _shardMarks.UnionWith(ProjectMarks.MarksFor(ShardKey(br.Name)));
                    break;
            }
    }

    public IrModule LowerBundle(BundleDecl bundle)
    {
        // ONE BUNDLE PER INSTANCE. Everything this class holds — `_needed`, `_aliases`, `_imported`, the
        // shape and mark tables — is one bundle's state, and none of it is cleared between calls. A
        // single Lower driven over a list of bundles carried each one's `use` list into the next: a
        // bundle that was VS0234 on its own compiled and ran when linked after one that said
        // `use Console`, and the first bundle's imported functions were re-emitted into every later
        // module. A fresh instance cannot leak. This makes a reused one fail HERE, loudly, instead of
        // as a program whose validity depends on what was loaded before it.
        if (_lowered)
            throw new InvalidOperationException(
                $"This Lower already lowered '{_loweredName}'; construct a new one for '{bundle.Name}'. " +
                "Its state is per-bundle.");
        _lowered = true;
        _loweredName = bundle.Name;
        _ownerKey = (bundle.Author ?? "local") + "." + bundle.Name;

        // D27: templates copied in where a `from` asks (and stripped where they are declared); then D26: every
        // `ShardView … on $Shape` becomes a shard of today's statements before anything else looks.
        bundle = TemplateExpand.Apply(bundle, _diag, owner =>
            Index.Owners.TryGetValue(owner, out var file)
                ? BundleLoader.Load(file, new DiagnosticBag()).Bundles.FirstOrDefault(b => (b.Author ?? "local") + "." + b.Name == owner)
                : null);
        bundle = ViewDesugar.Apply(bundle, _diag);

        // Before Collect, which keeps ONE declaration per name — so a duplicate is reported rather than
        // silently replaced.
        BundleLoader.CheckDuplicates(bundle, _diag);

        var types = new List<IrType>();
        var funcs = new List<IrFunction>();
        var shards = new List<IrShard>();

        CollectDecls(bundle.Members);
        NeededEnums();

        // `publicator` is flattened here (its members are already Exported) — HIR is identical whether
        // or not the AST retained the grouping.
        void LowerMember(Decl m)
        {
            switch (m)
            {
                case PublicatorDecl pub: foreach (var sub in pub.Members) LowerMember(sub); break;
                case BuilderDecl bd: CheckLoom(bd); UseTypes(bd.Members); break;    // templates, not emitted to IR directly
                case FormatDecl fm: CheckFormat(fm); break;   // D23: how text is read; nothing to emit
                case ShapeDecl s: types.AddRange(LowerShape(s)); break;
                case TypeDecl t: types.Add(LowerType(t)); break;
                case EventDecl e: types.Add(LowerEvent(e)); break;
                case FuncDecl f: funcs.Add(LowerFunc(f)); break;
                case ShardDecl sh:
                    RefuseCarriedShapes("shard", sh.Name, sh.CarriedShapes, sh.Span);
                    _shardGroup = CheckGroup(sh.Group, sh.Span);
                    _shardGroups[sh.Name] = _shardGroup;
                    foreach (var cm in sh.CarriedMarks) NotGivenHere(cm, "a shard of yours carry it", sh.Span);
                    shards.Add(LowerShardLike(sh.Name, sh.Members, "system", sh.Doc, Array.Empty<string>(), sh.CarriedMarks));
                    _shardGroup = null;
                    break;
                case ViewDecl vw:
                    RefuseCarriedShapes("view", vw.Name, vw.CarriedShapes, vw.Span);
                    shards.Add(LowerView(vw)); break;
                case BridgeDecl br:
                    RefuseCarriedShapes("bridge", br.Name, br.CarriedShapes, br.Span);
                    shards.Add(LowerShardLike(br.Name, br.Members, "bridge", br.Doc, Array.Empty<string>(), br.CarriedMarks)); break;
                // Consumed by the Collect pass above, which builds the bare-name fallback list; there is
                // nothing to lower, because `use` adds no IR — it only widens what a bare name may mean.
                case NeedDecl: break;
                case VarDecl v: ModuleState(v); break;
                case StartDecl: break;               // captured separately below (module boot)
                case OrderDecl od: LowerOrder(od); break;   // D33: applied to the hears once they are lowered
                default: break;
            }
        }
        foreach (var m in bundle.Members) LowerMember(m);

        // Boot event: a bundle has AT MOST one entry point — its `start @E { … }`. Zero is fine (a
        // purely reactive bundle that only `hear`s events others emit). Null → @Request fallback.
        var startDecls = bundle.Members.OfType<StartDecl>().ToList();
        if (startDecls.Count > 1)
            // VS0219, not VS0210: that code already means "unknown shape in an include" (below, and in
            // LANGUAGE.md), and one code cannot identify two unrelated conditions.
            _diag.Error("VS0219", $"bundle '{bundle.Name}' has {startDecls.Count} `start` entries; a bundle has at most one entry point.", startDecls[1].Span);
        var startDecl = startDecls.FirstOrDefault();
        // `start @Request { … }` names an event too, and usually one from another bundle. Registering it
        // is what types `r.path` inside the handler that hears it.
        if (startDecl is { FillRest: true }) _diag.Error("VS0347", SavedQuestion("fields"), startDecl.FillAt ?? startDecl.Span);
        if (startDecl is not null)
        {
            CheckEventRef(startDecl.EventPath, startDecl.Event, startDecl.Span);
            RegisterImportedEvent(startDecl.EventPath, startDecl.Event);
            NoteEventUse(startDecl.EventPath, startDecl.Event);
        }
        var start = startDecl is null ? null : new IrStart(
            EventKey(startDecl.EventPath, startDecl.Event),
            LowerNamedFields(startDecl.Fields, () => EventFields(startDecl.EventPath, startDecl.Event), "@" + startDecl.Event),
            startDecl.FillRest);

        // A DECLARED mark exists whether or not this bundle uses it: the tag type is emitted so the engine
        // can query `Marks.X` for identities another bundle marked, and so `veinc symbols` has something
        // to list. Declaring is the assertion that the name is real; using it is a separate question.
        foreach (var declared in _declaredMarks) _tags.Add(declared);

        CheckQualifiedMarks(bundle);
        CheckDeclaredMarks();
        CheckMutedMarks();
        CheckShapeConvergence(bundle);
        CheckLookalikeShapes(bundle);
        CheckRegistryCopies(bundle);

        // Marks discovered while lowering become Tag types, deduped BY KIND AS WELL AS NAME.
        //
        // `$Enemy` and `#Enemy` are different things — different keyword, different sigil — and a program
        // may use both. Deduping on the name alone let a shape swallow the mark: the Tag was never added,
        // so anything reading the IR for marks simply did not see one. That was invisible while the
        // backend emitted marks as strings and ignored Tag types entirely; it stops being invisible the
        // moment a mark has to become a real type.
        foreach (var tag in _tags)
            if (!types.Any(t => t.Name == tag && t.Kind == IrTypeKind.Tag))
                types.Add(new IrType(tag, IrTypeKind.Tag,
                    Array.Empty<IrField>(), Array.Empty<IrEnumCase>(), null,
                    new[] { IrAttr.Of("tag") }));

        CheckConsoleAddresses(bundle);
        CheckDuplicateBundles(bundle);

        // Cross-bundle functions reached by a qualified call, resolved while lowering the bodies above.
        funcs.AddRange(_imported.Values.Where(f => f is not null));

        // …and cross-bundle SHAPES this bundle attaches, for the same reason: the include expanded the
        // fields into a bring, but the component type has to exist here or reading it back finds nothing.
        foreach (var t in _importedShapes.Values)
            if (!types.Any(x => x.Name == t.Name && x.Kind == IrTypeKind.Component)) types.Add(t);

        // …and `$World`, when `$Parent` and `$Position` mean a hierarchy here, whether or not it is named.
        if (ImpliedWorld(types) is { } world) types.Add(world);

        // The provenance type, once, if anything here declares or hears an event.
        if (types.Any(t => t.Kind == IrTypeKind.Message) || _importedEvents.Count > 0)
            types.Add(ProvenanceDecl());

        // …and imported EVENT payloads, so a `hear` binding's fields have types. Marked `imported`, so a
        // consumer can tell "this event is declared elsewhere" from "this module owns it".
        foreach (var t in _importedEvents.Values)
            if (!types.Any(x => x.Name == t.Name && x.Kind == IrTypeKind.Message)) types.Add(t);

        // TYPES LAST, and unconditionally. `Semantics/Resolve` is its own class — IR-SPEC.md describes it
        // as its own stage — but it runs from HERE rather than from the ten call sites that lower a
        // bundle, because a consumer that received an unresolved module would look exactly like one that
        // received a resolved one and silently fall back to guessing. That is the failure this pass
        // exists to end, so it must not be possible to skip it.
        CheckTypeNames();
        var module = Semantics.Resolve.Run(new IrModule(bundle.Name, types, funcs, shards) { Start = start }, out var unknown);
        ReportUnknownFields(unknown, start?.Event);
        CheckEnumArms();
        CheckRecordsInTypedFields(module);
        CheckStatesAsText(module);
        CheckPayloadWriters();
        CheckCallerVars(module);
        CheckOtherShardsVars(module);
        CheckProjectFiles();
        CheckKeyedSecrets();
        // A registry mark is the app's one mark too (D36): a bundle's own `mark #Dead` lands on the registry's.
        var privateMarks = _declaredMarks.Where(m => !_sharedMarks.Contains(m) && !Vocabulary.StandardMarks.Contains(m) && RegistryWord(Index.Marks, m) is null).ToList();
        return HearRounds.ApplyOwn(module with { Orders = _orders, PrivateMarks = privateMarks }, _ownerKey, _diag,
            _projectDir is null ? OrderFile.Empty : OrderFile.Load(_projectDir));
    }

    /// This bundle's `order @E { … }` lists (D33), by event, the shards as keys.
    private readonly List<IrOrder> _orders = new();

    /// The `group N` of the shard being lowered (D33): its hears' group unless a hear names its own.
    private int? _shardGroup;
    private readonly Dictionary<string, int?> _shardGroups = new(StringComparer.Ordinal);

    /// A group is 1–10 (VS0418); null when none was written or it is out of range.
    private int? CheckGroup(int? group, SourceSpan span)
    {
        if (group is null or (>= 1 and <= 10)) return group;
        _diag.Error("VS0418", $"`group {group}`: a group is 1 to 10 — 5, the middle, is where every hear runs unless it says " +
            "otherwise; below 5 runs earlier, above 5 later.", span);
        return null;
    }

    /// `order @E { !A  *you.Kit.!B }`: one list per event per bundle, each shard once. Whether a listed shard of THIS
    /// bundle hears `@E` is checked once the hears are lowered (HearRounds.ApplyOwn); another bundle's, at the link.
    private void LowerOrder(OrderDecl od)
    {
        CheckEventRef(od.EventPath, od.Event, od.Span);
        if (_orders.Any(o => o.Event == od.Event))
        {
            _diag.Error("VS0415", $"`order @{od.Event}` is written twice in this bundle. One list says the whole order: merge them.", od.Span);
            return;
        }
        var keys = new List<string>();
        foreach (var a in od.Shards)
            if (AudienceShardKey(a, $"`order @{od.Event}` takes") is { } key)
            {
                if (keys.Contains(key))
                    _diag.Error("VS0415", $"`order @{od.Event}` lists `!{a.Name}` twice; a shard's hears have one place in the order.", a.Span);
                else keys.Add(key);
            }
        _orders.Add(new IrOrder(od.Event, keys, od.Span));
    }

    /// The shard vars a bundle-level fn or SF names: a bare name that is no parameter, local or loop variable of
    /// its own, and is some shard's var. An SF runs inline in its caller (RULES 20b), so such a name is the CALLING
    /// shard's var — the C# backend emits these SFs into each shard that reaches them (CSharpBackend.FindShardSfs).
    internal static HashSet<string> ShardVarsRead(IrFunction f, ISet<string> shardVars)
    {
        var own = new HashSet<string>(f.Params.Select(x => x.Name), StringComparer.Ordinal);
        WalkBody(f.Body, (_, _) => { }, (st, _) =>
        {
            if (st is IrLet l) own.Add(l.Name);
            if (st is IrLoop { Var: { } lv }) own.Add(lv);
        });
        // A call names a function, never a var: `held(p, "wood")` is not a shard's `var held` (VeinTera, 2026-11-14).
        var callees = new HashSet<IrExpr>(ReferenceEqualityComparer.Instance);
        WalkBody(f.Body, (e, _) => { if (e is IrCall { Callee: IrLocalRef c }) callees.Add(c); });
        var read = new HashSet<string>(StringComparer.Ordinal);
        WalkBody(f.Body, (e, _) => { if (e is IrLocalRef r && !callees.Contains(r) && !own.Contains(r.Name) && shardVars.Contains(r.Name)) read.Add(r.Name); });
        return read;
    }

    /// VS0412: an SF names a shard var, and is called from a shard that HAS no such var. It runs inline, so there
    /// it reads nothing (empty, zero) in the interpreter, and compiled code cannot build that shard's copy. Found
    /// while fixing VeinTera's VEIN_NOTES 4, whose SF was called from one shard only — which now compiles.
    private void CheckCallerVars(IrModule module)
    {
        var all = module.Shards.SelectMany(s => s.State).Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        if (all.Count == 0) return;
        var byName = module.Functions.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var reads = module.Functions.ToDictionary(f => f.Name, f => ShardVarsRead(f, all), StringComparer.Ordinal);
        var calls = module.Functions.ToDictionary(f => f.Name, f =>
        {
            var c = new HashSet<string>(StringComparer.Ordinal);
            WalkBody(f.Body, (e, _) => { if (e is IrCall { Callee: IrLocalRef r } && byName.ContainsKey(r.Name)) c.Add(r.Name); });
            return c;
        }, StringComparer.Ordinal);
        var said = new HashSet<string>(StringComparer.Ordinal);
        foreach (var shard in module.Shards)
        {
            var mine = shard.State.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
            var todo = new Stack<string>();
            foreach (var m in shard.Methods)
                WalkBody(m.Body, (e, _) => { if (e is IrCall { Callee: IrLocalRef r } && byName.ContainsKey(r.Name)) todo.Push(r.Name); });
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (todo.Count > 0)
            {
                var name = todo.Pop();
                if (!seen.Add(name)) continue;
                foreach (var c in calls[name]) todo.Push(c);
                foreach (var v in reads[name].Where(v => !mine.Contains(v)).OrderBy(v => v, StringComparer.Ordinal))
                    if (said.Add(name + "|" + v))
                        _diag.Warning("VS0412",
                            $"'{name}' uses '{v}', a shard var, and shard {shard.Name} calls it without one: an SF runs in its " +
                            $"caller, so there '{v}' is nothing. Give {shard.Name} a var '{v}', or pass the value in as a parameter.",
                            new Lexing.SourceSpan(module.Name, 1, 1, 0));
            }
        }
    }

    /// VS0413: a shard names ANOTHER shard's var. A shard's vars are its own — there is no shared or static var
    /// between shards — so `shard C { … gold … }` beside `shard A { var gold … }` read nothing (empty, zero) in the
    /// interpreter, without a word, and compiled code could not build it. Found answering "are shard vars shared?".
    private void CheckOtherShardsVars(IrModule module)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sh in module.Shards)
            foreach (var v in sh.State) owners.TryAdd(v.Name, sh.Name);
        var functions = module.Functions.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var shard in module.Shards)
        {
            var mine = shard.State.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
            var said = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in shard.Methods)
            {
                var own = new HashSet<string>(mine, StringComparer.Ordinal);
                foreach (var p in m.Params) own.Add(p.Name);
                WalkBody(m.Body, (_, _) => { }, (st, _) =>
                {
                    if (st is IrLet l) own.Add(l.Name);
                    if (st is IrLoop { Var: { } lv }) own.Add(lv);
                });
                WalkBody(m.Body, (e, at) =>
                {
                    if (e is IrLocalRef r && !own.Contains(r.Name) && !functions.Contains(r.Name)
                        && owners.TryGetValue(r.Name, out var other) && said.Add(r.Name))
                        _diag.Warning("VS0413",
                            $"'{r.Name}' is a var of shard {other}, not of {shard.Name}: a shard's vars are its own, so here it " +
                            $"reads nothing. Give {shard.Name} its own var, put the value on an identity ($Shape) or in an event, " +
                            $"or make it a setting and read it as !{other}.{r.Name}.",
                            at is null ? new Lexing.SourceSpan(module.Name, 1, 1, 0) : new Lexing.SourceSpan(at.File, (int)at.Line, 1, 0));
                });
                CheckUnknownNames(m.Body, own, functions, owners, module.Name);
            }
        }
        foreach (var f in module.Functions)
            CheckUnknownNames(f.Body, f.Params.Select(p => p.Name).ToHashSet(StringComparer.Ordinal), functions, owners, module.Name);
    }

    /// VS0431: a name that is nothing — no local, parameter, loop variable, shard var or function. The interpreter read
    /// it as empty (text "", zero, false) without a word, and compiled code could not build it: a `cursor` renamed in
    /// two lines of three printed nothing where the cursor should be (VeinTera's lobby, 2026-11-14).
    private void CheckUnknownNames(IrBlock body, HashSet<string> own, HashSet<string> functions,
        IReadOnlyDictionary<string, string> otherShards, string module)
    {
        var known = new HashSet<string>(own, StringComparer.Ordinal);
        var callees = new HashSet<IrExpr>(ReferenceEqualityComparer.Instance);
        WalkBody(body, (e, _) => { if (e is IrCall { Callee: IrLocalRef c }) callees.Add(c); }, (st, _) =>
        {
            if (st is IrLet l) known.Add(l.Name);
            if (st is IrLoop { Var: { } lv }) known.Add(lv);
            if (st is IrWeave { Bind: { } wb }) known.Add(wb);
            if (st is IrAssign { Target: IrLocalRef first }) known.Add(first.Name);   // a local is made by its first write
        });
        var said = new HashSet<string>(StringComparer.Ordinal);
        WalkBody(body, (e, at) =>
        {
            if (e is not IrLocalRef r || callees.Contains(r) || known.Contains(r.Name) || functions.Contains(r.Name)
                || otherShards.ContainsKey(r.Name) || r.Name is "self" or "null" || r.Name.StartsWith("__", StringComparison.Ordinal)
                || !said.Add(r.Name)) return;
            _diag.Error("VS0431",
                $"'{r.Name}' names nothing here: no local, parameter, loop variable, shard var or function is called that, " +
                $"so it would read as empty (\"\", 0, false). Declare it (`let {r.Name} = …`), or correct the name.",
                at is null ? new Lexing.SourceSpan(module, 1, 1, 0) : new Lexing.SourceSpan(at.File, (int)at.Line, 1, 0));
        });
    }

    /// The field types a record cannot honestly go into: it is not text, a number, a truth or an identity.
    internal static bool Scalar(IrTypeRef t) => t.Name is "string" or "int" or "float" or "bool" or "Entity" or "percent";

    /// VS0400: a record — a `fromJson` value, typed `json` — given to a shape or event field declared as text,
    /// a number, a truth or an identity.
    ///
    /// THE INTERPRETER NEVER LOOKS AT A FIELD'S TYPE, so `emit @Ready { db: db }` with `@Ready { db: string }`
    /// carried the whole game record and every handler read it as one. Compiled code has a real `string`
    /// there and turned the record into text, so the compiled game broke where the interpreted one worked
    /// (Vein Cards, 2026-10-30). The declaration is what is wrong; the backend refuses such a program (it stays
    /// on the interpreter), and this says which line to change.
    ///
    /// ONLY A CERTAIN RECORD: `fromJson("{…}")` or `fromJson("[…]")` itself, or a shard var that starts as one
    /// (Vein Cards' `db`). A `json`-typed value in general is any parsed value — `get(m, "id", "")` is text —
    /// so the type alone would accuse lines that are right.
    private void CheckRecordsInTypedFields(IrModule module)
    {
        var declared = module.Types.Where(t => t.Kind is IrTypeKind.Message or IrTypeKind.Component)
                                   .GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var (si, at, owner) in StructInits(module))
        {
            if (!declared.TryGetValue(si.TypeName, out var type)) continue;
            foreach (var (field, value) in si.Fields)
            {
                if (!CertainRecord(value, owner)) continue;
                if (type.Fields.FirstOrDefault(f => f.Name == field) is not { } f || !Scalar(f.Type)) continue;
                string sigil = type.Kind == IrTypeKind.Message ? "@" : "$";
                _diag.Warning("VS0400",
                    $"`{sigil}{Interp.EventName(type.Name)}.{field}` is declared `{f.Type.Name}`, and is given a record (a `fromJson` " +
                    $"value). The interpreter passes the record through; compiled code would turn it into {(f.Type.Name == "string" ? "text" : "a " + f.Type.Name)}, " +
                    $"so this program stays on the interpreter. Declare the field `json`.",
                    at is null ? new Lexing.SourceSpan(module.Name, 1, 1, 0) : new Lexing.SourceSpan(at.File, (int)at.Line, 1, 0));
            }
        }
    }

    /// A value that is a parsed object or list for certain — see CheckRecordsInTypedFields.
    internal static bool CertainRecord(IrExpr value, IrShard? owner) => value switch
    {
        IrCall { Callee: IrLocalRef { Name: "fromJson" }, Args: [IrLiteral { Value: string text }] } => text.TrimStart() is ['{' or '[', ..],
        IrLocalRef r => owner?.State.FirstOrDefault(s => s.Name == r.Name) is { Default: { } start } && CertainRecord(start, null),
        _ => false,
    };

    /// Every shape or payload literal in the module, with the line of the statement it is written in and the
    /// shard whose code it is (null in a module `fn`).
    private static IEnumerable<(IrStructInit Init, IrLine? At, IrShard? Owner)> StructInits(IrModule module)
    {
        var found = new List<(IrStructInit, IrLine?, IrShard?)>();
        Walk(module, (e, at, owner) => { if (e is IrStructInit si) found.Add((si, at, owner)); });
        return found;
    }

    /// Every statement and every expression in the module's code, each with the line of the statement it is in
    /// and the shard whose code it is (null in a module `fn`).
    private static void Walk(IrModule module, Action<IrExpr, IrLine?, IrShard?> onExpr, Action<IrStmt, IrLine?>? onStmt = null)
    {
        IrShard? owner = null;
        foreach (var f in module.Functions) WalkBody(f.Body, (e, at) => onExpr(e, at, owner), onStmt);
        foreach (var s in module.Shards)
        {
            owner = s;
            foreach (var m in s.Methods) WalkBody(m.Body, (e, at) => onExpr(e, at, owner), onStmt);
        }
    }

    /// Every statement and expression of one body — Walk's, and Lanes' (which units may share a phase).
    internal static void WalkBody(IrStmt? body, Action<IrExpr, IrLine?> onExpr, Action<IrStmt, IrLine?>? onStmt = null)
    {
        void Expr(IrExpr? e, IrLine? at)
        {
            if (e is null) return;
            onExpr(e, at);
            switch (e)
            {
                case IrStructInit si: foreach (var (_, v) in si.Fields) Expr(v, at); break;
                case IrBinary b: Expr(b.Left, at); Expr(b.Right, at); break;
                case IrUnary u: Expr(u.Operand, at); break;
                case IrFieldAccess fa: Expr(fa.Receiver, at); break;
                case IrIndex ix: Expr(ix.Receiver, at); Expr(ix.Index, at); break;
                case IrCall c: Expr(c.Callee, at); foreach (var a in c.Args) Expr(a, at); break;
                case IrRuntimeCall rc: foreach (var a in rc.Args) Expr(a, at); break;
                case IrList l: foreach (var i in l.Items) Expr(i, at); break;
            }
        }
        void Stmt(IrStmt? s, IrLine? outer)
        {
            var at = s?.At ?? outer;
            if (s is not null) onStmt?.Invoke(s, at);
            switch (s)
            {
                case IrBlock b: foreach (var x in b.Statements) Stmt(x, at); break;
                case IrLet l: Expr(l.Init, at); break;
                case IrAssign a: Expr(a.Target, at); Expr(a.Value, at); break;
                case IrIf i: Expr(i.Cond, at); Stmt(i.Then, at); Stmt(i.Else, at); break;
                case IrLoop lp: Expr(lp.Cond, at); Expr(lp.Count, at); Expr(lp.Source, at); Stmt(lp.Body, at); break;
                case IrExprStmt es: Expr(es.Expr, at); break;
                case IrReturn r: Expr(r.Value, at); break;
                case IrOrdered o: Stmt(o.Collect, at); break;
                case IrOrderedBring ob: Expr(ob.Key, at); Stmt(ob.Body, at); break;
                case IrMatch m: Expr(m.Subject, at); foreach (var arm in m.Arms) Stmt(arm.Body, at); Stmt(m.Else, at); break;
                case IrWeave w: Expr(w.Source, at); Stmt(w.Record, at); break;
            }
        }
        Stmt(body, null);
    }

    /// VS0404, a warning: MONEY in a float. A float is binary — `0.1 + 0.2` is 0.30000000000000004 — so a price, a
    /// balance or a fee kept in one drifts by fractions of a cent, and totals stop adding up. Said where the field
    /// or var is declared, by its name: a word that means money (`price`, `feeDue`, `account_balance`) and no word that
    /// means a fraction (`taxRate`, `priceFactor`). Not `amount` or `cost`: in a game those are damage and mana. The fix: whole cents in an `int`, or `Vein.Money`'s `$Amount`.
    private void CheckMoneyFloat(string where, string name, TypeRef? type, Expr? init, Lexing.SourceSpan span)
    {
        bool isFloat = type?.Name == "float" || (type is null && init is LiteralExpr { Kind: LiteralKind.Float });
        if (!isFloat) return;
        var words = System.Text.RegularExpressions.Regex.Matches(name, "[A-Z]?[a-z]+|[A-Z]+(?![a-z])")
            .Select(m => m.Value.ToLowerInvariant()).ToList();
        if (!words.Any(MoneyWords.Contains) || words.Any(FractionWords.Contains)) return;
        _diag.Warning("VS0404",
            $"`{where}` is money in a `float` — a float is binary, so `0.1 + 0.2` is 0.30000000000000004 and totals drift by " +
            $"fractions of a cent. Keep whole cents in an `int` (`{name}Cents: int`), or use `$Amount` from `need \"Vein.Money\"`.", span);
    }

    private static readonly HashSet<string> MoneyWords = new(StringComparer.Ordinal)
    {
        "price", "prices", "balance", "cash", "money", "salary", "wage", "wages", "fee", "fees",
        "payment", "payout", "refund", "revenue", "profit", "budget", "fund", "funds", "credit", "debit", "wallet", "dollars",
        "euros", "cents", "pay", "paid", "tax", "invoice", "subtotal", "deposit", "withdrawal", "loan", "debt",
    };

    private static readonly HashSet<string> FractionWords = new(StringComparer.Ordinal)
    {
        "rate", "ratio", "percent", "percentage", "factor", "multiplier", "share", "fraction", "weight",
    };

    /// VS0401, a hint: a STATE kept as text or a yes/no, where a mark says it (RULES-OF-THUMB 5).
    ///
    /// Vein Cards kept every state that way — `c["attacked"] = true`, a zone as a list of ids — and so did not
    /// have a single `unmark`: every query walked lists and tested text, where `target $Unit #OnBoard not
    /// #Attacked` asks for exactly what it means. Three shapes of it, each said once, at its first write:
    ///
    ///   * a yes/no field of this bundle's own shape, set to `true`/`false` by the code;
    ///   * a text field of this bundle's own shape that only ever gets literals, and is tested against one —
    ///     the test is what makes it a state rather than a label the code fills in;
    ///   * a yes/no key of a record (`c["attacked"] = true`), which cannot carry a mark until the record is an
    ///     identity — so the hint says to weave it first.
    ///
    /// A hint, never a warning: the program is right, and `veinc check` still says ok. Only this bundle's own
    /// shapes are looked at — a stdlib shape's `visible` is not the author's to change.
    private void CheckStatesAsText(IrModule module)
    {
        var flags = new Dictionary<string, IrLine?>(StringComparer.Ordinal);                        // `$S.f` set to a bool
        var texts = new Dictionary<string, (SortedSet<string> Values, IrLine? At)>(StringComparer.Ordinal);
        var computed = new HashSet<string>(StringComparer.Ordinal);                                 // `$S.f` given a non-literal
        var tested = new HashSet<string>(StringComparer.Ordinal);                                   // `$S.f == "…"` somewhere
        var recordFlags = new Dictionary<string, IrLine?>(StringComparer.Ordinal);                  // `r["k"] = true`

        string? OwnField(IrExpr e, string type) =>
            e is IrFieldAccess { Receiver: IrFieldAccess { Field: var shape }, Field: var field }
            && _shapeFields.TryGetValue(shape, out var fields) && _shapeDecls.ContainsKey(shape)
            && fields.FirstOrDefault(f => f.Name == field)?.Type?.Name == type
                ? shape + "." + field : null;

        Walk(module,
            (e, at, _) =>
            {
                if (e is IrBinary { Op: IrBinOp.Eq or IrBinOp.Ne } b)
                    foreach (var (side, other) in new[] { (b.Left, b.Right), (b.Right, b.Left) })
                        if (other is IrLiteral { Kind: IrLiteralKind.String } && OwnField(side, "string") is { } key) tested.Add(key);
            },
            (s, at) =>
            {
                if (s is not IrAssign a) return;
                if (OwnField(a.Target, "bool") is { } flag && a.Value is IrLiteral { Kind: IrLiteralKind.Bool }) flags.TryAdd(flag, at);
                else if (OwnField(a.Target, "string") is { } text)
                {
                    if (a.Value is not IrLiteral { Kind: IrLiteralKind.String, Value: string v }) { computed.Add(text); return; }
                    if (!texts.TryGetValue(text, out var seen)) texts[text] = seen = (new SortedSet<string>(StringComparer.Ordinal), at);
                    seen.Values.Add(v);
                }
                else if (a.Target is IrIndex { Index: IrLiteral { Kind: IrLiteralKind.String, Value: string k } } && a.Value is IrLiteral { Kind: IrLiteralKind.Bool })
                    recordFlags.TryAdd(k, at);
            });

        static string Mark(string word) =>
            "#" + string.Concat(word.Split('_', '-', ' ').Where(p => p.Length > 0).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
        Lexing.SourceSpan Span(IrLine? at) => at is null ? new Lexing.SourceSpan(module.Name, 1, 1, 0) : new Lexing.SourceSpan(at.File, (int)at.Line, 1, 0);

        foreach (var (key, at) in flags)
        {
            string shape = key[..key.IndexOf('.')], field = key[(key.IndexOf('.') + 1)..], m = Mark(field);
            _diag.Info("VS0401",
                $"`${shape}.{field}` is a yes/no the code turns on and off — a state, which a mark says: `mark x {m}` / " +
                $"`unmark x {m}`, then `target ${shape} {m}` or `not {m}` (RULES-OF-THUMB 5).", Span(at));
        }
        foreach (var (key, (values, at)) in texts)
        {
            if (computed.Contains(key) || !tested.Contains(key)) continue;
            string shape = key[..key.IndexOf('.')], field = key[(key.IndexOf('.') + 1)..];
            string marks = string.Join(", ", values.Select(Mark));
            _diag.Info("VS0401",
                $"`${shape}.{field}` only ever holds {string.Join(", ", values.Select(v => "\"" + v + "\""))}, and is tested against them — " +
                $"states, which marks say: {marks}. `unmark` the old, `mark` the new, and `target` by the mark (RULES-OF-THUMB 5).", Span(at));
        }
        foreach (var (key, at) in recordFlags)
        {
            string m = Mark(key);
            _diag.Info("VS0401",
                $"`{key}` is a yes/no kept in a record and set by the code — a state. A mark says it, on an identity: " +
                $"weave the record through a loom, then `mark x {m}` / `unmark x {m}` (RULES-OF-THUMB 5 and 10).", Span(at));
        }
    }

    /// Every `match` this bundle lowered, with the statement it came from — kept until Resolve has typed the
    /// subjects, which is what CheckEnumArms needs and the lowering of the `match` itself cannot know.
    private readonly List<(IrMatch Ir, MatchStmt Ast)> _matches = new();

    /// VS0242 for a `when` arm naming no case of the enum its `match` is over — the code `Way.Nroth` written as
    /// a value already gets.
    ///
    /// An arm matches BY NAME (Interp.ExecMatch compares it with the subject's text), so `when Nroth` over a
    /// `Way` compiled, never matched, and the `match` quietly did nothing for that value. Mark arms were checked
    /// (VS0218, through UseMark); case arms are checked here the same way, against the enum's declared cases.
    ///
    /// ONLY WHERE THE SUBJECT IS AN ENUM: its type as Resolve recorded it — a field, parameter or variable
    /// declared with one of this bundle's enums. A bare `when quit` over TEXT compares a word with the text, and
    /// apps/tasks dispatches its verbs exactly so; a subject that is not certainly an enum is never checked, so
    /// this cannot fire on a match that works.
    private void CheckEnumArms()
    {
        foreach (var (ir, ast) in _matches)
        {
            if (ir.Subject.ResolvedType is not { Args.Count: 0 } subject || !_enums.TryGetValue(subject.Name, out var cases)) continue;
            foreach (var arm in ast.Arms.Where(a => !a.IsMark && !cases.Contains(a.CaseName, StringComparer.Ordinal)))
            {
                string meant = Nearest(arm.CaseName, cases) is { } near ? $"; did you mean `{near}`?" : ".";
                _diag.Error("VS0242",
                    $"`when {arm.CaseName}` can never match: this `match` is over {subject.Name}, which has no case " +
                    $"'{arm.CaseName}'{meant} {subject.Name} declares {string.Join(", ", cases)}.", arm.Span);
            }
        }
    }

    /// The same `Author.Bundle` in two search roots — e.g. an installed `bundles/` copy alongside the
    /// stdlib's. `*Author.Bundle` carries no version, so a qualified reference silently resolves to
    /// whichever root wins and you get "why am I getting the old version of this function". An ERROR, not a
    /// warning: there is no spelling that disambiguates them, so the duplicate must go.
    /// Validate one `need` at its DECLARATION, and report the retired `use` there too.
    ///
    /// Returns false when the line contributes nothing — it named no bundle that exists, so widening on
    /// it or binding its alias would only turn one clear error into a scatter of unrelated ones.
    ///
    /// This is the whole reason `need` names an author. `use Movemnet` was completely silent: the name
    /// went into a list used only as a filter over a folder index, so a name matching nothing simply
    /// never matched anything, and the failure surfaced later and elsewhere — VS0234 "Unknown function"
    /// at each call that needed the widening. A misspelled bundle read as a broken call.
    private bool CheckNeed(NeedDecl need)
    {
        if (need.Malformed) return false;                 // VS0339 already said so

        // A legacy `use N`. The index knows which author owns `N`, so the migration names the exact line
        // to write rather than describing the shape of one.
        if (need.Author is null)
        {
            var owners = Index.Owners.Keys
                              .Where(k => k.EndsWith("." + need.Bundle, StringComparison.Ordinal))
                              .OrderBy(k => k, StringComparer.Ordinal).ToList();

            string fix = owners.Count switch
            {
                1 => $"Write `need \"{owners[0]}\"{(need.Alias is null ? "" : " as " + need.Alias)}`.",
                0 => $"No bundle named '{need.Bundle}' is on the search path, so there is no author to " +
                     "name — check the spelling.",
                _ => $"Several authors publish '{need.Bundle}' — {string.Join(", ", owners.Select(o => "\"" + o + "\""))} " +
                     "— and `use` could not tell them apart. Pick one.",
            };

            _diag.Error("VS0338",
                $"`use` has been replaced by `need`, which names the author as well as the bundle. {fix}",
                need.Span);
            return false;
        }

        if (Index.Owners.ContainsKey(need.Key)) return true;

        // Not found. If the bundle name exists under a different author, that is almost always the
        // mistake, and naming the author they meant is more use than listing every bundle on the path.
        var sameName = Index.Owners.Keys
                            .Where(k => k.EndsWith("." + need.Bundle, StringComparison.Ordinal))
                            .OrderBy(k => k, StringComparer.Ordinal).ToList();

        string hint = sameName.Count > 0
            ? $" A bundle called '{need.Bundle}' does exist, under a different author — " +
              $"{string.Join(", ", sameName.Select(o => "\"" + o + "\""))}."
            : Nearest(need.Key, Index.Owners.Keys) is { } near
                ? $" Did you mean \"{near}\"?"
                : "";

        _diag.Error("VS0340",
            $"`need \"{need.Key}\"` names no bundle on the search path.{hint} " +
            $"Searched: {string.Join(", ", Index.Roots)}.", need.Span);
        return false;
    }

    private void CheckDuplicateBundles(BundleDecl bundle)
    {
        foreach (var (name, first, second) in Index.Duplicates)
            _diag.Error("VS0310",
                $"bundle '{name}' is declared in two places on the search path — "
                + $"'{first}' and '{second}'. A `*` reference carries no version and cannot choose between them.",
                bundle.Span);

        // A `by Vein` bundle anywhere but the standard library — a stdlib file copied into `bundles/`, or a package
        // claiming to be the stdlib — is VS0377 here too, naming the file, since it is not the file being compiled.
        foreach (var (name, file) in Index.Owners)
            if (name.StartsWith(ProtectedSource.StdlibAuthor + ".", StringComparison.Ordinal) && !ProtectedSource.IsVeinOwned(file))
                _diag.Error("VS0377", ProtectedSource.Reserved($"bundle {name[(ProtectedSource.StdlibAuthor.Length + 1)..]} by {ProtectedSource.StdlibAuthor}")
                    + $" (in {file})", bundle.Span);

        // The stdlib this compile loads, compared with the one this compiler shipped with (VS0378).
        if (Index.Roots.FirstOrDefault(BundleIndex.IsStdlibRoot) is { } stdlib && StdlibIntegrity.Changed(stdlib) is { Count: > 0 } changed)
            _diag.Warning("VS0378",
                $"The standard library at {stdlib} is not the one this compiler shipped with: {string.Join(", ", changed.Take(5))}"
                + (changed.Count > 5 ? $" and {changed.Count - 5} more" : "")
                + ". Restore it (or rebuild the compiler from it, if you are working on the language itself).", bundle.Span);
    }

    /// A console address that no `@Console { name: … }` spawns routes to a pipe nobody listens on, and the
    /// runtime drops it silently (ConsoleBus.Send's `false` is discarded). Catch it here instead.
    /// A WARNING, not an error: a console may legitimately be spawned by another bundle or at runtime, and
    /// this lowers one bundle at a time so a cross-bundle spawn is invisible to it.
    /// A bundle that DECLARES marks has asked for its mark names to be checked; one that declares none is
    /// untouched. That is the same additive rule `use` was built on — a new check must not change what an
    /// existing program means, and every sample in the repo uses marks without declaring any.
    ///
    /// A warning, not an error, and it names what IS known — the shape VS0212 already uses for console
    /// addresses, which is the narrower version of this same check.
    /// A locally declared shape whose name is already a SHARED shape elsewhere, with different fields.
    ///
    /// Components unify by BARE NAME. `attach $Position` lowers to the name alone, and `AppLinker.Merge`
    /// folds every linked bundle's types into one table keyed by it — deliberately, since that is how a
    /// capability bundle sees the principal's data. Two bundles that both say `$Position` therefore share
    /// one component whether or not they agree on what it holds.
    ///
    /// VS0332 already reports that, but only at app link, and only between bundles that actually meet.
    /// The stdlib never triggers it: a shape is not linked, it is a declaration you copy. And copy is the
    /// operative word — a `shape` body takes fields, not `$Shape` includes (only builders and events can
    /// include one), so an author reusing `$Position` retypes its fields by hand. That is precisely where
    /// a field goes missing, and nothing said so until the two halves met in some app months later.
    ///
    /// Silent when the fields agree: matching by hand is the intended way to reuse a shape, not a
    /// mistake. Only DIVERGENCE is worth a word.
    private void CheckShapeConvergence(BundleDecl bundle)
    {
        // A bundle sitting inside an indexed root finds ITSELF. Skip its own qualified prefix, or every
        // stdlib file would report each of its own shapes.
        string ownPrefix = (bundle.Author ?? "local") + "." + bundle.Name + ".";

        void Walk(IEnumerable<Decl> members)
        {
            foreach (var m in members)
            {
                if (m is PublicatorDecl p) { Walk(p.Members); continue; }
                if (m is not ShapeDecl s) continue;

                var mine = s.Members.OfType<FieldDecl>().ToList();

                // Sorted, and every divergent declaration named. Reporting only the first hit would pick
                // one by dictionary order, so the same source could report a different bundle run to run.
                var clashes = Index.Shapes
                    .Where(kv => !kv.Key.StartsWith(ownPrefix, StringComparison.Ordinal)
                              // The registry's word is said by VS0425, a note (D36): a program declaring `$Health` its
                              // own way before the registry had one is not wrong — it only does not speak the registry's.
                              && !kv.Key.StartsWith(Vocabulary.RegistryBundle + ".", StringComparison.Ordinal)
                              && kv.Key.EndsWith("." + s.Name, StringComparison.Ordinal)
                              && !SameFields(mine, kv.Value.Members.OfType<FieldDecl>().ToList()))
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .ToList();
                if (clashes.Count == 0) continue;

                string others = string.Join(" and ", clashes.Select(
                    kv => $"*{kv.Key} {Fields(kv.Value.Members.OfType<FieldDecl>().ToList())}"));

                // A WARNING HERE, AN ERROR AT THE LINK (VS0332), and the difference is whether the
                // collision is real yet.
                //
                // This fires when ANY bundle in the index declares the name differently — the whole
                // standard library and every installed bundle, whether or not this program will ever
                // link them. Making it an error was tried and it reserves the stdlib's vocabulary:
                // `shape $Tag { n: int }` becomes illegal because some other bundle has a different
                // `$Tag`, in a program that uses neither. Two tests caught exactly that.
                //
                // So this stays the early heads-up, and VS0332 stops the build at the point the two
                // declarations are actually being folded into one app — which is the point where one of
                // them would silently win.
                _diag.Warning("VS0220",
                    $"'${s.Name}' is {Fields(mine)}, but is also declared as {others}. Components unify " +
                    $"by name, so linking both into one app makes them one component with two meanings " +
                    $"(VS0332). Match the fields, or rename one.",
                    s.Span);
            }
        }
        Walk(bundle.Members);

        // The same fields in order — or one grown from the other by fields at the end, each with a default (D32
        // rule 3), which links (AppLinker.WiderShape) and so is no clash.
        static bool SameFields(List<FieldDecl> a, List<FieldDecl> b)
        {
            var (narrow, wide) = a.Count <= b.Count ? (a, b) : (b, a);
            for (int i = 0; i < narrow.Count; i++)
                if (!string.Equals(narrow[i].Name, wide[i].Name, StringComparison.Ordinal) ||
                    !string.Equals(narrow[i].Type?.Name, wide[i].Type?.Name, StringComparison.Ordinal))
                    return false;
            return wide.Skip(narrow.Count).All(f => f.Default is not null);
        }

        static string Fields(List<FieldDecl> f) =>
            f.Count == 0 ? "{ }" : "{ " + string.Join(", ", f.Select(x => x.Name + ": " + (x.Type?.Name ?? "infer"))) + " }";
    }

    /// VS0220 is the same name with other fields; this is the other half, the same thing under another name.
    /// `$Position2d` is a new component that nothing reads — hosts, collision and Coop look for `$Position` —
    /// so the identity just does not draw or move. A warning, not an error: the name may truly mean something
    /// else, and renaming it to say what is the fix either way.
    private void CheckLookalikeShapes(BundleDecl bundle)
    {
        // The standards: the stdlib's core shapes, and the registry's (D36) — but not inside the registry itself,
        // which is where they are declared.
        var standards = new Dictionary<string, string>(Vocabulary.CoreShapes, StringComparer.Ordinal);
        if (!_ownerKey.Equals(Vocabulary.RegistryBundle, StringComparison.Ordinal))
            foreach (var (key, shape) in Index.Shapes)
                if (key.StartsWith(Vocabulary.RegistryBundle + ".", StringComparison.Ordinal))
                    standards.TryAdd(shape.Name, shape.Doc ?? "the registry's");
        void Walk(IEnumerable<Decl> members)
        {
            foreach (var m in members)
            {
                if (m is PublicatorDecl p) { Walk(p.Members); continue; }
                if (m is not ShapeDecl s || Vocabulary.LookalikeOf(s.Name, standards) is not { } standard) continue;
                bool core = Vocabulary.CoreShapes.ContainsKey(standard);
                _diag.Warning("VS0411",
                    $"'${s.Name}' looks like the standard '${standard}' ({standards[standard]}). " +
                    (core ? $"Hosts, collision and Coop read '${standard}' by name and never see '${s.Name}'. "
                          : $"Every bundle that uses the registry's word reads '${standard}' and never sees '${s.Name}'. ") +
                    $"Use '${standard}'; if it means something else, name what is different (`veinc vocab` lists the words; docs/VOCABULARY.md).",
                    s.Span);
            }
        }
        Walk(bundle.Members);
    }

    // ---- D36: the registry ---------------------------------------------------------------------------------

    private bool IsRegistry => _ownerKey.Equals(Vocabulary.RegistryBundle, StringComparison.Ordinal);

    /// The registry's word of that name and kind, from the index (`Vein.Registry.<Domain>.<Name>`); null inside the
    /// registry itself, or when it has none.
    /// This bundle's own `keyed("…")` marks (D37).
    private readonly Dictionary<string, MarkDecl> _keyedOwn = new(StringComparer.Ordinal);

    /// The bundle (`author.Bundle`) that issues the keyed mark #name (D37), or null when #name is not keyed.
    private string? KeyedIssuer(string name)
    {
        if (_keyedOwn.ContainsKey(name)) return _ownerKey;
        foreach (var (key, mark) in Index.Marks)
            if (mark.Keyed && mark.Name == name) return string.Join(".", key.Split('.').Take(2));
        return null;
    }

    /// A keyed mark is given only by the bundle that declares it (D37): anywhere else, `mark`, `unmark` or a shard
    /// carrying it is VS0427. False when it was refused here.
    private bool NotGivenHere(string mark, string doing, SourceSpan at)
    {
        if (KeyedIssuer(mark) is not { } issuer || issuer == _ownerKey) return true;
        _diag.Error("VS0427", $"#{mark} is keyed by {issuer} (D37): only that bundle gives it, to whoever shows its secret, so " +
            $"you cannot {doing}. Read it freely (`audience #{mark}`, `carries #{mark}`, `target … #{mark}`); to hold it, send " +
            $"{issuer} the secret it gave you and it marks you.", at);
        return false;
    }

    /// VS0429: a keyed mark of this bundle with no secret — no line in the project's vein.keys and no VEIN_KEYS file —
    /// is a door with no key: nobody can ever open it. A warning, since a deployment may supply VEIN_KEYS later.
    private void CheckKeyedSecrets()
    {
        if (_keyedOwn.Count == 0 || Environment.GetEnvironmentVariable("VEIN_KEYS") is { Length: > 0 }) return;
        var keys = _projectDir is null ? KeysFile.Empty : KeysFile.Load(_projectDir);
        foreach (var (name, decl) in _keyedOwn)
            if (!keys.Has(name))
                _diag.Warning("VS0429", $"#{name} is keyed, but {KeysFile.FileName} (beside .veinproj) has no `#{name} = \"…\"` line " +
                    $"and VEIN_KEYS names no file, so no secret can ever open it. `veinc keys new #{name}` writes one.", decl.Span);
    }

    private (string Key, T Value)? RegistryWord<T>(IReadOnlyDictionary<string, T> index, string name)
    {
        if (IsRegistry) return null;
        string prefix = Vocabulary.RegistryBundle + ".";
        foreach (var kv in index)
            if (kv.Key.StartsWith(prefix, StringComparison.Ordinal) && kv.Key.EndsWith("." + name, StringComparison.Ordinal)
                && kv.Key.LastIndexOf('.') == kv.Key.Length - name.Length - 1)
                return (kv.Key, kv.Value);
        return null;
    }

    /// Is this event declaration (this bundle's, a needed one's, or a qualified one's) a copy of the registry's word
    /// whose fields fit? Then it IS the registry's event: the bare key, one channel (D36). The registry's own
    /// declaration counts too, so every way of naming the word lands on the same key.
    private bool IsRegistryCopy(string name, EventDecl decl)
    {
        string prefix = Vocabulary.RegistryBundle + ".";
        var reg = Index.Events.FirstOrDefault(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)
                                                 && kv.Key.EndsWith("." + name, StringComparison.Ordinal)
                                                 && kv.Key.LastIndexOf('.') == kv.Key.Length - name.Length - 1).Value;
        return reg is not null && (ReferenceEquals(reg, decl)
            || FieldsFit(decl.Members.OfType<FieldDecl>().ToList(), reg.Members.OfType<FieldDecl>().ToList()));
    }

    /// Do a bundle's own fields fit the registry's — the fields both have agree in type, and every field only one has
    /// carries a default? The rule events already unify by (AppLinker.UnifyEvent), so such a copy IS the word.
    private static bool FieldsFit(IReadOnlyList<FieldDecl> mine, IReadOnlyList<FieldDecl> registry)
    {
        foreach (var f in mine)
        {
            var other = registry.FirstOrDefault(r => r.Name == f.Name);
            if (other is null) { if (f.Default is null) return false; continue; }
            if (!string.Equals(f.Type?.Name, other.Type?.Name, StringComparison.Ordinal)) return false;
        }
        return registry.Where(r => mine.All(m => m.Name != r.Name)).All(r => r.Default is not null);
    }

    private readonly Dictionary<string, bool> _mergedShared = new(StringComparer.Ordinal);

    /// D36, converging: two or more bundles each SHARE an event of one name, and every two of them fit — the same type
    /// and default where both have a field, a default on a field only one has (AppLinker.UnifyEvent's rule). Then they
    /// are ONE event, the bare key a registry word has: developers who made `@Healed` the same afternoon meet on it
    /// before the registry does. Fields that do not fit keep each bundle its own (samples/bundle_collisions), said by
    /// VS0426. A name the registry has is the registry's (IsRegistryCopy); a name one bundle alone shares keeps its
    /// owned key, so no program's keys move until a second bundle shares the word.
    private bool MergedShared(string name)
    {
        if (_mergedShared.TryGetValue(name, out var known)) return known;
        var group = SharedEventsNamed(name);
        bool merged = !Index.Events.Keys.Any(k => k.StartsWith(Vocabulary.RegistryBundle + ".", StringComparison.Ordinal) && k.EndsWith("." + name, StringComparison.Ordinal))
            && group.Select(g => g.Owner).Distinct().Count() >= 2
            && group.All(a => group.All(b => ReferenceEquals(a.Decl, b.Decl) || EventsFit(a.Decl, b.Decl)));
        return _mergedShared[name] = merged;
    }

    /// Every shared event of this name, by owner (`author.Bundle`) — this bundle's own too, when its file is not on the
    /// search path. The stdlib's are bare already and are left out.
    private List<(string Owner, EventDecl Decl)> SharedEventsNamed(string name)
    {
        var group = Index.Events
            .Where(kv => kv.Key.EndsWith("." + name, StringComparison.Ordinal) && !kv.Key.StartsWith("Vein.", StringComparison.Ordinal))
            .Select(kv => (Owner: string.Join(".", kv.Key.Split('.').Take(2)), Decl: kv.Value))
            .ToList();
        if (_events.TryGetValue(name, out var own) && own.Shared && !_ownerKey.StartsWith("Vein.", StringComparison.Ordinal)
            && group.All(g => g.Owner != _ownerKey))
            group.Add((_ownerKey, own));
        return group;
    }

    /// Two event declarations that link as one (AppLinker.UnifyEvent): the fields both have agree in type and default,
    /// and a field only one has carries a default.
    private static bool EventsFit(EventDecl a, EventDecl b)
    {
        var x = a.Members.OfType<FieldDecl>().ToList();
        var y = b.Members.OfType<FieldDecl>().ToList();
        if (!FieldsFit(x, y) || !FieldsFit(y, x)) return false;
        foreach (var f in x)
            if (y.FirstOrDefault(g => g.Name == f.Name) is { } g && !SameDefault(f.Default, g.Default)) return false;
        return true;

        static bool SameDefault(Expr? p, Expr? q) =>
            p is null ? q is null
            : q is not null && (ReferenceEquals(p, q) || p is LiteralExpr l && q is LiteralExpr m && Equals(l.Value, m.Value));
    }

    /// A bundle's own declaration of a registry word (D36): it lands on the registry's — a shape unifies by name, a mark
    /// is the registry's one mark, an event whose fields fit takes the registry's bare key — so it is said as a NOTE:
    /// VS0424 "remove yours", or VS0425 "yours differs" when the fields do not fit (then a shape clashes (VS0332) in an
    /// app with a bundle that uses the registry's, and an event stays the bundle's own). A note, not a warning: a word
    /// a program declared before the registry had it is not a mistake (the owner, 2026-11-11).
    private void CheckRegistryCopies(BundleDecl bundle)
    {
        // Not the registry, and not the stdlib: the registry copies the stdlib's core words, never the reverse.
        if (IsRegistry || _ownerKey.StartsWith("Vein.", StringComparison.Ordinal)) return;
        void Walk(IEnumerable<Decl> members)
        {
            foreach (var m in members)
            {
                switch (m)
                {
                    case PublicatorDecl p: Walk(p.Members); break;
                    case ShapeDecl s when RegistryWord(Index.Shapes, s.Name) is { } word:
                        Note(s.Span, "$" + s.Name, word.Key, word.Value.Doc,
                            FieldsFit(s.Members.OfType<FieldDecl>().ToList(), word.Value.Members.OfType<FieldDecl>().ToList()), "shape");
                        break;
                    // A standard mark (`#Gameplay`) was always one mark, declared freely by every bundle (D32): no note.
                    case MarkDecl k when !Vocabulary.StandardMarks.Contains(k.Name) && RegistryWord(Index.Marks, k.Name) is { } word:
                        Note(k.Span, "#" + k.Name, word.Key, word.Value.Doc, true, "mark");
                        break;
                    case EventDecl e when RegistryWord(Index.Events, e.Name) is { } word:
                        Note(e.Span, "@" + e.Name, word.Key, word.Value.Doc,
                            FieldsFit(e.Members.OfType<FieldDecl>().ToList(), word.Value.Members.OfType<FieldDecl>().ToList()), "event");
                        break;
                    // Another bundle shares an event of this name, with fields that do not fit: the two stay apart.
                    case EventDecl e when e.Shared && !MergedShared(e.Name)
                                          && SharedEventsNamed(e.Name).FirstOrDefault(g => g.Owner != _ownerKey) is { Owner: not null } other:
                        _diag.Info("VS0426", $"@{e.Name} is shared by {other.Owner} too, with fields that do not fit yours, so the " +
                            "two stay apart: a bundle hearing theirs never hears yours. If they mean the same thing, agree on the " +
                            $"fields (a field only one has needs a default) and they become one event — or ask the registry for it " +
                            $"(`veinc vocab propose '@{e.Name}' …`).", e.Span);
                        break;
                }
            }
        }
        Walk(bundle.Members);

        void Note(SourceSpan at, string word, string key, string? meaning, bool fits, string kind)
        {
            string what = meaning is { Length: > 0 } ? $" ({meaning})" : "";
            if (fits)
                _diag.Info("VS0424", $"{word} is a registry word{what}: every bundle can use it with no declaration. Remove " +
                    $"yours — it already is the registry's, the same {kind} every other bundle that names {word} uses.", at);
            else
                _diag.Info("VS0425", $"{word} is a registry word{what}, and yours has other fields, so it is not the registry's " +
                    (kind == "event" ? "event: it stays your own, and bundles hearing the registry's never hear yours. "
                                     : "shape: in an app with a bundle that uses the registry's, the two clash (VS0332). ") +
                    $"Use the registry's fields, or give yours another name (`veinc vocab {word[1..]}`).", at);
        }
    }

    /// `*you.Bank.Talk.#Frozen` must name a mark that bundle SHARES — the path is the author saying whose
    /// `#Frozen` they mean, so one that names nobody's is an error rather than a quiet new mark (VS0420).
    /// A shortened path two bundles answer is VS0306, as for an event. A mark it does name counts as
    /// declared here, as one reached through `need` does (VS0218).
    private void CheckQualifiedMarks(BundleDecl bundle)
    {
        foreach (var q in bundle.Members.OfType<QualifiedMarkUse>())
        {
            string refKey = RefKey(q.Path, q.Name);
            string written = "*" + string.Join(".", q.Path) + ".#" + q.Name;
            var hits = Index.Marks.Keys.Where(k => k == refKey || k.EndsWith("." + refKey, StringComparison.Ordinal)).ToList();
            if (hits.Contains(refKey)) hits = new List<string> { refKey };

            if (hits.Count == 1) { _importedMarks.Add(q.Name); continue; }
            if (hits.Count > 1)
                _diag.Error("VS0306", $"{written} could be " +
                    string.Join(" or ", hits.Select(h => "*" + h[..h.LastIndexOf('.')] + ".#" + q.Name)) +
                    ". Qualify further: add the author.", q.Span);
            else
                _diag.Error("VS0420", $"{written} names no shared mark. The bundle must declare it inside a " +
                    $"publicator with `shared(\"…\")` above `mark #{q.Name}` — `veinc symbols` lists what it shares.", q.Span);
        }
    }

    /// A mark shared by a `use`d bundle counts as declared. The gate above stays on THIS bundle's own
    /// declarations — widening it would switch checking on for a file that never opted in, merely because
    /// something it uses declares marks. Only what counts as *known* widens.
    private void CheckDeclaredMarks()
    {
        if (_declaredMarks.Count == 0) return;

        string known = string.Join(" ", _declaredMarks.Select(m => "#" + m));
        foreach (var (name, span) in _markUses)
            if (!_declaredMarks.Contains(name) && !_importedMarks.Contains(name)
                && ResolveUsed(Index.Marks, "#", name, span) is null)
                _diag.Warning("VS0218",
                    $"Mark #{name} is not declared in this bundle. known: {known}", span);
    }

    /// VS0354: `mute #M` where nothing in this bundle could ever carry #M — a misspelt group mutes nothing
    /// and says nothing. In an app the carriers may live in another bundle; declaring `mark #M` here says
    /// so, and silences this. A registry mark (`#Daytime`, D36) is every bundle's: its carriers are anywhere.
    private void CheckMutedMarks()
    {
        foreach (var (mark, span) in _mutedMarkUses)
            if (!_shardMarks.Contains(mark) && !_declaredMarks.Contains(mark) && RegistryWord(Index.Marks, mark) is null)
            {
                string hint = Nearest(mark, _shardMarks) is { } near ? $" Did you mean #{near}?" : "";
                _diag.Warning("VS0354",
                    $"No shard in this bundle carries #{mark}, so `mute #{mark}` mutes nothing here.{hint} " +
                    $"If another bundle's shards carry it, declare `mark #{mark}` to say so.", span);
            }
    }

    private void CheckConsoleAddresses(BundleDecl bundle)
    {
        var graph = Tooling.ConsoleGraph.Analyze(bundle);
        var unresolved = graph.Unresolved.ToList();
        if (unresolved.Count == 0) return;

        string known = string.Join(" ", graph.Known.Select(a => "#" + a));
        foreach (var a in unresolved)
            _diag.Warning("VS0212",
                $"Console address #{a.Target} is never spawned (no `@Console {{ name: #{a.Target} }}` in this bundle). known: {known}",
                a.Span);
    }

    // ---- data -----------------------------------------------------------

    /// Component types for shapes this bundle ATTACHES but did not declare — a `$Shape` reaching it from
    /// the standard library or another bundle through a builder's include.
    ///
    /// Without this the attach worked and the read did not, which is the worst shape a bug can take. The
    /// entity spawned, `target $Connection #Conn` matched it, and `c.Connection.base` came back as the
    /// empty string — because a field access resolves to a component only when the module declares a
    /// component of that name (Interp.IsComponent), and an include EXPANDS FIELDS rather than importing
    /// a type. No diagnostic fired anywhere along that path.
    private readonly Dictionary<string, IrType> _importedShapes = new(StringComparer.Ordinal);

    /// `$World`, for a program whose `$Parent` and `$Position` make a hierarchy and which never named `$World`
    /// itself; null when it does not need one. RULES 13c: a parented `$Position` is LOCAL, and the runtime
    /// publishes where the identity actually is as `$World`.
    ///
    /// THE RUNTIMES COMPOSE ONLY WHAT THE PROGRAM DECLARES — `Interp.ComposeWorld` returns unless `World` is a
    /// declared shape, and the C# backend emits `__Compose` only for one — and a shape was declared only by a
    /// program that mentioned it. So a game that parented a crate and never read `$World` (it had no reason
    /// to: a host draws from it) had its children drawn at their offsets from the ORIGIN, on both runtimes,
    /// until someone wrote `run once { target $World as w { } }` to make the name appear (VeinCards #7).
    /// What `$Parent` means cannot depend on whether a word is spelled somewhere else in the program.
    ///
    /// Only the hierarchy's own shapes: a `$Parent` linking an `Entity` by `of`, and a `$Position` with
    /// x, y and z, which is what composition reads. A program's own 2D `$Position`, or a `$Parent` that is some
    /// other relation, gets nothing it did not ask for. Static, because the app linker applies the same rule
    /// to a program whose halves come from two bundles.
    internal static IrType? ImpliedWorld(IReadOnlyList<IrType> types)
    {
        IrType? Component(string name) => types.FirstOrDefault(t => t.Kind == IrTypeKind.Component && t.Name == name);
        if (Component("World") is not null || Component("Position") is not { } position || Component("Parent") is not { } parent)
            return null;
        if (!parent.Fields.Any(f => f.Name == "of" && f.Type.Name == "Entity")) return null;

        var axes = new[] { "x", "y", "z" }.Select(a => position.Fields.FirstOrDefault(f => f.Name == a)).ToList();
        if (axes.Any(f => f is null || f.Type.Name is not ("float" or "int"))) return null;

        // The same fields `Vein.Transform.Spatial.$World` declares, typed as the position they compose from.
        return new IrType("World", IrTypeKind.Component,
            axes.Select(f => new IrField(f!.Name, IrTypeRef.Of("float"), null)).ToList(),
            Array.Empty<IrEnumCase>(), null, new[] { IrAttr.Of("component") });
    }

    /// Record a non-local shape that something here attaches, so the module carries its type. A local
    /// declaration always wins — this only fills a gap, and never shadows a shape the bundle owns.
    private void RegisterImportedShape(string name, List<FieldDecl> fields)
    {
        if (_shapeFields.ContainsKey(name) || _importedShapes.ContainsKey(name)) return;

        // A `~` field keeps what it is (D24) — its kind, element, and whether it OWNS. Without it a needed bundle's
        // `$Board { ~<list> lanes: owns $Lane }` was a plain list here: ending a board left its lanes alive.
        // Checked where it is declared; copied as declared here.
        _importedShapes[name] = new IrType(
            name, IrTypeKind.Component,
            fields.Select(f => new IrField(f.Name, Ty(f.Type), ParseFold(f.Fold, f.Span), LowerDefault(f.Default))
            {
                Collection = f.Collection is { } c ? new IrCollection(c.Kind, c.Size, c.Element, c.Carries, c.Owns) { Key = c.Key, KeyCarries = c.KeyCarries } : null,
            }).ToList(),
            Array.Empty<IrEnumCase>(), null, new[] { IrAttr.Of("component") });
    }

    /// A shape named by an `attach` statement. Local ones need nothing; a non-local one has its type
    /// imported so the component can be READ back after it is written.
    ///
    /// Silent when the name resolves to nothing at all. `attach` has never diagnosed an unknown shape —
    /// it lowers to a runtime call on a bare name — and starting here would report it from the wrong
    /// place, with a message about importing rather than about the name being wrong. VS0233 already
    /// covers the ascription case; an `attach` diagnostic is its own change.
    private void RegisterAttachedShape(string name, SourceSpan span)
    {
        if (_shapeFields.ContainsKey(name)) return;      // declared here — nothing to import

        if (OwnerShapeDecl(name) is { } own)
        {
            RegisterImportedShape(name, own.Members.OfType<FieldDecl>().ToList());
            return;
        }
        if (ResolveUsed(Index.Shapes, "$", name, span)?.Value.Members.OfType<FieldDecl>().ToList() is { } fields)
            RegisterImportedShape(name, fields);
    }

    /// Inside a body imported from another bundle: the shape a bare `$name` means THERE — the owner's own, else
    /// one of a bundle the owner `need`s. Null outside an imported body, or when the owner does not know it.
    ///
    /// THE SAME RULE AS OwnerCall, for shapes. `SF ownedBy(e, owner) { attach $Owner to e { … } }` in
    /// stdlib/Core.vein runs inline in its caller, and a caller that never wrote `need "Vein.Core"` resolved
    /// `$Owner` to nothing: the attach lowered with no component type, wrote nothing, and said nothing.
    private ShapeDecl? OwnerShapeDecl(string name)
    {
        if (_importOwner is not { Length: > 0 } owner) return null;
        if (FindOwnedShapeDecl(owner + ".", name) is { } own) return own;
        if (OwnerScope(owner) is not { } scope) return null;
        var hits = Index.Shapes.Where(kv =>
        {
            var parts = kv.Key.Split('.');
            return parts.Length >= 3 && parts[^1] == name && scope.Needs.Contains(parts[0] + "." + parts[1]);
        }).ToList();
        return hits.Count == 1 ? hits[0].Value : null;
    }

    /// The marks written inside a shape body, in order, without repeats.
    private static List<string> ShapeMarksOf(ShapeDecl s) =>
        s.Members.OfType<MarkMember>().SelectMany(m => m.Marks)
                 .Distinct(StringComparer.Ordinal).ToList();

    /// The marks `$name` brings with it, resolved the same way its FIELDS are — a bare name against this
    /// bundle then `use`, a `*path` against the index, an imported builder's include against its owner.
    ///
    /// It has to resolve, rather than read the local table only, because the desugar runs at the ATTACH
    /// site and the shape is usually declared in another bundle. A name that resolves to nothing yields
    /// no marks and no diagnostic: `attach` has never reported an unknown shape, and this is not the
    /// place to start.
    private IReadOnlyList<string> MarksOfShape(
        string name, IReadOnlyList<string>? path, string? ownerKey, SourceSpan span)
    {
        if (_shapeMarks.TryGetValue(name, out var known)) return known;
        if (_shapeFields.ContainsKey(name)) return Array.Empty<string>();  // declared here, marks none

        ShapeDecl? decl = path is { Count: > 0 } ? FindShapeDecl(RefKey(path, name))
                        : ownerKey is not null ? FindOwnedShapeDecl(ownerKey, name)
                        : OwnerShapeDecl(name) ?? ResolveUsed(Index.Shapes, "$", name, span)?.Value;

        var marks = decl is null ? new List<string>() : ShapeMarksOf(decl);
        _shapeMarks[name] = marks;

        // Declared in ANOTHER bundle, so the author here never wrote the mark. Counting it as this
        // bundle's own use would demand a `mark #X` line for a name they cannot see (VS0218).
        foreach (var m in marks) _importedMarks.Add(m);
        return marks;
    }

    private ShapeDecl? FindShapeDecl(string refKey)
    {
        foreach (var kv in Index.Shapes)
            if (kv.Key == refKey || kv.Key.EndsWith("." + refKey, StringComparison.Ordinal))
                return kv.Value;
        return null;
    }

    private ShapeDecl? FindOwnedShapeDecl(string ownerKey, string name)
    {
        int firstDot = ownerKey.IndexOf('.');
        int secondDot = firstDot < 0 ? -1 : ownerKey.IndexOf('.', firstDot + 1);
        if (secondDot < 0) return null;
        string bundlePrefix = ownerKey[..(secondDot + 1)];

        foreach (var kv in Index.Shapes)
            if (kv.Key.StartsWith(bundlePrefix, StringComparison.Ordinal) &&
                kv.Key.EndsWith("." + name, StringComparison.Ordinal))
                return kv.Value;
        return null;
    }

    /// Follow an attach or detach with the marks its shape brings.
    ///
    /// Both calls go into the SAME phase's command list, so they commit together (RULES 11/12b) and a
    /// `target $GameCamera #CameraFollow` matches on the frame the shape lands. That is the whole point:
    /// an adoption shard that marks carriers afterwards can only run a frame later, and an event aimed
    /// at the identity in between is dropped rather than delayed.
    ///
    /// The target is bound to a temp first — `attach $Marked to spawn()` would otherwise spawn once per
    /// mark. Transparent, because in the interpreter an IrBlock shares its parent's locals; the name is
    /// unique so sharing costs nothing.
    private IrStmt WithShapeMarks(IrStmt core, IrExpr target, IReadOnlyList<string> marks, bool remove)
    {
        if (marks.Count == 0) return core;

        string tmp = "__att" + _identityDepth++;
        var stmts = new List<IrStmt> { new IrLet(tmp, null, target, false) };

        // The core statement was built against the original expression; rebuild it against the temp.
        stmts.Add(core is IrExprStmt { Expr: IrRuntimeCall rc }
            ? new IrExprStmt(new IrRuntimeCall(rc.Name,
                  new[] { (IrExpr)new IrLocalRef(tmp) }.Concat(rc.Args.Skip(1)).ToArray()))
            : core);

        string fn = remove ? "RemoveTag" : "AddTag";
        foreach (var m in marks)
            stmts.Add(new IrExprStmt(new IrRuntimeCall(fn,
                new IrExpr[] { new IrLocalRef(tmp), new IrTypeNameExpr(m) })));

        return new IrBlock(stmts, Transparent: true);
    }

    /// Every event name this compilation hears, in a shard or a view. Used only by VS0237.
    private readonly HashSet<string> _heardEvents = new(StringComparer.Ordinal);

    /// VS0237 — `bring B(…)` where B builds nothing and nothing hears what it emits.
    ///
    /// A builder with no `mark` and no output channel EMITS `@B` carrying its parameters (RULES 5), and
    /// that is a real, deliberate form: `*Vein.Rest.Db.&Connect` is `builder Connect { $Connection }`
    /// with no mark, and its `@Connect` is heard by the consumer. So "includes a shape but has no mark"
    /// on its own is not a mistake and must not be reported.
    ///
    /// What is a mistake is the same shape with nowhere for the event to go: a builder that is not
    /// shared, so no other bundle can hear it by path, and whose event nothing in this compilation hears
    /// either. Then `bring` runs, the world stays empty, and — the language being total — nothing is an
    /// error. That is the silent no-op this reports.
    ///
    /// A warning rather than an error, because events also unify by bare name across a linked app
    /// (RULES 20), so a sibling bundle in an app could hear `@B` without this compilation knowing.
    private void WarnBringsNothing(BringStmt br, BuilderDecl b)
    {
        if (b.Exported || _heardEvents.Contains(b.Name)) return;
        if (!b.Members.OfType<ShapeInclude>().Any()) return;       // no shapes: emitting is the point
        if (b.Members.OfType<FieldDecl>().Any(f => f.Name is "markup" or "code" or "css")) return;

        _diag.Warning("VS0237",
            $"`bring {b.Name}(…)` creates nothing. Builder '{b.Name}' includes a shape but nothing marks " +
            $"it, so it emits `@{b.Name}` instead of building an identity (RULES 5) — and no `hear " +
            $"@{b.Name}` exists here, nor is '{b.Name}' shared for another bundle to hear. Add `mark " +
            $"#{b.Name}` to the builder, or a mark to one of its shapes, to make it build an identity.",
            br.Span);
    }

    /// `builder BigCoin from Coin { value = 5 }` — flatten a variant into the builder it effectively is.
    ///
    /// A builder is already a prefab; what was missing was NAMING a set of its arguments. The two ways to
    /// say "a coin worth five" were to type it at every call site, or to write a second builder repeating
    /// the shape list — which DUPLICATES the definition rather than deriving from it, so the day `Coin`
    /// gains a shape the copy silently stops being a coin and nothing says so.
    ///
    /// Returns the base's members followed by the variant's own additions, plus the parameters the
    /// variant FIXES. Base members come first so the base's positional order is unchanged: a variant adds
    /// to the end, and existing `bring Coin(…)` call sites keep meaning what they meant.
    ///
    /// FIXED BY NAME, NEVER BY POSITION, and that is the whole feature. Fixing slot 4 would break the
    /// moment the base gained a shape — which is exactly the failure of writing a second builder, brought
    /// back in a new spelling. A fixed parameter is then not a parameter at all: it consumes no argument,
    /// so `bring BigCoin(x, y, z)` passes the base's REMAINING slots positionally.
    private (List<Node> Members, Dictionary<string, Expr> Fixed, string? Root) FlattenVariant(
        BuilderDecl b, string? ownerKey, SourceSpan span)
    {
        var members = new List<Node>();
        var fixedArgs = new Dictionary<string, Expr>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // The chain, base-most first. A variant of a variant is worth allowing — somebody will write one
        // — and costs only the visited set that stops a cycle from hanging the compiler.
        var chain = new List<(BuilderDecl Decl, string? Owner)>();
        var cur = b;
        string? curOwner = ownerKey;
        while (true)
        {
            if (!seen.Add(cur.Name))
            {
                _diag.Error("VS0239",
                    $"Builder '{cur.Name}' varies itself, directly or through a chain — " +
                    $"{string.Join(" from ", chain.Select(c => c.Decl.Name))} from {cur.Name}. " +
                    "A variant fixes a base's arguments, so the chain has to end somewhere.", span);
                break;
            }
            chain.Add((cur, curOwner));
            if (cur.Base is not { } baseName) break;

            var found = ResolveBuilderNamed(baseName, curOwner, span);
            if (found is null)
            {
                _diag.Error("VS0238",
                    $"`builder {cur.Name} from {baseName}` names no builder. A variant fixes the arguments " +
                    "of a builder that exists — check the spelling, or `need` the bundle that declares it.",
                    span);
                break;
            }
            (curOwner, cur) = (found.Value.Owner, found.Value.Decl);
        }
        chain.Reverse();

        // Base-most members first, each carrying its OWN bundle: a bare `$Prize` inside an imported base
        // means a shape beside THAT base, not one beside the variant. Qualifying it here is what lets the
        // whole flattened body lower against the variant's bundle afterwards.
        foreach (var (decl, owner) in chain)
            foreach (var m in decl.Members)
                members.Add(owner is null ? m : Qualify(m, owner));

        // Then the fixes. A field whose name matches a parameter the members above supply is a FIX;
        // anything else stays an ordinary member and the usual rules apply to it (an output channel makes
        // a fragment builder, a loose field on an identity template is VS0206).
        var supplied = ExpandMembers(members, ownerKey: null).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var kept = new List<Node>();
        foreach (var m in members)
        {
            // NEVER the output channel. `markup = "<b>…</b>"` is also a FieldDecl with a default and no
            // type, and eating it as a "fix" turned every fragment builder into one that emits
            // `@<BuilderName>` — it stopped being an @Html builder at all.
            if (m is FieldDecl { Default: { } value } f && f.Type is null
                && !OutputFields.Contains(f.Name) && supplied.Contains(f.Name))
            {
                fixedArgs[f.Name] = value;      // a later variant in the chain overrides an earlier fix
                continue;
            }
            kept.Add(m);
        }

        foreach (var name in fixedArgs.Keys)
            if (!supplied.Contains(name))
                _diag.Warning("VS0240",
                    $"`{b.Name}` fixes '{name}', which is not a parameter of '{b.Base}'.", span);

        // The base the chain ENDS at — `GoldCoin from BigCoin from Coin` is a Coin, which is the sentence
        // a palette or a hover wants to write.
        return (kept, fixedArgs, chain.Count > 1 ? chain[0].Decl.Name : null);
    }

    /// A bare `$Shape` include rewritten to name the bundle it belongs to, so the flattened variant no
    /// longer depends on which bundle is lowering it.
    private Node Qualify(Node member, string ownerKey)
    {
        if (member is not ShapeInclude { Path.Count: 0 } si) return member;
        if (OwnedShapeKey(ownerKey, si.Shape) is not { } key) return member;

        var parts = key.Split('.');
        return si with { Path = parts[..^1] };
    }

    /// The index key of a shape belonging to `ownerKey`'s bundle — `kit.Collectable.Pickups.Prize`.
    private string? OwnedShapeKey(string ownerKey, string name)
    {
        int firstDot = ownerKey.IndexOf('.');
        int secondDot = firstDot < 0 ? -1 : ownerKey.IndexOf('.', firstDot + 1);
        if (secondDot < 0) return null;
        string prefix = ownerKey[..(secondDot + 1)];

        foreach (var kv in Index.Shapes)
            if (kv.Key.StartsWith(prefix, StringComparison.Ordinal) &&
                kv.Key.EndsWith("." + name, StringComparison.Ordinal))
                return kv.Key;
        return null;
    }

    /// Look a builder up the way `bring` does: this bundle first, then the bundles it needs.
    private (BuilderDecl Decl, string? Owner)? ResolveBuilderNamed(string name, string? fromOwner, SourceSpan span)
    {
        // A base named inside an IMPORTED builder means one beside it, in its own bundle.
        if (fromOwner is not null && ResolveOwnedBuilder(fromOwner, name) is { } owned) return owned;
        if (_builders.TryGetValue(name, out var local)) return (local, null);
        if (ResolveUsed(Index.Builders, "&", name, span) is { } hit) return (hit.Value, hit.Key);
        return null;
    }

    private (BuilderDecl Decl, string? Owner)? ResolveOwnedBuilder(string ownerKey, string name)
    {
        int firstDot = ownerKey.IndexOf('.');
        int secondDot = firstDot < 0 ? -1 : ownerKey.IndexOf('.', firstDot + 1);
        if (secondDot < 0) return null;
        string prefix = ownerKey[..(secondDot + 1)];

        foreach (var kv in Index.Builders)
            if (kv.Key.StartsWith(prefix, StringComparison.Ordinal) &&
                kv.Key.EndsWith("." + name, StringComparison.Ordinal))
                return (kv.Value, kv.Key);
        return null;
    }

    /// Whether a builder constructs an IDENTITY rather than emitting a fragment or an event.
    ///
    /// A `mark` member says so outright (RULES 5). A shape that BRINGS marks says the same thing, and has
    /// to count: otherwise moving `mark #Hero` out of the builder and into `shape $Hero { …, #Hero }` —
    /// the same line, written one level in — silently turns an identity template into one that emits, and
    /// `bring Hero(…)` stops creating anything. Nothing would report it; the world would just be empty.
    private bool BuildsIdentity(BuilderDecl b, string? ownerKey)
    {
        // A loom IS an identity template (D23): each record is one identity, whether or not it wears a
        // mark — so `loom<Json> Npc { $Npc }` builds an Npc, it does not emit @Npc.
        if (b.Loom is not null) return b.Members.Any(m => m is ShapeInclude or MarkMember);
        if (b.Members.OfType<MarkMember>().Any()) return true;
        foreach (var si in b.Members.OfType<ShapeInclude>())
            if (MarksOfShape(si.Shape, si.Path, ownerKey, si.Span).Count > 0) return true;
        return false;
    }

    private IEnumerable<IrType> LowerShape(ShapeDecl s)
    {
        UseTypes(s.Members);
        var fields = new List<IrField>();
        var extraEnums = new List<IrType>();
        foreach (var member in s.Members)
        {
            if (member is FieldDecl f)
            {
                CheckMoneyFloat("$" + s.Name + "." + f.Name, f.Name, f.Type, f.Default, f.Span);
                fields.Add(new IrField(f.Name, Ty(f.Type), ParseFold(f.Fold, f.Span), LowerDefault(f.Default)) { Collection = CheckCollection(f) });
            }
            else if (member is EnumDecl en)
                extraEnums.Add(LowerEnum(en, scope: s.Name));
        }

        // The marks the shape brings. Written HERE by this author, so they count as this bundle's uses
        // and a bundle that declares marks must declare these too (VS0218) — the same as writing the
        // mark in a builder. Recorded on the type as well, so the IR says what the shape implies rather
        // than leaving it visible only in the desugared attach sites.
        var marks = ShapeMarksOf(s);
        foreach (var m in marks) UseMark(m, s.Span);

        var attrs = new List<IrAttr> { IrAttr.Of("component") };
        if (marks.Count > 0) attrs.Add(IrAttr.Of("marks", marks.Cast<object?>().ToArray()));

        yield return new IrType(s.Name, IrTypeKind.Component, fields, Array.Empty<IrEnumCase>(),
            s.Doc, attrs);
        foreach (var e in extraEnums) yield return e;
    }

    private IrType LowerType(TypeDecl t)
    {
        UseTypes(t.Fields);
        return new(t.Name, IrTypeKind.Struct,
            t.Fields.Select(f => new IrField(f.Name, Ty(f.Type), ParseFold(f.Fold, f.Span), LowerDefault(f.Default))).ToList(),
            Array.Empty<IrEnumCase>(), t.Doc, Array.Empty<IrAttr>());
    }

    private IrExpr? LowerDefault(Expr? e) => e is null ? null : LowerExpr(e);
    private IrTypeRef Ty(TypeRef? t) => t is null ? IrTypeRef.Of("infer") : LowerTypeRef(t);

    /// Expand an event/builder body to ordered (name, type, default) fields — `$Shape` includes pull
    /// in the shape's fields; `$Shape.field` pulls one.
    ///
    /// `ownerKey` names the bundle this body was IMPORTED from, and is null for a body declared here.
    /// It matters because a bare include means "a shape beside me", and for an imported builder that is
    /// its bundle's shapes rather than the consumer's.
    /// `From` is the `$Shape` an include contributed the parameter, null for one declared inline. Needed
    /// because two includes may each contribute a field of the same NAME — `builder Both { $A $B }` with
    /// `rank` in both gives two parameters called `rank` — and picking the first silently would be a
    /// wrong answer no output would reveal.
    ///
    /// `report: false` is for a lookup made only to RECORD a signature (vein.lock): the same body has
    /// already been expanded once with its warnings, and a second VS0210 for one include is noise.
    /// `slots`, when given, receives one entry per returned parameter saying which include it came from.
    private List<(string Name, TypeRef? Type, Expr? Default, string? From)> ExpandMembers(
        IEnumerable<Node> members, string? ownerKey = null, bool report = true, List<Slot>? slots = null)
    {
        var list = new List<(string, TypeRef?, Expr?, string?)>();
        int member = 0;
        foreach (var m in members)
        {
            member++;
            if (m is FieldDecl f)
            {
                list.Add((f.Name, f.Type, f.Default, null));
                slots?.Add(new Slot(f.Name, f.Type, f.Default is not null, null, false, null, member));
            }
            else if (m is ShapeInclude si)
            {
                var (key, fs) = IncludeFields(si, ownerKey, report);

                if (fs is not null)
                {
                    if (si.Field is not null)
                    {
                        var one = fs.FirstOrDefault(x => x.Name == si.Field);
                        if (one is not null)
                        {
                            list.Add((one.Name, one.Type, si.Default ?? one.Default, si.Shape));
                            slots?.Add(new Slot(one.Name, one.Type, (si.Default ?? one.Default) is not null, key, false, fs, member, si.Path.Count > 0));
                        }
                        else if (report) _diag.Warning("VS0211", $"Shape '{RefText(si)}' has no field '{si.Field}'.", si.Span);
                    }
                    else
                        foreach (var sf in fs.Where(BringsAValue))
                        {
                            list.Add((sf.Name, sf.Type, sf.Default, si.Shape));
                            slots?.Add(new Slot(sf.Name, sf.Type, sf.Default is not null, key, true, fs, member, si.Path.Count > 0));
                        }
                }
                else if (report) _diag.Warning("VS0210", $"Unknown shape '{RefText(si)}' in include.", si.Span);
            }
        }
        return list;
    }

    /// The fields a `$Shape` include brings, and the index key of the shape when it came from the bundle
    /// index (null for a shape declared here). THE ONE RESOLVER: the identity walk binds through this and
    /// `ExpandMembers` lists through it, so the two cannot disagree about which shape an include means.
    ///
    /// A qualified include reaches another bundle's SHARED shapes. A bare one resolves beside its own
    /// declaration: the owner's bundle when this body was imported, otherwise local first and then
    /// whatever this bundle `need`s.
    private (string? Key, List<FieldDecl>? Fields) IncludeFields(ShapeInclude si, string? ownerKey, bool report = true)
    {
        if (si.Path.Count > 0) return FindExternalShape(si.Path, si.Shape) is { } ext ? (ext.Key, ext.Fields) : (null, null);
        if (ownerKey is not null) return FindOwnedShape(ownerKey, si.Shape) is { } own ? (own.Key, own.Fields) : (null, null);
        if (_shapeFields.TryGetValue(si.Shape, out var local)) return (null, local);
        return ResolveUsed(Index.Shapes, "$", si.Shape, si.Span, report) is { } used
            ? (used.Key, used.Value.Members.OfType<FieldDecl>().ToList())
            : (null, null);
    }

    /// The index key a `*Path.member` reference is looking for, with any alias expanded.
    ///
    /// `*C.Fx.Damage` under `use Combat as C` becomes `Combat.Fx.Damage`, which the suffix matchers then
    /// line up against `alice.Combat.Fx.Damage` exactly as a hand-written path would. Only the FIRST
    /// segment is substituted: an alias names a bundle, and a publicator or a member that happens to
    /// share the alias's spelling is not one.
    ///
    /// Every `*` lookup goes through here so an alias works the same in every position — a call, a
    /// shape include, an event, a builder. Six call sites built this string by hand before, and an alias
    /// honoured in five of them would be worse than one honoured in none.
    private string RefKey(IReadOnlyList<string> path, string name)
    {
        if (path.Count == 0) return name;

        string head = _aliases.TryGetValue(path[0], out var bundle) ? bundle : path[0];
        return path.Count == 1
            ? head + "." + name
            : head + "." + string.Join(".", path.Skip(1)) + "." + name;
    }

    /// Every shared event a written `*` path can mean: the path itself, or the path as a SUFFIX of
    /// `Author.Bundle.Publicator` — which is what lets `*Banjo.Api.@Strum` stand for bob's. An exact
    /// match is the only answer when there is one.
    private List<KeyValuePair<string, EventDecl>> QualifiedEvents(IReadOnlyList<string> path, string name)
    {
        string refKey = RefKey(path, name);
        var hits = Index.Events.Where(kv => kv.Key == refKey || kv.Key.EndsWith("." + refKey, StringComparison.Ordinal)).ToList();
        return hits.Any(kv => kv.Key == refKey) ? hits.Where(kv => kv.Key == refKey).ToList() : hits;
    }

    /// An event reference that several bundles answer, reported ONCE, where it was written.
    ///
    /// Bare: two needed bundles both export it — VS0216, the warning samples/bundle_collisions explains.
    /// The lookups behind a reference (payload check, import, key, use note) each used to report it, with
    /// no position, so one `emit @Strum` printed `:0:0: warning VS0216` three or four times.
    ///
    /// Qualified: a SHORTENED path that several bundles answer is VS0306. Picking one would be a guess,
    /// and keying it as written reached nobody — `*Api.@Strum` with three kits declaring `@Strum`
    /// compiled cleanly and woke none of their `hear`s.
    private void CheckEventRef(IReadOnlyList<string> path, string name, SourceSpan span)
    {
        if (path.Count == 0)
        {
            if (!_events.ContainsKey(name)) ResolveUsed(Index.Events, "@", name, span);
            return;
        }
        var hits = QualifiedEvents(path, name);
        if (hits.Count > 1)
            _diag.Error("VS0306", $"*{string.Join(".", path)}.@{name} could be " +
                string.Join(" or ", hits.Select(h => "*" + h.Key[..h.Key.LastIndexOf('.')] + ".@" + name)) +
                ". Qualify further: add the author.", span);
    }

    /// Resolve a BARE name against the bundles this one `need`s — the widening half of what `need` does.
    ///
    /// Called only after every local lookup has missed, so a local declaration always wins. A `need`
    /// names a bundle, not a publicator, so the publicator segment is skipped: index keys are
    /// `Author.Bundle[.Publicator].Name`, and a match needs the author, the bundle and the member to
    /// line up. That is the same "qualify only as far as you need" rule the `*` matchers already use.
    ///
    /// Ambiguity is reported rather than guessed at. It can only arise in code that says `use`, so the
    /// warning cannot reach a program that compiles today.
    /// Returns the index KEY as well as the value: a `fn`/`SF` is not used directly but re-resolved by
    /// path through ImportExternalFunction, which needs the key to build one.
    private (string Key, T Value)? ResolveUsed<T>(
        IReadOnlyDictionary<string, T> index, string sigil, string name, SourceSpan span, bool report = true)
        where T : class
    {
        var hits = UsedHits(index, name);
        if (hits.Count == 0) return null;
        if (hits.Count == 1) return hits[0];

        if (report)
            _diag.Warning("VS0216",
                $"'{sigil}{name}' is ambiguous across the bundles in scope — {string.Join(" and ", hits.Select(h => "*" + h.Key[..(h.Key.LastIndexOf('.') + 1)] + sigil + name))}. "
                + "Qualify the reference to choose one.", span);
        return null;
    }

    /// Every needed bundle's member called `name` — what `ResolveUsed` chooses from. Separate so tooling
    /// can NAME the candidates of an ambiguity instead of only learning there was one.
    private List<(string Key, T Value)> UsedHits<T>(IReadOnlyDictionary<string, T> index, string name)
    {
        var hits = new List<(string Key, T Value)>();
        if (_needed.Count > 0)
            foreach (var kv in index)
            {
                var parts = kv.Key.Split('.');
                if (parts.Length < 3 || !string.Equals(parts[^1], name, StringComparison.Ordinal)) continue;
                // AUTHOR AND BUNDLE, not the bundle segment alone. Matching on `parts[1]` was how one
                // author's `Combat` and another's became indistinguishable — both hit, and the ambiguity
                // warning then resolved the reference to nothing.
                if (_needed.Contains(parts[0] + "." + parts[1], StringComparer.Ordinal)) hits.Add((kv.Key, kv.Value));
            }
        // THE REGISTRY, LAST (D36): a word nothing declared or needed answers is the registry's, with no `need` — so a
        // bundle that writes `$Health` or `@Died` speaks with every other that does. Last, so a `need` still chooses.
        if (hits.Count == 0 && RegistryWord(index, name) is { } word) hits.Add(word);
        return hits;
    }

    /// A qualified include's target: the stdlib's SHARED shapes, matched on a path suffix so you qualify
    /// only as far as you need to be unique — the same rule as `bring *Author.Bundle.&Builder(…)`.
    private List<FieldDecl>? ResolveExternalShape(IReadOnlyList<string> path, string name) =>
        FindExternalShape(path, name)?.Fields;

    /// …with the index key, which `vein.lock` needs to say WHOSE shape an include brought in.
    private (string Key, List<FieldDecl> Fields)? FindExternalShape(IReadOnlyList<string> path, string name)
    {
        string refKey = RefKey(path, name);
        foreach (var kv in Index.Shapes)
            if (kv.Key == refKey || kv.Key.EndsWith("." + refKey, StringComparison.Ordinal))
                return (kv.Key, kv.Value.Members.OfType<FieldDecl>().ToList());
        return null;
    }

    /// Resolve a shared cross-bundle `fn`/`SF` and lower it into THIS module under a collision-proof name,
    /// returning that name (null when it doesn't resolve). Matched on a path suffix like every other
    /// qualified reference. Recursive: an imported function may itself call another.
    private string? ImportExternalFunction(IReadOnlyList<string> path, string name, SourceSpan span)
    {
        string refKey = RefKey(path, name);
        var hit = Index.Functions
            .FirstOrDefault(kv => kv.Key == refKey || kv.Key.EndsWith("." + refKey, StringComparison.Ordinal));
        if (hit.Value is null)
        {
            _diag.Warning("VS0213", $"Unknown function '*{refKey}' — the call will do nothing.", span);
            return null;
        }
        return ImportFunction(hit.Key, hit.Value);
    }

    /// The owner bundle's own declarations, read once per owner: its functions (shared or not) and the bundles
    /// it `need`s. What a bare call INSIDE a body imported from it resolves against (see OwnerCall).
    private readonly Dictionary<string, (Dictionary<string, FuncDecl> Funcs, List<string> Needs)?> _ownerScopes = new(StringComparer.Ordinal);

    private (Dictionary<string, FuncDecl> Funcs, List<string> Needs)? OwnerScope(string owner)
    {
        if (_ownerScopes.TryGetValue(owner, out var known)) return known;
        (Dictionary<string, FuncDecl>, List<string>)? scope = null;
        try
        {
            if (Index.Owners.TryGetValue(owner, out var file))
            {
                var unit = BundleLoader.Load(file, new DiagnosticBag());
                var bundle = unit.Bundles.FirstOrDefault(b => (b.Author ?? "") + "." + b.Name == owner);
                if (bundle is not null)
                {
                    IEnumerable<Decl> All(IEnumerable<Decl> ms) => ms.SelectMany(m => m is PublicatorDecl p ? All(p.Members) : new[] { m });
                    var funcs = new Dictionary<string, FuncDecl>(StringComparer.Ordinal);
                    foreach (var f in All(bundle.Members).OfType<FuncDecl>()) funcs.TryAdd(f.Name, f);
                    // Its needs where Lower collects them: the top level and inside publicators (AppResolver.Needs).
                    scope = (funcs, AppResolver.Needs(bundle).Select(n => n.Key).ToList());
                }
            }
        }
        catch { /* an unreadable owner: its bare calls resolve the old way */ }
        _ownerScopes[owner] = scope;
        return scope;
    }

    /// A bare `name(…)` inside a body imported from `owner`: the function it means there — the owner's own
    /// (a sibling, shared or not), else one the owner `need`s — keyed and declared for ImportFunction. Null
    /// when the owner does not know the name; the call then resolves the old way.
    ///
    /// THE BODY MEANS WHAT ITS AUTHOR WROTE. A library's fn calling its own helper, or a function of a bundle
    /// the library needs, was resolved against the bundle that CALLED the library — which neither declares
    /// the helper nor needs the library's dependencies — so it answered empty (VS0234, or nothing at all), and
    /// every library author had to qualify their own calls. A package built on a package is what VeinChain
    /// pays for, so this had to mean the same thing however deep the chain of `need`s runs.
    private (string Key, FuncDecl Decl)? OwnerCall(string owner, string name)
    {
        if (OwnerScope(owner) is not { } scope) return null;
        if (scope.Funcs.TryGetValue(name, out var own)) return (owner + "._own." + name, own);
        var hits = Index.Functions.Where(kv =>
        {
            var parts = kv.Key.Split('.');
            return parts.Length >= 3 && parts[^1] == name && scope.Needs.Contains(parts[0] + "." + parts[1]);
        }).ToList();
        return hits.Count == 1 ? (hits[0].Key, hits[0].Value) : null;
    }

    /// Lower a declaration from another bundle into THIS module under a collision-proof name (its key with
    /// dots made underscores), once. Recursive: an imported function may itself call another.
    private string ImportFunction(string key, FuncDecl decl)
    {
        var hit = new KeyValuePair<string, FuncDecl>(key, decl);
        string mangled = hit.Key.Replace('.', '_');
        if (_imported.ContainsKey(mangled)) return mangled;

        _imported[mangled] = null!;                       // reserve first: the body may recurse into itself
        // The body is the OTHER bundle's code. What it calls is that bundle's business, not a use this
        // program made, so nothing inside it is recorded in or checked against vein.lock.
        IrFunction lowered;
        var outerOwner = _importOwner;
        var owned = Owned(hit.Key);
        _importOwner = owned[..Math.Max(0, owned.LastIndexOf('.'))];
        _importDepth++;
        // THE BODY LOWERS IN ITS OWN SCOPE, not the caller's. A function is imported the first time a call
        // to it is lowered, which is often inside a `target … as a` — and with that binding still in scope,
        // `max(a, b)`'s own parameter `a` lowered as the identity `a` (IrSelfRef). The interpreter looked
        // the name up and found the parameter anyway; the C# backend emitted the loop's entity variable,
        // which does not exist in a function, so any program whose first `max` or `sqrt` sat inside
        // `target … as a` or `as v` did not compile and quietly ran on the interpreter instead.
        var outerBinds = _targetBinds.ToList();
        var outerCarried = _carried.ToList();
        _targetBinds.Clear();
        _carried.Clear();
        try { lowered = LowerFunc(hit.Value) with { Name = mangled }; }
        finally
        {
            _importDepth--;
            _importOwner = outerOwner;
            _targetBinds.Clear();
            _targetBinds.AddRange(outerBinds);
            _carried.Clear();
            _carried.AddRange(outerCarried);
        }
        // Tagged with WHERE IT CAME FROM. Every bundle that calls `print` imports its own copy under
        // this same mangled name, and the app linker then saw the name twice and warned (VS0333) that
        // two bundles had "declared" it — advising a rename of a function neither of them wrote. The
        // tag lets the linker tell one external declaration imported twice from two real declarations.
        lowered = lowered with { Attrs = lowered.Attrs.Append(IrAttr.Of("imported", hit.Key)).ToList() };
        _imported[mangled] = lowered;
        return mangled;
    }

    /// A `fn`/`SF` call whose argument count does not match the declaration.
    ///
    /// Nothing checked this at all, in either direction, and the results were quiet nonsense:
    /// `add(1, 2, 3, 4)` returned 3 (the extras ignored), `add(1)` returned 1 (the missing `b` read as
    /// nothing), and `add()` returned 0. Every one of those is a plausible-looking number.
    ///
    /// What actually lands in one parameter slot, from the five things that can decide it.
    ///
    /// Binding is POSITIONAL and there are no named arguments, so reaching a late parameter meant
    /// retyping every value in front of it — `bring Panel("Danger", "This deletes the table.",
    /// "panel warn", "#aa4444")` repeats a body and a class that were not changing, purely to arrive at
    /// `accent`. `base` is the placeholder for that: "whatever the declaration said", written once per
    /// slot instead of copied.
    ///
    ///   `base` with a default      the declared default
    ///   `base` without one        a typed zero, and VS0231 — the author expected a default to exist
    ///   an ordinary expression   itself
    ///   nothing, with a default  the declared default (the trailing-defaults case)
    ///   nothing, with `?`        a typed zero
    private IrExpr BindArg(Expr? arg, Expr? paramDefault, TypeRef? type, bool fillRest,
                           string owner, string param)
    {
        if (arg is DefaultArgExpr d)
        {
            if (paramDefault is not null) return LowerExpr(paramDefault);

            // Not silently a zero. `base` is a claim about the DECLARATION — that there is a default to
            // take — and when there is not, the author is holding a wrong picture of the signature.
            _diag.Warning("VS0231",
                $"'{owner}' parameter '{param}' has no default, so `base` fills it with a typed zero. " +
                "Give the field a default in its shape, or pass a value.", d.Span);
            return ZeroLiteral(type?.Name ?? "string");
        }

        if (arg is not null) return LowerExpr(arg);
        if (paramDefault is not null) return LowerExpr(paramDefault);
        if (fillRest) return ZeroLiteral(type?.Name ?? "string");
        return new IrLiteral(null, IrLiteralKind.Int);
    }

    /// A LITERAL argument against the type its parameter declares.
    ///
    /// Deliberately literals only, and deliberately not a type checker. `IrExpr.ResolvedType` is never
    /// assigned and there is no inference pass, so the type of `a + b` or `row.title` is genuinely
    /// unknown here — guessing would produce false positives on correct code, which is the one thing a
    /// warning must not do. A literal needs no inference: `bring Row(42, "not-a-number")` against
    /// `{ title: string, rank: int }` is wrong on the face of it, and that is the mistake people
    /// actually make.
    ///
    /// Only the four primitives are judged. A parameter typed `Mark`, `Entity`, or a shape name is
    /// skipped rather than guessed at, and an int passed to a float is fine — widening, not a mismatch.
    private void CheckLiteralType(Expr? arg, TypeRef? declared, string owner, string param)
    {
        if (arg is null || declared is null) return;

        // `-1` parses as a negation around a literal, and it is still a literal argument to a reader.
        var lit = arg as LiteralExpr
               ?? (arg is UnaryExpr { Op: UnOp.Neg, Operand: LiteralExpr inner } ? inner : null);
        if (lit is null) return;

        string want = declared.Name;
        string got = lit.Kind switch
        {
            LiteralKind.String => "string",
            LiteralKind.Bool => "bool",
            LiteralKind.Float or LiteralKind.Percent => "float",
            _ => "int",
        };

        if (want is not ("string" or "int" or "float" or "bool")) return;   // not ours to judge
        if (want == got) return;
        if (want == "float" && got == "int") return;                        // widening is not a mistake

        _diag.Warning("VS0230",
            $"{owner} parameter '{param}' is {want}, but this argument is {got}. Nothing converts it — " +
            "the value lands exactly as written and every later read sees the wrong kind.", lit.Span);
    }

    /// Unlike a builder parameter, a `fn`/`SF` parameter cannot carry a default — `Param` has no slot
    /// for one — so the count is exact in both directions and there is no optional tail to allow for.
    private void CheckCallArity(FuncDecl decl, string name, IReadOnlyList<Expr> args, SourceSpan span)
    {
        for (int i = 0; i < args.Count && i < decl.Params.Count; i++)
            CheckLiteralType(args[i], decl.Params[i].Type, $"'{name}'", decl.Params[i].Name);

        int total = decl.Params.Count, got = args.Count;
        if (got == total) return;

        _diag.Warning("VS0229",
            $"'{name}' takes {total} argument(s) and got {got}. " +
            (got > total
                ? "The extra ones are evaluated and discarded."
                : "The missing ones read as empty, which prints as nothing and compares as less than 1."),
            span);
    }

    /// Every built-in's argument count, as (min, max). `substring` is the only one with an optional
    /// argument — `substring(s, start)` runs to the end, `substring(s, start, length)` takes a length.
    ///
    /// This table exists because the built-ins are TOTAL: a wrong call answers an empty value rather
    /// than crashing, which is the right choice at runtime and useless at the keyboard. `substring("h")`
    /// is "", `int()` is 0, `chr()` is "" — every one of them indistinguishable from a real answer, and
    /// none of them reported by anything until here. `fn` calls have had this check since VS0229; the
    /// built-ins simply never got one.
    private static readonly Dictionary<string, (int Min, int Max)> PrebuiltArity = new(StringComparer.Ordinal)
    {
        ["spawn"] = (0, 0), ["here"] = (0, 0), ["random"] = (0, 0),
        ["pick"] = (1, 1), ["len"] = (1, 1), ["toJson"] = (1, 1), ["fromJson"] = (1, 1),
        ["lines"] = (1, 1), ["words"] = (1, 1), ["trim"] = (1, 1), ["chars"] = (1, 1),
        ["code"] = (1, 1), ["chr"] = (1, 1), ["upper"] = (1, 1), ["lower"] = (1, 1),
        ["int"] = (1, 1), ["float"] = (1, 1), ["string"] = (1, 1), ["bool"] = (1, 1),
        ["isNumber"] = (1, 1), ["args"] = (0, 0), ["now"] = (0, 0), ["sort"] = (1, 1), ["remove"] = (2, 2),
        ["join"] = (2, 2), ["split"] = (2, 2), ["contains"] = (2, 2), ["startsWith"] = (2, 2),
        ["endsWith"] = (2, 2), ["indexOf"] = (2, 2), ["substring"] = (2, 3), ["replace"] = (3, 3),
        ["slice"] = (2, 3), ["padLeft"] = (2, 3), ["padRight"] = (2, 3), ["env"] = (1, 1),
        ["cryptoKeys"] = (0, 0), ["cryptoPublic"] = (1, 1), ["cryptoSeal"] = (3, 3), ["cryptoOpen"] = (3, 3),
        ["cryptoFingerprint"] = (1, 1), ["cryptoLock"] = (2, 2), ["cryptoUnlock"] = (2, 2), ["cryptoHash"] = (1, 1),
        ["cryptoToken"] = (1, 1), ["cryptoSign"] = (2, 2), ["cryptoVerify"] = (3, 3)
    };

    /// A bare `name(…)` that reached the end of lowering: every other case has already claimed the calls
    /// it recognises, so what arrives here is a built-in or a name that does not exist.
    ///
    /// THE SECOND ONE USED TO COMPILE. `parse("3")` — no such function — lowered to a call the
    /// interpreter answered with null, so it built an .exe, ran, and printed nothing. A misspelt
    /// built-in did the same: `isNumbre(x)` was empty, and an empty value is falsy, so a guard written
    /// with a typo in it let everything through. Nothing anywhere said the name was unknown.

    private void CheckBareCall(NameExpr n, IReadOnlyList<Expr> args, SourceSpan span)
    {
        if (PrebuiltArity.TryGetValue(n.Name, out var arity))
        {
            if (args.Count >= arity.Min && args.Count <= arity.Max) return;

            string wants = arity.Min == arity.Max ? arity.Min.ToString()
                                                  : $"{arity.Min} or {arity.Max}";
            _diag.Warning("VS0235",
                $"'{n.Name}' takes {wants} argument(s) and got {args.Count}. " +
                (args.Count > arity.Max
                    ? "The extra ones are evaluated and discarded."
                    : "A missing one reads as empty, so this answers the same thing for every input."),
                span);
            return;
        }

        if (_localFuncs.Contains(n.Name)) return;

        // `near` is a place, and only where `on` takes one (D35): never a value to keep or count.
        if (n.Name == "near")
        {
            _diag.Error("VS0421",
                "`near(who, r)` is the place form of `on`, not a function: `target $Shape on near(who, 8.0) as x { … }` " +
                "walks every identity within 8 of who.", span);
            return;
        }

        string hint = Nearest(n.Name) is { } near ? $" Did you mean '{near}'?" : "";
        _diag.Error("VS0234",
            $"Unknown function '{n.Name}'.{hint} It is not built in and no `fn` or `SF` declares it, " +
            "so the call answers nothing — which reads as empty text, zero, and false.", span);
    }

    /// D13: an SF is called `do name(…)`, an fn bare — so a line that changes things says so where it is
    /// written, not only where the function is declared. Checked against the declaration, so the error
    /// names the right spelling either way.
    private void CheckCallMarker(CallExpr c, string name, FuncDecl decl)
    {
        bool isSf = decl.IsPure;   // the parser's `isSf`
        if (c.ViaDo == isSf) return;

        string call = c.Callee is StarRefExpr star ? "*" + string.Join(".", star.Path) + "." + name : name;
        var at = c.Callee is NameExpr n ? n.Span : c.Span;
        _diag.Error("VS0341", isSf
            ? $"'{name}' is an SF, and an SF call says so — write `do {call}(…)`. `do` marks a line that changes things."
            : $"'{name}' is an fn, which changes nothing — call it bare: `{call}(…)`. `do` is only for an SF.", at);
    }

    /// The closest known name within two edits, so a typo names its own fix. Two rather than three
    /// because at three edits the "suggestion" starts being a different function, and a confident wrong
    /// hint costs more than no hint.
    private string? Nearest(string name) => Nearest(name, PrebuiltArity.Keys.Concat(_localFuncs));

    /// The same rule over an explicit candidate set — bundle names, for `need`; template names, for a `.vss` line.
    internal static string? Nearest(string name, IEnumerable<string> candidates)
    {
        string? best = null;
        int bestDist = 3;

        foreach (string cand in candidates)
        {
            int d = Distance(name, cand);
            if (d < bestDist) { bestDist = d; best = cand; }
        }

        return best;
    }

    private static int Distance(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1),
                                  prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }

        return prev[b.Length];
    }

    /// The `fn`/`SF` a qualified `*A.B.P.name` refers to. Same suffix match ImportExternalFunction uses,
    /// kept separate because that one has the side effect of importing the body.
    private (string Key, FuncDecl Decl)? ResolveExternalFunc(IReadOnlyList<string> path, string name)
    {
        string refKey = RefKey(path, name);
        var hit = Index.Functions.FirstOrDefault(kv =>
            kv.Key == refKey || kv.Key.EndsWith("." + refKey, StringComparison.Ordinal));
        return hit.Value is null ? null : (hit.Key, hit.Value);
    }

    /// `bring Builder(…)` with fewer arguments than the builder has required parameters.
    ///
    /// Too MANY has been VS0204 since builders existed; too few was silent, and it is the worse of the
    /// two: the row is built, the missing parameter is empty, and the program carries on with a value it
    /// believes is real. `bring Row("only-title")` against `{ title, rank }` produces a row whose rank
    /// prints as nothing at all.
    ///
    /// A parameter with a DEFAULT is optional, and `bring X(…)?` (FillRest) asks for the rest to be
    /// filled with typed zeros — both are deliberate, and neither is reported.
    private void CheckTooFewArgs(BringStmt br, string builder,
                                 List<(string Name, TypeRef? Type, Expr? Default, string? From)> prms)
    {
        // Types first, so a call with the right count but the wrong kinds is still reported.
        for (int i = 0; i < br.Args.Count && i < prms.Count; i++)
            CheckLiteralType(br.Args[i], prms[i].Type, $"`bring {builder}`", prms[i].Name);

        if (br.FillRest) return;

        // Only a TRAILING run of defaulted parameters is optional, because binding is POSITIONAL and
        // there are no named arguments: an argument cannot skip past a default to reach what follows it.
        // So `{ x, y = 99, z }` is three required slots, not two — `bring T(1, 2)` puts 2 into `y` and
        // leaves `z` empty. Counting defaults instead of finding the last required one made exactly that
        // case pass silently, which is the bug this check exists to catch.
        int required = 0;
        for (int i = 0; i < prms.Count; i++) if (prms[i].Default is null) required = i + 1;
        if (br.Args.Count >= required) return;

        var missing = prms.Take(required).Skip(br.Args.Count).Select(p => p.Name);
        _diag.Warning("VS0228",
            $"`bring {builder}` needs {required} argument(s) and got {br.Args.Count} — " +
            $"{string.Join(", ", missing)} will be empty. Add the value, or write its empty value " +
            "(\"\", 0, false) to leave it empty on purpose — the Quick Fix writes them.", br.Span);
    }

    /// `emit @E { … }` against @E's declaration.
    ///
    /// A payload is a free-form map at runtime, which is what makes this worth checking at compile time:
    /// a key that matches no field is not an error anywhere later, it is simply a key nobody reads. So
    /// `emit @Order { item: "nails", quantity: 9 }` against `{ item, qty }` drops the 9 on the floor and
    /// every stage stays silent — the quietest mistake available in the language.
    ///
    /// UNKNOWN fields are reported and MISSING ones are not. A missing field reads as empty, which is
    /// load-bearing: `@Fetch` gained `headers` after programs were already emitting it with three
    /// fields, and those programs still mean what they did. A field that matches nothing has no such
    /// defence — nobody writes one on purpose.
    private void CheckEmitPayload(EmitStmt em)
    {
        if (em.Fields.Count == 0) return;

        // WITH ITS OWNER, or expanding the payload looks for the event's `$Shape` includes in the
        // bundle doing the EMITTING. `emit *Vein.Input.Keyboard.@KeyDown` then failed to find `$Key`
        // and warned VS0210 against stdlib/Input.vein — a warning about the library, raised while
        // compiling a program that had done nothing wrong.
        var (owner, decl) = ResolveEventOwned(em.EventPath, em.Event);
        if (decl is null) return;    // an event this bundle cannot see: not this check's business

        var known = ExpandMembers(decl.Members, owner);
        if (known.Count == 0) return;

        foreach (var f in em.Fields)
        {
            var match = known.FirstOrDefault(k => string.Equals(k.Name, f.Name, StringComparison.Ordinal));
            if (match.Name is null)
            {
                _diag.Warning("VS0227",
                    $"@{em.Event} has no field '{f.Name}', so this value is dropped. It takes: " +
                    string.Join(", ", known.Select(k => k.Name)) + ".", f.Span);
                continue;
            }
            CheckLiteralType(f.Value, match.Type, $"@{em.Event} field", f.Name);
        }
    }

    /// The event a bare or qualified `@Name` refers to: declared here, reached by a `*A.B.P.` path, or
    /// pulled in by `use`. Null when nothing matches — including the runtime's own built-ins, which have
    /// no declaration to check against.
    private EventDecl? ResolveEvent(IReadOnlyList<string> path, string name)
    {
        if (path.Count > 0)
            return QualifiedEvents(path, name) is [var only] ? only.Value : null;
        if (_events.TryGetValue(name, out var local)) return local;

        // Then a `use`d bundle. `use Web` makes `@Request` mean *Vein.Web.Http.@Request, and the payload
        // is that declaration's — the same widening rule bare calls and marks already follow.
        return ResolveUsed(Index.Events, "@", name, default, report: false)?.Value;
    }

    /// The same lookup as `ResolveEvent`, keeping the index KEY — the bundle that declared the event.
    ///
    /// The key is load-bearing for exactly the reason the builder branch of RegisterImportedEvent gives
    /// for its own: an event's `$Shape` includes belong to the bundle that DECLARED it. Expanding
    /// `event @KeyDown { $Key }` against the bundle doing the HEARING looked for a local `$Key`, did not
    /// find one, and warned VS0210 against stdlib/Input.vein's own source — pointing at the library for
    /// a mistake in the importer, with the payload coming out empty either way.
    ///
    /// Null key for a local event, which needs no owner: `ExpandMembers` then resolves against this
    /// bundle, which is where the shape is.
    private (string? Key, EventDecl? Decl) ResolveEventOwned(IReadOnlyList<string> path, string name, bool report = false)
    {
        if (path.Count > 0)
            return QualifiedEvents(path, name) is [var only] ? (only.Key, only.Value) : (null, null);

        if (_events.TryGetValue(name, out var local)) return (null, local);

        var used = ResolveUsed(Index.Events, "@", name, default, report);
        return (used?.Key, used?.Value);
    }

    /// <summary>The routing identity of an event: `Author.Bundle.Name`.</summary>
    /// <remarks>
    /// <para>
    /// THE ONE PLACE THE OWNER IS KEPT. `ResolveEventOwned` has always computed it and the caller
    /// threw it away one line later, so `@Dispatch` from two authors became one event in one queue.
    /// Everything downstream keys on the string this returns — `Interp._handlers`, `Interp._events`,
    /// the payload type the C# backend generates — so they all gain the distinction together, which
    /// is the only way the two runtimes stay in step.
    /// </para>
    /// <para>
    /// <b>THE STANDARD LIBRARY KEEPS BARE NAMES.</b> Not as an exception grudgingly carved out, but
    /// because it is the half of the problem that does not exist there: the stdlib is the vocabulary
    /// every program already agrees on, and the runtime IS its implementation. There is one console
    /// to write to, one clock, one keyboard. `Interp` fires `@Message`, `@Input`, `@Ticked`,
    /// `@KeyDown` and the rest itself, by name, and `Drain` dispatches `@Print` and `@Send` by
    /// comparing the name — qualify those and the runtime stops recognising its own events.
    ///
    /// Third-party bundles are where the problem is real, because their authors cannot coordinate.
    /// So `Vein.*` is bare and everything else is owned, which is also the boundary a reader already
    /// has in their head.
    /// </para>
    /// </remarks>
    private string EventKey(IReadOnlyList<string> path, string name)
    {
        if (Interp.HostEvents.Contains(name) || Interp.RuntimeEvents.Contains(name)) return name;

        // A WRITTEN PATH IS THE ANSWER, whether or not the index can resolve it. Asking
        // `ResolveEventOwned` first and falling back to "mine" made the key depend on the bundle
        // index being populated: in a project the two sides agreed, and in a bare temp directory the
        // emitter said `me.Alpha.Ready` while the hearer said `me.Beta.Ready` and the event vanished.
        // The owner is written right there in `*me.Alpha.Signals.@Ready`; nothing needs looking up.
        if (path.Count > 0)
        {
            // An alias is the head of the path, not an author — `need "zenith.Courier" as C` makes
            // `*C.Post.@Dispatch` mean Courier's, and the key has to be the bundle's, not `C`'s.
            //
            // A SHORTENED path (`*Banjo.Api.@Strum`, `*Api.@Strum`) starts at the bundle or the
            // publicator, not the author, so the written head is not the owner: the one bundle the index
            // matches is. Keyed as written it was `Banjo.Api.Strum`, which nothing hears.
            string owner = _aliases.TryGetValue(path[0], out var aliased) ? aliased
                         : path.Count < 3 && QualifiedEvents(path, name) is [var only]
                             ? string.Join(".", only.Key.Split('.').Take(2))
                         : path.Count >= 2 ? path[0] + "." + path[1]
                         : path[0];
            if (owner.StartsWith("Vein.", StringComparison.Ordinal)) return name;
            // D36: that bundle's event is a copy of the registry's, so it is the registry's — the key its emitter uses.
            var declared = Index.Events.FirstOrDefault(kv => kv.Key.StartsWith(owner + ".", StringComparison.Ordinal)
                                                          && kv.Key.EndsWith("." + name, StringComparison.Ordinal)).Value;
            // And a shared event other bundles share too, fitting, is the one they all share (MergedShared).
            return declared is not null && (IsRegistryCopy(name, declared) || MergedShared(name)) ? name : owner + "." + name;
        }

        // Bare: mine if I declare it, else whatever a `need` widened it to (RULES 18).
        //
        // THE STDLIB TEST APPLIES TO MY OWN EVENTS TOO. `stdlib/Diagnostics.vein` emits its own
        // `@DiagnosticRaised`, and `Interp` raises that event itself when a shard faults — qualify
        // the library's own emit and the language's `catch` stops catching.
        // D36: a bundle's own copy of a registry event, with fields that fit, IS the registry's — the bare key, one
        // channel with every bundle that names it. A copy that does not fit stays the bundle's own (VS0425 says so).
        // So is a shared event another bundle shares with fields that fit (MergedShared).
        if (_events.TryGetValue(name, out var own)) return IsRegistryCopy(name, own) || (own.Shared && MergedShared(name)) ? name : Mine(name);

        var (key, needed) = ResolveEventOwned(path, name);
        if (needed is not null && (IsRegistryCopy(name, needed) || MergedShared(name))) return name;   // a needed bundle's copy, the same

        // UNKNOWN OWNER MEANS BARE, not "mine". An event this bundle neither declares nor can resolve
        // is one the RUNTIME raises — `@DiagnosticRaised` when a shard faults, `@Ticked`, `@Spawned`,
        // an event a builder implies — and those arrive under their plain names. Guessing that an
        // unresolved name belongs to the bundle that mentioned it made the whole diagnostics
        // subsystem stop catching, because `hear @DiagnosticRaised` became a private event of the
        // hearer. Qualify only where the owner is actually known; everywhere else behave as before.
        if (key is null) return name;

        return key.StartsWith("Vein.", StringComparison.Ordinal) ? name : Owned(key);
    }

    /// <summary>An event this bundle declares: bare inside the standard library, owned everywhere else.</summary>
    private string Mine(string name) =>
        _ownerKey.StartsWith("Vein.", StringComparison.Ordinal) ? name : _ownerKey + "." + name;

    /// <summary>`a.B.Pub.Name` from the bundle index, reduced to the `a.B.Name` used as the key.</summary>
    private static string Owned(string indexKey)
    {
        var parts = indexKey.Split('.');
        return parts.Length < 3 ? indexKey : parts[0] + "." + parts[1] + "." + parts[^1];
    }

    private static string RefText(ShapeInclude si) =>
        si.Path.Count > 0 ? "*" + string.Join(".", si.Path) + ".$" + si.Shape : "$" + si.Shape;

    /// The type of an event's `from`. Named with a `Vein` prefix because it shares a namespace with the
    /// program's own types in generated code, and a user shape called `Provenance` is perfectly legal.
    public const string ProvenanceType = "VeinProvenance";

    /// The entries of a lowered `carries` (after the subject, a name and an is-shape flag each; an excluded
    /// mark's name wrapped in `not`) — the one reading the interpreter, the C# backend and Lanes share.
    public static IEnumerable<(string Name, bool IsShape, bool Excluded)> CarriesTerms(IrRuntimeCall carries)
    {
        for (int i = 1; i + 1 < carries.Args.Count; i += 2)
        {
            var (name, excluded) = carries.Args[i] is IrUnary { Op: IrUnOp.Not, Operand: IrTypeNameExpr n }
                ? (n, true) : ((IrTypeNameExpr)carries.Args[i], false);
            yield return (name.Name, carries.Args[i + 1] is IrLiteral { Value: true }, excluded);
        }
    }

    /// The declaration for it — emitted into any module that declares an event, so a consumer can type
    /// `d.from.kind` without knowing anything the IR does not say.
    ///
    /// `name` and `kind` only. `Interp.FromOf` also carries `identity`, `shapes` and `marks`, and those
    /// are the AUDIENCE barrier's inputs. A program asks about marks and shapes with `d.from carries #M`
    /// (D20) rather than reading the lists, and that question is what a runtime must reproduce.
    private static IrType ProvenanceDecl() => new(
        ProvenanceType, IrTypeKind.Struct,
        new[]
        {
            new IrField("name", IrTypeRef.Of("string"), null),
            new IrField("kind", IrTypeRef.Of("string"), null),
        },
        Array.Empty<IrEnumCase>(),
        "Who emitted an event: the First-Class object's name and kind.",
        new[] { IrAttr.Of("provenance") });

    private IrType LowerEvent(EventDecl e)
    {
        UseTypes(e.Members);
        foreach (var m in e.Members.OfType<FieldDecl>()) CheckMoneyFloat("@" + e.Name + "." + m.Name, m.Name, m.Type, m.Default, m.Span);
        // VS0423: every event carries `origin` and `source` as its envelope (AddPayloadTail). A field the event declares
        // under one of those names takes the envelope's place: the interpreter keeps it, but a host reading the event
        // (VeinGame.EventsOf, VeinWagon's answers) takes it for the envelope and drops it — items.Loot's `source` did.
        // Only an Entity: that is what the envelope's are (Interp.IsTail), so a `source: string` (a sound, a model) is the
        // event's own and reaches a host whole.
        foreach (var m in e.Members.OfType<FieldDecl>().Where(f => f.Name is "origin" or "source" && f.Type?.Name == "Entity"))
            _diag.Warning("VS0423", $"`@{e.Name}.{m.Name}`: every event already carries `{m.Name}` (who emitted it, and from where), " +
                $"so a host takes this field for that and drops it. Name it for what it is: `what`, `item`, `giver`…", m.Span);
        // A field's fold is written on the event's own field; an included shape's field takes its type's default.
        var declared = e.Members.OfType<FieldDecl>().Where(f => f.Fold is not null).GroupBy(f => f.Name).ToDictionary(g => g.Key, g => g.First());
        var fields = OneFieldPerName(e, ExpandMembers(e.Members))
            .Select(m => PayloadField(e.Name, m.Name, Ty(m.Type), declared.GetValueOrDefault(m.Name), LowerDefault(m.Default))).ToList();
        _payloadFolds[EventKey(Array.Empty<string>(), e.Name)] = fields.GroupBy(f => f.Name).ToDictionary(g => g.Key, g => g.First().Fold);
        // Every event carries its emitter's identity and its provenance — see AddPayloadTail.
        AddPayloadTail(fields);
        return new IrType(EventKey(Array.Empty<string>(), e.Name), IrTypeKind.Message, fields, Array.Empty<IrEnumCase>(), e.Doc,
            new[] { IrAttr.Of("message"), IrAttr.Of("origin", "auto") });
    }

    /// An event's fields, one per name. A field named again beside the include that brought it —
    /// `event @Found { $Stats, hp: int folds sum }` — is that field given a fold (the include copies a shape's fields,
    /// not their folds): one field, where the include put it, its default from the inline one when that has one. A
    /// type that differs, or a name two includes bring, is VS0410: a payload has one field per name. `report: false`
    /// for another bundle's event, said where it is declared.
    private List<(string Name, TypeRef? Type, Expr? Default, string? From)> OneFieldPerName(
        EventDecl e, List<(string Name, TypeRef? Type, Expr? Default, string? From)> expanded, bool report = true)
    {
        var diag = report ? _diag : new DiagnosticBag();
        var kept = new List<(string Name, TypeRef? Type, Expr? Default, string? From)>();
        foreach (var f in expanded)
        {
            int at = kept.FindIndex(k => k.Name == f.Name);
            if (at < 0) { kept.Add(f); continue; }
            var was = kept[at];
            var inline = was.From is null ? was : f.From is null ? f : default;
            if (was.From is not null && f.From is not null || was.From is null && f.From is null)
                diag.Error("VS0410", $"`@{e.Name}.{f.Name}` is declared twice{(was.From is not null && f.From is not null ? $", by ${was.From} and ${f.From}" : "")}: " +
                    "a payload has one field per name. Rename one, or include the one field you need (`$Shape.field`).", e.Span);
            else if (Ty(was.Type).ToString() != Ty(f.Type).ToString())
                diag.Error("VS0410", $"`@{e.Name}.{f.Name}` is {Ty(f.Type)} here but {Ty(was.Type)} in ${(was.From ?? f.From)}: naming an " +
                    "included field again gives it a fold, and keeps its type.", e.Span);
            else kept[at] = was with { Default = inline.Default ?? was.Default ?? f.Default };
        }
        return kept;
    }

    /// A payload field and its FOLD (docs/PAYLOAD-FOLDS.md): every hearer of one event reads the payload as it was
    /// emitted, a write is that hearer's contribution, and once all have run the field's fold combines them — so
    /// which shard was registered first decides nothing. With no `folds`: `union` for a set, `merge` for a map,
    /// `only` for everything else (at most one value may be written; two different ones are a conflict).
    private IrField PayloadField(string ev, string name, IrTypeRef type, FieldDecl? decl, IrExpr? def)
    {
        string kind = type.Name;
        FoldReducer fold = kind == "set" ? FoldReducer.Union : kind == "map" ? FoldReducer.Merge : FoldReducer.Only;
        string? text = null;
        if (decl?.Fold is { } written)
        {
            FoldReducer? chosen = written switch
            {
                "sum" => FoldReducer.Sum, "min" => FoldReducer.Min, "max" => FoldReducer.Max,
                "all" => FoldReducer.All, "any" => FoldReducer.Any, "only" => FoldReducer.Only,
                "append" => FoldReducer.Append, "append sorted" => FoldReducer.AppendSorted,
                "union" => FoldReducer.Union, "merge" => FoldReducer.Merge,
                _ when written.StartsWith("join:", StringComparison.Ordinal) => FoldReducer.Join,
                _ => null,
            };
            if (written is "first" or "replace")
                _diag.Error("VS0405", $"`@{ev}.{name} folds {written}`: on a payload, `{written}` means the hearer registered " +
                    "first (or last) wins — the order this fold exists to remove. A payload field takes `only` (the default: one " +
                    "writer), `sum`, `min`, `max`, `all`, `any`, `join \"…\"`, `append`, `union` or `merge`.", decl.Span);
            else if (chosen is null)
                _diag.Error("VS0200", $"Unknown payload fold '{written}' on `@{ev}.{name}`. Use only/sum/min/max/all/any/join \"…\"/" +
                    "append/append sorted/union/merge.", decl.Span);
            else if (!PayloadFoldFits(chosen.Value, kind))
                _diag.Error("VS0406", $"`@{ev}.{name}: {type} folds {written.Replace("join:", "join ")}` — {FoldNeeds(chosen.Value)}.", decl.Span);
            else
            {
                fold = chosen.Value;
                if (fold == FoldReducer.Join) text = written["join:".Length..];
            }
        }
        return new IrField(name, type, fold, def) { FoldText = text };

        // An undeclared type (`infer`) is not refused: what it holds is only known at run time.
        static bool PayloadFoldFits(FoldReducer f, string kind) => kind == "infer" || f switch
        {
            FoldReducer.Sum => kind is "int" or "float",
            FoldReducer.Min or FoldReducer.Max => kind is "int" or "float" or "string",
            FoldReducer.All or FoldReducer.Any => kind == "bool",
            FoldReducer.Join => kind == "string",
            FoldReducer.Append or FoldReducer.AppendSorted => kind == "list",
            FoldReducer.Union => kind == "set",
            FoldReducer.Merge => kind == "map",
            _ => true,
        };
        static string FoldNeeds(FoldReducer f) => f switch
        {
            FoldReducer.Sum => "`sum` adds numbers: an int or a float",
            FoldReducer.Min or FoldReducer.Max => "`min`/`max` compare numbers or strings",
            FoldReducer.All or FoldReducer.Any => "`all`/`any` combine bools",
            FoldReducer.Join => "`join` joins strings",
            FoldReducer.Append or FoldReducer.AppendSorted => "`append` adds to a list",
            FoldReducer.Union => "`union` combines sets",
            _ => "`merge` combines maps",
        };
    }

    private IrType LowerEnum(EnumDecl e, string? scope)
    {
        string name = scope is null ? e.Name : $"{scope}.{e.Name}";
        var cases = e.Cases.Select((c, i) => new IrEnumCase(c, i)).ToList();
        return new IrType(name, IrTypeKind.Enum, Array.Empty<IrField>(), cases, null, Array.Empty<IrAttr>());
    }

    private FoldReducer? ParseFold(string? fold, SourceSpan span)
    {
        if (fold is null) return null;
        return fold switch
        {
            "sum" => FoldReducer.Sum, "min" => FoldReducer.Min, "max" => FoldReducer.Max,
            "replace" => FoldReducer.Replace, "first" => FoldReducer.First,
            "all" => FoldReducer.All, "any" => FoldReducer.Any,
            _ => Unknown()
        };
        FoldReducer? Unknown()
        {
            _diag.Error("VS0200", $"Unknown fold reducer '{fold}'. Use sum/min/max/replace/first/all/any.", span);
            return FoldReducer.Replace;
        }
    }

    private IrTypeRef LowerTypeRef(TypeRef t)
        => new(t.Name, t.Args.Select(LowerTypeRef).ToList(), t.Nullable);

    // ---- functions ------------------------------------------------------

    /// A program's own `fn`/`SF` cannot take a built-in's name (VS0361). The interpreter called the program's
    /// function and compiled code the built-in, so `fn pick` (core.Loot) and `fn join` (an advanced sample) each
    /// computed one thing on `veinc run` and another in a game, with nothing said. The same rule `use` already
    /// follows (VS0217): a built-in name means one thing everywhere. The standard library, which wraps
    /// built-ins on purpose, and imported bodies are not this program's declarations.
    private void CheckBuiltinName(FuncDecl f)
    {
        if (_importDepth > 0 || _ownerKey.StartsWith("Vein.", StringComparison.Ordinal)) return;
        if (Interp.PrebuiltNames.Contains(f.Name))
            _diag.Error("VS0361", $"`{f.Name}` is a built-in function — a `fn`/`SF` of that name would run on one " +
                "runtime and the built-in on the other. Give it another name.", f.Span);
    }

    private IrFunction LowerFunc(FuncDecl f)
    {
        CheckBuiltinName(f);
        CheckFallsOff(f);
        return LowerFuncBody(f);
    }

    /// VS0395: an `fn … return T` with a path that reaches its end. There it answers EMPTY (Interp.CallUser's
    /// `return null; // fell off the end`), not 0 and not false, and nothing says so at run time: `f(0)` of
    /// `fn f(x: int) return int { if x > 0 { return 1 } }` printed as nothing, and `f(0) == 0` is false.
    /// Warned at the declaration, where the missing `return` belongs.
    ///
    /// CONSERVATIVE, so it never fires on a function that cannot fall off. A block returns when any statement
    /// in it does; an `if` when it has an `else` and both branches return; a `match` when every arm returns and
    /// it has an `else` or names every case of an enum. A loop never counts: `while`, `repeat` and `target` may
    /// run zero times, and a `while` is stopped at 100,000 passes. Left alone: an SF (it emits, VS0105), an fn
    /// that declares no result, and a body imported from another bundle (its own bundle's compile reports it).
    private void CheckFallsOff(FuncDecl f)
    {
        if (f.IsPure || f.Return is not { Name: not "void" } result || _importDepth > 0 || Returns(f.Body)) return;
        string type = SignatureLock.TypeText(result);
        _diag.Warning("VS0395",
            $"`{f.Name}` is declared `return {type}`, but a path through it reaches the end without a `return`, and " +
            $"there it answers empty — not 0, not false — so `{f.Name}(…) == 0` is false. End the body with a `return`, " +
            "or give the `if` (or `match`) an `else` that returns; a `return` inside a loop does not count, since the " +
            "loop may not run.", f.Span);
    }

    /// Whether every path through `s` ends in a `return` (see CheckFallsOff).
    private bool Returns(Stmt? s) => s switch
    {
        ReturnStmt => true,
        Block b => b.Statements.Any(Returns),
        IfStmt i => i.Else is Stmt otherwise && Returns(i.Then) && Returns(otherwise),
        MatchStmt m => m.Arms.All(a => Returns(a.Body)) && (m.Else is not null ? Returns(m.Else) : NamesEveryCase(m)),
        _ => false,
    };

    /// A `match` with no `else` whose arms name every case of one of this bundle's enums. Its subject's type is
    /// not known yet, so arms covering an enum are taken to be a match over it — which can only err towards
    /// not warning.
    private bool NamesEveryCase(MatchStmt m)
    {
        var named = m.Arms.Where(a => !a.IsMark).Select(a => a.CaseName).ToHashSet(StringComparer.Ordinal);
        return _enums.Values.Any(cases => cases.Count > 0 && cases.All(named.Contains));
    }

    private IrFunction LowerFuncBody(FuncDecl f)
    {
        string name = _shardFuncNames.TryGetValue(f.Name, out var qualified) && _funcDecls.GetValueOrDefault(f.Name) == f ? qualified : f.Name;
        string outerUnit = _unit;
        _unit = "fn:" + name;
        using var names = BodyNames(f.Params.Select(p => p.Name), imported: _importDepth > 0);
        foreach (var p in f.Params) UseType(p.Type);
        UseType(f.Return);
        try
        {
            return new(name,
                f.Params.Select(p => new IrParam(p.Name, LowerTypeRef(p.Type))).ToList(),
                f.Return is null ? IrTypeRef.Of("void") : LowerTypeRef(f.Return),
                LowerBlock(f.Body), f.IsPure, f.Doc,
                f.IsPure ? new[] { IrAttr.Of("sf") } : Array.Empty<IrAttr>());   // SF: emit-only, no return
        }
        finally { _unit = outerUnit; }
    }

    // ---- shards ---------------------------------------------------------

    /// Shared lowering for shard-like First-Class objects (shard/bridge). `kind` becomes the base
    /// attribute (@system / @bridge). `carriedShapes`/`carriedMarks` become @carries metadata that an
    /// `audience` barrier matches against.
    /// A shard's OWN `fn` / `SF` (LANGUAGE §shards: a shard holds state, hears, schedules, SF and fn) known by
    /// name while its body lowers — and only then: they are its private helpers. They were never registered,
    /// so `do helper()` inside the shard that declared it was VS0234, and every helper had to move to bundle
    /// level and take the shard's settings as parameters. A shard's own function wins over a bundle one of
    /// the same name, as the nearer declaration should.
    ///
    /// At run time a shard's functions share one table with every other shard's, so each is lowered under a
    /// name qualified by its shard (`Gun__twice`) — at its declaration and at every call inside the shard —
    /// and two shards' helpers of the same name stay two functions.
    private IDisposable ShardFunctions(string shard, IEnumerable<Node> members)
    {
        var mine = members.OfType<FuncDecl>().ToList();
        foreach (var f in mine) _shardFuncNames[f.Name] = shard + "__" + f.Name;
        var shadowed = mine.Where(f => _funcDecls.ContainsKey(f.Name)).ToDictionary(f => f.Name, f => _funcDecls[f.Name]);
        var added = mine.Where(f => _localFuncs.Add(f.Name)).Select(f => f.Name).ToList();
        foreach (var f in mine) _funcDecls[f.Name] = f;
        return new Scope(() =>
        {
            foreach (var n in added) { _localFuncs.Remove(n); _funcDecls.Remove(n); }
            foreach (var (n, f) in shadowed) _funcDecls[n] = f;
            _shardFuncNames.Clear();
        });
    }

    /// The shard being lowered: its own functions' names → their qualified names.
    private readonly Dictionary<string, string> _shardFuncNames = new(StringComparer.Ordinal);

    private sealed class Scope(Action leave) : IDisposable
    {
        public void Dispose() => leave();
    }

    /// VS0402: `shard Gate $Session { … }`. A shard carries MARKS — a shape is data on an identity, and on a shard it
    /// would hold none: a mark under another name, which cannot change at run time (`mark !Gate #M`), mute a group
    /// or be read with `carries`. Removed 2026-10-31 (D19 addendum).
    private void RefuseCarriedShapes(string what, string name, IReadOnlyList<string> shapes, SourceSpan span)
    {
        foreach (var s in shapes)
            _diag.Error("VS0402", $"`{what} {name} ${s}`: a {what} carries marks, not shapes — a shape is data on an identity, " +
                $"and a {what} has none to hold. Write `#{s}`: `{what} {name} #{s}`, and `audience #{s}` where it is asked for.", span);
    }

    private IrShard LowerShardLike(string name, IReadOnlyList<Node> members, string kind, string? doc,
        IReadOnlyList<string>? carriedShapes = null, IReadOnlyList<string>? carriedMarks = null)
    {
        using var own = ShardFunctions(name, members);
        using var reach = StateOf(name);
        // A shard is a set of scheduled behaviour blocks; each `target` query nests inside a schedule.
        var state = new List<IrField>();
        var methods = new List<IrFunction>();
        var attrs = new List<IrAttr> { IrAttr.Of(kind), IrAttr.Of("key", ShardKey(name)) };
        // A mark a First-Class object CARRIES is a use — `shard Combat $Session #Trusted` names #Trusted.
        foreach (var cm in carriedMarks ?? (IReadOnlyList<string>)Array.Empty<string>()) UseMark(cm, default);
        // …and what the project's vein.marks gives it. Not a use of this bundle's: its author never wrote it, so it
        // is never asked to declare it (VS0218) — only its tag type must exist.
        var declaredMarks = carriedMarks ?? Array.Empty<string>();
        carriedMarks = WithProjectMarks(name, carriedMarks);
        foreach (var gm in carriedMarks.Except(declaredMarks)) _tags.Add(gm);
        if ((carriedShapes?.Count ?? 0) > 0 || (carriedMarks?.Count ?? 0) > 0)
            attrs.Add(IrAttr.Of("carries",
                carriedShapes ?? (IReadOnlyList<string>)Array.Empty<string>(),
                carriedMarks ?? (IReadOnlyList<string>)Array.Empty<string>()));

        foreach (var m in members)
        {
            _unit = name + ":" + methods.Count;
            switch (m)
            {
                case ScheduleBlock sb: methods.Add(LowerSchedule(sb)); break;
                case HearBlock hb: methods.Add(LowerHear(hb)); break;
                case FuncDecl f: methods.Add(LowerFunc(f)); break;
                // The INITIALISER goes with it. It was dropped here, so `var n = 0` started EMPTY and
                // `var x: int = 5` started at 0 — the declared value never reached either runtime.
                case VarDecl v: state.Add(LowerStateVar(v, name)); break;
            }
        }

        return new IrShard(name, state, null, methods, doc, attrs);
    }

    /// A `let`/`var` at bundle level, or in a publicator — VS0394.
    ///
    /// IT WAS DROPPED. This case read `case VarDecl: break; // module-level state: not modeled yet`, so the
    /// declaration lowered to nothing and each read of the name was a local nobody had set: `let top = 5` above
    /// the shards, `"top=" + top` inside one, and the program printed "top=" with no diagnostic at any severity.
    /// An error until module state is designed. The message names the three places such a value already lives,
    /// spelled with this declaration's own name, type and value, so the fix is a move rather than a rewrite.
    private void ModuleState(VarDecl v)
    {
        string value = v.Init is null ? "" : Tooling.SettingsIndex.Spell(v.Init);
        string decl = $"{(v.Mutable ? "var" : "let")} {v.Name}" + (v.Type is null ? "" : ": " + SignatureLock.TypeText(v.Type))
                    + (v.Init is null ? "" : " = " + (value.Length > 0 ? value : "…"));
        string? type = v.Type is not null ? SignatureLock.TypeText(v.Type) : SettingKind(v) is { } kind ? KindName(kind) : null;
        string constant = type is null
            ? $"an `fn {v.Name}()` that returns it"
            : $"`fn {v.Name}() return {type} {{ return {(value.Length > 0 ? value : "…")} }}`";

        _diag.Error("VS0394",
            $"`{v.Name}` is declared at bundle level, where VeinScript keeps no state: nothing would hold it, and every " +
            $"read of it would answer empty. Move `{decl}` into the shard that uses it — a shard's `var` is its state; " +
            "a value a project should be able to change is a setting there, with `tune(\"…\")` on the line above; and " +
            $"a constant every shard reads is {constant}.", v.Span);
    }

    // ---- settings (D21) ---------------------------------------------------

    /// A shard's state var. A SETTING (`tune("…")`) takes the project's value from `vein.settings` when
    /// one is written there, in place of the source's literal — here, so both runtimes, `Precompile`
    /// and a hot reload's starting-value comparison all see the same program.
    private IrField LowerStateVar(VarDecl v, string shard)
    {
        UseType(v.Type);
        CheckMoneyFloat(shard + "." + v.Name, v.Name, v.Type, v.Init, v.Span);
        var type = v.Type is null ? IrTypeRef.Of("infer") : LowerTypeRef(v.Type);
        Expr? init = v.Init;
        if (v.Tune && init is not null && Settings.Find(_ownerKey, shard + "." + v.Name) is { } entry)
            init = OverrideLiteral(v, entry) ?? init;
        return new IrField(v.Name, type, null, init is null ? null : LowerExpr(init)) { Tune = v.Tune ? v.Doc ?? "" : null };
    }

    /// The project's settings, read once per lowering. None without a project folder.
    private SettingsFile Settings => _settings ??= _projectDir is null ? SettingsFile.Parse("", "") : SettingsFile.Load(_projectDir);

    /// The project's `vein.marks` (D20, the project's marks): marks it gives shards, read once per lowering.
    private MarksFile ProjectMarks => _projectMarks ??= _projectDir is null ? MarksFile.Empty : MarksFile.Load(_projectDir);
    private MarksFile? _projectMarks;

    /// A shard's, view's or bridge's declared marks and the ones `vein.marks` gives it: it carries both, from the start.
    private IReadOnlyList<string> WithProjectMarks(string name, IReadOnlyList<string>? declared)
    {
        // A keyed mark is never the project's to give (D37, VS0427 in CheckProjectFiles): only its secret gives it.
        var given = ProjectMarks.MarksFor(ShardKey(name)).Where(m => KeyedIssuer(m) is null).ToList();
        return given.Count == 0 ? declared ?? Array.Empty<string>() : (declared ?? Array.Empty<string>()).Union(given).ToList();
    }

    /// The project files' own problems (`vein.marks` VS0419, `vein.order` VS0417), and a `vein.marks` line naming a
    /// shard this bundle does not have. Every bundle of an app is lowered into one bag, so a file-level problem is
    /// added once, whichever bundle meets it first — and a program of one bundle reports it too.
    private void CheckProjectFiles()
    {
        foreach (var (line, text) in ProjectMarks.Malformed)
            WarnOnce("VS0419", $"{MarksFile.FileName}: `{text.Trim()}` is neither `#Mark` nor a shard `Author.Bundle.Shard` (or " +
                "`Author.Bundle.*`) under one, so it marks nothing.", ProjectMarks.At(line));
        foreach (var e in ProjectMarks.Entries)
            if (KeyedIssuer(e.Mark) is { } issuer && !_diag.Items.Any(d => d.Code == "VS0427" && d.Span == ProjectMarks.At(e.Line)))
                _diag.Error("VS0427", $"#{e.Mark} is keyed by {issuer} (D37): {MarksFile.FileName} cannot give it — only its secret " +
                    "does, when the bundle that declares it hears `secret opens #" + e.Mark + "`. Remove this line; the shard sends its secret instead.",
                    ProjectMarks.At(e.Line));
        foreach (var e in ProjectMarks.Entries)
            if (e.Pattern.StartsWith(_ownerKey + ".", StringComparison.Ordinal) && e.Pattern[(_ownerKey.Length + 1)..] is var name
                && name != "*" && !_shardKinds.ContainsKey(name))
            {
                string hint = Nearest(name, _shardKinds.Keys) is { } near ? $" Did you mean '{near}'?" : "";
                WarnOnce("VS0419", $"{MarksFile.FileName} gives #{e.Mark} to `{e.Pattern}`, but {_ownerKey} has no shard '{name}', so it " +
                    $"marks nothing.{hint}", ProjectMarks.At(e.Line));
            }

        if (_projectDir is null) return;
        var order = OrderFile.Load(_projectDir);
        foreach (var (line, text) in order.Malformed)
            WarnOnce("VS0417", $"{OrderFile.FileName}: `{text.Trim()}` is neither `@Event`, a shard `Author.Bundle.Shard` " +
                "under one, nor `group N: Author.Bundle.Shard` (or `.*`, N from 1 to 10), so it orders nothing.", order.At(line));

        void WarnOnce(string code, string message, SourceSpan at)
        {
            if (!_diag.Items.Any(d => d.Code == code && d.Span == at)) _diag.Warning(code, message, at);
        }
    }
    private SettingsFile? _settings;

    /// The literal a `vein.settings` line holds, checked against the setting's type (VS0358) — an int is
    /// accepted for a float, as it is in source. Null (the source default stays) when it does not fit.
    private Expr? OverrideLiteral(VarDecl v, SettingsFile.Entry entry)
    {
        var span = new SourceSpan(Settings.Path, entry.Line, 1, entry.Name.Length);
        LiteralKind? wanted = SettingKind(v);
        if (SettingsFile.ParseValue(entry.Value, wanted, span) is { } value) return value;
        _diag.Error("VS0358",
            $"`{entry.Key} = {entry.Value}` in {SettingsFile.FileName}: '{v.Name}' is a {(wanted?.ToString() ?? "literal").ToLowerInvariant()} " +
            "setting, and that value is not one. The source's default is used until the line is fixed or removed.",
            span);
        return null;
    }

    /// The literal kind a setting holds: its declared type, else its source literal's.
    internal static LiteralKind? SettingKind(VarDecl v) => v.Type?.Name switch
    {
        "int" => LiteralKind.Int,
        "float" => LiteralKind.Float,
        "string" => LiteralKind.String,
        "bool" => LiteralKind.Bool,
        "percent" => LiteralKind.Percent,
        _ => v.Init switch
        {
            LiteralExpr l => l.Kind,
            UnaryExpr { Operand: LiteralExpr l } => l.Kind,
            _ => null,
        },
    };

    private IrShard LowerView(ViewDecl vw)
    {
        using var own = ShardFunctions(vw.Name, vw.Members);
        using var reach = StateOf(vw.Name);
        var state = new List<IrField>();
        var methods = new List<IrFunction>();
        foreach (var m in vw.Members)
        {
            _unit = vw.Name + ":" + methods.Count;
            switch (m)
            {
                case HearBlock hb: methods.Add(LowerHear(hb)); break;
                case FuncDecl f: methods.Add(LowerFunc(f)); break;
                // The INITIALISER goes with it. It was dropped here, so `var n = 0` started EMPTY and
                // `var x: int = 5` started at 0 — the declared value never reached either runtime.
                case VarDecl v: state.Add(LowerStateVar(v, vw.Name)); break;
            }
        }
        var attrs = new List<IrAttr> { IrAttr.Of("view"), IrAttr.Of("key", ShardKey(vw.Name)) };
        var viewMarks = WithProjectMarks(vw.Name, vw.CarriedMarks);   // and what the project's vein.marks gives it
        foreach (var gm in viewMarks.Except(vw.CarriedMarks)) _tags.Add(gm);   // a tag type, not a use to declare (VS0218)
        if (vw.CarriedShapes.Count > 0 || viewMarks.Count > 0)
            attrs.Add(IrAttr.Of("carries", (IReadOnlyList<string>)Array.Empty<string>(), viewMarks));
        return new IrShard(vw.Name, state, null, methods, vw.Doc, attrs);
    }

    /// `mute Physics` → `call Mute("me.Game.Physics")`. The runtime queues it like `emit` and applies it
    /// at the next commit (D18), so the shard being muted still finishes what it is hearing now —
    /// whichever of the two is declared first.
    private IrStmt LowerMute(MuteStmt mu)
    {
        // `mute #Gameplay` (D20): a standing rule over a MARK, not a shard — every shard in the program
        // carrying it, whichever bundle declared it, because carrying the mark is the opt-in.
        if (mu.ByMark)
        {
            UseMark(mu.Shard, mu.NameSpan);
            _mutedMarkUses.Add((mu.Shard, mu.NameSpan));
            return new IrExprStmt(new IrRuntimeCall(mu.Unmute ? "UnmuteMark" : "MuteMark",
                new IrExpr[] { new IrLiteral(mu.Shard, IrLiteralKind.String) }));
        }

        string fn = mu.Unmute ? "Unmute" : "Mute";
        IrStmt Call(string key) =>
            new IrExprStmt(new IrRuntimeCall(fn, new IrExpr[] { new IrLiteral(key, IrLiteralKind.String) }));

        // Inside another bundle's SF, the name is that bundle's shard. Its shards are not in this
        // table, so it is keyed without a check; a key that matches nothing mutes nothing.
        if (_importOwner is { } owner) return Call(owner + "." + mu.Shard);

        string verb = mu.Unmute ? "unmute" : "mute";
        return LocalShardKey(mu.Shard, mu.NameSpan, "VS0350", $"`{verb}` takes", $"{verb} {mu.Shard}") is { } key
            ? Call(key)
            : new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));
    }

    /// `mark !Spammer #Banned` → `call MarkShard("me.Chat.Spammer", "Banned")` (D20). Same bundle and same
    /// check as `mute`, and queued the same way: the shard keeps the marks it had until the commit.
    private IrStmt LowerMarkShard(MarkShardStmt ms)
    {
        UseMark(ms.Mark, ms.Span);
        _shardMarks.Add(ms.Mark);
        string fn = ms.Remove ? "UnmarkShard" : "MarkShard";
        string verb = ms.Remove ? "unmark" : "mark";
        string? key = _importOwner is { } owner
            ? owner + "." + ms.Shard
            : LocalShardKey(ms.Shard, ms.NameSpan, "VS0350", $"`{verb} !…` takes", $"{verb} !{ms.Shard} #{ms.Mark}");
        return key is null
            ? new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int))
            : new IrExprStmt(new IrRuntimeCall(fn, new IrExpr[]
                { new IrLiteral(key, IrLiteralKind.String), new IrLiteral(ms.Mark, IrLiteralKind.String) }));
    }

    /// The key of a shard, ShardView or bridge of THIS bundle, or null after reporting why there is none:
    /// `unknownCode` when nothing has the name (with a "did you mean"), VS0351 when a shard and a bridge
    /// both do. Shared by `mute` (VS0350) and `audience !Shard` (VS0352), which name shards the same way.
    private string? LocalShardKey(string name, SourceSpan span, string unknownCode, string whoTakes, string written)
    {
        if (!_shardKinds.TryGetValue(name, out var kinds))
        {
            string hint = Nearest(name, _shardKinds.Keys) is { } near ? $" Did you mean '{near}'?" : "";
            _diag.Error(unknownCode,
                $"No shard named '{name}' in this bundle.{hint} {whoTakes} the name of a shard, ShardView or " +
                "bridge declared in this bundle or its `shards/` fragments.", span);
            return null;
        }
        if (kinds.Count > 1)
        {
            _diag.Error("VS0351",
                $"'{name}' names both a {string.Join(" and a ", kinds)} in this bundle, so `{written}` could " +
                "mean either. Rename one of them.", span);
            return null;
        }
        return ShardKey(name);
    }

    /// The key an `audience` entry's `!Shard` matches (D19). Bare is this bundle's, checked here.
    /// Qualified — `*you.Billing.!Invoicer`, or `*Alias.!Invoicer` through `need … as Alias` — is
    /// another bundle's, whose shards this compilation cannot see; the app linker checks it (VS0353).
    private string? AudienceShardKey(AudienceShard a, string whoTakes = "An `audience` `!` takes")
    {
        string written = "!" + a.Name;
        if (a.Path.Count == 0)
            return LocalShardKey(a.Name, a.Span, "VS0352", whoTakes, written);

        string? owner = a.Path.Count switch
        {
            1 when _aliases.TryGetValue(a.Path[0], out var aliased) => aliased,
            2 => a.Path[0] + "." + a.Path[1],
            _ => null,
        };
        if (owner is null)
        {
            _diag.Error("VS0352",
                $"`*{string.Join(".", a.Path)}.!{a.Name}` is not a shard path. Another bundle's shard is " +
                $"`*Author.Bundle.!{a.Name}`, or `*Alias.!{a.Name}` through `need \"Author.Bundle\" as Alias` — " +
                "a shard is never inside a publicator.", a.Span);
            return null;
        }
        // Qualifying this bundle's own shard is legal, and checked like the bare form.
        return owner == _ownerKey
            ? LocalShardKey(a.Name, a.Span, "VS0352", whoTakes, written)
            : owner + "." + a.Name;
    }

    /// A schedule block becomes a shard method tagged with a `schedule` attr (once/tick/frame/every/
    /// settled; the interval seconds for `every`). Any `target` query in the body lowers to a target
    /// `IrLoop` (see the `QueryStmt` case in LowerStmt).
    private IrFunction LowerSchedule(ScheduleBlock sb)
    {
        string name = sb.Kind switch
        {
            ScheduleKind.Tick => "tick",
            ScheduleKind.Frame => "frame",
            ScheduleKind.Once => "once",
            ScheduleKind.Every => "every",
            _ => "settled"
        };
        var attr = sb.Kind == ScheduleKind.Every
            ? IrAttr.Of("schedule", name, sb.IntervalSeconds ?? 0.0)
            : IrAttr.Of("schedule", name);
        // `each tick as t`: one parameter, the clock — typed as `*Vein.Time.Clock.@Ticked`, so `t.delta` and
        // `t.frame` are checked like a hear's payload. Each runtime hands the block the frame it is in (D22).
        var prms = Array.Empty<IrParam>();
        if (sb.Bind is { } clock)
        {
            var path = new[] { "Vein", "Time", "Clock" };
            RegisterImportedEvent(path, "Ticked");
            prms = new[] { new IrParam(clock, IrTypeRef.Of(EventKey(path, "Ticked"))) };
        }
        using var names = BodyNames(prms.Select(p => p.Name));
        return new IrFunction(name, prms, IrTypeRef.Of("void"), LowerBlock(sb.Body),
            false, null, new[] { attr, At(sb.Span) });
    }

    /// `@at(file, line)` on a unit of work — a schedule block or a `hear` — so a fault in it can say WHERE,
    /// on both runtimes: the interpreter reads it in RunGuarded, the C# backend bakes it into the unit's
    /// guard. The file name only: a message is read by a person, and the folder is noise in it. Not
    /// printed by IrPrinter — a golden IR file must not change because a line moved.
    private static IrAttr At(SourceSpan span) => IrAttr.Of("at", System.IO.Path.GetFileName(span.File), (long)span.Line);

    /// An event this bundle HEARS or EMITS but did not declare — `*Vein.Net.Http.@Fetched`.
    ///
    /// Registered so the payload's fields have types: `f.url` inside `hear @Fetched as f` was untyped
    /// for the same reason a local was before scopes existed — nothing in the module said what `f` is.
    /// Field accesses on imported payloads were the single largest group of untyped nodes left.
    ///
    /// Marked `imported` because a CONSUMER must be able to tell it apart from a local declaration. The
    /// C# backend emits a payload class and a dispatch for every event it owns; doing that for a stdlib
    /// transport would turn `emit @Fetch` into a queued no-op instead of the note that says the
    /// transport lives on the interpreter — trading an honest gap for a silent one.
    private bool RegisterImportedEvent(IReadOnlyList<string> path, string name)
    {
        // A LOCAL declaration always wins, and an already-registered import is done. Note the empty path
        // is NOT a reason to stop: `use Web` then `hear @Request` reaches stdlib by a bare name, which is
        // exactly rule 18 — `use` widens what a bare name may mean — and skipping it left every
        // `r.path` untyped in the web samples.
        if (_events.ContainsKey(name) || _importedEvents.ContainsKey(name)) return true;

        // The OWNER goes with the members, for the same reason the builder branch below passes one.
        if (ResolveEventOwned(path, name) is { Decl: { } decl } owned)
        {
            _importedEvents[name] = ImportedEvent(EventKey(path, name), OneFieldPerName(decl, ExpandMembers(decl.Members, owned.Key), report: false), decl.Doc);
            return true;
        }

        // A BUILDER with no output channel and no `mark` emits `@<BuilderName>` carrying all its params
        // (docs/RULES.md 5) — `*Vein.Rest.Db.&Connect` is one, and `hear @Connect as c { c.base }` is how
        // it is read. There is no `event` declaration anywhere for it, so nothing described the payload:
        // the event exists only as a consequence of how the builder is shaped.
        if (ResolveExternalBuilder(path, name) is { Key: { } owner, Value: { } b }
            && !BuildsIdentity(b, owner)
            && !b.Members.OfType<FieldDecl>().Any(f => OutputFields.Contains(f.Name)))
        {
            // `owner` is load-bearing: the builder's `$Shape` includes belong to the bundle that
            // DECLARED it, and expanding them against this one silently produced an empty payload.
            _importedEvents[name] = ImportedEvent(EventKey(path, name), ExpandMembers(b.Members, owner), b.Doc);
            return true;
        }
        return false;
    }

    /// The imported copy of a SHARED event declared in another bundle, so a `hear` here can type its
    /// payload without that bundle being lowered into this module.
    ///
    /// It carries the SAME tail as the real declaration. It used to append only `from`, leaving out
    /// `origin` and `source`, and the two consequences were both silent until an app was linked: a
    /// handler here could not read `got.origin`, and `AppLinker.Merge` compared the copy against the
    /// original, found field counts two apart and rejected the app with VS0332 — "'Collected' is
    /// declared differently in bundles 'Collectable' and 'KitDemo'", naming the consumer as if it had
    /// re-declared an event it only listened to. A game that hears five kits got one error per kit and
    /// no way to act on any of them.
    private IrType ImportedEvent(string name, List<(string Name, TypeRef? Type, Expr? Default, string? From)> members, string? doc)
    {
        var fields = members.Select(m => new IrField(m.Name, Ty(m.Type), null, LowerDefault(m.Default))).ToList();
        AddPayloadTail(fields);
        return new IrType(name, IrTypeKind.Message, fields, Array.Empty<IrEnumCase>(), doc,
            new[] { IrAttr.Of("message"), IrAttr.Of("imported") });
    }

    /// What every event payload carries beyond its own declaration: the emitter's identity, and the
    /// provenance `Interp.Emit` attaches. One helper because two copies of this list DID drift.
    ///
    /// An event that declares a field of the same name keeps ITS field: `@Message { from: Mark }` is the
    /// proven sender, `@PlaySound { source }` the file — what the runtime puts there, and what a handler
    /// reads. Adding the tail's too gave the payload two `from`s, which the interpreter resolved to the
    /// first and the C# backend emitted as two fields of one class — so no program hearing `@Message`
    /// compiled.
    private static void AddPayloadTail(List<IrField> fields)
    {
        void Add(string name, string type)
        {
            if (!fields.Any(f => f.Name == name)) fields.Add(new IrField(name, IrTypeRef.Of(type), null));
        }
        Add("origin", "Entity");
        Add("source", "Entity");
        Add("from", ProvenanceType);
    }

    private readonly Dictionary<string, IrType> _importedEvents = new(StringComparer.Ordinal);

    private IrFunction LowerHear(HearBlock hb)
    {
        // A bare `hear` of an event that, from here, does not exist — while some bundle declares one of that
        // name WITHOUT sharing it — never runs, and said nothing (VS0363). The case that found it: net.Mesh put
        // `@PeerDown` under `@PeerUp`'s `shared("…")` line, which shares only the declaration after it.
        // Narrow on purpose: a capability bundle in an app hears its principal's events by name, and those
        // meet only when the app is linked, so "nothing declares it here" alone is not a mistake.
        if (!RegisterImportedEvent(hb.EventPath, hb.Event) && hb.EventPath.Count == 0
            && Index.UnsharedEvents.FirstOrDefault(k => k.EndsWith("." + hb.Event, StringComparison.Ordinal)) is { } privateKey)
            _diag.Warning("VS0363", $"`@{hb.Event}` is declared in {privateKey[..privateKey.LastIndexOf('.')]} but not shared, so this " +
                "`hear` never runs. In that bundle, put a `shared(\"…\")` line right above it — each one shares only the " +
                "declaration after it.", hb.Span);
        // The other silent case (VS0422): a SHARED event of that name exists, in a bundle this one does not `need`. The
        // hear cannot resolve it, so it listens on the bare name while the declaring bundle emits its own owned one,
        // and the two never meet — `hear @Blow` beside a linked `you.Blows` heard nothing. A warning: a capability
        // bundle hears its principal's events by name, and those meet at the link.
        else if (hb.EventPath.Count == 0 && !_events.ContainsKey(hb.Event) && !_importedEvents.ContainsKey(hb.Event)
                 && EventKey(hb.EventPath, hb.Event) == hb.Event && !Interp.HostEvents.Contains(hb.Event)
                 && !Interp.RuntimeEvents.Contains(hb.Event))
        {
            var owners = Index.Events.Keys
                .Where(k => k.EndsWith("." + hb.Event, StringComparison.Ordinal) && !k.StartsWith("Vein.", StringComparison.Ordinal))
                .Select(k => { var p = k.Split('.'); return p.Length >= 2 ? p[0] + "." + p[1] : k; })
                .Distinct().OrderBy(o => o, StringComparer.Ordinal).ToList();
            if (owners.Count > 0)
                _diag.Warning("VS0422", $"`@{hb.Event}` is declared in {string.Join(" and ", owners)}, which this bundle does not " +
                    $"`need`, so this `hear` never runs: it listens for a `@{hb.Event}` nobody sends. Add `need \"{owners[0]}\"`" +
                    (owners.Count > 1 ? " (or the one you mean)" : "") + ".", hb.Span);
        }
        // A TRANSPORT event is carried out by the runtime and never reaches a `hear` (VS0362): `@Print` is
        // written, `@Send` goes over the bus, `@Response` answers the request. Declaring and emitting one is how a
        // program uses them; hearing one does nothing, silently — a mailbox made of `event @Send` heard none of
        // its own mail (samples/advanced/08).
        if (Interp.HostEvents.Contains(hb.Event) && EventKey(hb.EventPath, hb.Event) == hb.Event)
            _diag.Error("VS0362", $"`@{hb.Event}` is carried out by the runtime itself (it is a transport event), so " +
                "this `hear` would never run. To pass messages between shards, declare an event with another name.", hb.Span);
        CheckEventRef(hb.EventPath, hb.Event, hb.Span);
        var attrs = new List<IrAttr> { IrAttr.Of("hear", EventKey(hb.EventPath, hb.Event)), At(hb.Span) };
        // An `audience #Mark` barrier names a mark too, and it is where a typo costs most: a misspelt
        // audience admits nobody, which reads exactly like a barrier doing its job.
        foreach (var am in hb.AudienceMarks.Concat(hb.ExcludedMarks)) UseMark(am, hb.Span);
        // D19: `not` entries and `!Shard` entries. The two shard lists are KEYS, so the app linker
        // renaming a duplicated shard to `Bundle.Name` cannot make a barrier stop matching.
        var shards = new List<string>();
        var notShards = new List<string>();
        foreach (var a in hb.AudienceShards)
            if (AudienceShardKey(a) is { } key) (a.Exclude ? notShards : shards).Add(key);
        // VS0403: an audience asks for what a SENDER carries, and a sender (a shard) carries marks only (VS0402).
        foreach (var s in hb.AudienceShapes.Concat(hb.ExcludedShapes))
            _diag.Error("VS0403", $"`audience ${s}`: a sender carries marks, not shapes (VS0402). Write `audience #{s}`, and " +
                $"give the sending shard the mark: `shard Name #{s}`.", hb.Span);
        if (hb.AudienceShapes.Count + hb.AudienceMarks.Count + hb.ExcludedShapes.Count + hb.ExcludedMarks.Count
            + hb.AudienceShards.Count > 0)
            attrs.Add(IrAttr.Of("audience", hb.AudienceShapes, hb.AudienceMarks,
                hb.ExcludedShapes, hb.ExcludedMarks, (IReadOnlyList<string>)shards, (IReadOnlyList<string>)notShards));

        // A field the event no longer has reads as EMPTY, and the read is where the fix goes — so the
        // body is lowered knowing which fields vein.lock says drifted (CheckHearRead).
        IrBlock body;
        using (HearReads(hb))
        using (BodyNames(new[] { hb.Bind }))
            body = LowerBlock(hb.Body);
        if (hb.Settled) attrs.Add(IrAttr.Of("settled"));
        // D33: its group — its own, else its shard's; 5 is the default and is not written. A settled hear runs after
        // every round, so a group of its own says nothing true.
        if (hb.Settled && hb.Group is not null)
            _diag.Error("VS0418", $"`hear @{hb.Event} group {hb.Group} settled`: a settled hear runs after every round, whatever the " +
                "group — take the group off, or drop `settled` to put the hear in that group.", hb.Span);
        else if (!hb.Settled && (CheckGroup(hb.Group, hb.Span) ?? _shardGroup) is { } group and not 5)
            attrs.Add(IrAttr.Of("group", group));
        CheckPayloadWrites(hb, EventKey(hb.EventPath, hb.Event), body);
        return new IrFunction(
            $"hear_{hb.Event}",
            new[] { new IrParam(hb.Bind, IrTypeRef.Of(EventKey(hb.EventPath, hb.Event))) },
            IrTypeRef.Of("void"), body, false, null, attrs);
    }

    /// Each event's payload folds, by field, as LowerEvent decided them — for the checks on a hearer's writes.
    private readonly Dictionary<string, Dictionary<string, FoldReducer?>> _payloadFolds = new(StringComparer.Ordinal);

    /// Who writes each payload field — the shard and its `hear` — for VS0409.
    private readonly Dictionary<(string Event, string Field), List<(string Shard, HearBlock Hear)>> _payloadWriters = new();

    /// Every payload field a hearer here writes — the event's bare name (events unify by it at the link), the
    /// field, the shard and the `hear` — so AppLinker can say VS0409 for hearers in different bundles.
    public IEnumerable<(string Event, string Field, string Shard, SourceSpan At)> PayloadWriters =>
        _payloadWriters.SelectMany(kv => kv.Value.Select(w => (kv.Key.Event[(kv.Key.Event.LastIndexOf('.') + 1)..], kv.Key.Field, w.Shard, w.Hear.Span)));

    /// VS0409, a warning: two hearers write one payload field that has no fold. At run time two different values
    /// there are a conflict, raised, and the field keeps what was sent — said here, before the program runs. Within
    /// this bundle; hearers in other bundles meet when an app links them (AppLinker says it there).
    private void CheckPayloadWriters()
    {
        // D33: only hearers in ONE round meet in a fold. Each place in an `order` list is a round of its own, and a
        // write there reads what the round before it left — that is what the list is for.
        foreach (var ((ev, field), all) in _payloadWriters)
        foreach (var writers in all.GroupBy(w => (w.Hear.Group ?? _shardGroups.GetValueOrDefault(w.Shard) ?? 5, PlaceInOrder(ev, w.Shard)))
                                   .Select(g => g.ToList()))
        {
            if (writers.Count < 2 || _payloadFolds.GetValueOrDefault(ev)?.GetValueOrDefault(field) is not FoldReducer.Only) continue;
            string name = ev[(ev.LastIndexOf('.') + 1)..];
            _diag.Warning("VS0409", $"`@{name}.{field}` has no fold and is written by {writers[0].Shard} and {writers[1].Shard}" +
                (writers.Count > 2 ? $" (and {writers.Count - 2} more)" : "") + ": two different values there are a conflict, and the " +
                $"field keeps what was sent. Give it a fold — `{field}: … folds sum`, `folds join \", \"`, `folds append` — or let one shard write it.",
                writers[1].Hear.Span);
        }

        int PlaceInOrder(string ev, string shard) =>
            _orders.FirstOrDefault(o => o.Event == HearRounds.Bare(ev))?.Shards is { } chain
                ? chain.ToList().IndexOf(ShardKey(shard)) : -1;
    }

    /// docs/PAYLOAD-FOLDS.md. A `settled` hearer reads the payload as the folds combined it, after everyone wrote:
    /// a write there has no later round to combine with (VS0407). And `p.list[i] = v` on a list that folds by
    /// `append` depends on what the other hearers added before index i (VS0408).
    private void CheckPayloadWrites(HearBlock hb, string eventKey, IrBlock body)
    {
        var folds = _payloadFolds.GetValueOrDefault(eventKey);
        Walk(body, s =>
        {
            if (s is not IrAssign { Target: var target } || RootName(target) != hb.Bind) return;
            if (hb.Settled)
                _diag.Error("VS0407", $"A `hear @{hb.Event} settled` reads the payload as every hearer's writes combined, so it " +
                    $"cannot write `{hb.Bind}` — there is no later round for the write to join. To change something, emit a new event.", hb.Span);
            else if (target is IrIndex { Receiver: IrFieldAccess { Receiver: IrLocalRef, Field: var field } } && folds is not null
                     && folds.GetValueOrDefault(field) is FoldReducer.Append or FoldReducer.AppendSorted)
                _diag.Error("VS0408", $"`{hb.Bind}.{field}[…] = …`: `@{hb.Event}.{field}` folds by `append`, and which element is at " +
                    $"an index depends on what the other hearers added. Add with `{hb.Bind}.{field} += x`, remove with `-= x`.", hb.Span);
            if (!hb.Settled && PayloadField(target) is { } written)
            {
                var writers = _payloadWriters.TryGetValue((eventKey, written), out var w) ? w : _payloadWriters[(eventKey, written)] = new();
                if (!writers.Any(x => ReferenceEquals(x.Hear, hb))) writers.Add((_unit?.Split(':')[0] ?? "", hb));
            }
        });

        // The payload field a write lands in: `p.note`, `p.tags[0]`, `p.pos.x` all write a field of `p`.
        string? PayloadField(IrExpr e) => e switch
        {
            IrFieldAccess { Receiver: IrLocalRef l, Field: var f } when l.Name == hb.Bind => f,
            IrFieldAccess f => PayloadField(f.Receiver),
            IrIndex i => PayloadField(i.Receiver),
            _ => null,
        };

        static string? RootName(IrExpr e) => e switch
        {
            IrLocalRef l => l.Name,
            IrFieldAccess f => RootName(f.Receiver),
            IrIndex i => RootName(i.Receiver),
            _ => null,
        };
        static void Walk(IrStmt? s, Action<IrStmt> visit)
        {
            if (s is null) return;
            visit(s);
            switch (s)
            {
                case IrBlock b: foreach (var x in b.Statements) Walk(x, visit); break;
                case IrIf i: Walk(i.Then, visit); Walk(i.Else, visit); break;
                case IrLoop l: Walk(l.Body, visit); break;
                case IrMatch m: foreach (var a in m.Arms) Walk(a.Body, visit); Walk(m.Else, visit); break;
                case IrOrdered o: Walk(o.Collect, visit); break;
                case IrOrderedBring ob: Walk(ob.Body, visit); break;
            }
        }
    }

    // ---- statements -----------------------------------------------------

    private IrBlock LowerBlock(Block b)
    {
        // What a block learns about which shapes an identity carries ends with the block: an attach inside
        // an `if` says nothing about the code after it.
        int carried = _carried.Count;
        var block = new IrBlock(b.Statements.Select(LowerStmt).ToList());
        _carried.RemoveRange(carried, _carried.Count - carried);
        return block;
    }

    /// `(name, $Shape)` pairs KNOWN to be on an identity at this point in the code, and why: a `target`
    /// matched the shape, an earlier `attach` put it there, or a `bring … as name` built it. Only certain
    /// facts go in — what a block adds is dropped when it ends — so VS0348 never guesses.
    private readonly List<(string Name, string Shape, string Why)> _carried = new();

    /// `attach $S to name` where `name` is known to carry `$S` already: it REPLACES the component whole
    /// (RULES 11b). Legal and often meant — samples/dom_rewire.vein rewires a handler exactly so — which is
    /// why this is a note and not a warning. What it says is the part that surprises: fields the attach
    /// does not write go back to the shape's DEFAULT, not to what they were.
    private void NoteReattach(AttachStmt at)
    {
        if (at.Target is not NameExpr n) return;
        // The MOST RECENT fact about this pair decides — an `unattach` after an attach means it is gone.
        for (int i = _carried.Count - 1; i >= 0; i--)
        {
            var (name, shape, why) = _carried[i];
            if (name != n.Name || shape != at.Shape) continue;
            if (why != Gone)
                _diag.Info("VS0348",
                    $"`{n.Name}` already carries ${at.Shape} here ({why}), so this attach REPLACES it whole — " +
                    $"every field it does not write goes back to the shape's default, not to its current value. " +
                    $"To change one field, assign it: `{n.Name}.{at.Shape}.field = …`.", at.Span);
            break;
        }
        _carried.Add((n.Name, at.Shape, "an earlier attach put it there"));
    }

    /// The `Why` of an entry that says the shape was REMOVED here (`unattach`).
    private const string Gone = "\0gone";

    /// One statement, and where it is written (IrStmt.At) — so a fault inside it names this line, on both
    /// runtimes, rather than the `hear` or block it was reached from. A statement a nested lowering already
    /// placed keeps its own place.
    private IrStmt LowerStmt(Stmt s)
    {
        var lowered = LowerStmtCore(s);
        lowered.At ??= new IrLine(System.IO.Path.GetFileName(s.Span.File), s.Span.Line);
        return lowered;
    }

    private IrStmt LowerStmtCore(Stmt s)
    {
        switch (s)
        {
            case Block b: return LowerBlock(b);
            case LocalVarStmt lv:
            {
                UseType(lv.Decl.Type);
                var let = new IrLet(lv.Decl.Name, lv.Decl.Type is null ? null : LowerTypeRef(lv.Decl.Type),
                    lv.Decl.Init is null ? null : LowerExpr(lv.Decl.Init), lv.Decl.Mutable);
                DeclareName(lv.Decl.Name, isLet: !lv.Decl.Mutable, lv.Decl.Span);   // after its initialiser
                return let;
            }
            case IfStmt i:
            {
                IrBlock? els = i.Else switch
                {
                    Block eb => LowerBlock(eb),
                    IfStmt ei => new IrBlock(new IrStmt[] { LowerStmt(ei) }),
                    _ => null
                };
                return new IrIf(LowerExpr(i.Cond), LowerBlock(i.Then), els);
            }
            case WhileStmt w:
                return new IrLoop(IrLoopKind.While, LowerExpr(w.Cond), null, null, null, null, LowerBlock(w.Body));
            case TargetStmt t:
            {
                var src = LowerExpr(t.Source);          // evaluated OUTSIDE the binding

                // `as row: $Row` names a shape, so a name that resolves to nothing is worth saying —
                // the ascription's whole value is that the fields get checked, and a misspelt shape
                // would silently switch that back off.
                //
                // A NEEDED bundle's shape is given a type here, as a query's is: Resolve checks the fields
                // the body reads against the module's types, and an ascription naming a shape the module
                // had no type for was checked against nothing (VS0391).
                if (t.AsShape is { } shp && !_shapeFields.ContainsKey(shp))
                {
                    if (ResolveUsed(Index.Shapes, "$", shp, t.Span) is { } used)
                        RegisterImportedShape(shp, used.Value.Members.OfType<FieldDecl>().ToList());
                    else
                        _diag.Warning("VS0233",
                            $"Unknown shape '${shp}' — `as {t.Bind}: ${shp}` cannot check the fields it reads.", t.Span);
                }

                using var _ = BindTarget(t.Bind);
                DeclareName(t.Bind, isLet: false, t.Span);   // the interpreter keeps it as a local after the loop
                return new IrLoop(IrLoopKind.Target, null, t.Bind, src, null, null, LowerBlock(t.Body))
                    { ElementShape = t.AsShape };
            }
            case QueryStmt q:
            {
                // A mark a query MATCHES on is a use like any other. Recording it was not merely tidy
                // once marks became types: `target $H #Ghost` with nothing ever marking #Ghost emitted a
                // reference to `Marks.Ghost` and no `Marks` class to hold it, so the generated C# did not
                // compile. Querying a mark nothing sets is legitimate — the query is simply always empty.
                foreach (var tag in q.Tags) UseMark(tag, q.Span);
                foreach (var tag in q.Excluded) UseMark(tag, q.Span);   // checked like any mark, and typed for the backend

                // A SHAPE THIS QUERY READS IS A SHAPE THIS MODULE NEEDS A TYPE FOR, and reading it is
                // as much a use as attaching it. `RegisterAttachedShape` covered `attach` because that
                // was the way an imported shape first arrived; a query is the other way, and it is the
                // one a HOST-provided shape takes.
                //
                // `Vein.UI.Surface.$View` is the case that found this. The host attaches it and the
                // program only ever reads it, so nothing in the program attached anything — the module
                // carried no `View` component, and a field access resolves to a component only when the
                // module declares one (Interp.IsComponent). The query MATCHED and `v.View.width` came
                // back empty: no diagnostic, in either runtime, for a program that looks exactly right.
                //
                // It hid because a `.vein` host works by accident: its own bundle attaches the shape, so
                // its module carries the type and `AppLinker.Merge` folds it into everyone's. A NATIVE
                // host writing straight to the store has no module to contribute one.
                foreach (var shape in q.Components) RegisterAttachedShape(shape, q.Span);

                // A SHAPE NOTHING DECLARES matches nothing. `target $Bandit $Position as b` — where Bandit is a
                // MARK — checked clean, the interpreter ran the loop zero times without a word, and the emitted
                // C# did not compile (CS0246: no type `Bandit`): VeinTera's load test found it. Declared here, in
                // the owner of an imported body, or in any bundle the index knows (a missing `need` is another
                // diagnostic's) — anything else is a misspelling, and a mark of that name the likeliest one.
                // Not inside a body imported from another bundle: there a bare `$name` may be that bundle's own
                // unpublished shape (action.Moves' `$MoveCooldown`, read by its shared `cooldownLeft`), which the
                // index does not list — and the owner was checked where it was declared.
                foreach (var shape in _importOwner is { Length: > 0 } ? Array.Empty<string>() : q.Components)
                {
                    if (_shapeFields.ContainsKey(shape) || OwnerShapeDecl(shape) is not null) continue;
                    if (Index.Shapes.Keys.Any(k => k.EndsWith("." + shape, StringComparison.Ordinal))) continue;
                    bool isMark = _declaredMarks.Contains(shape) || _importedMarks.Contains(shape)
                                  || Index.Marks.Keys.Any(k => k.EndsWith("." + shape, StringComparison.Ordinal));
                    _diag.Error("VS0414",
                        $"No shape is called '${shape}', so `target` would match nothing — interpreted the loop " +
                        "never runs, and compiled it does not build." +
                        (isMark ? $" #{shape} is a mark: `target $Shape #{shape} as {q.Bind}`." : ""), q.Span);
                }


                // A QUERY NAMES AT LEAST ONE SHAPE. `target #Enemy as e { … }` is marks only, and the
                // binding it produces can read nothing — there is no component on it, so `e.Anything`
                // resolves to nothing and the body can only count.
                //
                // It was also silently WRONG once compiled. Every `VeinWorld.Query` overload takes a
                // component type, so the C# backend skipped the loop entirely and its body never ran,
                // while the interpreter ran it — a program that behaved differently depending on how it
                // was run, with nothing reported either way. The choice was to add a query-by-mark at
                // the back or to require the shape at the front; requiring it is the smaller language
                // and closes the divergence where it can be seen.
                //
                // Naming the shape is what you were going to write anyway: the body reads fields, and
                // the query is what gives the binding a type to read them from.
                if (q.Components.Count == 0)
                {
                    string marks = string.Join(" ", q.Tags.Select(t => "#" + t));
                    _diag.Error("VS0236",
                        $"`target {marks}` names no shape, so `{q.Bind}` has no fields to read. A query " +
                        $"needs at least one — write `target $Shape {marks} as {q.Bind}` with the shape " +
                        "whose data the body uses.", q.Span);
                }

                // `on victim` is read OUTSIDE the query: it names an identity the code around it already has,
                // never the query's own binding (D22).
                // `on near(g, 8.0)` (D35): every identity within 8 of g, from a grid the runtime keeps. `near` means
                // this only HERE — a local or a `fn` called `near` anywhere else is still the program's own.
                IrExpr? on = null, radius = null;
                if (q.On is CallExpr { Callee: NameExpr { Name: "near" } } nearCall)
                {
                    if (nearCall.Args.Count == 2)
                    {
                        on = LowerExpr(nearCall.Args[0]);
                        radius = LowerExpr(nearCall.Args[1]);
                    }
                    else
                        _diag.Error("VS0421",
                            $"`near` takes the identity to measure from and a radius — `target … on near(who, 8.0) as " +
                            $"{q.Bind}` — and got {nearCall.Args.Count} argument(s).", nearCall.Span);
                }
                else if (q.On is not null) on = LowerExpr(q.On);

                using var _ = BindTarget(q.Bind);
                DeclareName(q.Bind, isLet: false, q.Span);
                // Inside the body, the binding carries every shape the query matched on — certain.
                int carried = _carried.Count;
                foreach (var shape in q.Components) _carried.Add((q.Bind, shape, "the target matched it"));
                var body = LowerBlock(q.Body);
                _carried.RemoveRange(carried, _carried.Count - carried);
                return new IrLoop(IrLoopKind.Target, null, q.Bind, null, new IrQuery(q.Components, q.Tags, q.Bind, q.OrderShape, q.OrderField) { On = on, Radius = radius, Excluded = q.Excluded }, null, body);
            }
            case RepeatStmt r:
            {
                var count = LowerExpr(r.Count);
                if (r.Var is not null) DeclareName(r.Var, isLet: false, r.Span);
                return new IrLoop(IrLoopKind.Repeat, null, r.Var, null, null, count, LowerBlock(r.Body));
            }
            case MatchStmt m:
            {
                var match = new IrMatch(LowerExpr(m.Subject),
                    m.Arms.Select(a => { if (a.IsMark) UseMark(a.CaseName, a.Span); return new IrMatchArm(a.CaseName, LowerBlock(a.Body)); }).ToList(),
                    m.Else is null ? null : LowerBlock(m.Else));
                if (_importDepth == 0) _matches.Add((match, m));      // its case arms are checked once Resolve has run
                return match;
            }
            case ReturnStmt r: return new IrReturn(r.Value is null ? null : LowerExpr(r.Value));
            case BreakStmt: return new IrBreak();
            case ContinueStmt: return new IrContinue();
            case AssignStmt a: return LowerAssign(a);
            // A STATEMENT THAT IS JUST A NAME DOES NOTHING, in either runtime — no call, no assignment,
            // no effect. It is worth reporting because of how it is usually reached: `int i = 0` is not
            // VeinScript (locals are `let`/`var`, LANGUAGE §7), and it parses as TWO statements — a bare
            // `int`, then an assignment to `i`. The interpreter created `i` on that assignment and ran
            // the program, so the mistake survived every check and surfaced only at `veinc build`, as
            // `error CS0103: The name 'int' does not exist` in a file nobody wrote.
            case ExprStmt { Expr: NameExpr n } e2 when !_localFuncs.Contains(n.Name):
                _diag.Error("VS0241", TypeNames.Contains(n.Name)
                    ? $"`{n.Name}` is a type, and a declaration here does not lead with one. VeinScript " +
                      $"spells a local `let i = 0` or `var i: {n.Name} = 0` — `{n.Name} i = 0` parses as " +
                      "two statements, a bare type name and an assignment, which is why it runs " +
                      "interpreted and will not compile."
                    : $"`{n.Name}` on its own does nothing — a statement has to call, assign or emit.",
                    e2.Span);
                return new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));

            case ExprStmt e: return new IrExprStmt(LowerExpr(e.Expr));

            // IOP surface sugar → runtime calls / if
            case MarkStmt mk:
            {
                UseMark(mk.Mark, mk.Span);
                if (!NotGivenHere(mk.Mark, $"`{(mk.Remove ? "unmark" : "mark")}` it", mk.Span))
                    return new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));
                // `mark h.from #AcmeKey` (D37): the issuer gives its keyed mark to the SHARD that sent what it heard, by
                // that shard's key — the one way a mark crosses to another bundle's shard, and only a keyed one.
                if (mk.Target is MemberExpr { Name: "from" } sender)
                {
                    if (KeyedIssuer(mk.Mark) is null)
                    {
                        _diag.Error("VS0428", $"`{(mk.Remove ? "unmark" : "mark")} {"…"}.from #{mk.Mark}` gives a mark to the shard that sent " +
                            $"an event, and only a KEYED mark crosses to another bundle's shard that way: declare it `keyed(\"…\") mark " +
                            $"#{mk.Mark}` and give it after `secret opens #{mk.Mark}`. A plain mark goes on this bundle's own shards " +
                            "(`mark !Shard #M`) or on an entity.", mk.Span);
                        return new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));
                    }
                    _shardMarks.Add(mk.Mark);
                    return new IrExprStmt(new IrRuntimeCall(mk.Remove ? "UnmarkShard" : "MarkShard", new IrExpr[]
                        { LowerExpr(new MemberExpr(sender, "key", sender.Span)), new IrLiteral(mk.Mark, IrLiteralKind.String) }));
                }
                string fn = mk.Remove ? "RemoveTag" : "AddTag";
                return new IrExprStmt(new IrRuntimeCall(fn,
                    new IrExpr[] { LowerExpr(mk.Target), new IrTypeNameExpr(mk.Mark) }));
            }
            case EmitStmt em:
            {
                if (em.FillRest) _diag.Error("VS0347", SavedQuestion("fields"), em.FillAt ?? em.Span);
                CheckEventRef(em.EventPath, em.Event, em.Span);
                CheckEmitPayload(em);
                RegisterImportedEvent(em.EventPath, em.Event);
                NoteEventUse(em.EventPath, em.Event);
                string key = EventKey(em.EventPath, em.Event);
                NoteEmit(key, em.Span);
                return new IrExprStmt(new IrRuntimeCall("Emit",
                    new IrExpr[] { new IrStructInit(key,
                        LowerNamedFields(em.Fields, () => EventFields(em.EventPath, em.Event), "@" + em.Event), em.FillRest) }));
            }
            case DestroyStmt d:
                return new IrExprStmt(new IrRuntimeCall("DestroyEntity", new[] { LowerExpr(d.Target) }));
            case MuteStmt mu: return LowerMute(mu);
            case MarkShardStmt ms: return LowerMarkShard(ms);
            case AttachStmt at:
            {
                // Detaching takes the shape's marks off with it: the mark says the identity carries this
                // shape, and it no longer does. There is no refcount anywhere in the store, so this does
                // remove a mark that was also set by hand — the alternative leaves `#CameraFollow` on an
                // identity with no `$GameCamera`, which every query then acts on and cannot read.
                if (at.Remove)
                {
                    // It is gone now, so a later attach of it is a fresh one, not a replacement. Recorded as
                    // an entry rather than by deleting the earlier one, which may belong to an outer block.
                    if (at.Target is NameExpr gone) _carried.Add((gone.Name, at.Shape, Gone));
                    RegisterAttachedShape(at.Shape, at.Span);
                    return WithShapeMarks(
                        new IrExprStmt(new IrRuntimeCall("RemoveComponent",
                            new IrExpr[] { LowerExpr(at.Target), new IrTypeNameExpr(at.Shape) })),
                        LowerExpr(at.Target), MarksOfShape(at.Shape, null, null, at.Span), remove: true);
                }

                // THE SAME IMPORT A BUILDER INCLUDE DOES, and for the same reason. `use Transform` then
                // `attach $Position to e { … }` resolved the name well enough to lower and to match a
                // `target $Position`, but the module carried no component type for it — so every read
                // of `m.Position.x` came back empty, silently, in a program that compiled without a
                // word. The include path was fixed for this once; the attach STATEMENT is the other
                // way in and was missed.
                RegisterAttachedShape(at.Shape, at.Span);
                NoteReattach(at);

                // AN ATTACH IS THE WHOLE COMPONENT (RULES 11b), so every field with a declared default that
                // the statement does not write is written here, at compile time. The interpreter seeded
                // those defaults itself while the C# backend emitted `new S { written }` and left the rest
                // at C#'s default — `attach $Price to e { amount: 5 }` was currency "EUR" interpreted and
                // empty compiled, with no note. Filled in the IR, both runtimes read the same thing.
                var written = at.Init is null
                    ? new List<(string, IrExpr)>()
                    : LowerNamedFields(at.Init, () => ShapeFieldList(at.Shape), "$" + at.Shape);
                if (ShapeFieldList(at.Shape) is { } declared)
                {
                    var named = written.Select(w => w.Item1).ToHashSet(StringComparer.Ordinal);
                    foreach (var f in declared)
                        if (f.Default is { } value && !named.Contains(f.Name)) written.Add((f.Name, LowerExpr(value)));
                }

                IrExpr init = at.Init is null && written.Count == 0
                    ? new IrTypeNameExpr(at.Shape)
                    : new IrStructInit(at.Shape, written);
                return WithShapeMarks(
                    new IrExprStmt(new IrRuntimeCall("AddComponent",
                        new IrExpr[] { LowerExpr(at.Target), init })),
                    LowerExpr(at.Target), MarksOfShape(at.Shape, null, null, at.Span), remove: false);
            }
            case ChanceStmt c:
                return new IrIf(
                    new IrBinary(IrBinOp.Lt, new IrRuntimeCall("random", Array.Empty<IrExpr>()),
                        new IrLiteral(c.Probability, IrLiteralKind.Percent)),
                    LowerBlock(c.Body), null);

            case BringStmt br when _ordering is not null: return LowerOrderedBring(br, _ordering);
            case BringStmt br: return LowerBring(br);
            case WeaveStmt ws: return LowerWeave(ws);
            case CollectionStmt cs: return LowerCollectionStmt(cs);

            // `ordered by k { bring … }` — each bring keeps its own lowering; what changes is the ORDER
            // they run in. The key is the argument named `k` in that bring's builder, found by expanding
            // the builder's params exactly as the binding does, so `$Shape` includes are seen through.
            case OrderedStmt os:
            {
                // The block is lowered NORMALLY — loops, ifs and all — with `_ordering` set. That flag is
                // what turns every `bring` reached along the way into an IrOrderedBring, however deep it
                // sits, so `target … { if … { bring … } }` orders the brings it actually performs. Doing
                // it any other way would mean re-implementing statement lowering here.
                // A bare key over ONE builder: say whose parameter it is. `ordered by rank` reads as if
                // `rank` were a variable in scope; `ordered by &Task.rank` says it is Task's parameter,
                // the value each `bring Task(…)` passes. The bare form stays for what only it can do —
                // a block that brings more than one builder.
                if (os.Builder is null && BuildersBrought(os.Body).Distinct(StringComparer.Ordinal).ToList() is [var only])
                    _diag.Warning("VS0343",
                        $"`ordered by {os.Key}` — write `ordered by &{only}.{os.Key}`, which says the key is " +
                        $"{only}'s parameter '{os.Key}'. The bare form is for a block that brings more than one builder.",
                        os.Span);

                var prevOrder = _ordering;
                _ordering = os;
                try
                {
                    var stmts = new List<IrStmt>();
                    foreach (var st in os.Body) stmts.Add(LowerStmt(st));
                    return new IrOrdered(new IrBlock(stmts));
                }
                finally { _ordering = prevOrder; }
            }

            default:
                _diag.Error("VS0201", $"Cannot lower statement {s.GetType().Name}.", s.Span);
                return new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));
        }
    }

    /// `bring [N] Builder(args)` desugars to: bind params, then emit the builder's output fragment
    /// event — repeated N times. Params are the builder's members minus its output field (markup/
    /// code/css); that output field's `=` value is the template. No new IR node.
    // Resolve a qualified `*Author.Bundle.Publicator.&Builder` against the stdlib builders, matching by
    // trailing segments (so a shorter qualifier still resolves, like the qualified event refs).
    //
    // Returns the index KEY as well, because the builder's own `$Shape` includes have to be resolved
    // against the bundle that DECLARED it, not the one bringing it — see ResolveOwnedShape.
    private (string Key, BuilderDecl Value)? ResolveExternalBuilder(IReadOnlyList<string> path, string name)
    {
        string refKey = RefKey(path, name);
        foreach (var kv in Index.Builders)
            if (kv.Key == refKey || kv.Key.EndsWith("." + refKey, StringComparison.Ordinal)) return (kv.Key, kv.Value);
        return null;
    }

    /// A bare `$Shape` include inside a builder that came from ANOTHER bundle resolves against that
    /// bundle, never against the consumer's shapes.
    ///
    /// Without this, `ExpandMembers` looked the name up in `_shapeFields` — which holds only the bundle
    /// being lowered — so an imported builder's include found nothing and expanded to zero fields. The
    /// symptom pointed everywhere but the cause: a VS0210 *warning* against the library's source, then a
    /// VS0204 *error* at every call site in the consumer saying the builder takes 0 params.
    ///
    /// `ownerKey` is `Author.Bundle.Publicator.Member`. The shape may sit in any publicator of that
    /// bundle, so the search is on the `Author.Bundle.` prefix — the same "a bundle's publicators are one
    /// vocabulary" rule `use` follows.
    private List<FieldDecl>? ResolveOwnedShape(string? ownerKey, string name) =>
        FindOwnedShape(ownerKey, name)?.Fields;

    private (string Key, List<FieldDecl> Fields)? FindOwnedShape(string? ownerKey, string name)
    {
        if (ownerKey is null) return null;

        int firstDot = ownerKey.IndexOf('.');
        int secondDot = firstDot < 0 ? -1 : ownerKey.IndexOf('.', firstDot + 1);
        if (secondDot < 0) return null;
        string bundlePrefix = ownerKey[..(secondDot + 1)];          // "Author.Bundle."

        foreach (var kv in Index.Shapes)
            if (kv.Key.StartsWith(bundlePrefix, StringComparison.Ordinal) &&
                kv.Key.EndsWith("." + name, StringComparison.Ordinal))
                return (kv.Key, kv.Value.Members.OfType<FieldDecl>().ToList());
        // A shape of a bundle the OWNER needs (`builder Plot { $Plot $Position $Image }` where $Image is Vein.Graphics's):
        // the builder means what it meant where it was written, though the bundle bringing it never needed that bundle.
        if (OwnerScope(ownerKey[..secondDot]) is { } scope)
        {
            var hits = Index.Shapes.Where(kv =>
            {
                var parts = kv.Key.Split('.');
                return parts.Length >= 3 && parts[^1] == name && scope.Needs.Contains(parts[0] + "." + parts[1]);
            }).ToList();
            if (hits.Count == 1) return (hits[0].Key, hits[0].Value.Members.OfType<FieldDecl>().ToList());
        }
        // The owner's builder names a registry word it never declared (`builder Sheep { $Name $Health … }`, D36): the
        // bundle bringing it reads the registry's, as the owner did.
        return RegistryWord(Index.Shapes, name) is { } word ? (word.Key, word.Value.Members.OfType<FieldDecl>().ToList()) : null;
    }

    /// `bring Unit(10, 6)` where `Unit` is an identity template — a builder carrying a `mark` member.
    ///
    /// Desugars to the spawn/attach/mark sequence an author would write by hand, and to the SAME IR
    /// nodes, so the two forms cannot drift apart: `spawn()` is immediate, `attach` and `mark` are
    /// deferred to the commit point exactly as the statements are. `bring N Unit(…)` wraps the whole
    /// sequence in the repeat `LowerBring` already builds, so it makes N separate identities.
    ///
    /// Arguments bind positionally across the includes in declaration order — `$Health` takes hp, then
    /// `$Shield` takes sp — which is the same rule that flattens includes into a fragment builder's
    /// parameter list, just grouped back into one `attach` per shape.
    private IrStmt LowerIdentityBring(BringStmt br, BuilderDecl b, string? ownerKey,
                                      IReadOnlyDictionary<string, Expr>? fixedArgs = null, string? outsideKey = null)
    {
        var stmts = new List<IrStmt>();

        // `bring X(…) as out` names the identity instead of hiding it in a generated local. A count
        // rebinds on every iteration, so the name would mean only the last one — refused rather than
        // silently kept.
        if (br.Bind is not null && br.Count is not null)
            _diag.Error("VS0222",
                $"`bring {b.Name}(…) as {br.Bind}` cannot take a count — the name would bind only the last one.",
                br.Span);

        // Only the GENERATED name consumes a depth slot; `as` names it instead. Decrementing
        // unconditionally at the end drove the counter negative and produced `__ent-1`.
        //
        // `??` rather than a ternary on `generated`: the compiler cannot tie that flag back to the null
        // check, so the ternary read as `string? → string` (CS8600/CS8604). The right-hand side still
        // only evaluates — and so only bumps the depth — when there is no name.
        // The identity path walks members rather than computing a parameter list, so the arity check
        // needs the list built for it — the same expansion the fragment path already does.
        // A FIXED parameter consumes no argument, so it is not a slot the call has to fill.
        CheckTooFewArgs(br, b.Name,
            ExpandMembers(b.Members.Where(m => m is not MarkMember), ownerKey)
                .Where(p => fixedArgs is null || !fixedArgs.ContainsKey(p.Name)).ToList());

        bool generated = br.Bind is null;
        string ent = br.Bind ?? ("__ent" + _identityDepth++);
        if (br.Bind is not null) DeclareName(br.Bind, isLet: false, br.Span);
        // A woven record lands ON the identity its weave pre-spawned (D23), so a record further down the text
        // could already be named by one above it; every other bring spawns here, as it always has.
        stmts.Add(new IrLet(ent, null, _bringOnto ?? new IrCall(new IrLocalRef("spawn"), Array.Empty<IrExpr>()), false));

        int arg = 0;
        int member = 0;
        var slots = new List<Slot>();   // every field the walk visits, in the order it binds them — vein.lock's record
        foreach (var m in b.Members)
        {
            member++;
            switch (m)
            {
                case ShapeInclude si:
                {
                    var (shapeKey, fields) = IncludeFields(si, ownerKey);
                    if (fields is null)
                    {
                        _diag.Warning("VS0210", $"Unknown shape '${si.Shape}' in include.", si.Span);
                        continue;
                    }

                    // This bring ATTACHES the shape, so the module needs its type — otherwise the write
                    // lands and every later read of it comes back empty. Registered from the FULL field
                    // list, not `take` below: a `$Shape.field` include narrows what this bring supplies,
                    // not what the component is.
                    RegisterImportedShape(si.Shape, fields);

                    // `$Shape.field` includes ONE field; the rest of the shape keeps its declared default.
                    var take = si.Field is null ? fields.Where(BringsAValue).ToList() : fields.Where(f => f.Name == si.Field).ToList();
                    var init = new List<(string, IrExpr)>();
                    foreach (var f in take)
                    {
                        slots.Add(new Slot(f.Name, f.Type, f.Default is not null, shapeKey, si.Field is null, fields, member));
                        // A FIXED parameter takes the variant's value and consumes NO argument slot —
                        // which is what makes `bring BigCoin(x, y, z)` pass the base's remaining slots
                        // positionally rather than shifting every one of them by however many the variant
                        // happened to fix.
                        if (fixedArgs is not null && fixedArgs.TryGetValue(f.Name, out var pinned))
                        {
                            init.Add((f.Name, LowerExpr(pinned)));
                            continue;
                        }
                        // `bring Server("S1", 9811, [1, 2])` into `~<list> peers: Entity` — each literal checked (D24).
                        if (f.Collection is { } fc && arg < br.Args.Count && br.Args[arg] is ListLitExpr items)
                            foreach (var item in items.Items) CheckElement(item, fc.Element, $"{si.Shape}.~{f.Name}");
                        IrExpr value = BindArg(arg < br.Args.Count ? br.Args[arg] : null,
                                               f.Default, f.Type, br.FillRest, b.Name, f.Name);
                        arg++;
                        init.Add((f.Name, value));
                    }
                    stmts.Add(new IrExprStmt(new IrRuntimeCall("AddComponent",
                        new IrExpr[] { new IrLocalRef(ent), new IrStructInit(si.Shape, init) })));

                    // …and the marks the shape brings, beside the component rather than a frame after it.
                    // A `$Shape.field` include still gets them: it narrows what this bring SUPPLIES, not
                    // what the identity ends up carrying.
                    foreach (var tag in MarksOfShape(si.Shape, si.Path, ownerKey, si.Span))
                        stmts.Add(new IrExprStmt(new IrRuntimeCall("AddTag",
                            new IrExpr[] { new IrLocalRef(ent), new IrTypeNameExpr(tag) })));
                    break;
                }

                case MarkMember mm:
                    foreach (var tag in mm.Marks)
                    {
                        // A mark on an imported builder belongs to the bundle that DECLARED the builder.
                        // Counting it as this bundle's own use would demand a `mark #X` line for a name
                        // the author never wrote — and report it at a span inside the other bundle.
                        if (ownerKey is not null) _importedMarks.Add(tag);
                        UseMark(tag, mm.Span);
                        stmts.Add(new IrExprStmt(new IrRuntimeCall("AddTag",
                            new IrExpr[] { new IrLocalRef(ent), new IrTypeNameExpr(tag) })));
                    }
                    break;

                // A loose field has no component to land in. Silently dropping it would take an argument
                // and put it nowhere, so it is reported at the declaration that caused it.
                case FieldDecl fd:
                    _diag.Error("VS0206",
                        $"Identity template '{b.Name}' cannot carry the field '{fd.Name}' — a `mark` member " +
                        "makes it build an identity, and every value it takes has to belong to a $Shape it " +
                        "attaches. Move the field into a shape, or drop the `mark` to make this a builder " +
                        "that emits.", fd.Span);
                    break;
            }
        }

        if (arg < br.Args.Count && !br.FillRest)
            _diag.Error("VS0204", $"Builder '{b.Name}' takes {arg} param(s), got {br.Args.Count}.", br.Span);

        NoteBuilderUse(outsideKey, b.Name, slots, fixedArgs, br.Span);

        if (generated) _identityDepth--;
        // Transparent when it binds a name: the C# backend braces a block, and `out` must outlive it.
        var body = new IrBlock(stmts, Transparent: br.Bind is not null);
        return br.Count is null ? body
             : new IrLoop(IrLoopKind.Repeat, null, null, null, null, LowerExpr(br.Count), body);
    }

    /// Every builder a block brings, however deep the `bring` sits — the set `ordered by` reorders.
    private static IEnumerable<string> BuildersBrought(IEnumerable<Stmt> body)
    {
        foreach (var s in body)
        {
            IEnumerable<string> inner = s switch
            {
                BringStmt b => new[] { b.Builder },
                Block bl => BuildersBrought(bl.Statements),
                IfStmt i => BuildersBrought(i.Then.Statements).Concat(i.Else is Stmt e ? BuildersBrought(new[] { e }) : Array.Empty<string>()),
                TargetStmt t => BuildersBrought(t.Body.Statements),
                QueryStmt q => BuildersBrought(q.Body.Statements),
                RepeatStmt r => BuildersBrought(r.Body.Statements),
                WhileStmt w => BuildersBrought(w.Body.Statements),
                ChanceStmt c => BuildersBrought(c.Body.Statements),
                MatchStmt m => m.Arms.SelectMany(a => BuildersBrought(a.Body.Statements))
                                .Concat(m.Else is null ? Array.Empty<string>() : BuildersBrought(m.Else.Statements)),
                _ => Array.Empty<string>(),
            };
            foreach (var n in inner) yield return n;
        }
    }

    /// Nesting depth of identity templates being lowered, so two in one scope get distinct entity locals.
    private int _identityDepth;

    /// The enclosing `ordered by`, or null. Set for the whole of an ordered block's lowering so that a
    /// `bring` anywhere inside it — nested in a `target`, in an `if`, in both — becomes a deferred one.
    private OrderedStmt? _ordering;

    /// One `bring` inside an `ordered by`, paired with the argument that decides its position.
    ///
    /// The key is one of the bring's OWN ARGUMENTS, found by name among the builder's parameters. That is
    /// what makes this work on data: the same written statement inside a loop yields a different key per
    /// row, because the argument expression is re-evaluated each time round.
    private IrStmt LowerOrderedBring(BringStmt b, OrderedStmt os)
    {
        // A qualified key names ONE builder, so every bring in the block must be that builder —
        // otherwise the key means nothing for the others and their order would be silently arbitrary.
        // The bare form has no such constraint: it resolves per bring.
        if (os.Builder is { } want && !string.Equals(b.Builder, want, StringComparison.Ordinal))
        {
            _diag.Error("VS0225",
                $"`ordered by &{want}.{os.Key}` names {want}'s parameter, but this brings " +
                $"'{b.Builder}'. Qualify with the builder each bring uses, or drop the " +
                $"`&{want}.` and order by the bare name '{os.Key}'.", b.Span);
            return LowerBringDirect(b);
        }

        IrExpr key = new IrLiteral(0L, IrLiteralKind.Int);
        if (_builders.TryGetValue(b.Builder, out var bd))
        {
            var prms = ExpandMembers(bd.Members.Where(m => !(m is FieldDecl f && OutputFields.Contains(f.Name))), null);

            // `&Row.$Row.rank` narrows to the include that contributed it. Without the shape segment a
            // name matching TWICE is refused rather than guessed at: two includes can each carry `rank`,
            // and taking the first would be a wrong answer with nothing in the output to show for it.
            var hits = new List<(string? From, int At)>();
            for (int i = 0; i < prms.Count; i++)
                if (prms[i].Name == os.Key && (os.Shape is null || prms[i].From == os.Shape))
                    hits.Add((prms[i].From, i));

            if (hits.Count == 0)
                _diag.Error("VS0224",
                    os.Shape is null
                        ? $"builder '{b.Builder}' has no parameter '{os.Key}' to order by. It takes: " +
                          string.Join(", ", prms.Select(p => p.Name)) + "."
                        : $"builder '{b.Builder}' has no parameter '{os.Key}' from ${os.Shape}. It takes: " +
                          string.Join(", ", prms.Select(p => p.From is null ? p.Name : "$" + p.From + "." + p.Name)) + ".",
                    b.Span);
            else if (hits.Count > 1)
                _diag.Error("VS0226",
                    $"'{os.Key}' is ambiguous in builder '{b.Builder}' — it comes from " +
                    string.Join(" and ", hits.Select(h => "$" + (h.From ?? "?"))) +
                    $". Say which: `ordered by &{b.Builder}.${hits[0].From}.{os.Key}`.", b.Span);
            else if (hits[0].At < b.Args.Count) key = LowerExpr(b.Args[hits[0].At]);
            else
                _diag.Error("VS0224",
                    $"`bring {b.Builder}` does not supply '{os.Key}', so there is nothing to order it by.",
                    b.Span);
        }
        else _diag.Error("VS0203", $"Unknown builder '{b.Builder}'.", b.Span);

        var lowered = LowerBringDirect(b);
        return new IrOrderedBring(key, lowered as IrBlock ?? new IrBlock(new[] { lowered }));
    }

    // ---- ~ collections (D24) ------------------------------------------------------------------------------

    private static readonly string[] CollectionKinds = { "list", "set", "ring", "map" };

    /// Whether a bring of the shape takes a value for this field. A `~<map>` does not: it has no literal
    /// yet, starts empty and fills through `.put` — so it takes no argument slot.
    private static bool BringsAValue(FieldDecl f) => f.Collection is not { Kind: "map" };
    private static readonly string[] KeyTypes = { "string", "int", "Entity" };
    private static readonly string[] ElementTypes = { "Entity", "int", "float", "string", "bool" };

    /// A `~<kind> name: Element` declaration checked (VS0374) and carried into the IR. Null for any other field.
    private IrCollection? CheckCollection(FieldDecl f)
    {
        if (f.Collection is not { } c) return null;
        if (!CollectionKinds.Contains(c.Kind))
            _diag.Error("VS0374", $"`~<{c.Kind}>` is not a collection kind — a collection is `~<list>` (ordered, repeats), " +
                "`~<set>` (unique) or `~<ring N>` (the last N).", f.Span);
        else if (c.Kind == "ring" && c.Size <= 0)
            _diag.Error("VS0374", $"`~<ring>` keeps the last N — give it a size: `~<ring 20> {f.Name}: {c.Element}`.", f.Span);
        else if (c.Kind != "ring" && c.Size != 0)
            _diag.Error("VS0374", $"Only a ring has a size — `~<{c.Kind}> {f.Name}` grows as it needs.", f.Span);
        if (!ElementTypes.Contains(c.Element))
            _diag.Error("VS0374", $"A collection holds {string.Join(", ", ElementTypes)} or `$Shape` — not `{c.Element}`. " +
                "For records with fields, collect the identities that carry them: `~<list> items: $Item`.", f.Span);
        if (c.Owns && c.Element != "Entity")
            _diag.Error("VS0374", $"`owns` is for identities — a `{c.Element}` has no identity to end. Drop `owns`, or collect " +
                "identities: `~<list> items: owns $Item`.", f.Span);
        if (c.Kind == "map" && c.Key is not null && !KeyTypes.Contains(c.Key))
            _diag.Error("VS0374", $"A map's key is string, int, Entity or `$Shape` — not `{c.Key}`.", f.Span);
        foreach (var shape in new[] { c.Carries, c.KeyCarries })
            if (shape is not null && !_shapeFields.ContainsKey(shape) && ResolveUsed(Index.Shapes, "$", shape, f.Span) is null)
                _diag.Error("VS0233", $"Unknown shape '${shape}' — `{f.Name}` collects identities that carry it.", f.Span);
        return new IrCollection(c.Kind, c.Size, c.Element, c.Carries, c.Owns) { Key = c.Key, KeyCarries = c.KeyCarries };
    }

    /// The declared field a `x.Shape.field` reads, when its receiver names a shape — so `.~` can be
    /// checked against what the field IS.
    // A shape of THIS bundle, else one a needed bundle shares: `d.Document.~recents.add(r)` on the stdlib's $Document
    // was VS0372 ("not a collection") in any program, because only local shapes were looked at.
    private FieldDecl? CollectionField(MemberExpr me)
    {
        if (me.Receiver is not MemberExpr { Name: var shape }) return null;
        if (_shapeFields.TryGetValue(shape, out var fs)) return fs.FirstOrDefault(f => f.Name == me.Name);
        return ResolveUsed(Index.Shapes, "$", shape, me.Span, report: false)?.Value.Members.OfType<FieldDecl>().FirstOrDefault(f => f.Name == me.Name);
    }

    /// `~` exactly where a field is a collection: a plain read of one is VS0373, `.~` on another field VS0372.
    private void CheckCollectionRead(MemberExpr me)
    {
        if (CollectionField(me) is not { } f) return;
        if (f.Collection is not null && !me.Collection)
            _diag.Error("VS0373", $"`{me.Name}` is a collection — read it as `.~{me.Name}`, so a reader sees it is one.", me.Span);
        else if (f.Collection is null && me.Collection)
            _diag.Error("VS0372", $"`{me.Name}` is not a collection — `~` is for a field declared `~<list>`, `~<set>`, `~<ring N>` or `~<map>`.", me.Span);
    }

    /// A literal going into a collection of `element` (VS0371). A non-literal of unknown type is not
    /// reported — RULES 26: a warning that fires on correct code is worse than none.
    private void CheckElement(Expr value, string element, string where)
    {
        if (value is not LiteralExpr lit) return;
        bool fits = element switch
        {
            "Entity" => false,
            "int" => lit.Kind == LiteralKind.Int,
            "float" => lit.Kind is LiteralKind.Int or LiteralKind.Float,
            "string" => lit.Kind == LiteralKind.String,
            "bool" => lit.Kind == LiteralKind.Bool,
            _ => true,
        };
        if (!fits)
            _diag.Error("VS0371", element == "Entity"
                ? $"{where} holds identities, and `{AstPrinter.Ex(lit)}` is a value — give it an identity (a `bring … as x`, a binding)."
                : $"{where} holds {element}, and `{AstPrinter.Ex(lit)}` is not one.", value.Span);
    }

    /// `add v to s.Shape.~field` / `remove v from …` → a runtime call the interpreter queues for the commit.
    private IrStmt LowerCollectionStmt(CollectionStmt cs)
    {
        string verb = cs.Op.ToString().ToLowerInvariant();
        if (cs.Target is not MemberExpr { Collection: true, Receiver: MemberExpr { Receiver: var owner, Name: var shape } } me
            || CollectionField(me) is not { Collection: { } c })
        {
            _diag.Error("VS0372", $"`.{verb}(…)` changes a collection — write the field as " +
                "`x.Shape.~field`, where the field is declared `~<list>`, `~<set>`, `~<ring N>` or `~<map>`.", cs.Span);
            return new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));
        }
        string where = $"{shape}.~{me.Name}";
        bool map = c.Kind == "map";
        if (map && cs.Op == CollectionOp.Add)
            _diag.Error("VS0375", $"{where} is a `~<map>` — it takes `.put(key, value)`.", cs.Span);
        if (!map && cs.Op == CollectionOp.Put)
            _diag.Error("VS0375", $"`.put(key, value)` is for a `~<map>` — {where} is a `~<{c.Kind}>`: `.add(x)`.", cs.Span);

        IrExpr[] Head() => new IrExpr[] { LowerExpr(owner), new IrLiteral(shape, IrLiteralKind.String), new IrLiteral(me.Name, IrLiteralKind.String) };
        IrStmt Call(string name, params IrExpr[] rest) => new IrExprStmt(new IrRuntimeCall(name, Head().Concat(rest).ToArray()));

        switch (cs.Op)
        {
            case CollectionOp.Clear: return Call("CollClear");
            // `.move(x, i)` — x, already in the list, to place i (0 is first). An ORDER: a map has none (VS0375).
            case CollectionOp.Move:
                if (map) { _diag.Error("VS0375", $"`.move(x, index)` reorders a list — {where} is a `~<map>`, which has no order.", cs.Span); break; }
                if (cs.Values.Count != 2) return new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));
                CheckElement(cs.Values[0], c.Element, where);
                return Call("CollMove", LowerExpr(cs.Values[0]), LowerExpr(cs.Values[1]));
            case CollectionOp.Put:
                if (cs.Values.Count != 2) return new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));
                CheckElement(cs.Values[0], map ? c.Key! : c.Element, $"{where}'s keys");
                CheckElement(cs.Values[1], c.Element, where);
                return Call("CollPut", LowerExpr(cs.Values[0]), LowerExpr(cs.Values[1]));
        }
        // One change per value, in the order written — `.add("a", "b")` is `.add("a")` then `.add("b")`.
        var stmts = new List<IrStmt>();
        foreach (var v in cs.Values)
        {
            CheckElement(v, map ? c.Key! : c.Element, map ? $"{where}'s keys" : where);
            stmts.Add(Call(cs.Op == CollectionOp.Add ? "CollAdd" : "CollRemove", LowerExpr(v)));
        }
        return stmts.Count == 1 ? stmts[0] : new IrBlock(stmts, Transparent: true);
    }

    // ---- weave · loom · format (D23) ---------------------------------------------------------------------

    /// While a loom's record lowers: the identity its bring lands ON (pre-spawned by the weave), in place
    /// of a fresh `spawn()`. Null for every other bring.
    private IrExpr? _bringOnto;

    /// This bundle's looms and formats as checked — what tooling shows, resolved exactly as weaving will.
    public IReadOnlyList<LoomInfo> Looms => _looms;
    public IReadOnlyList<FormatInfo> Formats => _formatInfos;
    private readonly List<LoomInfo> _looms = new();
    private readonly List<FormatInfo> _formatInfos = new();

    /// The parameters a woven record supplies, in binding order — a bring's, less the ones a variant fixed.
    private List<(string Name, TypeRef? Type, Expr? Default, string? From)> WovenParams(BringTarget t) =>
        BringParams(t).Params.Where(p => t.Fixed is null || !t.Fixed.ContainsKey(p.Name)).ToList();

    private WeaveParam ToWeaveParam((string Name, TypeRef? Type, Expr? Default, string? From) p)
    {
        // The shape the parameter came from: this bundle's, else a needed one's (`loom<Json> SavedLane { $Lane }` over the
        // stdlib's $Lane) — without it a `~<list> cards: owns $Card` lost its element shape and was written empty.
        var fields = p.From is null ? null
            : _shapeFields.TryGetValue(p.From, out var fs) ? fs
            : Index.Shapes.FirstOrDefault(kv => kv.Key == p.From || kv.Key.EndsWith("." + p.From, StringComparison.Ordinal)).Value?.Members.OfType<FieldDecl>().ToList();
        var collection = fields?.FirstOrDefault(f => f.Name == p.Name)?.Collection;
        return new(p.Name, p.Type?.Name ?? "string", p.Default is not null, p.Type?.Args.FirstOrDefault()?.Name,
            // A `~` collection's kind (D24), so a weave reports a duplicate in a `~<set>` rather than folding it away;
            // and the shape its elements carry, so `toText` names a linked card by the CARD's first field.
            collection?.Kind, collection?.Carries);
    }

    /// A format by name, seen from the bundle `ownerKey` belongs to (null: this one) — local, then built-in,
    /// then `need`; a qualified `*A.B.Name` by its path. BuiltIn is true for Json/Csv/Ini/KeyValue.
    private (FormatDecl? Decl, string? Key, bool BuiltIn)? ResolveFormat(
        IReadOnlyList<string> path, string name, string? ownerKey, SourceSpan span, bool report = true)
    {
        if (path.Count > 0)
        {
            string refKey = RefKey(path, name);
            foreach (var kv in Index.Formats)
                if (kv.Key == refKey || kv.Key.EndsWith("." + refKey, StringComparison.Ordinal)) return (kv.Value, kv.Key, false);
            return null;
        }
        if (ownerKey is null && _formats.TryGetValue(name, out var local)) return (local, null, false);
        if (ownerKey is not null)
        {
            // A format the OWNING bundle shares — its `formats/` — before anything this bundle can see.
            var parts = ownerKey.Split('.');
            string prefix = parts.Length >= 2 ? parts[0] + "." + parts[1] + "." : ownerKey + ".";
            foreach (var kv in Index.Formats)
                if (kv.Key.StartsWith(prefix, StringComparison.Ordinal) && kv.Key.EndsWith("." + name, StringComparison.Ordinal))
                    return (kv.Value, kv.Key, false);
        }
        if (Weave.BuiltIns.Contains(name)) return (null, null, true);
        var used = ResolveUsed(Index.Formats, "format ", name, span, report);
        return used is null ? null : (used.Value.Value, used.Value.Key, false);
    }

    /// `name` flattened through its `from` chain into what the reader needs: the built-in at its root (or ""
    /// for a custom one) and the lines in force — a base's first, each `from` overriding. Null with the
    /// reason and its code (VS0367 an unknown base, VS0366 a cycle) when it cannot be.
    private WeaveFormat? FlattenFormat(string name, FormatDecl? decl, string? ownerKey, SourceSpan span, out string? error, out string code)
    {
        error = null;
        code = "VS0366";
        if (decl is null) return new WeaveFormat(name, name, new Dictionary<string, string>(StringComparer.Ordinal));

        var chain = new List<FormatDecl>();
        var seen = new HashSet<FormatDecl>(ReferenceEqualityComparer.Instance);
        string root = "";
        FormatDecl? cur = decl;
        string? owner = ownerKey;
        while (cur is not null)
        {
            if (!seen.Add(cur)) { error = $"`from` goes round in a circle through {cur.Name}"; return null; }
            chain.Add(cur);
            if (cur.Base is null) break;
            if (ResolveFormat(cur.BasePath, cur.Base, owner, span, report: false) is not { } b)
            {
                error = $"no format '{cur.Base}' to start from — the built-ins are {string.Join(", ", Weave.BuiltIns)}";
                code = "VS0367";
                return null;
            }
            if (b.BuiltIn) { root = cur.Base; break; }
            owner = b.Key ?? owner;
            cur = b.Decl;
        }

        var lines = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<(string Name, bool Optional)>? columns = null;
        foreach (var f in Enumerable.Reverse(chain))
            foreach (var l in f.Lines)
                if (l.Word == "columns") columns = l.Columns;
                else if (l.Text is not null) lines[l.Word] = l.Text;
        return new WeaveFormat(name, root, lines, columns);
    }

    /// A format, checked where it is DECLARED (so a broken one is reported once, used or not).
    private void CheckFormat(FormatDecl f)
    {
        var said = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in f.Lines)
        {
            if (!Weave.Words.Contains(l.Word))
                _diag.Error("VS0366", $"`{l.Word}` is not a format word — a format says {string.Join(", ", Weave.Words)}.", l.Span);
            else if (!said.Add(l.Word))
                _diag.Error("VS0366", $"`{l.Word}` is said twice in format {f.Name} — keep one.", l.Span);
            else if (l.Word != "columns" && string.IsNullOrEmpty(l.Text))
                _diag.Error("VS0366", $"`{l.Word} \"\"` says nothing — give it the text it is about.", l.Span);
        }

        var flat = FlattenFormat(f.Name, f, null, f.Span, out string? error, out string code);
        _formatInfos.Add(new FormatInfo(f, flat));
        if (flat is null)
        {
            _diag.Error(code, $"format {f.Name}: {error}.", f.Span);
            return;
        }
        if (flat.Line("delimiter") is not null && flat.Root != "Csv")
            _diag.Error("VS0366", $"format {f.Name} says `delimiter`, which only a format `from Csv` has — " +
                "a custom format cuts its values with `values`.", f.Lines.First(l => l.Word == "delimiter").Span);
        // `owner` names whose a nested record is, so it means something only where records nest: in JSON,
        // under a `records` path.
        if (flat.Line("owner") is not null && (flat.Root != "Json" || flat.Line("records") is null))
            _diag.Error("VS0366", $"format {f.Name} says `owner`, which only a format `from Json` with a `records` path has — " +
                "it gives each record the name of the object it is nested in (`records \"cards.abilities\"  owner \"card\"`).",
                f.Lines.FirstOrDefault(l => l.Word == "owner")?.Span ?? f.Span);
    }

    /// A loom, checked where it is declared: its format exists, it builds an identity, its columns name
    /// its parameters.
    private void CheckLoom(BuilderDecl b)
    {
        if (b.Loom is null) return;
        if (!b.Members.Any(m => m is ShapeInclude or MarkMember))
        {
            _diag.Error("VS0365", $"loom<{b.Loom}> {b.Name} has no shape and no mark, so a record would bring nothing. " +
                "Give it the shapes a record fills (`$Server`), as a builder has.", b.Span);
            return;
        }
        if (ResolveFormat(b.LoomPath, b.Loom, null, b.Span) is not { } fr)
        {
            _diag.Error("VS0367", $"loom<{b.Loom}> {b.Name}: no format '{b.Loom}'. The built-ins are " +
                $"{string.Join(", ", Weave.BuiltIns)}; a format of your own is a file formats/{b.Loom}.vein, " +
                "or `need` the bundle that has it.", b.Span);
            return;
        }
        var flat = FlattenFormat(b.Loom, fr.Decl, fr.Key, b.Span, out _, out _);
        if (ResolveBringTarget(Array.Empty<string>(), b.Name, b.Span) is not { } target) return;
        var prms = WovenParams(target);
        // A record names its values by FIELD, so two shapes with a field of the same name share one value:
        // `loom<Json> Thing { $Position $Rotation }` wrote the rotation's x, y, z as the position's, silently.
        if (prms.GroupBy(p => p.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } clash)
        {
            _diag.Error("VS0389", $"loom<{b.Loom}> {b.Name}: {string.Join(" and ", clash.Select(p => "$" + (p.From ?? "?")).Distinct())} both have " +
                $"a field `{clash.Key}`, and a record names its values by field — one would overwrite the other. Keep one of them " +
                "in this loom, and give the other a loom of its own.", b.Span);
            return;
        }
        _looms.Add(new LoomInfo(b.Name, b.Loom, flat, prms.Select(ToWeaveParam).ToList(), b.Span));

        if (flat is not { Columns: { } columns }) return;
        var names = prms.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var c in columns.Where(c => !names.Contains(c.Name)))
            _diag.Warning("VS0368", $"format {b.Loom} has a column `{c.Name}`, and loom {b.Name} has no parameter of that " +
                "name — its values will be read and dropped.", b.Span);
    }

    /// `weave Loom(text) [as x]` → one IrWeave. Each record is the bring a person would write, lowered here
    /// once with its arguments as locals and ONTO a pre-spawned identity: `bring Loom(__wv_p, …) as
    /// __wself`. The text is only read at run time, so problems in it are @Unwoven then, never compile errors.
    private IrStmt LowerWeave(WeaveStmt ws)
    {
        var noop = new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));
        if (ws.Args.Count != 1)
        {
            _diag.Error("VS0370", $"`weave {ws.Loom}(…)` takes exactly one argument, the text — got {ws.Args.Count}.", ws.Span);
            return noop;
        }
        var source = LowerExpr(ws.Args[0]);

        if (ResolveBringTarget(ws.LoomPath, ws.Loom, ws.Span) is not { } target)
        {
            string reff = ws.LoomPath.Count > 0 ? "*" + string.Join(".", ws.LoomPath) + ".&" + ws.Loom : ws.Loom;
            _diag.Error("VS0203", $"Unknown loom '{reff}'.", ws.Span);
            return noop;
        }
        var b = target.Decl;
        if (b.Loom is null)
        {
            _diag.Error("VS0365", $"`weave {ws.Loom}(…)`: {ws.Loom} is a builder, and a builder is brought. To read it from " +
                $"text, declare it `loom<Format> {ws.Loom} {{ … }}` — the same body, with the format its records are written in.", ws.Span);
            return noop;
        }

        // A local loom's format was checked where it is declared; an imported one is reported here, the
        // first place this bundle can see it.
        bool imported = target.OwnerKey is not null;
        if (ResolveFormat(b.LoomPath, b.Loom, target.OwnerKey, ws.Span, report: imported) is not { } fr)
        {
            if (imported) _diag.Error("VS0367", $"loom {ws.Loom}: no format '{b.Loom}' is in scope.", ws.Span);
            return noop;
        }
        if (FlattenFormat(b.Loom, fr.Decl, fr.Key ?? target.OwnerKey, ws.Span, out string? error, out string code) is not { } format)
        {
            if (imported) _diag.Error(code, $"loom {ws.Loom}'s format {b.Loom}: {error}.", ws.Span);
            return noop;
        }

        var prms = WovenParams(target);
        var record = new List<IrStmt>();
        foreach (var p in prms.Where(p => p.Default is not null))
            record.Add(new IrIf(new IrLocalRef("__wm_" + p.Name),
                new IrBlock(new IrStmt[] { new IrAssign(new IrLocalRef("__wv_" + p.Name), LowerExpr(p.Default!)) }), null));

        _bringOnto = new IrLocalRef("__wpre");
        try
        {
            record.Add(LowerBringDirect(new BringStmt(null, ws.Loom,
                prms.Select(p => (Expr)new NameExpr("__wv_" + p.Name, ws.Span)).ToList(), false, ws.Span)
                { BuilderPath = ws.LoomPath, Bind = "__wself" }));
        }
        finally { _bringOnto = null; }

        if (ws.Bind is not null) DeclareName(ws.Bind, isLet: false, ws.Span);
        return new IrWeave(ws.Loom, source, format, prms.Select(ToWeaveParam).ToList(),
            new IrBlock(record, Transparent: true), ws.Bind,
            System.IO.Path.GetFileName(ws.Span.File), ws.Span.Line);
    }

    /// `toText<Format>(Loom)` → one IrToText (D23, the way out). The LOOM says what is written — the identities
    /// carrying its shapes and marks, each as its parameters in order — and the FORMAT how; with no `<Format>`,
    /// the loom's own, so what is written is what `weave` reads. Problems a value can have (a separator inside
    /// it) are found at run time, record by record; what the compiler can see is refused here:
    /// VS0379 not a loom, VS0380 an unknown format.
    private IrExpr LowerToText(ToTextExpr tt)
    {
        var empty = new IrLiteral("", IrLiteralKind.String);
        string shown = tt.Format is null ? "toText" : $"toText<{tt.Format}>";
        if (tt.Loom is null)
        {
            _diag.Error("VS0379", $"`{shown}(…)` takes a loom — the name of a `loom<Format> Name {{ … }}`, which says " +
                "which identities to write and their fields. A value cannot say that.", tt.Span);
            return empty;
        }
        if (ResolveBringTarget(tt.LoomPath, tt.Loom, tt.Span) is not { } target)
        {
            _diag.Error("VS0379", $"`{shown}({tt.Loom})`: there is no loom '{tt.Loom}'.", tt.Span);
            return empty;
        }
        var b = target.Decl;
        if (b.Loom is null)
        {
            _diag.Error("VS0379", $"`{shown}({tt.Loom})`: {tt.Loom} is a builder, not a loom. Declare it " +
                $"`loom<Format> {tt.Loom} {{ … }}` — the same body — and it can be written as well as woven.", tt.Span);
            return empty;
        }

        // The format: the one asked for, else the loom's own (resolved from where the loom was declared).
        var fr = tt.Format is null
            ? ResolveFormat(b.LoomPath, b.Loom, target.OwnerKey, tt.Span, report: false)
            : ResolveFormat(tt.FormatPath, tt.Format, null, tt.Span);
        string formatName = tt.Format ?? b.Loom;
        if (fr is null)
        {
            _diag.Error("VS0380", $"`{shown}({tt.Loom})`: no format '{formatName}'. The built-ins are " +
                $"{string.Join(", ", Weave.BuiltIns)}; a format of your own is a `format {formatName} {{ … }}`.", tt.Span);
            return empty;
        }
        string? owner = tt.Format is null ? fr.Value.Key ?? target.OwnerKey : fr.Value.Key;
        if (FlattenFormat(formatName, fr.Value.Decl, owner, tt.Span, out string? error, out string code) is not { } format)
        {
            _diag.Error(code, $"`{shown}({tt.Loom})`: format {formatName}: {error}.", tt.Span);
            return empty;
        }

        // Every parameter came from a `$Shape` include — an identity template binds nothing else — so each can
        // be read back off the identity it was written onto.
        var prms = WovenParams(target);

        static string Bare(string name) => name[(name.LastIndexOf('.') + 1)..];
        var shapes = b.Members.OfType<ShapeInclude>().Select(si => si.Shape).Distinct(StringComparer.Ordinal).ToList();
        var marks = b.Members.OfType<MarkMember>().SelectMany(m => m.Marks).Distinct(StringComparer.Ordinal).ToList();
        var defaults = prms.Select(p => p.Default switch
        {
            LiteralExpr { Kind: not LiteralKind.Percent } lit => lit.Value,
            ListLitExpr { Items.Count: 0 } => new List<object?>(),
            _ => null,
        }).ToList();

        return new IrToText(tt.Loom, format, prms.Select(ToWeaveParam).ToList(),
            prms.Select(p => (string?)Bare(p.From!)).ToList(), defaults, shapes, marks, LoomNames(tt.Span));
    }

    /// Every loom this bundle can weave — its own, then its needed bundles' — as (the shape of its first parameter,
    /// that parameter): how each kind of record is NAMED. `toText` writes a link by the name the linked identity's own
    /// loom gives it — a plan's tab (an identity carrying $Board and $Tab) by the board's `id`, not by `$Tab.label`,
    /// which no loom names anything by.
    private List<(string Shape, string Field)> LoomNames(SourceSpan at)
    {
        var names = new List<(string, string)>();
        var looms = _builders.Values.Where(b => b.Loom is not null).Select(b => (Path: (IReadOnlyList<string>)Array.Empty<string>(), b.Name))
            .Concat(Index.Builders.Where(kv => kv.Value.Loom is not null && kv.Value.Shared && _needed.Contains(string.Join(".", kv.Key.Split('.').Take(2))))
                .Select(kv => (Path: (IReadOnlyList<string>)kv.Key.Split('.')[..^1], kv.Value.Name)));
        foreach (var (path, name) in looms)
            if (ResolveBringTarget(path, name, at) is { } target && WovenParams(target).FirstOrDefault() is { From: { } from } first)
            {
                string shape = from[(from.LastIndexOf('.') + 1)..];
                if (!names.Any(n => n.Item1 == shape)) names.Add((shape, first.Name));
            }
        return names;
    }

    /// LowerBring with the ordering context suspended, so the bring itself lowers to a plain bring rather
    /// than recursing back into LowerOrderedBring through any nested statement lowering it does.
    private IrStmt LowerBringDirect(BringStmt br)
    {
        var prev = _ordering;
        _ordering = null;
        try { return LowerBring(br); }
        finally { _ordering = prev; }
    }

    /// What a `bring` of `path.name` reaches, after variant flattening. `OwnerKey` is the index key the
    /// builder's own includes resolve against (null for one declared here, and for a flattened variant,
    /// whose includes are already qualified); `OutsideKey` is the key of the builder AS WRITTEN — vein.lock
    /// records an installed variant under its own name. `Root` is the base a variant chain ends at.
    private sealed record BringTarget(
        BuilderDecl Decl, string? OwnerKey, string? OutsideKey,
        IReadOnlyDictionary<string, Expr>? Fixed, string? Root);

    /// THE lookup `bring` does — LowerBring and the tooling scope both call it, so what `?` expands is the
    /// builder that binds. Null when nothing resolves (VS0203 at the bring).
    ///
    /// Qualified `bring *Author.Bundle.Publicator.&Builder(…)` resolves against the index; a bare one
    /// against this bundle, then the bundles it needs. A VARIANT — `builder BigCoin from Coin { value = 5 }`
    /// — is flattened into the builder it effectively is before anything else looks at it, so every rule
    /// applies to a variant exactly as to a builder written out by hand.
    private BringTarget? ResolveBringTarget(IReadOnlyList<string> path, string name, SourceSpan span)
    {
        BuilderDecl? b;
        string? ownerKey = null;
        if (path.Count > 0)
        {
            var hit = ResolveExternalBuilder(path, name);
            (ownerKey, b) = (hit?.Key, hit?.Value);
        }
        else if (!_builders.TryGetValue(name, out b))
        {
            var hit = ResolveUsed(Index.Builders, "&", name, span);    // local first, then `need`
            (ownerKey, b) = (hit?.Key, hit?.Value);
        }
        if (b is null) return null;

        string? outsideKey = ownerKey;
        if (b.Base is null) return new BringTarget(b, ownerKey, outsideKey, null, null);

        var (members, pinned, root) = FlattenVariant(b, ownerKey, span);
        // The flattened body carries the base's includes already qualified, so it lowers against THIS
        // bundle regardless of where the base came from.
        return new BringTarget(b with { Members = members, Base = null }, null, outsideKey, pinned, root);
    }

    /// The parameters a bring of `t` binds, in binding order, fixed ones included (the caller skips
    /// those). An identity template binds its `$Shape` includes, field by field — exactly the walk in
    /// LowerIdentityBring; a fragment builder binds every member but its output channel.
    private (bool Identity, FieldDecl? Output, List<(string Name, TypeRef? Type, Expr? Default, string? From)> Params)
        BringParams(BringTarget t, List<Slot>? slots = null)
    {
        if (BuildsIdentity(t.Decl, t.OwnerKey))
            return (true, null, ExpandMembers(t.Decl.Members.Where(m => m is ShapeInclude), t.OwnerKey, slots: slots));

        var output = t.Decl.Members.OfType<FieldDecl>().FirstOrDefault(f => OutputFields.Contains(f.Name));
        return (false, output, ExpandMembers(t.Decl.Members.Where(m => !ReferenceEquals(m, output)), t.OwnerKey, slots: slots));
    }

    private IrStmt LowerBring(BringStmt br)
    {
        if (br.FillRest) _diag.Error("VS0347", SavedQuestion("arguments"), br.FillAt ?? br.Span);

        // Qualified `bring *Author.Bundle.Publicator.&Builder(…)` resolves against the stdlib's builders;
        // a bare/local `bring Builder(…)` resolves against this bundle. Either way we get a BuilderDecl and
        // desugar it identically (the qualifier is dropped — like emit — since the runtime keys on the name).
        // `ownerKey` stays null for a builder declared HERE and is the index key for one that came from
        // another bundle — by qualified path or by `use`. Both are imports, and both need it, or the
        // builder's own `$Shape` includes are resolved against the wrong bundle.
        if (ResolveBringTarget(br.BuilderPath, br.Builder, br.Span) is not { } target)
        {
            string reff = br.BuilderPath.Count > 0 ? "*" + string.Join(".", br.BuilderPath) + ".&" + br.Builder : br.Builder;
            _diag.Error("VS0203", $"Unknown builder '{reff}'.", br.Span);
            return new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));
        }
        var (b, ownerKey, outsideKey, fixedArgs) = (target.Decl, target.OwnerKey, target.OutsideKey, target.Fixed);

        // An IDENTITY template: a `mark` member says this builder constructs an identity rather than
        // emitting anything, because only an identity can be marked. `bring Unit(10, 6)` then means
        // exactly what the hand-written form means — and desugars to the same IR, so it cannot drift:
        //
        //     let e = spawn()
        //     attach $Health to e { hp: 10 }
        //     attach $Shield to e { sp: 6 }
        //     mark e #Unit
        if (BuildsIdentity(b, ownerKey)) return LowerIdentityBring(br, b, ownerKey, fixedArgs, outsideKey);

        // Not an identity template. If it is also a builder whose event has nowhere to go, say so —
        // otherwise this line runs, does nothing, and reports nothing.
        if (ownerKey is null) WarnBringsNothing(br, b);

        // Past here the builder emits a FRAGMENT or an event — it constructs no identity, so there is
        // nothing for `as` to name. Silently ignoring the binding would leave a name that reads like an
        // entity and holds nothing.
        if (br.Bind is not null)
            _diag.Error("VS0221",
                $"`as {br.Bind}` needs an identity to bind, and builder '{b.Name}' builds a fragment. "
                + "Only a builder with a `mark` member constructs an identity.", br.Span);

        // Otherwise a builder either has a fragment output channel (markup/code/css/line — emits that one
        // field to @Html/@Script/@Style/@Print) OR no channel at all, in which case it constructs and emits
        // an event named after the builder carrying ALL its params (`builder Console { name, firsttext }` →
        // emit @Console { name, firsttext }).
        var output = b.Members.OfType<FieldDecl>().FirstOrDefault(f => OutputFields.Contains(f.Name));
        if (output is not null && output.Default is null)
        {
            _diag.Error("VS0205", $"Builder '{b.Name}' output field '{output.Name}' needs a value.", br.Span);
            return new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));
        }

        // Parameters = every member except the (optional) output channel field, with $Shape includes expanded.
        var slots = new List<Slot>();
        var prms = BringParams(target, slots).Params;
        // Recorded from the SAME list the loop below binds from, so the lock cannot disagree with it.
        NoteBuilderUse(outsideKey, b.Name, slots, fixedArgs, br.Span);

        // A FIXED parameter is not a slot the caller fills, here as on the identity path — a variant of a
        // fragment builder (`builder Warning from Card { note = "careful" }`) is as ordinary as a variant
        // of an identity template, and counting its fixed parameters as arguments reported VS0228 for a
        // call that was complete and then emitted the fragment with the field left empty.
        var callable = fixedArgs is null ? prms : prms.Where(p => !fixedArgs.ContainsKey(p.Name)).ToList();
        if (!br.FillRest && br.Args.Count > callable.Count)
            _diag.Error("VS0204", $"Builder '{b.Name}' takes {callable.Count} param(s), got {br.Args.Count}.", br.Span);
        CheckTooFewArgs(br, b.Name, callable);

        var stmts = new List<IrStmt>();
        int fragArg = 0;
        for (int i = 0; i < prms.Count; i++)
        {
            var (name, type, def, _) = prms[i];
            if (fixedArgs is not null && fixedArgs.TryGetValue(name, out var pinned))
            {
                stmts.Add(new IrLet(name, null, LowerExpr(pinned), false));
                continue;
            }
            IrExpr value = BindArg(fragArg < br.Args.Count ? br.Args[fragArg] : null, def, type,
                                   br.FillRest, b.Name, name);
            fragArg++;
            stmts.Add(new IrLet(name, null, value, false));
        }

        // THE SAME KEY AN `emit` WOULD USE. A bundle that declares its own `event @Html` (a page that
        // spells out its API) hears it as `you.App.Html`, and a builder that emitted the bare stdlib
        // name `Html` delivered every fragment to nobody: `mypage`, `shaped` and `handles` rendered empty
        // pages with no diagnostic. Resolving through EventKey gives the bundle's own event when it
        // declares one, and the stdlib's (bare) otherwise — exactly what `emit @Html { … }` resolves to.
        (string ev, (string, IrExpr)[] fields) = output is null
            ? (EventKey(Array.Empty<string>(), b.Name), prms.Select(p => (p.Name, (IrExpr)new IrLocalRef(p.Name))).ToArray())   // construct @<Builder> from params
            : (EventKey(Array.Empty<string>(), ChannelEvent(output.Name)),
               new[] { (output.Name switch { "code" => "code", "css" => "css", "line" => "text", _ => "markup" }, LowerExpr(output.Default!)) });
        NoteEmit(ev, br.Span);
        stmts.Add(new IrExprStmt(new IrRuntimeCall("Emit", new IrExpr[] { new IrStructInit(ev, fields) })));
        // Own: the parameters bound above are the bring's, not the caller's (`text` of an SF bringing Subheading).
        var body = new IrBlock(stmts, Own: true);

        return br.Count is null
            ? body
            : new IrLoop(IrLoopKind.Repeat, null, null, null, null, LowerExpr(br.Count), body);
    }

    private static string SigilChar(MemberSigil s) => s switch
    { MemberSigil.Event => "@", MemberSigil.Shape => "$", MemberSigil.Mark => "#", _ => "" };

    /// A typed zero placeholder used to satisfy required fields/params under `?` (for testing).
    private static IrExpr ZeroLiteral(string typeName) => typeName switch
    {
        "int" or "Entity" => new IrLiteral(0L, IrLiteralKind.Int),   // Entity is an int id
        "float" => new IrLiteral(0.0, IrLiteralKind.Float),
        "bool" => new IrLiteral(false, IrLiteralKind.Bool),
        "percent" => new IrLiteral(0.0, IrLiteralKind.Percent),
        "Mark" => new IrLiteral(Interp.RootConsole, IrLiteralKind.String),  // an identity ref: name the root
        _ => new IrLiteral("", IrLiteralKind.String)   // string, shapes, … → placeholder
    };

    // ---- shard settings in code (D28) ------------------------------------------------------------------

    /// `!Boards.hideDone`: the key of a shard of this bundle (the same reach and check as `mute`, VS0350), and the
    /// setting's type. Null when it names no setting of that shard (VS0387).
    private (string Key, string Type)? ShardSettingOf(ShardSettingExpr s)
    {
        // Inside another bundle's SF the name is that bundle's shard, whose vars this compilation cannot see.
        if (_importOwner is { } owner) return (owner + "." + s.Shard, "infer");
        if (LocalShardKey(s.Shard, s.Span, "VS0350", "`!…` before a setting takes", $"!{s.Shard}.{s.Name}") is not { } key) return null;
        var vars = _shardVars.GetValueOrDefault(s.Shard);
        if (vars is not null && vars.TryGetValue(s.Name, out var v) && v.Tune) return (key, SettingType(v));
        var settings = vars?.Where(x => x.Value.Tune).Select(x => x.Key).ToList() ?? new List<string>();
        string listed = settings.Count == 0
            ? $" {s.Shard} has no settings — mark a var with `tune(\"…\")` to make it one."
            : $" Its settings are {string.Join(", ", settings)}.";
        _diag.Error("VS0387", vars is not null && vars.ContainsKey(s.Name)
            ? $"`{s.Name}` is {s.Shard}'s own state, not a setting: only a `tune(\"…\")` var can be reached by `!{s.Shard}.{s.Name}`.{listed}"
            : $"{s.Shard} has no setting '{s.Name}'.{listed}", s.Span);
        return null;
    }

    /// A setting's type name — declared, else its literal's — as both runtimes name it; a percent is a float.
    private static string SettingType(VarDecl v) => SettingKind(v) is { } kind ? KindName(kind) : v.Type?.Name ?? "infer";

    private static string KindName(LiteralKind? kind) => kind switch
    {
        LiteralKind.Int => "int",
        LiteralKind.Float or LiteralKind.Percent => "float",
        LiteralKind.String => "string",
        LiteralKind.Bool => "bool",
        _ => "infer",
    };

    /// What a value written to a setting is, when that is plain from the source; null when it is not.
    private string? PlainType(Expr e) => e switch
    {
        LiteralExpr l => KindName(l.Kind),
        UnaryExpr { Op: UnOp.Neg, Operand: LiteralExpr l } => KindName(l.Kind),
        UnaryExpr { Op: UnOp.Not } => "bool",
        BinaryExpr { Op: BinOp.And or BinOp.Or or BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge } => "bool",
        ShardSettingExpr s when _shardVars.GetValueOrDefault(s.Shard)?.GetValueOrDefault(s.Name) is { Tune: true } v => SettingType(v),
        _ => null,
    };

    private IrStmt LowerSetShardSetting(ShardSettingExpr s, AssignStmt a)
    {
        var value = LowerExpr(a.Value);
        if (ShardSettingOf(s) is not { } setting) return new IrExprStmt(new IrLiteral(null, IrLiteralKind.Int));
        if (PlainType(a.Value) is { } given && setting.Type != "infer" && given != setting.Type
            && !(given == "int" && setting.Type == "float"))
            _diag.Error("VS0388", $"!{s.Shard}.{s.Name} is a {setting.Type} setting; this value is a {given}.", a.Value.Span);
        IrExpr Read() => new IrRuntimeCall("ShardSetting", new IrExpr[] { Str(setting.Key), Str(s.Name), Str(setting.Type) });
        IrBinOp? compound = a.Op switch
        {
            AssignOp.PlusEq => IrBinOp.Add,
            AssignOp.MinusEq => IrBinOp.Sub,
            AssignOp.StarEq => IrBinOp.Mul,
            AssignOp.SlashEq => IrBinOp.Div,
            _ => null
        };
        if (compound is { } op) value = new IrBinary(op, Read(), value);
        return new IrExprStmt(new IrRuntimeCall("SetShardSetting", new[] { Str(setting.Key), Str(s.Name), value, Str(setting.Type) }));

        static IrExpr Str(string text) => new IrLiteral(text, IrLiteralKind.String);
    }

    private IrStmt LowerAssign(AssignStmt a)
    {
        if (a.Target is ShardSettingExpr setting) return LowerSetShardSetting(setting, a);
        CheckLetAssign(a);
        var target = LowerExpr(a.Target);
        NoteFieldWrite(target);
        var value = LowerExpr(a.Value);
        IrBinOp? compound = a.Op switch
        {
            AssignOp.PlusEq => IrBinOp.Add,
            AssignOp.MinusEq => IrBinOp.Sub,
            AssignOp.StarEq => IrBinOp.Mul,
            AssignOp.SlashEq => IrBinOp.Div,
            _ => null
        };
        return compound is null
            ? new IrAssign(target, value)
            : new IrAssign(target, new IrBinary(compound.Value, target, value));
    }

    private (string, IrExpr) LowerFieldInit(FieldInit f) => (f.Name, LowerExpr(f.Value));

    /// VS0347's sentence. `?` is the Workbench's "show me the signature" key — typed, it expands into the
    /// fields and is gone. Saved in a file it used to be a quiet "fill the rest with zeros", which hid exactly
    /// the fields `?` exists to show; now it is an error whose Quick Fix does what the key would have done.
    internal static string SavedQuestion(string what) =>
        $"`?` is the Workbench's signature shortcut, not VeinScript — it fills nothing in a saved file. " +
        $"Write the remaining {what} (`base` keeps a declared default), or apply the Quick Fix, which writes them.";

    /// Named fields — an `emit`/`start` payload or an `attach` body — where a value may be `base`: the
    /// default the FIELD is declared with, which is what `base` means for a `bring` argument too. Resolved
    /// here, at compile time, so the interpreter and the C# backend both see an ordinary expression.
    ///
    /// `declared` is asked only when some value is `base`, and quietly: the code that lowers the statement
    /// has already resolved the same declaration with its warnings.
    private List<(string, IrExpr)> LowerNamedFields(
        IEnumerable<FieldInit> fields, Func<IReadOnlyList<(string Name, TypeRef? Type, Expr? Default, string? From)>?> declared,
        string owner)
    {
        IReadOnlyList<(string Name, TypeRef? Type, Expr? Default, string? From)>? decl = null;
        var list = new List<(string, IrExpr)>();
        foreach (var f in fields)
        {
            if (f.Value is not DefaultArgExpr d) { list.Add(LowerFieldInit(f)); continue; }

            decl ??= declared() ?? Array.Empty<(string, TypeRef?, Expr?, string?)>();
            var field = decl.FirstOrDefault(p => p.Name == f.Name);
            if (field.Default is { } value) { list.Add((f.Name, LowerExpr(value))); continue; }

            // Not silently a zero — `base` claims there is a default to take (the same as VS0231 at a bring).
            if (field.Name is not null)
                _diag.Warning("VS0231",
                    $"{owner} field '{f.Name}' has no default, so `base` fills it with a typed zero. " +
                    "Give the field a default in its declaration, or write a value.", d.Span);
            list.Add((f.Name, ZeroLiteral(field.Type?.Name ?? "string")));
        }
        return list;
    }

    private IReadOnlyList<(string Name, TypeRef? Type, Expr? Default, string? From)>? EventFields(
        IReadOnlyList<string> path, string name) =>
        ResolveEventOwned(path, name, report: false) is { Decl: { } decl } owned
            ? ExpandMembers(decl.Members, owned.Key, report: false)
            : null;

    private IReadOnlyList<(string Name, TypeRef? Type, Expr? Default, string? From)>? ShapeFieldList(string shape) =>
        IncludeFields(new ShapeInclude(shape, null, null, default), null, report: false).Fields?
            .Select(f => (f.Name, f.Type, f.Default, (string?)null)).ToList();

    // ---- expressions ----------------------------------------------------

    private IrExpr LowerExpr(Expr e)
    {
        switch (e)
        {
            case LiteralExpr l:
                if (l.Kind == LiteralKind.Percent)
                {
                    double frac = l.Value is double d ? d / 100.0 : 0;
                    return new IrLiteral(frac, IrLiteralKind.Percent);
                }
                return new IrLiteral(l.Value, MapLit(l.Kind));
            // The name bound by the enclosing `target … as <bind>` IS the identity, not an ordinary local —
            // that is what makes `self.Health.hp -= 1` a fold contribution rather than a plain assignment.
            case NameExpr n when IsTargetBind(n.Name): return new IrSelfRef(n.Name);
            case NameExpr n: return new IrLocalRef(n.Name);
            case EntityExpr: return new IrEntityRef();
            case LoopIndexExpr: return new IrLoopIndexRef();
            case ShardSettingExpr ss:
                return ShardSettingOf(ss) is { } setting
                    ? new IrRuntimeCall("ShardSetting", new IrExpr[] {
                        new IrLiteral(setting.Key, IrLiteralKind.String), new IrLiteral(ss.Name, IrLiteralKind.String),
                        new IrLiteral(setting.Type, IrLiteralKind.String) })
                    : new IrLiteral(null, IrLiteralKind.Int);
            // `*` qualified cross-bundle ref. Not linked/resolved at runtime yet (surface + tooling
            // pass): lower to a scope ref carrying the dotted path + sigil'd member so the IR is
            // representable; project tooling does the real resolution/collision checks.
            // A shared mark is still one runtime name (D32 stage 2 is not built), so the value is the bare
            // name; the path was checked once, at its QualifiedMarkUse.
            case StarRefExpr { Sigil: MemberSigil.Mark } mark: UseMark(mark.Member, mark.Span); return new IrTypeNameExpr(mark.Member);
            case StarRefExpr star: return new IrScopeRef(string.Join(".", star.Path), SigilChar(star.Sigil) + star.Member);
            case ShapeRefExpr sr: return new IrTypeNameExpr(sr.Name);
            case EventRefExpr er: return new IrTypeNameExpr(er.Name);
            case MarkRefExpr mr: UseMark(mr.Name, mr.Span); return new IrTypeNameExpr(mr.Name);
            // AN ENUM CASE IS ITS OWN NAME. `State.Kickoff` used to lower as a field access on a name
            // that resolves to nothing, so it evaluated to EMPTY — which made every case equal to every
            // other (`state == State.Kickoff` and `state == State.Over` both true), printed as nothing,
            // and matched no `when` arm. A state machine could not be written with the feature that
            // exists for writing one, and the workaround was to store the string and match bare names.
            //
            // The name is exactly what the rest of the language already agrees a case IS: `ExecMatch`
            // compares an arm to `Str(subject)`, so a case that evaluates to its own name is equal to
            // itself, unequal to its siblings, printable, and what `when Kickoff` matches — all four of
            // the things the request asked for, from one change.
            //
            // A TARGET BINDING WINS, checked first: `m.Match.state` has `m` as its receiver, and an enum
            // must never capture a name the query already bound.
            case MemberExpr { Receiver: NameExpr en } mex
                when !IsTargetBind(en.Name) && _enums.TryGetValue(en.Name, out var cases):
            {
                if (!cases.Contains(mex.Name, StringComparer.Ordinal))
                {
                    _diag.Error("VS0242",
                        $"'{en.Name}' has no case '{mex.Name}'. It declares {string.Join(", ", cases)}.",
                        mex.Span);
                    return new IrLiteral("", IrLiteralKind.String);
                }
                return new IrLiteral(mex.Name, IrLiteralKind.String);
            }

            case MemberExpr me:
                CheckHearRead(me);
                CheckCollectionRead(me);
                return NoteField(new IrFieldAccess(LowerExpr(me.Receiver), me.Name), me.Span);

            // `s.Guild.~members has p` (D24).
            case HasExpr has:
                if (has.Collection is MemberExpr cm && CollectionField(cm) is { Collection: { } hc })
                    CheckElement(has.Value, hc.Kind == "map" ? hc.Key! : hc.Element, $"{((MemberExpr)cm.Receiver).Name}.~{cm.Name}");
                return new IrRuntimeCall("CollHas", new[] { LowerExpr(has.Collection), LowerExpr(has.Value) });
            case IndexExpr ix: return new IrIndex(LowerExpr(ix.Receiver), LowerExpr(ix.Index));
            case ToTextExpr tt: return LowerToText(tt);
            // `*Author.Bundle.Publicator.name(…)` — a cross-bundle call. The callee resolves to a shared
            // `fn`/`SF`, which is IMPORTED into this module under a mangled name so the runtime can find
            // it, exactly as a qualified `bring` pulls in a builder. Without this the call would lower to
            // an IrScopeRef, which the interpreter cannot evaluate, and silently do nothing.
            case CallExpr { Callee: StarRefExpr star } c when star.Sigil == MemberSigil.None:
            {
                string? imported = ImportExternalFunction(star.Path, star.Member, c.Span);
                if (ResolveExternalFunc(star.Path, star.Member) is { } xf)
                {
                    CheckCallArity(xf.Decl, star.Member, c.Args, c.Span);
                    CheckCallMarker(c, star.Member, xf.Decl);
                    NoteFunction(xf.Key, xf.Decl, c.Span);
                }
                var args = c.Args.Select(LowerExpr).ToList();
                return imported is null
                    ? new IrCall(new IrScopeRef(string.Join(".", star.Path), star.Member), args)
                    : new IrCall(new IrLocalRef(imported), args);
            }
            // INSIDE A BODY IMPORTED FROM ANOTHER BUNDLE, a bare call means what it means THERE: the owner's own
            // function, or one the owner needs (OwnerCall) — before anything this bundle declares or needs. A
            // built-in still wins, as everywhere (`do` reaches past it).
            case CallExpr { Callee: NameExpr on } c when _importOwner is { } io
                                                     && (!Interp.PrebuiltNames.Contains(on.Name) || c.ViaDo)
                                                     && OwnerCall(io, on.Name) is { } oc:
            {
                CheckCallArity(oc.Decl, on.Name, c.Args, c.Span);
                CheckCallMarker(c, on.Name, oc.Decl);
                string imported = ImportFunction(oc.Key, oc.Decl);
                return new IrCall(new IrLocalRef(imported), c.Args.Select(LowerExpr).ToList());
            }
            // A BARE call that is not local: if a `use`d bundle exports it, import it exactly as the
            // qualified form above does — same mangling, same recursion — so `use Console` makes
            // `print("hi")` mean `*Vein.Console.Io.print("hi")`. Anything still unresolved falls through
            // unchanged, so a call to a genuinely local name (or a prebuilt like `spawn`) is untouched.
            case CallExpr { Callee: NameExpr n } c when !_localFuncs.Contains(n.Name)
                                                    && ResolveUsed(Index.Functions, "", n.Name, c.Span) is { } found:
            {
                // A BUILT-IN already resolves, and `use` only ever WIDENS what a bare name may mean — it
                // must never change one that already meant something. So the built-in wins here and the
                // used bundle's member stays reachable by its qualified path.
                //
                // The silence was the bug. `use Console` bound bare `spawn` to *Vein.Console.Io.spawn —
                // a two-parameter console launcher — so `let e = spawn()` built no entity, reported
                // nothing, and every `target` in the program then matched an empty world. The symptom
                // appeared nowhere near the cause, which is why this warns rather than quietly winning.
                // A `do` call is not asking for the built-in — built-ins are called bare — so `do spawn(…)`
                // reaches the used bundle's SF `spawn` and the shadowing below does not apply. The `do` is
                // the disambiguation VS0217 used to have to send you to a qualified path for.
                if (Interp.PrebuiltNames.Contains(n.Name) && !c.ViaDo)
                {
                    // WARNED ONLY WHEN THE CALL LOOKS LIKE IT MEANT THE OTHER ONE. The built-in wins and
                    // that is the documented rule (local → built-in → `need`), so a call whose arity
                    // matches the built-in got exactly what its author asked for — and saying so at every
                    // call site meant a game with fifty `spawn()`s and one debug `@Print` could not be
                    // warning-free. Noise at that volume trains people to stop reading diagnostics,
                    // which costs more than this warning was ever worth.
                    //
                    // The signal that survives is an ARITY MISMATCH. Built-in `spawn()` takes none;
                    // `*Vein.Console.Io.spawn` takes two. So `spawn(#Screen2, "hi")` is someone reaching
                    // for the console launcher and silently getting the entity one — which is the bug
                    // this diagnostic was written for, and it is still reported.
                    bool fitsBuiltIn = !PrebuiltArity.TryGetValue(n.Name, out var ar)
                                       || (c.Args.Count >= ar.Min && c.Args.Count <= ar.Max);
                    if (!fitsBuiltIn)
                        _diag.Warning("VS0217",
                            $"'{n.Name}' is built in, so `need` cannot rebind it — this call passes " +
                            $"{c.Args.Count} argument(s), which the built-in does not take, and " +
                            $"'*{found.Key}' is shadowed here. Call it by its qualified path to reach it.",
                            c.Span);
                    return new IrCall(LowerExpr(c.Callee), c.Args.Select(LowerExpr).ToList());
                }

                // The same two checks the qualified and the local paths make. This path skipped them, so
                // `do print("a", "b", "c")` through `need "Vein.Console"` was silent while the identical
                // call spelled `*Vein.Console.Io.print(…)` was VS0229 — the spelling decided the safety.
                CheckCallArity(found.Value, n.Name, c.Args, c.Span);
                CheckCallMarker(c, n.Name, found.Value);
                NoteFunction(found.Key, found.Value, c.Span);
                var path = found.Key.Split('.')[..^1];
                string? imported = ImportExternalFunction(path, n.Name, c.Span);
                var args = c.Args.Select(LowerExpr).ToList();
                return imported is null ? new IrCall(LowerExpr(c.Callee), args)
                                        : new IrCall(new IrLocalRef(imported), args);
            }
            case CallExpr { Callee: NameExpr ln } c when _funcDecls.TryGetValue(ln.Name, out var ldecl):
                CheckCallArity(ldecl, ln.Name, c.Args, c.Span);
                CheckCallMarker(c, ln.Name, ldecl);
                return new IrCall(_shardFuncNames.TryGetValue(ln.Name, out var mine) ? new IrLocalRef(mine) : LowerExpr(c.Callee),
                                  c.Args.Select(LowerExpr).ToList());

            // THE LAST CALL CASE, so everything the branches above recognise has already gone. What is
            // left is a built-in, or a bare name that resolves to nothing at all.
            case CallExpr c:
                if (c.Callee is NameExpr bare)
                {
                    CheckBareCall(bare, c.Args, c.Span);
                    if (c.ViaDo && Interp.PrebuiltNames.Contains(bare.Name))
                        _diag.Error("VS0342",
                            $"'{bare.Name}' is built in, and built-ins are called bare: `{bare.Name}(…)` without `do`. " +
                            "`do` is only for an SF that your code or a bundle declares.", bare.Span);
                }
                return new IrCall(LowerExpr(c.Callee), c.Args.Select(LowerExpr).ToList());
            case BinaryExpr b: return new IrBinary(MapBin(b.Op), LowerExpr(b.Left), LowerExpr(b.Right));
            case UnaryExpr u: return new IrUnary(u.Op == UnOp.Neg ? IrUnOp.Neg : IrUnOp.Not, LowerExpr(u.Operand));
            // `x carries #M` (D20), or a list, `x carries $S #M not #N`: the subject once, then a pair per
            // entry — the name, and whether it is a shape, since a shape and a mark may share a name (RULES 14e).
            // An excluded mark's name is wrapped in `not`. Read back with CarriesTerms.
            // `secret opens #AcmeKey` (D37): the runtime compares it with vein.keys' line for the mark, so no secret is
            // ever in the IR, the generated C#, vein.lock or a log — only the mark's name is.
            case OpensExpr oe:
            {
                UseMark(oe.Mark, oe.Span);
                string? issuer = KeyedIssuer(oe.Mark);
                if (issuer is null || issuer != _ownerKey)
                    _diag.Error("VS0428", issuer is null
                        ? $"#{oe.Mark} is not keyed, so no secret opens it. A key mark is declared `keyed(\"…\") mark #{oe.Mark}` in a " +
                          "publicator, and its secret is a line of vein.keys."
                        : $"#{oe.Mark} is keyed by {issuer}, and only that bundle asks whether a secret opens it — so no other code " +
                          "can try secrets against it. Send the secret to it (an event it hears) and let it give the mark.", oe.Span);
                return new IrRuntimeCall("Opens", new IrExpr[] { new IrLiteral(oe.Mark, IrLiteralKind.String), LowerExpr(oe.Secret) });
            }
            case CarriesExpr ce:
            {
                var args = new List<IrExpr> { LowerExpr(ce.Subject) };
                foreach (var t in ce.Terms)
                {
                    if (!t.IsShape) UseMark(t.Name, t.Span);
                    IrExpr name = new IrTypeNameExpr(t.Name);
                    args.Add(t.Excluded ? new IrUnary(IrUnOp.Not, name) : name);
                    args.Add(new IrLiteral(t.IsShape, IrLiteralKind.Bool));
                }
                return new IrRuntimeCall("Carries", args);
            }
            case StructLitExpr sl: return new IrStructInit(sl.TypeName, sl.Fields.Select(LowerFieldInit).ToList());
            case ListLitExpr ll: return new IrList(ll.Items.Select(LowerExpr).ToList());
            // Only reachable if `base` escaped a bring argument list — the one place the parser admits
            // it. Worth its own message rather than "cannot lower DefaultArgExpr", because the fix is
            // about where it was written, not about what it is.
            case DefaultArgExpr:
                _diag.Error("VS0232",
                    "`base` means \"the declared default\", so it only has a meaning as a `bring` argument or " +
                    "as a field value in `emit`, `start` or `attach`. There is nothing here for it to take a " +
                    "default from.", e.Span);
                return new IrLiteral(null, IrLiteralKind.Int);

            default:
                _diag.Error("VS0202", $"Cannot lower expression {e.GetType().Name}.", e.Span);
                return new IrLiteral(null, IrLiteralKind.Int);
        }
    }

    private static IrLiteralKind MapLit(LiteralKind k) => k switch
    {
        LiteralKind.Int => IrLiteralKind.Int,
        LiteralKind.Float => IrLiteralKind.Float,
        LiteralKind.String => IrLiteralKind.String,
        LiteralKind.Bool => IrLiteralKind.Bool,
        _ => IrLiteralKind.Percent
    };

    private static IrBinOp MapBin(BinOp op) => op switch
    {
        BinOp.Or => IrBinOp.Or, BinOp.And => IrBinOp.And,
        BinOp.Eq => IrBinOp.Eq, BinOp.Ne => IrBinOp.Ne,
        BinOp.Lt => IrBinOp.Lt, BinOp.Gt => IrBinOp.Gt,
        BinOp.Le => IrBinOp.Le, BinOp.Ge => IrBinOp.Ge,
        BinOp.Add => IrBinOp.Add, BinOp.Sub => IrBinOp.Sub,
        BinOp.Mul => IrBinOp.Mul, BinOp.Div => IrBinOp.Div,
        _ => IrBinOp.Mod
    };
}
