# VeinScript for an AI — part 1 of 3: the language

> Part 1 of 3 — **1 the language** (this file) · 2 the source (`docs/ai/2-SOURCE.md`: how the compiler and
> runtimes are built) · 3 the decisions (`docs/ai/3-DECISIONS.md`: what is settled, what was refused, how the
> owner works). Writing `.vein`? This file. Changing the compiler? Read 2 and 3 as well.
>
> **Read this whole file before writing VeinScript.** VeinScript is NOT a C-family language and is not in
> your training data: guessing from C#, JavaScript, Python or Rust produces code that does not compile.
> Every complete program below passes `veinc check`. When this file and your instincts disagree, this
> file wins. When this file and the compiler disagree, the compiler wins — say so and show the error.
>
> First written 2026-10-16; §17 brings it to 2026-12-11. For a fact this file does
> not settle, trust in order: `src/Vein.Compiler/Lexing/Lexer.cs` (the keywords) → `samples/` (every file is
> compile-tested) → `samples/LANGUAGE-TOUR.vein` → the other docs. File extension: `.vein` (and `.vss`, a list of
> templates: §17.18).

---

## 1. What VeinScript is (60-second model)

VeinScript is **Identity-Oriented Programming (IOP)**: an ECS language where everything that happens is
an **event**, and behaviour lives in **shards** that react to events or run every frame.

| Concept | Sigil | Is | Example |
|---|---|---|---|
| identity (entity) | — | an id, made by `spawn()` | `let e = spawn()` |
| shape | `$` | a component (named data fields) on identities | `shape $Health { hp: int = 10 }` |
| mark | `#` | a tag on identities (or on shards) | `mark #Enemy` |
| event | `@` | a message: emitted, queued, heard | `event @Damaged { amount: int }` |
| shard | `!` (when referenced) | a unit of behaviour; no classes exist | `shard Combat { hear @Damaged as d { … } }` |
| builder | `&` (when referenced) | a template: makes identities or fragments | `builder Unit { $Health  mark #Unit }` |
| qualified path | `*` | cross-bundle reference | `*Vein.Console.Io.@Print` |

- Code is organised in **bundles** (`bundle Game by you { … }`), whose public API is grouped in
  **publicators**. Several bundles are composed by an **app** manifest.
- **Queries** iterate identities: `target $Position $Velocity #Enemy as e { e.Position.x += e.Velocity.x }`.
  One identity you already have: `target $Life on d.who as l { … }` (D22) — never a scan with
  `if Entity == id`. Who is near one: `target $Wanted on near(g, 8.0) as w { … }` (D35) — a grid, never a scan
  with a distance check. Inside nested queries `Entity` is the innermost; an outer identity is its binding
  (`emit @Hit { attacker: a }`). Time: `each tick as t { … speed * t.delta … }`.
- **Commit model**: structural changes (`attach`, `unattach`, `mark`, `unmark`, `destroy`) are DEFERRED to
  the next commit; `spawn()` and field writes are immediate. Concurrent writes to a field are reconciled
  by its `folds` reducer.
- It runs on an **interpreter** (whole language) or is **compiled to C#** (~14–25× faster, most of the
  language). It powers console tools, web pages (rendered from fragments), and **game rules inside
  Godot 4.7** (2D and 3D) through an addon.

---

## 2. The mistakes you WILL make unless you read this

| # | Wrong (C instinct) | Right (VeinScript) |
|---|---|---|
| 1 | `a != b`, `!ok`, `&&`, `\|\|` | `not (a == b)`, `not ok`, `and`, `or` — there is NO `!` operator (VS0006) |
| 2 | `not x == y` | `not (x == y)` — `not` binds tightly (VS0008) |
| 3 | `}` newline `else {` | `} else {` on ONE line (an `else` starting a line is VS0104) |
| 4 | `s = "a"` newline `+ "b"` | `s = "a" +` newline `"b"` — a newline ENDS a statement unless the line ends with an operator or `,` |
| 5 | `x = 1;` | no semicolons, ever |
| 6 | `for (…)`, `for x in xs`, `loop` | `repeat 5 { }`, `repeat n as i { }`, `while c { }`, `target xs as x { }` |
| 7 | `class Foo`, methods | data = `shape`/`type`/`event`; behaviour = `shard` |
| 8 | `fn f(x: int) -> int`, `x => x*2` | `fn f(x: int) return int { return x * 2 }` — no `->` (VS0349), no lambdas, no function values |
| 9 | `int x`, `Type name` | `x: int` everywhere (fields, params; `let x = 1` / `var x: int = 1`) |
| 10 | calling an SF bare: `announce("x")` | `do announce("x")` — an `SF` needs `do`; an `fn` or built-in must NOT have it (VS0341/VS0342) |
| 11 | `xs.push(v)`, `xs.map(…)` | `xs += v`; no methods on values — use built-ins (`len(xs)`, `upper(s)`) |
| 12 | `'a'`, `char` | a character is a one-character string `"a"` |
| 13 | multi-line string literal | one line only; use `"\n"` and trailing `+` |
| 13b | `$"HP: {hp}"`, `` `HP: ${hp}` ``, `"HP: " + hp + "/" + max` | `"HP: \(hp)/\(max)"` — interpolation is `\( )` (D29); `{ }` and `${ }` are plain text |
| 14 | `attach $X to e` then `target $X` in the SAME event, expecting to see it | deferred: seen from the next event / tick / `settled`. Seed worlds in `run once` |
| 15 | `attach $Price to p { amount: 9 }` to change one field | re-attach REPLACES the whole component (others reset to defaults): write `p.Price.amount = 9` |
| 16 | `self.hp` | `self.Health.hp` — fields are reached through their shape name |
| 17 | `target *Vein.Transform.Spatial.$Position as p` | `need "Vein.Transform"` then `target $Position as p` — a qualified `$` is for includes/emit/hear/calls only. A qualified `#` DOES work at a use site, for a mark its bundle shares (§17.6) |
| 18 | `target $Enemy as e { if not (e carries #Dead) { … } }` | `target $Enemy not #Dead as e { … }`: say what the query leaves out in the query (D25) |
| 19 | naming things `on`, `count`, `map`, `sync`, `transform`, `target`, `from`, `code`, `markup`, `css`, `line` | `on count map sync transform` are reserved (no meaning); keywords can't be variables/params; `markup css code line` are builder OUTPUT fields, never parameter names |
| 20 | `use Combat` | `need "Author.Bundle"` (`use` is retired, VS0338) |
| 21 | a state in text or a flag: `c["attacked"] = true`, `t.status = "done"`, `if c.zone == "hand"`, a list of ids per zone edited with `without(…)` | a state is a MARK: `unmark c #InHand  mark c #OnBoard`, `mark u #Attacked`, then `target $Unit #OnBoard not #Attacked as u`. Fields hold values (hp, cost, name); marks hold states and roles (RULES-OF-THUMB 5) |

Also: no ternary; no map/dictionary literal; no generics; no top-level `enum` (enums live inside a shape);
two declarations with the same name in one bundle is VS0320 (no overloading — use defaults or builder
variants); a misspelt undeclared mark is VS0218 once the bundle declares any mark.

Added since (see §17 for the features behind them):

| # | Wrong | Right |
|---|---|---|
| 22 | `return` inside an `SF` or a `hear` to stop early or hand back a value | an SF never returns (VS0105 on a return type) and the owner wants no `return` in an SF or `hear` at all: `emit @NextStep { … }` and handle the rest in its own `hear` |
| 23 | `target $Bandit as b` where `#Bandit` is a mark | `target $Brain #Bandit as b` — a `$` must name a shape (VS0414 names the mark you meant) |
| 24 | a plain `hear @Hit as h` reading the damage AFTER armor and buffs | `hear @Hit settled as h` reads the final payload (read-only). A plain hear reads its own round (§17.3) |
| 25 | `hear @Blow` in a bundle that does not `need` the bundle declaring `@Blow` | `need "you.Blows"`: a bare hear of an event this bundle cannot see never runs (VS0422 says which `need`) |
| 26 | a field or param named `start`, `by`, `on`, `from`, `to`, `group`-as-keyword | `start by on from to` are keywords; `group N` and `order @E` are keywords only in place, so `var group = 2` is fine |
| 27 | `shape $Bot { … }` in a `shards/` fragment | shapes go in the bundle's main file (VS0321); fragments hold shards, fns and SFs |
| 28 | `mark #Ripe` in your bundle, then expecting a game that `need`s you to query `#Ripe` | a mark you do not `shared("…")` is yours alone (D32 stage 2, §17.7): share it in a publicator so other bundles mean the same one |
| 30 | a key as a mark NAME (`#KeyAcme7f3a91c2e4`) handed to a partner, or a secret in a `.vein` file or vein.settings | a name is source, never a secret: `keyed("…") mark #AcmeKey` (only its bundle gives it, after `h.secret opens #AcmeKey`), the secret in vein.keys (`veinc keys new`), a partner's own from `env("…")` when it runs (§17.11) |
| 29 | `event @Loot { who: Entity, source: Entity }` | `source` and `origin` (Entity) are the envelope's own tail on every event: a host drops a declared one, though the interpreter keeps it (3-DECISIONS §4). Name it `what`, `chest`… |
| 31 | `event @CredAccept { id: string }`, then `a.id` in its `hear` | an event field called `id` is read as the event's own id (`ev36`), with no error: the handler silently sees the wrong value. Name it what it is (`credential`, `lock`); a SHAPE field `id` is fine (VeinChain chain.Credentials, 2026-11-20) |
| 33 | in a `.vss`: `need "Vein.Console"`, `tune pace = 2.0`, `shard X { … }`, or `[game.Game] Walk.pace` in its vein.settings | a `.vss` holds only `!Name` lines (VS0432). Its bundle is `you.<Stem>` (pit_walkers.vss → `[you.PitWalkers]`) and each copy is named after its TEMPLATE (`Seek.pace`); new code goes in `shards/` beside it, naming what no template's bundle reaches in full (`do *Vein.Console.Io.print(…)`) (§17.18) |
| 32 | `?path=…` (or a form field `path`) sent to `veinc serve` | a request's fields and its own `path`, `method`, `body` share one namespace, and a field wins: `r.path` becomes the field, and the page never knows where it is. Name it what it is (`proof`, `where`). Likewise a field repeated in a form keeps only its last value: read every one from `r.body` (VeinChain's /progress and /permissions, 2026-11-20) |

---

## 3. A complete program to pattern-match on

