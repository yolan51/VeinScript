using Vein.Compiler.Lexing;

namespace Vein.Compiler.Parsing;

// The AST mirrors docs/LANGUAGE.md §7 (EBNF). IOP nodes (shape/shard/event/mark/target/…) are
// first-class here; desugaring to plainer core is a later pass (M3), not the parser's job.
// Every node carries a SourceSpan for diagnostics.

public abstract record Node(SourceSpan Span);

// ---- top level ----------------------------------------------------------

public sealed record CompilationUnit(IReadOnlyList<BundleDecl> Bundles, SourceSpan Span) : Node(Span)
{
    /// `app N { load … }` manifests declared at the top level of this unit.
    public IReadOnlyList<AppDecl> Apps { get; init; } = Array.Empty<AppDecl>();
}

// ---- declarations -------------------------------------------------------

public abstract record Decl(SourceSpan Span) : Node(Span)
{
    /// Doc text from a preceding `shared("…")`; null if none.
    public string? Doc { get; init; }
    /// True when the decl sits inside a `publicator` block — visible to the shards of THIS bundle.
    public bool Exported { get; init; }
    /// True when marked `shared("…")` — visible across ALL bundles (the cross-bundle public API; only
    /// these are listed by `veinc symbols` and reachable via a `*Author.Bundle.@…` qualified reference).
    public bool Shared { get; init; }
    /// True when marked `keyed("…")` (D37): a shared mark every bundle may READ, but that only its own bundle gives,
    /// and only to whoever shows the secret vein.keys binds to it (`x opens #M`).
    public bool Keyed { get; init; }
    /// True for a shard `var`/`let` under `tune("…")` (D21): a SETTING. Its doc is in `Doc`, its starting
    /// value is a literal, and a project may override that value in `vein.settings`.
    public bool Tune { get; init; }
}

public sealed record BundleDecl(string Name, IReadOnlyList<Decl> Members, SourceSpan Span) : Decl(Span)
{
    /// The author/pseudo from `bundle N by author`; null → treated as "local". Root of the qualified
    /// name `Author.Bundle.Publicator.member` used for cross-bundle discovery/`*` references.
    public string? Author { get; init; }
}
/// `*you.Bank.Talk.#Frozen` written where a mark is used (`target`, `not`, `audience`, `mark`, `carries`,
/// `mute`, `match`). The use site keeps the bare name; the parser adds one of these to the bundle's members
/// so Lower can check the path names a mark that bundle SHARES — and a fragment's references travel with
/// its declarations when BundleLoader merges them.
public sealed record QualifiedMarkUse(IReadOnlyList<string> Path, string Name, SourceSpan Span) : Decl(Span);

/// `need "Author.Bundle" [as Alias]` — the bundle this one depends on.
///
/// Replaces `use`, which named a bundle without its author and validated nothing. Three things the old
/// form could not say: WHICH author's `Combat` (the match ignored the author segment entirely, so two
/// were indistinguishable and collapsed into VS0216), that the name must RESOLVE (a misspelled `use`
/// was completely silent — the failure surfaced later as VS0234 at each call that needed the widening),
/// and that the bundle is wanted at all rather than merely readable.
///
/// `Author` is null only for a legacy `use` line, which the parser still accepts so `Lower` can name the
/// author the writer meant in the migration diagnostic.
public sealed record NeedDecl(string? Author, string Bundle, string? Alias, SourceSpan Span) : Decl(Span)
{
    /// `Author.Bundle` — the identity a `need` names and the key everything dedupes on.
    public string Key => Author is null ? Bundle : Author + "." + Bundle;

    /// The string was not `Author.Bundle` at all. Already reported by the parser, so `Lower` stays quiet
    /// rather than reporting the same line twice under a second code.
    public bool Malformed { get; init; }
}

/// `app N { load "path" [start { … }] … }` — the set of bundles (across files) that compose one project.
/// IOP is reactive: an app has no boot event of its own; it composes bundles, each of which has its own
/// single entry point (`start`). A load may override that bundle's start payload (see `AppLoad`).
public sealed record AppDecl(string Name, IReadOnlyList<AppLoad> Loads, SourceSpan Span) : Decl(Span);

