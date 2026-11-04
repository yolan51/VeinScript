using System.Text;

namespace Vein.Compiler.Parsing;

/// A compact indented dump of the AST for `veinc ast` — the debugger for the parser (M2).
public static class AstPrinter
{
    public static string Print(CompilationUnit unit)
    {
        var sb = new StringBuilder();
        foreach (var a in unit.Apps) PrintDecl(sb, a, 0);
        foreach (var b in unit.Bundles) PrintDecl(sb, b, 0);
        return sb.ToString();
    }

    private static void PrintDecl(StringBuilder sb, Decl d, int ind)
    {
        string tag(string s) => (d.Exported ? "+" : "") + s;
        switch (d)
        {
            case BundleDecl b:
                Line(sb, ind, $"bundle {b.Name}{(b.Author is null ? "" : " by " + b.Author)}");
                foreach (var m in b.Members) PrintDecl(sb, m, ind + 1);
                break;
            case AppDecl app:
                Line(sb, ind, $"app {app.Name}");
                foreach (var l in app.Loads) Line(sb, ind + 1, LoadText(l));
                break;
            case StartDecl st:
                Line(sb, ind, StartText(st));
                break;
            case NeedDecl n: Line(sb, ind, $"need \"{n.Key}\"{(n.Alias is null ? "" : " as " + n.Alias)}"); break;
            case MarkDecl mk: Line(sb, ind, tag($"mark #{mk.Name}") + Doc(d)); break;
            case ShapeDecl s:
                Line(sb, ind, tag($"shape {s.Name}") + Doc(d));
                foreach (var m in s.Members)
                {
                    if (m is FieldDecl f) Line(sb, ind + 1, Field(f));
                    else if (m is EnumDecl e) Line(sb, ind + 1, $"enum {e.Name} {{ {string.Join(", ", e.Cases)} }}");
                }
                break;
            case TypeDecl t:
                Line(sb, ind, tag($"type {t.Name}") + Doc(d));
                foreach (var f in t.Fields) Line(sb, ind + 1, Field(f));
                break;
            case EventDecl ev:
                Line(sb, ind, tag($"event {ev.Name}") + Doc(d));
                foreach (var m in ev.Members) Line(sb, ind + 1, SigMember(m));
                break;
            case EnumDecl e: Line(sb, ind, $"enum {e.Name} {{ {string.Join(", ", e.Cases)} }}"); break;
            case BuilderDecl bl:
                Line(sb, ind, tag(bl.Loom is null ? $"builder {bl.Name}" : $"loom<{bl.Loom}> {bl.Name}") + Doc(d));
                foreach (var m in bl.Members) Line(sb, ind + 1, SigMember(m));
                break;
            case FormatDecl fm:
                Line(sb, ind, tag($"format {fm.Name}{(fm.Base is null ? "" : " from " + fm.Base)}") + Doc(d));
                foreach (var l in fm.Lines)
                    Line(sb, ind + 1, l.Columns is null ? $"{l.Word} \"{l.Text}\""
                        : "columns " + string.Join(", ", l.Columns.Select(c => c.Optional ? $"[{c.Name}]" : c.Name)));
                break;
            case FuncDecl fn:
                Line(sb, ind, tag($"{(fn.IsPure ? "SF" : "fn")} {fn.Name}({string.Join(", ", fn.Params.Select(p => p.Name + ": " + Type(p.Type)))}) return {(fn.Return is null ? "void" : Type(fn.Return))}"));
                PrintBlock(sb, fn.Body, ind + 1);
                break;
            case VarDecl v: Line(sb, ind, $"{(v.Mutable ? "var" : "let")} {v.Name}"); break;
            case ShardDecl sh:
                Line(sb, ind, tag($"shard {sh.Name}") + Doc(d));
                foreach (var m in sh.Members) PrintShardMember(sb, m, ind + 1);
                break;
            case ViewDecl vw:
                Line(sb, ind, tag($"ShardView {vw.Name}") + Doc(d));
                foreach (var m in vw.Members) PrintShardMember(sb, m, ind + 1);
                break;
            case BridgeDecl br:
                Line(sb, ind, tag($"bridge {br.Name}") + Doc(d));
                foreach (var m in br.Members) PrintShardMember(sb, m, ind + 1);
                break;
        }
    }