```vein
// A tiny arena: enemies drift, take damage from a timer event, die in `settled`.
bundle Arena by you {
    need "Vein.Transform"           // $Position etc. as bare names

    shape $Health { hp: int folds sum, max: int = 10 }
    shape $Drift { dx: float = 1.0 }
    mark #Enemy
    mark #Dead

    event @Hit { amount: int = 1 }
    event @Died { who: Entity }

    fn halve(v: int) return int { return v / 2 }

    SF announce(text: string) { emit *Vein.Console.Io.@Print { text: text } }

    shard Start {
        run once {
            repeat 3 as i {
                let e = spawn()
                attach $Position to e { x: i * 2.0, y: 0.0, z: 0.0 }
                attach $Health to e { hp: 6 }
                attach $Drift to e { }
                mark e #Enemy
            }
            do announce("three enemies")
        }
    }

    shard Move {
        each tick {
            target $Position $Drift #Enemy as e {
                e.Position.x += e.Drift.dx
            }
            emit @Hit { amount: 1 }
        }
    }

    shard Damage {
        hear @Hit as h {
            target $Health #Enemy as e { e.Health.hp -= h.amount }
        }
    }

    shard Deaths {
        settled {
            target $Health #Enemy as e {
                if e.Health.hp <= 0 and not (e carries #Dead) {
                    mark e #Dead
                    unmark e #Enemy
                    emit @Died { who: Entity }
                } else if e.Health.hp == halve(e.Health.max) {
                    do announce("half")
                }
            }
        }
        hear @Died as d { do announce("enemy " + d.who + " died") }
    }
}
```

Run it: `veinc run arena.vein --ticks 8` — prints "three enemies", "half" three times, then three deaths.

---

## 4. Lexical rules

- **Comments**: `// line` and `/* block */`.
- **Statement end**: a newline ends a statement *if the line could end there* (it ends in a literal,
  identifier, `)`, `}`, `]`, a sigil name, `true`/`false`/`return`/`break`/`continue`). To continue an
  expression, end the line with an operator or `,`. A line STARTING with `+` is a new statement.
- **Strings**: double quotes, single line, escapes `\n \t \r \\ \"`. `+` concatenates and stringifies
  (`"hp " + 5`). **Interpolation** writes a value into the text: `"HP: \(hp) of \(max)"`, with any
  expression inside `\( )` (a field, a call, arithmetic, a string). It prints exactly as the `+` chain
  would. `"\(a)\(b)"` puts two numbers side by side. A literal backslash before `(` is `\\(` (D29).
- **Numbers**: `3` (int), `3.0` (float — write the `.0` for floats), `30%` (percent literal, one token).
- **Sigils**: `$Shape`, `@Event`, `#Mark`, `&Builder`, `!Shard`, `*qualified.path`.
- **Operators**: `+ - * / %`, unary `-`; `== < > <= >=` (no `!=`); `and or not`; `= += -= *= /=`.
- **Comparison**: two strings compare ordinally (`"10" < "9"` is true); two values that both read as
  numbers compare numerically; otherwise as text.

### All 64 keywords

`and as attach audience builder bridge bring bundle by chance count destroy each else emit event false
folds from hear let map mark mute not on or publicator return settled SF shape shard shared start sync
target tick to transform true unattach unmark unmute use need var when fn type enum if while repeat break
continue match ShardView Entity app Index base do tune`

- Reserved with **no meaning** (never use): `count`, `map`, `on`, `sync`, `transform`.
- Retired: `use` (VS0338) → `need`.
- **Contextual words** (not keywords; meaning only in position): `run once`, `every`, `frame`, `carries`,
  `opens`, `keyed`, `ordered`, `load`, and the built-in `spawn`.
- Keywords may be used as **field / member names** (`d.from`, `shape $S { base: string }`), but not as
  variables or parameters. `Entity`, `Index`, `app` cannot be field names.

---

## 5. Declarations

### bundle, publicator, shared, need

```vein
bundle Shop by you {
    need "Vein.Console"                 // widens bare names: do print("…")
    need "Vein.Math" as M               // qualified only: *M.Roots.sqrt(16.0)

    publicator Api {                    // the bundle's public API
        shared("Something was bought.")
        event @Bought { item: string, qty: int = 1 }

        shared("Price of n items.")
        fn total(price: int, n: int) return int { return price * n }
    }

    shard Till { hear @Bought as b { do print("sold " + b.qty + " " + b.item) } }
}
```

- Only `shared("doc")` members inside a `publicator` are visible to other bundles. `shared` docs over 160
  chars warn (VS0243). `shared` outside a publicator is VS0107.
- `need "Author.Bundle"` — the author is required (VS0339); unknown bundle VS0340. Name resolution:
  local, then built-in, then needed bundles. Two needed bundles exporting a name → VS0216 (use the `*`
  path or `need … as Alias`). A needed name that shadows a built-in → VS0217.
- **Qualified paths**: `*Author.Bundle.Publicator.@Event` / `.$Shape` / `.&Builder` / `.fn` /
  `*Author.Bundle.!Shard`. Use them in `emit`, `hear`, `start`, `bring`, calls and includes.
  In `target`, `mark`, `match` use the BARE name after `need`.
- Identity of an event is `Author.Bundle.Name`; a shape's is its bare name (shapes from different bundles
  with the same name are the same component). Stdlib/runtime events (`@Request`, `@Ticked`, `@Print`…)
  keep bare names.

### shape

```vein
shape $Pool { current: int folds sum, max: int = 100 }      // folds: how concurrent writes merge
shape $Camera2 { zoom: float = 1.0, #Follow }               // a shape may carry marks
shape $Match { enum Phase { Kickoff, Play, Over }  phase: Phase }   // enums live INSIDE shapes
```

- Fields: `name: Type [folds reducer] [= default]`, separated by commas or newlines.
- Reducers: `sum min max replace first all any`; no `folds` = last writer wins. `folds sum` merges
  deltas: two shards doing `hp -= 1` in one tick give `hp - 2`. Folded values accumulate across ticks;
  read the reconciled value in `settled`.
- A shape cannot include another shape (VS0007). Marks inside a shape arrive/leave with it.
- Enum case values: `Phase.Kickoff`; matched by `when Kickoff`.

### mark, event, type

```vein
mark #Enemy
event @Damaged { amount: int, victim: Entity, reason: string = "hit" }   // `=` makes a field optional
event @Placed { *Vein.Math.Values.$Vec2, label: string }                  // include: fields read flat (p.x)
type Vec { x: float, y: float }                                           // plain value struct
```

Every event automatically carries **provenance**: `id`, `from` (`.name`, `.kind`, `.key`, `.shapes`,
`.marks` — who sent it), `origin` (the entity a `target` was on, else null), `bundle`, `cause` (parent
event id), `trail` (the cause chain).

### start (boot event), app manifest

```vein
bundle Game by you {
    event @NewGame { seed: int, mode: string = "duel" }
    start @NewGame { seed: 42 }          // at most one per bundle (VS0219); bundle level, never in a shard
    shard Setup { hear @NewGame as g { emit *Vein.Console.Io.@Print { text: "mode " + g.mode } } }
}
```

```text
app Store {
    load "shop.vein"                        // the FIRST load is the principal: only its `start` fires
    load "billing.vein" start { path: "/" } // override boot fields (literals only)
}
```

Without a `start`, the boot event is `@Request { path }` (web mode).

**Multi-file bundles**: a folder holding the bundle file plus `publicators/*.vein` (API: each file
becomes `publicator <FileName>`) and `shards/*.vein` (behaviour). Fragments have no `bundle` wrapper
and merge BEFORE the main file. API declarations inside `shards/` are VS0321.

### fn and SF

```vein
fn clampHp(v: int, lo: int, hi: int) return int {
    if v < lo { return lo }
    if v > hi { return hi }
    return v
}
SF warn(text: string) { emit *Vein.Console.Io.@PrintError { text: text } }
```

- `fn` computes and returns; touches no identities; may recurse; called bare: `let h = clampHp(x, 0, 9)`.
- `SF` (side-effect function) only emits; no return value (VS0105/VS0107); runs INLINE; called with
  `do warn("x")` or `do *Vein.Console.Io.print("hi")`. Wrong arg count VS0229.

---

## 6. Behaviour: shards

```vein
shard Physics #Gameplay {                 // optional marks the shard itself carries
    var speed: float = 5.0                // state: persists for the whole run
    var dt: float = 0.0
    hear *Vein.Time.Clock.@Ticked as t { dt = t.delta }
    each tick { target $Position as p { p.Position.x += speed * dt } }
}
```

Members: `var`/`let` state, `hear`, schedules, `SF`, `fn`.

**Settings** (D21): `tune("doc")` on the line above a shard `var`/`let` makes it a setting — a value the
project changes without opening the source, a library's included. The starting value must be a literal
(VS0356). The project's values live in ONE `vein.settings` (beside `.veinproj`, else beside the program),
a section per bundle; delete a line to go back to the default:

```vein
shard Move #Gameplay {
    tune("Metres per second.")
    var speed: float = 5.0
    var dt: float = 0.0           // ordinary state: not a setting
}
```

```text
# vein.settings
[game.Cameras]
Fly.speed = 12.0
[you.Game]
Move.speed = 6.5
```

Two more project files sit beside it, each overriding bundles the project does not edit:

```text
# vein.order — when hears run (D33). Every hear is in group 5 unless moved; 1 runs first, 10 last.
@HitLanded
    group 3: shield.Buffs.*        # a whole bundle
    group 9: action.Moves.Guard    # one shard
# vein.marks — marks shards carry from the start (D20), for `audience`, `mute #M`, `carries`
#Banned
    spam.Bots.*
