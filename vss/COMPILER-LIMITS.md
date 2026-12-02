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

## Notes (not limits)

- `veinc run --ticks N` ends with exit 0 when the ticks run out, whatever the program printed. A VeinScript test must
  therefore `do quit(…)` itself at a frame below N; `vss/check-all.sh` also requires at least one `ok` line and no
  `FAIL` line.