/// One `load "path"` in an app, with an optional `start { … }` clause that OVERRIDES the loaded
/// bundle's own start payload (the dev fills only the fields they want to change). `HasStart` records
/// that a `start` clause was written (even if empty); `Fill` is the `?` fill-the-rest marker.
public sealed record AppLoad(string Path, IReadOnlyList<FieldInit> Overrides, bool Fill, bool HasStart, SourceSpan Span) : Node(Span)
{
    /// Where a `?` was written, when `Fill` — reported as VS0347.
    public SourceSpan? FillAt { get; init; }
}

/// `start @Event { payload }` — the boot event fired first when the program runs (an emit-style body,
/// so `?` fill-the-rest applies). Allowed at bundle level (run a single file) and app level (§RUNTIME).
public sealed record StartDecl(string Event, IReadOnlyList<FieldInit> Fields, bool FillRest, SourceSpan Span) : Decl(Span)
{
    /// Where a `?` was written, when `FillRest` — reported as VS0347: `?` is the Workbench's shortcut, not syntax.
    public SourceSpan? FillAt { get; init; }
    /// A `*Author.Bundle` qualifier on the boot event; empty = bare local event.
    public IReadOnlyList<string> EventPath { get; init; } = Array.Empty<string>();
}

/// A `publicator N { … }` group. Retained in the AST (name + members) for tooling/printing;
/// lowering flattens it (its members are already tagged Exported), so the HIR is unchanged.
public sealed record PublicatorDecl(string Name, IReadOnlyList<Decl> Members, SourceSpan Span) : Decl(Span);

public sealed record ShapeDecl(string Name, IReadOnlyList<Node> Members, SourceSpan Span) : Decl(Span);

/// `mark #Enemy` at bundle or publicator level — a mark declared rather than merely typed.
///
/// A mark has no fields, so the declaration carries only the name. What it buys is that the name becomes
/// checkable: once a bundle declares any mark, an undeclared one used there is reported (VS0218) instead
/// of silently being a new mark that matches nothing. `shared("…")` above it exports it, the same as any
/// other publicator member.
public sealed record MarkDecl(string Name, SourceSpan Span) : Decl(Span);
public sealed record TypeDecl(string Name, IReadOnlyList<FieldDecl> Fields, SourceSpan Span) : Decl(Span);
public sealed record EnumDecl(string Name, IReadOnlyList<string> Cases, SourceSpan Span) : Decl(Span);

// `event` and `builder` share a signature body of members (fields / vars / shape-includes).
// `=` ⇒ defaulted (overridable); no `=` ⇒ required.
public sealed record EventDecl(string Name, IReadOnlyList<Node> Members, SourceSpan Span) : Decl(Span);

/// A pre-built element/template. Its body is a signature; the output field (markup/code/css) carries
/// the template and determines the kind. Instantiated with `bring`.
public sealed record BuilderDecl(string Name, IReadOnlyList<Node> Members, SourceSpan Span) : Decl(Span)
{
    /// `builder BigCoin from Coin { value = 5 }` — the builder this one VARIES.
    ///
    /// A builder is already a prefab: `bring Coin(3.0, 0.0, 0.0, 1)` is instantiation by argument. What
    /// was missing is NAMING a set of those arguments, and the only ways to say "a coin worth five" were
    /// to type it at every call site or to write a second builder repeating the shape list — which
    /// DUPLICATES the definition instead of deriving from it, so the day the base gains a shape the copy
    /// silently stops being the same kind of thing.
    ///
    /// A variant takes the base's members, fixes some parameters BY NAME, and may add shapes and marks of
    /// its own. Null for an ordinary builder.
    public string? Base { get; init; }

    /// `loom<MeshList> Server { … }` — the format this LOOM's records are written in (D23); null for an
    /// ordinary builder. A loom is an identity template whose records can also be READ, so it is a builder
    /// in every other respect: `bring Server(…)` brings one, and everything that knows builders — `need`,
    /// `shared`, arity, `?`, vein.lock, VS0320 — knows looms without being taught.
    public string? Loom { get; init; }

    /// `loom<*Vein.Formats.Tsv> …` — the qualifier on the loom's format; empty for a bare name.
    public IReadOnlyList<string> LoomPath { get; init; } = Array.Empty<string>();
}

