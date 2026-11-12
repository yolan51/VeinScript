namespace Vein.Compiler.Ir;

// The HIR — one typed, tree-structured IR that every backend/runtime consumes.
// See docs/IR-SPEC.md. Data is IrType (Kind distinguishes struct/component/message/tag/enum);
// behavior is IrShard (no IrClass — VeinScript has no general class). IOP surface sugar
// (chance/mark/emit/each tick/folds/target) is already lowered away by the time an IrModule exists.
//
// NOTE: expression *type resolution* is a later pass (typecheck, M3). This milestone produces a
// structurally-lowered IR; IrExpr.ResolvedType stays null until then.

// ---- types & refs -------------------------------------------------------

public sealed record IrTypeRef(string Name, IReadOnlyList<IrTypeRef> Args, bool Nullable)
{
    public static IrTypeRef Of(string name) => new(name, Array.Empty<IrTypeRef>(), false);
    public override string ToString()
        => Name + (Args.Count > 0 ? "<" + string.Join(", ", Args) + ">" : "") + (Nullable ? "?" : "");
}

public enum IrTypeKind { Struct, Enum, Component, Message, Tag }
/// How contributions to one field combine. The last six are PAYLOAD folds (docs/PAYLOAD-FOLDS.md): `Only` — at most
/// one value may be written, the default; `Append` / `AppendSorted` — a list's additions and removals; `Join` — the
/// strings written, joined by IrField.FoldText; `Union` — a set; `Merge` — a map.
public enum FoldReducer { Sum, Min, Max, Replace, First, All, Any, Only, Append, AppendSorted, Join, Union, Merge }

public sealed record IrField(string Name, IrTypeRef Type, FoldReducer? Fold, IrExpr? Default = null)
{
    /// A shard var under `tune("…")` (D21): its doc ("" if empty); null for ordinary state. Its Default is
    /// already the project's value when `vein.settings` overrides it.
    public string? Tune { get; init; }

    /// A `~` collection field (D24): what the runtime keeps true when it changes — a set's uniqueness, a
    /// ring's size — and the element type `add` checks. The field's Type is `list<Element>`. Null otherwise.
    public IrCollection? Collection { get; init; }

    /// `folds join ", "` on a payload field: the text between the joined strings. Null otherwise.
    public string? FoldText { get; init; }
}

/// A collection's kind (`list`, `set`, `ring`), a ring's size, and the declared element type (D24) — with
/// the shape each identity must carry (`$Person`), and whether the collection owns its identities.
public sealed record IrCollection(string Kind, int Size, string Element, string? Carries = null, bool Owns = false)
{
    /// A map's key type, and the shape a `$Shape` key carries. Null for list/set/ring.
    public string? Key { get; init; }
    public string? KeyCarries { get; init; }
}
public sealed record IrEnumCase(string Name, int Ordinal);

public sealed record IrType(
    string Name, IrTypeKind Kind,
    IReadOnlyList<IrField> Fields, IReadOnlyList<IrEnumCase> Cases,
    string? Doc, IReadOnlyList<IrAttr> Attrs);

public sealed record IrParam(string Name, IrTypeRef Type);

public sealed record IrFunction(
    string Name, IReadOnlyList<IrParam> Params, IrTypeRef Return, IrBlock Body,
    bool IsPure, string? Doc, IReadOnlyList<IrAttr> Attrs);

public sealed record IrQuery(IReadOnlyList<string> Components, IReadOnlyList<string> Tags, string Bind,
                             string? OrderShape = null, string? OrderField = null)
{
    /// `target $S on e as x` — the one identity looked at; null for a query of every identity (D22).
    public IrExpr? On { get; init; }

    /// `target $S on near(g, 8.0) as x` (D35): with a radius, `On` is the identity measured FROM, and the query
    /// is every other identity whose place is within it — kept on a grid, never a scan. Null for plain `on e`.
    public IrExpr? Radius { get; init; }

    /// `not #Hidden` — marks a match must not carry (D25).
    public IReadOnlyList<string> Excluded { get; init; } = Array.Empty<string>();
}

public sealed record IrShard(
    string Name, IReadOnlyList<IrField> State, IrQuery? Query,
    IReadOnlyList<IrFunction> Methods, string? Doc, IReadOnlyList<IrAttr> Attrs);

public sealed record IrModule(
    string Name,
    IReadOnlyList<IrType> Types,
    IReadOnlyList<IrFunction> Functions,
    IReadOnlyList<IrShard> Shards)
{
    /// The boot event to fire when this module runs, from a `start @E { … }` decl. Null → the runtime
    /// falls back to `@Request { path }`. See docs/RUNTIME.md.
    public IrStart? Start { get; init; }

    /// This bundle's `order @E { … }` lists (D33), for the app linker to merge with other bundles'. Already applied to
    /// this module's own hears (`@round`); the linker restamps every hear of the app (HearRounds).
    public IReadOnlyList<IrOrder> Orders { get; init; } = Array.Empty<IrOrder>();

    /// The marks this bundle declares for itself (D32 stage 2): not `shared`, not standard. The app linker renames
    /// one that another linked bundle also names, so the two bundles' marks stay two marks (MarkRename).
    public IReadOnlyList<string> PrivateMarks { get; init; } = Array.Empty<string>();
}

