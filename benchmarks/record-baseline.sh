#!/usr/bin/env bash
# Record a versioned performance baseline from N runs of SimdImaging.Benchmarks.
#
# The protocol is the one in benchmarks/baselines/README.md: the same source tree is measured N times
# (default 5) with the same repeats count, each run carrying its own calibration probes. The stored value
# is the mean of the raw readings, the stored calibration is the mean of the probes, and each scenario's
# threshold comes from how far its calibration-normalised readings spread:
#
#   normalised_i = value_i / max(memory_i / mean_memory, alu_i / mean_alu)
#   S            = max |normalised_i - mean(normalised)| / mean(normalised) * 100
#   threshold    = max(20, ceil(3 * S))    when S <= 20
#                  null                    when S > 20
#
# A scenario whose spread exceeds 20% is recorded but not enforced: a threshold below the noise floor is a
# random red light, not a gate.
#
# Recording is deliberate, not a side effect of a normal run. Refuses a dirty src/ tree (the fingerprint
# would carry -dirty and never match the commit that produced the code) and an existing output file unless
# --allow-dirty / --force is given.
#
#   bash benchmarks/record-baseline.sh --out benchmarks/baselines/<machine>-<milestone>.json
#   bash benchmarks/record-baseline.sh --out obj/test-baseline.json --runs 1 --allow-dirty
set -uo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root" || exit 1

if ! command -v dotnet >/dev/null 2>&1; then
    if [ -x "/c/Program Files/dotnet/dotnet.exe" ]; then
        PATH="/c/Program Files/dotnet:$PATH"
    else
        echo "record-baseline: dotnet not found on PATH" >&2
        exit 2
    fi
fi
if ! command -v python >/dev/null 2>&1; then
    echo "record-baseline: python not found on PATH" >&2
    exit 2
fi

runs=5
repeats=3
out=""
slow=0
allow_dirty=0
force=0
no_build=0

usage() {
    sed -n '2,/^set -uo/p' "$0" | sed '$d' | sed 's/^# \{0,1\}//'
}

while [ $# -gt 0 ]; do
    case "$1" in
        --out)        out="${2:-}"; shift 2 ;;
        --runs)       runs="${2:-}"; shift 2 ;;
        --repeats)    repeats="${2:-}"; shift 2 ;;
        --slow)       slow=1; shift ;;
        --allow-dirty) allow_dirty=1; shift ;;
        --force)      force=1; shift ;;
        --no-build)   no_build=1; shift ;;
        -h|--help)    usage; exit 0 ;;
        *) echo "record-baseline: unknown argument: $1" >&2; usage >&2; exit 2 ;;
    esac
done

if [ -z "$out" ]; then
    echo "record-baseline: --out PATH is required (e.g. benchmarks/baselines/windows-10.0.19045-x64-16-m20.json)" >&2
    exit 2
fi
case "$runs" in ''|*[!0-9]*) echo "record-baseline: --runs must be a positive integer" >&2; exit 2 ;; esac
case "$repeats" in ''|*[!0-9]*) echo "record-baseline: --repeats must be a positive integer" >&2; exit 2 ;; esac
if [ "$runs" -lt 1 ] || [ "$repeats" -lt 1 ]; then
    echo "record-baseline: --runs and --repeats must be positive" >&2
    exit 2
fi
if [ -e "$out" ] && [ "$force" != "1" ]; then
    echo "record-baseline: $out already exists; pass --force to overwrite it" >&2
    exit 2
fi

if git rev-parse --git-dir >/dev/null 2>&1; then
    source_sha="$(git rev-parse HEAD:src 2>/dev/null || echo unknown)"
    if [ -n "$(git status --porcelain -- src 2>/dev/null)" ]; then
        if [ "$allow_dirty" != "1" ]; then
            echo "record-baseline: src/ has uncommitted changes; commit first or pass --allow-dirty" >&2
            exit 2
        fi
        source_sha="$source_sha-dirty"
    fi
    git_sha="$(git rev-parse --short HEAD 2>/dev/null || echo unknown)"
else
    source_sha=unknown
    git_sha=unknown
fi
export SIMDIMAGING_SRC_SHA="$source_sha"
export SIMDIMAGING_GIT_SHA="$git_sha"

tmp_dir="obj/baseline-record-$$"
mkdir -p "$tmp_dir" || exit 1
trap 'rm -rf "$tmp_dir"' EXIT

if [ "$no_build" != "1" ]; then
    echo "building SimdImaging.Benchmarks (Release)"
    build_log="$tmp_dir/build.log"
    if ! dotnet build benchmarks/SimdImaging.Benchmarks/SimdImaging.Benchmarks.csproj -c Release --nologo -v minimal \
        >"$build_log" 2>&1; then
        tail -20 "$build_log" >&2
        echo "record-baseline: build failed" >&2
        exit 1
    fi