/// `format MeshList [from Base] { records ";"  name "="  values ":"  lists "+" … }` (D23): how a record
/// of text is written. Every line is optional; `from` inherits the base's lines and these override them.
/// A file `formats/<Name>.vein` holds one, and is shared like an event — found through `need`.
public sealed record FormatDecl(string Name, string? Base, IReadOnlyList<FormatLine> Lines, SourceSpan Span) : Decl(Span)
{
    /// `format X from *Vein.Formats.Tsv { … }` — the qualifier on the base; empty for a bare name.
    public IReadOnlyList<string> BasePath { get; init; } = Array.Empty<string>();
}

/// One line of a format: `word "text"`, or `columns a, [b], c` (bare names; `[b]` may be missing).
public sealed record FormatLine(string Word, string? Text, IReadOnlyList<(string Name, bool Optional)>? Columns, SourceSpan Span) : Node(Span);

// A field or var. Type is null when inferred (`x = 5`). Default set ⇒ optional; null ⇒ required.
// `Fold` applies only to shape fields. In a builder, a field named markup/code/css is the output.
public sealed record FieldDecl(string Name, TypeRef? Type, string? Fold, Expr? Default, SourceSpan Span) : Node(Span)
{
    public bool IsVar { get; init; }

    /// `~<set> members: Entity` (D24) — a COLLECTION field: its kind and element type. The parser gives such
    /// a field the type `list<Element>` and the default `[]`, so everything that already handles a list
    /// field (bring, weave, the IR types) handles it; this says what the runtime must also keep true — a
    /// set's uniqueness, a ring's size — and what `add`/`remove`/`has` check against. Null otherwise.
    public CollectionSpec? Collection { get; init; }
}

/// A collection's kind — `list` (ordered, repeats), `set` (unique, in the order added) or `ring` (the last
/// `Size`) — and the declared type of its elements (D24). `~<set> members: $Person` is Element "Entity" with
/// Carries "Person": identities that must carry that shape. `owns` makes the collection the reason its
/// identities exist — leaving it, or its owner ending, destroys them.
public sealed record CollectionSpec(string Kind, int Size, string Element, string? Carries = null, bool Owns = false)
{
    /// A `~<map> scores: string | int` key type (and the shape a `$Shape` key carries). Null for list/set/ring.
    public string? Key { get; init; }
    public string? KeyCarries { get; init; }
}

/// A `$Shape` include inside an event/builder body: pulls in all of the shape's fields, or one field
/// with `$Shape.field`. `Default` (via `=`) makes it optional.
public sealed record ShapeInclude(string Shape, string? Field, Expr? Default, SourceSpan Span) : Node(Span)
{
    /// A `*Author.Bundle.Publicator` qualifier (`*Vein.Math.Values.$Vec2`); empty = a shape declared in
    /// this compilation. Shapes are the reusable field vocabulary, so they qualify like events/builders.
    public IReadOnlyList<string> Path { get; init; } = Array.Empty<string>();
}

/// A `mark #M` member inside a BUILDER body — the marks the identity it builds will wear.
///
/// This is what makes a builder an identity template rather than a fragment or an event one: only an
/// identity can be marked, so the presence of a `mark` member says the builder constructs one. It is
/// deliberately the same keyword as the `mark e #M` statement, minus the target — inside a template the
/// target is the identity being built, and there is nothing else it could name.
public sealed record MarkMember(IReadOnlyList<string> Marks, SourceSpan Span) : Node(Span);

public sealed record FuncDecl(
    bool IsPure, string Name, IReadOnlyList<Param> Params, TypeRef? Return, Block Body, SourceSpan Span)
    : Decl(Span);
public sealed record Param(string Name, TypeRef Type, SourceSpan Span) : Node(Span);

public sealed record VarDecl(bool Mutable, string Name, TypeRef? Type, Expr? Init, SourceSpan Span) : Decl(Span);

// First-Class objects may CARRY shapes/marks (`shard Combat $Session #Trusted { … }`). An
// `audience` barrier on a `hear` matches against what the emitting First-Class carries.
public sealed record ShardDecl(string Name, IReadOnlyList<Node> Members, SourceSpan Span) : Decl(Span)
{
    public IReadOnlyList<string> CarriedShapes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> CarriedMarks { get; init; } = Array.Empty<string>();

    /// `shard Guard group 8 { … }` (D33): the group every hear of it runs in, unless the hear names its own. Null: 5.
    public int? Group { get; init; }

    /// D27: a copy made by `shard X from *A.B.P.!T` — the template's bundle (`A.B`). A builder or enum the copier does
    /// not have is looked up there, so the copy reads as it did where it was written. Null: written here.
    public string? CopiedFrom { get; init; }
}

