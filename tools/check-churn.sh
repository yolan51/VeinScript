#!/usr/bin/env bash
# check-churn.sh — what a MARK CHANGE costs the targets around it, as a number you can reproduce.
#
# samples/bench_churn.vein: N identities `$Pos #Mob`, two shards walking them every frame, a third flipping `#Hit`
# on K of them a frame. Each (N, K) is emitted, built Release against Vein.Runtime.SECS and timed at two frame
# counts; the difference cancels start-up and spawning, as in tools/check-perf.sh. Best of $REPEATS.
#
# THE CHECK: at 100,000 identities, one change a frame must cost about what no change costs. Before targets kept
# their populations up to date (docs/PERF.md, "Targets that update"), one `#Hit` anywhere made every target scan
# every identity again: +33% a frame at 100,000.
#
#   bash tools/check-churn.sh                 # this checkout
#   BEFORE=/path/to/other/checkout bash tools/check-churn.sh   # the same programs on another checkout's runtime too
#   SIZES="1000 10000" bash tools/check-churn.sh               # fewer sizes
#
set -u

REPO="$(cd "$(dirname "$0")/.." && pwd)"
WORK="${TMPDIR:-/tmp}/vein-churn-check"
CLI="$REPO/src/Vein.Cli/bin/Release/net8.0/veinc.dll"
SIZES="${SIZES:-1000 10000 100000 1000000}"
REPEATS="${REPEATS:-3}"
MAX_RATIO_TENTHS=13   # one change a frame may cost at most 1.3x no change, at 100,000

mkdir -p "$WORK"
echo "building…"
dotnet build "$REPO/src/Vein.Cli/Vein.Cli.csproj" -c Release -v quiet --nologo >/dev/null 2>&1 || { echo "BUILD FAILED"; exit 1; }
# The other checkout emits with its OWN compiler: emitted code and runtime go together.
if [ -n "${BEFORE:-}" ]; then
    dotnet build "$BEFORE/src/Vein.Cli/Vein.Cli.csproj" -c Release -v quiet --nologo >/dev/null 2>&1 || { echo "BUILD FAILED: $BEFORE"; exit 1; }
fi

win() { (cd "$1" && pwd -W 2>/dev/null || pwd); }

# Emit samples/bench_churn.vein for N identities and K changes a frame, and build it against a runtime.
make_prog() {   # name n k runtime-repo
    local name=$1 n=$2 k=$3 rt=$4 out="$WORK/$1"
    mkdir -p "$out"
    sed -e "s/repeat 1000 {/repeat $n {/" -e "s/repeat 10 as i/repeat $k as i/" -e "s/% 1000 + 1/% $n + 1/" \
        "$REPO/samples/bench_churn.vein" > "$out/bench.vein"
    dotnet "$rt/src/Vein.Cli/bin/Release/net8.0/veinc.dll" emit "$out/bench.vein" -o "$out" >/dev/null 2>&1 || { echo "FAIL: emit $name"; exit 1; }
    cat > "$out/gen.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><Nullable>disable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings><AssemblyName>$name</AssemblyName><Optimize>true</Optimize>
  </PropertyGroup>
  <ItemGroup><ProjectReference Include="$(win "$rt")/src/Vein.Runtime.SECS/Vein.Runtime.SECS.csproj" /></ItemGroup>
</Project>
EOF
    dotnet build "$out/gen.csproj" -c Release -v quiet --nologo >"$out/build.log" 2>&1 || { echo "FAIL: build $name (see $out/build.log)"; exit 1; }
}

best_ms() {
    local best=""
    for _ in $(seq "$REPEATS"); do
        local start end ms
        start=$(date +%s%N)
        "$@" >/dev/null 2>&1 </dev/null    # stdin closed, or the program waits for it
        end=$(date +%s%N)
        ms=$(( (end - start) / 1000000 ))
        if [ -z "$best" ] || [ "$ms" -lt "$best" ]; then best=$ms; fi
    done
    echo "$best"
}

# Microseconds a frame: (t_long - t_short) / (long - short).
per_frame() {   # dll n
    local f=$(( 30000000 / ($2 * 10) )); [ "$f" -lt 5 ] && f=5; [ "$f" -gt 1000 ] && f=1000
    local a b
    a=$(best_ms dotnet "$1" --ticks "$f")
    b=$(best_ms dotnet "$1" --ticks $(( f * 3 )))
    echo $(( (b - a) * 1000 / (f * 2) ))
}

declare -A RESULT
printf '%-10s %-8s %12s' "identities" "changes" "now µs/frame"; [ -n "${BEFORE:-}" ] && printf ' %15s' "before µs/frame"; echo
for n in $SIZES; do
    for k in 0 1 $(( n / 100 )) $(( n / 10 )); do
        line=$(printf '%-10s %-8s' "$n" "$k")
        for side in now ${BEFORE:+before}; do
            rt="$REPO"; [ "$side" = before ] && rt="$BEFORE"
            name="churn_${side}_${n}_${k}"
            make_prog "$name" "$n" "$k" "$rt"
            us=$(per_frame "$WORK/$name/bin/Release/net8.0/$name.dll" "$n")
            RESULT["$side,$n,$k"]=$us
            line+=$(printf ' %12s' "$us")
        done
        echo "$line"
    done
done

if [ -n "${RESULT[now,100000,0]:-}" ] && [ -n "${RESULT[now,100000,1]:-}" ]; then
    still=${RESULT[now,100000,0]} one=${RESULT[now,100000,1]}
    [ "$still" -le 0 ] && { echo "FAIL: no-change frame measured <= 0"; exit 1; }
    ratio=$(( one * 10 / still ))
    echo "100,000 identities: one change a frame costs $((ratio / 10)).$((ratio % 10))x no change"
    if [ "$ratio" -gt "$MAX_RATIO_TENTHS" ]; then echo "CHURN CHECK FAILED"; exit 1; fi
fi
echo "CHURN CHECK PASSED"
