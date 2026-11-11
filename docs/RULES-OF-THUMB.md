# VeinScript rules of thumb

**How to shape a program so it stays readable.** This is not a list of traps (that's [RULES.md](RULES.md):
"this compiles and does the wrong thing"), and not the reusable-bundle patterns (VeinScriptBundle's
`PATTERNS.md`). These are the habits that decide whether a file reads like a description of the program, or like
a maze of `target`s.

Each rule says what to do, why, and how to spot that you need it. The examples come from
`samples/desktop/todo.vein`, before and after its rewrite: the same app at 7 nested `target`s, then at 2.

---

## 1. Data first: give the data its own shapes

If a thing in your program has facts (a task is done, has a priority, belongs to a group), give it a shape that
holds them: `$Task { group: string, text: string, done: bool, priority: int }`. Don't leave those facts scattered
across widgets (a checkbox's `checked`, a dropdown's `picked`) and climb to collect them.

**Spot it:** you read a fact by walking from one identity to another to another.

```
// before: "is this task done?" is a checkbox, under a row, under a list, under a group
target $Parent #Tasks as list { if list.Parent.of == g { target $Parent as row { … target $Toggle on cell as t { … } } } }

// after: the task says it
target $Task as t { if t.Task.done { … } }
```

## 2. More than two `target`s deep means a link is missing

Nesting is how VeinScript asks "which one?". Three or more levels deep, the program is searching for something
it should simply be pointing at. Add the link as a field, `do ownedBy(tab, g)` on every widget that
belongs to a group (rule 3), or make the data identity *be* the widget (a task identity is also its row), so its
parts hang straight under it.

**Spot it:** `if a.Parent.of == b` inside `if b.Parent.of == c`.

## 3. Two links, from the stdlib: `$Parent` and `$Owner`

Most links in a program say one of two things, and `Vein.Core` already has a shape for each:
- **`$Parent { of }`: where it sits.** The tree: a checkbox in a row, a row in a window. Vein.Desktop draws by it.
- **`$Owner { ownerId }`: what it belongs to.** A group's tab sits in the tab row, but it is the group's.
  Set it with `do ownedBy(tab, g)`; read it back as `t.Owner.ownerId`.

Use these before inventing a `$For` or `$BelongsTo`. A widget can carry both, and they say two different, true
things. `do discard(g)` takes what sits under `g` *and* what `g` owns, so removing a group is one line.

Name your own link only when an identity needs a **second** relation (an item owned by a player and also in a
bag: `$InBag { owner }`; one identity carries only one `$Owner`), or when the link carries data of its own.

**Spot it:** a shape whose only field is an `Entity`.

## 4. Look at one identity with `on`, never by scanning