/// ShardView — output assembly. Mostly `hear` handlers that accumulate fragments (HTML/JS) into
/// state and emit the finished page. Members are VarDecl (state) and HearBlock.
public sealed record ViewDecl(string Name, IReadOnlyList<Node> Members, SourceSpan Span) : Decl(Span)
{
    public IReadOnlyList<string> CarriedShapes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> CarriedMarks { get; init; } = Array.Empty<string>();
}

/// `ShardView Name on $Shape #Mark not #M as x { … }` — a view PER IDENTITY (D26). Its body is widgets
/// (`Row(8.0) { … }`, no `bring`, no parent) and ordinary statements. It never reaches Lower as itself:
/// <see cref="Vein.Compiler.Parsing.ViewDesugar"/> rewrites it into a shard of today's statements first.
public sealed record ViewOnDecl(
    string Name, IReadOnlyList<string> Shapes, IReadOnlyList<string> Marks, IReadOnlyList<string> Excluded,
    string Bind, IReadOnlyList<ViewItem> Body, SourceSpan Span) : Decl(Span);

/// One line of a view's body: a widget, or a statement passed through.
public abstract record ViewItem(SourceSpan Span) : Node(Span);

/// `Check(t.Task.text, t.Task.done) mark #Done as box socket !TaskRow(g.Group.~tasks) { children }` — a builder
/// brought as a widget of the view. Its parent is prepended by the desugar: the enclosing widget, or the socket.
public sealed record WidgetItem(
    string Builder, IReadOnlyList<Expr> Args, IReadOnlyList<string> Marks, string? Bind,
    SocketSpec? Socket, IReadOnlyList<ViewItem> Children, SourceSpan Span) : ViewItem(Span)
{
    /// `Column(8.0) slot Content` (D27) — a hole in a TEMPLATE view: what a `from` fills it with becomes this widget's
    /// children, after its own.
    public string? Slot { get; init; }
}

/// `ShardView MapWindow from *Vein.Desktop.Document.!DocumentWindow { Content { … } }` and
/// `shard Files from *Vein.Desktop.Document.!DocumentFiles { … }` (D27): a TEMPLATE, shared by another bundle,
/// copied into this one under `Name` — a view with its slots filled, a shard with `Extra` members added.
/// Rewritten by <see cref="Vein.Compiler.Parsing.TemplateExpand"/> before anything lowers it.
public sealed record TemplateUseDecl(
    bool IsView, string Name, IReadOnlyList<string> Path, string Template,
    IReadOnlyList<SlotFill> Fills, IReadOnlyList<Node> Extra, SourceSpan Span) : Decl(Span);

/// `tune maxRecents = 10` inside `shard X from … { }` (D28): the template's setting starts from this literal.
public sealed record TuneSet(string Name, Expr Value, SourceSpan Span) : Node(Span);

/// `Content { … }` inside a `ShardView … from …` — the widgets and statements for the template's slot `Content`.
public sealed record SlotFill(string Slot, IReadOnlyList<ViewItem> Items, SourceSpan Span) : Node(Span);

/// `socket !View(collection)` on a widget: that view is shown in it for each identity of the collection, in its
/// order — or, with no collection, for every identity the view is on.
public sealed record SocketSpec(string View, Expr? Collection, SourceSpan Span) : Node(Span);

/// An ordinary statement inside a view's body (`attach $Tip to box { … }`, an `if`, …).
public sealed record StmtItem(Stmt Stmt, SourceSpan Span) : ViewItem(Span);

/// Bridge — a First-Class object that hears events and emits new ones (e.g. forwarding/interop).
/// Same member shape as a shard; a distinct kind so provenance shows Bridge.X, not Shard.X.
public sealed record BridgeDecl(string Name, IReadOnlyList<Node> Members, SourceSpan Span) : Decl(Span)
{
    public IReadOnlyList<string> CarriedShapes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> CarriedMarks { get; init; } = Array.Empty<string>();
}

// shard members ----------------------------------------------------------

/// When a shard's behaviour block runs. The schedule is the OUTER structure; an entity `target` query
/// nests inside (see `QueryStmt`). `run once`, `each tick`, `each frame`, `every N`, `settled`.
public enum ScheduleKind { Once, Tick, Frame, Every, Settled }

