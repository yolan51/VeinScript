namespace Vein.Compiler.Ir;

/// One bundle's module with some of its PRIVATE marks renamed, and every place it names them rewritten to match:
/// what `AppLinker.Merge` does to a bundle whose own mark (not `shared`, not standard) another linked bundle also
/// names (D32 stage 2).
///
/// Marks unify by bare name when bundles link (RULES 15b), which is right for a shared vocabulary and wrong for a
/// word two authors chose alone: the `wild` mod's thaw (`target $Needs #Frozen as x { unmark x #Frozen }`) unfroze
/// the valley's villagers, kept home by the valley's own #Frozen (VeinColony FRICTION F8), and nothing said so. The
/// private one becomes `Bundle.Name` in its own bundle, so the two marks are two marks and each bundle's code reaches
/// only its own. As with CallRename, a name missed anywhere in the tree would quietly reach the OTHER bundle's mark,
/// so every place a mark can stand is walked: the tag type, a shape's marks, queries (`target … #M not #N`),
/// `mark` / `unmark`, `carries`, `mute #M`, a shard's carried marks and a hear's audience.
internal static class MarkRename
{
    public static IrModule Apply(IrModule module, IReadOnlyDictionary<string, string> renames)
    {
        if (renames.Count == 0) return module;
        var r = new Renamer(renames);

        return module with
        {
            Types = module.Types.Select(t => t with
            {
                Name = t.Kind == IrTypeKind.Tag ? r.Name(t.Name) : t.Name,
                Fields = t.Fields.Select(r.Field).ToList(),
                Attrs = r.Attrs(t.Attrs),
            }).ToList(),
            Functions = module.Functions.Select(r.Fn).ToList(),
            Shards = module.Shards.Select(s => s with
            {
                State = s.State.Select(r.Field).ToList(),
                Query = r.Query(s.Query),
                Methods = s.Methods.Select(r.Fn).ToList(),
                Attrs = r.Attrs(s.Attrs),
            }).ToList(),
            Start = module.Start is { } st ? st with { Fields = st.Fields.Select(x => (x.Field, r.Expr(x.Value))).ToList() } : null,
            PrivateMarks = module.PrivateMarks.Select(r.Name).ToList(),
        };
    }

    private sealed class Renamer(IReadOnlyDictionary<string, string> renames)
    {
        public string Name(string mark) => renames.TryGetValue(mark, out var to) ? to : mark;

        private IReadOnlyList<string> Names(IReadOnlyList<string> marks) => marks.Select(Name).ToList();

        public IrFunction Fn(IrFunction f) => f with { Body = Block(f.Body), Attrs = Attrs(f.Attrs) };

        public IrField Field(IrField f) => f.Default is { } d ? f with { Default = Expr(d) } : f;

        public IrQuery? Query(IrQuery? q) => q is null ? null : q with
        {
            Tags = Names(q.Tags),
            Excluded = Names(q.Excluded),
            On = q.On is { } on ? Expr(on) : null,
            Radius = q.Radius is { } r ? Expr(r) : null,
        };

        // The attrs that hold marks, by position: a shape's `marks` (every arg a mark); a shard's or view's
        // `carries` (shapes, marks); a hear's `audience` (shapes, marks, excluded shapes, excluded marks, shards,
        // excluded shards).
        public IReadOnlyList<IrAttr> Attrs(IReadOnlyList<IrAttr> attrs) => attrs.Select(a => a.Name switch
        {
            "marks" => a with { Args = a.Args.Select(x => x is string s ? Name(s) : x).ToList() },
            "carries" => a with { Args = a.Args.Select((x, i) => i == 1 && x is IReadOnlyList<string> l ? Names(l) : x).ToList() },
            "audience" => a with { Args = a.Args.Select((x, i) => (i == 1 || i == 3) && x is IReadOnlyList<string> l ? Names(l) : x).ToList() },
            _ => a,
        }).ToList();