```

In code: `hear @E group 2 as p`, `shard X group 8 { … }`, `order @E { !A  *x.B.!C }` (an exact chain). Each round
of hears reads the payload as the round before left it; a bundle's hears run after the bundles it `need`s.

A template copy's settings start where it is copied, and code reaches a setting by the shard's name (D28) —
this bundle's shards only, `tune` vars only, written at the commit (the same frame still reads the old value):

```vein
shard Files from *Vein.Desktop.Document.!DocumentFiles { tune maxRecents = 10 }
shard Boards from *Vein.Desktop.Board.!BoardActions
hear @Toggled as t { !Boards.hideDone = t.checked }
```

**Schedules** (per frame, in this order):

| Schedule | Runs |
|---|---|
| `run once { }` | once, before the boot event; one commit for all shards — seed the world here |
| (the clock) | `*Vein.Time.Clock.@Ticked { frame, delta }` is fired first each frame |
| `each tick { }` then `each frame { }` | every frame |
| commit, then `$World` composed from `$Parent` hierarchy | |
| `settled { }` | after the frame's folds reconciled — death checks, pickups, anything reading merged values |
| commit, then the event queue drains | |
| `every 2 { }` | every N real seconds (needs a wall clock: `veinc run`, a built exe, or a host) |

**`ShardView Name { }`**: a shard without schedules, for assembling output (web pages). **`bridge Name
{ }`**: same grammar as a shard; senders show `from.kind == "bridge"`.

### hear, emit, the queue

```vein
hear @Damaged as d { target $Health as h { h.Health.hp -= d.amount } }
hear *Vein.Input.Keyboard.@KeyDown as k { if k.key == "Space" { emit @Jump { } } }
emit @Damaged { amount: 3, victim: Entity }
emit *Vein.Console.Io.@Print { text: "hi" }
emit @Sold { currency: base }             // `base` = the declared default
```

- `emit` and `bring` QUEUE: delivered after all handlers of the current event finish. Every handled event
  is its own commit point, so the NEXT event sees structural changes.
- Omitted emit fields take their default. Unknown field → VS0227 (dropped). A runaway emit loop is cut at
  10,000 events per drain.
- `hear` inside an SF or a block is VS0113.

**`audience`** — filter which senders a `hear` accepts:

```text
hear @Chat as c audience not !Spammer { … }        // !Name = a SHARD; `not` excludes
hear @Damage as d audience #Session #Trusted { … } // sender must carry these (marks: a shard carries no shapes)
```

A mark that is a KEY is a keyed mark (§17.11): read anywhere, given only by its bundle to a secret that opens it.

**`carries`**: `if d.from carries #Trusted { … }`, `if e carries $Shield { … }`; negate as
`not (e carries #M)`. It takes a target's list: `if e carries $Health #Enemy not #Dead { … }` (`not` before
marks only).

**mute** (applied at the next commit; missed events are dropped, `var`s kept):

```text
mute Physics            // a shard / ShardView / bridge of THIS bundle (VS0350 if unknown)
unmute Physics
mute #Gameplay          // standing rule: every shard carrying #Gameplay, in every bundle
mark !Spammer #Banned   // change a shard's own marks at runtime
```

---

## 7. Identities and queries

```vein
let e = spawn()                                  // immediate; the ONLY way to make an identity
attach $Health to e { hp: 5 }                    // deferred; unwritten fields = defaults
attach $Tag to e { }                             // all defaults
unattach $Health from e                          // deferred
mark e #Enemy                                    // deferred
unmark e #Enemy
destroy e                                        // deferred
```

```vein
target $Position $Velocity #Enemy as e { e.Position.x += e.Velocity.x }   // AND of all entries
target $Row #Row by Row.rank as r { … }          // sorted ascending, stable (default: spawn order)
target $Deck as d { target $Card as c { … } }    // nested: both bindings readable
target rows as row { … }                         // loop over a list value
target rows as row: $Task { row.title }          // list of records ascribed a shape: read flat
target $Hp on victim as h { … }                  // ONE identity you have (D22)
target $Hp not #Dead on near(g, 8.0) as h { … }  // every identity within 8 of g, never g (D35, §17.9)
```

- Inside a loop: `Entity` = the current identity's id, `Index` = the 0-based counter of the nearest loop.
- A `target` sees only committed structure: an `attach` made in the same event is invisible to it.
- Hierarchy: `attach *Vein.Core.Relations.$Parent to child { of: parent }` makes `$Position` local; the
  runtime writes the absolute `$World` before `settled` — read `$World` for world coordinates.

---

## 8. Builders

```vein
builder Unit { $Health $Drift   mark #Unit }                 // identity template (has a mark)
builder Title { text: string   markup = "<h1>" + text + "</h1>" }   // fragment → @Html
builder BigUnit from Unit { hp = 50 }                        // variant: fixes base params BY NAME
```

```text
bring Unit(10, 1.5)          // positional, across includes in declaration order: (hp, max, dx)…
bring 8 Title("row")         // 8 times
bring Unit(5, base, 2.0)     // base = that parameter's default
bring Unit(5, 10, 2.0) as u  // bind the identity (identity templates only; not with a count)
```

What a builder makes is decided by its **output field name**: `markup` → `@Html`, `css` → `@Style`,
`code` → `@Script`, `line` → `@Print`; a `mark` member → an identity (spawn + attach + mark); otherwise
it emits `@<BuilderName>` with its params. **A `$Shape` include only copies fields** — without a `mark`,
`bring` attaches nothing and `target $Shape` finds nothing. Too many args VS0204, too few VS0228 (warning;
missing reads empty). `veinc scaffold file.vein '&Unit'` prints the argument slots.

---

## 9. Control flow, types, values

```vein
if hp <= 0 { … } else if hp < 5 { … } else { … }
while n > 0 { n -= 1 }
repeat 3 { … }
repeat n as i { … }                      // i = 0..n-1
chance 30% { … }                         // seeded random
match m.Match.phase {
    when Kickoff { … }
    when Play { … }
    else { … }
}
break
continue
```

- Types: `int float string bool Entity Mark` (values like `#Alpha`), percent, shape names as value types
  (`Id { name: "x" }`), enums (inside shapes), `type` structs, lists.
- Lists: `[3, 1, 2]`, `xs[0]`, `len(xs)`, `xs += 4` (append), `xs[i] = v`.
- Conversions are total (never throw): `int("abc")` is 0; guard with `isNumber(s)`. `int` truncates.
- No `null` literal to write; a missing value reads empty / 0 / false.
- A fault stops its UNIT (one block or one `hear` handler; the rest of the program runs) and becomes
  `@DiagnosticRaised { …, shard, phase, file, line }` — the language's only "catch", on both runtimes. Catch ONE
  failure by name: `hear …@DiagnosticRaised as d { if d.shard == "LoadSave" { …defaults… } }`. Unheard, it prints and
  sets exit code 1.

### Built-in functions (called bare, fixed arity)

`spawn() random() len(x) join(xs, sep) split(s, sep) lines(s) words(s) chars(s) trim(s) code(c) chr(n)
upper(s) lower(s) contains(s, t) startsWith(s, t) endsWith(s, t) indexOf(s, t) substring(s, start, n)
replace(s, a, b) int(x) float(x) string(x) bool(x) isNumber(s) padLeft(v, w[, c]) padRight(v, w[, c])` —
all also compiled. **Interpreter-only** (a program using them runs on the interpreter):
`here() pick(xs) toJson(shapeOnIdentity) fromJson(text) toText<Format>(Loom) args() now() sort(xs) remove(xs, i)
slice(xs, start, n) env(name)`.

---

## 10. The standard library (`*Vein.<Bundle>.<Publicator>.<member>`)

Bring a bundle in with `need "Vein.X"`. Exact signatures:

**Vein.Core** — `Lifecycle`: `@Spawned/@Destroyed/@Enabled/@Disabled { entity: Entity }`.
`Meta`: `$Name { text }`, `$Tag { value }`, `$Layer { index: int }`. `Quantity`: `$Pool { current: int
folds sum, max: int }`, `$Counter { value: int folds sum }`. `Relations`: `$Parent { of: Entity }`,
`$Owner { ownerId: Entity }`, set with `do ownedBy(e, owner)` (`do discard(owner)` then takes e too).

**Vein.Math** — `Values`: `$Vec2 {x,y}`, `$Vec3 {x,y,z}`, `$Vec4 {x,y,z,w}`, `$Color {r,g,b,a}`, `$Rect
{x,y,width,height}` (all float). `Scalars`: `clamp(v,lo,hi) lerp(a,b,t) min(a,b) max(a,b) abs(v)
distance2(x1,y1,x2,y2)`. `Round`: `trunc floor ceil round(v) roundTo(v, places) pow10(n)`. `Roots`:
`sqrt(v) distance(x1,y1,x2,y2)`. `Angles`: `pi() sin(x) cos(x) atan2(y, x)` (radians). All written in
VeinScript, all compiled.

**Vein.Filter** — `Range`: `between(v,lo,hi) outside(v,lo,hi) firstN(i,n)`. `Whole`: `divisible(v,n)
even(v) odd(v) sign(v)`.

**Vein.Transform** — `Spatial`: `$Position {x,y,z}`, `$Rotation {x,y,z}` (radians), `$World {x,y,z}`
(runtime-written absolute place), `$Scale {x,y,z}`, `$Velocity {x,y,z folds sum}`. `Motion`: `@Moved
{ entity, x, y, z }`.

**Vein.Time** — `Clock`: `$Clock { now, delta }`, `@Ticked { frame: int, delta: float }`.