/// A shard behaviour block: a schedule + body. `IntervalSeconds` is set only for `Every` (`every 1.0`).
public sealed record ScheduleBlock(ScheduleKind Kind, double? IntervalSeconds, Block Body, SourceSpan Span) : Node(Span)
{
    /// `each tick as t` — the frame's clock, `t.frame` and `t.delta` (the `*Vein.Time.Clock.@Ticked` fields),
    /// bound for the block. Null when not asked for. Only `each tick` and `each frame` take one (D22).
    public string? Bind { get; init; }
}

/// `hear @Event as bind [audience $Shape #Mark …] { … }`. The audience barrier restricts which
/// emitters this handler will react to (by the emitter's shapes/marks) — see docs.
public sealed record HearBlock(
    string Event, string Bind,
    IReadOnlyList<string> AudienceShapes, IReadOnlyList<string> AudienceMarks,
    Block Body, SourceSpan Span) : Node(Span)
{
    /// A `*Author.Bundle` qualifier on the event (`hear *studio.Core.@Boot`); empty = bare local event.
    public IReadOnlyList<string> EventPath { get; init; } = Array.Empty<string>();

    /// `audience not $S not #M` — what the sender must NOT carry (D19). `AudienceShapes`/`AudienceMarks`
    /// above stay the REQUIRED ones, all of which it must carry.
    public IReadOnlyList<string> ExcludedShapes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ExcludedMarks { get; init; } = Array.Empty<string>();

    /// `audience !Ledger not *you.Billing.!Invoicer` — senders named by shard (D19).
    public IReadOnlyList<AudienceShard> AudienceShards { get; init; } = Array.Empty<AudienceShard>();

    /// `hear @E settled as p` — after every ordinary hearer of the event, reading the payload as its fields' folds
    /// combined what they wrote. Read-only (docs/PAYLOAD-FOLDS.md).
    public bool Settled { get; init; }

    /// `hear @E group 2 as p` (D33): 1–10, the group its round is in — earlier below 5, later above. Null: its
    /// shard's group, else 5, the middle.
    public int? Group { get; init; }
}

/// `order @E { !A  *you.Kit.!B }` (D33) — the shards whose hears of `@E` run one after another, each reading the payload
/// as the one before it left it, after every hearer the automatic order (a bundle after what it `need`s) placed.
public sealed record OrderDecl(IReadOnlyList<string> EventPath, string Event, IReadOnlyList<AudienceShard> Shards,
                               SourceSpan Span) : Decl(Span);

/// One `!Shard` in an `audience` list. `Path` is empty for a shard of this bundle, else `Author.Bundle`.
/// `Exclude` is the `not` in front of it; `Span` covers the `!Name` token, for F12 and the squiggle.
public sealed record AudienceShard(IReadOnlyList<string> Path, string Name, bool Exclude, SourceSpan Span);

// ---- types --------------------------------------------------------------

public sealed record TypeRef(string Name, IReadOnlyList<TypeRef> Args, bool Nullable, SourceSpan Span) : Node(Span);

// ---- statements ---------------------------------------------------------

public abstract record Stmt(SourceSpan Span) : Node(Span);

public sealed record Block(IReadOnlyList<Stmt> Statements, SourceSpan Span) : Stmt(Span);
public sealed record LocalVarStmt(VarDecl Decl, SourceSpan Span) : Stmt(Span);   // `let`/`var` inside a block

public sealed record IfStmt(Expr Cond, Block Then, Node? Else, SourceSpan Span) : Stmt(Span); // Else: IfStmt | Block
public sealed record WhileStmt(Expr Cond, Block Body, SourceSpan Span) : Stmt(Span);
public sealed record TargetStmt(Expr Source, string Bind, Block Body, SourceSpan Span) : Stmt(Span)
{
    /// `target rows as row: $Row` — the shape the elements are DECLARED to have. Null when the loop is
    /// left dynamic, which stays legal: a `fromJson` document being explored has no shape yet.
    ///
    /// It describes a RECORD, not an attached component. Nothing is attached to an entity here, so the
    /// fields are read directly (`row.title`), unlike a `target $Shape #Mark` binding where the shape
    /// names a component ON an identity and the read is `self.Shape.field`.
    public string? AsShape { get; init; }
}
/// `target $Shape #Mark as self { … }` — the typed identity query, nested inside a schedule. Binds
/// `self` to each matching entity; `::Shape.field` reads that entity's component.
public sealed record QueryStmt(IReadOnlyList<string> Components, IReadOnlyList<string> Tags, string Bind, Block Body, SourceSpan Span) : Stmt(Span)
{
    /// `target $Row #Row by Row.rank as r` — sort the matches by one component field before iterating.
    /// Null when absent, which is spawn order (RULES.md 14b). Sorting happens where the data is READ,
    /// so entity ids never move and the same set can be shown in several orders.
    public string? OrderShape { get; init; }
    public string? OrderField { get; init; }

