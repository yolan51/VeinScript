# VeinScript Standard Library — Architecture Report

Grounded in the **actual repository** as of this writing. The stdlib adapts to the language that
exists; it must **not** redesign it. Where the current language can't express something cleanly, that is
recorded here as a **limitation**, not worked around with new syntax.

---

## 1. Canonical syntax the stdlib uses

Confirmed from the lexer/parser/tests (this is what the compiler accepts today):

```
bundle Name by author {                 // author roots the qualified name (*author.Name.…)
    publicator Group {                  // a bundle's public grouping (visible to this bundle's shards)
        shared("doc")                   // annotation above a decl, ONLY inside a publicator ⇒ public
        shape $Shape { field: T folds sum }    // folds: sum | min | max | replace | first | all | any
        shared("doc")
        event @Event { $Shape, field: T = default }   //   across ALL bundles (`veinc symbols`)
        shared("doc")
        builder Name { param: T   markup = expr }     // markup→@Html, code→@Script, css→@Style
        shared("doc")
        fn compute(v: T) return T { return v }            // computation — callable in any expression
        shared("doc")
        SF announce(v: T) { emit @Event { … } }       // behaviour — a named emit sequence
    }
    shard Name { hear @E as e { emit @E2 { … } } }
    ShardView Name { var s: string   hear @E as e { … } }
}
```

**`shared` is the whole gate.** Nothing is usable from another bundle or app unless it is declared
`shared("…")` inside a `publicator`. That applies uniformly to `$Shape`, `@Event`, `&Builder`, shards,
views, bridges and `SF`s — a decl without it is bundle-private, and a qualified reference to it does not
resolve. Group each publicator by concept and keep that concept's shapes, events and builders together,
so a consumer discovers the whole vocabulary in one place.

**Shapes are the reusable field vocabulary.** A `$Shape` include is a compile-time field-group expansion,
so an event can pull in a *shared* shape from another bundle and the fields land in the lowered type — no
linking and no runtime support required:

```
event @MouseDown { *Vein.Math.Values.$Vec2, button: int }   // → x: float, y: float, button: int
```

Prefer reusing an existing shared shape over re-declaring the same fields — `Vein.Input`'s pointer events
reuse `Vein.Math.Values.$Vec2` rather than each hand-rolling `x: float, y: float`.

Cross-bundle references (surface + validated today): `emit`/`hear`/`start *Author.Bundle.Publicator.@Event`,
`bring *Author.Bundle.Publicator.&Builder(…)`, `*Author.Bundle.Publicator.$Shape` includes in an
event/builder signature, and `*Author.Bundle.Publicator.name(…)` calls to a shared `fn`/`SF`.
`start` is a bundle's single entry.

**Where those references resolve.** Two roots, searched in order: the `stdlib/` folder, then this
project's **`<app>/bundles/`** — so a bundle someone else wrote is usable simply by dropping it there.
stdlib is searched first, so an installed bundle can never shadow `*Vein.Console.Io.print`. Resolution
imports the external declaration into your module **at compile time**, which is why the standard library needs no link step;
the consequence is that only *leaf* primitives cross this way (`fn`/`SF`, builders, shapes, events). An installed
bundle's own shards, views and `start` are not lowered into your module — they are LINKED, by an app that
`need`s it (docs/RUNTIME.md §5): a manifest names its root, and every kit the root needs runs too.

## 2. Current capabilities vs. what the stdlib needs