**Vein.Input** — `Mouse`: `@MouseDown/@MouseUp { x, y, button: int }`, `@MouseMove { x, y }`. `Keyboard`:
`$Key { key }`, `@KeyDown/@KeyUp { key: string }` ("Left", "Space", "A"), `@TextInput { text }`. `Actions`:
`@ActionPressed { action: string, strength: float = 1.0 }`, `@ActionReleased { action }` (named actions —
the host's input map decides the keys). `Gamepad`: `@ButtonDown/@ButtonUp { device: int, button: string }`
(A B X Y Back Guide Start LeftStick RightStick LeftShoulder RightShoulder DpadUp DpadDown DpadLeft
DpadRight), `@AxisMoved { device, axis: string, value: float }` (LeftX LeftY RightX RightY −1..1, y down;
TriggerLeft TriggerRight 0..1).

**Vein.UI** — `Widgets`: `$Text { content }`, `$Button { label, id = "", class = "", onclick = "" }`,
`$Field { value, placeholder }`, `$Image { source }`, `$Font { size }`. `Surface`: `$View { width, height }`
(written by a host), `$Camera { zoom = 1.0 }`. `Interaction`: `@Clicked/@Focused/@Blurred/@Hovered
{ target: Entity }`.

**Vein.Graphics** — `Models`: `$Model { source }` (3D model path). `Looks`: `$Tint { r = 1, g = 1, b = 1,
a = 1 }`, `$Flip { x = false, y = false }`, `#Hidden`. `Animations`: `$Animation { name, speed = 1.0 }`,
`@AnimationEnded { entity: Entity, name }` (raised by the host).

**Vein.Audio** — `Sound`: `@PlaySound { source, volume = 1.0 }`, `$Track { source, volume = 1.0,
looping = false, at = 0.0, #Audible }`, `#Audible`, `@SoundEnded { track: Entity }`.

**Vein.Game** — `Collision`: `$Collider { width, height, depth = 0 }` (half-extents; depth 0 = as wide), `@Collided { a, b: Entity }` and `@Separated { a, b }` (lower id first; raised by a host with physics, or emitted by your own checks). `Bodies`:
`$Body { mass, restitution }`. `Combat`: `@Damaged { target: Entity, amount: int }`.

**Vein.Console** — `Io`: `@Print/@PrintInline/@PrintError { text }`, `@Input { text }` (a stdin line),
`@InputEnded { lines }`, `@Quit { code = 0 }`; SFs `print printInline printError(text) quit(code)`;
consoles: `@Console { name: Mark, firsttext }`, `@Send { to: Mark, text }`, `@Message { from: Mark, text }`,
`@Undelivered`, SFs `spawn(name, firsttext) send(dest, text)`; builders `Line { text }`, `Console`.

**Vein.Files** — `Io`: `@ReadFile { path, tag = "" }` → `@FileLoaded { path, text, bytes, tag }` or
`@FileMissing { path, reason, tag }`; `@WriteFile { path, text, append, tag }` → `@FileWritten { path,
bytes, tag }`; SFs `read(path) readAs(path, tag) write(path, text) append(path, text)`. Files are events;
route answers by `tag`.

**Vein.Money** — money as whole cents in an `int`, NEVER a `float` (VS0404 warns on a money-named float). `$Amount { cents, currency }`; `parseCents("12.34")` → 1234, `formatCents(1234)` → "12.34", `splitCents(1000, 3)` → [334, 333, 333] (adds back exactly), `shareOf(1999, 20, 100)` → 400 (one rounding, half away from zero), `isCents(text)` to validate input.

**Vein.Crypto** — plain functions, both runtimes, all total (bad input → `""`, never an error). `Keys`:
`newKeys()` (ONE secret text, both private keys — never send it), `publicKey(keys)` (the card to share),
`fingerprint(publicKey)` (30 digits to compare by voice). `Box`: `seal(text, recipient, keys)` — for the
holder of `recipient` (their public key), signed with your keys, different every time; `open(sealed, keys,
sender)` — the text, or `""` when it is not for you, not signed by `sender`, or changed. The box does not
name its sender: you need their card to open it. One box per reader — a room line is sealed once per member.
`Signatures`: `sign(text, keys)` ("vg1:…", randomized) and `verify(text, signature, publicKey)` (bool, the same
on every machine — allowed in a pure program). `Secrets`: `lock(text, password)` / `unlock(locked, password)` (PBKDF2 + AES-GCM, for keys on disk),
`sha256(text)`, `token(bytes)`. Keys and boxes are base64 parts joined by `:` — no space, `|`, `;` or `,`,
but `=` (padding) does occur. NOT covered: who talks to whom, when and how much stays visible to relays; no
forward secrecy; a card is only as good as the way it reached you (compare fingerprints).

**Vein.Net** — `Peer` (encrypted TCP, pre-shared key): `@Listen @Link @Send @Message @Undelivered`;
`@Send { to, text, fast: true }` is one UDP datagram (may be lost, never `@Undelivered`) for lines the next
replaces, like positions; one network identity per process. SFs
`listen(me, port, key) link(name, at, key) send(dest, text)`. `Http`: `@Fetch { url, method, body, headers }`
→ `@Fetched { url, status, body }` / `@Failed { url, reason }`; SFs `get post getWith postWith request`.

**Vein.Rest** — `Headers`: `one also json accept`; `Auth`: `bearer apiKey keyed`; `Status`: `ok
clientError serverError`; `Db`: `$Connection { base, key }`, `#Connection`, builders `Connection`,
`Connect`, SFs `get post`.

**Vein.Diagnostics** — `Report`: `$Diagnostic { severity, message, line, column }`, `@DiagnosticRaised
{ severity: int, message, shard = "", phase = "", file = "", line = 0 }` (where: filled in by the runtime, for a fault
and for every info/warn/error raised inside a unit), SFs `info warn error(message)`.

**Vein.Web** — `Http`: `@Request { path, method = "GET", body = "" }`, `@Html { markup }`, `@Style
{ css }`, `@Script { code }`, `@Render { path }`, `@Response { status, body }`. `Elements` (builders, each
backed by a shape): `Heading Subheading Subsubheading Paragraph Button Image Link ListItem CodeBlock Open
OpenAs Close Raw Form JumpLine`. `Styles`: `Rule(selector, decl)`, `Css(text)`. `Scripts`: `Define(name,
body)`, `Js(text)`. `Js` fns (return JS strings): `seq raw text expr addNumber addClass removeClass
toggleClass goto alert log everyMs setStyle setStyleExpr`.

**Vein.WebTheme** — builders: `Palettes`: `Slate Ink`; `Foundation`: `Reset Motion`; `Components`: `NavBar
HeroArea Cards Controls Prose Article Code Callout Layout`; `Behaviours`: `ThemeToggle Clock`.

---

## 11. Web pages

A page is **assembled from fragments**: `@Request` boots, shards `bring` fragment builders (each emits
`@Html`/`@Style`/`@Script`), one shard emits `@Render`, and a `ShardView` concatenates and answers
`@Response`. The simplest form uses the stdlib events (`need "Vein.Web"`), as below. A bundle may also
declare its own `event @Html { markup: string }` (and `@Style`, `@Script`): then those are ITS events, and
its builders and its `hear @Html` both use them — consistently, either way.

```vein
bundle Page by you {
    need "Vein.Web"

    builder Title { text: string   markup = "<h1>" + text + "</h1>" }
    builder Item  { label: string  markup = "<li>" + label + "</li>" }
    builder Look  { css = "body{font-family:sans-serif}" }

    shard Content {
        hear @Request as req {
            bring Look()
            bring Title("Hello")
            if req.path == "/about" {
                bring Item("about page")
            } else {
                bring 3 Item("row")
            }
            emit @Render { }
        }
    }

    ShardView View {
        var html: string
        var css: string
        hear @Html as f { html += f.markup }
        hear @Style as s { css += s.css }
        hear @Render as r {
            emit @Response { status: 200, body: "<style>" + css + "</style>" + html }
        }
    }
}
```

`veinc render page.vein /about` prints `HTTP 200` and the body; `veinc serve page.vein --port 8080` serves
it (a fresh interpreter per request, so `run once` re-runs per request). Routing is `if req.path == …`. Files in
a `public/` folder beside it are sent as they are (§17.14).

---

## 12. Games in Godot (VeinGodot addon)

The engine owns drawing, sound, input devices and animation; **the rules own everything else** and never
reference the engine. A Godot scene holds a **`VeinWorld`** (2D) or **`VeinWorld3D`** node with
`ProgramPath` (the `.vein`), `AssetFolder` and `Runtime` (Auto / Interpreter / Compiled). No C# is
written for a game.

What the host understands (write these from rules; the addon does the rest):

| Rules write | Godot shows |
|---|---|
| `$Position {x,y,z}` (or `$World` with a `$Parent`) | where; in 2D `z` is draw order (higher on top) |
| `$Rotation` (radians; `z` in 2D, all three in 3D), `$Scale` | turn and size |
| `$Image { source }` | 2D sprite (a `.png/.svg`, or a SpriteFrames `.tres` for animated sprites) |
| `$Text { content }` | a label at the place |
| `$Model { source }` | 3D model (`.glb`/`.tscn`; a box if missing) |
| `$Animation { name, speed }` | play that clip (sprite frames or the model's AnimationPlayer) |
| `$Tint {r,g,b,a}`, `$Flip {x,y}`, `#Hidden` | colour/opacity, mirror, invisible-but-kept |
| `$Camera { zoom }` on an identity | the camera follows it (3D: its `$Rotation`, fov 70°/zoom) |
| `$Collider { width, height, depth }` (half-extents) | a physics area; overlaps arrive as `@Collided` / `@Separated { a, b }` |
| (nothing — a click) | `@Clicked { target }`: the frontmost model (3D) or sprite (2D) under the pointer |
| `emit @PlaySound { source, volume }` | a sound |
| `do quit(0)` | the game closes |

What the rules hear: `@Ticked { frame, delta }` every frame, `@KeyDown/@KeyUp { key }`, mouse events
(world coordinates in 2D, screen pixels in 3D), `@ActionPressed/@ActionReleased { action }` (Godot's
Input Map, excluding `ui_*`), `@ButtonDown/@ButtonUp`, `@AxisMoved` (deadzone 0.15), `@AnimationEnded
{ entity, name }`, `@SoundEnded`; the window size arrives in `$View { width, height }`. UI built in
Godot talks through events: **VeinEventButton** (`EventName`) emits one of the rules' events;
**VeinEventLabel** (`EventName`, `Format = "Score {score}"`) shows an event's fields.

Idioms: keep input state ON the player (`shape $Intent { left: int = 0 … }` set by key/action handlers) so
pausing movement never loses a key release; move by `speed * dt` with `dt` from `@Ticked`; pick-ups and
deaths in `settled`; pause with `shard Move #Gameplay { … }` + `mute #Gameplay`; face the movement
direction with `h.Rotation.y = atan2(dx, dz)`; switch clips by assigning `h.Animation.name = "walk"`
and react to a clip's end with `hear *Vein.Graphics.Animations.@AnimationEnded`.

Editor support: `.vein` syntax colouring, a **VeinScript** problems dock (every diagnostic, rechecked on
save), a live **Debugger ▸ VeinScript** tab (events as they happen, identities, timing, muted state), and
hot reload on save that keeps the game (identities, ids and `var`s survive; a `var` whose initial value the edit changed takes the new value; `run once` does not re-run; a broken edit keeps the old rules running). Exported games ship their rules compiled ahead of time.

### VeinScriptBundle: reusable bundles (`need "game.X"`, `"web.X"`, `"core.X"`)

A program uses the bundle packages — Vein.Bundles.Game, .Web, .Core: a Godot game references them in its csproj, any other project runs `veinc add Vein.Bundles.Web`. Its bundles unpack outside the project (Godot's VeinScript ▸
Libraries tab shows them read-only), and `need` links them, so their shards run. The game attaches their
shapes and marks:

| Bundle | Attach | It hears | It says |
|---|---|---|---|
| `game.Cameras` | `$OrbitCamera { yaw, tilt, distance }` or `$Follow2D { ease }` on the eye (with `$Position $Rotation $Camera`); `#CameraTarget` on what it follows | right-drag, wheel, right stick; actions `camera_toggle` `fly_up` `fly_down` | `@CameraMode { mode }` |
| `game.Movement` | `$Walker { speed }` (with `$Position $Rotation`), `$Jumper { strength, gravity }`, `$Animation` | actions `move_left/right/forward/back`, `jump`, left stick, `@AnimationEnded` | clips `idle walk jump fall` |
| `game.Collect` | `#Collector` (with `$Position $Collider`); `$Waves { model or image, clip, first, growth, area, sound }` | `@Collided` | `@Collected`, `@WaveStarted { wave, items }`, `@ScoreChanged { score, left, wave }`, `@WaveCleared` |
| `game.Pause` | `#Gameplay` on your shards that should stop | action `pause`, or `emit @TogglePause { }` | `@Paused { paused }` |
| `core.Timers` | `$Timer { seconds, repeat, tag }`, `$Cooldown { seconds, left }` | the clock (stops while `#Gameplay` is muted) | `@TimerDone { entity, tag }` |
| `core.Save` | `emit @Save { slot = "save", key, value }`, `@Load { slot }`, `@Clear { slot }` | file answers | `@Loaded { slot, key, value }`, `@LoadDone { slot, found }` |
| `web.Page` | bring fragments, then `emit *Vein.Web.Http.@Render { }`; `@Title { text }`, `@Head { markup }` | `@Html @Style @Script @Render` | `@Response`: a whole `<!doctype html>` document |
| `web.Site` | `do look()` / `do lookInk()`, `bring NavLink(href, label)` in `run once`, `do navBar(r.path)`, `bring Hero(t, sub)`, `Card(t, body)`, `Footer(note)`, `do grid()`…`do endGrid()`, `do main()`…`do endMain()` | — | fragments |

A site: `need "web.Page"`, `need "web.Site"`, `need "Vein.Web"`; in `hear *Vein.Web.Http.@Request as r`
call `do look()`, `do navBar(r.path)`, bring content, then `emit *Vein.Web.Http.@Render { }`. A value is
saved with `emit @Save { key: "level", value: "" + level }` and read back with `emit @Load { }` →
`hear @Loaded as l { if l.key == "level" { level = int(l.value) } }`.

A new game: `tools\new-game.ps1 -Name MyGame -Kind 3d` (VeinGodot) makes a project whose own code is
`game/game.vein`. An excerpt from VeinGodot's `demo3d/rules.vein` (94 lines, runs compiled):

```text
bundle Demo by you {
    need "game.Movement"
    need "game.Cameras"
    need "game.Collect"
    need "game.Pause"
    need "Vein.Transform"
    need "Vein.Graphics"
    need "Vein.UI"
    need "Vein.Game"
    mark #Hero
    shard Start {
        run once {
            let hero = spawn()
            attach $Position to hero { x: 0.0, y: 0.0, z: 0.0 }
            attach $Rotation to hero { x: 0.0, y: 0.0, z: 0.0 }
            attach $Model to hero { source: "hero.tscn" }
            attach $Animation to hero { name: "idle" }
            attach $Walker to hero { }
            attach $Jumper to hero { }
            attach $Collider to hero { width: 0.4, height: 1.0 }
            mark hero #Hero
            mark hero #Collector
            mark hero #CameraTarget
            let eye = spawn()
            attach $Position to eye { x: 0.0, y: 5.0, z: 8.0 }
            attach $Rotation to eye { x: -0.5, y: 0.0, z: 0.0 }
            attach $Camera to eye { zoom: 1.0 }
            attach $OrbitCamera to eye { }
            let gems = spawn()
            attach $Waves to gems { model: "gem.tscn", clip: "spin", first: 4, growth: 1 }
        }
    }
}
```

Without a manifest, a single bundle that `need`s an installed bundle (a library, or a project's `bundles/`)
is linked as an implicit app, so the needed bundle's shards run. A `start` still fires only for the
principal.

---

## 13. Runtimes: interpreter and compiled

- **Interpreter** — the whole language; deterministic (seeded `random`, explicit frame clock).
- **Compiled** — C# on an ECS runtime (`veinc emit`, or JIT-compiled in a host), ~14–25× faster. The
  backend never emits silently-wrong code: anything it cannot compile is a **note**, and a host then
  runs the program on the interpreter (`game.RuntimeNote` says why). **Not compiled yet**: `@Fetch` and `@Console` (`@Listen`/`@Link`/`@Send` DO compile,
  carried out by the host), list element assignment and list growth, and the built-ins `here pick
  toJson fromJson args now sort remove slice env`.
- Both are held equal by `tools/check-backend.sh` (diffs program output) and parity tests.
- Compiled, a `target` keeps its population between frames and is updated per identity when a shape or mark it
  reads changes (any number of shapes, marks and `not` marks; docs/PERF.md "Targets that update"). Nothing to write
  differently: a mark change no target reads costs no target anything.
- Compiled DOES carry: a needed library's events (linked into one program, both ways), `@Print`,
  `@PlaySound`, `@Quit` and the files (`@ReadFile`/`@WriteFile` → `@FileLoaded`/`@FileWritten`/`@FileMissing`).
- Compiled `weave` and `toText` (D23) run through the interpreter's own Weaver and writer, so reading, naming,
  links and `@Woven`/`@Unwoven` are one implementation (`samples/weave_links.vein`, `weave_formats.vein`).
- Also compiled (2026-10-31): `~` collections (D24, the interpreter's `CollectionRules`), `every N` (the host's clock,
  or the wall in a standalone run), every `audience` and `d.from carries #M` (the compiled `from` holds the sender's
  key, marks and shapes), and a `start @Event` in a standalone run.
- Known difference: compiled `@Print` happens when its handler runs; the interpreter's when the queue
  drains (same lines, possibly different interleaving with other events).

---

## 14. Tooling

`veinc <command> <file.vein>` (`src/Vein.Cli`; exit 0 ok, 1 errors, 2 usage):

| Command | Does |
|---|---|
| `new bundle\|app\|scratch <Name> [--author A] [--workload site-bundles]` | scaffold a project (a workload is a starting program) |
| `add\|remove <Package>`, `restore`, `packages` | library packages for a project with no build: `.veinproj` Packages → `.vein/libraries` |
| `check <file>` | all diagnostics; prints `ok` when clean |
| `run <file> [--ticks N] [-- args…]` | console mode: stdin → `@Input`, `@Print` → stdout |
| `render <file> [path] [--set k=v]` | one request → `HTTP status` + body |
| `serve <file> [--port 8080] [--host H] [--guest] [--workers N]` | a real HTTP server; it reloads the program when its files change; `--guest` for a stranger's code (§17.17); `--workers`: requests answered at once (default 64, or 8 per processor; a guest one per processor) — a request waiting on @Fetch holds one, so a program that asks a database needs many (2026-11-25, Syrup Cards' API: 48 → 212 a second on 4 workers vs the default) |
| `build <file> [-o x.exe]` | a standalone executable; it carries the `vein.settings` beside the source, and a `vein.settings` beside the exe replaces that one (each machine its own) |
| `emit <file> [-o dir]` | the generated C# (notes on stderr) |
| `test <folder>` | golden tests (`name.out`, `.in`, `.args`, …) |
| `symbols <app.vein> [--json]` | every shared qualified symbol, collisions |
| `events <file> [--json]` | every event with required/default fields |
| `scaffold <file> '&Builder'` | the argument slots of a builder/event/shape |
| `exec <file>` | the static execution model (waves, ordering, conflicts) |
| `graph`, `ir`, `ast`, `tokens` | internals |
| `settings <file> [set K=V | reset K]` | the program's `tune` settings (its libraries' too) and their `vein.settings` values |
| `connectome <file> [--json]` | every shard template the file can see: settings, what it needs/refuses/writes/gives/emits, and relations (feeds, stops, may clash, alternative, unproduced), all discovered, none tested (§17.18); `--faculty [templates]`: a faculty's facts, commits per trigger included |
| `lock <app>` | accept changed signatures in `vein.lock` (records members used from `bundles/`; a moved parameter is VS0344) |

The **Workbench** (`dotnet run --project src/Vein.Workbench`) is the IDE: live red underlines, sigil
completion, `?` signature fill, F12/Shift+F12 across bundles, Events wiring view, IR tree, runtime
stepper, web preview, AI assistant that compiles suggestions before offering them.

---

## 15. Diagnostics you will see most

| Code | Meaning |
|---|---|
| VS0003 | string literal broken across a line |
| VS0006 | `!` / `!=` used — write `not` |
| VS0008 | `not x == y` — write `not (x == y)` |
| VS0100 / VS0104 | parse error (often a keyword used as a name, or `else` on its own line) |
| VS0105 / VS0107 | SF given a return type / `return`; `shared` outside a publicator |
| VS0204 / VS0228 | `bring` with too many / too few arguments |
| VS0216 / VS0217 | ambiguous bare name from two `need`s / `need` shadowing a built-in |
| VS0218 | mark used but not declared in the bundle |
| VS0227 | `emit` field not in the event (value dropped) |
| VS0234 | unknown function |
| VS0320 | two declarations with the same name (no overloading) |
| VS0341 / VS0342 | missing `do` on an SF call / `do` on an fn or built-in |
| VS0348 | re-`attach` replaces the whole component (note) |
| VS0349 | `->` return syntax — write `return T` |
| VS0350–VS0354 | `mute`/`audience` naming problems |
| VS0355 / VS0356 | `tune` not on a shard var / a setting without a literal starting value |
| VS0357 / VS0358 | a `vein.settings` line naming no setting / a value of the wrong type |
| VS0415 / VS0416 | an `order` naming a shard without the hear, or twice / bundles' orders that disagree — settle it in `vein.order` |
| VS0417 / VS0418 | a `vein.order` line that orders nothing / a group outside 1–10, or on a `settled` hear |
| VS0419 | a `vein.marks` line that marks nothing (malformed, or a shard its bundle does not have) |
| VS0420 | `*you.Bank.Talk.#Frozen` names no shared mark — misspelt, or the bundle keeps it private (no `shared("…")`) |
| VS0424 | note: your own copy of a registry word — remove it, the registry has it (D36) |
| VS0425 | note: your word has the registry's name but other fields — it stays yours (D36) |
| VS0427 | another bundle gives a keyed mark (mark/unmark, a shard carrying it, vein.marks) — only its issuer does, after its secret (D37) |
| VS0428 | `opens` outside the keyed mark's bundle or on a plain mark; `mark h.from #M` with a plain mark (D37) |
| VS0429 | warning: a keyed mark with no secret in vein.keys / VEIN_KEYS — nothing can open it (D37) |
| VS0430 | `keyed("…")` on something other than a mark (D37) |
| VS0431 | a name that is nothing: no local, parameter, loop variable, shard var or function — misspelt or never declared (it would read as "", 0, false) |
| VS0432 | a `.vss` line that is not `!Name` or `*A.B.P.!Name`, a name listed twice, or a file name that makes no bundle name (§17.18) |
| VS0433 | a `.vss` `!Name` that two bundles share as templates — write the one you mean in full |
| VS0434 | warning: a `.vss` template whose bundle also runs shards of its own — they come along with it |
| VS0386 | `from` (or a `.vss` line) naming no shared template, or a use-site `tune` naming no setting of it |
| VS0426 | note: another bundle shares an event of this name with fields that do not fit yours — the two stay apart (D36) |
| VS0421 | `near(…)` anywhere but `target … on near(who, r)`, or `on near` with other than two arguments (D35) |
| VS0422 | `hear @E` of a shared event declared in a bundle this one does not `need`: it never runs — add the `need` |
| VS0423 | an event field `source: Entity` or `origin: Entity`: the envelope's, so hosts drop it — name it `what`, `item`… |
| VS0387 / VS0388 | `!S.x` where `x` is not a setting of `S` / a value of the wrong type for it |
| VS0389 | a loom whose shapes share a field name (`$Position` + `$Rotation`): one value would overwrite the other — keep one, give the other its own loom |

---

## 16. Writing checklist (run through this before answering)

1. Every statement on its own line; continuations end the line with an operator or `,`; `} else {` on one line.
2. No `!`, `!=`, `&&`, `||`, `;`, `->`, lambdas, `for`, `class`, `'c'`.
3. Floats written with `.0` (`5.0`, not `5`) where a float is meant.
4. Every mark used is declared (`mark #X`) if the bundle declares any.
5. SF calls have `do`; fn/built-in calls don't.
6. Shapes from the stdlib: `need "Vein.X"` then bare `$Name` in `target`/`attach`; qualified `*Vein…`
   only in `emit`/`hear`/includes/calls.
7. Structural changes are deferred: don't expect to `target` what you just attached in the same event.
8. Read merged / folded values and do pick-ups and deaths in `settled`.
9. No reserved word (`on count map sync transform`, any keyword) as a variable, parameter or builder
   parameter; `markup css code line` only as a builder's output field.
10. If unsure whether something exists, say so and suggest `veinc check` — do not invent syntax.
11. A number a designer will want to change goes in a shard as `tune("what it changes")` above a `var`
    with a literal starting value — never computed — and is changed in `vein.settings`, not by editing
    the shard.
12. Shape it to stay readable ([RULES-OF-THUMB.md](RULES-OF-THUMB.md)): give data its own shapes; more than two
    nested `target`s means a link is missing (`$Parent { of }` = where it sits, `$Owner { ownerId }` = what it belongs
    to, both in Vein.Core: use them before inventing one); save with `toText<Format>(Loom)`, load with
    `weave Loom(text)` through the same loom (built in — no `need`).
13. Every state, and every change of state, is a mark: `unmark` the old, `mark` the new, and `target` by the
    mark (`target $Unit #OnBoard not #Attacked as u`). No text or bool field for "where it is" or "what it
    has done": fields are for values. Data from `fromJson` that has states goes through a loom first, so it
    is identities that can carry marks.
14. A hear that needs the FINAL payload (health, a HUD number) is `hear @E settled`; a plain hear reads its round.
15. Order between hears is `need` first; move one with `group N` only when it must run early or late (§17.3).
16. A shard's marks for a library you cannot edit go in the project's `vein.marks`, not in that library (§17.4).
17. "Who is within r of x" is `target $S on near(x, r) as o`, never a scan of every body with a distance check
    (§17.9). Keep an exact check inside it when the game measures on the ground (x and z): `near` is 3D.
18. A program that is mostly existing behaviour starts as a `.vss`: `veinc connectome` lists the templates, each
    becomes one `!Name` line, values go in `vein.settings` `[you.<Stem>]`, and only the new part is VeinScript, in
    `shards/` (§17.18). A behaviour two programs need is a `shared("…")` shard in a publicator: then a `.vss` can name it.

---

## 17. Added since the first edition (D24–D39, to 2026-12-02)

### 17.1 Collections — `~` fields (D24, `samples/collections.vein`)

Many of something is a field with a declared kind, never a list of ids you manage by hand:

```vein
shape $Room   { name: string, ~<list> exits: $Room }       // ordered, repeats allowed
shape $Guild  { name: string, ~<set> members: $Person }    // each once
shape $Chat   { ~<ring 3> lines: string }                  // only the last 3
shape $Board  { name: string, ~<map> scores: string | int }
shape $Move   { key: string, ~<list> steps: owns $Step }   // `owns`: the steps die with the move
```

- The `~` is where you see it: `g.Guild.~members`, `b.Board.~scores.put("ann", 3)`, `.add(x)`, `.remove(x)`,
  `.clear()`, `.has(x)`, `len(r.Room.~exits)`.
- Walks are flat: `target $Room.~exits as r, x { … }` is ONE loop over every (room, exit).
- Changes land at the commit, like `attach`. A destroyed identity leaves every collection that named it.
- `add`, `remove`, `put`, `has`, `owns` are contextual words, still legal names.

### 17.2 Payload folds and `hear … settled` (D31, `docs/PAYLOAD-FOLDS.md`)

Every hearer reads the payload AS IT ARRIVED at its round, never another hearer's write. A write is a
contribution; the field's fold combines them; a `settled` hear reads the result and may not write it (VS0407):

```vein
event @Ping { score: int folds sum, tags: list<string> folds append, who: string folds join "+", note: string }
shard A { hear @Ping as p { p.score += 5  p.tags += "A" } }
shard Z { hear @Ping settled as p { do print("\(p.score)") } }   // sent + every hearer's amount, any order
```

Folds: `sum min max all any append "append sorted" join "sep" union merge`. A field with no fold takes ONE writer:
two different values are a conflict (VS0409 at check time, a diagnostic at run time).

### 17.3 Hear order: rounds, groups, `order` (D33, `samples/hear_groups/`)

An event's hears run in ROUNDS; each round reads the payload as the round before folded it. So a payload can change
many times on its way — bonuses, then armor, then a shield — each change in the bundle that owns it:

- **Groups 1–10, 5 unless said.** `hear @Hit group 2 as h` (early), `shard Guard group 8 { … }` (all its hears late).
  A lower group runs first. Write a group only to move something.
- **Inside a group, `need` decides:** a bundle's hears run after the hears of the bundles it `need`s. The game, which
  needs its kits, has the last word. Within one bundle, all hears share a round (and fold, 17.2).
- **An exact chain:** `order @Hit { !Boost  *action.Fighters.!Armor  !Guard }` — each its own round, in that order.
  Two bundles' chains merge when they fit into one; otherwise VS0416 says to settle it in `vein.order`.
- `veinc flow <file>` prints each hear as `hear @Blow (group 3 · round 1 of 5)`.

### 17.4 The project's files (beside `.veinproj`, else beside the program)

| File | What the PROJECT says | Format |
|---|---|---|
| `vein.settings` | values of `tune` settings (D21) | `[Author.Bundle]` then `Shard.var = 6.5` |
| `vein.order` | when hears run (D33) | `@Event`, then `group 3: a.B.*`, `group 9: a.B.Shard`, or plain `a.B.Shard` lines (a chain) |
| `vein.marks` | marks shards carry from the start (D20) | `#Banned`, then `spam.Bots.*` or `you.Chat.Spammer` |
| `vein.lock` | signatures the program was written against (RULES 20a) | written by `veinc run`/`build`; commit it |

Each overrides what bundles say WITHOUT editing them — that is how a project tunes, orders and marks a library.
A line that does nothing is a warning (VS0357/0358, VS0417, VS0419).

### 17.5 Smaller things since the first edition

- `target $S not #Dead` (D25), `x carries $Health #Enemy not #Dead` (D20 addendum) — a query's head as a yes/no.
- Views (`ShardView Name on $Shape as x { … }`, D26), templates (`shard X from *A.B.P.!T { tune n = 3 }`, D27),
  settings in code (`!Boards.hideDone = true`, D28), interpolation `"HP: \(hp)"` (D29).
- `format` / `loom` / `weave Loom(text)` turn text (JSON, CSV…) into identities (D23).
- A standard vocabulary of shapes and marks (`$Position`, `#Dead`…) that hosts and kits agree on (D32,
  `docs/VOCABULARY.md`); a lookalike name such as `$Position2d` is VS0411.

### 17.6 Another bundle's mark, by its full name (2026-11-07)

Marks link by their bare name, so `#Frozen` means every bundle's `#Frozen` at once. Where you want to say WHOSE,
write the path to the publicator that shares it — anywhere a mark is read: `target`, `not`, `audience`,
`mark`/`unmark`, `carries`, `mute`, `match … when`, a view's `on`, and as a value.

```vein
need "you.Bank"
target $Name *you.Bank.Talk.#Frozen as a { … }          // Bank's #Frozen — Bank shares it in publicator Talk
target $Name not *Bank.Talk.#Frozen as a { … }          // a shortened path is enough while only one bundle answers
if a carries *you.Bank.Talk.#Frozen { unmark a *you.Bank.Talk.#Frozen }
hear @Say as s audience not *you.Bank.Talk.#Frozen { … }
```

- The path must name a mark that bundle SHARES (`shared("…")` above `mark #Frozen` in a publicator). Misspelt, or
  private: **VS0420**. A shortened path two bundles answer: **VS0306** — add the author.
- It counts as declared, so a bundle that checks its marks (VS0218) asks nothing more.
- It runs as the bare `#Frozen`: a qualified mark is always a SHARED one, and shared marks keep their bare name
  (§17.7).
- The bare form stays normal: `need "you.Bank"` then `#Frozen`. Reach for the path when two bundles you need both
  share the name, or to make the owner plain to a reader.

### 17.7 A mark you do not share is yours (D32 stage 2, 2026-11-07)

A mark a bundle declares without `shared` — and that is not standard — is that bundle's own. Two bundles that both
`mark #Frozen` for themselves get two marks: the weather mod's `target $Needs #Frozen as x { unmark x #Frozen }`
thaws only what the weather froze, never the valley's villagers kept home by the valley's own `#Frozen`.

```vein
bundle Weather by wild {
    mark #Frozen                         // private: only this bundle's code reaches it
    publicator Sky {
        shared("Iced over: no grazing until it thaws.")
        mark #Iced                       // shared: every bundle that needs Weather means this one mark
    }
}
```

- **Shared and standard marks are one mark**, whoever declares them: `#Gameplay` (a pause reaches every bundle's
  shards), `#Dead`, `#Hidden`, `#Solid`, `#Player`… — the list is docs/VOCABULARY.md's.
- The linker renames only a private mark that another linked bundle also names, to `Bundle.Name` (`Weather.Frozen`);
  a host or a printout shows that spelling. A private mark nobody else names keeps its name.
- To let another bundle mark, query or `carries` your mark, share it. Using another bundle's private mark by its bare
  name now names a mark of YOUR bundle (or none).

### 17.8 A served program asks kits; headers both ways (D34, 2026-11-08; one kit, shared events only, 2026-11-09)

`veinc serve` can let a program ask KITS what should happen: stdlib **Vein.Rules**. The kits are the folders under the
serving project's `.veinproj` "Bundles" (one kit per folder), and only their RULE bundles run, never a look (one
that needs Graphics, UI or Audio). The host runs the world and the answer is heard in the same request. This is
VeinWagon's whole API, in VeinScript:

