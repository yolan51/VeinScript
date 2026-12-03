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

## Notes (not limits)

- `veinc run --ticks N` ends with exit 0 when the ticks run out, whatever the program printed. A VeinScript test must
  therefore `do quit(…)` itself at a frame below N; `vss/check-all.sh` also requires at least one `ok` line and no
  `FAIL` line.
