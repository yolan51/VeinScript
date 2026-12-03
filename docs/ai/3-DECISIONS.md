# VeinScript for an AI — part 3 of 3: the decisions

> Part 3 of 3 — 1 the language (`docs/ai/1-LANGUAGE.md`) · 2 the source (`docs/ai/2-SOURCE.md`) · **3 the
> decisions** (this file). Read this before PROPOSING anything: a new keyword, a syntax, a feature, a design. Most
> ideas an AI reaches for first have been weighed already, and several were refused by the owner in so many words.
> The full record is `docs/SYNTAX-DECISIONS.md` (D1–D39); this file is the index and the reasons, as of 2026-12-02.

---

## 1. How the owner works — the standing rules

These come from the owner, each after a concrete case. They override convenience and any default habit.

1. **Check what is settled before offering options.** Grep `docs/SYNTAX-DECISIONS.md`, `docs/LANGUAGE.md` and
   `docs/RULES.md` for the construct first, and never offer an option a decision rules out.
2. **"C does it" is not an argument.** No `!=`, `!x`, `&&`, `;`, `for (…)`, `class`, `->`, lambdas, function values,
   `std*` names. VeinScript is Identity-Oriented, not a C descendant (D3, D4, D5, D7, D12, D16).
3. **An SF emits; it never returns.** No `return` in an `SF` or a `hear`, not even an early exit: emit the next step
   as an event and handle it in its own `hear`. Deep nesting is answered the same way. Only `fn` returns.
4. **States are marks.** Every state and change of state is `unmark` / `mark`, queried with `target $X #State not
   #Other`. Never a text or bool field for "where it is" or "what it has done".
5. **Features in VeinScript, not C#.** When a feature hits a language limit, fix the language (or the runtime) and
   write the feature as a `.vein` bundle. C# is for what an engine host must do (sockets, frames, drawing, input) and
   for the compiler/runtime. **A product or service built on VeinScript is VeinScript too** (VeinWagon is `wagon.vein`
   on `veinc serve`, D34): C# only in the compiler, runtimes, hosts (Vein.Hosting, `veinc`) and engine bindings.
6. **VeinScript stays engine-neutral.** Godot and games live in their own repos and consume packages. Never a Godot
   package, `.tscn` or engine path in this repo; host needs go into `src/Vein.Hosting` with a headless test.