```vein
bundle Wagon by me {
    need "Vein.Web"
    need "Vein.Rest"
    need "Vein.Rules"
    shard Api {
        hear @Request as r {
            let key = *Vein.Rest.Headers.header(r.headers, "X-Vein-Key")   // any case; "" when absent
            if r.path == "/v1/ask" and not (key == "") { emit @AskRules { request: r.body, also: "core", maxThings: 2000 } }
        }
        hear @RulesAnswered as a { emit @Response { status: 200, body: a.body, headers: "Content-Type: application/json" } }
        hear @RulesFailed as f { emit @Response { status: f.status, body: f.body, headers: "Content-Type: application/json" } }
    }
}
```

- `@Request.headers` / `@Response.headers`: one string, `Name: Value` per line, as `@Fetch` carries them. A
  Content-Type you set wins; without one, a body that looks like HTML goes as HTML, anything else as plain text.
- `@AskRules { request, also, maxThings, maxAsks, maxTicks, tag }` → `@RulesAnswered { body, kits, things, ticks,
  ms, tag }` or `@RulesFailed { status, error, body, tag }` (400 the request's fault, 500 the kits', 503 no host:
  `veinc run` answers that at once). `@ListKits { also, kit }` → `@KitsListed { body }`: every kit, or the one `kit`
  names (an unknown one is @RulesFailed 400, naming the kits). The JSON is VeinWagon's docs/API.md, passed through.
  An answer carries the kits' SHARED shapes and events only: a private one is a kit's own bookkeeping.
