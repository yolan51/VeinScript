using Vein.Compiler.Lexing;
using Vein.Compiler.Parsing;
using Vein.Compiler.Project;

namespace Vein.Compiler.Tooling;

// The kind comes from Project.SymbolKind rather than a second enum of the same names. It already
// enumerates every IOP primitive, and a parallel vocabulary for one concept is the drift this codebase
// keeps deleting — the same reason the terminal runs the real CLI instead of reimplementing it.

/// What a site DOES with the symbol. Emit and Hear are separated from a plain reference because for an
/// event they are the two halves of the wiring — "who sends this, who listens" is the question, and a
/// list that only said "used here" would answer neither half.
public enum SiteRole { Declaration, Emit, Hear, Reference }

/// One declaration or one use.
public sealed record SymbolSite(string Name, SymbolKind Kind, SourceSpan Span, SiteRole Role, string Owner)
{
    public bool IsDefinition => Role == SiteRole.Declaration;

    /// A short annotation for display: the `$S #M` a shard-like declaration carries, or the `audience`
    /// of a `hear` site. Empty when there is nothing to add.
    public string Detail { get; init; } = "";

    /// The marks a shard-like declaration carries — what `mute #M` groups by (D20). Empty otherwise.
    public IReadOnlyList<string> Marks { get; init; } = Array.Empty<string>();
}

// WHY: `SymbolIndex` gives completion a list of NAMES, with no positions, so nothing could answer "where
// is this declared". Go-to-definition and find-references both need the same thing — a list of sites —
// so this collects definitions and uses in one walk.
//
// The sigil carries the kind at every site (`$Row`, `#Row`, `@Row`), which is the property that makes
// this work without a type checker: a bare identifier is ambiguous, a sigilled one never is. That is
// also why a shape and a mark may share a name — RULES.md 14e — and why looking up by name alone would
// land on the wrong one.
//
// Local scope is deliberately out. `let` bindings, `target … as row`, `hear … as m` are resolved by the
// interpreter and by Resolve; jumping to them is D-track work of a different shape, and pretending to
// handle them here would give confidently wrong answers inside a shard body.
public sealed class DefinitionIndex
{
    public required IReadOnlyList<SymbolSite> Sites { get; init; }

    public IEnumerable<SymbolSite> Definitions => Sites.Where(s => s.IsDefinition);
    public IEnumerable<SymbolSite> References => Sites.Where(s => !s.IsDefinition);

    public static DefinitionIndex Empty => new() { Sites = Array.Empty<SymbolSite>() };

    /// The declaration of `name`, or null when it is declared elsewhere (the stdlib, another bundle) or
    /// not at all. Null rather than a guess: jumping to the wrong declaration is worse than not jumping.
    public SymbolSite? Define(string name, SymbolKind kind) =>
        Definitions.FirstOrDefault(d => d.Kind == kind && string.Equals(d.Name, name, StringComparison.Ordinal));

    /// Every site naming this symbol, definition included, in source order.
    public IReadOnlyList<SymbolSite> All(string name, SymbolKind kind) =>
        Sites.Where(s => s.Kind == kind && string.Equals(s.Name, name, StringComparison.Ordinal))
             .OrderBy(s => s.Span.Line).ThenBy(s => s.Span.Col).ToList();