| Capability | State | Consequence for the stdlib |
|---|---|---|
| shape/event + `folds`, publicator, `shared`, `by author` | **works** | stdlib is authored with these |
| `veinc symbols` cross-bundle discovery + `*` validation | **works** | stdlib's public API is discoverable/validated |
| single-bundle render (`emit`/`hear`/`bring`/`ShardView`) | **works** | a stdlib bundle can render *within itself* (proof) |
| `need "Author.Bundle"` import resolution | **works** | `need "Vein.Console"` makes a bare `print(…)`, `bring Button(…)` and `$Vec2` include resolve; local declarations still win. In an app, a needed kit is linked and its shards run |
| `bring *Bundle.Builder` (qualified builders) | **works** | `LowerBring` resolves a builder path, so another bundle's builders are consumable — bare too, via `need` |
| app **link + run** (load bundles, run together) | **works** | the principal bundle boots; every loaded bundle joins **one** runtime, so a `hear` in one sees an `emit` from another (RUNTIME.md §5.1) |
| `target`/`each tick`/`settled`/`folds` execution | **works** (`--ticks N` drives the clock) | a stdlib shard's schedule blocks run like any other |
| **mark declaration** (`#Mark { }`) | **does not exist** | marks are implicit names; "shared marks" can't be declared |

**Therefore, today the stdlib is:** *authored + discoverable + validated + renderable-within-a-bundle*.
Full cross-bundle *consumption at runtime* arrives with the §6 follow-ons.

## 3. Philosophy — a library is a capability graph

A VeinScript library is **not** a bag of functions. It is a distributable **capability**: a set of
Shapes (state), Events (messages), Shards (behavior), Views (assembly), and Bridges (sync) that together
provide a feature. A consumer imports the capability and *reacts* to its identities/events. Example
chain the design targets:

```
#Collidable → CollisionDetection → @Collisioned → DamageShard → @Damaged → HealthShard → @HealthChanged → UI
```

Responsibilities stay separate and **thin**: Shape = state · Mark = capability tag · Event = occurrence ·
Shard = behavior · Bridge = domain sync · Renderer (backend) = platform visualization.

## 4. Hierarchy (one Core, domains on top, platform backends below)

Bundles are single identifiers authored `by Vein`; the conceptual `Vein.Core` maps to
`bundle Core by Vein` and is referenced `*Vein.Core.…`. (Dotted names like `Vein.Core` are **not** a
current language feature — a naming/`use` follow-on, §6.)

```
Vein.Core     — Lifecycle, Meta/Identity, Quantity(folds), (later) Math, Time, Collections
Vein.Input    — Mouse/Keyboard/Touch as EVENTS (platform-independent identities)
Vein.UI       — View/Panel/Text/Button as SHAPES + @Click etc.; backends render them
Vein.Graphics — $Model, $Animation, @AnimationEnded, $Tint, $Flip, #Hidden (stdlib/Graphics.vein)
Vein.Physics  — #Collidable, CollisionShape, @Collisioned, CollisionDetection shard
Vein.Web      — Http events + html BUILDERS (web is where markup/builders legitimately live)
Vein.WebTheme — the LOOK: palettes, foundation, components (a separate `use`, so channels ≠ taste)
Vein.Desktop  — windows and widgets as identities: $Window $Panel $Toggle $Picture $Choice $Slider $Progress $Space
                $Rule $Scroll $Icon $Tip, builders Window Column Row Scroll Spacer Divider Slider Progress Radios Switch
                Badge IconButton TextArea
                Label Heading Button Input Check Dropdown Picture, #Accent (and Vein.Graphics' #Hidden and $Tint), `do discard(e)`,
                @Edited @Submitted @Toggled @Picked @Slid @WindowClosed
                an application's frame: MenuBar Menu MenuItem ($Shortcut { keys }) Toolbar StatusBar Split($Split { first }),
                #Flat buttons, #Draggable → @Dropped { target, onto }; file dialogs @PickOpenFile @PickSaveFile → @FilePicked / @PickCancelled
                a document app's shell, as TEMPLATES (D27): *Vein.Desktop.Document — $Document, ShardView DocumentWindow (slots
                Menus Tools Sidebar Content Status), shard DocumentFiles (hooks documentNew, documentLoaded(text), documentText())
                *Vein.Desktop.Tabs — $TabStrip { open, ~tabs } over $Tab { label }, ShardView TabItem (drag to reorder),
                shard TabActions; openTab moveTab closeTab openTabOf
                *Vein.Desktop.Board — $TaskBoard ~lanes owns $TaskLane ~cards owns $TaskCard, looms SavedTaskCard SavedTaskLane,
                ShardViews BoardPage BoardList (slot Tools), shard BoardActions (hook boardChanged(board))
                settings (D28): DocumentFiles maxRecents = 6, BoardActions hideDone = false — `tune …` at the copy, `!Copy.name` in code
                (stdlib/Desktop.vein; the Workbench's ▶ draws them — HOSTING.md "Desktop programs")
Vein.Editing  — Place: @Placed { target, x, y, z } (an editor's viewport moved an identity), #Placed. Level: loom LevelThing
                { $Name $Position $Model #Placed }, shard LevelFile (tune file = "level.json", movable = true) — a level
                woven from a file beside the program and written back as the viewport moves its things (HOSTING.md
                "The rules in the editor's viewport")
Vein.Files    — @ReadFile @WriteFile → @FileLoaded @FileWritten @FileMissing; @ListFolder → @FolderListed { entries }; fileName(path), folderOf(path)
```