- Requests run at once under `veinc serve`, each in its own world: never keep state in a shard var across requests.

### 17.9 Who is near: `on near(who, r)` (D35, 2026-11-10, `samples/near.vein`)

```vein
target $Position #Guard as g {
    target $Wanted not #Hidden on near(g, 8.0) as w {    // every identity within 8 of g
        emit @Spotted { who: g, what: w }
    }
}
```

- `on` took one identity (D22); it also takes a place. The query yields every identity whose place is within `r` of
  `who` (3D, inclusive) that carries what it names — shapes, marks, `not` marks — **never `who`**, in spawn order.
- The place is `$World` when the identity has one, else `$Position`. Measured where everything stood at the **last
  commit**, `who` included: a move written this tick is found where it went from the next commit on.
- Both runtimes keep a grid; a program that never asks pays nothing. It replaces the scan-every-body loop — 2,000
  bodies each counting neighbours: 602 ms a frame scanned, 9 ms with `near` (`tools/check-near.sh`).
- `near` is a word only right after `on`, before `(`: `let near = 3` and your own `fn near` stay yours. Anywhere else
  `near(…)` is VS0421 — it is not a function that answers a list to count.
- A ground game (x and z) keeps its own exact check inside the loop and asks a little more, so a body mid-jump is
  still in: `on near(f, aggro + 3.0)` then `if distance(…) <= aggro`.

