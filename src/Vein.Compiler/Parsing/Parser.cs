using System.Globalization;
using Vein.Compiler.Diagnostics;
using Vein.Compiler.Lexing;

namespace Vein.Compiler.Parsing;

/// Recursive-descent parser: tokens -> AST. One method per production in docs/LANGUAGE.md §7.
/// Text is only one way to author IOP definitions; the AST it produces is the same structure the
/// registry stores. Kept intentionally lean.
public sealed class Parser
{
    private readonly IReadOnlyList<Token> _t;
    private readonly DiagnosticBag _diag;
    private int _i;

    private sealed class ParseError : Exception { }

    public Parser(IReadOnlyList<Token> tokens, DiagnosticBag diagnostics)
    {
        _t = tokens;
        _diag = diagnostics;
    }

    private Token Cur => _t[_i];
    private Token Peek(int n = 1) => _t[Math.Min(_i + n, _t.Count - 1)];
    private bool AtEnd => Cur.Kind == TokenKind.EndOfFile;
    private SourceSpan Here => Cur.Span;

    private Token Advance() => _t[_i++];
    private bool Check(TokenKind k) => Cur.Kind == k;
    private bool Match(TokenKind k) { if (Check(k)) { _i++; return true; } return false; }

    private Token Expect(TokenKind k, string what)
    {
        if (Check(k)) return Advance();
        // A RESERVED WORD WHERE A NAME GOES — `var count = 0`, `fn twice(from: int)`, `hear @E as to`. That was
        // VS0100 "Expected name, found KwCount 'count'", which never said the word is reserved, and the
        // ParseError abandoned the whole declaration around it: the shard's own `}` then closed the bundle, and
        // what followed was "Expected 'bundle' or 'app'". Vein Cards met eleven such words (VEIN_REPORT #11).
        // The word is taken AS the name, so the parse goes on as the author meant it and this is the only
        // error. It is still an error: no program that was rejected is accepted now.
        if (k == TokenKind.Ident && IsReservedWord(Cur.Kind)) return ReservedName(false);
        _diag.Error("VS0100", $"Expected {what}, found {Cur.Kind} '{Cur.Text}'.", Here);
        throw new ParseError();
    }

    private static bool IsKeyword(TokenKind k) => k >= TokenKind.KwAnd && k <= TokenKind.KwShardView;

    /// Every word the lexer reserves: `IsKeyword`'s range and `Entity`, `Index` and `app` after it.
    private static bool IsReservedWord(TokenKind k) => k >= TokenKind.KwAnd && k <= TokenKind.KwApp;

    /// A name position (member after '.', a field name, a struct-field name) accepts an identifier
    /// OR any keyword spelled as text — so common words like `from`, `class`, `count`, `to` can be
    /// field/member names without colliding with keywords.
    private Token ExpectName(string what)
    {
        if (Check(TokenKind.Ident) || IsKeyword(Cur.Kind)) return Advance();
        if (IsReservedWord(Cur.Kind)) return ReservedName(false);     // `Entity`, `Index`, `app`: not names here either
        _diag.Error("VS0100", $"Expected {what}, found {Cur.Kind} '{Cur.Text}'.", Here);
        throw new ParseError();
    }

    /// VS0396 at the reserved word under the cursor, which is then taken as the name it was written as.
    private Token ReservedName(bool called)
    {
        _diag.Error("VS0396", ReservedMessage(Cur.Text, called), Here);
        return Advance();
    }

    private static string ReservedMessage(string word, bool called)
    {
        string why = word switch
        {
            "count" when called => " — the number of items in a list is `len(xs)`",
            "base" => " — as a `bring` argument or a field's value it stands for the declared default",
            _ => "",
        };
        return $"`{word}` is reserved in VeinScript{why}; name it differently, e.g. `{InsteadOf[word]}`.";
    }

    /// What to call it instead, for every word the lexer reserves. A suggestion that was itself reserved would
    /// send the reader round in a circle, so SilentDeclarationTests compiles each one in place of its word.
    private static readonly Dictionary<string, string> InsteadOf = new(StringComparer.Ordinal)
    {
        ["and"] = "both", ["as"] = "alias", ["attach"] = "attached", ["audience"] = "listeners",
        ["builder"] = "maker", ["bridge"] = "link", ["bring"] = "brought", ["bundle"] = "pack",
        ["by"] = "who", ["chance"] = "odds", ["count"] = "total", ["destroy"] = "doomed",
        ["each"] = "item", ["else"] = "otherwise", ["emit"] = "emitted", ["event"] = "ev",
        ["false"] = "off", ["folds"] = "folded", ["from"] = "source", ["hear"] = "heard",
        ["let"] = "value", ["map"] = "lookup", ["mark"] = "tag", ["mute"] = "muted",
        ["not"] = "negated", ["on"] = "enabled", ["or"] = "either", ["publicator"] = "api",
        ["return"] = "result", ["settled"] = "done", ["SF"] = "sf", ["shape"] = "form",
        ["shard"] = "piece", ["shared"] = "common", ["start"] = "begin", ["sync"] = "synced",
        ["target"] = "goal", ["tick"] = "ticks", ["to"] = "dest", ["transform"] = "change",
        ["true"] = "yes", ["unattach"] = "detached", ["unmark"] = "unmarked", ["unmute"] = "unmuted",
        ["use"] = "usage", ["need"] = "needed", ["var"] = "variable", ["when"] = "moment",
        ["fn"] = "func", ["type"] = "kind", ["enum"] = "kinds", ["if"] = "cond",
        ["while"] = "looping", ["repeat"] = "times", ["break"] = "pause", ["continue"] = "resume",
        ["match"] = "game", ["ShardView"] = "view", ["Entity"] = "entity", ["app"] = "application",
        ["Index"] = "index", ["base"] = "baseValue", ["do"] = "todo", ["tune"] = "setting",
        ["weave"] = "woven", ["loom"] = "weaver", ["format"] = "layout",
    };

    /// Words that BEGIN something — a statement, a declaration, a branch. One of these where a value goes is
    /// nearly always that construct in the wrong place (an `else` a newline orphaned, RULES 2b; `let x = if …`),
    /// so it stays VS0104 there, and is read as a misused name only when what follows can only follow a value.
    private static readonly HashSet<TokenKind> Leading = new()
    {
        TokenKind.KwAnd, TokenKind.KwOr, TokenKind.KwAs, TokenKind.KwElse, TokenKind.KwWhen, TokenKind.KwIf,
        TokenKind.KwWhile, TokenKind.KwRepeat, TokenKind.KwMatch, TokenKind.KwDo, TokenKind.KwFn, TokenKind.KwSf,
        TokenKind.KwReturn, TokenKind.KwBreak, TokenKind.KwContinue, TokenKind.KwLet, TokenKind.KwVar,
        TokenKind.KwEmit, TokenKind.KwHear, TokenKind.KwBring, TokenKind.KwWeave, TokenKind.KwAttach,
        TokenKind.KwUnattach, TokenKind.KwDestroy, TokenKind.KwUnmark, TokenKind.KwMute, TokenKind.KwUnmute,
        TokenKind.KwChance, TokenKind.KwEnum, TokenKind.KwBundle, TokenKind.KwApp, TokenKind.KwPublicator,
        TokenKind.KwShard, TokenKind.KwShardView, TokenKind.KwBridge, TokenKind.KwBuilder, TokenKind.KwLoom,
    };

    /// A token that can only come AFTER a value: an operator, a member `.`, a closing bracket, a separator.
    private static bool FollowsValue(TokenKind k) => k is
        TokenKind.Dot or TokenKind.Assign or TokenKind.PlusEq or TokenKind.MinusEq or TokenKind.StarEq or
        TokenKind.SlashEq or TokenKind.RParen or TokenKind.RBracket or TokenKind.Comma or TokenKind.Plus or
        TokenKind.Star or TokenKind.Slash or TokenKind.Mod or TokenKind.Eq or TokenKind.Lt or TokenKind.Gt or
        TokenKind.Le or TokenKind.Ge;

    /// A reserved word that reads, here, as a NAME someone chose.
    private bool ReservedAsName() =>
        IsReservedWord(Cur.Kind) && (!Leading.Contains(Cur.Kind) || FollowsValue(Peek(1).Kind));

    /// Skip virtual newline terminators (and stray ones between members).
    private void SkipTerms() { while (Check(TokenKind.Term)) _i++; }

    // ---- entry ----------------------------------------------------------

    public CompilationUnit ParseUnit()
    {
        var start = Here;
        var bundles = new List<BundleDecl>();
        var apps = new List<AppDecl>();
        SkipTerms();
        while (!AtEnd)
        {
            int before = _i;
            try
            {
                if (Check(TokenKind.KwBundle)) bundles.Add(ParseBundle());
                else if (Check(TokenKind.KwApp)) apps.Add(ParseApp());
                else { _diag.Error("VS0101", $"Expected 'bundle' or 'app', found '{Cur.Text}'.", Here); Synchronize(); }
            }
            catch (ParseError) { Synchronize(); }

            // Guarantee progress; never hang on bad input. The same guard the member and statement loops
            // carry, and it was missing here — `Synchronize` RETURNS WITHOUT ADVANCING when it lands on a
            // declaration keyword, which is the common case: a parse error inside one shard leaves the
            // next `shard` at top level, where it is neither `bundle` nor `app`. VS0101 was then reported
            // against the same token forever, and the run died on memory rather than on the error it had
            // already found. Nine lines were enough to reproduce it.
            if (_i == before && !AtEnd) Advance();
            SkipTerms();
        }
        return new CompilationUnit(bundles, start) { Apps = apps };
    }

    /// A bundle FRAGMENT — the declarations in a `publicators/` or `shards/` file, with no `bundle`
    /// wrapper. The folder it lives in says which bundle it joins and whether it is API (`exported: true`,
    /// so `shared("…")` is meaningful) or behaviour. Merged by BundleLoader.
    public List<Decl> ParseFragment(bool exported)
    {
        var members = ParseDeclList(exported, TokenKind.EndOfFile);
        members.AddRange(TakeMarkPaths());
        return members;
    }

    /// Every `*path.#Mark` read since the last bundle or fragment, handed to it as members (QualifiedMarkUse).
    private readonly List<QualifiedMarkUse> _markPaths = new();

    private List<QualifiedMarkUse> TakeMarkPaths()
    {
        var taken = _markPaths.ToList();
        _markPaths.Clear();
        return taken;
    }

    /// A mark at the cursor: `#Frozen`, or `*you.Bank.Talk.#Frozen` — another bundle's shared mark, named in
    /// full. Only looks; MarkName reads it.
    private bool AtMark(int at = 0)
    {
        if (Peek(at).Kind == TokenKind.MarkRef) return true;
        if (Peek(at).Kind != TokenKind.Star) return false;
        for (int k = at + 1; ; k += 2)
        {
            var seg = Peek(k).Kind;
            if (!(seg == TokenKind.Ident || IsKeyword(seg)) || Peek(k + 1).Kind != TokenKind.Dot) return false;
            if (Peek(k + 2).Kind == TokenKind.MarkRef) return true;
        }
    }

    /// Read the mark AtMark saw and give back its bare name. A qualified one is remembered for Lower,
    /// which checks that the bundle shares it.
    private Token MarkName()
    {
        if (!Check(TokenKind.Star)) return Expect(TokenKind.MarkRef, "#Mark");
        var s = Here;
        Advance();
        var path = new List<string>();
        while (!Check(TokenKind.MarkRef))
        {
            path.Add(ExpectName("qualified path after '*'").Text);
            Expect(TokenKind.Dot, "'.'");
        }
        var mark = Advance();
        _markPaths.Add(new QualifiedMarkUse(path, mark.Text, s));
        return mark;
    }

    private BundleDecl ParseBundle()
    {
        var start = Here;
        Expect(TokenKind.KwBundle, "'bundle'");
        string name = Expect(TokenKind.Ident, "bundle name").Text;
        // Optional author/pseudo: `bundle Combat by yolan` — the root of its qualified name.
        string? author = Match(TokenKind.KwBy) ? ExpectName("author").Text : null;
        Expect(TokenKind.LBrace, "'{'");
        var members = ParseDeclList(exported: false, until: TokenKind.RBrace);
        Expect(TokenKind.RBrace, "'}'");
        members.AddRange(TakeMarkPaths());
        return new BundleDecl(name, members, start) { Author = author };
    }

    /// `app N { load "path" … }` — the loaded-bundle set. No entry point (IOP is reactive).
    private AppDecl ParseApp()
    {
        var start = Here;
        Expect(TokenKind.KwApp, "'app'");
        string name = Expect(TokenKind.Ident, "app name").Text;
        Expect(TokenKind.LBrace, "'{'");
        var loads = new List<AppLoad>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            // `load` is a contextual keyword inside the app body. An app has no boot event of its own —
            // it composes bundles; each bundle's own `start` is its entry point.
            if ((Check(TokenKind.Ident) || IsKeyword(Cur.Kind)) && Cur.Text == "load")
            {
                var ls = Here;
                Advance();
                string p = Expect(TokenKind.String, "a file path string after 'load'").Value as string ?? "";
                // Optional `start { … }` / `start ?` override of the loaded bundle's start payload.
                var fields = new List<FieldInit>();
                bool fill = false;
                bool hasStart = Check(TokenKind.KwStart) && Peek(1).Kind != TokenKind.EventRef;
                if (hasStart) { Advance(); (fields, fill) = ParseEmitBody(); }
                loads.Add(new AppLoad(p, fields, fill, hasStart, ls) { FillAt = fill ? _fillAt : null });
            }
            else { _diag.Error("VS0106", $"Expected 'load', found '{Cur.Text}'.", Here); Advance(); }
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return new AppDecl(name, loads, start);
    }