A single conceptual identity (e.g. `Vein.Input.@MouseDown`) is defined **once**; each backend translates
its native input into that identity. No `Web.MouseDown` / `Desktop.MouseDown` duplication.

## 5. The library (author `Vein`)

Ten platform-independent bundles authored `by Vein`. A bundle has two layers:

- **Publicators = the shared API** (`shared` shapes/events/builders/functions), reachable across bundles
  as `*Vein.Bundle.Publicator.member` and listed by `veinc symbols stdlib/Vein.app.vein`. Totals:
  **36 shapes · 39 events · 36 builders · 27 fn · 11 SF**, in **31 publicators** (re-derive with `veinc symbols stdlib/Vein.app.vein`, do not trust this line). Four of those names are
  declared twice on purpose — `Vein.Net.Peer` re-declares Console's `@Send`/`@Message`/`@Undelivered`/`send`
  so a headless program need not name "Console" to reach the network. `veinc symbols` flags them as
  collisions and says to qualify with the **bundle**, since both bundles share the author `Vein`.
- **No shards.** The library is vocabulary; behaviour is the application's. A `shard` can never be
  `shared` — it is not allowed inside a publicator at all (VS0108) — so one declared in a library would
  not be API: it would be invisible behaviour installed in every consumer merely because they imported
  the vocabulary, e.g. an `each tick` system in their frame loop. `Stdlib_declares_no_behaviour` enforces
  this. Reusable *logic* ships as a `shared` `fn` (computation) or `SF` (a named emit sequence) instead,
  which the consumer calls explicitly.

**Every shared event carries a payload** — an occurrence about an identity carries the `Entity` it
concerns (`entity`/`target`/`a,b`), so events move real data across a program. `folds sum` is used only
where genuinely multi-contributor (`$Pool`, `$Counter`, `$Velocity`).

**Provenance is not declared here — it's a language guarantee.** On top of the declared payload, the
runtime auto-attaches a provenance envelope (`from`, `origin`, `id`, `cause`, `trail`, `source`,
`bundle`) to **every** event in **every** bundle/app, always readable on a `hear` binding
(`d.from.kind`, …). It is a core feature of the language, not a stdlib member, so it is documented in
[LANGUAGE.md §3.7](LANGUAGE.md) and printed by `veinc events` — not re-declared in any bundle.

