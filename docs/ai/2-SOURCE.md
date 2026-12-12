# VeinScript for an AI — part 2 of 3: the source

> Part 2 of 3 — 1 the language (`docs/ai/1-LANGUAGE.md`) · **2 the source** (this file) · 3 the decisions
> (`docs/ai/3-DECISIONS.md`). Read this before changing the compiler, a runtime, a host or an editor. It is a map,
> not the territory: every path below was checked on 2026-11-04 (`df0f430`), the rules runner's on 2026-11-08, the `.vss` loader and the Connectome on 2026-12-02; if one has moved, `grep` for the
> class name — the doc comments at the top of each file are written to be found and read.

The repo's own rules are in `CLAUDE.md` (never recursive deletes; build, test and corpus commands). Read it first.

---

## 1. The repo at a glance

`VeinScript.sln`, everything **net8**. The language is C#; the standard library and every sample are `.vein`.

| Project | Lines | What it is |
|---|---|---|
| `src/Vein.Compiler` | ~40k | the whole language: lexer, parser, lowering, checks, IR, **the interpreter**, the **C# backend**, project files, editor tooling, the LSP |
| `src/Vein.Runtime.SECS` | 2k | what COMPILED programs run on: `VeinWorld.cs` (phases, commit, events, folds, threads, profiler); `VeinQuery.cs` (one per distinct `target`, emitted in `__VeinQueries`: its population is kept and updated per changed identity, docs/PERF.md "Targets that update") |
| `src/ShardECS.SECS`, `ShardECS.Contracts` | 4k | the vendored ECS storage `VeinWorld` sits on |
| `src/Vein.Jit` | 0.3k | `VeinBuild`: emit C#, compile it with Roslyn in-process (what a host uses) |
| `src/Vein.Hosting` | 2.5k | engine-neutral hosting: `VeinGame` (open, step, input, entities, models, mirrors), interpreter or compiled runtime; `VeinRules` (kits answering a request, D34) |
| `src/Vein.Cli` | 1.5k | `veinc` — `Program.cs` dispatches every command; `.\veinc.cmd <cmd>`. References Vein.Hosting for `serve`'s rules (D34) |
| `src/Vein.Workbench` | 13k | the Avalonia IDE (editor, ▶, Flow tab, assistant, desktop-program runner) |
| `src/Vein.Cloud`, `src/Vein.Coop` | 2k | publishing and the assistant API; LiteNetLib co-op transport |
| `src/Vein.Tests`, `src/Vein.Jit.Tests`, `src/Vein.Coop.Tests` | | xUnit; the main suite is ~2,450 tests |
| `stdlib/*.vein` | | the standard library (`Vein.Console`, `Vein.Core`, `Vein.Transform`, `Vein.Game`, `Vein.Desktop`, …) |
| `samples/` | | every file compile-tested by `SamplesTests`; the runnable spec |
| `tools/*.sh` | | the gates (§5) and packing (§6) |
| `editors/vscode` | | the VS Code extension: grammar + a client for `veinc lsp` |

Engines and game code live in OTHER repos, in folders beside this one (§7); they consume this repo as packages only.

---

## 2. The pipeline — one `.vein` program, start to finish

```
text ─► Lexer ─► Parser ─► BundleLoader ─► Lower ─► Semantics/Resolve ─► (AppLinker) ─► IrModule (the HIR)
                    AST    + fragments,    AST→HIR,     types on every      apps and          │
                           templates,      every check  expression          `need`s linked,   ├─► Interp            (interpreter, whole language)
                           views           (most VSxxxx)                    hear rounds       └─► CSharpBackend ─► C# ─► Roslyn (Vein.Jit) ─► VeinWorld (compiled)
```