7. **Build from real friction.** The features that held up came from something hurting in a real program
   (VeinTera's damage pipeline → hear order; its crowd → the commit fix). "It sounds cool" is not enough: the owner
   turned down shard queries (`target !* #Gameplay`) and `carries !Shard` for having no user yet. When you propose,
   show the program that needs it — the corpus (`tools/check-corpus.sh`, `corpus.txt`) is where to look.
8. **The project overrides bundles in a file, not in their code.** The pattern of `vein.settings` (values),
   `vein.order` (when hears run), `vein.marks` (which shards carry a mark): one file per project, beside `.veinproj`,
   winning over every bundle — so a project can tune a library it cannot edit. With 100 bundles, nobody should
   have to hand-edit lists: defaults first, write only the exception (`group` 5 unless said).
9. **No English-phrase query keywords** (`owned by`, `under` — "it's ugly"), and no keywords as field names
   (`$Owner { by }` became `{ ownerId }`).
10. **Back builders with shapes**: `builder Card { $Card  markup = … }`, not loose parameters, so the same data can
    be attached, marked and queried.
11. **Game code stays in its game repo**; a language bug it finds is fixed here with a sample and a test, and the
    game joins `corpus.txt`.
12. **Never delete recursively** (`rm -rf`, `Remove-Item -Recurse` on globs). Only a scratch path you created, one
    exact path at a time. When in doubt, ask. (`CLAUDE.md`)
13. **Commit only when asked or when the approved plan says so; never push unless asked.** Work on `main`; end
    commit messages with the `Co-Authored-By` trailer the session gives you.
14. **No AI-instruction files (AGENTS.md…) in the owner's project repos** — those belong to the Workbench's
    assistant. This folder documents VeinScript itself.
15. **Answering the owner:** file references as plain paths (`samples/hear_groups/hear_groups.vein`, or the full
    absolute path on their machine) — markdown links show as "unsupported links" in their editor. Show progress early
    on long work; silence reads as nothing happening. When a question is a design question, give a recommendation,
    not a survey.

---

## 2. The decisions, one line each (`docs/SYNTAX-DECISIONS.md`)

| # | Decided | In one line |
|---|---|---|
| D1 | `name: Type` | for fields, params, lets — everywhere |
| D2 | `if` / `match … when` | `when` is only a match arm |
| D3 | `target`, `repeat`, `while` | no `for`, `in`, `loop` |
| D4 | `+=` and `folds` | `push` cut; concurrent writes reconcile by the field's fold |
| D5 | no `class` | data is shapes/types/events; behaviour only in shards |
| D6 | `fn` computes, `SF` emits | the split is a core principle, not a gap |
| D7 | newline ends a statement | no semicolons; continue a line by ending it with an operator or `,` |
| D8 | sigils `$ # @` (and `& ! * ~`) | core syntax, not decoration |
| D9 | brackets for lists and indexing | *(open: option a vs b; specs assume a)* |
| D10 | generics `<T>` | *(open, low priority)* |
| D11 | `enum` inside a shape | no top-level enums |
| D12 | logic is words: `not (a == b)`, `and`, `or` | `!` alone is never "not" |
| D13 | query order = spawn order | `by Shape.field` sorts |
| D14 | `ordered by &Builder.param { bring … }` | ordering what is about to be built |
| D15 | `do name(…)` calls an SF | an fn call stays bare (VS0341/0342) |
| D16 | `fn f(x: int) return int { … }` | no arrows (VS0349), no lambdas |
| D18 | `mute X` / `unmute X` | pause a shard of this bundle, from the next commit |
| D19 | `!Name` is the shard sigil | `audience !Ledger not *you.B.!Spammer` |
| D20 | a shard's marks are a group | `mute #Gameplay`, `mark !S #Banned`, `x carries #M`; **`vein.marks`** for shards you cannot edit (2026-11-04) |
| D21 | `tune("doc")` makes a setting | the project's values in `vein.settings` |
| D22 | `target $S on e as x` | one identity; `each tick as t` binds the clock |
| D23 | `format` · `loom` · `weave` | identities from a string (JSON, CSV…) |
| D24 | `~` collections | `~<list>`, `~<set>`, `~<ring N>`, `~<map>`; `owns`; flat walks |
| D25 | `target $S not #M` | a query excludes marks |
| D26 | `ShardView … on $S as x` + `socket !View(…)` | a view per identity |
| D27 | templates `from *A.B.P.!T`, `slot` | copy a shared shard or view |
| D28 | `tune n = v` at a copy; `!Shard.setting` in code | settings at the use site and at run time |
| D29 | `"HP: \(hp)"` | interpolation |
| D30 | the event queue stays FIFO | `emit next` / depth-first REFUSED: order work as identities in a state (`#Pending`) |
| D31 | payload folds; `hear @E settled` | every hearer reads the payload as it arrived; writes fold; registration order decides nothing |
| D32 | a shared vocabulary | standard shapes/marks hosts and kits agree on; lookalikes are VS0411; `*you.Bank.Talk.#Frozen` names whose mark at a use site (2026-11-07, VS0420). **Stage 2 built (2026-11-07):** a mark not shared or standard is private to its bundle. **Stage 3 (2026-11-11):** genesis.Core IS the game vocabulary; `veinc vocab` searches it, `veinc vocab propose` asks for a word; shapes grow additively (fields at the end, with defaults); no `contract` keyword — `shared` is the contract |
| D33 | hear order | rounds; group 1–10 (5 unless said); a bundle after what it `need`s; `order @E { … }`; `vein.order` |
| D34 | kits answer requests | stdlib Vein.Rules (`@AskRules` → `@RulesAnswered`/`@RulesFailed`, `@ListKits`); Vein.Hosting's `VeinRules` runs the world, only RULE bundles; `@Request`/`@Response` `headers`; `veinc serve` runs requests at once. A service (VeinWagon) is `.vein`, never a C# server (2026-11-08). `@ListKits { kit }` describes one kit; an answer carries the kits' SHARED events only, as it carries shared shapes only (2026-11-09) |
| D37 | keyed marks | `keyed("…") mark #AcmeKey`: every bundle READS it (audience, carries, target); only its bundle GIVES it (VS0427, vein.marks included), only after `secret opens #AcmeKey` (VS0428) — the secret in vein.keys (or VEIN_KEYS), read at run time, never in IR/C#. `mark h.from #K` marks the sending shard. The owner chose "whoever shows the secret" (2026-11-11); network keys later |
| D36 | the registry | `vein-registry/Registry.vein` (`by Vein`): words every bundle uses with NO declaration and NO `need` — one memory each: registry events are bare, registry marks one mark, a bundle's own copy that fits IS the registry's (2026-11-11). Notes VS0424/0425/0426, never warnings. genesis.Core's words moved there. Ask the Registry service (Desktop/VeinRegistry, `veinc vocab propose`, the editor quick-fix); a pending name asked again is support. Shared events of one name that fit merge (the owner: "Yes, merge"); publishing is the gate (`veinc vocab gate`), a different payload only warns. No `contract` keyword |
| D35 | who is near | `target $S on near(who, r) as x` — `on` takes a place (2026-11-10): every identity within r of who, never who, spawn order, where things stood at the last commit; a grid both runtimes share (`Ir/PlaceGrid.cs`). `near` is a word only after `on`; elsewhere VS0421. Chosen over a kept `$Near` collection and an invisible rewrite |
| D38 | a wallet in the browser | stdlib Vein.WebKeys: words that return browser statements (`walletScript`, `walletCarry`, `walletMake`, `walletRestore`, `walletSign`, `walletBackup`, `walletForget`) and `signable`/`unsignable`. Keys made and kept LOCKED in the browser, in Vein.Crypto's formats; the server prepares the exact text, the browser signs, the server `verify`s. The owner: "VeinScript for everything, no C#, no JS" (2026-11-12); a site's script comes from VeinScript words, as Vein.Web's `addNumber` |
| D39 | a `.vss` is a list of templates | `!Name` / `*A.B.P.!Name` per line, nothing else (VS0432); becomes `bundle <Stem> by you` of `from` copies named after their templates, needing each template's bundle and ITS needs (closes L1 for a `.vss`); values `[you.<Stem>] Name.setting`; own code in `shards/`; ambiguity VS0433, unknown VS0386, an owner running its own shards VS0434. The owner chose templates only, no kits or `need` lines (2026-12-02). `veinc connectome`: every template, its settings and words, relations labelled discovered-not-tested (`docs/VSS.md`) |

---

## 3. Refused or parked — do not propose again without new evidence

| Idea | Status | Why |
|---|---|---|
| `!=`, `!x`, `for`, `class`, `;`, `->`, lambdas, `std*` names | refused | rule 2 |
| an SF that returns, `return` in SF/hear | refused (VS0105) | rule 3 |
| `emit next @X` / a depth-first queue | refused (D30) | order is the program's to state with marks |
| `owned by`, `under`, other phrase keywords | refused | rule 9 |
| a per-hear `echo` keyword for payload rounds | refused (2026-11-03) | "why add the word everywhere" → automatic order by `need`, groups for exceptions |
| an operator-based fold (`+=` then `*=`) for rounds | refused (2026-11-03) | the owner wanted an order, not arithmetic rules |
| run-time changes of hear order | refused | edit time only, so the damage formula cannot change mid-fight |
| `audience group N` | refused (2026-11-04) | groups say WHEN a hear runs; marks say WHO may talk — tying them couples two settings |
| `target !* #Gameplay` (shards as queryable data), `carries !Shard` | parked (2026-11-04) | no program needs them (corpus: zero) |
| `emit @X to !Shard` | not proposed | the receiver chooses with `audience`; the sender does not pick listeners |
| a static VS0411 for shape-field write clashes | dropped | 63 false hits; the check runs at run time (`WriteClash`) |

---

## 4. Open — real gaps the work has found

- **A field written in a handler is not read back in the same handler** (found 2026-11-12, VeinChain chain.Players):
  §1 of 1-LANGUAGE says field writes are immediate, but `SF bump(e) { target $Count on e as c { c.Count.n = c.Count.n + 1 } }`
  called twice in one `each tick` adds 1, not 2, and a read after both still shows the old value — the writes land
  at the commit, last writer winning. So two `record`s for one identity in one handler kept one, and the history's
  hash chain only the last. The owner decides: make same-handler writes visible (as documented), or document it
  as the rule (counters fold, one write per field per handler). Until then: one write per field per handler.

- **A timer-only service cannot run headless** (found 2026-11-13, VeinChain watcher/watcher.vein): a root `veinc run`
  ends when its input ends unless it listens on the network (`Interp.Run`, "someone to hear from"). VeinWatcher's
  loop only has `every 5 { }` and HTTP fetches, so under systemd (no stdin) it stops at once, silently. Today it runs
  in a window (its input is the console) and its test feeds it an input that stays open. Keeping every program with
  an `every` block alive would hang `veinc run < file` for the samples that have one. The owner decides how a
  program says "I am a service: run on" (an opt-in event, a project setting, a `veinc run --service` flag…).

- **A shared builder that carries its bundle's PRIVATE mark**, brought by another bundle that also names that mark:
  the bring's mark lands under the bringer's name (D32 stage 2 renames by bundle, and the bring is inlined in the
  bringer). Share a mark a shared builder puts on what it builds.
- **A shared builder's `$Shape` includes resolve where it is BROUGHT** (VeinGenesis NOTES N4): `builder Plot { $Plot
  $Position … }` fails in a bundle that brings it (VS0210, then VS0204). Kits qualify another bundle's shape in a shared
  builder (`*Vein.Transform.Spatial.$Position`); the fix is to resolve the includes in the declaring bundle.
- **Attaching a shape the bundle cannot see is silent** (VeinGenesis NOTES N5): `attach $Owner to s { ownerId: b }`
  without `need "Vein.Core"` compiles, and the field reads empty.
- **A stdlib shape no code uses is not in the running world** (D34): its declaration is inlined only where code
  references it, so a host cannot attach `$Scale` to a program that never mentions it. VeinRules says so; a kit's own
  shapes are always there. A host meeting this needs the program to name the shape somewhere, or the linker to keep it.
- **Said since 2026-11-11, by warnings, not fixed:** a bare `hear` of an event from a bundle not `need`ed (VS0422), an
  event field `source`/`origin` of type Entity that hosts drop as the envelope (VS0423). Two kits declaring one event
  name is a catalogue's rule, not the language's (events are owned): VeinGenesis `tests/names.sh` checks its kits together. Still silent: two bundles'
  SHARED marks of one name merge with no word (brains' and farm's `#Idle`) — by design, as shared marks are one mark.