/// `order @E { … }` lowered: the event's bare name and the listed shards' keys (`Author.Bundle.Name`), in order.
public sealed record IrOrder(string Event, IReadOnlyList<string> Shards, Vein.Compiler.Lexing.SourceSpan Span);

/// A lowered boot directive: the event to fire first and its (already-lowered) payload fields.
public sealed record IrStart(string Event, IReadOnlyList<(string Field, IrExpr Value)> Fields, bool FillRest);

public sealed record IrAttr(string Name, IReadOnlyList<object?> Args)
{
    public static IrAttr Of(string name, params object?[] args) => new(name, args);
}

// ---- statements ---------------------------------------------------------

public abstract record IrStmt
{
    /// Where the statement is written, so a fault names the LINE that failed and not only the unit it ran
    /// in: a division by zero five SF calls below a `hear` was reported at the `hear` (Vein Cards, Engine.vein
    /// 1771), and finding the real line took a print at every step. Set by Lower on every statement lowered
    /// from source; null on one Lower generates, which then reports as the source statement around it.
    ///
    /// `internal set`, as `IrExpr.ResolvedType` is: an annotation on the tree, not part of its shape. Not
    /// printed by IrPrinter, for the reason `@at` is not — a golden file must not change because a line moved.
    public IrLine? At { get; internal set; }
}

/// A statement's place: the file NAME (no folder, as a unit's `@at` gives it — a person reads it) and line.
public sealed record IrLine(string File, long Line);

/// A statement sequence. `Transparent` means it introduces NO scope: the interpreter never did (an
/// IrBlock shares its parent's locals), but the C# backend emits `{ … }`, so a `let` inside would be
/// invisible afterwards there and visible here. `bring … as x` lowers to a block declaring `x`, so it
/// has to be emitted without braces or the two runtimes would disagree about whether `x` exists.
/// `ordered by k { … }` — run `Collect`, gathering every IrOrderedBring it reaches instead of executing
/// it, then run the gathered bodies sorted by their keys.
///
/// It is a BLOCK rather than a list of items because the brings are not all known at lowering time: a
/// `target` loop inside contributes one per row, and the row count lives in the data. The static case
/// (a handful of literal brings) is the same shape with no loop, so there is one execution path and not
/// two that could drift apart.
public sealed record IrOrdered(IrBlock Collect) : IrStmt;

/// One deferred `bring` inside an `ordered by`. `Key` is evaluated where the bring STANDS — inside the
/// loop, with that iteration's bindings — and `Body` is what runs later, in sorted position.
public sealed record IrOrderedBring(IrExpr Key, IrBlock Body) : IrStmt;

/// `Own`: its `let`s are its own in the interpreter too. A `bring` binds its builder's parameters as `let`s, and
/// shared locals let `bring Subheading("…")` (a parameter named `text`) overwrite the `text` of the SF that brought
/// it. The C# backend's braces already kept them apart.
public sealed record IrBlock(IReadOnlyList<IrStmt> Statements, bool Transparent = false, bool Own = false) : IrStmt;

/// `weave Loom(text) [as x]` (D23). The records are read at run time through `Format`; what each one DOES
/// is lowered here, once, as the bring a person would write: `Record` is `bring Loom(__wv_p1, …) as
/// __wself` ONTO the identity in `__wpre` (spawned in pass 1, so a record further down can be named),
/// preceded by the default of every parameter whose `__wm_<p>` (missing) is set. The interpreter sets those
/// locals per record — so a woven record and a hand-written bring are the same IR.
public sealed record IrWeave(
    string Loom, IrExpr Source, WeaveFormat Format, IReadOnlyList<WeaveParam> Params,
    IrBlock Record, string? Bind, string File, long Line) : IrStmt;

public sealed record IrLet(string Name, IrTypeRef? Type, IrExpr? Init, bool Mutable) : IrStmt;
public sealed record IrAssign(IrExpr Target, IrExpr Value) : IrStmt;
public sealed record IrIf(IrExpr Cond, IrBlock Then, IrBlock? Else) : IrStmt;

public enum IrLoopKind { While, Target, Repeat }
public sealed record IrLoop(
    IrLoopKind Kind, IrExpr? Cond, string? Var, IrExpr? Source, IrQuery? Query, IrExpr? Count,
    IrBlock Body) : IrStmt
{
    /// `target rows as row: $Row` — the shape a COLLECTION loop's elements are declared to have.
    /// Null when the loop is dynamic. Not the same thing as `Query`, which matches entities carrying a
    /// component; this describes plain records that were never attached to anything.
    public string? ElementShape { get; init; }
}

