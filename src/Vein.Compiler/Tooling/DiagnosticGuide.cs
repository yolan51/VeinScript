namespace Vein.Compiler.Tooling;

/// Where a rule is written down, and the one line of background a message has no room for.
public sealed record DiagnosticNote(string Code, string Why, string Doc);

// WHY: the diagnostics already explain themselves and name their own fix — VS0228 ends "Add the value,
// or write its empty value … on purpose". Restating those here would be a second
// copy of the same sentence, drifting the moment one of them is reworded.
//
// So this carries only what a message CANNOT: why the rule exists, and where the reasoning is written
// down at length. That is the question a message leaves behind — not "what do I type" but "why is this
// a rule at all" — and the answer is usually a paragraph in RULES.md that took a mistake to learn.
//
// Silent on codes with nothing extra to say. A guide that produced filler for all 60 would teach you to
// stop reading it.
public static class DiagnosticGuide
{
    private static readonly DiagnosticNote[] Notes =
    {
        new("VS0204", "A builder's parameters are positional, so an extra argument has no slot to land in.",
            "docs/RULES.md — 'bring B(…) too many args'"),

        new("VS0205", "Reported at every CALL site rather than at the declaration that caused it, which is why one bad shape can light up a whole file.",
            "docs/RULES.md §65"),

        new("VS0212", "A console address is an identity, but the runtime never checks one — ConsoleBus concatenates it into an OS pipe name and a miss is silently swallowed. This is the only thing that catches a typo'd address.",
            "src/Vein.Compiler/Tooling/ConsoleGraph.cs"),

        new("VS0216", "Reach it by its `*Author.Bundle.Publicator.member` path instead; rule 17b allows one there. Or alias the bundles — `need \"alice.Combat\" as C` imports qualified and widens no bare name, so two aliased bundles cannot be ambiguous with each other (rule 18b).",
            "docs/RULES.md §285"),

        new("VS0217", "`need` cannot rebind a built-in — the built-in wins, and the shadowed member becomes unreachable by its short name. `need \"Vein.Console\"` silently shadowing spawn() is the bug this was added for.",
            "docs/RULES.md §283"),

        new("VS0218", "A bundle that declares ANY mark has all of its mark names checked. Declaring one turns the check on for the file.",
            "docs/RULES.md §255"),

        new("VS0220", "A warning, because it fires for any bundle in the index whether or not this program links it. The error is VS0332, at the point an app actually folds two disagreeing declarations into one component.",
            "docs/RULES.md §252"),

        new("VS0411", "The other half of VS0220: the same thing under another name. `$Position2d` is a new component nothing reads — hosts, collision and Coop look for `$Position` — so the identity silently does not draw, move or sync. Fires only for a standard name plus copy words (`My`, `Data`, `Component`, `2d`, `3D` …), so `$Player` and `$PoolSize` are left alone. A warning: rename it to say what is different if it truly is.",
            "docs/VOCABULARY.md — lookalike names"),

        new("VS0424", "A note, not a warning (D36). The registry (vein-registry/Registry.vein) already has this word, and yours fits it: a shape unifies with it by name, a mark is its one mark, an event with fitting fields takes its bare key. So your declaration changes nothing — remove it, and the word still works, from the registry, as it does in every other bundle.",
            "docs/SYNTAX-DECISIONS.md — D36, the registry"),

        new("VS0425", "A note, not a warning (D36). The registry has a word of this name with other fields. Yours stays yours: an event stays your bundle's own (bundles hearing the registry's never hear it), and a shape will clash (VS0332) in any app that also links a bundle using the registry's. Use the registry's fields, or name yours for what is different.",
            "docs/SYNTAX-DECISIONS.md — D36, the registry"),

        new("VS0426", "A note (D36, converging). Two bundles that each SHARE an event of one name, with fields that fit (the same type and default where both have a field, a default on a field only one has), are one event — the bare key, so each hears the other's emits. Yours and another bundle's do not fit, so they stay two events that share a word (samples/bundle_collisions). If they mean the same thing, make the fields fit; if many bundles need it, propose it to the registry.",
            "docs/SYNTAX-DECISIONS.md — D36, the registry"),

        new("VS0427", "A keyed mark (D37, `keyed(\"…\") mark #AcmeKey`) is given only by the bundle that declares it, and only to a sender whose secret opens it. So no other bundle may `mark`/`unmark` it, carry it on a shard declaration, or have the project's vein.marks hand it out — that would let anyone who knows the NAME hold the key. Reading it is free everywhere: `audience #AcmeKey`, `carries #AcmeKey`, `target … #AcmeKey`. To hold it, send the issuer the secret it gave you.",
            "docs/SYNTAX-DECISIONS.md — D37, keyed marks"),

        new("VS0428", "`secret opens #M` compares a string with the secret vein.keys binds to a keyed mark. Only the bundle that declares #M may ask it, so no other code can try secrets against it; and #M must be keyed. `mark h.from #M` (give the mark to the shard that sent what was heard) is for a keyed mark only — a plain mark goes on this bundle's own shards (`mark !Shard #M`) or on an entity.",
            "docs/SYNTAX-DECISIONS.md — D37, keyed marks"),

        new("VS0429", "A keyed mark with no secret: the project's vein.keys has no `#M = \"…\"` line and VEIN_KEYS names no file, so nothing can ever open it. A warning, because a deployment may supply VEIN_KEYS. `veinc keys new #M` writes a strong secret and keeps vein.keys out of git.",
            "docs/SYNTAX-DECISIONS.md — D37, keyed marks"),

        new("VS0430", "`keyed(\"…\")` goes on a MARK: it makes the mark a key only its secret gives. A shape, an event or a builder is shared with `shared(\"…\")`.",
            "docs/SYNTAX-DECISIONS.md — D37, keyed marks"),

        new("VS0422", "A bare `hear @E` resolves @E through the bundle's own declarations and its `need`s. When neither has it, the hear listens on the bare name — the runtime's own events (`@Ticked`) arrive that way — while a bundle that DECLARES @E emits it under its own name, so the two never meet and the hear never runs. A warning, because a capability bundle hears its principal's events by name and those meet at the link.",
            "docs/ai/1-LANGUAGE.md §2, row 25"),

        new("VS0423", "Every event carries an envelope: `source` and `origin` (who emitted it, and from where) and `from` (provenance). A field the event declares under one of those names, as an Entity, takes the envelope's place; the interpreter keeps it, but a host reading the event (VeinGame.EventsOf, VeinWagon's answers) takes it for the envelope and drops it — so the kit's own tests pass and the API loses the field.",
            "docs/ai/3-DECISIONS.md §4"),

        new("VS0421", "`near` is a place, and only `on` takes one (D35): `target $Shape on near(who, r) as x` walks every identity within r of who, from a grid both runtimes keep. Anywhere else there is nothing to call — `near` is not a function that answers a list to count or keep, so a local or `fn` of that name stays the program's own.",
            "docs/ai/1-LANGUAGE.md §17.9 — who is near"),

        new("VS0412", "An SF runs in its caller (rule 20b), so a shard var it names is the CALLING shard's — both runtimes compile it into each shard that calls it. A shard that calls it WITHOUT that var reads nothing there, and its compiled copy cannot build. A warning: give that shard the var, or pass the value as a parameter.",
            "docs/RULES.md — rule 20b, an SF runs inline"),

        new("VS0413", "A shard's vars are its own: nothing is shared or static between shards. Another shard naming one read nothing (empty, zero) in the interpreter, without a word, and compiled code could not build it. Share through data instead: a $Shape on an identity, an event, or a tune setting read as !Shard.name.",
            "docs/RULES.md — rule 18e, settings"),

        new("VS0332", "Unifying by bare name is deliberate — it is how a capability bundle sees the principal's data (rule 15b). Unifying two declarations that DISAGREE is a name clash wearing that feature's costume: one bundle would silently win by module order, and the other's shards would read fields the component does not have. So the app does not link.",
            "docs/RULES.md §252"),

        new("VS0237", "A builder with no `mark` and no output channel EMITS `@<Name>` carrying its params (rule 5) — a deliberate form, and `*Vein.Rest.Db.&Connect` is one. What is wrong here is that shape with nowhere for the event to go: not shared, so no other bundle can hear it by path, and nothing in this compilation hears it either. So `bring` runs, the world stays empty, and the language being total, nothing is an error.",
            "docs/RULES.md — rule 5, a builder's output field"),

        new("VS0336", "Loaded twice, a bundle is parsed, lowered and merged twice — both copies' shards take the same qualified name, and the runtime registers both. Every reaction and schedule in it would run twice, compounding, with nothing to say so.",
            "docs/RUNTIME.md §5 — app link"),

        new("VS0337", "The linker merges bundles BY NAME, so two files claiming one name cannot be told apart — the same argument VS0310 makes for one bundle found in two search roots. There is no spelling that picks one, so one of them has to go.",
            "docs/RUNTIME.md §5 — app link"),

        new("VS0338", "`use` named a bundle without its author, so it matched every author's bundle of that name at once, and it validated nothing — a misspelled `use` was silent until each call site failed separately. `need \"Author.Bundle\"` says both halves and is checked where it is written.",
            "docs/RULES.md — rule 18"),

        new("VS0339", "The author is what tells two authors' bundles of one name apart, which is why it is not optional. It is the `by` line in the bundle's own declaration.",
            "docs/RULES.md — rule 18"),

        new("VS0340", "Reported at the DECLARATION, which is the whole point of naming a dependency. Under `use` this was silent: the name went into a list used only as a filter over the folder index, so a name matching nothing simply never matched, and the failure surfaced later as VS0234 at each call that needed it — a misspelled bundle read as a broken call.",
            "docs/RULES.md — rule 18"),

        new("VS0221", "Only an identity template can be bound with `as`; a fragment builder has no identity to bind.",
            "docs/RULES.md §82"),

        new("VS0222", "A count cannot be combined with `as`, because the name would bind only the last one made.",
            "docs/RULES.md §82"),

        new("VS0223", "The top of a shape-including block admits `bring` and `target` and refuses everything else.",
            "docs/SYNTAX-DECISIONS.md §317"),

        new("VS0225", "`&Builder.param` names that builder's parameter, so every bring in the block has to be that builder.",
            "docs/RULES.md §206"),

        new("VS0226", "Two includes give a parameter of the same name, and the short forms refuse to guess between them. `&Builder.$Shape.param` narrows to one.",
            "docs/RULES.md §210"),

        new("VS0227", "An emit's field names are checked against the event's declaration; the message names what the event does take.",
            "docs/RULES.md §353"),

        new("VS0228", "Positional binding means only a TRAILING run of parameters can be optional, so a short call leaves the last ones empty rather than the ones you skipped.",
            "docs/RULES.md §352"),

        new("VS0229", "A `fn`/`SF` parameter cannot carry a default, so the count is exact both ways — and the language is total, so a missing argument reads as empty instead of failing. Checked the same for a local call, a `*A.B.P.` path and a bare name a `need` widened.",
            "docs/RULES.md — rule 26"),

        new("VS0230", "Checked against the parameter's declared type — `bring Row(42, \"words\")` with those the other way round is the case this catches.",
            "docs/RULES.md §355"),

        new("VS0231", "`base` takes a parameter's DEFAULT. Without one there is nothing to take, so it falls back to a typed zero — which is legal and rarely what was meant.",
            "docs/RULES.md — `base`"),

        new("VS0233", "The whole value of an ascription is that its fields get checked, so a shape that does not exist checks nothing.",
            "docs/RULES.md §391"),

        new("VS0234", "A name that is neither built in nor declared by any `fn`/`SF`. The call would answer nothing — empty text, zero, false — and a program full of them compiles, builds and runs in silence, which is how a typo'd `isNumbre` guard let every value past.",
            "docs/RULES.md — built-ins"),

        new("VS0235", "The built-ins are total: a wrong argument count answers an empty value rather than failing, so `substring(s)` is \"\" and `int()` is 0. Defined, but indistinguishable from a real answer — which is why the count is worth saying out loud.",
            "docs/RULES.md — built-ins"),

        new("VS0236", "A query's binding reads fields, and the shapes it names are what give it fields to read — `target #Enemy as e` leaves `e` with nothing on it. It was also silently skipped by the C# backend, which has no query-by-mark, so the same program did one thing interpreted and another compiled.",
            "docs/RULES.md — target"),

        new("VS0349", "Deliberate, not missing: an fn names its result after the WORD `return`, the same word its body gives it back with — `fn f(x: int) return int { … }`. VeinScript has no arrows and no lambdas; every function is declared and named.",
            "docs/SYNTAX-DECISIONS.md — D16"),

        new("VS0006", "Deliberate, not missing: logic is spelled in words, so inequality is `not (a == b)` and negation is `not x`. `!` alone is still not an operator: `!Name` is the shard sigil (D19), which only an `audience` list takes. The lexer still hands the parser the token you meant, so this is one error rather than a cascade about braces.",
            "docs/SYNTAX-DECISIONS.md — D12"),

        new("VS0007", "Builders and events can include a `$Shape`; a shape body takes fields only, because components unify by bare name and an include would be a second definition of the same component. Put the include one level out, in the builder or event that carries this shape.",
            "docs/RULES.md — 15b"),

        new("VS0008", "`not` takes a unary operand, so `not x == y` is `(not x) == y`. For a number the two readings agree by accident; for a string `not name == \"\"` is false for every input. The parentheses are the whole difference.",
            "docs/SYNTAX-DECISIONS.md — D12"),

        new("VS0320", "A name is one declaration — there is no overloading, and the second used to replace the first without a word. Defaults give \"fewer arguments\", a variant (`from`) gives \"some arguments fixed\".",
            "docs/RULES.md — rule 7d"),

        new("VS0348", "A shape is one component per identity, so this attach REPLACES the one already there — never a second copy — and a replacement is the whole component: unwritten fields take the shape's default. Often intended (rewiring a handler); to change one field instead, assign it.",
            "docs/RULES.md — rule 11b"),

        new("VS0347","`?` is the Workbench's key for SEEING a signature — typed after `emit @E`, `bring X` or `attach $S to e`, it writes every field and is gone. Saved, it used to fill the rest with zeros silently, hiding the very fields it exists to show. The Quick Fix writes them.",
            "docs/TOOLING.md — `?`"),

        new("VS0344", "A builder, fn or SF binds BY POSITION, so a bundle swapping two parameters of the same type passes the count check and the literal check and changes what the call means. vein.lock is the only record of the order this call was written against. Accepting the new order fixes nothing by itself — fix the arguments first.",
            "docs/RULES.md — rule 20a"),

        new("VS0345", "Nothing moved, so the call still passes each value where it did — but a name, a type or the count changed under it. Read what the bundle changed, then accept it; until then the lock keeps saying so.",
            "docs/RULES.md — rule 20a"),

        new("VS0350", "`mute X` and `mark !X #M` are checked when you compile, because the string `e.from.name == \"Combat\"` was not: a typo there never matches and nothing says so. Only this bundle's shards can be named this way — another bundle's shards are its own business (a group is reached with `mute #Mark` instead).",
            "docs/SYNTAX-DECISIONS.md — D18"),

        new("VS0351", "A shard and a bridge may share a name (VS0320 keys the kinds apart), but `mute` and an `audience` `!` take a bare name and would have to guess which one is meant. Renaming one is the only way to say.",
            "docs/SYNTAX-DECISIONS.md — D18"),

        new("VS0352", "An `audience` barrier that names a shard nobody declared is silent in the worst way: `not !Ledgr` blocks nothing, `!Ledgr` admits nobody, and both read like a barrier doing its job. A bare `!Name` is this bundle's shard; another bundle's is `*Author.Bundle.!Name`.",
            "docs/SYNTAX-DECISIONS.md — D19"),

        new("VS0354", "`mute #M` is a standing rule over whoever carries #M, so a misspelt mark is a rule over nobody — the menu opens and the game keeps running. Only a warning, because in an app the carriers may be another bundle's; `mark #M` declares that they exist.",
            "docs/SYNTAX-DECISIONS.md — D20"),

        new("VS0353","A qualified `*Author.Bundle.!Name` names another bundle's shard, which the bundle's own compile cannot see, so linking is the first place it can be checked. A name no linked bundle declares never matches.",
            "docs/SYNTAX-DECISIONS.md — D19"),

        new("VS0355", "`tune(\"…\")` marks a SETTING: a shard's own `var` or `let`, whose starting value a project changes in `vein.settings`. On anything else — a bundle-level declaration, a shape field, a statement — there is no shard state for it to set.",
            "docs/SYNTAX-DECISIONS.md — D21"),

        new("VS0356", "A setting's starting value is the default the Settings panel shows and the literal `vein.settings` replaces. A computed value (`2.0 * base`, a call) has neither a single value to show nor one to replace, so a setting starts from a literal.",
            "docs/SYNTAX-DECISIONS.md — D21"),

        new("VS0357", "Every `vein.settings` line names a setting by `[Author.Bundle]` and `Shard.var`. A line that names none — a renamed shard, a typo, a bundle no longer needed — changes nothing, so it is reported rather than silently kept.",
            "docs/SYNTAX-DECISIONS.md — D21"),

        new("VS0358", "A `vein.settings` value must be a literal of the setting's type (an int is accepted for a float). One that is not would change the program's meaning or fail at run time, so the source's default is used and the line is reported.",
            "docs/SYNTAX-DECISIONS.md — D21"),

        new("VS0377", "`by Vein` is how the standard library is written, so a bundle claiming it outside the stdlib folder would read as the stdlib to every program that needs it. A stdlib file may be copied and changed — as YOUR bundle: give it your own author (`by you`) and `need` it by that name.",
            "docs/RULES.md — rule 18d"),

        new("VS0378", "The compiler carries the standard library it was built from and compares the one it loads with it. A difference means every program on this machine runs against a stdlib nobody else has — restore it, or, when working on the language itself, rebuild the compiler from it.",
            "docs/RULES.md — rule 18d"),
    };

    private static readonly Dictionary<string, DiagnosticNote> ByCode =
        Notes.ToDictionary(n => n.Code, StringComparer.Ordinal);

    /// Background for a code, or null when there is nothing to add beyond the message itself.
    public static DiagnosticNote? For(string? code) =>
        code is not null && ByCode.TryGetValue(code, out var note) ? note : null;

    /// Every code with a note, for tests and for a listing.
    public static IReadOnlyList<DiagnosticNote> All => Notes;
}