    /// Each mark some shard-like declaration carries, with those declarations — the groups `mute #M`
    /// acts on (D20). Ordered by mark, then by source line. Marks given only at runtime (`mark !S #M`)
    /// are not here: a declaration is what the Outline can point at.
    public IReadOnlyList<(string Mark, IReadOnlyList<SymbolSite> Shards)> ShardsByMark() =>
        Definitions.Where(d => d.Marks.Count > 0)
            .SelectMany(d => d.Marks.Select(m => (Mark: m, Site: d)))
            .GroupBy(x => x.Mark, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, (IReadOnlyList<SymbolSite>)g.Select(x => x.Site).OrderBy(s => s.Span.Line).ToList()))
            .ToList();

    /// The symbol whose span covers `line`/`col`, if any — what the caret is sitting on.
    public SymbolSite? At(int line, int col) =>
        Sites.FirstOrDefault(s => s.Span.Line == line && col >= s.Span.Col && col <= s.Span.Col + s.Span.Length);

    public static DefinitionIndex Analyze(CompilationUnit unit)
    {
        var sites = new List<SymbolSite>();
        foreach (var bundle in unit.Bundles) Collect(bundle.Members, bundle.Name, sites);

        // A call is collected as Fn because `name(` does not say which it is; the declaration does. Re-filed
        // here so Find References on an SF finds its calls.
        var sfs = sites.Where(s => s.IsDefinition && s.Kind == SymbolKind.SF).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var fns = sites.Where(s => s.IsDefinition && s.Kind == SymbolKind.Fn).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        for (int i = 0; i < sites.Count; i++)
            if (!sites[i].IsDefinition && sites[i].Kind == SymbolKind.Fn && sfs.Contains(sites[i].Name) && !fns.Contains(sites[i].Name))
                sites[i] = sites[i] with { Kind = SymbolKind.SF };

        // The same for `mute X`: it is collected as Shard, but X may be a ShardView or a bridge.
        var shardLike = sites.Where(s => s.IsDefinition && s.Kind is SymbolKind.Shard or SymbolKind.ShardView or SymbolKind.Bridge)
                             .GroupBy(s => s.Name, StringComparer.Ordinal)
                             .ToDictionary(g => g.Key, g => g.Select(s => s.Kind).ToList(), StringComparer.Ordinal);
        for (int i = 0; i < sites.Count; i++)
            if (!sites[i].IsDefinition && sites[i].Kind == SymbolKind.Shard
                && shardLike.TryGetValue(sites[i].Name, out var kinds) && kinds is [var only] && only != SymbolKind.Shard)
                sites[i] = sites[i] with { Kind = only };

        return new DefinitionIndex { Sites = sites };
    }

    private static void Collect(IEnumerable<Decl> members, string owner, List<SymbolSite> sites)
    {
        foreach (var m in members)
            switch (m)
            {
                case ShapeDecl d: Def(d.Name, SymbolKind.Shape, d.Span); break;
                case MarkDecl d: Def(d.Name, SymbolKind.Mark, d.Span); break;
                case EventDecl d: Def(d.Name, SymbolKind.Event, d.Span); break;
                case BuilderDecl d:
                    Def(d.Name, SymbolKind.Builder, d.Span);
                    // `loom<MeshList> Server` names a format — a use, so find-references on a format finds its looms.
                    if (d.Loom is not null) sites.Add(new SymbolSite(d.Loom, SymbolKind.Format, d.Span, SiteRole.Reference, owner));
                    break;
                case FormatDecl d:
                    Def(d.Name, SymbolKind.Format, d.Span);
                    if (d.Base is not null) sites.Add(new SymbolSite(d.Base, SymbolKind.Format, d.Span, SiteRole.Reference, owner));
                    break;

                case PublicatorDecl d:
                    Def(d.Name, SymbolKind.Publicator, d.Span);
                    // A publicator's members belong to it, not to the bundle — the owner is what
                    // find-references prints, and "declared in Http" is the useful answer.
                    Collect(d.Members, d.Name, sites);
                    break;

                case ShardDecl d: Carrier(d.Name, SymbolKind.Shard, d.Span, d.CarriedShapes, d.CarriedMarks); Uses(d.Members, d.Name, sites); break;
                case ViewDecl d: Carrier(d.Name, SymbolKind.ShardView, d.Span, d.CarriedShapes, d.CarriedMarks); Uses(d.Members, d.Name, sites); break;
                case BridgeDecl d: Carrier(d.Name, SymbolKind.Bridge, d.Span, d.CarriedShapes, d.CarriedMarks); Uses(d.Members, d.Name, sites); break;
                // `IsPure` is the parser's `isSf` — true for SF. This read it the other way round, which filed
                // every SF under "Functions" in the Outline and every `fn` under "Shard functions".
                case FuncDecl d: Def(d.Name, d.IsPure ? SymbolKind.SF : SymbolKind.Fn, d.Span); Uses(new Node[] { d }, owner, sites); break;
            }

        void Def(string name, SymbolKind kind, SourceSpan span) =>
            sites.Add(new SymbolSite(name, kind, span, SiteRole.Declaration, owner));

        // A shard-like declaration, with what it carries — the Outline shows it and groups by the marks.
        void Carrier(string name, SymbolKind kind, SourceSpan span, IReadOnlyList<string> shapes, IReadOnlyList<string> marks) =>
            sites.Add(new SymbolSite(name, kind, span, SiteRole.Declaration, owner)
            {
                Detail = string.Join(" ", shapes.Select(s => "$" + s).Concat(marks.Select(m => "#" + m))),
                Marks = marks,
            });
    }

    /// Uses inside a body: the sigilled references that a jump should be able to start from.
    private static void Uses(IReadOnlyList<Node> members, string owner, List<SymbolSite> sites)
    {
        void Use(string name, SymbolKind kind, SourceSpan span, SiteRole role = SiteRole.Reference) =>
            sites.Add(new SymbolSite(name, kind, span, role, owner));

        void Ex(Expr? e)
        {
            switch (e)
            {
                case null: return;

                // The sigilled references. These are the sites a jump starts from, and the sigil is
                // what makes each one unambiguous without a type check.
                case MarkRefExpr m: Use(m.Name, SymbolKind.Mark, m.Span); break;
                case ShapeRefExpr sh: Use(sh.Name, SymbolKind.Shape, sh.Span); break;
                case EventRefExpr ev: Use(ev.Name, SymbolKind.Event, ev.Span); break;

                case BinaryExpr b: Ex(b.Left); Ex(b.Right); break;
                case UnaryExpr u: Ex(u.Operand); break;
                case CarriesExpr c: Ex(c.Subject); foreach (var t in c.Terms) Use(t.Name, t.IsShape ? SymbolKind.Shape : SymbolKind.Mark, t.Span); break;
                case OpensExpr o: Ex(o.Secret); Use(o.Mark, SymbolKind.Mark, o.Span); break;
                case MemberExpr me: Ex(me.Receiver); break;
                case HasExpr h: Ex(h.Collection); Ex(h.Value); break;
                case ToTextExpr tt: if (tt.Loom is not null) Use(tt.Loom, SymbolKind.Builder, tt.Span); break;
                case CallExpr c:
                    if (c.Callee is NameExpr fn) Use(fn.Name, SymbolKind.Fn, fn.Span);
                    foreach (var a in c.Args) Ex(a);
                    break;
            }
        }

        void Stm(Stmt s)
        {
            switch (s)
            {
                case Block b: foreach (var i in b.Statements) Stm(i); break;
                case IfStmt f: Ex(f.Cond); Stm(f.Then); if (f.Else is Stmt es) Stm(es); break;
                case WhileStmt w: Ex(w.Cond); Stm(w.Body); break;
                case RepeatStmt r: Stm(r.Body); break;
                case ChanceStmt c: Stm(c.Body); break;

                case MatchStmt m:
                    Ex(m.Subject);
                    foreach (var a in m.Arms) { if (a.IsMark) Use(a.CaseName, SymbolKind.Mark, a.Span); Stm(a.Body); }
                    if (m.Else is not null) Stm(m.Else);
                    break;

                // `target $Worker as w` — the shape arrives as the source EXPRESSION (a ShapeRefExpr),
                // so Ex picks it up; `target doc.rows as row` has no shape at all, which is why this
                // cannot just read a name off the statement.
                case TargetStmt t: Ex(t.Source); Stm(t.Body); break;

                // A lowered query names its components and tags directly. They are the same identities
                // as `$Shape` and `#Mark`, reached by a different syntax.
                case QueryStmt q:
                    foreach (string c in q.Components) Use(c, SymbolKind.Shape, q.Span);
                    foreach (string g in q.Tags.Concat(q.Excluded)) Use(g, SymbolKind.Mark, q.Span);
                    if (q.On is not null) Ex(q.On);
                    Stm(q.Body);
                    break;
                case AttachStmt a: Use(a.Shape, SymbolKind.Shape, a.Span); break;
                case EmitStmt em: Use(em.Event, SymbolKind.Event, em.Span, SiteRole.Emit); foreach (var f in em.Fields) Ex(f.Value); break;
                case BringStmt br: Use(br.Builder, SymbolKind.Builder, br.Span); foreach (var a in br.Args) Ex(a); break;
                // `weave Server from …` brings Server once per record — a use of it, like a bring.
                case WeaveStmt ws: Use(ws.Loom, SymbolKind.Builder, ws.Span); foreach (var a in ws.Args) Ex(a); break;
                case CollectionStmt cs: foreach (var v in cs.Values) Ex(v); Ex(cs.Target); break;
                // `mute Physics` names a shard — at the NAME, so F12 on it lands and Shift+F12 lists it.
                case MuteStmt { ByMark: true } mu: Use(mu.Shard, SymbolKind.Mark, mu.NameSpan); break;
                case MuteStmt mu: Use(mu.Shard, SymbolKind.Shard, mu.NameSpan); break;
                // `mark !Spammer #Banned` names a shard AND a mark (D20).
                case MarkShardStmt ms: Use(ms.Shard, SymbolKind.Shard, ms.NameSpan); Use(ms.Mark, SymbolKind.Mark, ms.Span); break;
                case ExprStmt x: Ex(x.Expr); break;
            }
        }

        foreach (var n in members)
            switch (n)
            {
                case HearBlock hb:
                    // The barrier rides on the hear site, so the Events tab can say who each listener admits.
                    sites.Add(new SymbolSite(hb.Event, SymbolKind.Event, hb.Span, SiteRole.Hear, owner)
                        { Detail = AstPrinter.AudienceText(hb) is { Length: > 0 } aud ? "audience " + aud : "" });
                    // A bare `audience !Ledger` names this bundle's shard (D19); a qualified one is another
                    // bundle's, which this index never declares, so it is left for the linker.
                    foreach (var a in hb.AudienceShards.Where(a => a.Path.Count == 0)) Use(a.Name, SymbolKind.Shard, a.Span);
                    Stm(hb.Body);
                    break;
                case ScheduleBlock sc: Stm(sc.Body); break;
                case FuncDecl f: Stm(f.Body); break;
                case Stmt st: Stm(st); break;
            }
    }
}