fi

echo "observed: source=$source_sha repeats=$repeats runs=$runs slow=$slow"
for i in $(seq 1 "$runs"); do
    echo "run $i/$runs"
    args=("$repeats")
    [ "$slow" = "1" ] && args+=(slow)
    args+=(--json "$tmp_dir/run-$i.json")
    if ! dotnet run -c Release --project benchmarks/SimdImaging.Benchmarks --no-build -- "${args[@]}" \
        >"$tmp_dir/run-$i.log" 2>&1; then
        tail -20 "$tmp_dir/run-$i.log" >&2
        echo "record-baseline: run $i failed" >&2
        exit 1
    fi
    if [ ! -f "$tmp_dir/run-$i.json" ]; then
        echo "record-baseline: run $i produced no JSON" >&2
        exit 1
    fi
done

mkdir -p "$(dirname "$out")"
python - "$tmp_dir" "$out" "$runs" "$repeats" "$slow" <<'PY'
import datetime
import glob
import json
import math
import os
import sys

tmp_dir, out_path, runs, repeats, slow = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4]), sys.argv[5] == "1"

run_paths = [os.path.join(tmp_dir, f"run-{i}.json") for i in range(1, runs + 1)]
runs_data = []
for path in run_paths:
    with open(path, encoding="utf-8-sig") as handle:
        runs_data.append(json.load(handle))

first = runs_data[0]
for index, doc in enumerate(runs_data[1:], start=2):
    for field in ("machine", "protocol", "sourceSha", "repeats"):
        if doc.get(field) != first.get(field):
            print(f"record-baseline: run {index} {field} differs from run 1 "
                  f"({doc.get(field)!r} vs {first.get(field)!r})", file=sys.stderr)
            sys.exit(1)

scenario_names = [entry["scenario"] for entry in first["entries"]]
for index, doc in enumerate(runs_data[1:], start=2):
    names = [entry["scenario"] for entry in doc["entries"]]
    if names != scenario_names:
        print(f"record-baseline: run {index} scenario list differs from run 1", file=sys.stderr)
        sys.exit(1)

mean_memory = sum(float(doc["calibration"]["memory"]) for doc in runs_data) / runs
mean_alu = sum(float(doc["calibration"]["alu"]) for doc in runs_data) / runs
if mean_memory <= 0 or mean_alu <= 0:
    print("record-baseline: calibration probes must be positive", file=sys.stderr)
    sys.exit(1)

entries = []
enforced = 0
worst = None
for position, name in enumerate(scenario_names):
    values = [float(doc["entries"][position]["value"]) for doc in runs_data]
    mps = [float(doc["entries"][position]["megapixelsPerSecond"]) for doc in runs_data]
    allocated = [int(doc["entries"][position]["allocatedBytes"]) for doc in runs_data]

    mean_value = sum(values) / runs
    normalised = []
    for doc, value in zip(runs_data, values):
        memory_ratio = float(doc["calibration"]["memory"]) / mean_memory
        alu_ratio = float(doc["calibration"]["alu"]) / mean_alu
        degradation = max(memory_ratio, alu_ratio)
        normalised.append(value / degradation)

    norm_mean = sum(normalised) / runs
    spread = max(abs(value - norm_mean) / norm_mean * 100.0 for value in normalised) if norm_mean else 0.0
    if spread > 20.0:
        threshold = None
    else:
        threshold = float(max(20, math.ceil(3.0 * spread)))
        enforced += 1
    if worst is None or spread > worst[1]:
        worst = (name, spread)

    entries.append({
        "scenario": name,
        "size": "as named",
        "metric": "milliseconds",
        "value": round(mean_value, 3),
        "unit": "ms",
        "thresholdPercent": threshold,
        "megapixelsPerSecond": round(sum(mps) / runs, 2),
        "allocatedBytes": int(round(sum(allocated) / runs)),
    })

doc = {
    "machine": first["machine"],
    "date": datetime.date.today().isoformat(),
    "gitSha": first.get("gitSha", "unknown"),
    "sourceSha": first.get("sourceSha", "unknown"),
    "protocol": first["protocol"],
    "repeats": repeats,
    "calibration": {"memory": round(mean_memory, 3), "alu": round(mean_alu, 3)},
    "entries": entries,
}
with open(out_path, "w", encoding="utf-8", newline="\n") as handle:
    json.dump(doc, handle, indent=2, ensure_ascii=False)
    handle.write("\n")

print(f"observed: scenarios={len(entries)} enforced={enforced} "
      f"(null={len(entries) - enforced})")
if worst is not None:
    print(f"observed: worst-spread={worst[1]:.1f}% ({worst[0]})")
print(f"wrote: {out_path}")
PY
status=$?
if [ "$status" != "0" ]; then
    exit "$status"
fi