- **One `target` loop runs on one thread**: data-parallel loops are the other half of scaling. (The first half,
  the spatial query, is D35.)
- **`near` measures in 3D**; a ground game measures in x and z. A kit that keeps its own x/z check asks `near` a few
  metres more so a jumping body stays in (VeinTera's Foes and Fighters). A ground-plane form has not been asked for.
- **The language server does not see another project's bundles.**
- **VSS (D39) is built for shard templates only** (2026-12-02): kits and `need` lines in a `.vss` (refused by the
  owner for now), recipes (a `.vss` naming a `.vss`), view templates, the editors (VS Code grammar, the language
  server, the Workbench) and packing a `.vss` project are not built. Only 6 shard templates exist, so a `.vss` has
  little to name: the shard factory (`vss/`) and promoting kit shards to templates grow it.
- **A hand-written `from` copy still loses its template's `need`s** (vss/COMPILER-LIMITS L1): a template's bare
  name its own bundle resolves is VS0234 in a copier that does not need the same bundle. A `.vss` carries them; a
  `.vein` does not, and the template's own check is silent.
- **`ExecutionModel` alone sees no field of a shape its bundle does not declare** (found 2026-12-02): `veinc exec`
  and the Workbench report no reads or writes of registry or needed shapes, so no conflicts on them either. The
  Connectome passes those shapes in (`Analyze(bundle, outside)`); the two existing callers do not yet.
- **`veinc build` carries neither a `.veinproj`'s "Bundles" folders nor the registry** (found 2026-12-02). It embeds
  the program, its fragments, `bundles/`, the libraries and the stdlib. A built `vss/compositions/pit_walkers.vein`
  starts with VS0340 on `need "vss.Seek"` and VS0414 on `$Health`, a registry shape, so an exe cannot use registry
  words at all. It embeds `*.vein` only, so a `.vss` is not carried either (the exe stops: file not found).
- From the decision record: D9 (brackets), D10 (generics), a setting's range (`tune("…", 0, 20)`), the reserved
  `transform`.

---

## 5. Where the history is

- `docs/SYNTAX-DECISIONS.md` — every decision with its reasoning and the owner's words.
- `docs/RULES.md` — the traps, numbered, ordered by when they bite. `docs/RULES-OF-THUMB.md` — how a file stays readable.
- `docs/PAYLOAD-FOLDS.md` (D31, D33 rounds), `docs/MULTITHREADING.md`, `docs/PERF.md`, `docs/CORPUS.md`.
- `git log` — commit messages say why, not only what.