        public IrBlock Block(IrBlock b) => b with { Statements = b.Statements.Select(Stmt).ToList() };

        private IrBlock? OptBlock(IrBlock? b) => b is null ? null : Block(b);

        private IrStmt Stmt(IrStmt s) => s switch
        {
            IrBlock b => Block(b),
            IrOrdered o => o with { Collect = Block(o.Collect) },
            IrOrderedBring ob => ob with { Key = Expr(ob.Key), Body = Block(ob.Body) },
            IrWeave w => w with { Source = Expr(w.Source), Record = Block(w.Record) },
            IrLet l => l with { Init = Opt(l.Init) },
            IrAssign a => a with { Target = Expr(a.Target), Value = Expr(a.Value) },
            IrIf i => i with { Cond = Expr(i.Cond), Then = Block(i.Then), Else = OptBlock(i.Else) },
            IrLoop lp => lp with
            {
                Cond = Opt(lp.Cond), Source = Opt(lp.Source), Count = Opt(lp.Count),
                Query = Query(lp.Query),
                Body = Block(lp.Body),
            },
            IrMatch m => m with
            {
                Subject = Expr(m.Subject),
                Arms = m.Arms.Select(a => a with { Body = Block(a.Body) }).ToList(),
                Else = OptBlock(m.Else),
            },
            IrReturn ret => ret with { Value = Opt(ret.Value) },
            IrExprStmt es => es with { Expr = Expr(es.Expr) },
            _ => s,   // IrBreak, IrContinue: nothing inside
        };

        private IrExpr? Opt(IrExpr? e) => e is null ? null : Expr(e);

        // A mark stands as an IrTypeNameExpr only in these calls' mark slots; a shape or an event of the same name
        // elsewhere (RULES 14e) is left alone.
        private IrExpr MarkArg(IrExpr e) => e switch
        {
            IrTypeNameExpr t => t with { Name = Name(t.Name) },
            IrUnary { Op: IrUnOp.Not, Operand: IrTypeNameExpr t } u => u with { Operand = t with { Name = Name(t.Name) } },
            _ => Expr(e),
        };

        public IrExpr Expr(IrExpr e) => e switch
        {
            // `mark e #M` / `unmark e #M`: the identity, then the mark.
            IrRuntimeCall { Name: "AddTag" or "RemoveTag" } rc when rc.Args.Count == 2
                => rc with { Args = new[] { Expr(rc.Args[0]), MarkArg(rc.Args[1]) } },
            // `x carries $S #M not #N`: the subject, then (name, isShape) pairs.
            IrRuntimeCall { Name: "Carries" } rc => rc with
            {
                Args = rc.Args.Select((x, i) =>
                    i == 0 ? Expr(x)
                    : i % 2 == 1 && rc.Args.ElementAtOrDefault(i + 1) is IrLiteral { Value: false } ? MarkArg(x)
                    : x).ToList(),
            },
            // `mute #M` / `unmute #M` (D20): the mark's name as a string.
            IrRuntimeCall { Name: "MuteMark" or "UnmuteMark" } rc when rc.Args is [IrLiteral { Value: string m } lit]
                => rc with { Args = new IrExpr[] { lit with { Value = Name(m) } } },
            IrRuntimeCall rc => rc with { Args = rc.Args.Select(Expr).ToList() },
            IrCall c => c with { Callee = Expr(c.Callee), Args = c.Args.Select(Expr).ToList() },
            IrFieldAccess fa => fa with { Receiver = Expr(fa.Receiver) },
            IrIndex ix => ix with { Receiver = Expr(ix.Receiver), Index = Expr(ix.Index) },
            IrBinary b => b with { Left = Expr(b.Left), Right = Expr(b.Right) },
            IrUnary u => u with { Operand = Expr(u.Operand) },
            IrStructInit si => si with { Fields = si.Fields.Select(f => (f.Field, Expr(f.Value))).ToList() },
            IrList l => l with { Items = l.Items.Select(Expr).ToList() },
            _ => e,
        };
    }
}
