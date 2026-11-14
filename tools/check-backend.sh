#!/usr/bin/env bash
# check-backend.sh — prove the C# backend AGREES WITH THE INTERPRETER.
#
# A backend's only real specification is the runtime that already exists: for the same program and the
# same frame count, generated code must print exactly what `veinc run` prints. So this emits C#, compiles
# it against the SECS adapter, runs both, and diffs. A golden file of expected C# would pin the emitter's
# formatting; this pins its MEANING, which is the thing that can be quietly wrong.
#
#   bash tools/check-backend.sh
set -u

REPO="$(cd "$(dirname "$0")/.." && pwd)"
WIN_REPO="$(cd "$REPO" && pwd -W 2>/dev/null || echo "$REPO")"
WORK="${TMPDIR:-/tmp}/vein-backend-check"
CLI="$REPO/src/Vein.Cli/bin/Debug/net8.0/veinc.dll"

# Programs in the identity subset the backend covers, with the frames to run them for.
CASES=("samples/entities.vein:3" "samples/entities_multi.vein:2" "samples/entities_chance.vein:4" "samples/entities_detach.vein:4" "samples/entities_template.vein:2" "samples/entities_marks.vein:4" "samples/entities_bind.vein:2" "samples/entities_index.vein:2" "samples/entities_filter.vein:2" "samples/entities_ordered.vein:2" "samples/entities_bring_order.vein:2" "samples/entities_bring_rows.vein:2" "samples/bench_folds.vein:2" "samples/builder_defaults.vein:2" "samples/dom_rewire.vein:2" "samples/rows_in_order.vein:1" "samples/events.vein:2" "samples/payload.vein:2" "samples/entities_nested.vein:1" "samples/entities_chars.vein:1" "samples/entities_convert.vein:2" "samples/loops.vein:2" "samples/text_search.vein:1" "samples/text_split_join.vein:1" "samples/math_round.vein:1" "samples/math_trig.vein:1" "samples/motion.vein:4" "samples/entities_destroy.vein:3" "samples/random_draw.vein:3" "samples/ui_widgets.vein:2" "samples/game_collision.vein:2" "samples/stdlib_events.vein:3" "samples/sigil_names.vein:2" "samples/shape_marks.vein:4" "samples/ui_view.vein:2" "samples/builder_variants.vein:2" "samples/transform_hierarchy.vein:3" "samples/clock_ticked.vein:3" "samples/enum_state.vein:4" "samples/attach_replace.vein:2" "samples/text_pad.vein:1" "samples/mute.vein:7" "samples/target_on.vein:6" "samples/shard_settings.vein:5" "samples/target_not.vein:2" "samples/diagnostics.vein:1" "samples/text_interpolation.vein:2" "samples/entities_list_carries.vein:3" "samples/audience_shards.vein:1" "samples/weave_links.vein:3" "samples/weave_formats.vein:2" "samples/audience_marks.vein:3" "samples/audience_not.vein:1" "samples/sf_emit_hear.vein:2" "samples/collections_shapes.vein:2" "samples/collections.vein:2" "samples/collections_values.vein:2" "samples/weave_topology.vein:2" "samples/money.vein:1" "samples/phases_twice.vein:2" "samples/batch_events.vein:1" "samples/payload_folds.vein:1" "samples/carries_list.vein:2" "samples/shape_through_events.vein:2" "samples/json_roundtrip.vein:2" "samples/unchanged_write.vein:3" "samples/shared_pending.vein:2" "samples/sf_shard_vars.vein:3" "samples/fn_writes.vein:4" "samples/mark_reads_now.vein:2" "samples/hear_order/hear_order.vein:1" "samples/hear_groups/hear_groups.vein:1" "samples/project_marks/project_marks.vein:1" "samples/near.vein:6" "samples/registry.vein:4" "samples/three_devs/three_devs.vein:4" "samples/key_marks/key_marks.vein:1" "samples/three_keys/three_keys.vein:3" "samples/sf_entity_writes.vein:2")

echo "building…"
dotnet build "$REPO/VeinScript.sln" -v quiet --nologo >/dev/null 2>&1 || { echo "BUILD FAILED"; exit 1; }

fail=0
for case in "${CASES[@]}"; do
    src="${case%%:*}"
    ticks="${case##*:}"
    name="$(basename "$src" .vein)"
    out="$WORK/$name"

    mkdir -p "$out"
    dotnet "$CLI" emit "$REPO/$src" -o "$out" >/dev/null 2>&1 || { echo "FAIL: $name — emit failed"; fail=1; continue; }

    cat > "$out/gen.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AssemblyName>${name}_gen</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$WIN_REPO/src/Vein.Runtime.SECS/Vein.Runtime.SECS.csproj" />
  </ItemGroup>
</Project>
EOF

    if ! dotnet build "$out/gen.csproj" -v quiet --nologo >"$out/build.log" 2>&1; then
        echo "FAIL: $name — generated C# does not compile (see $out/build.log)"
        fail=1
        continue
    fi

    # A program with keyed marks (D37) reads vein.keys from its project; the compiled one runs from elsewhere, so both
    # are pointed at the sample's own file the way a deployment would be: VEIN_KEYS.
    if [ -f "$(dirname "$REPO/$src")/vein.keys" ]; then export VEIN_KEYS="$(cd "$(dirname "$REPO/$src")" && pwd -W 2>/dev/null || pwd)/vein.keys"; else unset VEIN_KEYS; fi
    dotnet "$CLI" run "$REPO/$src" --ticks "$ticks" </dev/null >"$out/interp.txt" 2>/dev/null
    dotnet "$out/bin/Debug/net8.0/${name}_gen.dll" --ticks "$ticks" >"$out/secs.txt" 2>&1

    if diff -q "$out/interp.txt" "$out/secs.txt" >/dev/null; then
        echo "ok: $name (${ticks} frames) — backend output matches the interpreter"
    else
        echo "FAIL: $name — backend and interpreter disagree:"
        diff "$out/interp.txt" "$out/secs.txt" | head -20
        fail=1
    fi

    # The same program with each phase, and each event's handlers, shared across four workers' trays
    # (VeinWorld.Threads, docs/PERF.md) — from one unit up, so even a small program goes to the workers —
    # and its events in batches (P6): it must print exactly what one thread prints, errors included.
    dotnet "$out/bin/Debug/net8.0/${name}_gen.dll" --ticks "$ticks" --threads 4 --share-from 1 >"$out/secs4.txt" 2>&1
    if ! diff -q "$out/secs.txt" "$out/secs4.txt" >/dev/null; then
        echo "FAIL: $name — four threads and one disagree:"
        diff "$out/secs.txt" "$out/secs4.txt" | head -20
        fail=1
    fi

    # A sample that CHECKS ITSELF (math_trig.vein) prints `FAIL …` for a wrong answer. Both runtimes can
    # agree on a wrong answer, so the diff alone would pass it: any such line fails the check too.
    if grep -q '^FAIL' "$out/interp.txt" "$out/secs.txt"; then
        echo "FAIL: $name — the sample's own checks failed:"
        grep -h '^FAIL' "$out/interp.txt" "$out/secs.txt" | sort -u | head -10
        fail=1
    fi
done

[ "$fail" -eq 0 ] && echo "ALL BACKEND CHECKS PASSED" || echo "BACKEND CHECKS FAILED"
exit "$fail"