    /// Parse declarations until `until`. Handles `shared("doc")` prefixes and `publicator` groups.
    private List<Decl> ParseDeclList(bool exported, TokenKind until)
    {
        var members = new List<Decl>();
        SkipTerms();
        while (!Check(until) && !AtEnd)
        {
            int before = _i;
            try
            {
                var docStart = Here;
                string? doc = TryParseDoc();   // non-null ⟺ a `shared("…")` annotation ⇒ cross-bundle public
                bool keyed = _docKeyed;        // `keyed("…")` instead (D37): shared to READ, given only by its secret
                // `shared` is only meaningful inside a publicator (a bundle's public grouping); reject it
                // elsewhere so "what's shared across bundles" is always chosen there.
                if (doc is not null && !exported)
                    _diag.Error("VS0107", $"`{(keyed ? "keyed" : "shared")}(\"…\")` is only valid inside a `publicator`.", docStart);
                var d = ParseDecl(exported);
                if (keyed && d is not null and not MarkDecl)
                {
                    _diag.Error("VS0430", "`keyed(\"…\")` makes a MARK that only its secret gives (D37) — it goes on a " +
                        "`mark`. A shape, an event or a builder is shared with `shared(\"…\")`.", docStart);
                    keyed = false;
                }
                if (d is not null && keyed) d = d with { Keyed = true };
                if (d is not null)
                {
                    // A `shard` is bundle BEHAVIOUR — it comes with the bundle and runs when the bundle is
                    // loaded; it is never part of a publicator's cross-bundle API (which holds shared
                    // shapes/events/builders). So a shard belongs at the bundle level, not in a publicator.
                    // …unless it is SHARED: then it is a TEMPLATE (D27), inert until a bundle writes `shard X from *…!Name`.
                    if (d is ShardDecl && exported && doc is null)
                        _diag.Error("VS0108", "a `shard` is bundle behaviour — declare it at the bundle level, not inside a `publicator`. " +
                            "To offer it to other bundles as a template, give it a `shared(\"…\")`: it then runs only where one writes `shard X from *…!Name`.", d.Span);
                    members.Add(d with { Doc = doc ?? d.Doc, Exported = exported || d.Exported, Shared = (doc is not null && exported) || d.Shared });
                }
            }
            catch (ParseError) { Synchronize(); }
            if (_i == before && !AtEnd) Advance();          // guarantee progress; never hang on bad input
            SkipTerms();
        }
        return members;
    }

    /// <summary>
    /// The longest a `shared("…")` doc may be before it stops being a label and starts being an essay.
    /// </summary>
    /// <remarks>
    /// <b>MEASURED, NOT PICKED.</b> Across the 210 `shared` docs in `stdlib/` and `samples/` the median
    /// is 45 characters, the 95th percentile is 90, and the longest is 148. 160 is therefore above
    /// everything anybody has actually needed to write, while a paragraph — 300 and up — is refused.
    /// A tighter 120 would have flagged three existing docs that are each doing honest work.
    ///
    /// The doc has to stay short because of where it is READ: a completion row, one line, beside forty
    /// others. Anything past ~80 is already trimmed there, and the reader gets an ellipsis instead of
    /// the sentence the author meant them to see.
    /// </remarks>
    private const int MaxDocLength = 160;

    /// Whether the doc TryParseDoc just read was `keyed("…")` rather than `shared("…")`.
    private bool _docKeyed;

    private string? TryParseDoc()
    {
        // `keyed` is not a keyword: a word only when `(` and a string follow, so a program may still name a
        // variable `keyed`.
        _docKeyed = Cur.Kind == TokenKind.Ident && Cur.Text == "keyed"
                    && Peek(1).Kind == TokenKind.LParen && Peek(2).Kind == TokenKind.String;
        if (!Check(TokenKind.KwShared) && !_docKeyed) return null;
        Advance();
        Expect(TokenKind.LParen, "'('");
        var token = Expect(TokenKind.String, "doc string");
        string doc = token.Text;

        // A PARAGRAPH IS NOT A LABEL. `shared("…")` names what a thing is FOR, and it is shown in a
        // completion row beside dozens of others — so length is not a style preference here, it is
        // whether the next person can read the list at all. The long explanation has a home already:
        // a `//` comment above the declaration, which is where every long one in this codebase lives
        // and which nothing truncates.
        //
        // A WARNING, not an error. The doc is correct prose that happens to be long; refusing to
        // compile a program over the size of a comment would be the tail wagging the dog, and it would
        // break an existing bundle on upgrade rather than telling its author to trim it.
        if (doc.Length > MaxDocLength)
            _diag.Warning("VS0243",
                $"This `shared(\"…\")` is {doc.Length} characters; {MaxDocLength} is the most that reads " +
                "as a label. It is shown in a completion row beside dozens of others and is trimmed " +
                "there, so the end of it is never read. Keep the sentence that says what this IS, and " +
                "put the explanation in a `//` comment above the declaration.",
                token.Span);

        Expect(TokenKind.RParen, "')'");
        SkipTerms();
        return doc;
    }

    private Decl? ParseDecl(bool exported)
    {
        switch (Cur.Kind)
        {
            case TokenKind.KwNeed: return ParseNeed();
            case TokenKind.KwUse: return ParseUse();
            case TokenKind.KwPublicator: return ParsePublicator();
            case TokenKind.KwShape: return ParseShape();
            case TokenKind.KwMark: return ParseMarkDecl();
            case TokenKind.KwType: return ParseType();
            case TokenKind.KwEvent: return ParseEvent();
            case TokenKind.KwShard: return ParseShard();
            case TokenKind.KwShardView: return ParseView();
            case TokenKind.KwBridge: return ParseBridge();
            case TokenKind.KwSf: return ParseFunc();
            case TokenKind.KwFn: return ParseFunc();
            case TokenKind.KwBuilder: return ParseBuilder();
            case TokenKind.KwLoom: return ParseLoom();       // D23
            case TokenKind.KwFormat: return ParseFormat();   // D23
            case TokenKind.KwLet: return ParseVar(mutable: false);
            case TokenKind.KwVar: return ParseVar(mutable: true);
            case TokenKind.KwStart: return ParseStart();   // bundle-level boot event
            // D33: `order @E { … }`. Contextual — `order` stays a name everywhere an event does not follow it.
            case TokenKind.Ident when Cur.Text == "order" && Peek(1).Kind is TokenKind.EventRef or TokenKind.Star:
                return ParseOrder();
            case TokenKind.KwTune:
                _diag.Error("VS0355", "`tune(\"…\")` marks a SETTING, which is a `var` or `let` inside a shard, ShardView or bridge — not a bundle-level declaration.", Here);
                ParseTunedVar();
                return null;
            default:
                _diag.Error("VS0102", $"Unexpected '{Cur.Text}' at declaration level.", Here);
                throw new ParseError();
        }
    }

    /// `need "Author.Bundle" [as Alias]`.
    ///
    /// A STRING rather than a bare path, because `Author.Bundle` is one name and a dotted identifier
    /// sequence would read as a member access. It is also what lets the author be required: the old
    /// `use Console` had nowhere to put one.
    private NeedDecl ParseNeed()
    {
        var s = Here; Advance();

        var tok = Expect(TokenKind.String, "a quoted \"Author.Bundle\" after 'need'");
        string text = tok.Value as string ?? "";
        string? alias = Match(TokenKind.KwAs) ? Expect(TokenKind.Ident, "alias").Text : null;

        int dot = text.IndexOf('.');
        if (dot <= 0 || dot == text.Length - 1)
        {
            _diag.Error("VS0339",
                $"`need \"{text}\"` is missing the author. A bundle is named `Author.Bundle` — the author " +
                "is the `by` line in its declaration, and naming it is what tells two authors' bundles of " +
                "the same name apart. Write `need \"Vein.Console\"`, not `need \"Console\"`.", tok.Span);
            return new NeedDecl(null, text, alias, s) { Malformed = true };
        }

        return new NeedDecl(text[..dot], text[(dot + 1)..], alias, s);
    }