    /// `target $Life on victim as l { … }` — the query for ONE identity, already known: the body runs once
    /// when it carries every shape and mark named, and not at all otherwise (D22). Null for a query of all.
    public Expr? On { get; init; }

    /// `target $Item not #Hidden not #Sold as i` — marks a match must NOT carry (D25). `not` excludes here as
    /// it does in an `audience` (D19). Empty for a query that excludes nothing.
    public IReadOnlyList<string> Excluded { get; init; } = Array.Empty<string>();
}
public sealed record RepeatStmt(Expr Count, string? Var, Block Body, SourceSpan Span) : Stmt(Span);
public sealed record MatchStmt(Expr Subject, IReadOnlyList<MatchArm> Arms, Block? Else, SourceSpan Span) : Stmt(Span);
/// `IsMark` — the pattern was written `#Alpha` rather than as a bare enum case. Both match by NAME
/// (a mark evaluates to its own bare name), but only a mark declares a Tag type when lowered.
public sealed record MatchArm(string CaseName, Block Body, SourceSpan Span, bool IsMark = false) : Node(Span);
public sealed record ReturnStmt(Expr? Value, SourceSpan Span) : Stmt(Span);
public sealed record BreakStmt(SourceSpan Span) : Stmt(Span);
public sealed record ContinueStmt(SourceSpan Span) : Stmt(Span);

public enum AssignOp { Assign, PlusEq, MinusEq, StarEq, SlashEq }
public sealed record AssignStmt(Expr Target, AssignOp Op, Expr Value, SourceSpan Span) : Stmt(Span);
public sealed record ExprStmt(Expr Expr, SourceSpan Span) : Stmt(Span);

// IOP statements (surface sugar; desugared in M3) --------------------------
public sealed record MarkStmt(bool Remove, Expr Target, string Mark, SourceSpan Span) : Stmt(Span);
// FillRest (`?`) means: fill every field not listed here — default if it has one, else a typed zero
// placeholder for required fields — so it compiles/runs for testing.
public sealed record EmitStmt(string Event, IReadOnlyList<FieldInit> Fields, bool FillRest, SourceSpan Span) : Stmt(Span)
{
    /// Where a `?` was written, when `FillRest` — reported as VS0347: `?` is the Workbench's shortcut, not syntax.
    public SourceSpan? FillAt { get; init; }
    /// A `*Author.Bundle` qualifier on the event (`emit *studio.Core.@Boot`); empty = bare local event.
    public IReadOnlyList<string> EventPath { get; init; } = Array.Empty<string>();
}
public sealed record DestroyStmt(Expr Target, SourceSpan Span) : Stmt(Span);
public sealed record AttachStmt(bool Remove, string Shape, Expr Target, IReadOnlyList<FieldInit>? Init, SourceSpan Span) : Stmt(Span);
public sealed record ChanceStmt(double Probability, Block Body, SourceSpan Span) : Stmt(Span);
/// `mute Physics` / `unmute Physics` — pause or resume a shard of this bundle by name (D18). Queued
/// until the next commit, like `emit`. `NameSpan` covers just the name, for F12 and the squiggle.
public sealed record MuteStmt(bool Unmute, string Shard, SourceSpan NameSpan, SourceSpan Span) : Stmt(Span)
{
    /// `mute #Gameplay` (D20): `Shard` holds the MARK, and every shard carrying it is muted while the
    /// rule stands — wherever it is declared, including one that gains the mark later.
    public bool ByMark { get; init; }
}
/// `mark !Spammer #Banned` / `unmark !Spammer #Banned` (D20) — a mark on a SHARD of this bundle, not on an
/// entity. Queued to the commit; it changes what `audience`, `carries` and `mute #M` see from then on.
public sealed record MarkShardStmt(bool Remove, string Shard, SourceSpan NameSpan, string Mark, SourceSpan Span) : Stmt(Span);
/// `ordered by k { … }` — run the brings inside sorted by one of their arguments, rather than in the
/// order they were reached.
///
/// `Body` holds `bring` statements and `target` loops. A loop is what makes this usable on data: rows
/// from JSON or a database arrive as a list, and one written `bring` inside a loop produces N of them
/// — a count nothing can know until the list is in hand. Only `bring` is reordered; anything else
/// inside a loop runs where it stands.
public sealed record OrderedStmt(string Key, IReadOnlyList<Stmt> Body, SourceSpan Span) : Stmt(Span)
{
    /// `ordered by &Row.rank` — the builder the key belongs to. Null for the bare `ordered by rank`
    /// form, which resolves the parameter per bring and so allows a block of mixed builders.
    public string? Builder { get; init; }

