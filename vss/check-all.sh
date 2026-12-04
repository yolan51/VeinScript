#!/usr/bin/env bash
# vss/check-all.sh — validate every candidate bundle, its tests and every composition, .vein or .vss (VSS, D39).
#
#   bash vss/check-all.sh            (from the repo root, after `dotnet build VeinScript.sln`)
#
# A bundle, test or composition passes `check` only when it prints exactly `ok` (nothing printed is a crash).
# A test or composition then runs: it must exit 0 and print no FAIL line. Each test quits by itself at a frame
# below its --ticks (the `--ticks N` comment line on its second line says how many); a program that runs out of
# ticks without quitting exits 0, so the TICKS line is part of the test.
set -u
cd "$(dirname "$0")/.."
V="dotnet run --no-build --project src/Vein.Cli --"
fail=0

check() {
    local out; out=$($V check "$1" 2>&1)
    if [ "$out" = "ok" ]; then echo "check ok   $1"; else echo "check FAIL $1"; echo "$out" | sed 's/^/    /'; fail=1; fi
}

runs() {
    local ticks; ticks=$(grep -m1 -oE -- '--ticks [0-9]+' "$1" | awk '{print $2}')
    local out rc; out=$($V run "$1" --ticks "${ticks:-30}" </dev/null 2>&1); rc=$?
    if [ $rc -eq 0 ] && ! echo "$out" | grep -q '^FAIL' && echo "$out" | grep -q '^ok'; then
        echo "run   ok   $1 ($(echo "$out" | grep -c '^ok') ok lines)"
    else
        echo "run   FAIL $1 (exit $rc)"; echo "$out" | sed 's/^/    /'; fail=1
    fi
}

for b in vss/candidates/*/*/*.vein; do check "$b"; done
for t in vss/candidates/*/*/tests/*.vein vss/compositions/*/*.vein vss/compositions/*/*.vss; do check "$t"; runs "$t"; done
[ $fail -eq 0 ] && echo "ALL PASS" || echo "SOMETHING FAILED"
exit $fail
