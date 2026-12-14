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

## Real-World SOSD Keysets (`16M records × 5M lookups × 3 alternating rounds`)

Evaluated three public SOSD real-world distributions (**90,000,000 verified lookups total**). Raw per-round CSV with source URLs and input checksums: [real-datasets.csv](real-datasets.csv).

- **Precision finding on raw `osm_cellids_800M_uint64`:** Raw 64-bit S2 cell IDs (`~4.27 × 10¹⁶`) exceed IEEE-754 `double`'s exact integer range (`2⁵³ ≈ 9.01 × 10¹⁵`), causing upstream `edydfang/Bourbon`'s `GreedyPLR` to fail verification on `00042716759687498861` (mode 8 passed; mode 7 failed). `sosd_osm` below therefore applies an explicit `>> 11` shift to 53-bit range with adjacent deduplication; `sosd_books` (`uint32`) and `sosd_wiki` (`~10⁹` timestamps) are unquantized.

| Dataset | Source | Quantization | Median WiscKey (µs) | Median Bourbon (µs) | Median Speedup | Min–Max | Per-Round (`8→7`, `7→8`, `8→7`) |
|---|---|---|---:|---:|---:|---|---|
| **sosd_books** | SOSD books_200M_uint32 (Amazon book sale popularity) | none | 5.61 | 4.19 | **1.34×** | 1.29×–1.37× | 1.374×, 1.339×, 1.289× |
| **sosd_osm** | SOSD osm_cellids_800M_uint64 (OpenStreetMap S2 cell IDs, >> 11 quantized to 53-bit double range) | `>> 11` | 6.16 | 4.66 | **1.31×** | 1.08×–1.43× | 1.435×, 1.314×, 1.081× |
| **sosd_wiki** | SOSD wiki_ts_200M_uint64 (Wikipedia edit timestamps) | none | 6.82 | 5.39 | **1.28×** | 1.20×–1.35× | 1.350×, 1.282×, 1.199× |

## Error-Bound ($\delta$) & Metadata-Size Sweep (`16M records × 2M lookups`)

Swept `--file_model_error` across $\delta \in \{4, 8, 16, 32\}$ on `segmented10p` and `normal` (225 SSTable `.fmodel` files per DB). Raw CSV: [delta-sweep.csv](delta-sweep.csv).

| Dataset | $\delta$ | Model Files | Metadata Size | Est. Segments | WiscKey (µs) | Bourbon (µs) | Speedup |
|---|---:|---:|---:|---:|---:|---:|---:|
| **segmented10p** | 4 | 225 | 55.45 MiB | 1,752,916 | 5.82 | 4.42 | **1.32×** |
| **segmented10p** | 8 | 225 | 26.76 MiB | 686,220 | 6.53 | 4.23 | **1.54×** |
| **segmented10p** | 16 | 225 | 3.35 MiB | 152,983 | 9.32 | 5.78 | **1.61×** |
| **segmented10p** | 32 | 225 | 3.35 MiB | 152,983 | 12.21 | 5.59 | **2.18×** |
| **normal** | 4 | 225 | 32.74 MiB | 705,337 | 11.65 | 7.01 | **1.66×** |
| **normal** | 8 | 225 | 12.73 MiB | 329,305 | 6.44 | 4.78 | **1.35×** |
| **normal** | 16 | 225 | 6.02 MiB | 203,103 | 6.40 | 5.05 | **1.27×** |
| **normal** | 32 | 225 | 4.06 MiB | 166,273 | 6.34 | 4.58 | **1.38×** |

- On `segmented10p`, $\delta = 8$ delivers the lowest absolute Bourbon latency (`4.23 µs`), while $\delta = 16$ cuts metadata **8×** (`26.76 MiB → 3.35 MiB`) by bridging period-10 key jumps and plateaus through $\delta = 32$.
- On `normal`, increasing $\delta$ from `4` to `32` reduces metadata **8.1×** (`32.74 MiB → 4.06 MiB`) while achieving the fastest Bourbon lookup (`4.58 µs`, `1.38×`).
