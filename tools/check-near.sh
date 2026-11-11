#!/usr/bin/env bash
# check-near.sh — what "who is near" costs, compiled: a crowd of N bodies where every body counts its neighbours
# every frame, asked two ways (docs/PERF.md, D35):
#
#   scan   target $Position $Body as o { …distance… }     every body measures every body: N² a frame
#   near   target $Body on near(b, 6.0) as o { … }        the grid both runtimes keep: N·k
#
#   bash tools/check-near.sh                  # 250 1000 2000 bodies
#   bash tools/check-near.sh 500 4000         # chosen sizes
#
# The bodies keep one density whatever N (a square that grows with it), so k — the neighbours each one has — stays
# the same and only N changes. Each program is emitted to C#, built in Release and run for SHORT and LONG frames;
# the difference over the frames between is the cost of a frame, with start-up and JIT warm-up cancelled out, as
# check-scale.sh does. At frame 10 both print a checksum — every body's neighbour count, summed — and the two ways
# must print the same one: the proof that the grid answers the question the scan answers.
set -u

REPO="$(cd "$(dirname "$0")/.." && pwd)"
WIN_REPO="$(cd "$REPO" && pwd -W 2>/dev/null || echo "$REPO")"
WORK="${TMPDIR:-/tmp}/vein-near-check"
CLI="${VEINC_RELEASE:-$WORK/cli/veinc.dll}"
SHORT="${SHORT:-20}"
LONG="${LONG:-120}"
SIZES=("$@")
[ ${#SIZES[@]} -eq 0 ] && SIZES=(250 1000 2000)

mkdir -p "$WORK"
if [ -z "${VEINC_RELEASE:-}" ]; then
    echo "building veinc (Release)…"
    dotnet build "$REPO/src/Vein.Cli" -c Release -o "$WORK/cli" -v quiet -nologo >/dev/null 2>&1 || { echo "BUILD FAILED"; exit 1; }
fi

ms() { echo $(( $(date +%s%N) / 1000000 )); }

# The crowd, asked one way or the other.
program() {   # n way
    local n="$1" way="$2"
    cat <<VEIN
bundle Crowd by scale {
    need "Vein.Transform"
    shape \$Body { dx: float = 0.0, dz: float = 0.0, seen: int = 0 }

    shard Seed { run once {
        let side = *Vein.Math.Roots.sqrt(float($n)) * 4.0
        repeat $n as i {
            let b = spawn()
            attach \$Position to b { x: float((i * 7919) % 1000) / 1000.0 * side, z: float((i * 104729) % 1000) / 1000.0 * side }
            attach \$Body to b { dx: float(i % 7 - 3) * 0.05, dz: float(i % 5 - 2) * 0.05 }
        }
    } }

    shard Walk {
        each tick as t {
            let side = *Vein.Math.Roots.sqrt(float($n)) * 4.0
            target \$Position \$Body as b {
                b.Position.x = b.Position.x + b.Body.dx
                b.Position.z = b.Position.z + b.Body.dz
                if b.Position.x < 0.0 { b.Position.x = b.Position.x + side }
                if b.Position.x > side { b.Position.x = b.Position.x - side }
                if b.Position.z < 0.0 { b.Position.z = b.Position.z + side }
                if b.Position.z > side { b.Position.z = b.Position.z - side }
            }
        }
    }

    shard Look {
        settled {
            target \$Position \$Body as b {
                var n = 0
VEIN
    if [ "$way" = near ]; then
        cat <<'VEIN'
                target $Body on near(b, 6.0) as o { n = n + 1 }
VEIN
    else
        cat <<'VEIN'
                target $Position $Body as o {
                    let dx = o.Position.x - b.Position.x
                    let dy = o.Position.y - b.Position.y
                    let dz = o.Position.z - b.Position.z
                    if dx * dx + dy * dy + dz * dz <= 36.0 { n = n + 1 }
                }
                n = n - 1
VEIN
    fi
    cat <<'VEIN'
                b.Body.seen = n
            }
        }
        each tick as t {
            if t.frame == 10 {
                var sum = 0
                target $Body as b { sum = sum + b.Body.seen }
                emit *Vein.Console.Io.@Print { text: "checksum " + sum }
            }
        }
    }
}
VEIN
}

printf "%8s %6s %10s %10s %s\n" bodies way frame_ms build_s checksum
for n in "${SIZES[@]}"; do
    for way in scan near; do
        dir="$WORK/$n-$way"; out="$dir/gen"
        mkdir -p "$out"
        program "$n" "$way" > "$dir/crowd.vein"
        t0=$(ms)
        dotnet "$CLI" emit "$dir/crowd.vein" -o "$out" >"$dir/emit.log" 2>&1 || { echo "$n $way: emit failed (see $dir/emit.log)"; continue; }
        cat > "$out/gen.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AssemblyName>crowd_gen</AssemblyName>
    <NoWarn>CS0162;CS0168;CS0219;CS0414;CS8981</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$WIN_REPO/src/Vein.Runtime.SECS/Vein.Runtime.SECS.csproj" />
  </ItemGroup>
</Project>
XML
        dotnet build "$out/gen.csproj" -c Release -v quiet -nologo >"$dir/build.log" 2>&1 || { echo "$n $way: build failed (see $dir/build.log)"; continue; }
        build=$(( $(ms) - t0 ))
        dll="$out/bin/Release/net8.0/crowd_gen.dll"
        t0=$(ms); dotnet "$dll" --ticks "$SHORT" >"$dir/short.txt" 2>&1; short=$(( $(ms) - t0 ))
        t0=$(ms); dotnet "$dll" --ticks "$LONG" >/dev/null 2>&1; long=$(( $(ms) - t0 ))
        frame=$(awk -v a="$short" -v b="$long" -v f=$(( LONG - SHORT )) 'BEGIN { printf "%.2f", (b - a) / f }')
        sum=$(grep -oE 'checksum [0-9]+' "$dir/short.txt" | head -1)
        printf "%8s %6s %10s %10s %s\n" "$n" "$way" "$frame" "$(awk -v b="$build" 'BEGIN { printf "%.1f", b / 1000 }')" "$sum"
    done
done
