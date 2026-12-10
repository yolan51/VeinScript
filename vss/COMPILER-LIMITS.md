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