When you already have the identity (an event's `target`, a field holding an `Entity`), look at it with `on`:
`target $Task on box.Parent.of as t { … }` (D22). Scanning every `$Task` for the one whose id matches reads all of
them to find one.

**One identity, one `target`.** When a `target` has found an identity and you need another of ITS shapes, name
that shape in the same head; don't re-find the identity with an inner `target … on`:
```
target $Owner $Field #Box as b { if b.Owner.ownerId == g { b.Field.value = "" } }     // not: target $Field on b as f { … }
```
Two `target`s nest only when they look at TWO identities: a group, and the one column it goes into.

**Spot it:** `target $X on b` where `b` is the binding of the `target` right around it.

## 5. Name roles and states with marks, not with text

A button is "the Add button" because it wears `#Add`, not because its label says "Add". Labels get
translated, ids change between runs, and marks are checked by the compiler. Compare *data* by value; identify
*roles* by mark.

**A state is a mark too.** When something goes from one state to another, `unmark` the old one and `mark` the
new one. That covers a card going from the hand to the board, a unit that has attacked, a task that is done,
or a window that is open:
```
unmark c #InHand  mark c #OnBoard                      // not: s["hand"] = without(s.hand, c)  s["board"] += c
mark u #Attacked                                       // not: u["attacked"] = true
target $Unit #OnBoard not #Attacked as u { … }         // not: target s.board as id { if not cardOf(id).attacked { … } }
```
Each `target` then asks for exactly the identities in that state, and reads as the sentence it means. A
misspelt mark does not compile, while a misspelt `"atacked"` matches nothing, silently. Keep in a shape field
what is a quantity or a value (hp, a cost, a name). Keep in marks what is a state or a role: a yes/no, one of
a few named stages, a membership.

**Spot it:**
- a text or bool field set to literals and tested in an `if` (`t.status = "done"`, `if c.Card.zone == "hand"`,
  `c["attacked"] = true`);
- a list of ids per place, edited with `without(…)` and `+=`;
- a keyword list tested with `has(kw, "Guard")`.

Only an identity carries a mark, so a record from `fromJson` has to become one first: weave it through a loom
(rule 10).

`veinc check` says it too: **VS0401** is a hint (it never fails a check) at the first write of a yes/no your code
sets on its own shape, of a text field that only holds literals it is tested against, or of a yes/no key in a
record.

## 6. Say what you leave out in the query

`target $Group #Shown not #Hidden as g` (D25), rather than `target $Group #Shown as g { if not (g carries #Hidden) { … } }`.
The body is then only about what it does, and `Index` counts only what was kept.

## 7. Handlers change data; `settled` derives what is shown

A handler that adds a task should add the task, and stop there. Counts, progress bars, badges, colours and
"hide done" are recomputed in a `settled` block from the data, every frame. Then no handler can forget to
repaint, and a new way of changing the data needs no new repaint code.

**Spot it:** the same "update the label" lines in several handlers.

## 8. One place builds the screen

Loading, "Add" and "Add group" should all just `bring` data. One `View` shard gives every piece of data that
has no widgets yet its widgets, and marks it: `target $Task not #Shown as t { …widgets…; mark t #Shown }`. The
construction code then exists once, and loading can never build a screen that differs from adding.

The language now does this for you (D26): `ShardView TaskRow on $Task as t { Row(8.0) { … } }` builds each
task's widgets once, owns them, and ends them with the task. A parent view places it with
`socket !TaskRow(g.Group.~tasks)`. See `samples/desktop/views_lego.vein`.

## 9. Write each action once

When several inputs mean the same thing (Enter in a box, a click on Add), each emits one event (`@AddTask`) and
one handler does the work.

## 10. One loom each way: `weave` in, `toText<Format>` out

The loom says what a record is; the format, named on both lines, says how it looks. Write no parsing and no
joining:
```
loom<Json> SavedTask { $Task   mark #Task }
hear *Vein.Files.Io.@FileLoaded as f { weave SavedTask(f.text) }                                   // in
emit *Vein.Files.Io.@WriteFile { path: "tasks.json", text: toText<Json>(SavedTask), tag: #TasksFile }  // out
```
The same two lines work for a format of your own (`loom<MeshList>`, `toText<MeshList>`). Hand-building the text
with `toJson` and `join` restates the format's separators and field order, and a later change to the format
leaves that save writing the old one, without a word.

`weave`, `loom`, `toText` and `Json` are part of the language; `need "Vein.Weaving"` only adds more formats.
Prefer flat files of one record kind each (`groups.json`, `tasks.json`) to one nested document. A loom reads
arrays of records, and flat files stay flat in the code.

**Spot it:** `"[" + join(…) + "]"`, or a separator typed in a save that a `format` already declares.

## 11. Save after a change, not every frame

Emit `@Changed` from each user action, and write in `settled` only when it arrived. A program that writes every
frame can save an empty file before its load has finished.

## 12. A question is an `fn`; a change is an `SF` or a handler

`fn left(group: string) return int { … target $Task … }` answers a question, and may only read. `SF discard(e)`
and handlers change the world. Small `fn`s with names (`total`, `left`, `listFor`) turn a deep block into one
line that says what it asks.

## 13. Reach for the language before writing it

Before writing a helper, check whether VeinScript already does it:
- **Files and text:** `weave Loom(text)` in, `toText<Format>(Loom)` out; `toJson`/`fromJson` for one JSON value.
- **Removing a widget, everything inside it and everything it owns:** `do discard(e)`.
- **Links:** `$Parent` (where it sits), `$Owner` (what it belongs to), both in `Vein.Core`.
- **Several marks at once:** `mark t #Shown #Row`.
- **Windows and widgets:** `Vein.Desktop`.
- **Escaping text:** `toJson` does it.

`veinc symbols` and the Workbench's Outline list what exists.

## 14. The top of the file says the ideas

Begin a program with a short comment naming the three to five ideas that carry it ("data first, one place
builds the screen…"). A reader who has those can read the rest; one who hasn't is reverse-engineering them from
`target`s.

## 15. Who is near is a place, not a scan

`target $Body on near(me, 6.0) as o` (D35) asks a grid; a `target` over every body with a distance check in it
asks every body, every frame, for every one asking — 2,000 bodies cost 602 ms a frame that way and 9 ms with `near`.
Keep your own exact check inside when the game measures on the ground; `near` is 3D.

---

**When a rule here is broken on purpose** (a quick test, a demo of the alternative), say so in a comment. The
next reader will otherwise "fix" it.
