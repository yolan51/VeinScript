# VSS — VeinScript Surfaces

> *Create the laws once. Build countless worlds from them.* The owner's vision (2026-12-02), and what of it stands on
> what. The decision record is D39 in `docs/SYNTAX-DECISIONS.md`; the factory's work is in `vss/`.

VeinScript implements behaviour; VSS composes it. A `.vss` file says **what should exist**: a list of named shards.
`vein.settings` says **how it behaves**. VeinScript is written only for what does not exist yet. VSS reinvents
nothing: every part below is built on a mechanism the language already had.

## 1. The parts, and where each stands

| Vision | Mechanism | State (2026-12-02) |
|---|---|---|
| A capability with a name | a **shared template** shard (D27), `*Author.Bundle.Publicator.!Name` | built; 6 exist (§4) |
| `MyGame.vss`: a list of `!Shard` | `Project/VssFile.cs`: the file becomes a bundle of `from` copies | **built (D39)** |
| Customise without rewriting | `tune("…")` (D21) and `vein.settings` `[you.<Stem>]` | built; a `.vss` has no use-site `tune` |
| A Workbench that finds every setting | `Tooling/SettingsIndex.cs`: `veinc settings`, the Workbench Tune tab | built; a `.vss` works with `veinc settings` |
| Execution-order and mark exceptions | `vein.order` (D33), `vein.marks` (D20) | built, unchanged |
| The Connectome | `Tooling/Connectome.cs`: `veinc connectome <file> [--json]` | **v0 built (D39)**: metadata only |
| Recipes | a `.vss` naming a `.vss` | not built |
| The AI shard factory | `vss/`: candidates, tests, compositions, `check-all.sh`, reports | run 1 on 2026-12-02 |
| A registry that preserves and distributes | the vocabulary registry (D36) for words; packages (`veinc add`) for bundles | words built; no template catalogue service |

## 2. A `.vss` file

```
// pit_walkers.vss — vss/compositions/pit_walkers_vss
!LevelFile
!Seek
!Mortality
```

- **A line names one shared template.** `!Name` is the one template of that name the file can see: the stdlib, the
  registry, `bundles/`, the `.veinproj` "Bundles" folders, libraries. `*Author.Bundle.Publicator.!Name` picks one
  when two bundles share the name. `//` comments and blank lines are allowed; nothing else is (VS0432).
- **It never guesses.** An unknown name is VS0386, with the closest one. A name two bundles share is VS0433, listing
  both. A name twice is VS0432.
- **What it becomes.** `bundle PitWalkers by you`, holding:
  - `shard LevelFile from *Vein.Editing.Level.!LevelFile`, and so on, each copy named after its template;
  - a `need` for each template's bundle, and that bundle's own `need`s. A template's bare names therefore resolve in
    the copy as they did in its own check (vss/COMPILER-LIMITS L1).
  - If a template's bundle runs shards of its own, they come along with the `need`: VS0434 warns.
- **Values** go in `vein.settings`, keyed by the copy's name:
  ```
  [you.PitWalkers]
  LevelFile.file = "walkers.json"
  Seek.pace = 2.0
  ```
- **New code** goes in `shards/` beside the `.vss` (and `publicators/` for its own marks and events): the fragments
  every bundle has, merged into the composition. A fragment cannot `need`. It reaches what the templates' bundles
  reach, plus the registry's words; anything else it names in full: `do *Vein.Console.Io.print("…")`.
- **Every command takes it:** `veinc check | run | settings | flow | emit | ir pit_walkers.vss`, a `.veinproj`
  `"Principal": "pit_walkers.vss"`, and the hosts that compile through `VeinGame`.

The owner chose templates only. A VeinGenesis kit (`need "fight.Fighters"`) is a whole bundle that runs every shard
it has, and stays a `need` line in a `.vein` (`demos/game/arena.vein`, written by the Godot Kits tab).

## 3. The Connectome (v0)

`veinc connectome game.vss` lists every shard template the file can see, with:
- its doc and file;
- its settings (name, type, default, doc), read without copying it;
- what it runs on, needs and refuses (`target … not #Dead`), reads, writes, gives, takes and emits.

Then it lists the relations:

| Relation | Means | Words |
|---|---|---|
| `feeds` | A says an event B hears, or gives a mark or shape B's `target` needs | any |
| `stops` | A gives a mark B's `target` refuses: Mortality's `#Dead` stops Seek | any |
| `may clash` | A and B write one field with no fold: a write clash if they meet on one identity | any |
| `alternative` | A and B produce the same event or mark: two implementations of a contract | registry only |
| `unproduced` | a template needs or hears it and no template produces it: a missing capability | registry only |

**Discovered is not demonstrated.** Every relation carries `discovered (metadata, untested)`. Templates are shown to
work together only by a composition that runs and checks itself: `vss/compositions/*`, listed per candidate under
`compositions` in `vss/registry.json`. Matching is by bare name, as a `hear` after `need` is.

## 4. Why the next step is templates, not syntax

On 2026-12-02 the Vein repos held about 1,700 shards and 6 shard templates:
- stdlib: `DocumentFiles`, `TabActions`, `BoardActions`, `LevelFile`;
- `vss/`: `Seek`, `Mortality`.

A `.vss` is only as useful as what it can name. The Connectome already shows where the contracts are missing: run on
`pit_walkers.vss`, it reports `$Health`, `$Motion`, `$Speed`, `#Moving` as needed and produced by no template.

What grows the catalogue:
1. **The shard factory** (`vss/`, §5): one candidate per real friction, with tests and a composition.
2. **Promoting shards that already exist.** A kit's shard becomes a template by moving into a publicator with
   `shared("…")`. A program that took the kit by `need` must then copy it, so this is a decision for each kit's owner.

## 5. The factory loop

Discover (grep the corpus for hand-rolled copies; `veinc connectome` for `unproduced` words) → implement a template
→ `veinc check` → tests that quit themselves (`vss/check-all.sh`) → a composition that proves it with another
template → a report in `vss/reports/` and an entry in `vss/registry.json` with status `candidate`. **The owner
accepts; the factory never does.** Quality and interoperability over count: a run that finds no friction adds nothing.

## 6. Not built, and why

| Idea | Why not (yet) |
|---|---|
| Kits or `need` lines in a `.vss` | the owner chose templates only (2026-12-02) |
| Recipes (`.vss` in `.vss`) | no composition needs one yet |
| `tune` on a `.vss` line | values belong in `vein.settings`; a `.vss` stays a list |
| View templates (`ShardView … from`) | a view needs slot fills, which a one-line entry cannot give |
| Editors: VS Code grammar, the language server, the Workbench opening a `.vss` | next, once the format settles |
| `veinc build` of a `.vss` | the exe embeds `*.vein` only, and carries neither `.veinproj` "Bundles" nor the registry (3-DECISIONS §4) |
| A remote template catalogue | the registry service (D36) holds words; templates travel as packages today |
