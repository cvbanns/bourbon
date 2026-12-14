#!/usr/bin/env bash
set -euo pipefail
dataset=$1
scratch=$2
out=$3
records=${RECORDS:-64000000}
lookups=${LOOKUPS:-10000000}
rounds=${ROUNDS:-1}
error_bound=${ERROR_BOUND:-8}
prewarm_cache=${PREWARM_CACHE:-0}
[[ "$records" =~ ^[0-9]+$ && "$lookups" =~ ^[0-9]+$ && "$rounds" =~ ^[0-9]+$ && "$error_bound" =~ ^[0-9]+$ && "$prewarm_cache" =~ ^[01]$ ]]
(( records >= 100000 && lookups >= 1000 && lookups % 1000 == 0 && rounds >= 1 && error_bound >= 1 ))
src=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$scratch" "$out"
scratch=$(realpath "$scratch")
out=$(realpath "$out")
pin=a51084b349e50f18b006aecddf58a163fce25ffd

{
  echo "dataset=$dataset records=$records lookups=$lookups revision=$pin"
  uname -a
  lscpu
  free -m
  df -h "$scratch"
  g++ --version
  cmake --version
} > "$out/environment.txt"
git -c advice.detachedHead=false clone -q https://github.com/edydfang/Bourbon.git "$scratch/reference"
git -C "$scratch/reference" checkout -q "$pin"
# Use the prior lookup validation patch and retain the native POSIX Env.
git -C "$scratch/reference" apply --ignore-whitespace "$src/reference.patch"
cmake -S "$scratch/reference" -B "$scratch/build" -G Ninja -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_CXX_FLAGS="-include cstdint" \
  -DLEVELDB_BUILD_TESTS=ON -DLEVELDB_BUILD_BENCHMARKS=OFF -DLEVEL_SWITCH=ON > "$out/configure.log" 2>&1
cmake --build "$scratch/build" --target read_cold -j 2 > "$out/build.log" 2>&1
g++ -O3 -std=c++17 "$src/generate.cpp" -o "$scratch/generate"
key_size=${KEY_SIZE:-16}
if [[ "$dataset" == sosd_* ]]; then
  python3 "$src/extract_sosd.py" "$dataset" "$records" "$lookups" "$scratch" > "$out/dataset_meta.json"
  key_size=$(python3 -c "import json; print(json.load(open('$out/dataset_meta.json'))['recommended_key_size'])")
  "$scratch/generate" trace_only "$records" "$lookups" "$scratch"
else
  "$scratch/generate" "$dataset" "$records" "$lookups" "$scratch"
fi
sha256sum "$scratch/keys.txt" "$scratch/trace.txt" > "$out/inputs.sha256"
exe="$scratch/build/read_cold"
db="$scratch/database"
[[ ! -e "$db" ]]
common=(-f "$scratch/keys.txt" -k "$key_size" -v 64 -d "$db" --change_level_load --file_model_error "$error_bound")
"$exe" "${common[@]}" -w -m 7 > "$out/load.log" 2>&1
du -sh "$db" >> "$out/environment.txt"
python3 - "$db" "$error_bound" "$out/model_stats.json" <<'PY'
import json, sys
from pathlib import Path

db, delta, out_path = Path(sys.argv[1]), int(sys.argv[2]), Path(sys.argv[3])
fmodels = sorted(db.glob("*.fmodel"))
total_bytes = sum(p.stat().st_size for p in fmodels)
total_segments = 0
for p in fmodels:
    lines = [l for l in p.read_text(encoding="utf-8", errors="replace").splitlines() if l.strip()]
    # Each .fmodel file ends with 1 metadata line (size/meta) and 1 dummy segment line; count raw data lines.
    total_segments += max(0, len(lines) - 2)
stats = {
    "error_bound": delta,
    "model_files": len(fmodels),
    "model_metadata_bytes": total_bytes,
    "estimated_segments": total_segments,
}
out_path.write_text(json.dumps(stats, indent=2) + "\n", encoding="utf-8")
PY
if (( prewarm_cache == 1 )); then
  cat "$db"/*.ldb "$db"/*.fmodel "$db"/vlog.txt > /dev/null 2>&1 || true
  echo "=== free -m after PREWARM_CACHE ===" >> "$out/environment.txt"
  free -m >> "$out/environment.txt"
fi
printf 'dataset,records,round,order,mode,verified_reads,file_model_lookups,level_model_lookups,total_lookup_ns\n' > "$out/results.csv"

run() {
  local label=$1 order=$2 mode=$3 operations=$4
  local log="$out/$label-mode-$mode.log"
  "$exe" "${common[@]}" -m "$mode" -n "$((operations / 1000))" \
    --distribution "$scratch/trace.txt" > "$log" 2>&1
  local checked elapsed file_hits level_hits
  read -r _ checked elapsed < <(grep '^Smoke ' "$log")
  file_hits=$(awk '/^Counter FileModel / {print $3}' "$log")
  level_hits=$(awk '/^Counter LevelModelUse / {print $3}' "$log")
  [[ "$checked" == "$operations" && "$level_hits" == 0 ]]
  if ((mode == 7)); then
    ((file_hits > 0))
  else
    [[ "$file_hits" == 0 ]]
  fi
  if [[ "$label" != warmup ]]; then
    printf '%s,%s,%s,%s,%s,%s,%s,%s,%s\n' "$dataset" "$records" "$label" \
      "$order" "$mode" "$checked" "$file_hits" "$level_hits" "$elapsed" >> "$out/results.csv"
  fi
}

warmup=$((lookups / 10 / 1000 * 1000))
((warmup >= 1000)) || warmup=1000
run warmup 1 8 "$warmup"
run warmup 2 7 "$warmup"
for ((r = 1; r <= rounds; r++)); do
  if (( r % 2 == 1 )); then
    run "$r" 1 8 "$lookups"
    run "$r" 2 7 "$lookups"
  else
    run "$r" 1 7 "$lookups"
    run "$r" 2 8 "$lookups"
  fi
done
cat "$out/results.csv"