    private static void PrintShardMember(StringBuilder sb, Node m, int ind)
    {
        switch (m)
        {
            case ScheduleBlock sc:
                Line(sb, ind, ScheduleText(sc) + (sc.Bind is null ? "" : " as " + sc.Bind));
                PrintBlock(sb, sc.Body, ind + 1);
                break;
            case HearBlock hb:
                Line(sb, ind, $"hear {EventText(hb.EventPath, hb.Event)}{(hb.Settled ? " settled" : "")} as {hb.Bind}"
                    + (AudienceText(hb) is { Length: > 0 } aud ? " audience " + aud : ""));
                PrintBlock(sb, hb.Body, ind + 1);
                break;
            case Decl d: PrintDecl(sb, d, ind); break;
        }
    }

    private static void PrintBlock(StringBuilder sb, Block b, int ind)
    {
        foreach (var s in b.Statements) PrintStmt(sb, s, ind);
    }

    private static void PrintStmt(StringBuilder sb, Stmt s, int ind)
    {
        switch (s)
        {
            case Block b: PrintBlock(sb, b, ind); break;
            case LocalVarStmt lv: Line(sb, ind, $"{(lv.Decl.Mutable ? "var" : "let")} {lv.Decl.Name}{(lv.Decl.Init is null ? "" : " = " + Ex(lv.Decl.Init))}"); break;
            case IfStmt i:
                Line(sb, ind, $"if {Ex(i.Cond)}");
                PrintBlock(sb, i.Then, ind + 1);
                if (i.Else is IfStmt ei) { Line(sb, ind, "else"); PrintStmt(sb, ei, ind + 1); }
                else if (i.Else is Block eb) { Line(sb, ind, "else"); PrintBlock(sb, eb, ind + 1); }
                break;
            case WhileStmt w: Line(sb, ind, $"while {Ex(w.Cond)}"); PrintBlock(sb, w.Body, ind + 1); break;
            case TargetStmt t: Line(sb, ind, $"target {Ex(t.Source)} as {t.Bind}"); PrintBlock(sb, t.Body, ind + 1); break;
            case QueryStmt q: Line(sb, ind, $"target {string.Join(" ", q.Components.Select(c => "$" + c).Concat(q.Tags.Select(t => "#" + t)).Concat(q.Excluded.Select(t => "not #" + t)))}{(q.On is null ? "" : " on " + Ex(q.On))} as {q.Bind}"); PrintBlock(sb, q.Body, ind + 1); break;
            case RepeatStmt r: Line(sb, ind, $"repeat {Ex(r.Count)}{(r.Var is null ? "" : " as " + r.Var)}"); PrintBlock(sb, r.Body, ind + 1); break;
            case MatchStmt m:
                Line(sb, ind, $"match {Ex(m.Subject)}");
                foreach (var a in m.Arms) { Line(sb, ind + 1, $"when {(a.IsMark ? "#" : "")}{a.CaseName}"); PrintBlock(sb, a.Body, ind + 2); }
                if (m.Else is not null) { Line(sb, ind + 1, "else"); PrintBlock(sb, m.Else, ind + 2); }
                break;
            case ReturnStmt r: Line(sb, ind, $"return{(r.Value is null ? "" : " " + Ex(r.Value))}"); break;
            case BreakStmt: Line(sb, ind, "break"); break;
            case ContinueStmt: Line(sb, ind, "continue"); break;
            case AssignStmt a: Line(sb, ind, $"{Ex(a.Target)} {AsgOp(a.Op)} {Ex(a.Value)}"); break;
            case MarkStmt mk: Line(sb, ind, $"{(mk.Remove ? "unmark" : "mark")} {Ex(mk.Target)} #{mk.Mark}"); break;
            case EmitStmt em: Line(sb, ind, $"emit {EventText(em.EventPath, em.Event)} {{ {string.Join(", ", em.Fields.Select(f => f.Name + ": " + Ex(f.Value)).Append(em.FillRest ? "?" : null).Where(x => x is not null))} }}"); break;
            case DestroyStmt d: Line(sb, ind, $"destroy {Ex(d.Target)}"); break;
            case MuteStmt mu: Line(sb, ind, $"{(mu.Unmute ? "unmute" : "mute")} {(mu.ByMark ? "#" : "")}{mu.Shard}"); break;
            case MarkShardStmt ms: Line(sb, ind, $"{(ms.Remove ? "unmark" : "mark")} !{ms.Shard} #{ms.Mark}"); break;
            case AttachStmt at: Line(sb, ind, $"{(at.Remove ? "unattach" : "attach")} ${at.Shape}"); break;
            case ChanceStmt c: Line(sb, ind, $"chance {c.Probability:P0}"); PrintBlock(sb, c.Body, ind + 1); break;
            case BringStmt br: Line(sb, ind, $"bring {(br.Count is null ? "" : Ex(br.Count) + " ")}{br.Builder}({string.Join(", ", br.Args.Select(Ex).Append(br.FillRest ? "?" : null).Where(x => x is not null))})"); break;
            case CollectionStmt cs: Line(sb, ind, $"{Ex(cs.Target)}.{cs.Op.ToString().ToLowerInvariant()}({string.Join(", ", cs.Values.Select(Ex))})"); break;
            case WeaveStmt ws:
                Line(sb, ind, $"weave {ws.Loom}({string.Join(", ", ws.Args.Select(Ex))}){(ws.Bind is null ? "" : " as " + ws.Bind)}");
                break;
            case ExprStmt e: Line(sb, ind, Ex(e.Expr)); break;
        }
    }

    private static string SigMember(Node m) => m switch
    {
        FieldDecl f => $"{(f.IsVar ? "var " : "")}{f.Name}{(f.Type is null ? "" : ": " + Type(f.Type))}{(f.Fold is null ? "" : " folds " + f.Fold)}{(f.Default is null ? "" : " = " + Ex(f.Default))}",
        ShapeInclude si => $"${si.Shape}{(si.Field is null ? "" : "." + si.Field)}{(si.Default is null ? "" : " = " + Ex(si.Default))}",
        MarkMember mm => "mark " + string.Join(" ", mm.Marks.Select(m => "#" + m)),
        _ => m.GetType().Name
    };
    private static string Field(FieldDecl f) => $"{f.Name}: {Type(f.Type)}{(f.Fold is null ? "" : " folds " + f.Fold)}{(f.Default is null ? "" : " = " + Ex(f.Default))}";
    private static string Type(TypeRef? t) => t is null ? "infer" : t.Name + (t.Args.Count > 0 ? "<" + string.Join(", ", t.Args.Select(Type)) + ">" : "");

    private static string LoadText(AppLoad l)
    {
        if (!l.HasStart) return $"load \"{l.Path}\"";
        var parts = l.Overrides.Select(f => f.Name + ": " + Ex(f.Value)).Append(l.Fill ? "?" : null).Where(x => x is not null);
        return $"load \"{l.Path}\" start {{ {string.Join(", ", parts)} }}";
    }

    private static string StartText(StartDecl st) =>
        $"start {EventText(st.EventPath, st.Event)} {{ {string.Join(", ", st.Fields.Select(f => f.Name + ": " + Ex(f.Value)).Append(st.FillRest ? "?" : null).Where(x => x is not null))} }}";

    private static string ScheduleText(ScheduleBlock sc) => sc.Kind switch
    {
        ScheduleKind.Tick => "each tick",
        ScheduleKind.Frame => "each frame",
        ScheduleKind.Once => "run once",
        ScheduleKind.Every => "every " + (sc.IntervalSeconds ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => "settled"
    };

    /// `@Event` (bare) or `*Author.Bundle.@Event` (qualified).
    public static string EventText(IReadOnlyList<string> path, string name) =>
        path.Count == 0 ? "@" + name : "*" + string.Join(".", path) + ".@" + name;

    /// A `hear`'s `audience` entries as written: required, then `not` ones, then shards (D19). Empty
    /// when it has none — which keeps every pre-D19 rendering exactly as it was.
    public static string AudienceText(HearBlock hb) => string.Join(" ",
        hb.AudienceShapes.Select(x => "$" + x)
            .Concat(hb.AudienceMarks.Select(x => "#" + x))
            .Concat(hb.ExcludedShapes.Select(x => "not $" + x))
            .Concat(hb.ExcludedMarks.Select(x => "not #" + x))
            .Concat(hb.AudienceShards.Select(a => (a.Exclude ? "not " : "") +
                (a.Path.Count == 0 ? "!" : "*" + string.Join(".", a.Path) + ".!") + a.Name)));

    /// `*Author.Bundle.Publicator.@Event` canonical text.
    public static string StarText(StarRefExpr sr)
    {
        string sig = sr.Sigil switch { MemberSigil.Event => "@", MemberSigil.Shape => "$", MemberSigil.Mark => "#", _ => "" };
        return "*" + string.Join(".", sr.Path) + "." + sig + sr.Member;
    }
    private static string Doc(Decl d) => d.Doc is null ? "" : $"   // {d.Doc}";

    private static string AsgOp(AssignOp o) => o switch
    {
        AssignOp.Assign => "=", AssignOp.PlusEq => "+=", AssignOp.MinusEq => "-=",
        AssignOp.StarEq => "*=", _ => "/="
    };

    internal static string Ex(Expr e) => e switch
    {
        LiteralExpr l => l.Kind == LiteralKind.String ? $"\"{l.Value}\"" : $"{l.Value}",
        NameExpr n => n.Name,
        DefaultArgExpr => "base",
        EntityExpr => "Entity",
        StarRefExpr sr => StarText(sr),
        ShapeRefExpr sr => $"${sr.Name}",
        EventRefExpr er => $"@{er.Name}",
        MarkRefExpr mr => $"#{mr.Name}",
        MemberExpr m => $"{Ex(m.Receiver)}.{(m.Collection ? "~" : "")}{m.Name}",
        HasExpr h => $"({Ex(h.Collection)} has {Ex(h.Value)})",
        ShardSettingExpr s => $"!{s.Shard}.{s.Name}",
        ToTextExpr tt => $"toText{(tt.Format is null ? "" : "<" + tt.Format + ">")}({tt.Loom})",
        IndexExpr ix => $"{Ex(ix.Receiver)}[{Ex(ix.Index)}]",
        CallExpr c => $"{Ex(c.Callee)}({string.Join(", ", c.Args.Select(Ex))})",
        BinaryExpr b => $"({b.Op} {Ex(b.Left)} {Ex(b.Right)})",
        UnaryExpr u => $"({u.Op} {Ex(u.Operand)})",
        CarriesExpr c => $"({Ex(c.Subject)} carries {string.Join(" ", c.Terms.Select(t => (t.Excluded ? "not " : "") + (t.IsShape ? "$" : "#") + t.Name))})",
        StructLitExpr sl => $"{sl.TypeName} {{ {string.Join(", ", sl.Fields.Select(f => f.Name + ": " + Ex(f.Value)))} }}",
        ListLitExpr li => $"[{string.Join(", ", li.Items.Select(Ex))}]",
        _ => e.GetType().Name
    };

    private static void Line(StringBuilder sb, int ind, string text) => sb.AppendLine(new string(' ', ind * 2) + text);
}