    /// `&Row.$Row.rank` — which include contributed the parameter. Null unless spelled, and only
    /// meaningful alongside a builder: it disambiguates two includes carrying the same field name.
    public string? Shape { get; init; }
}

/// `weave Server(text) [as s]` (D23): every record in `text` is brought as `bring Server(…)` would bring
/// it, `Server` being a `loom<Format>`. Problems arrive as @Unwoven, and @Woven says when the identities
/// are queryable. `Args` holds what was written — exactly one is right (VS0370), checked where it lowers.
public sealed record WeaveStmt(string Loom, IReadOnlyList<Expr> Args, string? Bind, SourceSpan Span) : Stmt(Span)
{
    /// `weave *Author.Bundle.Publicator.&Server(…)` — empty for a loom resolved here.
    public IReadOnlyList<string> LoomPath { get; init; } = Array.Empty<string>();
}

/// `s.Guild.~members.add(p, q)` / `.remove(p)` / `.clear()`, or the keyword forms `add p, q to …` /
/// `remove p from …` (D24) — a change to a collection, deferred to the commit like `attach` and `mark`, so
/// two shards adding in one tick both land. `Values` is empty for Clear.
public sealed record CollectionStmt(CollectionOp Op, IReadOnlyList<Expr> Values, Expr Target, SourceSpan Span) : Stmt(Span);

public enum CollectionOp { Add, Remove, Clear, Put, Move }

public sealed record BringStmt(Expr? Count, string Builder, IReadOnlyList<Expr> Args, bool FillRest, SourceSpan Span) : Stmt(Span)
{
    /// Where a `?` was written, when `FillRest` — reported as VS0347: `?` is the Workbench's shortcut, not syntax.
    public SourceSpan? FillAt { get; init; }
    /// A `*Author.Bundle.Publicator` qualifier on the builder (`bring *Vein.Console.Io.&Console(…)`);
    /// empty ⇒ a bare/local `&`-builder resolved in this bundle.
    public IReadOnlyList<string> BuilderPath { get; init; } = Array.Empty<string>();

    /// `bring Readout(…) as out` — the name the built IDENTITY is bound to, so later statements can
    /// refer to it. Only an identity template (a builder with a `mark` member) has anything to bind; a
    /// fragment builder emits an event and produces no value, which is VS0221.
    public string? Bind { get; init; }
}

// ---- expressions --------------------------------------------------------

public abstract record Expr(SourceSpan Span) : Node(Span);

public enum LiteralKind { Int, Float, Percent, String, Bool }
public sealed record LiteralExpr(object? Value, LiteralKind Kind, SourceSpan Span) : Expr(Span);
public sealed record NameExpr(string Name, SourceSpan Span) : Expr(Span);
public sealed record EntityExpr(SourceSpan Span) : Expr(Span);                          // Entity — nearest entity's id

// `base` in a `bring` argument list: "use this parameter's declared default". Positional binding has no
// named arguments, so reaching a late parameter otherwise means retyping every value before it — this is
// the placeholder that says "whatever the declaration said" without repeating it.
public sealed record DefaultArgExpr(SourceSpan Span) : Expr(Span);
public sealed record LoopIndexExpr(SourceSpan Span) : Expr(Span);                       // Index — nearest loop's 0-based counter

