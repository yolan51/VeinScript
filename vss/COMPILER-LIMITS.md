# Compiler / language limits hit by the VSS shard factory

Reported only — never fixed from here. Each has a minimal repro and the compiler's own words.

## L1. A template's own `need` does not travel with its copy (2026-12-02)

A shared template shard that calls a needed bundle's function by its BARE name passes `veinc check` in its own
bundle, and fails in every bundle that copies it — the copy resolves bare names in the copier (D27: "a copy reads as
its new bundle"). Nothing at the template's declaration warns.

```vein
// lib/Lib.vein  —  `veinc check` prints: ok
bundle Lib by vss {
    need "Vein.Math"
    publicator P {
        shared("Copy it.")
        shard T { each tick { let r = sqrt(4.0) } }
    }
}

// app.vein  —  copies it; the copier does not need Vein.Math
bundle App by vss {
    need "vss.Lib"
    shard Mine from *vss.Lib.P.!T
}
```

```
Lib.vein:5:39: error VS0234: Unknown function 'sqrt'. Did you mean 'sort'? It is not built in and no `fn` or `SF`
declares it, so the call answers nothing — which reads as empty text, zero, and false.
```

Workaround used: `*Vein.Math.Roots.sqrt(…)` inside the template (RULES 18a says the same for a shared SF). The
documented behaviour is deliberate (bare names are how hooks work), so the gap is only that the template's own
check is silent: a check could compile each shared template as if copied by a bundle with no `need`s, and warn on
a bare name that only the template's `need` resolves.

**2026-12-02 — closed for a `.vss` (D39), open for a hand-written `from`.** A `.vss` composition needs each
template's bundle and that bundle's own `need`s, so the repro above, as `!T` in a `.vss`, compiles
(`VssTests.A_line_copies_the_one_template_of_its_name_and_the_template_s_own_needs_come_along`; with the carried
needs switched off it fails with exactly this VS0234). A `.vein` that writes `shard Mine from *vss.Lib.P.!T` still
gets the error, and the template's own check is still silent.

**2026-12-11 — closed for a hand-written `from` too.** `TemplateExpand` gives the copier a `need` for the template's
bundle and each of its needs (top level and inside publicators), as `VssFile` does; the copier's own names are still
found first, so hooks work. `VssTests.A_hand_written_from_carries_the_template_s_needs_too`. In the same change a
copied builder finds its own bundle's needed shapes (`A_copy_brings_its_template_s_builder_with_the_shapes_its_bundle_needs`)
and an enum of a needed shape reads (`A_copy_reads_an_enum_its_template_s_shape_declares`). The corpus is unchanged
by it (every file, every diagnostic). Asked for by the owner to make harvested faculties reusable with no word or
`need` declared (VeinAtlas docs/HARVESTER.md).

## L2. `ExecutionModel` sees no field of a shape its bundle does not declare (2026-12-02)

`veinc exec vss/candidates/game/Seek/Seek.vein` lists `writes -#Moving` and nothing else: the `m.Position.x = …`
writes and every `$Motion`/`$Speed` read are missing, because `$Position`, `$Motion` and `$Speed` are registry shapes
and the analysis only counts fields of shapes in its own file (`Sig.ShapesInScope`). So `exec` and the Workbench's
execution view report no conflicts on registry or needed shapes. The Connectome passes those shapes in
(`ExecutionModel.Analyze(bundle, outside)`, D39); `veinc exec` and the Workbench do not yet: that changes what they
report, which is the owner's call.

## L3. A template's QUALIFIED mark is VS0218 in a copier that declares marks (2026-12-07)

1-LANGUAGE §17.6 says a qualified mark at a use site "counts as declared, so a bundle that checks its marks (VS0218)
asks nothing more". That holds in the template's own bundle, not in a copy: a copier that declares any mark of its own
(so its marks are checked) and does not `need` the mark's bundle gets VS0218 for the template's `*A.B.P.#Mark`, located
in the TEMPLATE's file. A copier that declares no marks gets `ok`.

```vein
// Lib/Lib.vein  —  `veinc check` prints: ok
bundle Lib by vss {
    publicator P {
        shared("Copy it.")
        shard T { each tick { target $Name not *Vein.Graphics.Looks.#Hidden as n { } } }
    }
}

// app/app.vein  (app/.veinproj: { "Bundles": [ ".." ] })
bundle App by vss {
    need "vss.Lib"
    mark #Mine
    shard Mine from *vss.Lib.P.!T
}
```

```
Lib.vein:4:31: warning VS0218: Mark #Hidden is not declared in this bundle. known: #Mine
0 error(s), 1 warning(s)
```

Without `mark #Mine` the same app prints `ok`. Found by vss.Watch (`not *Vein.Graphics.Looks.#Hidden`). Workaround used:
the copier adds `need "Vein.Graphics"` (vss/candidates/game/Watch/tests/range_slack.vein, vss/compositions/watched_pasture).
Same family as L1 (a copy resolves in its copier), but here the name is already written in full, which §17.6 says is
enough. It is a warning, and the copy runs correctly (range_slack's #Hidden-free asserts pass either way), but `check`
no longer prints `ok`.

**2026-12-15T1227Z — still open.** Re-run after 75d4273 (L1 closed): the copier still gets the same VS0218 at
`Lib.vein:4:31`; without `mark #Mine` it prints `ok`. Carrying the template's needs did not reach a qualified mark.

## L4. VS0422 says a hear "never runs" when its event's bundle is reached only through a `from` copy (2026-12-09)

A bundle that copies a template (`shard Mine from *vss.Lib.P.!T`) links the template's bundle, so the template's
shared events are said and every `hear` of them runs. But `check` judges the hear by the copier's `need` lines alone,
and warns that it "never runs". The run proves it does.

```vein
// Lib/Lib.vein  —  `veinc check` prints: ok
bundle Lib by vss {
    publicator P {
        shared("Said once a frame.")
        event @Beat { n: int = 0 }
        shared("Copy it.")
        shard T { each tick as t { emit @Beat { n: t.frame } } }
    }
}

// app/app.vein  (app/.veinproj: { "Bundles": [ ".." ] })
bundle App by vss {
    need "Vein.Console"
    shard Mine from *vss.Lib.P.!T
    shard Hear {
        hear @Beat as b { if b.n == 3 { do print("heard beat 3") } }
        each tick as t { if t.frame == 5 { do quit(0) } }
    }
}
```

```
app.vein:5:9: warning VS0422: `@Beat` is declared in vss.Lib, which this bundle does not `need`, so this `hear` never
runs: it listens for a `@Beat` nobody sends. Add `need "vss.Lib"`.
0 error(s), 1 warning(s)
```

`veinc run app/app.vein --ticks 8` then prints `heard beat 3`. Found by vss/compositions/level_page (`hear @Assembled`
with only `shard Map from *vss.Page.Document.!Page`). Workaround used, as every composition already does: the copier
also writes `need "vss.Page"`, which silences it. The warning's advice is right (the `need` is harmless and says
where the event comes from); only its claim is wrong. Same family as L1 and L3 (a copy and its copier see different
things): here the linker counts the `from` and the check does not.

**2026-12-15T1227Z — closed (re-verified by the factory).** With the change that closed L1 (75d4273: a hand-written
`from` carries its template's needs), the repro above now checks `ok` and still prints `heard beat 3`. The extra
`need "vss.Page"` lines in compositions are harmless and were left as they are.

## L5. VS0227 says an extra `@Request` field "is dropped"; the interpreter delivers it (2026-12-09T0633Z)

A test that plays a form post emits `@Request` with the form's field. `check` warns the value is dropped, but the hear
reads it: a request's fields are open (1-LANGUAGE mistake #32: form fields and `path` share one namespace), and the
interpreter keeps the field. An undeclared field of a program's OWN event is dropped as said (its read is VS0391).

```vein
bundle Drop by you {
    need "Vein.Web"
    need "Vein.Console"
    shard S {
        each tick as t {
            if t.frame == 1 { emit @Request { path: "/x", who: "Ann" } }
            if t.frame == 3 { do quit(0) }
        }
        hear @Request as r { if r.path == "/x" { do print("request who=[\(r.who)]") } }
    }
}
```

```
drop.vein:8:45: warning VS0227: @Request has no field 'who', so this value is dropped. It takes: path, method, body, headers.
0 error(s), 1 warning(s)
request who=[Ann]
```

Found writing vss/compositions/linked_site (a POST to /greet with `who`, as samples/web_site reads `r.who`). Either the
warning is wrong for `@Request` (whose reads of undeclared fields `check` already accepts), or the delivery is.
Workaround used: the composition posts `body: "who=Ann"` and reads `r.body`, so `check` prints `ok`.

## L6. A shape's own mark is not in the C# backend's output unless the program names it (2026-12-09T0844Z)

`stdlib/Audio.vein` declares `shape $Track { source, volume, looping, at, #Audible }`: attaching `$Track` marks the
identity `#Audible`. A program that attaches `$Track` and never writes `#Audible` itself checks `ok` and runs
interpreted; the C# the backend emits for it does not build.

```vein
bundle TrackOnly by repro {
    need "Vein.Audio"
    need "Vein.Console"
    shard Play {
        run once {
            let m = spawn()
            attach $Track to m { source: "music.wav", looping: true }
        }
        each tick as t {
            if t.frame == 2 {
                var heard = 0
                target $Track as a { heard += 1 }
                do print("ok   tracks: \(heard)")
                do quit(0)
            }
        }
    }
}
```

`veinc emit` then `dotnet build`: `TrackOnly.g.cs(149,33): error CS0246: The type or namespace name 'Marks' could not
be found`. In a program with marks of its own (SyrupSurvivorsV2, in Godot): `error CS0426: The type name 'Audible'
does not exist in the type 'Marks'`, and VeinGodot falls back to the interpreter with one line in its start message
(`(interpreter) (not compiled: …)`), so a whole game silently loses compiled mode.

With `target $Track #Audible as a` in the same program (the mark named once anywhere), it builds and prints the same
line compiled as interpreted. Workaround used in the game (`game/shards/Sound.vein`): `mark m #Music #Audible` right
after the attach, which changes nothing at run time.

## L7. A `spawn` makes every cached query stale: a loop that spawns and then queries scans the world each time (2026-12-09T0844Z)

Not a wrong result: a cost, in the compiled runtime (`src/Vein.Runtime.SECS/VeinWorld.cs`). `World.Query<…>()` keeps
its ids per `_structuralVersion`; `Spawn()` raises that version at once (line 86), although the new identity carries
nothing yet and no query can match it before its attaches land at the commit. The next use of EVERY query, in the
same tick, is then a scan of all live identities (`Cached<T>`: `foreach (int id in _alive)`).

Measured in SyrupSurvivorsV2 (`bash tools/stress.sh 0` there, Release, 300 frames, 403 monsters, 1568 identities,
about 34 attacks spawned a frame), with `VEIN_PROFILE=1`:

```vein
target $Position $Windup $Monster #Rooted as m {          // 403 monsters
    …
    target $Position #Hero as h { … aim … }               // a query: scanned again after each spawn below
    target $Kind as k { if k.Kind.key == m.Monster.kind {  // a query: the same
        do bullet(m, …)                                    // an SF that does `let b = spawn()`
    } }
}
```

`syrup.Survivors.Attacks tick`: 8.38 ms a call. With the hero and the kind read before the loop (nothing queried
after a spawn): 1.42 ms. Every other shard of the frame also rebuilds each of its queries once after the first
spawn or commit of the frame, which is the floor a game with many identities pays per query per frame
(`Walls settled`, five solids against every `$Position`: 1.6 ms).

If `Spawn()` did not raise the version (the attaches that make the identity visible to a query already do, at
their commit), the loop above would cost what the rewritten one does. Not changed from here; the game reads before
its loops (`game/shards/Attacks.vein`).

**2026-12-15T1227Z — closed (re-verified by the factory, by reading the code).** f8d6475 (VeinQuery) changed
`VeinWorld.Spawn()` to add the id to `_alive` and stamp nothing ("carries nothing yet, so no query can change"), and a
compiled `target` now keeps its population, updated per changed identity (docs/PERF.md "Targets that update"). Not
re-measured here: SyrupSurvivorsV2 is outside this checkout.

## L8. An event field named like a C# keyword does not build compiled (2026-12-09T0844Z)

`veinc check` says `ok` and the interpreter runs it. The C# backend escapes the field as `@lock` where it is a
member, but also builds a local from it by prefixing: `out var __@lock`, which is not a name.

```vein
// kw.vein  —  `veinc check` prints: ok;  `veinc run` prints: ok   shut
bundle Kw by you {
    need "Vein.Console"
    event @Door { lock: string }
    shard S {
        run once { emit @Door { lock: "shut" } }
        hear @Door as d {
            do print("ok   " + d.lock)
            do quit(0)
        }
    }
}
```

`veinc emit kw.vein` then `dotnet build`:

```
Kw.g.cs(200,60): error CS1003: Syntax error, ',' expected
    e.@lock = fields.TryGetValue("lock", out var __@lock) ? __S(__@lock) : "";
```

Met in SyrupSurvivorsV2's menus (`@SkillRow { lock: string }`, the picture of a padlock): in Godot the program fell
back to the interpreter with one line in the log and no error on screen. Worked around by naming the field
`padlock`. Not fixed here. Either the local could be `__lock` (the keyword without its `@`), or `check` could refuse
a field name the backend cannot carry. The same is likely for every C# keyword VeinScript does not reserve itself
(`lock`, `class`, `event`, `object`, `string`, `int`, `base` are worth a test each).

## L9. A copied template that reads a shape no linked bundle declares does not build compiled (2026-12-09T0844Z)

`veinc check` says `ok` and the interpreter runs the loop over nothing. The C# backend writes the shape's type
name without a declaration, so the build fails. Here the template's own bundle does not declare `$Stock` either:
nothing anywhere says the program is incomplete.

```vein
// b/Other/Other.vein — declares the shape; the app does not link it
bundle Other by you {
    publicator P {
        shared("A stock.")
        shape $Stock { have: float = 0.0 }
    }
}
// b/Lib/Lib.vein
bundle Lib by you {
    publicator P {
        shared("Copy it: prints what a stock holds, if any.")
        shard T {
            each tick {
                var n = 0
                target $Stock as s { n += 1 }
                do *Vein.Console.Io.print("ok   stocks " + n)
                do *Vein.Console.Io.quit(0)
            }
        }
    }
}
// app.vein (.veinproj Bundles: [ "b" ]) — `veinc check`: ok;  `veinc run`: ok   stocks 0
bundle App by you {
    need "Vein.Console"
    need "you.Lib"
    shard Mine from *you.Lib.P.!T
}
```

`veinc emit app.vein` then `dotnet build`:

```
App.g.cs(52,50): error CS0246: The type or namespace name 'Stock' could not be found
```

Met in `vss/compositions/fanned_bolts`: `vss.AutoCast` reads its caster's `$Reserve` (an ability with a cost), and a
composition with free abilities has no reason to link `vss.Reserve`. Interpreted it passed; compiled it did not
build. Worked around by `need "vss.Reserve"` in the composition, with a line saying why. Not fixed here. Either
`check` could refuse a `target` of a shape no linked bundle declares (as VS0414 does for a shape no bundle at all
declares, in a program's own code), or the backend could emit an empty query for it, as the interpreter behaves.

## L10. VS0413 fires on a BUILT-IN call whose name is another shard's var (2026-12-15T1827Z)

A call to a built-in function (`lines(text)`) is reported as reading another shard's var of the same name. The run is
right (the built-in is called), but `check` prints a warning instead of `ok`, so `vss/check-all.sh` fails the program.
It bites templates: vss.Typist has a setting called `lines`, so every bundle that copies Typist gets VS0413 at each
`lines(…)` it writes. Found writing vss/compositions/typed_ledger (Typist + Commands); worked around with
`split(line, ";")`. Not specific to copies: two plain shards do it.

```vein
bundle Zz by you {
    shard A { var lines: string = "" }
    shard B { run once { emit *Vein.Console.Io.@Print { text: "count \(len(lines("a\nb")))" } } }
}
```
```
l10.vein:3:1: warning VS0413: 'lines' is a var of shard A, not of B: a shard's vars are its own, so here it reads nothing. …
0 error(s), 1 warning(s)
```
`veinc run` then prints `count 2`: the built-in ran. The check probably looks the name up among other shards' vars
before asking whether it is a call. (Also: the warning's column is 1, not the call's.)

## L11. `chr(n)` keeps only the low 16 bits of a code point past U+FFFF, silently (2026-12-16T0627Z)

`chr(128578)` (U+1F642, an emoji) answers one character, U+F642 — the code point cut to 16 bits — with no
diagnostic, on the interpreter (`Interp.cs`: `((char)AsLong(args[0])).ToString()`). RULES 28a says `chr(n)` converts
"from a codepoint", and `chr(code(c) + 1)` is the next letter, so a program decoding text (UTF-8 bytes, `&#…;`
entities, JSON `\u` pairs) gets a wrong character for anything outside the Basic Multilingual Plane.

```vein
bundle Cp by you {
    shard S { run once { do *Vein.Console.Io.print("\(len(chr(128578))) \(code(chr(128578)))") } }
}
```
```
ok                      (check)
1 63042                 (run: one character, U+F642; expected the emoji, two UTF-16 units)
```
Found writing vss.Forms (decoding a posted body's `%F0%9F%99%82`). Workaround in
vss/candidates/web/Forms/Forms.vein `character(cp)`: past U+FFFF, `chr(55296 + v / 1024) + chr(56320 + v % 1024)`
with `v = cp - 65536` (the UTF-16 surrogate pair), which `tests/tunes.vein` checks. Not tried compiled.

## L12. A project's "Bundles" folder makes every TEST program under it a bundle on the search path (2026-12-16T1827Z)

A `.veinproj` that lists a folder of bundles (`"Bundles": [ "../../candidates/web" ]`) searches every `.vein` below it,
the `tests/` programs included. Two candidates whose tests happen to share a bundle name (`bundle Tunes by vsstest`
in `web/Forms/tests/tunes.vein` and in `console/Table/tests/tunes.vein`) then stop every program whose project lists
both folders, with VS0310 on every bundle it links — although nothing needs either test.

```
a/Lib/Lib.vein             bundle Lib by x { publicator P { shared("Copy it.")  shard T { } } }
a/Lib/tests/t.vein         bundle T by xtest { need "x.Lib"  shard S { } }
b/Other/Other.vein         bundle Other by x { }
b/Other/tests/t.vein       bundle T by xtest { shard S { } }
app/.veinproj              { "Bundles": [ "../a", "../b" ] }
app/app.vein               bundle App by y { need "x.Lib"  shard M from *x.Lib.P.!T }
```
```
app.vein:1:1: error VS0310: bundle 'xtest.T' is declared in two places on the search path — '…/a/Lib/tests/t.vein'
and '…/b/Other/tests/t.vein'. A `*` reference carries no version and cannot choose between them.
```
Found writing vss/compositions/kept_guestbook, the first composition that links web AND console candidates (Page,
Forms, Listing from web/; Table, Records from console/): VS0310 for `vsstest.Tunes` (Forms' tests against Table's,
then against Records'). Listing a single bundle's folder (`"../../console/Table"`) does not help: its `tests/` is
still searched. Workaround: the factory renamed the two later test bundles (`TableTunes`, `RecordsTunes`) — test
programs only, no candidate changed. Owner question: should a folder search skip a bundle folder's `tests/` (or any
file that is the principal of nothing and needed by nobody), or is a unique test-bundle name the rule?

## L13. A RAISED diagnostic's `line` is the unit's head, not the statement (2026-12-19T0027Z)

stdlib/Diagnostics.vein says `@DiagnosticRaised` carries "the file and the line of the statement that failed — inside
a called fn or SF too". For a FAULT that holds (`xs[5] = 9` reports its own line). For a diagnostic a shard RAISES —
`Report.info/warn/error`, or an emit of `@DiagnosticRaised` with no line — the runtime fills in the line of the
unit's head instead, the same number for every raise in the block:

```vein
bundle Line by you {
    SF two() {
        do *Vein.Diagnostics.Report.warn("in an SF")
    }
    shard A {
        run once {
            let a = 1
            do *Vein.Diagnostics.Report.warn("third line of the block")
            do two()
            emit *Vein.Diagnostics.Report.@DiagnosticRaised { severity: 1, message: "emitted directly" }
        }
        hear *Vein.Diagnostics.Report.@DiagnosticRaised as d { emit *Vein.Console.Io.@Print { text: "\(d.line) \(d.phase) \(d.message)" } }
    }
}
```

```
6 once third line of the block
6 once in an SF
6 once emitted directly
```

Line 6 is `run once {`; the three raises are on lines 8, 3 and 10. A guard with several `warn`s in one handler
therefore cannot be told apart by `{line}`. Found writing vss.Faults (its `{line}` placeholder); its test does not pin
the number for a raise. Owner question: give a raise its statement's line (as a fault has), or say in the stdlib
comment that a raise carries the unit's line.

## L14. A loom cannot leave out a mark, so a state kept as a mark cannot be saved by one loom (2026-12-20T0027Z)

RULES-OF-THUMB 5 and 10 say: a state is a MARK, and a file is saved with `toText<Format>(Loom)`. The two do not meet.
A loom names the marks its records GET (`loom<Json> T { $Todo  mark #Todo }`); `toText<Json>(T)` writes every identity
carrying those shapes and marks. A task that is done (`#Complete`, vss.Progress) still carries `$Todo #Todo`, so it is
written too, and its state is lost: woven back, it is open again. There is no way to say "the ones WITHOUT #Complete":

```vein
bundle LoomNot by you {
    need "Vein.Console"
    shape $Todo { title: string }
    mark #Todo
    mark #Complete
    loom<Json> OpenTask { $Todo   mark #Todo not #Complete }
    shard S { run once { do print(toText<Json>(OpenTask)) } }
}
```

```
loomnot.vein:6:50: error VS0100: Expected member name, found MarkRef 'Complete'.
```

So apps/tasks/tasks.vein and samples/desktop/todo.vein keep "done" as a `done: bool` field — the very thing RULES-OF-THUMB
5 tells a program not to do — because a field is the one thing a loom round-trips. The workaround in
vss/compositions/saved_tasks: a second mark kept the OPPOSITE of the state (`#Open`, unmarked on done, marked on undo,
in one `hear @Acted`), and one loom per state, one file each (`OpenTask { … mark #Todo #Open }`, `DoneTask { … mark
#Todo #Complete }`). It works, at the cost of a hand-kept mirror mark that nothing checks. Owner question: let a loom
take a target's list (`mark #Todo not #Complete` — `not` excluding on `toText`, nothing on `weave`), or let a loom carry
a state mark as a yes/no value (written as a field, given as a mark on `weave`).

## Notes (not limits)

- `veinc run --ticks N` ends with exit 0 when the ticks run out, whatever the program printed. A VeinScript test must
  therefore `do quit(…)` itself at a frame below N; `vss/check-all.sh` also requires at least one `ok` line and no
  `FAIL` line.
- (2026-12-03) `veinc run --ticks N` runs its N frames and then still waits for stdin to close before it exits: a root
  run "ends when its input ends" (3-DECISIONS §4). With stdin an open pipe that never closes, a test that does not
  quit hangs forever; under `</dev/null` it exits 0 at once. Repro: a bundle with only `each tick { }`, then
  `(sleep 8) | veinc run noquit.vein --ticks 3` takes 8 s, `veinc run noquit.vein --ticks 3 </dev/null` 0.7 s.
  `vss/check-all.sh` now runs every program with `</dev/null`, and every test still quits itself.
- (2026-12-03T1236Z) A program cannot hear `@Print` (VS0362: "carried out by the runtime itself (it is a transport
  event), so this `hear` would never run"), so a VeinScript test cannot assert what a shard printed. This is by design
  (the console is the runtime's), not a limit. Workaround in vss/candidates/game/Chronicle/tests/words.vein: a
  tripwire — the printed text is made to begin with `FAIL`, so if printing were on, `vss/check-all.sh` (which fails any
  run printing a line that begins FAIL) would fail the run.
- (2026-12-05T1836Z) Two docs disagree on reading a field back after writing it in the same handler, and the
  interpreter follows RULES 13 ("one identity's pending writes are shared by all its bindings in a unit"), not
  3-DECISIONS §4 open item 1 ("a field written in a handler is not read back in the same handler"). Repro, inside
  `hear @Died` with `shape $Quest { slain: int folds sum = 0 }` at 0: `q.Quest.slain += 1` then
  `emit @X { n: q.Quest.slain + 1 }` says n = 2 — the read sees the pending write. Written as if §4 held, vss.Quest
  first said "2 of 1 slain". Workaround in vss/candidates/game/Quest/Quest.vein: `let now = q.Quest.slain + 1` BEFORE
  the write. Not a compiler bug as far as RULES 13 goes; the §4 item may be out of date (owner decision, not changed).
- (2026-12-10T1236Z) A `Mark` cannot be a setting: `tune` takes a number, a percent, a string or true/false only
  (VS0356), and no built-in makes a Mark from text. This is the documented rule, not a bug, but it is why a
  peer-message script template (one copy per peer, `tune peer = #Ann`) cannot be written: the peer would have to be a
  string, and `@Message.from` / `@Send.to` take a Mark. Repro:
  ```vein
  bundle M by you {
      mark #Ann
      shard S {
          tune("Who.")
          var peer: Mark = #Ann
          each tick as t { if t.frame == 1 { do *Vein.Console.Io.print("peer \(peer)") } }
      }
  }
  ```
  ```
  m.vein:5:26: error VS0356: Setting 'peer' needs a literal starting value — a number, a percent, a string or true/false (`var speed: float = 5.0`). …
  ```
  An owner question (a Mark literal as a setting's value, or a Mark from text), not something the factory changes.
- (2026-12-15T1827Z) A prompt can hide a FAIL from `vss/check-all.sh`. `@PrintInline` ends no line, so the next print
  continues it: with vss.Commands' prompt shown, a test's `FAIL …` came out as `> FAIL …`, which the script's
  `^FAIL` grep does not see (its `^ok` count dropped from 3 to 2 the same way). By design (that is what a prompt is),
  not a limit. Workaround in vss/candidates/console/Commands/tests and vss/compositions/typed_ledger: `do print("")`
  before the checks, so each ok/FAIL starts its own line. A test of any shard that prints inline needs the same.
- (2026-12-18T0027Z) A Mark held in a VALUE cannot be given or taken: `mark` / `unmark` take a `#Name` written in the
  source, never a `Mark` field or var (VS0100 "Expected #Mark"). So a shard cannot be told by data which state a verb
  sets — one generic "this verb gives that mark" template (apps/tasks' done/undo, kanban's lanes) cannot be written;
  each program writes `if p.what carries #Done { mark t #Finished }` itself, or uses a template's own shared mark (what
  vss.Progress does with `#Complete`). Probably by design (marks are names the compiler checks, RULES-OF-THUMB 5), the
  same family as the note above. Repro:
  ```vein
  bundle MarkVals by you {
      mark #Finished
      mark #Thing
      shape $Sets { give: Mark }
      shard A {
          run once {
              let t = spawn()
              attach $Sets to t { give: #Finished }
              mark t #Thing
          }
          each tick { target $Sets #Thing not #Finished as s { mark s s.Sets.give } }
      }
  }
  ```
  ```
  m.vein:15:61: error VS0100: Expected #Mark, found Ident 's'.
  ```
  An owner question (a mark from a `Mark` value at `mark`/`unmark`), not something the factory changes.
