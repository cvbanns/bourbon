# Bourbon Linux Docker Benchmark · Figure 9 Comparison

## Environment & Protocol

- **Reference implementation:** `edydfang/Bourbon` pinned at `a51084b349e50f18b006aecddf58a163fce25ffd` with `benchmarks/paper-scale/reference.patch` (native POSIX `Env`).
- **Container:** Ubuntu 24.04 (`g++ 13.3.0`, CMake 3.28.3, Ninja, Release build with `-include cstdint`) on WSL2 Linux kernel `5.15.133.1-microsoft-standard-WSL2`.
- **Host hardware:** Intel Core i7-9750H (6C/12T, 12 MiB L3), 15.9 GB host RAM; WSL2 Docker VM default memory cap **7,893 MiB (~7.7 GiB total, ~6.6 GiB available)**.
- **Workload:** 16-byte keys, 64-byte values (`--change_level_load`), 1,000,000-lookup warmup per mode followed by **10,000,000 verified lookups** per mode on the identical trace (`mode 8` = WiscKey baseline, `mode 7` = Bourbon file models with level models disabled). Every timed Bourbon lookup verified `10,000,000 / 10,000,000` file-model hits and `0` level-model hits.

## Results vs. Bourbon OSDI '20 Figure 9(a)

| Dataset | Records | DB Size | Memory Regime | WiscKey (µs) | Bourbon (µs) | Measured Speedup | Paper Fig. 9(a) | SSTable Search (`Timer 6`) Speedup |
|---|---:|---|---|---:|---:|---:|---:|---:|
| **Linear** | 16M | 2.1 GB | In-RAM | 5.44 | 3.74 | **1.46×** | 1.78× | **2.32×** (`2.51 → 1.08 µs`) |
| **Segmented 1%** | 16M | 2.1 GB | In-RAM | 5.05 | 3.82 | **1.32×** | 1.43× | **1.94×** (`2.35 → 1.21 µs`) |
| **Normal** | 16M | 2.2 GB | In-RAM | 5.06 | 3.90 | **1.30×** | 1.35× | **1.88×** (`2.37 → 1.26 µs`) |
| **Segmented 10%** | 16M | 2.2 GB | In-RAM | 5.04 | 3.96 | **1.27×** | 1.23× | **1.78×** (`2.36 → 1.32 µs`) |
| **Linear (64M)** | 64M | 8.4 GB | Out-of-RAM | 605.48 | 603.72 | **1.003×** | *(1.78× in-RAM)* | **1.04×** (`112.7 → 108.1 µs`) |

Raw CSV with exact nanosecond totals and SHA-256 hashes of `keys.txt` and `trace.txt`: [results-summary.csv](results-summary.csv).

## Key Findings

1. **Exact Figure 9(a) monotonic ranking reproduced in Linux Docker (16M in-RAM):**
   - Both the OSDI '20 paper (`Linear 1.78× > Segmented 1% 1.43× > Normal 1.35× > Segmented 10% 1.23×`) and our 16M in-RAM Linux runs (`Linear 1.46× > Segmented 1% 1.32× > Normal 1.30× > Segmented 10% 1.27×`) show the exact same ordering driven by PLR segment count.
   - `Segmented 10%` (`1.27×` vs. `1.23×`) and `Normal` (`1.30×` vs. `1.35×`) match closely; `Segmented 1%` (`1.32×` vs. `1.43×`) is within 8%.
2. **Why `Linear` is `1.46×` end-to-end despite a `2.32×` SSTable search speedup:**
   - Per-stage timers show Bourbon cuts SSTable search (`Timer 6`) by **`2.32×`** on `Linear` (`2.506 µs → 1.078 µs`), whereas the non-index value-log / overlayfs `pread` overhead (`Timer 4 - Timer 6 ≈ 2.65 µs/op`) stays fixed in both modes inside the WSL2 container, capping end-to-end speedup by Amdahl's Law.
3. **Hard memory-cliff transition at 64M records (8.4 GB DB > 6.6 GiB available VM RAM):**
   - At 64M records inside Docker's default 7.7 GiB WSL2 memory cap, the 8.4 GB database overflows OS page cache. Lookup latency jumps ~110× (`5.44 µs → 605.48 µs`), `Timer 4` (storage I/O) accounts for 99.6% of total time, and end-to-end speedup collapses to **`1.003×`** (`3h 55m` wall time for one dataset).
   - Reproducing Figure 9's in-memory regime at 64M records requires raising the Linux host/VM memory budget above ~12 GB (via `~/.wslconfig` or a 16+ GB Linux machine) so the 8.4 GB database stays resident in page cache.

## Paired 3-Round Alternating-Order Validation (`16M records × 5M lookups × 3 rounds`)

To rule out OS page-cache ordering effects, each dataset ran three paired rounds alternating execution order (`Round 1: 8→7`, `Round 2: 7→8`, `Round 3: 8→7`; **120,000,000 verified lookups total**). Raw per-round data: [paired-rounds.csv](paired-rounds.csv).

| Dataset | Median WiscKey (µs) | Median Bourbon (µs) | Median Speedup | Min–Max Speedup | Per-Round Speedups (`8→7`, `7→8`, `8→7`) |
|---|---:|---:|---:|---|---|
| **linear** | 5.15 | 3.70 | **1.40×** | 1.24×–1.40× | 1.404×, 1.401×, 1.244× |
| **segmented1p** | 5.20 | 3.88 | **1.34×** | 1.34×–1.36× | 1.337×, 1.339×, 1.360× |
| **normal** | 5.14 | 3.90 | **1.33×** | 1.32×–1.33× | 1.330×, 1.332×, 1.317× |
| **segmented10p** | 5.09 | 4.04 | **1.26×** | 1.21×–1.34× | 1.261×, 1.214×, 1.344× |