public sealed record IrMatchArm(string CaseName, IrBlock Body);
public sealed record IrMatch(IrExpr Subject, IReadOnlyList<IrMatchArm> Arms, IrBlock? Else) : IrStmt;

public sealed record IrReturn(IrExpr? Value) : IrStmt;
public sealed record IrBreak : IrStmt;
public sealed record IrContinue : IrStmt;
public sealed record IrExprStmt(IrExpr Expr) : IrStmt;

// ---- expressions --------------------------------------------------------

public abstract record IrExpr
{
    /// The expression's type, filled by `Semantics/Resolve.cs`.
    ///
    /// IR-SPEC.md's first invariant — *"Fully typed. Every IrExpr has a resolved IrTypeRef. No inference
    /// remains."* — was aspirational for a long time: this property existed and nothing ever assigned it.
    /// Consumers therefore re-derived types, and disagreed. The C# backend guessed syntactically at
    /// whether a `+` built text (bools printed "True" against the interpreter's "true", and doubles
    /// formatted in the machine's culture); VS0230 could only check literal arguments and said so.
    ///
    /// `internal set` rather than `init` on purpose: the pass ANNOTATES the tree in place. Rebuilding
    /// every node to attach a type would be a second full traversal that can silently drop the parts it
    /// forgets to copy, and the IR is not shared between compilations. Outside the compiler it stays
    /// read-only.
    ///
    /// Null still means "not yet known" — a construct Resolve does not cover yet. Consumers must treat
    /// it as unknown rather than as an error; `SamplesTests` measures how much of the tree is typed.
    public IrTypeRef? ResolvedType { get; internal set; }
}

public enum IrLiteralKind { Int, Float, Percent, String, Bool }
public sealed record IrLiteral(object? Value, IrLiteralKind Kind) : IrExpr;
public sealed record IrLocalRef(string Name) : IrExpr;             // param/local/global — resolved later
/// The value bound by an enclosing `target … as <bind>`, NAMED.
///
/// It was nameless, and the interpreter resolved it to the innermost binding — so inside
/// `target $A as x { target $B as y { … } }`, `x.A.field` read y's row. Silently: a plausible value,
/// never an error, and indistinguishable from correct in a single loop. Roadmap item 5, RULES.md 12c.
///
/// The name was always available at the one place this is created (`Lower` tests the bind STACK to
/// decide a NameExpr is a binding at all) and was simply dropped on the floor.
public sealed record IrSelfRef(string Bind) : IrExpr;
public sealed record IrEntityRef : IrExpr;                          // `Entity` — the nearest entity's int id
public sealed record IrLoopIndexRef : IrExpr;                           // `Index` — the nearest loop's 0-based counter
public sealed record IrScopeRef(string Module, string Name) : IrExpr;
public sealed record IrTypeNameExpr(string Name) : IrExpr;          // bare shape/event/mark reference
public sealed record IrFieldAccess(IrExpr Receiver, string Field) : IrExpr;
public sealed record IrIndex(IrExpr Receiver, IrExpr Index) : IrExpr;
public sealed record IrCall(IrExpr Callee, IReadOnlyList<IrExpr> Args) : IrExpr;
public sealed record IrRuntimeCall(string Name, IReadOnlyList<IrExpr> Args) : IrExpr;  // Emit/AddTag/… from desugaring

public enum IrBinOp { Or, And, Eq, Ne, Lt, Gt, Le, Ge, Add, Sub, Mul, Div, Mod }
public sealed record IrBinary(IrBinOp Op, IrExpr Left, IrExpr Right) : IrExpr;

public enum IrUnOp { Neg, Not }
public sealed record IrUnary(IrUnOp Op, IrExpr Operand) : IrExpr;

public sealed record IrStructInit(string TypeName, IReadOnlyList<(string Field, IrExpr Value)> Fields, bool FillRest = false) : IrExpr;
public sealed record IrList(IReadOnlyList<IrExpr> Items) : IrExpr;

/// `toText<Format>(Loom)` (D23, the way out): the identities carrying every one of `Shapes` and `Marks`, in
/// query order, each written as the loom's `Params` — read back from the shape each came `From` — through
/// `Format`. `Defaults` holds a parameter's default when it is a literal (null otherwise), so a custom format
/// may leave out a value that equals it.
public sealed record IrToText(
    string Loom, WeaveFormat Format, IReadOnlyList<WeaveParam> Params, IReadOnlyList<string?> From,
    IReadOnlyList<object?> Defaults, IReadOnlyList<string> Shapes, IReadOnlyList<string> Marks,
    IReadOnlyList<(string Shape, string Field)>? Names = null) : IrExpr;   // each loom's record name: a link is written by it
