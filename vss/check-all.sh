#!/usr/bin/env bash
# vss/check-all.sh — validate every candidate bundle, its tests and every composition, .vein or .vss (VSS, D39).
#
#   bash vss/check-all.sh            (from the repo root, after `dotnet build VeinScript.sln`)
#   bash vss/check-all.sh --warm     (keep what earlier runs left: git-ignored outputs such as out/kept_shop.txt)
#   bash vss/check-all.sh --both     (fresh, then warm: a program must pass with and without its own saved files)
#
# FRESH is the default (run 2026-12-10T1836Z). A program that reads a file it saved itself could pass only because
# an earlier run left that file: vss/compositions/kept_shop did, on every warm tree, and failed on every fresh clone
# (report 2026-12-10T1246Z). So before checking, every git-ignored file under vss/ is MOVED (never deleted) into a new
# folder under ${TMPDIR:-/tmp}, whose path is printed; nothing is moved back, since the run writes its own.
#
# A bundle, test or composition passes `check` only when it prints exactly `ok` (nothing printed is a crash).
# A test or composition then runs: it must exit 0 and print no FAIL line. Each test quits by itself at a frame
# below its --ticks (the `--ticks N` comment line on its second line says how many); a program that runs out of
# ticks without quitting exits 0, so the TICKS line is part of the test.
set -u
cd "$(dirname "$0")/.."
V="dotnet run --no-build --project src/Vein.Cli --"
fail=0
mode="${1:-fresh}"
case "$mode" in fresh|--fresh) mode=fresh ;; --warm) mode=warm ;; --both) mode=both ;;
    *) echo "usage: bash vss/check-all.sh [--fresh|--warm|--both]"; exit 2 ;; esac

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

# Moves every git-ignored file under vss/ into a new folder, keeping its path; prints how many and where.
aside() {
    local left; left=$(git ls-files --others --ignored --exclude-standard -- vss)
    if [ -z "$left" ]; then echo "fresh: no git-ignored file under vss/"; return; fi
    local keep; keep=$(mktemp -d "${TMPDIR:-/tmp}/vss-aside.XXXXXX")
    echo "$left" | while IFS= read -r f; do mkdir -p "$keep/$(dirname "$f")"; mv "$f" "$keep/$f"; done
    echo "fresh: moved $(echo "$left" | wc -l) git-ignored file(s) under vss/ to $keep"
}

pass() {
    for b in vss/candidates/*/*/*.vein; do check "$b"; done
    for t in vss/candidates/*/*/tests/*.vein vss/compositions/*/*.vein vss/compositions/*/*.vss; do check "$t"; runs "$t"; done
}

case "$mode" in
    fresh) aside; pass ;;
    warm) echo "warm: earlier runs' files kept"; pass ;;
    both) aside; pass; echo "warm: the files the fresh pass wrote"; pass ;;
esac
[ $fail -eq 0 ] && echo "ALL PASS ($mode)" || echo "SOMETHING FAILED ($mode)"
exit $fail
