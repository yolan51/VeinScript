# The shared vocabulary — standard shapes and marks

**Since D36 (2026-11-11) the words live in the REGISTRY, `vein-registry/Registry.vein`:** every bundle uses them with no
declaration and no `need`, one memory each. The tables below are its history; `veinc vocab` is the current list.

**Status:** direction adopted 2026-11-01 (SYNTAX-DECISIONS **D32**). The core layer below EXISTS in the stdlib today;
the standard-mark list is what the linker keeps as one mark since stage 2 (2026-11-07). **Stage 3 (2026-11-11): the
game layer is genesis.Core** (VeinGenesis `kits/core/Core`), which twenty kits and VeinWagon already speak; the table
below was the proposal it grew from. `veinc vocab` lists every word a project can reach, and searches them.

Shapes and marks unify by bare name when bundles link (RULES 15b): `$Health` in two bundles is one component. That
makes them a shared vocabulary whether or not anyone wrote one — so this file writes it, the way HTML lists its tags.
A bundle that uses a standard name uses THIS meaning; a bundle that needs something else picks another name.

## The rules

1. **Two layers.** *Core* lives in the stdlib and serves every domain (web, desktop, game). *Game* lives in
   VeinScriptBundle (Vein.Bundles.Game / .Rpg), versioned and pinned in `vein.lock`, so it can change without a
   compiler release (VS0378 ties the stdlib to its compiler).
2. **A shape's name says its space.** `$Position` is world space, `$Rect` is screen space. A 2D game uses z = 0.
3. **Every standard shape is written down here:** fields, types, defaults, fold, and who reads it.
4. **Shapes change additively.** Add a field only with a default; never change a field's type or fold; never remove or
   rename one. A redesign is a new name, with a deprecation warning on the old. Prefer another small shape (`$Regen`,
   `$Shield`) to growing one. *(Built 2026-11-11: the linker accepts a declaration grown by fields at the end, each
   with a default — `AppLinker.WiderShape`.)*
5. **A mark is standard only when two domains, or two independent bundles, need it with one meaning.** Everything
   else is a bundle's own. *(Stage 2, built 2026-11-07: a mark that is not standard and not `shared` is private to
   its bundle. The standard list the linker uses is `Vocabulary.StandardMarks` in `src/Vein.Compiler/Ir/Vocabulary.cs`
   — the marks table below; keep the two in step.)*
6. **Hosts read standard names by string** (the renderer, Coop, the desktop runner). Renaming one is a breaking change
   for every host, so it never happens; deprecate and add instead.

## Core layer — the stdlib (exists)