| Bundle | Publicators · shared members (API) | Bundle shards (behaviour) |
|---|---|---|
| **Core** | `Lifecycle` (`@Spawned`/`@Destroyed`/`@Enabled`/`@Disabled {entity}`) · `Meta` (`$Name` `$Tag` `$Layer`) · `Quantity` (`$Pool{current folds sum, max}` `$Counter{value folds sum}`) · `Relations` (`$Parent{of:Entity}` `$Owner{ownerId:Entity}`, `do ownedBy(e, owner)`) | `Reaper` |
| **Math** | `Values` (`$Vec2` `$Vec3` `$Vec4` `$Color` `$Rect`) | — |
| **Filter** | `Range` (`between` `outside` `firstN`) · `Whole` (`divisible` `even` `odd` `sign`) | — |
| **Transform** | `Spatial` (`$Position` `$Rotation` `$Scale` `$Velocity{x,y,z folds sum}`) · `Motion` (`@Moved{entity,x,y,z}`) | `Integrator` |
| **Input** | `Mouse` (`@MouseDown`/`@MouseUp{x,y,button}` `@MouseMove{x,y}`) · `Keyboard` (`@KeyDown`/`@KeyUp{key}` `@TextInput{text}`) | — |
| **UI** | `Widgets` (`$Text` `$Button` `$Field` `$Image`) · `Interaction` (`@Clicked`/`@Focused`/`@Blurred`/`@Hovered {target:Entity}`) | — |
| **Time** | `Clock` (`$Clock{now,delta}` `@Ticked{frame,delta}`) | — |
| **Game** | `Collision` (`$Collider` `@Collided{a,b:Entity}`) · `Bodies` (`$Body`) · `Combat` (`@Damaged{target,amount}`) | `CollisionDetection` `GravitySystem` `DamageSystem` |
| **Web** | `Http` (`@Request{path,method,body,headers}` `@Html` `@Style` `@Script` `@Render` `@Response{status,body,headers}`) · `Elements` — every element is a **shape + a builder that includes it**: `$Heading` `$Subheading` `$Subsubheading` `$Paragraph` `$Link` `$ListItem` `$CodeBlock` `$Container` `$Markup` `$Form` with builders `Heading` `Subheading` `Subsubheading` `Paragraph` `Link` `ListItem` `CodeBlock` `Open` `OpenAs` `Close` `Raw` `Form`; `&Button`/`&Image` reuse `*Vein.UI.Widgets.$Button`/`$Image` rather than declaring a second one, and `&JumpLine` has no shape because it carries no data · `Styles` (`Rule` `Css` → `@Style`) · `Scripts` (`Define` `Js` → `@Script`) · `Js` — behaviour COMPOSED rather than quoted: `seq` `raw` `text` `expr` `addNumber` `addClass` `removeClass` `toggleClass` `goto` `alert` `log`, each a `fn` returning a JS statement, so `addNumber(domId(out), 1)` replaces a hand-spelled `"var e=document.getElementById('"+…"');e.innerText=(+e.innerText)+1"` and the element id still comes from the identity. Each takes an element ID rather than a JS expression, so the lookup binds to a local once instead of nesting into every position. A literal value is single-quoted and NOT escaped, so a value containing `'` breaks the output — `raw` is the way out until the language has a string-escape function — a builder's **output field** picks its channel (`markup`/`css`/`code`), so a stylesheet and a script assemble exactly as a page does. The include is a compile-time field expansion, so `bring Heading("…")` costs nothing extra; what it buys is that the *same* declaration can be `attach`ed, turning a page into a `target` query rather than a list of literals. A builder cannot wrap other fragments, so a container is spelled as its two halves — `&Open`/`&OpenAs` … `&Close` — and `&Raw` stays the escape hatch for anything the vocabulary does not model | — |
| **WebTheme** | `Palettes` (`Slate` `Ink` — `:root` + `.dark` custom properties, nothing else) · `Foundation` (`Reset` `Motion`) · `Components` (`NavBar` `HeroArea` `Cards` `Controls` `Prose` `Layout` `Article` `Code` `Callout`) · `Behaviours` (`ThemeToggle`, and `$Clock`+`Clock` → `@Script`) — the look, kept out of `Vein.Web` so taking the channels never means taking the taste. Nothing says a `css =` field holds ONE rule, so a whole stylesheet is a single fragment and choosing a look is `bring`ing the pieces you want. Components never name a colour (they read `var(--brand)` etc.), which is what lets one palette swap restyle a site; `&ThemeToggle` is the other half of the palettes' `.dark` contract | — |
| **Diagnostics** | `Report` (`$Diagnostic` `@DiagnosticRaised`) | `Collector` |
| **Console** | `Io` (`@Print{text}` `@Input{text}` `@Console{name: Mark,firsttext}` `@Send{to: Mark,text}` `@Message{from: Mark,text}` + builders `Line{text}`→`@Print`, `Console{name: Mark,firsttext}`→`@Console`) — console I/O, spawning named console apps, and messaging between them; the runtime bridges `@Print`/`@Input`↔stdout/stdin, `@Console`→a new console window, and `@Send`→another console (delivered as `@Message` over a local named pipe). Addresses are identity references, not strings — write `#Server`, and `#Main` for the root console; an address nothing spawns is reported as VS0212 | — |
| **Net** | `Peer` (`@Listen{as: Mark,at: int,key}` `@Link{name: Mark,at,key}` + `@Send`/`@Message`/`@Undelivered`) — the same messaging vocabulary Console declares, because at runtime they are the **same events**: `@Send` picks the wire when the mark is linked and the pipe when it is not, so a console program goes cross-machine by adding `@Listen`/`@Link` and changing nothing else. Frames are HMAC-signed with a pre-shared `key`, which is what makes `from` a proven identity and `audience` an enforced barrier rather than advice · `Http` (`@Fetch{url,method,body}` `@Fetched{url,status,body}` `@Failed{url,reason}`) — the asymmetric half: a URL is not an identity, so this is a request with a reply. Any status is `@Fetched`; only *no answer* is `@Failed` | — |
| **Crypto** | `Keys` (`newKeys` `publicKey` `fingerprint`) · `Box` (`seal(text, recipient, keys)` `open(sealed, keys, sender)`) · `Signatures` (`sign` `verify`) · `Secrets` (`lock` `unlock` `sha256` `token`) — end-to-end sealing as plain functions over text, the runtime's own .NET cryptography (ECDH + ECDSA on P-256, HKDF-SHA256, AES-256-GCM, PBKDF2, SHA-256) through one implementation (`VeinCrypto`) both runtimes call, so they cannot drift. Functions, not request/answer events, because the work is synchronous and milliseconds long. Total: anything not genuine opens to `""`. Peer's key protects a hop; a sealed box protects the message from every hop. Not covered: metadata (who, when, how long), forward secrecy, and whose card is whose — that is the program's trust decision | — |
| **Money** | `Cash` (`$Amount { cents: int, currency: string }` · `isCents` `parseCents` `formatCents` `splitCents` `shareOf`) — money as WHOLE CENTS in an int, never a float (`0.1 + 0.2` is 0.30000000000000004; `veinc check` warns on a money-named float, **VS0404**). Exact throughout: text read and written digit by digit, a split hands out the leftover cents one by one so the shares add back to the total, a share (a tax, a discount) rounds once, half away from zero. `samples/money.vein` checks itself on both runtimes | — |
| **Rules** | `Asking` (`@AskRules{request,also,maxThings,maxAsks,maxTicks,tag}` → `@RulesAnswered{body,kits,things,ticks,ms}` or `@RulesFailed{status,error,body}` · `@ListKits{also,kit}` → `@KitsListed{body}`: every kit, or one) — kits answering a request from outside any game (D34): a served program asks, the HOST runs the kits' rule bundles in a fresh world of their own (Vein.Hosting's `VeinRules`), and the answer is heard in the same request. The JSON is passed through (VeinWagon's docs/API.md). No host (`veinc run`) answers @RulesFailed 503 at once. VeinWagon is this bundle plus a hundred lines | — |

Notes: game-specific capabilities live in their own **Game** bundle (non-game apps don't pull it in);
Transform is general (spatial is used by apps + games). Input positions are `x,y: float`, not `$Vec2` —
a cross-bundle field-type dependency can't resolve until link+run; UI layout reuses `*Vein.Math.Values.$Rect`
rather than a redundant `$Bounds`. Bundle shards use only **local** events (publicator members of their
own bundle) + `target`/marks — never cross-bundle qualified refs — so each file's `veinc symbols` stays
clean; cross-bundle wiring is the consumer's job.

**Standard marks (conventions).** Capability marks have no declaration form, so they are shared *naming
conventions*, applied with `mark self #X` and matched by `target … #X` / `audience #X`:
`#Enabled #Visible #Focusable #Interactive #Selectable #Movable #Collidable #Destroyable #Renderable`.
A first-class mark declaration (so these become validated shared symbols) is a follow-on (§6.4).

**Discovery vs consumption.** Two independent axes: **`shared`** controls **consumption** (what other
bundles may reference at all), while a **discovery policy** controls **discovery** (what `*` wildcard
enumeration surfaces — autocomplete/browsing). With thousands of bundles, `*` must not list the universe,
so a project drops a plain-text [`vein.discovery`](../samples/vein.discovery) file:
```
silent all              # nothing shows in * unless exposed
expose Vein.Console     # Author | Author.Bundle | Author.Bundle.Publicator (most-specific wins)
```
Silencing only hides an identity from `*`; an explicit `*Vein.Silent.@X` still resolves and runs (that's
`shared`'s job). Today the policy filters the Workbench's `*` completion ([DiscoveryPolicy](../src/Vein.Compiler/Project/DiscoveryPolicy.cs));
applying it to the Dependencies view and `veinc symbols` is a follow-on.

**Transitive dependencies.** Importing a large dependency must not dump its whole tree into `*`. Because
the most-specific rule wins. Name the front door with `silent transitive <Principal>` — that one line
silences the whole tree *and* keeps the principal visible — then expose what you consume:
```
silent transitive *MegaApp.PrincipalBundle   # principal visible; everything else silent
expose *MegaApp.Physics                       # + a dependency you actually consume
```
`MegaApp.Networking`/`Audio`/… stay silent (still *resolvable* if referenced explicitly — silent ≠
inaccessible). (`silent transitive` with no target = silent-by-default root, like `silent all`.)
Fully **automatic** principals (inferred from the import graph, no directive) need the
import/dependency-graph model and are a follow-on.

## 6. Missing capabilities for full consumption (isolated, general-purpose follow-ons)

Each is a general language/runtime capability, **not** a stdlib-specific hack:
1. ~~**Qualified `bring`**~~ — **done, and had been for a while**: `LowerBring` resolves
   `br.BuilderPath` through `ResolveExternalBuilder`, so `bring *Vein.Web.Elements.Button(…)` works.
   This entry was stale.
2. ~~**`use` resolution**~~ — **done** ([Lower.ResolveUsed](../src/Vein.Compiler/Ir/Lower.cs)): after
   every local lookup misses, a bare name is sought in the bundles this one `use`s — builders, shapes
   and `fn`/`SF`. Local declarations win, so the change is strictly additive; a name exported by two
   used bundles is reported (VS0216) rather than picked by dictionary order. Events were already
   dispatching by bare name and are untouched. `use X as Y` still parses an alias that nothing consumes:
   `*Path.member` is the only qualified form, so alias semantics await a syntax decision.
3. ~~**App link + run**~~ — **done** ([AppLinker](../src/Vein.Compiler/Ir/AppLinker.cs), RUNTIME.md §5.1):
   loaded bundles merge into one module and run on one event queue, with the first `load` as the
   principal that boots. Event *routing* is by bare name, which is what lets bundles react to each other;
   `*` still resolves at compile time rather than being dispatched at runtime.
4. (Optional, later) **mark declarations** — a first-class `#Mark` decl so capability marks can be
   shared/validated like shapes/events, instead of being conventions.

Only item 4 is left. `Vein.*` is consumed either by the qualified identity (`*Vein.Console.Io.print`,
always unambiguous) or by naming the bundle once with `use Console` and writing bare names after it. A
program is no longer confined to one bundle either: an app composes several, and each loaded bundle's
shards run in the same runtime.

## 7. Naming rules
- Identities are `PascalCase` (`@MouseDown`, `$Pool`, `Heading`). Fields are `lowerCamel` (`current`,
  `text`, `path`). No C#-isms, no abbreviations, no synonyms for one concept.
- One concept = one identity, defined once, in the lowest layer that owns it (input events in
  `Vein.Input`, not per-domain). Different concepts get clearly different identities.
- **Reusing a stdlib shape means retyping its fields, and the name is what unifies them.** A `shape` body
  takes fields, not `$Shape` includes — only builders and events can include one — so a consumer of
  `Vein.Transform.Spatial.$Position` declares its own `shape $Position { x, y, z: float }`. That is not a
  fork: components unify by **bare name** at link, so both are one component. Diverge on the fields and
  it is **VS0220** where you declared it, or **VS0332** when an app links both. This is why a canonical
  shape earns its keep by being *copied accurately*, and why the check matters more than the file layout.
- **The same rule applies to layout and syntax, not just names.** VeinScript does not take a C-family
  convention on the strength of being familiar — see [SYNTAX-DECISIONS.md](SYNTAX-DECISIONS.md) D3
  (no `for`/`in`/`loop`), D5 (no `class`), D7 (no semicolons), D12 (no `!=`; logic is words). Concretely
  for the stdlib: there is no `std*` grab-bag file. A shape lives with the events and builders of its own
  concept — `$Velocity` beside `@Moved` in `Transform`, not in a header of every type — because that is
  where its `folds sum` is explained. A file collecting "all the basic shapes" would either duplicate
  those definitions or move them away from their meaning, and re-exporting a name a domain bundle already
  exports makes `use Math` + that file **VS0216** on every duplicate.

## 8. Collisions & conflicts
- Simple names *will* repeat across authors/bundles; the **author root + publicator path** disambiguate
  (`*Vein.Core.Lifecycle.@Spawn` vs a game's `*acme.Combat.Sys.@Spawn`). `veinc symbols` flags clashes.
- Keep event payloads **small**; push derivable state into Shapes (e.g. `@Collisioned { a, b }` +
  `$Contact { point, normal, depth }` rather than a giant payload).

## 9. What NOT to add yet
- No new keywords/lifecycle/event semantics; no second type system; no compiler hacks per stdlib type.
- No `use Vein.Core` dotted syntax, no giant universal payloads, no HTML/CSS/JS in Core (that lives in
  `Vein.Web`), no whole-tree build — start at Core + Web, expand on demand.
- *(Mark declarations were on this list and have since shipped: `mark #Enemy` declares one, `shared`
  exports it, and a mark reached through `use` counts as declared. The stdlib declares none yet —
  declaring any in a bundle opts it into VS0218 checking, so that is a deliberate per-bundle call.)*

## 10. Recommended implementation order
1. **Vein.Core** (this pass) — Lifecycle, Meta, Quantity(folds).
2. **Vein.Web** (this pass) — prove builders/shard/ShardView render.
3. Qualified `bring` (§6.1) → then **Vein.UI** shapes + a renderer story.
4. `use` resolution + app link+run (§6.2–3) → real cross-bundle consumption; a `StdDemo` example app.
5. Vein.Input, Vein.Physics (the `@Collisioned` capability), Vein.Math — once consumption runs.
6. VeinIDE-in-VeinScript, consuming the stdlib with no special privileges (the architectural test).