| Stage | Where | Notes |
|---|---|---|
| **Lex** | `Lexing/Lexer.cs` (`Keywords`, `KeywordNames`), `TokenKind.cs` | newline is a token (`Term`): statements end at newlines (D7). Sigils `$ # @ & ! * ~` lex into their own kinds (`ShapeRef`, `MarkRef`, `EventRef`, `ShardRef`…) |
| **Parse** | `Parsing/Parser.cs` (recursive descent, one method per production of `docs/LANGUAGE.md` §7), `Ast.cs` | contextual words (`run once`, `every`, `order`, `group`, `carries`, `owns`…) are matched as `Ident` by TEXT, so they stay legal names. `InsteadOf` (Parser.cs:83) suggests a rename for every reserved word |
| **Load** | `Project/BundleLoader.cs` | a bundle = its main file + `shards/`, `publicators/`, `formats/` fragments (merged BEFORE the main file). A `.vss` main file becomes a bundle of template copies first (`Project/VssFile.cs`, D39; also called by `AppLinker.ParseUnit` and `VeinCompilerService`). `TemplateExpand.cs` (D27, run at the start of `Lower.LowerBundle`) and `ViewDesugar.cs` (D26) rewrite into plain shards |
| **Lower** | `Ir/Lower.cs` (4.5k lines) + `Lower.Declared.cs`, `Lower.Lock.cs`, `Lower.Signatures.cs` | AST → HIR (`Ir/Hir.cs`). Desugars the IOP surface (`target`, `mark`, `emit`, folds…) and raises nearly every diagnostic. **One `Lower` per bundle** (state is per bundle). Loads the project files from `_projectDir` (`vein.settings`, `vein.marks`, `vein.order`) |
| **Resolve** | `Semantics/Resolve.cs` | puts a `ResolvedType` on every expression; run from the end of `LowerBundle`, so nothing can skip it. `SamplesTests` demands ≥99% typed |
| **Link** | `Ir/AppLinker.cs` | an `app` manifest, or one bundle that `need`s installed ones (`LinkNeeds`), becomes ONE module. Shards with clashing names get qualified. `HearRounds.Link` stamps every hear's round BEFORE the merge (it forgets which bundle a shard came from) |
| **Interpret** | `Ir/Interp.cs` (3.6k) | both loops: the clock (`run once`, `each tick`, `settled`, `every N`) and the event queue (FIFO, D30), a commit per event and per phase |
| **Compile** | `Backends/CSharpBackend.cs` (+ `.Collections`, `.Weaving`) → `Vein.Runtime.SECS/VeinWorld.cs` | one C# class per shard, per component, per event; `World.On(...)` subscribes hears with their lane, access, round, audience gate. `docs/BACKEND-CONTRACT.md` is the agreement between the two runtimes |

**The HIR** (`Ir/Hir.cs`, `docs/IR-SPEC.md`): `IrModule { Types, Functions, Shards, Start, Orders }`. A shard is
`IrShard { Name, State, Methods, Attrs }`; a hear or schedule is an `IrFunction` whose behaviour is in its
**attributes**: `@hear(eventKey)`, `@settled`, `@round(k)`, `@group(n)`, `@audience(…)`, `@schedule(…)`, `@at(file,line)`,
and on the shard `@key(Author.Bundle.Name)`, `@carries(shapes, marks)`. `veinc ir <file>` prints it; `tools/check-ir.sh`
pins golden dumps.

### Rules shared by both runtimes — ONE implementation each

When the interpreter and the compiled runtime must agree, the rule lives in one class both call:

| Rule | Class |
|---|---|
| payload folds (D31) | `Ir/PayloadFold.cs` |
| hear rounds and groups (D33) | `Ir/HearRounds.cs` (stamping); the round LOOP is mirrored in `Interp` and `VeinWorld.HearEvent` |
| a write clash (two shards, one unfolded field) | `Ir/WriteClash.cs` |
| values, lists, `~` collections | `Ir/VeinValues.cs`, `Ir/ListOps.cs`, `Ir/Collections.cs`, `Ir/VeinMap.cs` |
| `weave` (D23) | `Ir/Weave.cs`, `Ir/Weaver.cs` |
| which units may run on a worker | `Ir/Lanes.cs` (P3/P6 of `docs/MULTITHREADING.md`) |
| keyed marks (D37) | `Parser.TryParseDoc` (`keyed`, contextual) and `opens` beside `carries`; `OpensExpr`; `Lower.KeyedIssuer`/`NotGivenHere`/`CheckKeyedSecrets`, `mark h.from` → `MarkShard(h.from.key)`; `Project/KeysFile.cs` (vein.keys, VEIN_KEYS, constant-time `Opens`); runtime call `Opens` in `Interp` and `VeinWorld.Opens`; `Vein.Cli/KeysCommand.cs` |
| the registry (D36): ambient words, one memory | `vein-registry/Registry.vein`; `Lower.UsedHits`/`RegistryWord`/`IsRegistryCopy`/`CheckRegistryCopies`; `BundleIndex.IsRegistryRoot`; `Vein.Hosting/StdlibCache` unpacks it; converging shared events `Lower.MergedShared`/`EventsFit` (VS0426); the service client `Tooling/RegistryClient` (veinc vocab propose/gate, LSP `vein.proposeToRegistry`); the service is the sibling repo VeinRegistry |
| the vocabulary, searched and proposed (D32 stage 3) | `Tooling/VocabCatalog.cs` (`veinc vocab`, `Vein.Cli/VocabCommand.cs`); the game bundle is `Vocabulary.GameBundle`. `LoadEverything` adds builders (via `Signatures`), functions and formats; `RenderProject`/`WriteProject` write `.vein/WORDS.md` (`veinc words`, `Vein.Cli/WordsCommand.cs`, and after `new`/`restore`/`add`/`remove`); the Workbench's Words tab is `Vein.Workbench/WordsPanel.cs` |
| VeinAtlas from the compiler side (VeinResolver) | `Tooling/AtlasClient.cs`: finds `veinatlas` (VEIN_ATLAS or a build beside the repo), runs it with a timeout, parses its `--json` answers. Used by `veinc resolve` (`Vein.Cli/ResolveCommand.cs`, forwards everything), `vocab gate --resolver` (judged by `Tooling/PublishPolicy.cs`, the project's `resolver.json`) and the Workbench's Resolver tab (`Vein.Workbench/ResolverPanel.cs`). The compiler never takes the atlas's SQLite in. `LibraryPackage.Restore` is transitive (nuspec dependencies, semver 2) and pins `package <Id> <Version> sha256:<hash>` in `vein.lock` |
| who is near, `on near(who, r)` (D35) | `Ir/PlaceGrid.cs` — fed by `EntityStore.Places` and the compiled `VeinWorld.Places` (set by generated `__Places`) |

Anything else that both runtimes do is written twice; `tools/check-backend.sh` is what keeps the two equal.

---

## 3. How to change the language — recipes

**A new diagnostic.** The next free code is **VS0435** (VS0434 is the highest on 2026-12-02;
`grep -rhoE '"VS0[0-9]{3}"' src/Vein.Compiler | sort -u | tail -1`). Raise it in `Lower` with `_diag.Error` /
`_diag.Warning` and a message that names the fix. Then: a test, a line in `docs/RULES.md` and/or the decision in
`docs/SYNTAX-DECISIONS.md`, and a row in `docs/ai/1-LANGUAGE.md` §15 if a writer will meet it. Diagnostics about a
project FILE are added once per compile (an app's bundles share one `DiagnosticBag`): see `Lower.CheckProjectFiles`.

**A new keyword.** `Lexer.Keywords` + `TokenKind` + the parser; an `InsteadOf` entry (Parser.cs:83 —
`SilentDeclarationTests` compiles every suggestion); the editors: `editors/vscode/syntaxes/veinscript.tmLanguage.json`
(`keywords`), `src/Vein.Workbench/Assets/VeinScript.xshd` (`<Keywords>`). `EditorsTests` and `SyntaxThemeTests`
fail until all agree with `Lexer.KeywordNames`. **Prefer a contextual word** (match `Ident` by text, as `order`/`group`
do): it breaks no program that uses the word as a name. Colour it in place with `SemanticPaint` (`Role.Keyword`) and a
look-ahead rule in the two grammars.

**A new runtime behaviour.** Both runtimes, always: `Interp.cs` and `CSharpBackend.cs` + `VeinWorld.cs`. Write a sample
that prints what it does, add it to `CASES` in `tools/check-backend.sh` (interpreter vs compiled at 1 and 4 threads).
Never claim "compiled" from `veinc build` — that exe embeds the interpreter.

**A project file** (like `vein.order`, `vein.marks`): `Project/<Name>File.cs` modelled on `OrderFile.cs` (`Locate`
beside `SettingsFile.Locate` = beside the nearest `.veinproj`), loaded in `Lower` from `_projectDir`. Warnings for
lines that do nothing.

**A stdlib member.** `stdlib/<Area>.vein`, in a `publicator` with `shared("…")` (≤160 chars, VS0243). Built-ins the
language itself provides (`spawn len random join pick here`) are `Interp.PrebuiltNames`; a `need` can never rebind them
(VS0217).

**Editor features.** One brain, `Tooling/` (completion, hover, symbols, `EventFlow`, `SemanticPaint`, quick fixes),
served three ways: `Lsp/LspServer.cs` (`veinc lsp`, VS Code), the Workbench (`src/Vein.Workbench`), and Godot
(`VeinGodot/addon-src/Vein.Godot.Editor`, through the `Vein.Hosting` package). A new `SemanticPaint.Role` needs a
colour in all three (Workbench: a named colour in the `.xshd`, matched by role name).

---

## 4. Where to look first, by question

| Question | Start at |
|---|---|
| what does `veinc X` do | `src/Vein.Cli/Program.cs` (`case "X":`) |
| why is my program rejected | the VS code → `grep -rn '"VS0xxx"' src/Vein.Compiler` |
| how is `target`/`mark`/`emit` lowered | `Lower.cs` (`LowerStmt`, `LowerHear`, `LowerShardLike`) |
| why does compiled differ from interpreted | `CSharpBackend.cs` vs `Interp.cs` for that construct; `docs/BACKEND-CONTRACT.md` |
| how events are delivered | `Interp.Drain` (around the `PAYLOAD FOLDS` comment); `VeinWorld.Drain` / `HearEvent` |
| how a host runs a game | `Vein.Hosting/VeinGame.cs`; `docs/HOSTING.md` |
| how a served program asks kits (`@AskRules`) | `Interp.DoRules` → `HostRequest`, set by `Vein.Cli/ServeCommand.cs` to `VeinRules.Answer`; the world in `Vein.Hosting/VeinRules.Set.cs` (`RulesSet`, lanes, the diff) |
| how a stranger's site is held in (`veinc serve --guest`) | `Interp.Guest` / `Interp.Guesting` (env, peers, kits, folder cap), `NetHttp.Guarded` + `IsPublic` (public addresses only, checked where it connects), `ServeCommand.GuestLimits` (steps, seconds, answer size) and `ServeCommand.Fresh` (reload on change); `Vein.Tests/GuestServeTests.cs` |
| which bundles a program links | `Project/AppResolver.cs`, `Project/BundleIndex.cs` (`bundles/` beside the program) |
| what a `.vss` becomes, which template a `!Name` is | `Project/VssFile.cs` (`TryParse`, `Templates`); D39 in `docs/SYNTAX-DECISIONS.md`, `docs/VSS.md` |
| what templates exist and how they relate | `Tooling/Connectome.cs` (`veinc connectome`), on `ExecutionModel.Analyze(bundle, outside)`; a faculty's facts (VeinContract) from a set of them: `Tooling/FacultyFacts.cs` (`--faculty`) |
| what a frame costs | `VEIN_PROFILE=1` on a compiled run (`VeinWorld.ProfileReport`); `docs/PERF.md` |

---

## 5. The gates — run before a commit to the compiler

| Command | What it proves | Time |
|---|---|---|
| `dotnet build VeinScript.sln` | it builds | 1 min |
| `dotnet test src/Vein.Tests` | ~2,450 tests | 2–4 min |
| `bash tools/check-ir.sh` | golden IR dumps unchanged | 1 min |
| `bash tools/check-backend.sh` | every sample in `CASES` prints the same interpreted, compiled, and compiled on 4 threads | 10 min |
| `bash tools/check-corpus.sh` | every `.vein` in every repo listed in `corpus.txt` (sibling folders, `../VeinTera` …; a missing one is skipped) still checks | 5 min |
| `bash tools/check-hearer-order.sh` | which programs depend on hearer order (runs each twice) | long |
| `bash tools/check-perf.sh` | interpreter and compiled speed on `samples/bench_folds.vein` | 5 min |
| `bash tools/check-churn.sh` | what a mark change costs compiled targets, 1k–1M identities (`samples/bench_churn.vein`; `BEFORE=<checkout>` compares) | 10 min |
| `dotnet test src/Vein.Jit.Tests` | Roslyn compilation of emitted C# | |

To show a behaviour change is only what you meant, copy `src/Vein.Cli/bin/Debug/net8.0` aside BEFORE the change and
run the corpus with both builds (`VEINC=<copy>/veinc.dll`). `check-perf.sh` builds Release: it fails while VS Code's
language server (`src/Vein.Cli/bin/Release/net8.0/veinc.exe lsp`) holds the Release folder — don't kill that process,
measure another way.

---

## 6. Packages — how the other repos get a change

- `bash tools/pack.sh` packs `Vein.Compiler`, `Vein.Runtime.SECS`, `Vein.Hosting`, `Vein.Jit`, `Vein.Cloud`, `Vein.Cli`
  (the `veinc` tool) and ShardECS as `0.1.0-dev.<timestamp>` into a local package folder, `~/VeinFeed`
  (`%USERPROFILE%\VeinFeed` on Windows); consumers list it as a source in their `nuget.config`.
- Consumers float on `0.1.0-*`: after packing, `dotnet restore <proj> --force-evaluate` there, and
  `dotnet tool update vein.cli` where the repo pins `veinc` as a local tool (`.config/dotnet-tools.json`).
- `VeinGodot/tools/pack-addon.sh` packs the Godot addon (`Vein.Godot`, `Vein.Godot.Editor`) the same way;
  `VeinScriptBundle/tools/pack.sh` packs the reusable bundles (`Vein.Bundles.*`).
- The VS Code extension is an installed `.vsix` copy: `cd editors/vscode && npm run package &&
  code --install-extension veinscript-0.1.0.vsix --force`.

---

## 7. The other repos (each its own git repo, in a folder beside this one: `../VeinGodot`, `../VeinTera` …)

| Repo | What | Relation |
|---|---|---|
| `VeinGodot` | Godot 4.7 .NET addon: VeinScript rules in a Godot game, and Godot as the IDE | packages only, never a ProjectReference (keep VeinScript engine-neutral) |
| `VeinScriptBundle` | reusable bundles: `Vein.Bundles.Core/Game/Web/Rpg/Net` (net.Coop…) | packages; its own `tests/*.sh` |
| `VeinTera` | 4-player co-op action game (Tera-like feel) — the language's stress test; load test in `docs/LOADTEST.md` | packages; in `corpus.txt` |
| `VeinFarm`, `VeinCards`, `VeinShowdown` | games written for practice | in `corpus.txt` |
| `VeinChain`, `VeinDNA`, `VeinDesktop` | an identity chain, bundles-as-genes, desktop samples | in `corpus.txt` (some) |

Game code stays in its game repo, never in this one. A language bug a game finds is fixed HERE, with a sample and a
test, and the game is added to `corpus.txt` so the next compiler change is checked against it.

---

## 8. Traps that cost time before

- `samples/.veinproj` (untracked, made by the Workbench) makes `samples/` look like one project: a sample that needs
  its own `vein.order`/`vein.marks` gets its own `.veinproj` (see `samples/hear_groups/`).
- An installed bundle under `bundles/` that hears an event must `need` the bundle declaring it, or the hear silently
  never runs. Tests compiling a sample must pass `ProjectDir` (as `veinc` does) or installed bundles are invisible.
- `veinc run` writes `vein.lock` beside the program the first time it uses something from `bundles/` — commit it.
- A `mute` / `mark !S` / `unmute` lands at the NEXT commit: a test that mutes in `run once` still sees that phase's work.
- Godot editor traps (lambdas on Godot objects, assembly unload) are in VeinGodot's own notes; run its
  `tests/run-reload.sh` unfiltered.