| Shape | Fields | Meaning | Read by |
|---|---|---|---|
| `$Name` | `text: string` | A display name. | UI, tools |
| `$Owner` | `ownerId: Entity` | The identity this one belongs to (ownership, `discard` cascades). | runtime, kits |
| `$Parent` | `of: Entity` | Tree parent; `$Position` is then LOCAL to it. | runtime (writes `$World`), hosts |
| `$Place` | `index: int = 0` | Order among siblings (a collection's order on screen). | hosts |
| `$Layer` | `index: int` | Sorting / rendering layer. | hosts |
| `$Position` | `x, y, z: float` | World position (local under a `$Parent`). World units: a 3D host draws 1 unit as 1 m, a 2D host as 1 px at zoom 1. 2D uses z = 0. | everything |
| `$World` | `x, y, z: float` | Where the identity actually is, after its parents. **Written by the runtime**, read-only. | collision, cameras |
| `$Rotation` | `x, y, z: float` | Euler angles, radians. | hosts, kits |
| `$Scale` | `x, y, z: float` | Non-uniform scale. | hosts |
| `$Velocity` | `x, y, z: float folds sum` | World units per second; many systems contribute. | movement kits |
| `$Rect` | `x, y, width, height: float` | Screen / layout space, pixels. | desktop, web layout |
| `$Text` | `content: string` | Text an identity shows. | hosts |
| `$Image` | `source: string` | A picture to show (path). | hosts |
| `$Tint` | `r, g, b, a: float = 1.0` | Colour multiplier, 0–1. | hosts |
| `$Collider` | `width, height, depth: float = 0.0` | Half-extents, centred on the place; 0 = the host sizes it from what it draws. | collision |
| `$Body` | `mass, restitution: float` | Physical response. | collision |
| `$Pool` | `current: int folds sum, max: int` | A generic current/max pool. **One per identity** — an identity with health AND mana cannot use it for both, which is why the game layer names `$Health` and `$Mana`. | kits |
| `$Amount` | `cents: int, currency: string = ""` | Money, in cents. | Money |

(The stdlib has 71 shapes in all; the rest are one module's working data — widgets, documents, clocks — and are not
promised beyond that module. `veinc symbols stdlib/<file>.vein` lists them.)

### Lookalike names (VS0411, built)

A new shape named like one above plus a copy word — `$Position2d`, `$Position3D`, `$MyPosition`, `$LocalScale`,
`$VelocityData`, `$RectComponent`, `$NameV2` — is warned: it is a component nothing reads, so hosts, collision and Coop
never see it. A 2D game uses `$Position` (and `$Velocity`) with z = 0. A name with a real word of its own
(`$SpawnPosition`, `$PoolSize`, `$TextStyle`) is left alone. The list lives in `src/Vein.Compiler/Ir/Vocabulary.cs`;
keep it in step with the table above.

## Game layer — genesis.Core (VeinGenesis)

**Decided 2026-11-11:** the game vocabulary is genesis.Core's shared words — `$Health $Mana $Team $Speed $Score
$Item $Price $Purse $Level $Gear $Member $Motion`, `#Dead #Player #Bot #Enemy #Solid #Moving #Driven`, `@Died @Earned
@Refused @Arrived` … each with its meaning in its `shared("…")` line. It is not rebuilt in VeinScriptBundle:
VeinScriptBundle's overlapping game shapes (the RPG kit's `$Life`) are to move onto genesis.Core's words, a migration
of their own. `veinc vocab` is the list; the table below is the proposal it came from.

The proposal replaced the names projects invent today: `$Health` is declared 13 times in 11 bundles in 3 versions, and the RPG kit
calls it `$Life`. One declaration, here:

| Shape | Fields | Meaning |
|---|---|---|
| `$Health` | `hp: float folds sum, max: float` | Hit points; damage and healing from many shards add up. Dead at `hp <= 0` — checked in `settled` (RULES 13). Replaces the RPG kit's `$Life`. |
| `$Mana` | `mp: float folds sum, max: float` | The second pool, for the same reason. |
| `$Regen` | `perSecond: float` | Restores `$Health` over time; separate so `$Health` stays two fields. |
| `$Shield` | `sp: float folds sum` | Absorbs damage before `$Health`. |
| `$Team` | `side: int` | Which side an identity fights for. |
| `$Speed` | `value: float` | World units per second a mover may reach. |
| `$Inventory` | `capacity: int = 20` | Holds `#Loose` items (Vein.Bundles.Core's `$Bag`, named once). |
| `$Score` | `points: int folds sum` | Points; many sources add. |

Open before stage 3: `float` vs `int` for `hp` (the samples use `int`, the RPG kit `float`; a crit of 1.5× needs
float), and whether `$Team` is a number or a mark per side.

## Standard marks (proposed)

About 25, against 85 mark names declared in 2+ bundles today. Existing declarations are noted.

| Mark | Meaning | Today |
|---|---|---|
| `#Hidden` | Not drawn. | stdlib Graphics, shared; hosts read it |
| `#Disabled` | Shown but does not respond. | — |
| `#Selected` | Picked by the user. | one sample |
| `#Focused` | Receives keyboard input. | one sample |
| `#Hovered` | Under the pointer. | one sample |
| `#Pressed` | Held down. | — |
| `#Dragging` | Being dragged. | — |
| `#Pending` | Work waiting its turn. | one bundle |
| `#Done` | Finished. | 4 bundles (1 shared) |
| `#Failed` | Finished without success. | — |
| `#Dead` | Out of play; `settled` sets it. | Rpg Combat, shared; used in 8 bundles |
| `#Mine` `#Mirror` `#Authority` `#Synced` | Network roles. | stdlib Coop, shared; Vein.Coop reads them |
| `#Player` | Controlled by a person. | 9 bundles (2 shared) |
| `#Enemy` | Hostile to `#Player`. | 3 bundles |
| `#Solid` | Blocks movement. | 3 bundles (1 shared) |
| `#Gameplay` | Shards that stop when the game pauses (`mute #Gameplay`, D20). | 19 bundles, all private — the pause relies on them being one mark |
| `#Walking` | Shards active while on foot, muted when flying. | Cameras and Movement, both shared |

**UI marks hosts read** stay standard where they are (stdlib Desktop): `#Row #Accent #Flat #Multiline #StatusBar
#Draggable #MenuBar #MenuItem #Menu #Toolbar #Switch #Radio #Badge`.

**Not standard:** one app's marks (the planner's `#TaskCard #TaskLane #AddLane #LaneBar #AddCard #MoveLeft` …) move
to that app's bundle; the marks the stdlib's own document frame and tabs put on their parts (`#DocSave #TabClose` …)
become private to Vein.Desktop. A state only one game has (`#Watered`) is that game's.

## Finding a word, and asking for one

```
veinc vocab                      every shared shape, mark, event, builder, function and format the project reaches
veinc words                      the same as .vein/WORDS.md, by source (Registry, stdlib, each package, the project)
veinc vocab movement             the words about movement — by name, meaning or field (by stem: movement, moving, mover)
veinc vocab health --json        the same as JSON, for a catalogue page
veinc vocab propose '$Stamina' "Points a runner spends to sprint." "points: float = 100.0"
```

Search first: a bundle that reuses a word speaks with every bundle that does. A shape that copies one under another
name (`$MyHealth`, `$Health2`) is VS0411, against the core shapes and genesis.Core's. A word nobody has is ASKED for:
`propose` asks the Registry service when `VEIN_REGISTRY` names one, else writes `vein-registry/proposals/<Name>.md` with the meaning, the
fields and the nearest words there are, and the proposer says why none of them does. It is accepted by declaring it
in genesis.Core with its `shared("…")` meaning. A word grows by fields at the end, each with a default (rule 4, built
2026-11-11: AppLinker links the wider declaration with the narrower).

### What a project can use, written into it (2026-12-12)

`.vein/WORDS.md` lists everything the project can write, grouped by where it comes from: the Registry (no `need`), the
stdlib, each package, other bundle folders, the project's own shared words, the built-in formats. Under each bundle is the
`need` line it takes. Builders show their parameters in binding order, as `bring X ?` writes them, with the marks they
give. `veinc words` writes it, and so do `veinc new`, `restore`, `add` and `remove`, so it always matches what is installed.
The Workbench's **Words** tab is the same list, searched as you type; double-click writes a word at the cursor with its
`need`. The file tree's **📖 registry** node opens `Registry.vein`. VeinHarvester does not write this file: its accepted
words reach `Registry.vein` (`veinatlas words publish`), and from there every project's list.

## Adding to the vocabulary

A new standard shape or mark needs: two domains or two independent bundles that want it with one meaning, a row in
this file (fields, types, defaults, fold, space and units, readers), and the declaration in the layer it belongs to.
Changing one follows rule 4.