    /// The retired `use N [as M]`. Still PARSED, so the migration reads as one diagnostic pointing at the
    /// replacement rather than a cascade of syntax errors — and so `Lower`, which has the bundle index,
    /// can name the author the writer meant.
    private NeedDecl ParseUse()
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.Ident, "bundle name").Text;
        string? alias = Match(TokenKind.KwAs) ? Expect(TokenKind.Ident, "alias").Text : null;
        return new NeedDecl(null, name, alias, s);
    }

    private PublicatorDecl ParsePublicator()
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.Ident, "publicator name").Text;
        Expect(TokenKind.LBrace, "'{'");
        var members = ParseDeclList(exported: true, until: TokenKind.RBrace);
        Expect(TokenKind.RBrace, "'}'");
        return new PublicatorDecl(name, members, s);
    }

    /// `mark #Enemy` — a mark declared rather than merely typed. No body: a mark has no fields.
    ///
    /// Unambiguous with the `mark e #T` STATEMENT because statements never appear at declaration level;
    /// `mark` there was a VS0102 until now.
    private MarkDecl ParseMarkDecl()
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.MarkRef, "#MarkName").Text;
        return new MarkDecl(name, s);
    }

    private ShapeDecl ParseShape()
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.ShapeRef, "$ShapeName").Text;
        Expect(TokenKind.LBrace, "'{'");
        var members = new List<Node>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            if (Check(TokenKind.KwEnum)) members.Add(ParseEnum());
            // `#CameraFollow` — a mark that comes WITH the shape. Carrying the shape is what wearing
            // this mark means, so the two arrive in the same commit and no adoption shard is needed to
            // put them together (RULES 15c). Both spellings parse: bare `#A, #B` among the fields, and
            // `mark #A #B` for a body that reads like a builder's.
            else if (Check(TokenKind.MarkRef) || Check(TokenKind.KwMark))
            {
                var s2 = Here;
                Match(TokenKind.KwMark);
                var marks = new List<string>();
                while (Check(TokenKind.MarkRef)) { marks.Add(Advance().Text); Match(TokenKind.Comma); }
                if (marks.Count == 0)
                    _diag.Error("VS0100", $"Expected a #Mark after `mark`, found {Cur.Kind} '{Cur.Text}'.", Here);
                else members.Add(new MarkMember(marks, s2));
            }
            // A SHAPE CANNOT INCLUDE A SHAPE (RULES 15b), and the parse error for trying said nothing of
            // the kind. Builders and events can — `event @KeyDown { $Key }` is in stdlib/Input.vein —
            // so `shape $Ticking { *Vein.Time.Clock.$Clock }` looks like it should work, fails on the
            // `*` or the `$` with "Expected field name", and leaves the rule to be discovered by
            // trying the other spelling too. The include belongs one level out, in the builder.
            else if (Check(TokenKind.ShapeRef) || Check(TokenKind.Star))
            {
                _diag.Error("VS0007",
                    "A shape cannot include a shape — a shape body takes fields (RULES 15b). Put the " +
                    "include in the builder or event that carries this shape instead: " +
                    "`builder Thing { $Position  *Vein.Time.Clock.$Clock  mark #Thing }`.",
                    Here);
                // Skip the include so the shape's remaining fields still parse.
                while (!Check(TokenKind.Term) && !Check(TokenKind.Comma) && !Check(TokenKind.RBrace) && !AtEnd) Advance();
                Match(TokenKind.Comma);
            }
            else { members.Add(ParseField()); Match(TokenKind.Comma); }   // comma- or newline-separated
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return new ShapeDecl(name, members, s);
    }

    private TypeDecl ParseType()
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.Ident, "type name").Text;
        Expect(TokenKind.LBrace, "'{'");
        var fields = ParseFieldList();
        Expect(TokenKind.RBrace, "'}'");
        return new TypeDecl(name, fields, s);
    }

    private EventDecl ParseEvent()
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.EventRef, "@EventName").Text;
        return new EventDecl(name, ParseSigBody(), s);
    }

    /// The shared `{ members }` body of an event/builder: fields, vars, and `$Shape` includes,
    /// separated by whitespace / newline / optional comma. `=` marks a member optional.
    private List<Node> ParseSigBody()
    {
        Expect(TokenKind.LBrace, "'{'");
        var members = new List<Node>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            if (ParseSigMember() is { } member) members.Add(member);
            Match(TokenKind.Comma);
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return members;
    }

    private Node? ParseSigMember()
    {
        var s = Here;
        // a310032 wrote the text syntax INSIDE a builder (`weave as "…"`, `weave h by "+" into …`). It moved
        // out: the syntax is a `format`, the shapes a `loom<Format>` (D23). Read the line, say where it went.
        if (Check(TokenKind.KwWeave))
        {
            _diag.Error("VS0369", "`weave` inside a builder is the old spelling. Move the text syntax to a `format Name { … }` " +
                "(a file formats/<Name>.vein) and the shapes to a `loom<Name> X { … }` — then `weave X(text)`.", s);
            SkipRestOfMember();
            return null;
        }
        // `mark #A #B` — the marks the identity this builder builds will wear. No target: inside a
        // template the target is the identity being built. Its presence is also what tells `bring` this
        // builder constructs an identity rather than emitting a fragment or an event.
        if (Match(TokenKind.KwMark))
        {
            var marks = new List<string>();
            while (Check(TokenKind.MarkRef)) marks.Add(Advance().Text);
            if (marks.Count == 0)
                _diag.Error("VS0100", $"Expected a #Mark after `mark`, found {Cur.Kind} '{Cur.Text}'.", Here);
            return new MarkMember(marks, s);
        }
        if (Check(TokenKind.ShapeRef))                                   // $Shape or $Shape.field
        {
            string shape = Advance().Text;
            string? field = Match(TokenKind.Dot) ? ExpectName("field name").Text : null;
            Expr? sd = Match(TokenKind.Assign) ? ParseExpr() : null;
            return new ShapeInclude(shape, field, sd, s);
        }
        // `*Author.Bundle.Publicator.$Shape[.field]` — reuse a SHARED shape from another bundle as a
        // field group. Same qualified form as `emit`/`hear`/`bring`; only `shared` shapes resolve.
        if (Check(TokenKind.Star)) return ParseQualifiedShapeInclude();
        if (Match(TokenKind.Tilde)) return ParseCollectionField(s);       // D24: a collection in an event/builder
        bool isVar = Match(TokenKind.KwVar);                             // optional `var`
        string name = ExpectName("member name").Text;
        TypeRef? type = Match(TokenKind.Colon) ? ParseTypeRef() : null;  // type optional (inferred)
        string? fold = Match(TokenKind.KwFolds) ? ExpectReducer() : null;
        Expr? def = Match(TokenKind.Assign) ? ParseExpr() : null;        // `=` ⇒ defaulted
        return new FieldDecl(name, type, fold, def, s) { IsVar = isVar };
    }

    private EnumDecl ParseEnum()
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.Ident, "enum name").Text;
        Expect(TokenKind.LBrace, "'{'");
        var cases = new List<string> { Expect(TokenKind.Ident, "enum case").Text };
        while (Match(TokenKind.Comma)) { SkipTerms(); cases.Add(Expect(TokenKind.Ident, "enum case").Text); }
        SkipTerms();
        Expect(TokenKind.RBrace, "'}'");
        return new EnumDecl(name, cases, s);
    }

    private List<FieldDecl> ParseFieldList()
    {
        var fields = new List<FieldDecl>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            fields.Add(ParseField());
            if (!Match(TokenKind.Comma)) { /* newline-separated ok */ }
            SkipTerms();
        }
        return fields;
    }

    /// `~<list> peers: Entity`, `~<set> members: Entity`, `~<ring 20> lines: string` (D24). The `~` has been
    /// read. The field becomes `list<Element>` with the default `[]` — so bring, weave and the IR handle it
    /// as the list it is — and keeps its kind and element type in `Collection`.
    private FieldDecl ParseCollectionField(SourceSpan s)
    {
        Expect(TokenKind.Lt, "'<' and a collection kind (`~<list>`, `~<set>`, `~<ring 20>`)");
        string kind = ExpectName("a collection kind: list, set or ring").Text;
        int size = 0;
        if (Check(TokenKind.Int)) size = (int)Convert.ToInt64(Advance().Value);
        Expect(TokenKind.Gt, "'>'");
        string name = ExpectName("the collection's field name").Text;
        Expect(TokenKind.Colon, "':' and the element type (`~<list> peers: Entity`)");
        if (kind == "map")
        {
            // `~<map> scores: string | int` — the key type, then the value type.
            var (key, keyCarries, keyOwns) = ParseCollectionElement();
            if (keyOwns) _diag.Error("VS0374", "`owns` goes on a map's VALUE — `~<map> slots: string | owns $Item`.", s);
            Expect(TokenKind.Pipe, "'|' and the value type (`~<map> scores: string | int`)");
            var (value, valueCarries, owns) = ParseCollectionElement();
            Expr? mdef = Match(TokenKind.Assign) ? ParseExpr() : null;
            return new FieldDecl(name, new TypeRef("map", new[] { key, value }, false, key.Span), null, mdef, s)
            {
                Collection = new CollectionSpec(kind, size, value.Name, valueCarries, owns) { Key = key.Name, KeyCarries = keyCarries },
            };
        }
        var (element, carries, owned) = ParseCollectionElement();
        Expr? def = Match(TokenKind.Assign) ? ParseExpr() : null;
        return new FieldDecl(name, new TypeRef("list", new[] { element }, false, element.Span), null,
                             def ?? new ListLitExpr(Array.Empty<Expr>(), s), s)
        {
            Collection = new CollectionSpec(kind, size, element.Name, carries, owned),
        };
    }

    /// A collection's element type: `int`, `Entity`, `owns $Item` (D24). A `$Shape` element is an identity
    /// that must carry the shape — Entity, with the shape kept in Carries. `owns` is a word only here.
    private (TypeRef Type, string? Carries, bool Owns) ParseCollectionElement()
    {
        bool owns = Cur.Kind == TokenKind.Ident && Cur.Text == "owns"
                    && Peek(1).Kind is TokenKind.ShapeRef or TokenKind.Ident or TokenKind.KwEntity;
        if (owns) Advance();
        if (Check(TokenKind.ShapeRef))
        {
            var t = Advance();
            NotNullable("$" + t.Text);
            return (new TypeRef("Entity", Array.Empty<TypeRef>(), false, t.Span), t.Text, owns);
        }
        return (ParseTypeRef(), null, owns);
    }

    private FieldDecl ParseField()
    {
        var s = Here;
        if (Match(TokenKind.Tilde)) return ParseCollectionField(s);
        string name = ExpectName("field name").Text;
        Expect(TokenKind.Colon, "':'");
        var type = ParseTypeRef();
        string? fold = Match(TokenKind.KwFolds) ? ExpectReducer() : null;
        Expr? def = Match(TokenKind.Assign) ? ParseExpr() : null;   // `name: Type = default`
        return new FieldDecl(name, type, fold, def, s);
    }

    /// The word after `folds`. A reducer is one of a fixed few (Lower.ParseFold), not a name the author picks, so
    /// `folds count` is an unknown reducer — said in Lower's own words — rather than a reserved name to rename.
    private string ExpectReducer()
    {
        // Two payload folds take a word after them (docs/PAYLOAD-FOLDS.md): `join "sep"` — kept as `join:sep` —
        // and `append sorted`.
        if (Check(TokenKind.Ident) && Cur.Text == "join")
        {
            Advance();
            return "join:" + (Check(TokenKind.String) ? Advance().Value as string ?? "" : Expect(TokenKind.String, "the text between the joined strings, `join \", \"`").Text);
        }
        if (Check(TokenKind.Ident) && Cur.Text == "append")
        {
            Advance();
            if (!(Check(TokenKind.Ident) && Cur.Text == "sorted")) return "append";
            Advance();
            return "append sorted";
        }
        if (Check(TokenKind.Ident)) return Advance().Text;
        if (!IsReservedWord(Cur.Kind)) return Expect(TokenKind.Ident, "fold reducer").Text;
        _diag.Error("VS0200", $"Unknown fold reducer '{Cur.Text}'. Use sum/min/max/replace/first/all/any.", Here);
        return Advance().Text;
    }

    private TypeRef ParseTypeRef()
    {
        var s = Here;
        string name;
        // `Entity` is a keyword but also the ECS entity type, so accept it in type position.
        if (Check(TokenKind.KwEntity)) name = Advance().Text;
        else if (IsReservedWord(Cur.Kind))
        {
            // `var m: map<string, int>` — LANGUAGE.md lists `map<K,V>`, the lexer reserves `map`, and no parser
            // case ever took it: "Expected type, found KwMap", then the cascade. Said once, then read past, so
            // the `<…>` after it still parses.
            _diag.Error("VS0396", Cur.Kind == TokenKind.KwMap
                ? "`map` is reserved in VeinScript and is not a type you can write: a dictionary needs no declared " +
                  "type (`var scores = fromJson(\"{}\")`), and a map a shape carries is a collection field, " +
                  "`~<map> scores: string | int`."
                : $"`{Cur.Text}` is reserved in VeinScript and is not a type — write `int`, `float`, `string`, `bool`, " +
                  "`Entity` or `list<…>`, or a type, shape or enum this bundle declares.", Here);
            name = Advance().Text;
        }
        else name = Expect(TokenKind.Ident, "type").Text;
        var args = new List<TypeRef>();
        if (Match(TokenKind.Lt))
        {
            args.Add(ParseTypeRef());
            while (Match(TokenKind.Comma)) args.Add(ParseTypeRef());
            Expect(TokenKind.Gt, "'>'");
        }
        var type = new TypeRef(name, args, false, s);
        NotNullable(TypeText(type));
        return type;
    }

    /// `int?` (VS0397). LANGUAGE.md promised "nullable is `T?`" and nothing ever parsed it: the `?` was
    /// "Expected ')'" or "Expected field name", wherever it stood, and recovery lost the declaration around it.
    /// There is no `null` a type could admit or refuse — a missing value is a thing a program tests where it
    /// reads it — so the `?` is said once and stepped over, and the declaration parses as the type without it.
    private void NotNullable(string type)
    {
        if (!Check(TokenKind.Question)) return;
        _diag.Error("VS0397", $"VeinScript has no nullable types — write `{type}`, not `{type}?`. No type says whether " +
            "a value may be missing: test for it where the value is read.", Here);
        Advance();
    }

    private static string TypeText(TypeRef t) =>
        t.Args.Count == 0 ? t.Name : t.Name + "<" + string.Join(", ", t.Args.Select(TypeText)) + ">";

    /// SF is the only function kind. It never returns a value — it emits events (auto origin/source).
    /// `SF name(params) { … }` — a shard function: emits events, returns nothing.
    /// `fn name(params) return T { … return e }` — a function: computes and returns a value.
    /// The two are deliberately distinct (see SYNTAX-DECISIONS D6): behaviour vs computation.
    private FuncDecl ParseFunc()
    {
        var s = Here;
        bool isSf = Check(TokenKind.KwSf);
        Advance();
        string name = Expect(TokenKind.Ident, isSf ? "SF name" : "fn name").Text;
        Expect(TokenKind.LParen, "'('");
        var ps = new List<Param>();
        if (!Check(TokenKind.RParen))
        {
            ps.Add(ParseParam());
            while (Match(TokenKind.Comma)) ps.Add(ParseParam());
        }
        Expect(TokenKind.RParen, "')'");

        // `fn f(x: int) return int { … }` — the result type is introduced by the WORD the body already uses
        // to give it back. VeinScript has no arrows and no lambdas: `->` was the old spelling, and it is
        // now VS0349 with the fix in the message (the type is still read, so this is one error rather than
        // a cascade). An SF declares no result either way — it emits instead (VS0105).
        TypeRef? ret = null;
        if (Check(TokenKind.KwReturn) || Check(TokenKind.Arrow))
        {
            if (Check(TokenKind.Arrow))
                _diag.Error("VS0349", "VeinScript has no `->` — write the result type after the word `return`: `fn f(x: int) return int { … }`.", Here);
            if (isSf) _diag.Error("VS0105", "SF has no return type; it emits events instead of returning.", Here);
            Advance();
            var type = ParseTypeRef();
            if (!isSf) ret = type;
        }

        // `return` is legal only inside an `fn`; an SF emits instead (VS0107).
        bool wasInFn = _inFn;
        _inFn = !isSf;
        var body = ParseBlock();
        _inFn = wasInFn;

        return new FuncDecl(isSf, name, ps, ret, body, s);
    }

    /// True while parsing an `fn` body, where `return` is allowed.
    private bool _inFn;

    private Param ParseParam()
    {
        var s = Here;
        // Expect(Ident), NOT ExpectName: unlike a field name (which is only ever read as `x.to`), a
        // parameter must be referenceable as a BARE name, and a keyword cannot be one in expression
        // position. Admitting `to`/`by` here would let you declare a parameter you could never use.
        string name = Expect(TokenKind.Ident, "parameter name").Text;
        Expect(TokenKind.Colon, "':'");
        return new Param(name, ParseTypeRef(), s);
    }

    private VarDecl ParseVar(bool mutable)
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.Ident, "name").Text;
        TypeRef? type = Match(TokenKind.Colon) ? ParseTypeRef() : null;
        Expr? init = Match(TokenKind.Assign) ? ParseExpr() : null;
        return new VarDecl(mutable, name, type, init, s);
    }

    /// `tune("doc")` then a `var`/`let` (D21): a shard's SETTING. The doc says what it changes, and the
    /// starting value must be a LITERAL — that literal is what `vein.settings` replaces, and what the
    /// Settings panel shows as the default. Anything computed has no single value to show or to override.
    private VarDecl ParseTunedVar()
    {
        var at = Here;
        Advance();
        Expect(TokenKind.LParen, "'('");
        var token = Expect(TokenKind.String, "doc string");
        Expect(TokenKind.RParen, "')'");
        SkipTerms();
        if (token.Text.Length > MaxDocLength)
            _diag.Warning("VS0243",
                $"This `tune(\"…\")` is {token.Text.Length} characters; {MaxDocLength} is the most that reads as a " +
                "label. It is shown in a Settings row beside the others and is trimmed there. Keep the sentence " +
                "that says what this setting changes, and put the explanation in a `//` comment.",
                token.Span);
        if (!Check(TokenKind.KwVar) && !Check(TokenKind.KwLet))
        {
            _diag.Error("VS0355", "`tune(\"…\")` goes on the line above a `var` or `let` of a shard, ShardView or bridge.", at);
            throw new ParseError();
        }
        var v = ParseVar(mutable: Check(TokenKind.KwVar));
        if (!IsTunableLiteral(v.Init))
            _diag.Error("VS0356",
                $"Setting '{v.Name}' needs a literal starting value — a number, a percent, a string or true/false " +
                "(`var speed: float = 5.0`). That literal is the default the Settings panel shows and the value " +
                "`vein.settings` replaces; a computed value has neither.",
                v.Init?.Span ?? v.Span);
        return v with { Doc = token.Text, Tune = true };
    }

    /// A setting's starting value: a literal, or a negative number.
    internal static bool IsTunableLiteral(Expr? e) => e switch
    {
        LiteralExpr => true,
        UnaryExpr { Op: UnOp.Neg, Operand: LiteralExpr { Kind: LiteralKind.Int or LiteralKind.Float or LiteralKind.Percent } } => true,
        _ => false,
    };

    // ---- shards ---------------------------------------------------------

    /// Parse the shapes/marks a First-Class object carries: `$Shape #Mark …` before its `{`.
    private (List<string> Shapes, List<string> Marks) ParseCarried()
    {
        var shapes = new List<string>();
        var marks = new List<string>();
        while (Check(TokenKind.ShapeRef) || Check(TokenKind.MarkRef))
        {
            if (Check(TokenKind.ShapeRef)) shapes.Add(Advance().Text);
            else marks.Add(Advance().Text);
        }
        return (shapes, marks);
    }

    private List<Node> ParseFirstClassBody()
    {
        Expect(TokenKind.LBrace, "'{'");
        var members = new List<Node>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            members.Add(ParseShardMember());
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return members;
    }

    private Decl ParseShard()
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.Ident, "shard name").Text;
        // `shard Files from *Vein.Desktop.Document.!DocumentFiles [{ more members }]` (D27): a template's copy.
        if (Match(TokenKind.KwFrom))
        {
            var (path, template) = ParseTemplateRef();
            var extra = Check(TokenKind.LBrace) ? ParseTemplateBody() : new List<Node>();
            return new TemplateUseDecl(false, name, path, template, Array.Empty<SlotFill>(), extra, s);
        }
        int? group = ParseGroup();
        var (shapes, marks) = ParseCarried();
        return new ShardDecl(name, ParseFirstClassBody(), s) { CarriedShapes = shapes, CarriedMarks = marks, Group = group };
    }

    /// `group N` (D33) after a hear's event or a shard's name: contextual, so `group` stays a name elsewhere.
    /// The range (1–10) is Lower's to check, where it can say what the group was for.
    private int? ParseGroup()
    {
        if (!(Check(TokenKind.Ident) && Cur.Text == "group" && Peek(1).Kind == TokenKind.Int)) return null;
        Advance();
        return Convert.ToInt32(Advance().Value);
    }

    /// A template copy's `{ }`: more members, and `tune name = literal` setting where one of its settings starts (D28).
    private List<Node> ParseTemplateBody()
    {
        Expect(TokenKind.LBrace, "'{'");
        var members = new List<Node>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            if (Check(TokenKind.KwTune) && Peek().Kind == TokenKind.Ident)
            {
                var at = Here; Advance();
                string name = Advance().Text;
                Expect(TokenKind.Assign, "'=' and the setting's starting value");
                var value = ParseExpr();
                if (!IsTunableLiteral(value))
                    _diag.Error("VS0356",
                        $"Setting '{name}' needs a literal starting value — a number, a percent, a string or true/false. " +
                        "It replaces the template's default, and `vein.settings` can still replace it.", value.Span);
                members.Add(new TuneSet(name, value, at));
            }
            else members.Add(ParseShardMember());
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return members;
    }

    /// `*Author.Bundle.Publicator.!Template` — a shared shard or view, by its shard sigil (D19, D27).
    private (IReadOnlyList<string> Path, string Name) ParseTemplateRef()
    {
        Expect(TokenKind.Star, "`*Author.Bundle.Publicator.!Template` — the template to copy");
        var path = new List<string> { ExpectName("qualified path after '*'").Text };
        while (true)
        {
            Expect(TokenKind.Dot, "'.'");
            if (Check(TokenKind.ShardRef)) return (path, Advance().Text);
            path.Add(ExpectName("path segment or !Template").Text);
        }
    }

    private BuilderDecl ParseBuilder()
    {
        var s = Here; Advance();
        // `builder Name [from Base] { members }` — same body as an event; the output field
        // (markup/code/css) carries the template and determines the kind. `from Base` makes this a
        // VARIANT: it takes the base's members and fixes some of its parameters by name.
        string name = Expect(TokenKind.Ident, "builder name").Text;
        string? bass = Match(TokenKind.KwFrom) ? Expect(TokenKind.Ident, "base builder name").Text : null;
        return new BuilderDecl(name, ParseSigBody(), s) { Base = bass };
    }

    /// `loom<Format> Name { members }` (D23) — a builder's body, and a format its records are written in.
    /// It is a BuilderDecl with `Loom` set, so everything that knows builders knows looms.
    private BuilderDecl ParseLoom()
    {
        var s = Here; Advance();
        Expect(TokenKind.Lt, "'<' and the format this loom reads (`loom<Csv> Item { … }`)");
        var (format, path) = ParseFormatRef();
        Expect(TokenKind.Gt, "'>'");
        string name = Expect(TokenKind.Ident, "loom name").Text;
        return new BuilderDecl(name, ParseSigBody(), s) { Loom = format, LoomPath = path };
    }

    /// `format Name [from Base] { word "text" … columns a, [b] }` (D23). Lines are separated by newlines or
    /// commas; which words exist, and what they need, is checked where it lowers (VS0366).
    private FormatDecl ParseFormat()
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.Ident, "format name").Text;
        string? bass = null;
        IReadOnlyList<string> basePath = Array.Empty<string>();
        if (Match(TokenKind.KwFrom)) (bass, basePath) = ParseFormatRef();

        Expect(TokenKind.LBrace, "'{'");
        var lines = new List<FormatLine>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            var at = Here;
            string word = ExpectName("a format word (records, name, values, pairs, lists, quotes, delimiter, comments, columns)").Text;
            if (word == "columns")
            {
                var columns = new List<(string, bool)>();
                do
                {
                    bool optional = Match(TokenKind.LBracket);
                    columns.Add((ExpectName("a column name").Text, optional));
                    if (optional) Expect(TokenKind.RBracket, "']'");
                } while (Match(TokenKind.Comma));
                lines.Add(new FormatLine(word, null, columns, at));
            }
            else
                lines.Add(new FormatLine(word, Expect(TokenKind.String, $"a quoted text after `{word}`").Value as string ?? "", null, at));
            Match(TokenKind.Comma);
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return new FormatDecl(name, bass, lines, s) { BasePath = basePath };
    }

    /// A format reference: bare `Csv`, or qualified `*Vein.Formats.Tsv` (the last segment is the name).
    private (string Name, IReadOnlyList<string> Path) ParseFormatRef()
    {
        if (!Match(TokenKind.Star)) return (Expect(TokenKind.Ident, "a format name").Text, Array.Empty<string>());
        var parts = new List<string> { ExpectName("qualified path after '*'").Text };
        while (Match(TokenKind.Dot)) parts.Add(ExpectName("path segment or format name").Text);
        return (parts[^1], parts.Take(parts.Count - 1).ToList());
    }

    /// Skips the rest of a member line — up to the end of the line or the body's `}` — keeping parentheses
    /// balanced, so an old-spelling line costs one diagnostic and not a cascade.
    private void SkipRestOfMember()
    {
        int depth = 0;
        while (!AtEnd && !(depth == 0 && (Check(TokenKind.Term) || Check(TokenKind.RBrace))))
        {
            if (Check(TokenKind.LParen)) depth++;
            if (Check(TokenKind.RParen)) depth--;
            Advance();
        }
    }

    /// A builder reference: bare `Name`, sigil'd `&Name`, or qualified `*Author.Bundle.Publicator.&Name`.
    private (string Name, IReadOnlyList<string> Path) ParseBuilderRef()
    {
        if (Check(TokenKind.Star))
        {
            Advance();
            var p = new List<string> { ExpectName("qualified path after '*'").Text };
            while (true)
            {
                Expect(TokenKind.Dot, "'.'");
                if (Check(TokenKind.BuilderRef)) return (Advance().Text, p);
                p.Add(ExpectName("path segment or &Builder").Text);
            }
        }
        if (Check(TokenKind.BuilderRef)) return (Advance().Text, Array.Empty<string>());
        return (Expect(TokenKind.Ident, "builder name").Text, Array.Empty<string>());
    }

    /// `weave Server(text) [as s]` (D23) — written like a `bring`, with the text as its argument.
    ///
    /// The a310032 spelling (`weave Server from text else as why { … }`) is read so it can be reported
    /// with the new one named (VS0369), and is not kept.
    private Stmt ParseWeave()
    {
        var s = Here; Advance();
        var (name, path) = ParseBuilderRef();

        if (Check(TokenKind.KwFrom))
        {
            _diag.Error("VS0369", $"`weave {name} from …` is the old spelling — write `weave {name}(text)`, and hear @Unwoven for the problems.", s);
            Advance();
            ParseExpr();
            if (Match(TokenKind.KwElse))
            {
                _diag.Error("VS0369", "`else as why { … }` after a weave is the old spelling — problems arrive as @Unwoven: " +
                    "`hear @Unwoven as u { … u.why … }`.", s);
                if (Match(TokenKind.KwAs)) ExpectName("a name");
                ParseBlock();
            }
            return new ExprStmt(new LiteralExpr(null, LiteralKind.Int, s), s);
        }

        var args = new List<Expr>();
        Expect(TokenKind.LParen, $"'(' and the text to weave (`weave {name}(text)`)");
        if (!Check(TokenKind.RParen))
            do args.Add(ParseExpr()); while (Match(TokenKind.Comma));
        Expect(TokenKind.RParen, "')'");
        string? bind = Match(TokenKind.KwAs) ? ExpectName("a name after 'as'").Text : null;
        return new WeaveStmt(name, args, bind, s) { LoomPath = path };
    }

    private Decl ParseView()
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.Ident, "ShardView name").Text;
        if (Check(TokenKind.KwOn)) return ParseViewOn(s, name);
        // `ShardView MapWindow from *Vein.Desktop.Document.!DocumentWindow { Content { … } }` (D27): a template view
        // copied here, each `Slot { … }` filling the template's widget marked `slot Slot`.
        if (Match(TokenKind.KwFrom))
        {
            var (path, template) = ParseTemplateRef();
            var fills = new List<SlotFill>();
            if (Match(TokenKind.LBrace))
            {
                SkipTerms();
                while (!Check(TokenKind.RBrace) && !AtEnd)
                {
                    var fs = Here;
                    string slot = Expect(TokenKind.Ident, "a slot's name, then `{` and what goes in it").Text;
                    fills.Add(new SlotFill(slot, ParseViewBody(), fs));
                    SkipTerms();
                }
                Expect(TokenKind.RBrace, "'}'");
            }
            return new TemplateUseDecl(true, name, path, template, fills, Array.Empty<Node>(), s);
        }
        var (carriedShapes, carriedMarks) = ParseCarried();
        Expect(TokenKind.LBrace, "'{'");
        var members = new List<Node>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            if (Check(TokenKind.KwHear)) members.Add(ParseHear());
            else if (Check(TokenKind.KwVar)) members.Add(ParseVar(mutable: true));
            else if (Check(TokenKind.KwLet)) members.Add(ParseVar(mutable: false));
            else if (Check(TokenKind.KwTune)) members.Add(ParseTunedVar());
            else if (Check(TokenKind.KwSf) || Check(TokenKind.KwFn)) members.Add(ParseFunc());
            else { _diag.Error("VS0108", $"Unexpected '{Cur.Text}' in ShardView body (expected hear/var/let/SF/fn).", Here); throw new ParseError(); }
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return new ViewDecl(name, members, s) { CarriedShapes = carriedShapes, CarriedMarks = carriedMarks };
    }

    /// `ShardView TaskRow on $Task #M not #N as t { … }` (D26): a view per identity. The head is a query's —
    /// shapes, marks, `not` marks (D25) — and `as` names the identity the body is about.
    private ViewOnDecl ParseViewOn(SourceSpan s, string name)
    {
        Advance();                                                  // `on`
        var shapes = new List<string>();
        var marks = new List<string>();
        var excluded = new List<string>();
        while (true)
        {
            if (Check(TokenKind.ShapeRef)) shapes.Add(Advance().Text);
            else if (AtMark()) marks.Add(MarkName().Text);
            else if (Check(TokenKind.KwNot) && AtMark(1)) { Advance(); excluded.Add(MarkName().Text); }
            else break;
        }
        if (shapes.Count == 0)
            _diag.Error("VS0382", $"`ShardView {name} on …` needs a shape: the identities it is a view of (`on $Task as t`).", s);
        Expect(TokenKind.KwAs, $"`as` and a name for the identity (`ShardView {name} on $Shape as x`)");
        string bind = ExpectName("a name for the identity").Text;
        return new ViewOnDecl(name, shapes, marks, excluded, bind, ParseViewBody(), s);
    }

    /// A view's body: a line that starts `Name(` is a WIDGET; anything else is an ordinary statement.
    private List<ViewItem> ParseViewBody()
    {
        Expect(TokenKind.LBrace, "'{'");
        var items = new List<ViewItem>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            int before = _i;
            try
            {
                if (Check(TokenKind.Ident) && Peek().Kind == TokenKind.LParen) items.Add(ParseWidget());
                else { var st = ParseStmt(); items.Add(new StmtItem(st, st.Span)); }
            }
            catch (ParseError) { SynchronizeInBlock(); }
            if (_i == before && !AtEnd) Advance();
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return items;
    }

    /// `Row(8.0) mark #A as row socket !TaskRow(g.Group.~tasks) { … }` — the decorations in any order, then the
    /// children. `socket` is contextual: a word only here, after a widget's `)`.
    private WidgetItem ParseWidget()
    {
        var s = Here;
        string builder = Advance().Text;
        Expect(TokenKind.LParen, "'('");
        var args = new List<Expr>();
        if (!Check(TokenKind.RParen))
            do args.Add(ParseExpr()); while (Match(TokenKind.Comma));
        Expect(TokenKind.RParen, "')'");

        var marks = new List<string>();
        string? bind = null;
        SocketSpec? socket = null;
        string? slot = null;
        while (true)
        {
            if (Match(TokenKind.KwMark))
            {
                marks.Add(Expect(TokenKind.MarkRef, "#Mark").Text);
                while (Check(TokenKind.MarkRef)) marks.Add(Advance().Text);
            }
            else if (Match(TokenKind.KwAs)) bind = ExpectName("a name for the widget").Text;
            else if (Check(TokenKind.Ident) && Cur.Text == "slot" && Peek().Kind == TokenKind.Ident) { Advance(); slot = Advance().Text; }
            else if (Check(TokenKind.Ident) && Cur.Text == "socket")
            {
                var ss = Here; Advance();
                string view = Expect(TokenKind.ShardRef, "the view it holds, `!ViewName`").Text;
                Expr? collection = null;
                if (Match(TokenKind.LParen)) { collection = ParseExpr(); Expect(TokenKind.RParen, "')'"); }
                socket = new SocketSpec(view, collection, ss);
            }
            else break;
        }
        var children = Check(TokenKind.LBrace) ? ParseViewBody() : new List<ViewItem>();
        return new WidgetItem(builder, args, marks, bind, socket, children, s) { Slot = slot };
    }

    private BridgeDecl ParseBridge()
    {
        var s = Here; Advance();
        string name = Expect(TokenKind.Ident, "bridge name").Text;
        var (shapes, marks) = ParseCarried();
        return new BridgeDecl(name, ParseFirstClassBody(), s) { CarriedShapes = shapes, CarriedMarks = marks };
    }

    private Node ParseShardMember()
    {
        switch (Cur.Kind)
        {
            case TokenKind.KwEach:
            case TokenKind.KwSettled: return ParseSchedule();
            case TokenKind.KwHear: return ParseHear();
            case TokenKind.KwSf: return ParseFunc();
            case TokenKind.KwFn: return ParseFunc();     // a shard-local computation helper
            case TokenKind.KwLet: return ParseVar(mutable: false);
            case TokenKind.KwVar: return ParseVar(mutable: true);
            case TokenKind.KwTune: return ParseTunedVar();
            default:
                // `run once` / `every N` use contextual words (so `frame`/`every` stay valid field names).
                if (Check(TokenKind.Ident) && (Cur.Text == "run" || Cur.Text == "every")) return ParseSchedule();
                _diag.Error("VS0103", $"Unexpected '{Cur.Text}' in shard body.", Here);
                throw new ParseError();
        }
    }

    /// A shard behaviour block: WHEN it runs (the schedule) wraps a body. The entity `target` query
    /// nests INSIDE, as a statement. `run once`, `each tick`, `each frame`, `every N`, `settled`.
    private ScheduleBlock ParseSchedule()
    {
        var s = Here;
        ScheduleKind kind;
        double? interval = null;
        if (Match(TokenKind.KwEach))
        {
            if (Match(TokenKind.KwTick)) kind = ScheduleKind.Tick;
            else if (Check(TokenKind.Ident) && Cur.Text == "frame") { Advance(); kind = ScheduleKind.Frame; }
            else { _diag.Error("VS0109", "expected `tick` or `frame` after `each`.", Here); throw new ParseError(); }
        }
        else if (Match(TokenKind.KwSettled)) kind = ScheduleKind.Settled;
        else if (Check(TokenKind.Ident) && Cur.Text == "run") { Advance(); ExpectContextual("once"); kind = ScheduleKind.Once; }
        else if (Check(TokenKind.Ident) && Cur.Text == "every") { Advance(); kind = ScheduleKind.Every; interval = ParseSeconds(); }
        else { _diag.Error("VS0109", "expected a schedule (`run once`, `each tick`, `each frame`, `every N`, `settled`).", Here); throw new ParseError(); }

        // `each tick as t` — the frame's clock for the block (D22). Only a per-frame block has one.
        string? bind = null;
        if (Check(TokenKind.KwAs))
        {
            var at = Here;
            Advance();
            bind = Expect(TokenKind.Ident, "a name for the clock").Text;
            if (kind is not (ScheduleKind.Tick or ScheduleKind.Frame))
                _diag.Error("VS0360", $"only `each tick` and `each frame` bind the clock (`each tick as {bind}`) — " +
                    "this block does not run once a frame, so there is no frame to describe.", at);
        }
        return new ScheduleBlock(kind, interval, ParseBlock(), s) { Bind = bind };
    }

    /// Consume a contextual word (ident spelled `word`, e.g. `once`).
    private void ExpectContextual(string word)
    {
        if ((Check(TokenKind.Ident) || IsKeyword(Cur.Kind)) && Cur.Text == word) { Advance(); return; }
        _diag.Error("VS0100", $"Expected `{word}`, found {Cur.Kind} '{Cur.Text}'.", Here);
        throw new ParseError();
    }

    /// A number of seconds after `every` (int or float): `every 1.0`, `every 0.5`.
    private double ParseSeconds()
    {
        if (Check(TokenKind.Int) || Check(TokenKind.Float))
            return Advance().Value switch { long l => l, int i => i, double d => d, _ => 0.0 };
        _diag.Error("VS0110", "expected a number of seconds after `every` (e.g. `every 1.0`).", Here);
        throw new ParseError();
    }

    private HearBlock ParseHear()
    {
        var s = Here; Advance();
        var (evPath, ev) = ParseEventRef("@EventName");
        // `hear @E group 2 as p` (D33): its round's group, 1–10; 5 when not written.
        int? group = ParseGroup();
        // `hear @E settled as p` (docs/PAYLOAD-FOLDS.md): runs after every ordinary hearer, with the folded payload.
        bool settled = Match(TokenKind.KwSettled);
        Expect(TokenKind.KwAs, "'as'");
        string bind = Expect(TokenKind.Ident, "binding").Text;
        // Optional audience barrier: only react to emitters carrying these shapes/marks, or sent by these
        // shards — and `not` in front of any entry turns it into "must NOT" (D19).
        var audShapes = new List<string>();
        var audMarks = new List<string>();
        var notShapes = new List<string>();
        var notMarks = new List<string>();
        var shards = new List<AudienceShard>();
        if (Match(TokenKind.KwAudience))
            while (true)
            {
                int at = _i;
                bool exclude = Match(TokenKind.KwNot);
                if (Check(TokenKind.ShapeRef)) (exclude ? notShapes : audShapes).Add(Advance().Text);
                else if (AtMark()) (exclude ? notMarks : audMarks).Add(MarkName().Text);
                else if (Check(TokenKind.ShardRef) || Check(TokenKind.Star)) shards.Add(ParseAudienceShard(exclude));
                else if (exclude)
                {
                    // Reported, not thrown: the `{` that follows is the body, and parsing it keeps this to
                    // one error rather than a cascade about the rest of the bundle.
                    _diag.Error("VS0100", $"Expected $Shape, #Mark or !Shard after `not`, found {Cur.Kind} '{Cur.Text}'.", Here);
                    break;
                }
                else { _i = at; break; }
            }
        return new HearBlock(ev, bind, audShapes, audMarks, ParseBlock(), s)
        {
            EventPath = evPath, ExcludedShapes = notShapes, ExcludedMarks = notMarks, AudienceShards = shards,
            Settled = settled, Group = group,
        };
    }

    /// `order @E { !Boost  *action.Fighters.!Armor  !Guard }` (D33): shards, in the order their hears of `@E` run.
    private OrderDecl ParseOrder()
    {
        var s = Here; Advance();
        var (evPath, ev) = ParseEventRef("@EventName");
        Expect(TokenKind.LBrace, "'{' and the shards whose hears run in that order, `!Name`");
        var shards = new List<AudienceShard>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            if (Check(TokenKind.ShardRef) || Check(TokenKind.Star)) shards.Add(ParseAudienceShard(false));
            else
            {
                _diag.Error("VS0100", $"`order @{ev}` lists shards, `!Name` or `*Author.Bundle.!Name`; found {Cur.Kind} '{Cur.Text}'.", Here);
                throw new ParseError();
            }
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return new OrderDecl(evPath, ev, shards, s);
    }

    /// `!Ledger`, or `*you.Billing.!Invoicer` for another bundle's shard. A qualified `#` never reaches
    /// here — AtMark takes it first, as the mark it names; a qualified `$` is not taken (RULES 17b).
    private AudienceShard ParseAudienceShard(bool exclude)
    {
        if (!Check(TokenKind.Star))
        {
            var t = Advance();
            return new AudienceShard(Array.Empty<string>(), t.Text, exclude, t.Span);
        }
        Advance();   // '*'
        var path = new List<string> { ExpectName("qualified path after '*'").Text };
        while (true)
        {
            Expect(TokenKind.Dot, "'.'");
            if (Check(TokenKind.ShardRef)) { var t = Advance(); return new AudienceShard(path, t.Text, exclude, t.Span); }
            path.Add(ExpectName("path segment or !Shard").Text);
        }
    }

    // ---- statements -----------------------------------------------------

    private Block ParseBlock()
    {
        var s = Here;
        Expect(TokenKind.LBrace, "'{'");
        var stmts = new List<Stmt>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            int before = _i;
            try { stmts.Add(ParseStmt()); }
            catch (ParseError) { SynchronizeInBlock(); }
            if (_i == before && !AtEnd) Advance();           // guarantee progress; never hang on bad input
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return new Block(stmts, s);
    }

    private Stmt ParseStmt()
    {
        // `target = 3`, `match.score += 1` — a reserved word used as a variable, at the head of a statement. It is
        // the assignment it looks like (ParsePrimary reports the word), not the statement the keyword begins: no
        // statement starts with a keyword and then `=` or `.`, so nothing that parsed is read differently.
        // `let`/`var` are left out — `let = 5` is a missing name, not a variable called `let`.
        if (IsReservedWord(Cur.Kind) && Cur.Kind is not (TokenKind.KwLet or TokenKind.KwVar)
            && Peek(1).Kind is TokenKind.Assign or TokenKind.PlusEq or TokenKind.MinusEq or TokenKind.StarEq
                or TokenKind.SlashEq or TokenKind.Dot)
            return ParseAssignOrExpr();

        switch (Cur.Kind)
        {
            case TokenKind.KwLet: { var v = ParseVar(mutable: false); return new LocalVarStmt(v, v.Span); }
            case TokenKind.KwVar: { var v = ParseVar(mutable: true); return new LocalVarStmt(v, v.Span); }
            case TokenKind.KwIf: return ParseIf();
            case TokenKind.KwWhile: return ParseWhile();
            case TokenKind.KwDo: return ParseDo();
            // `hear` is a shard member, not a statement — an SF, an `if` or a `run once` body cannot hold
            // one. It used to fall through to the expression parser: "Unexpected 'hear' in expression",
            // then a cascade of "Expected 'bundle'" down the rest of the file. Parsed and dropped, so the
            // one error is the only error.
            case TokenKind.KwHear:
            {
                var s = Here;
                ParseHear();
                _diag.Error("VS0113",
                    "`hear` belongs directly inside a shard, not inside a function or a block. An SF runs " +
                    "inline, when it is called, so it has nothing to wait on — put the `hear` in a shard " +
                    "and call the SF from its body with `do`.", s);
                return new ExprStmt(new LiteralExpr(null, LiteralKind.Int, s), s);
            }
            case TokenKind.KwTarget: return ParseTargetOrQuery();
            // `ordered by k { … }` — contextual, like `run once` and `every N`, so `ordered` stays a
            // name a program may use. Recognised only when `by` follows it at statement position.
            case TokenKind.Ident when Cur.Text == "ordered" && Peek(1).Kind == TokenKind.KwBy: return ParseOrdered();
            case TokenKind.KwRepeat: return ParseRepeat();
            case TokenKind.KwMatch: return ParseMatch();
            case TokenKind.KwReturn:
            {
                if (!_inFn)
                {
                    _diag.Error("VS0107", "`return` is only valid inside an `fn`; an SF emits events instead of returning.", Here);
                    throw new ParseError();
                }
                var rs = Here; Advance();
                // `return` alone (void) vs `return expr` — a terminator or `}` means no value.
                Expr? val = Check(TokenKind.Term) || Check(TokenKind.RBrace) ? null : ParseExpr();
                return new ReturnStmt(val, rs);
            }
            case TokenKind.KwBreak: { var s = Here; Advance(); return new BreakStmt(s); }
            case TokenKind.KwContinue: { var s = Here; Advance(); return new ContinueStmt(s); }
            case TokenKind.KwMark: return ParseMark(remove: false);
            case TokenKind.KwUnmark: return ParseMark(remove: true);
            case TokenKind.KwEmit: return ParseEmit();
            case TokenKind.KwDestroy: { var s = Here; Advance(); return new DestroyStmt(ParseExpr(), s); }
            case TokenKind.KwAttach: return ParseAttach(remove: false);
            case TokenKind.KwUnattach: return ParseAttach(remove: true);
            case TokenKind.KwChance: return ParseChance();
            case TokenKind.KwMute: return ParseMute(unmute: false);
            case TokenKind.KwUnmute: return ParseMute(unmute: true);
            case TokenKind.KwBring: return ParseBring();
            case TokenKind.KwWeave: return ParseWeave();
            // D24: `add p to s.Guild.~members` / `remove p from …` — contextual: a statement only when its
            // `to`/`from` follows on the line, so `add(1, 2)` stays a call and `add` a name.
            case TokenKind.Ident when (Cur.Text == "add" && AheadOnLine(TokenKind.KwTo)) || (Cur.Text == "remove" && AheadOnLine(TokenKind.KwFrom)):
            {
                var s = Here;
                bool remove = Advance().Text == "remove";
                var values = new List<Expr> { ParseExpr() };
                while (Match(TokenKind.Comma)) values.Add(ParseExpr());
                Expect(remove ? TokenKind.KwFrom : TokenKind.KwTo, remove ? "`from` and the collection" : "`to` and the collection");
                return new CollectionStmt(remove ? CollectionOp.Remove : CollectionOp.Add, values, ParseExpr(), s);
            }
            default: return ParseAssignOrExpr();
        }
    }

    /// Whether `kind` appears later on this line, outside parentheses and brackets — how `add … to` and
    /// `remove … from` are told apart from a call or an assignment to a name `add`.
    private bool AheadOnLine(TokenKind kind)
    {
        int depth = 0;
        for (int k = 1; ; k++)
        {
            var t = Peek(k);
            if (t.Kind is TokenKind.EndOfFile || (depth == 0 && t.Kind is TokenKind.Term or TokenKind.RBrace or TokenKind.LBrace)) return false;
            if (t.Kind is TokenKind.LParen or TokenKind.LBracket) depth++;
            else if (t.Kind is TokenKind.RParen or TokenKind.RBracket) depth--;
            else if (depth == 0 && t.Kind == kind) return true;
        }
    }

    private IfStmt ParseIf()
    {
        var s = Here; Advance();
        var cond = ParseExpr();
        var then = ParseBlock();
        Node? els = null;
        if (Match(TokenKind.KwElse))
            els = Check(TokenKind.KwIf) ? ParseIf() : ParseBlock();
        return new IfStmt(cond, then, els, s);
    }

    private WhileStmt ParseWhile()
    {
        var s = Here; Advance();
        var cond = ParseExpr();
        return new WhileStmt(cond, ParseBlock(), s);
    }

    /// `target $Shape #Mark as self { … }` (a typed identity query → QueryStmt) or `target <expr> as x
    /// { … }` (iterate an expression → TargetStmt). Distinguished by a leading `$`/`#`.
    private Stmt ParseTargetOrQuery()
    {
        var s = Here; Advance();   // 'target'
        if (Check(TokenKind.ShapeRef) || AtMark())
        {
            var comps = new List<string>();
            var tags = new List<string>();
            var excluded = new List<string>();
            (string Shape, string Field, SourceSpan At)? walk = null;
            while (Check(TokenKind.ShapeRef) || AtMark() || Check(TokenKind.KwNot))
            {
                // `not #Hidden` — a mark the match must NOT carry (D25), as `not` excludes in an `audience`
                // (D19). Only a mark: "lacks a shape" is a different question, and nothing asks it yet.
                if (Check(TokenKind.KwNot))
                {
                    var at = Here;
                    Advance();
                    if (AtMark()) excluded.Add(MarkName().Text);
                    else
                    {
                        _diag.Error("VS0376", "`not` in a target excludes a MARK: `target $Item not #Hidden as i`. " +
                            "A query cannot exclude a shape — test it in the body instead.", at);
                        if (Check(TokenKind.ShapeRef)) Advance();
                    }
                }
                else if (Check(TokenKind.ShapeRef))
                {
                    string shape = Advance().Text;
                    comps.Add(shape);
                    // `$Server.~peers` (D24): walk a collection of every match — one loop per (owner, element).
                    if (Check(TokenKind.Dot) && Peek(1).Kind == TokenKind.Tilde)
                    {
                        var at = Here;
                        Advance(); Advance();
                        string field = ExpectName("the collection field after `.~`").Text;
                        if (walk is not null) _diag.Error("VS0100", "A target walks one collection — `$Shape.~field` once.", at);
                        walk ??= (shape, field, at);
                    }
                }
                else tags.Add(MarkName().Text);
            }
            // `by Shape.field` — optional, and it goes before `as` so the query reads as one clause:
            // what to match, how to order it, what to call each one. The shape is named explicitly
            // rather than inferred, because a multi-shape query has more than one candidate.
            string? orderShape = null, orderField = null;
            if (Match(TokenKind.KwBy))
            {
                orderShape = ExpectName("a shape name after 'by'").Text;
                Expect(TokenKind.Dot, "'.' after the shape name");
                orderField = ExpectName("a field name").Text;
            }

            // `on victim` — ONE identity, already known (D22): the query then looks at it alone instead of
            // scanning every identity for the one whose `Entity` matches.
            Expr? on = null;
            if (Check(TokenKind.KwOn))
            {
                var at = Here;
                Advance();
                on = ParseExpr();
                if (orderShape is not null)
                    _diag.Error("VS0359", "`by` orders many identities, and `on` names one — there is nothing to " +
                        "order. Drop `by`.", at);
            }

            Expect(TokenKind.KwAs, "'as'");
            string bind = Expect(TokenKind.Ident, "binding name").Text;

            // `as s, p` — the owner, then each element of the walked collection. Written as ONE loop, it is
            // exactly the two it stands for: the query, and inside it `target s.Server.~peers as p`.
            string? element = Match(TokenKind.Comma) ? Expect(TokenKind.Ident, "a name for each element").Text : null;
            if (walk is { } w && element is null)
                _diag.Error("VS0100", $"`$" + w.Shape + ".~" + w.Field + "` walks a collection: name the owner and each element — `as s, p`.", w.At);
            if (walk is null && element is not null)
                _diag.Error("VS0100", "`as s, p` names an owner and an element — the target needs a collection to walk: `$Shape.~field`.", s);

            var body = ParseBlock();
            if (walk is { } wk && element is not null)
            {
                var source = new MemberExpr(new MemberExpr(new NameExpr(bind, wk.At), wk.Shape, wk.At), wk.Field, wk.At) { Collection = true };
                body = new Block(new Stmt[] { new TargetStmt(source, element, body, wk.At) }, body.Span);
            }
            return new QueryStmt(comps, tags, bind, body, s)
                { OrderShape = orderShape, OrderField = orderField, On = on, Excluded = excluded };
        }
        var src = ParseExpr();
        Expect(TokenKind.KwAs, "'as'");
        string b = Expect(TokenKind.Ident, "binding").Text;

        // `as row: $Row` — an OPTIONAL ascription saying what shape the records have.
        //
        // A collection is the one binding whose element type nothing can infer: the list came from
        // `fromJson`, a query reply, or a field of a parsed document, and none of those carry a shape.
        // So `row.title` was unchecked and untyped — in database code, where field names come from a
        // schema someone else controls and drift without warning.
        //
        // The author knows: they asked for those columns. This is where they say so, once, using the
        // shape they have already declared for the same records.
        string? asShape = null;
        if (Match(TokenKind.Colon))
            asShape = Check(TokenKind.ShapeRef) ? Advance().Text : ExpectName("a $Shape after ':'").Text;

        return new TargetStmt(src, b, ParseBlock(), s) { AsShape = asShape };
    }


    /// `ordered by rank { bring A(…)  bring B(…) }` — run the brings sorted by one of their arguments,
    /// rather than in the order written.
    ///
    /// This is for the case an ordered QUERY cannot reach: a `bring` that emits a fragment produces its
    /// @Html the moment it runs, with no identity to query later, so the call order IS the output order.
    /// Sorting identities does nothing for it.
    private OrderedStmt ParseOrdered()
    {
        var s = Here; Advance();                       // 'ordered'
        Expect(TokenKind.KwBy, "'by'");

        // `&Row.rank` names the builder the key belongs to; a bare `rank` resolves per bring, which is
        // what lets one block hold several builders that each have that parameter. Qualifying says
        // WHICH builder's parameter is meant, and is checked against every bring in the block.
        string? builder = null, shape = null;
        if (Check(TokenKind.BuilderRef))
        {
            builder = Advance().Text;
            Expect(TokenKind.Dot, "'.' after the builder name");

            // `&Row.$Row.rank` — the optional middle segment says WHICH include contributed the
            // parameter. It earns its place: `builder Both { $A $B }` where both shapes carry `rank`
            // gives two parameters of that name, and without this there is no way to say which.
            if (Check(TokenKind.ShapeRef))
            {
                shape = Advance().Text;
                Expect(TokenKind.Dot, "'.' after the shape name");
            }
        }
        string key = ExpectName("the argument name to order by").Text;

        Expect(TokenKind.LBrace, "'{'");
        var body = new List<Stmt>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            // `target` is admitted alongside `bring` because the ordering people actually need is over
            // data, and data arrives as a list: one written `bring` inside a loop becomes N brings, and
            // the count is not known until the list is. Restricting this block to literal brings meant
            // `ordered by` could sort a menu you typed out and nothing you fetched.
            if (Check(TokenKind.KwBring)) body.Add(ParseBring());
            else if (Check(TokenKind.KwTarget)) body.Add(ParseTargetOrQuery());
            else
            {
                _diag.Error("VS0223", "`ordered by` holds `bring` statements and the `target` loops that " +
                                      "produce them — it reorders brings, and anything else at this level " +
                                      "has no place in that order.", Here);
                throw new ParseError();
            }
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return new OrderedStmt(key, body, s) { Builder = builder, Shape = shape };
    }
    private RepeatStmt ParseRepeat()
    {
        var s = Here; Advance();
        var count = ParseExpr();
        string? var = Match(TokenKind.KwAs) ? Expect(TokenKind.Ident, "counter").Text : null;
        return new RepeatStmt(count, var, ParseBlock(), s);
    }

    private MatchStmt ParseMatch()
    {
        var s = Here; Advance();
        var subject = ParseExpr();
        Expect(TokenKind.LBrace, "'{'");
        var arms = new List<MatchArm>();
        Block? els = null;
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            if (Match(TokenKind.KwElse)) { els = ParseBlock(); }
            else
            {
                var a = Here;
                Expect(TokenKind.KwWhen, "'when'");
                // `when North` (an enum case) or `when #Alpha` (a mark) — a mark is the pattern that
                // makes `match here() { … }` a role switch on which console this process is.
                bool isMark = AtMark();
                string caseName = isMark ? MarkName().Text : Expect(TokenKind.Ident, "case name").Text;
                arms.Add(new MatchArm(caseName, ParseBlock(), a, isMark));
            }
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return new MatchStmt(subject, arms, els, s);
    }

    private Stmt ParseMark(bool remove)
    {
        var s = Here; Advance();
        // `mark !Spammer #Banned` marks a SHARD (D20). Checked before ParseExpr, where a `!Name` is the
        // VS0006 "write `not`" error.
        // EVERY MARK NAMED: `mark e #Shown #Row` is one `mark` per name, as a builder's `mark #A #B` is. It read
        // the first and silently dropped the rest — `#Row` never arrived, and nothing said so.
        List<string> Marks()
        {
            var names = new List<string> { MarkName().Text };
            while (AtMark()) names.Add(MarkName().Text);
            return names;
        }
        static Stmt OneOrMany(List<Stmt> each, SourceSpan at) => each.Count == 1 ? each[0] : new Block(each, at);

        if (Check(TokenKind.ShardRef))
        {
            var shard = Advance();
            return OneOrMany(Marks().Select(m => (Stmt)new MarkShardStmt(remove, shard.Text, shard.Span, m, s)).ToList(), s);
        }
        var target = ParseExpr();
        return OneOrMany(Marks().Select(m => (Stmt)new MarkStmt(remove, target, m, s)).ToList(), s);
    }

    private EmitStmt ParseEmit()
    {
        var s = Here; Advance();
        var (path, ev) = ParseEventRef("@EventName");
        var (fields, fill) = ParseEmitBody();
        return new EmitStmt(ev, fields, fill, s) { EventPath = path, FillAt = fill ? _fillAt : null };
    }

    /// Where the last `?` was, so the lowerer can point at it: `?` is the Workbench's shortcut, and one left
    /// in a file is reported THERE (VS0347) rather than at the statement.
    private SourceSpan? _fillAt;

    /// The tail shared by `emit`/`start`: `{ a: 1 }`, or nothing (`@E` alone — omitted fields fill from
    /// defaults/context at runtime). A `?` still PARSES here, so that one left in a file gets VS0347 with its
    /// fix rather than a bare syntax error.
    private (List<FieldInit> Fields, bool Fill) ParseEmitBody()
    {
        var fields = new List<FieldInit>();
        bool fill = false;
        _fillAt = Check(TokenKind.Question) ? Here : null;
        if (Match(TokenKind.Question)) fill = true;
        else if (Check(TokenKind.LBrace))
        {
            Advance();
            SkipTerms();
            while (!Check(TokenKind.RBrace) && !AtEnd)
            {
                if (Check(TokenKind.Question)) { _fillAt ??= Here; Advance(); fill = true; }
                else
                {
                    var fs = Here;
                    string name = ExpectName("field name").Text;
                    Expect(TokenKind.Colon, "':'");
                    fields.Add(new FieldInit(name, ParseFieldValue(), fs));
                }
                Match(TokenKind.Comma);
                SkipTerms();
            }
            Expect(TokenKind.RBrace, "'}'");
        }
        return (fields, fill);
    }

    /// `start @Event { payload }` — the bundle's entry point. Reuses the emit body.
    private StartDecl ParseStart()
    {
        var s = Here;
        Expect(TokenKind.KwStart, "'start'");
        var (path, ev) = ParseEventRef("@EventName after 'start'");
        var (fields, fill) = ParseEmitBody();
        return new StartDecl(ev, fields, fill, s) { EventPath = path, FillAt = fill ? _fillAt : null };
    }

    /// An event reference: bare `@Event` (local) OR `*Author.Bundle.@Event` (a collision-safe reference
    /// to an event another bundle OWNS — so its payload types are unambiguous). Returns (path, name);
    /// path is empty for the bare form. Used by emit/hear/start.
    private (IReadOnlyList<string> Path, string Name) ParseEventRef(string what)
    {
        if (!Check(TokenKind.Star))
            return (Array.Empty<string>(), Expect(TokenKind.EventRef, what).Text);
        Advance();   // '*'
        var path = new List<string> { ExpectName("qualified path after '*'").Text };
        while (true)
        {
            Expect(TokenKind.Dot, "'.'");
            if (Check(TokenKind.EventRef)) return (path, Advance().Text);
            path.Add(ExpectName("path segment or @Event").Text);
        }
    }

    private AttachStmt ParseAttach(bool remove)
    {
        var s = Here; Advance();
        string shape = Expect(TokenKind.ShapeRef, "$Shape").Text;
        if (remove) { Expect(TokenKind.KwFrom, "'from'"); return new AttachStmt(true, shape, ParseExpr(), null, s); }
        Expect(TokenKind.KwTo, "'to'");
        // `attach $C to e { hp: 5 }` — the braces are the COMPONENT's field init, so the target must not
        // absorb them as a struct literal named `e`. Nothing else in the grammar puts a struct body
        // directly after an expression, so the suppression is scoped to exactly this parse.
        _noStructLit = true;
        Expr target;
        try { target = ParseExpr(); } finally { _noStructLit = false; }
        IReadOnlyList<FieldInit>? init = Check(TokenKind.LBrace) ? ParseStructBody() : null;
        return new AttachStmt(false, shape, target, init, s);
    }

    // `mute Physics` / `unmute Physics` — a keyword and a bare shard name. A shard is declared with a
    // plain identifier (ParseShard), so that is all a reference to one can be. `mute #Gameplay` mutes
    // every shard carrying the mark instead (D20).
    private MuteStmt ParseMute(bool unmute)
    {
        var s = Here; Advance();
        if (AtMark())
        {
            var mark = MarkName();
            return new MuteStmt(unmute, mark.Text, mark.Span, s) { ByMark = true };
        }
        var name = Expect(TokenKind.Ident, "shard name or #Mark");
        return new MuteStmt(unmute, name.Text, name.Span, s);
    }

    private ChanceStmt ParseChance()
    {
        var s = Here; Advance();
        var pct = Expect(TokenKind.Percent, "a percentage like 30%");
        double p = pct.Value is double d ? d / 100.0 : 0;
        return new ChanceStmt(p, ParseBlock(), s);
    }

    private BringStmt ParseBring()
    {
        var s = Here; Advance();
        // Optional count: `bring 3 Item(...)` / `bring n Item(...)`. Present when the token before the
        // builder name is not immediately followed by '(' (i.e. a number, or an ident that isn't the callee).
        // A leading count is `bring 3 Item(…)` or `bring n Item(…)`. A NUMBER is unambiguous — it can
        // never be a builder name. An IDENT only is one when a builder reference still follows it;
        // testing "the next token is not `(`" instead swallowed the builder itself in every form that
        // does not end in an argument list, so `bring Unit ?` and a bare `bring JumpLine` both failed
        // with "Expected builder name, found Question" — pointing at the `?`, not at the real cause.
        static bool StartsBuilderRef(TokenKind k) =>
            k is TokenKind.Ident or TokenKind.BuilderRef or TokenKind.Star;

        // `bring count Coin(…)` with `count` a variable: the count, reported as a reserved word by ParsePrimary,
        // rather than a builder named `count` and a stray `Coin(…)` after it. Only a word ParsePrimary REPORTS —
        // `true`, `Entity` and `Index` are values there, and `bring Entity Coin(…)` must stay the error it was.
        Expr? count = null;
        if (Check(TokenKind.Int) || Check(TokenKind.Float) ||
            ((Check(TokenKind.Ident) || (ReservedAsName() && Cur.Kind is not (TokenKind.KwTrue or TokenKind.KwFalse
                or TokenKind.KwEntity or TokenKind.KwIndex))) && StartsBuilderRef(Peek(1).Kind)))
            count = ParsePrimary();

        // The builder: bare `Name` (local, back-compat), `&Name` (local, sigil'd), or a qualified
        // `*Author.Bundle.Publicator.&Name` (cross-bundle), ending at the `&Builder` ref.
        string name;
        IReadOnlyList<string> path = Array.Empty<string>();
        if (Check(TokenKind.Star))
        {
            Advance();   // '*'
            var p = new List<string> { ExpectName("qualified path after '*'").Text };
            while (true)
            {
                Expect(TokenKind.Dot, "'.'");
                if (Check(TokenKind.BuilderRef)) { name = Advance().Text; break; }
                p.Add(ExpectName("path segment or &Builder").Text);
            }
            path = p;
        }
        else if (Check(TokenKind.BuilderRef)) name = Advance().Text;
        else name = Expect(TokenKind.Ident, "builder name").Text;

        var args = new List<Expr>();
        bool fill = false;
        _fillAt = Check(TokenKind.Question) ? Here : null;
        if (Match(TokenKind.Question))                    // bring X ?
            fill = true;
        else if (Check(TokenKind.LParen))                 // bring X(a, ?)
        {
            Advance();
            if (!Check(TokenKind.RParen))
                while (true)
                {
                    if (Check(TokenKind.Question)) { _fillAt = Here; Advance(); fill = true; break; }

                    // `base` is admitted HERE and nowhere else. It is not a value — there is nothing it
                    // could evaluate to outside an argument list, because what it means is decided by
                    // the parameter it lands on. Parsing it as an ordinary expression would let it
                    // appear in `let x = def`, where no parameter exists to take a default from.
                    if (Check(TokenKind.KwBase)) { args.Add(new DefaultArgExpr(Here)); Advance(); }
                    else args.Add(ParseExpr());

                    if (!Match(TokenKind.Comma)) break;
                }
            Expect(TokenKind.RParen, "')'");
        }
        // `as name` binds the identity this builds, so a later statement can refer to it. `as` already
        // means exactly this in `target … as self` and `hear … as e`; `bring` stays a statement.
        string? bind = Match(TokenKind.KwAs) ? ExpectName("a name after 'as'").Text : null;

        return new BringStmt(count, name, args, fill, s) { BuilderPath = path, Bind = bind, FillAt = fill ? _fillAt : null };
    }

    /// `do name(…)` / `do *A.B.P.name(…)` — an SF call (D13). A statement, never an expression: an SF
    /// returns nothing, so there is no value for `do` to stand in. Whether `name` really is an SF is
    /// the lowerer's question (VS0341), since only the declaration knows.
    private Stmt ParseDo()
    {
        var s = Here;
        Advance();
        var e = ParsePostfix();
        if (e is not CallExpr call)
        {
            _diag.Error("VS0112", "`do` calls an SF: write `do name(…)`. What follows it here is not a call.", s);
            return new ExprStmt(e, s);
        }
        return new ExprStmt(call with { ViaDo = true }, s);
    }

    /// `s.Chat.~lines.add("a", "b")` / `.remove(x)` / `.clear()` / `.put(k, v)` / `.move(x, i)` (D24) — the method forms of a
    /// collection change, as the statement they are. Null when `e` is not one.
    private Stmt? CollectionCall(Expr e, SourceSpan s)
    {
        if (e is not CallExpr { Callee: MemberExpr { Receiver: MemberExpr { Collection: true } coll, Name: var m } } call)
            return null;
        if (m is not ("add" or "remove" or "clear" or "put" or "move")) return null;   // misspellings are reported where read
        var (op, ok) = m switch
        {
            "add" => (CollectionOp.Add, call.Args.Count > 0),
            "remove" => (CollectionOp.Remove, call.Args.Count > 0),
            "clear" => (CollectionOp.Clear, call.Args.Count == 0),
            "move" => (CollectionOp.Move, call.Args.Count == 2),
            _ => (CollectionOp.Put, call.Args.Count == 2),
        };
        if (!ok)
            _diag.Error("VS0375", m switch
            {
                "clear" => "`.clear()` empties the collection — it takes nothing.",
                "put" => "`.put(key, value)` takes a key and a value.",
                "move" => "`.move(x, index)` takes what is already in the list, and the place to put it (0 is first).",
                _ => $"`.{m}(…)` takes one or more values: `.{m}(x)`, `.{m}(x, y)`.",
            }, s);
        return new CollectionStmt(op, call.Args, coll, s);
    }

    private Stmt ParseAssignOrExpr()
    {
        var s = Here;
        var lhs = ParseExpr();
        AssignOp? op = Cur.Kind switch
        {
            TokenKind.Assign => AssignOp.Assign,
            TokenKind.PlusEq => AssignOp.PlusEq,
            TokenKind.MinusEq => AssignOp.MinusEq,
            TokenKind.StarEq => AssignOp.StarEq,
            TokenKind.SlashEq => AssignOp.SlashEq,
            _ => null
        };
        if (op is null) return CollectionCall(lhs, s) ?? new ExprStmt(lhs, s);
        Advance();
        return new AssignStmt(lhs, op.Value, ParseExpr(), s);
    }

    // ---- expressions (precedence climbing) ------------------------------

    private Expr ParseExpr() => ParseOr();

    private Expr ParseOr()
    {
        var e = ParseAnd();
        while (Check(TokenKind.KwOr)) { var s = Here; Advance(); e = new BinaryExpr(BinOp.Or, e, ParseAnd(), s); }
        return e;
    }
    private Expr ParseAnd()
    {
        var e = ParseCmp();
        while (Check(TokenKind.KwAnd)) { var s = Here; Advance(); e = new BinaryExpr(BinOp.And, e, ParseCmp(), s); }
        return e;
    }
    private Expr ParseCmp()
    {
        var e = ParseAdd();
        while (true)
        {
            BinOp? op = Cur.Kind switch
            {
                TokenKind.Eq => BinOp.Eq, TokenKind.Ne => BinOp.Ne,
                TokenKind.Lt => BinOp.Lt, TokenKind.Gt => BinOp.Gt,
                TokenKind.Le => BinOp.Le, TokenKind.Ge => BinOp.Ge, _ => null
            };
            // `x carries #M` / `x carries $S` (D20) — the comparison level, so `a carries #M and b` groups as
            // it reads. CONTEXTUAL, like `ordered by`: `carries` is a word only when a `#`/`$` follows,
            // so a program may still name a variable `carries`.
            // `s.Guild.~members has p` (D24) — contextual too: `has` is a word only right after a `.~`
            // collection, so a program may still name a variable `has`.
            if (op is null && Cur.Kind == TokenKind.Ident && Cur.Text == "has" && e is MemberExpr { Collection: true })
            {
                var hs = Here;
                Advance();
                e = new HasExpr(e, ParseAdd(), hs);
                continue;
            }
            // `h.secret opens #AcmeKey` (D37) — contextual like `carries`: a word only when a `#` follows.
            if (op is null && Cur.Kind == TokenKind.Ident && Cur.Text == "opens" && AtMark(1))
            {
                var os = Here;
                if (e is UnaryExpr { Op: UnOp.Not })
                    _diag.Warning("VS0008",
                        "`not x opens #M` asks whether `not x` opens #M — `not` binds tighter than `opens`. " +
                        "Write `not (x opens #M)` to negate the test.", os);
                Advance();
                e = new OpensExpr(e, MarkName().Text, os);
                continue;
            }
            if (op is null && Cur.Kind == TokenKind.Ident && Cur.Text == "carries"
                && (Peek(1).Kind == TokenKind.ShapeRef || AtMark(1)))
            {
                var cs = Here;
                if (e is UnaryExpr { Op: UnOp.Not })
                    _diag.Warning("VS0008",
                        "`not x carries #M` asks whether `not x` carries #M — `not` binds tighter than `carries`. " +
                        "Write `not (x carries #M)` to negate the test.", cs);
                Advance();
                var what = Check(TokenKind.ShapeRef) ? Advance() : MarkName();
                // The rest of the list, as a `target` reads it: more `$`/`#`, and `not #M` for a mark the
                // subject must not carry. `not` before a shape is VS0376 there, and here: `not (x carries $S)`.
                var more = new List<CarriesTerm>();
                while (Check(TokenKind.ShapeRef) || AtMark() || Check(TokenKind.KwNot))
                {
                    var at = Here;
                    if (!Check(TokenKind.KwNot)) { var t = Check(TokenKind.ShapeRef) ? Advance() : MarkName(); more.Add(new CarriesTerm(t.Kind == TokenKind.ShapeRef, t.Text, false, at)); continue; }
                    Advance();
                    if (AtMark()) { more.Add(new CarriesTerm(false, MarkName().Text, true, at)); continue; }
                    _diag.Error("VS0376", "`not` in a `carries` list excludes a MARK: `x carries $Item not #Hidden`. " +
                        "To ask that a shape is missing, write `not (x carries $Item)`.", at);
                    if (Check(TokenKind.ShapeRef)) Advance();
                }
                e = new CarriesExpr(e, what.Kind == TokenKind.ShapeRef, what.Text, cs) { More = more };
                continue;
            }
            if (op is null) return e;
            var s = Here;

            // `not x == y` PARSES AS `(not x) == y`, because `not` takes a unary operand (D12 makes it
            // the language's only negation), and that is almost never what was written. For a number
            // the two readings happen to agree — `(not a) == 0` collapses to "is a truthy", which is
            // also what `not (a == 0)` means — so the mistake is invisible exactly until the operand is
            // a string: `not name == ""` negates the string, compares the bool to empty text, and is
            // FALSE for every input, with nothing said. A warning rather than an error, because the
            // parse is legal and a program that meant it stays a program; the message is the fix.
            if (e is UnaryExpr { Op: UnOp.Not })
            {
                string opText = op.Value == BinOp.Eq ? "==" : Cur.Text;
                _diag.Warning("VS0008",
                    $"`not x {opText} y` compares `not x` to `y` — `not` binds tighter than `{opText}`. " +
                    $"Write `not (x {opText} y)` to negate the comparison.", s);
            }

            Advance(); e = new BinaryExpr(op.Value, e, ParseAdd(), s);
        }
    }
    private Expr ParseAdd()
    {
        var e = ParseMul();
        while (Check(TokenKind.Plus) || Check(TokenKind.Minus))
        {
            var op = Advance().Kind == TokenKind.Plus ? BinOp.Add : BinOp.Sub;
            e = new BinaryExpr(op, e, ParseMul(), e.Span);
        }
        return e;
    }
    private Expr ParseMul()
    {
        var e = ParseUnary();
        // A `*` that starts `*you.Bank.Talk.#Frozen` is a mark, not a product: `mark e *you.Bank.Talk.#Frozen`.
        while ((Check(TokenKind.Star) && !AtMark()) || Check(TokenKind.Slash) || Check(TokenKind.Mod))
        {
            var k = Advance().Kind;
            var op = k == TokenKind.Star ? BinOp.Mul : k == TokenKind.Slash ? BinOp.Div : BinOp.Mod;
            e = new BinaryExpr(op, e, ParseUnary(), e.Span);
        }
        return e;
    }
    private Expr ParseUnary()
    {
        if (Check(TokenKind.KwNot)) { var s = Here; Advance(); return new UnaryExpr(UnOp.Not, ParseUnary(), s); }
        // `!ready` lexes as a shard reference now (D19), so the D12 message moved here from the lexer:
        // still one error naming the spelling, and still recovered as the `not` the author meant.
        if (Check(TokenKind.ShardRef))
        {
            var t = Advance();
            // `!Boards.hideDone` (D28): a shard's setting — the one place `!` stands in an expression.
            if (Check(TokenKind.Dot) && Peek().Kind == TokenKind.Ident)
            {
                Advance();
                return new ShardSettingExpr(t.Text, Advance().Text, t.Span);
            }
            _diag.Error("VS0006",
                $"VeinScript has no `!` — write `not {t.Text}`. Logic is spelled in words here; `!{t.Text}` " +
                $"names a shard, and `!{t.Text}.setting` one of its settings.", t.Span);
            return new UnaryExpr(UnOp.Not, new NameExpr(t.Text, t.Span), t.Span);
        }
        if (Check(TokenKind.Minus)) { var s = Here; Advance(); return new UnaryExpr(UnOp.Neg, ParseUnary(), s); }
        return ParsePostfix();
    }

    private Expr ParsePostfix()
    {
        var e = ParsePrimary();
        while (true)
        {
            if (Match(TokenKind.Dot))
            {
                bool collection = Match(TokenKind.Tilde);   // `s.Guild.~members` (D24)
                var n = ExpectName("member name");
                if (e is MemberExpr { Collection: true } && !collection)
                {
                    // `.~members.add(…)` — a collection has these and nothing else.
                    if (n.Text is not ("add" or "remove" or "clear" or "put" or "has" or "move") || !Check(TokenKind.LParen))
                    {
                        string lower = n.Text.ToLowerInvariant();
                        _diag.Error("VS0375", lower is "add" or "remove" or "clear" or "put" or "has" or "move" && lower != n.Text
                            ? $"Write `.{lower}(…)` — a collection's words are lowercase, like every built-in."
                            : $"A collection has `.add(…)`, `.remove(…)`, `.clear()`, `.has(x)`, `.move(x, index)` — and a `~<map>` `.put(key, value)` — not `.{n.Text}`.", n.Span);
                    }
                    else if (n.Text == "has")
                    {
                        var args = ParseArgs();
                        if (args.Count != 1) _diag.Error("VS0375", "`.has(x)` asks about one value.", n.Span);
                        e = new HasExpr(e, args.Count > 0 ? args[0] : new LiteralExpr(false, LiteralKind.Bool, n.Span), n.Span);
                        continue;
                    }
                }
                e = new MemberExpr(e, n.Text, n.Span) { Collection = collection };
            }
            else if (Match(TokenKind.LBracket)) { var idx = ParseExpr(); Expect(TokenKind.RBracket, "']'"); e = new IndexExpr(e, idx, e.Span); }
            else if (Check(TokenKind.LParen)) { e = new CallExpr(e, ParseArgs(), e.Span); }
            else break;
        }
        return e;
    }

    private List<Expr> ParseArgs()
    {
        Expect(TokenKind.LParen, "'('");
        var args = new List<Expr>();
        if (!Check(TokenKind.RParen))
        {
            args.Add(ParseExpr());
            while (Match(TokenKind.Comma)) args.Add(ParseExpr());
        }
        Expect(TokenKind.RParen, "')'");
        return args;
    }

    private Expr ParsePrimary()
    {
        var s = Here;
        switch (Cur.Kind)
        {
            case TokenKind.Int: return new LiteralExpr(Advance().Value, LiteralKind.Int, s);
            case TokenKind.Float: return new LiteralExpr(Advance().Value, LiteralKind.Float, s);
            case TokenKind.Percent: return new LiteralExpr(Advance().Value, LiteralKind.Percent, s);
            case TokenKind.String: return new LiteralExpr(Advance().Value, LiteralKind.String, s);
            case TokenKind.KwTrue: Advance(); return new LiteralExpr(true, LiteralKind.Bool, s);
            case TokenKind.KwFalse: Advance(); return new LiteralExpr(false, LiteralKind.Bool, s);
            case TokenKind.ShapeRef: return new ShapeRefExpr(Advance().Text, s);
            case TokenKind.EventRef: return new EventRefExpr(Advance().Text, s);
            case TokenKind.MarkRef: return new MarkRefExpr(Advance().Text, s);
            case TokenKind.KwEntity: { Advance(); return new EntityExpr(s); }
            case TokenKind.KwIndex:  { Advance(); return new LoopIndexExpr(s); }
            case TokenKind.Star: return ParseStarRef();
            // Parentheses re-open struct literals: the `}` that closes one cannot be mistaken for the
            // attach init, because the `)` has to come first.
            case TokenKind.LParen:
            {
                Advance();
                bool outer = _noStructLit; _noStructLit = false;
                var e = ParseExpr();
                _noStructLit = outer;
                Expect(TokenKind.RParen, "')'");
                return e;
            }
            case TokenKind.LBracket: return ParseListLit();
            case TokenKind.Ident:
            {
                string name = Advance().Text;
                if (name == "toText" && (Check(TokenKind.Lt) || Check(TokenKind.LParen))) return ParseToText(s);
                // struct literal: `Ident {` but only when it clearly starts a struct (field: value)
                if (!_noStructLit && Check(TokenKind.LBrace) && LooksLikeStructBody())
                    return new StructLitExpr(name, ParseStructBody(), s);
                return new NameExpr(name, s);
            }
            default:
                // A RESERVED WORD READ AS A VALUE — `count + 1` after `var count = 0`. One VS0396 at the word, and
                // the parse goes on with it as the name, so the rest of the line is not lost to "Unexpected
                // 'count' in expression" and a skip to the next line.
                if (ReservedAsName())
                    return new NameExpr(ReservedName(called: Peek(1).Kind == TokenKind.LParen).Text, s);
                _diag.Error("VS0104", $"Unexpected '{Cur.Text}' in expression.", s);
                throw new ParseError();
        }
    }

    /// `toText<Format>(Loom)` / `toText(Loom)` (D23, the way out). Parsed here, by name, because its `<…>`
    /// is a FORMAT and its argument a LOOM — neither is a value, so neither can go through the general call.
    /// Anything but a loom reference as the argument is kept as `Loom = null` for Lower to report (VS0379).
    private Expr ParseToText(SourceSpan s)
    {
        string? format = null;
        IReadOnlyList<string> formatPath = Array.Empty<string>();
        if (Match(TokenKind.Lt))
        {
            (format, formatPath) = ParseFormatRef();
            Expect(TokenKind.Gt, "'>' after the format");
        }
        Expect(TokenKind.LParen, "'(' and the loom to write (`toText<Format>(Loom)`)");

        string? loom = null;
        IReadOnlyList<string> loomPath = Array.Empty<string>();
        if ((Check(TokenKind.Ident) || Check(TokenKind.BuilderRef) || Check(TokenKind.Star)) &&
            (Peek(1).Kind == TokenKind.RParen || Check(TokenKind.Star)))
            (loom, loomPath) = ParseBuilderRef();
        else if (!Check(TokenKind.RParen))
            ParseExpr();                                        // not a loom: Lower says so
        Expect(TokenKind.RParen, "')'");
        return new ToTextExpr(loom, loomPath, format, formatPath, s);
    }

    /// `*Author.Bundle.Publicator.@Event` — a collision-safe cross-bundle reference. The leading dotted
    /// idents are a suffix of `Author.Bundle.Publicator`; the final segment is the member (a sigil'd
    /// `@Event`/`$Shape`/`#Mark`, or a plain name). Only valid in operand position, so `*` here never
    /// clashes with the multiply operator (which is infix, handled in ParseBinary).
    private StarRefExpr ParseStarRef()
    {
        var s = Here;
        Expect(TokenKind.Star, "'*'");
        var path = new List<string> { ExpectName("qualified name after '*'").Text };
        Expect(TokenKind.Dot, "'.'");
        while (true)
        {
            if (Check(TokenKind.EventRef)) return new StarRefExpr(path, Advance().Text, MemberSigil.Event, s);
            if (Check(TokenKind.ShapeRef)) return new StarRefExpr(path, Advance().Text, MemberSigil.Shape, s);
            if (Check(TokenKind.MarkRef))
            {
                var mark = Advance();
                _markPaths.Add(new QualifiedMarkUse(path.ToList(), mark.Text, s));
                return new StarRefExpr(path, mark.Text, MemberSigil.Mark, s);
            }
            var name = ExpectName("member or path segment").Text;
            if (Match(TokenKind.Dot)) { path.Add(name); continue; }   // another segment follows
            return new StarRefExpr(path, name, MemberSigil.None, s);
        }
    }

    /// `*Author.Bundle.Publicator.$Shape[.field]` in an event/builder body — the qualified form of a
    /// `$Shape` include. Mirrors ParseStarRef's suffix path, but the member must be a `$Shape`: a field
    /// group is the only thing an include can pull in.
    private ShapeInclude ParseQualifiedShapeInclude()
    {
        var s = Here;
        Expect(TokenKind.Star, "'*'");
        var path = new List<string> { ExpectName("qualified name after '*'").Text };
        Expect(TokenKind.Dot, "'.'");
        while (!Check(TokenKind.ShapeRef))
        {
            if (AtEnd || Check(TokenKind.RBrace))
            {
                _diag.Error("VS0111", "Expected a `$Shape` at the end of a qualified include.", Here);
                throw new ParseError();
            }
            path.Add(ExpectName("path segment").Text);
            Expect(TokenKind.Dot, "'.'");
        }
        string shape = Advance().Text;
        string? field = Match(TokenKind.Dot) ? ExpectName("field name").Text : null;
        Expr? def = Match(TokenKind.Assign) ? ParseExpr() : null;
        return new ShapeInclude(shape, field, def, s) { Path = path };
    }

    /// A `{` begins a struct body if it is `{ ident : …`. Avoids swallowing control-flow blocks.
    /// Set only while parsing the target of `attach $C to <target> { … }`; see ParseAttach.
    private bool _noStructLit;

    private bool LooksLikeStructBody()
        => Check(TokenKind.LBrace) && Peek(1).Kind == TokenKind.Ident && Peek(2).Kind == TokenKind.Colon;

    private ListLitExpr ParseListLit()
    {
        var s = Here; Expect(TokenKind.LBracket, "'['");
        var items = new List<Expr>();
        SkipTerms();
        if (!Check(TokenKind.RBracket))
        {
            items.Add(ParseExpr());
            while (Match(TokenKind.Comma)) { SkipTerms(); items.Add(ParseExpr()); }
        }
        SkipTerms();
        Expect(TokenKind.RBracket, "']'");
        return new ListLitExpr(items, s);
    }

    private List<FieldInit> ParseStructBody()
    {
        Expect(TokenKind.LBrace, "'{'");
        var fields = new List<FieldInit>();
        SkipTerms();
        while (!Check(TokenKind.RBrace) && !AtEnd)
        {
            var s = Here;
            string name = ExpectName("field name").Text;
            Expect(TokenKind.Colon, "':'");
            fields.Add(new FieldInit(name, ParseFieldValue(), s));
            if (!Match(TokenKind.Comma)) { }
            SkipTerms();
        }
        Expect(TokenKind.RBrace, "'}'");
        return fields;
    }

    /// A named field's value: an expression, or `base` — "the default this field is declared with", the
    /// same word a `bring` argument uses for its parameter's default. So `emit @Sold { currency: base }`
    /// keeps whatever the bundle that declared @Sold chose, and the Workbench's `?` can write `base` for
    /// every optional field of an event, a shape or a builder alike.
    private Expr ParseFieldValue()
    {
        if (!Check(TokenKind.KwBase)) return ParseExpr();
        var s = Here;
        Advance();
        return new DefaultArgExpr(s);
    }

    // ---- error recovery -------------------------------------------------

    private void Synchronize()
    {
        while (!AtEnd)
        {
            if (Cur.Kind is TokenKind.KwBundle or TokenKind.KwShape or TokenKind.KwShard
                or TokenKind.KwShardView or TokenKind.KwBridge or TokenKind.KwEvent or TokenKind.KwType
                or TokenKind.KwSf or TokenKind.KwUse or TokenKind.KwNeed
                or TokenKind.KwPublicator) return;
            if (Cur.Kind == TokenKind.RBrace) { Advance(); return; }
            Advance();
        }
    }

    private void SynchronizeInBlock()
    {
        while (!AtEnd && Cur.Kind != TokenKind.Term && Cur.Kind != TokenKind.RBrace) Advance();
    }
}