/// The sigil of the final member of a `*` qualified path.
public enum MemberSigil { Event, Shape, Mark, None }
/// `*Author.Bundle.Publicator.@Event` — a collision-safe cross-bundle reference. `Path` is a suffix of
/// `Author.Bundle.Publicator` (qualify only as far as needed to be unique); `Member` is the final name.
public sealed record StarRefExpr(IReadOnlyList<string> Path, string Member, MemberSigil Sigil, SourceSpan Span) : Expr(Span);
public sealed record ShapeRefExpr(string Name, SourceSpan Span) : Expr(Span);           // $Health
public sealed record EventRefExpr(string Name, SourceSpan Span) : Expr(Span);           // @Damaged
public sealed record MarkRefExpr(string Name, SourceSpan Span) : Expr(Span);            // #Enemy
public sealed record MemberExpr(Expr Receiver, string Name, SourceSpan Span) : Expr(Span)
{
    /// `s.Server.~peers` — the field read AS a collection (D24). A `~` field must be read this way, and
    /// only a `~` field may be.
    public bool Collection { get; init; }
}

/// `!Boards.hideDone` (D28) — a SETTING of a shard of this bundle, read, or set at the next commit.
public sealed record ShardSettingExpr(string Shard, string Name, SourceSpan Span) : Expr(Span);

/// `s.Guild.~members has p` (D24) — whether a collection holds a value. Contextual, like `carries`.
public sealed record HasExpr(Expr Collection, Expr Value, SourceSpan Span) : Expr(Span);

/// `toText<Format>(Loom)` — the way OUT of a loom (D23): every identity the loom would make, written as text in
/// `Format`. No `<Format>` writes the loom's own, so `weave Loom(toText(Loom))` reads back what it wrote.
/// `Loom` is null when the argument was not a loom name at all (VS0379, reported by Lower).
public sealed record ToTextExpr(string? Loom, IReadOnlyList<string> LoomPath, string? Format,
                                IReadOnlyList<string> FormatPath, SourceSpan Span) : Expr(Span);
public sealed record IndexExpr(Expr Receiver, Expr Index, SourceSpan Span) : Expr(Span);
/// A call. `ViaDo` is true for `do name(…)` — the spelling an SF call must use (D13); a bare call is an
/// fn or a built-in.
public sealed record CallExpr(Expr Callee, IReadOnlyList<Expr> Args, SourceSpan Span) : Expr(Span)
{
    public bool ViaDo { get; init; }
}

public enum BinOp { Or, And, Eq, Ne, Lt, Gt, Le, Ge, Add, Sub, Mul, Div, Mod }
public sealed record BinaryExpr(BinOp Op, Expr Left, Expr Right, SourceSpan Span) : Expr(Span);

public enum UnOp { Neg, Not }
public sealed record UnaryExpr(UnOp Op, Expr Operand, SourceSpan Span) : Expr(Span);
/// `x carries #M` / `x carries $S` (D20): does a sender (`d.from`), a console address or an entity carry
/// this mark or shape? `carries` is a contextual word, not a keyword. The list a `target` takes follows it —
/// `x carries $Health #Enemy not #Dead` — the first entry in IsShape/Name, the rest in More.
public sealed record CarriesExpr(Expr Subject, bool IsShape, string Name, SourceSpan Span) : Expr(Span)
{
    public IReadOnlyList<CarriesTerm> More { get; init; } = Array.Empty<CarriesTerm>();

    /// Every entry, the first included, in the order written.
    public IEnumerable<CarriesTerm> Terms => More.Prepend(new CarriesTerm(IsShape, Name, false, Span));
}
/// One entry of a `carries` list: `$S`, `#M`, or `not #M` (Excluded).
public sealed record CarriesTerm(bool IsShape, string Name, bool Excluded, SourceSpan Span);
/// `secret opens #M` (D37): is this string the secret vein.keys binds to the keyed mark #M? Asked only by the bundle
/// that declares #M. Contextual, like `carries`: a word only before a `#`.
public sealed record OpensExpr(Expr Secret, string Mark, SourceSpan Span) : Expr(Span);

public sealed record StructLitExpr(string TypeName, IReadOnlyList<FieldInit> Fields, SourceSpan Span) : Expr(Span);
public sealed record ListLitExpr(IReadOnlyList<Expr> Items, SourceSpan Span) : Expr(Span);

public sealed record FieldInit(string Name, Expr Value, SourceSpan Span) : Node(Span);

// (PublicatorGroup removed — replaced by the retained PublicatorDecl above.)