### 17.10 The registry: words you never declare (D36, 2026-11-11; search and propose, D32 stage 3)

```
veinc vocab movement        $Motion, $Speed, #Moving … with meaning, fields and who declares each
veinc vocab propose '$Stamina' "Points a runner spends to sprint." "points: float = 100.0"
veinc vocab gate kits/      before publishing: every shared word is the registry's or asked for
```

- **The registry's words need no declaration and no `need`:** `$Health $Mana $Team $Speed $Item $Price $Purse $Level
  $Motion $Position $Name $Owner`, `#Dead #Player #Enemy #Moving`, `@Died @Used @Sold @Refused @Earned @Arrived` … (all in
  `vein-registry/Registry.vein`). Write `attach $Health to e { hp: 5.0 }` or `hear @Died as d` in any bundle. Every
  bundle that names one reads the same data, marks the same state, hears the same event.
- Declare only what is yours. Your own copy of a registry word fits and lands on it (note VS0424: remove it); one with
  other fields stays yours (note VS0425).
- **samples/three_devs/** is the picture: three developers, three bundles, each file only what its author made — the
  registry's words undeclared, the others' shared words by one `need` each, ann's builder brought by cat (`bring
  Sheep(…)`), ben's wolves hunting sheep ben never spawns.
- `veinc vocab [words]` lists every shared shape, mark, event, builder, function and format a project reaches; a search
  matches names, meanings and fields by stem. Search before you declare a shape.
- **In a project, read `.vein/WORDS.md` first** (2026-12-12): everything it can write, by source, with the `need` line
  each bundle takes and each builder's parameters in binding order. `veinc words` rewrites it; `new`, `restore`, `add` and
  `remove` do too. The Workbench's Words tab is the same list, searchable.
- `$MyHealth`, `$Health2`, `$HealthData` are VS0411: a copy of a vocabulary word that no kit reads.
- A word nobody has: `veinc vocab propose` asks the Registry service when `VEIN_REGISTRY` names it (Desktop/VeinRegistry;
  key in `VEIN_REGISTRY_KEY`), else writes `vein-registry/proposals/<Name>.md`, with the nearest words; say why none of
  them does. A name already asked for counts as support. Do not invent a `contract` keyword.
- Two bundles that each SHARE `@Healed` with fields that fit (same type and default where both have a field, a default
  on a field only one has) are one event: each hears the other's. Fields that do not fit stay apart (note VS0426).
- Publishing a library: `veinc vocab gate <dir>` blocks a shared word neither in the registry nor asked for
  (`--propose` asks for each); other fields than the registry's word are a warning only. `--resolver`, or a
  `resolver.json` in `<dir>` (`{"reusable": "warn|block|off", "partial": …, "atlas": "optional|required", "ignore": […]}`),
  also compares each word with what public checkouts hold (VeinAtlas `resolve duplicates`), as warnings by default.
  Gate the project folder (with its `.veinproj` or `bundles/`): a bare folder checks nothing, and says so.
- A shape grows by fields at the END, each with a default; then a bundle built against the old one still links.

### 17.11 Keyed marks: a mark only its secret gives (D37, 2026-11-11; samples/key_marks, samples/three_keys)

```vein
publicator Keys {
    keyed("A reporting service's API key.")    // shared to READ
    mark #StatsKey
}
shard Gate {
    hear @Connect as c { if c.secret opens #StatsKey { mark c.from #StatsKey } }   // the only way to GIVE it
    hear @Unlock as u { if u.code opens #VaultKey { mark u.who #VaultKey } }       // on an identity
}
shard Hall { hear @AskReport as a audience #StatsKey { … } }                      // reading: anywhere
```

- Any bundle may READ a keyed mark (`audience`, `carries`, `target`); only its own bundle GIVES it — anywhere else
  `mark`, `unmark`, `shard S #Key` and a vein.marks line are VS0427 — and only after `x opens #Key` (VS0428 outside it).
- `mark h.from #Key` gives it to the SHARD that sent the event: everything that shard sends after carries it.
- Secrets live in `vein.keys` beside .veinproj (or the file VEIN_KEYS names): `#StatsKey = "…"`. Never commit it:
  `veinc keys new '#StatsKey'` writes a strong secret, prints it once and adds vein.keys to .gitignore. `veinc keys`
  lists keyed marks and which have a secret; one with none is VS0429. Revoke with a new secret.
- A secret is never in code: the shop's are read from vein.keys when the program runs; a partner sends its own from
  `env("STATS_API_KEY")`. vein.settings is compiled in — not a place for a real secret.

### 17.12 A wallet in the browser: stdlib Vein.WebKeys (D38, 2026-11-12)

A site written in VeinScript can let its visitors hold keys and sign, while the server never sees a key or a
password. Words, as Vein.Web's `addNumber`: each returns a browser statement.

```vein
need "Vein.WebKeys"
bring Js(walletScript())       // once per page: the browser's wallet code (WebCrypto, Vein.Crypto's formats)
bring Js(walletCarry())        // a wallet page: the address rides along as ?a=<address>, so the server renders it
bring Raw("<button type='button' onclick=\"" + walletMake("pw", "pw2", "note", "/wallet") + "\">Make my wallet</button>")
// to act: the server prepares the exact text, the browser signs it, the server checks it
bring Raw("<form id='signing' method='post' action='/signed'><input type='hidden' name='text' value='" + html(signable(t)) + "'>" +
          "<input type='hidden' name='sig' value=''></form>")
bring Raw("<input id='pw' type='password'> <button type='button' onclick=\"" + walletSign("signing", "pw", "note") + "\">Sign</button>")
hear @Request as r { if r.path == "/signed" { if verify(unsignable(r.text), r.sig, r.a) { … } } }
```

- The keys are made in the browser and kept there only LOCKED (`veinWallet` in localStorage, PBKDF2 → AES-GCM), with
  the public key (`veinAddress`). `walletBackup()` downloads the locked text; `walletRestore` brings it back.
- The password input has NO `name`, so a form never sends it. `walletSign` unlocks, signs the form's `text` field
  (`signable` keeps it on one line) into its `sig`, and sends the form.
- Formats are Vein.Crypto's, byte for byte: a browser key is a `newKeys()` key, a browser signature passes `verify`.
- A server that carries what it will send through the page should seal it with its own secret (the VeinChain Door:
  `sha256(secret + "|" + sha256(…))`), so a page cannot change it on the way.
- Missing request fields read as `""` (`r.a` with no `?a=`).
- **Recovery words** (2026-11-12): Vein.Crypto's `newPhrase()` (12 words of the 256 in `phraseWords()`, from `token`),
  `isPhrase`, `phraseNormal`; `lock(keys, phrase)` is a copy the words open. In the browser, `walletMake(pw, pw2, note,
  wordsId, formId)` also shows 12 words and fills the form `formId` (a, locked, when, sig: a signature over
  `recoveryText(address, locked, at)`), so a server can keep a copy it cannot open; `walletRecover(copyId, wordsId, pw,
  pw2, note, next)` opens it with the words under a new password.
- A desktop password box: Vein.Desktop `bring Password(parent, "", "Password")` (an Input marked `#Secret`: its
  `$Field.value` is what was typed, the window shows dots). VeinChain `app/VeinWallet.vein` is a desktop wallet built on it.
- Built for the VeinChain Door (`door/shards/Wallet.vein`, `Signed.vein`); tested there by `tests/door.sh`.

### 17.13 A desktop app that watches: `every N` and `@Attention` (2026-11-13)

- `every N { }` now runs in a desktop app (the Workbench's ▶, a `veinc build` exe): the window host steps the wall
  clock each frame (`AdvanceEvery`, with the real elapsed time, so a minimized window's timers keep pace). Before,
  a desktop app's `every` blocks never ran.
- `emit *Vein.Desktop.Events.@Attention { title: "…", text: "…" }` asks the user to look: the host brings the
  window forward (restored if minimized, on top for a moment). Show the words yourself, in a widget; the host only
  brings the window. With no window (`veinc run`, a test) it prints `⚠ title: text`, so it is never dropped.
- Emit it once per new thing, not on every check: keep what you last warned about and compare.
- Built for VeinChain's VeinWallet: every minute it asks the node `watch` (a recovery or handover under way on a
  handle the wallet owns or guards), even while locked, and shows a red warning with a Stop button.

### 17.14 Files a site hands out: `public/` (2026-11-13)

- `veinc serve` sends a file from the `public/` folder beside the served program as it is: `public/downloads/x.zip`
  answers `GET /downloads/x.zip`, bytes untouched, with its type (zip, gz, png, svg, css, js, txt, …). A program
  answers in text (`@Response.body`), so a download or an image comes from there, never through a handler.
- GET and HEAD only, a file that exists, inside `public/` (no `..`, no `.hidden` part). Every other path is the
  program's, as before: a page never needs to know the folder exists.
- Built for the VeinChain Door's "run a node" page: its host package (the node, a wallet and a setup) is a download.

### 17.15 Starting another program: stdlib Vein.Programs (2026-11-14)

- `emit *Vein.Programs.Events.@StartProgram { name: "VeinFarm", arg: "…", tag: "…" }` starts the program the PLAYER
  listed under that name in `programs.json` (the files folder first — a game's: user:// — then beside the rules):
  `{ "VeinFarm": { "path": "C:/Games/Godot.exe", "args": ["--path", "C:/Games/VeinFarm"] } }`.
- Answers: `@ProgramStarted`, then `@ProgramEnded { name, code, tag }` between frames when it exits;
  `@ProgramRefused { name, reason, tag }` for a name not listed, no list, a missing file, or a run that may not
  (`--pure`, `veinc serve`).
- A name is never a path, and `arg` only fills the `{arg}` places the entry wrote: data from a network or a chain
  picks among listed programs and never chooses what runs. Interpreter and hosts only (a host event: compiled code
  refuses it). Built for The Horizon's gates.
- An entry may name a scene of the running game instead: `{ "VeinFarm": { "scene": "res://worlds/veinfarm/game/main.tscn" } }`.
  The host opens it in its own window (VeinGame.HostRequest gets `OpenScene { name, scene, tag }`) and raises
  `@ProgramEnded` when the world is left; with no game window, it is refused. The Horizon's gates open games this way.
- A scene entry's `arg` is split on spaces into the world's `args()`: `arg: "--player=aria --coop-host"` is two
  arguments (a path entry fills `{arg}` as before).
- A path entry may also give `cwd` (its folder), `env` (variables, text only), `envFiles` (a variable read from a
  file as it starts, so a key never sits in the list) and `log` (its output, appended). VeinChain's keeper
  (host/node.vein) runs a node's services this way.
- **A keeper outlives its input.** A root `veinc run` ends when stdin ends, unless it listens on the network, or
  hears `@ProgramEnded`: then it waits on the programs it starts until `do quit`. A keeper under systemd
  (`StandardInput=null`) needs this. It is decided by the handler, not by what has started, since a keeper starts
  its programs a few frames in.
- `emit *Vein.Programs.Events.@StopProgram { name, tag }` (2026-11-21) stops the program THIS run started under
  that name, with every program it started in turn (a keeper's services end with it); its `@ProgramEnded` follows.
  A name with nothing running from this run is `@ProgramRefused` — another program on the machine is never touched.
- A desktop window (Vein.Desktop) hears fetches, peers and program ends between frames, as a game does: since
  2026-11-21 a request to a port nobody holds no longer freezes the window (VeinChain's host/panel/panel.vein needs this).

### 17.16 Mouse-look and typing: stdlib Vein.Input (2026-11-14)

- `emit *Vein.Input.Mouse.@CaptureMouse { on: true }` asks the host to capture the pointer for an action or
  first-person camera; while it is captured, the host raises `*Vein.Input.Mouse.@MouseLook { dx, dy, wheel }` once a
  frame with what the mouse moved (pixels; the wheel in clicks, also when not captured). Esc and leaving the window
  always free it, and the host says so with `@MouseCaptured { on: false }` — the player is never trapped. Capture on
  a click in the world, free it when a menu opens (VeinTera's shards/Lobby.vein).
- `emit *Vein.Input.Keyboard.@Typing { on: true }` while the player types a name or a chat line: keys and the mouse
  buttons then press no actions (W is a letter, not a step), while `@KeyDown` and `@TextInput` still come; turning it
  on releases what is held. Off gives the keyboard back to the actions.
- A Godot host (VeinGodot's bridge) does all three; `veinc run` has no pointer, and nothing hears them there.
- A world opened in another game's window (17.15) brings its named actions: The Horizon's `tools/sync-worlds.sh`
  copies the game's `[input]` section beside it as `input.godot`, and VeinEmbed adds the actions the lobby lacks while
  the world is open.

### 17.17 A stranger's site: `veinc serve --guest`, and serving a program that changes (2026-11-16)

- `veinc serve site.vein --port 8201 --guest [--guest-mb 10]` serves code the operator did not write: VeinHarbor runs
  the sites VeinChain handles publish. On top of a served program's confinement (its files stay in its folder):
  - `@Fetch` connects to **public addresses only**. Loopback, private, link-local, carrier-grade-NAT and unique-local
    addresses are refused on the address actually connected to, so a name that resolves to this machine, a redirect
    to one, or DNS rebinding gets the same answer: `@Failed { reason: "a guest may not reach this machine or its
    network" }`.
  - `env()` is always `""`; `@Listen`/`@Link` fail; `@AskRules` is `@RulesFailed` 403; `@StartProgram` is refused, as
    for every served program.
  - A request has 5,000,000 steps and 15 s: past either it is answered **503** "this site took too long to answer",
    and the server goes on. An answer over 4 MB is a 500. A write that would make its folder larger than
    `--guest-mb` is refused with `@FileMissing`.
- **Every** `veinc serve` now reloads a program whose `.vein` files changed (looked at, at most every 2 s, on a
  request): a site deploys by copying its files. One that no longer compiles keeps answering with the last version
  that did, and the console says why. A needed bundle outside the program's folder is not watched.
- `Interp.Guesting(dir, budget, folderBytes)` is the guest's interpreter, `NetHttp.IsPublic` the address rule; tests:
  `src/Vein.Tests/GuestServeTests.cs`.

### 17.18 A composition is a list: `.vss` files and `veinc connectome` (D39, 2026-12-02; `docs/VSS.md`)

- A `.vss` file holds one shared **template** (D27) per line, and nothing else:
  ```
  // pit_walkers.vss
  !LevelFile
  !Seek
  !Mortality
  ```
  - `!Name` is the one template of that name the file can see; `*Author.Bundle.Publicator.!Name` picks one when two
    bundles share it.
  - It becomes `bundle PitWalkers by you` (the file's name, PascalCase) holding `shard Seek from *vss.Seek.Travel.!Seek`
    for each line. The copy is named after its template.
  - The bundle needs each template's bundle AND that bundle's own `need`s, so a template's bare names resolve in the
    copy. Since 2026-12-11 a hand-written `shard X from *A.B.P.!T` does the same: no `need` line is repeated.
- **A copy reads as its template did** (2026-12-11, closes COMPILER-LIMITS L1): besides the carried needs, a builder the
  template `bring`s finds the shapes its own bundle needs (`builder Plot { $Plot $Tint }` where `$Tint` is
  Vein.Graphics's — it was VS0204 "takes 2, got 6"), and an enum declared in a shape of a needed bundle reads
  (`Phase.Planning`, VS0431 before). The copier's own names are still found first: hooks keep working.
- **Values** go in `vein.settings` as `[you.PitWalkers]` then `Seek.pace = 2.0`. There is no `tune` in a `.vss`.
- **New code** goes in `shards/` (shards and fns) and `publicators/` (its own marks and events) beside the `.vss`:
  the fragments every bundle has. A fragment cannot `need`; it reaches what the templates' bundles reach, the
  registry's words, and the rest by full path: `do *Vein.Console.Io.print(…)`.
- **Every command takes it** (`check run settings flow emit ir`), and so does a `.veinproj` "Principal".
- **Refused:** anything but a template name (VS0432), a name two bundles share (VS0433), an unknown name (VS0386).
  A template whose bundle runs its own shards brings them (VS0434, a warning). Kits and `need` lines are not
  `.vss` lines (the owner, 2026-12-02): `need "fight.Fighters"` stays in a `.vein`.
- **`veinc connectome <file> [--json]`** lists every template the file can see: its settings, and what it runs on,
  needs, refuses (`not #M`), reads, writes, gives, takes and emits. Then the relations:
  - `feeds`: A emits what B hears, or gives what B targets;
  - `stops`: A gives a mark B refuses;
  - `may clash`: both write a field with no fold;
  - `alternative` and `unproduced`: registry words only.

  All are **discovered, never tested**: a composition that checks itself (`vss/compositions`, `bash vss/check-all.sh`)
  is what shows templates work together.
- Example: `vss/compositions/pit_walkers_vss` (the `.vein` form is `vss/compositions/pit_walkers`). Tests:
  `src/Vein.Tests/VssTests.cs`, `ConnectomeTests.cs`.
- **`veinc connectome <file> --faculty [!A !B …] [--json]`** (VeinContract facts, 2026-12-12): the facts of a
  faculty made of those templates (none named: for a file, every shard written in it, shared or not, so a developer's
  own faculty counts; for a folder, the templates under it). It shows:
  - what it consumes (events from outside), emits, and says to itself;
  - what it modifies (per shape) and writes, with the fields it writes with no fold (where another writer clashes);
  - what it gives, takes, needs and refuses;
  - each outside trigger with its `group` and **how many commits its answer spans**. One commit means its
    structural changes land together. More than one means it emits an event it hears itself and changes state
    again there, so other faculties can see the state in between.

  These are computed and never typed: a person writes a faculty's guarantees, never these. Not yet included: `spawn`,
  `vein.order` files and `order @E` chains. `Tooling/FacultyFacts.cs`, `FacultyFactsTests.cs`.
