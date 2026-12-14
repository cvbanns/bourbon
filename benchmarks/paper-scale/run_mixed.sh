#!/usr/bin/env bash
set -euo pipefail
dataset=$1
scratch=$2
out=$3
records=${RECORDS:-4000000}
operations=${OPERATIONS:-2000000}
write_mixes=${WRITE_MIXES:-"2 10"}
error_bound=${ERROR_BOUND:-8}
src=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$scratch" "$out"
scratch=$(realpath "$scratch")
out=$(realpath "$out")
pin=a51084b349e50f18b006aecddf58a163fce25ffd

{
  echo "dataset=$dataset records=$records operations=$operations mixes=$write_mixes revision=$pin"
  uname -a
  free -m
} > "$out/environment.txt"

git -c advice.detachedHead=false clone -q https://github.com/edydfang/Bourbon.git "$scratch/reference"
git -C "$scratch/reference" checkout -q "$pin"
git -C "$scratch/reference" apply --ignore-whitespace "$src/reference.patch"
cmake -S "$scratch/reference" -B "$scratch/build" -G Ninja -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_CXX_FLAGS="-include cstdint" \
  -DLEVELDB_BUILD_TESTS=ON -DLEVELDB_BUILD_BENCHMARKS=OFF -DLEVEL_SWITCH=ON > "$out/configure.log" 2>&1
cmake --build "$scratch/build" --target read_cold -j 2 > "$out/build.log" 2>&1
g++ -O3 -std=c++17 "$src/generate.cpp" -o "$scratch/generate"
"$scratch/generate" "$dataset" "$records" "$operations" "$scratch"
sha256sum "$scratch/keys.txt" "$scratch/trace.txt" > "$out/inputs.sha256"

exe="$scratch/build/read_cold"
db="$scratch/database"
[[ ! -e "$db" ]]
common=(-f "$scratch/keys.txt" -k 16 -v 64 -d "$db" --change_level_load --file_model_error "$error_bound")
"$exe" "${common[@]}" -w -m 7 > "$out/load.log" 2>&1
du -sh "$db" >> "$out/environment.txt"

printf 'dataset,records,operations,write_pct,policy_name,mode,policy_id,wall_ns,read_ns,sstable_ns,write_ns,file_model_reads,baseline_reads,file_learn_ns,compaction_ns\n' > "$out/mixed_results.csv"

run_case() {
  local mix=$1 pname=$2 mode=$3 pid=$4
  local wpct=$((mix * 5))
  local log="$out/mix${wpct}-${pname}.log"
  "$exe" "${common[@]}" -m "$mode" --policy "$pid" --mix "$mix" -n "$((operations / 1000))" \
    --distribution "$scratch/trace.txt" > "$log" 2>&1
  local wall read_ns sstable_ns write_ns fm_reads base_reads flearn_ns comp_ns
  wall=$(awk '/^Timer 13:/ {print $3; exit}' "$log")
  read_ns=$(awk '/^Timer 4:/ {print $3; exit}' "$log")
  sstable_ns=$(awk '/^Timer 6:/ {print $3; exit}' "$log")
  write_ns=$(awk '/^Timer 10:/ {print $3; exit}' "$log")
  fm_reads=$(awk '/^Counter FileModel / {print $3; exit}' "$log")
  base_reads=$(awk '/^Counter Baseline / {print $3; exit}' "$log")
  flearn_ns=$(awk '/^Counter FileLearn / {print $3; exit}' "$log")
  comp_ns=$(awk '/^Counter Compaction / {print $3; exit}' "$log")
  printf '%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s\n' \
    "$dataset" "$records" "$operations" "$wpct" "$pname" "$mode" "$pid" \
    "${wall:-0}" "${read_ns:-0}" "${sstable_ns:-0}" "${write_ns:-0}" \
    "${fm_reads:-0}" "${base_reads:-0}" "${flearn_ns:-0}" "${comp_ns:-0}" >> "$out/mixed_results.csv"
}

for mix in $write_mixes; do
  run_case "$mix" wisckey      8 0
  run_case "$mix" offline      7 2
  run_case "$mix" always_learn 7 1
  run_case "$mix" cba          7 0
done

cat "$out/mixed_results.csv"
