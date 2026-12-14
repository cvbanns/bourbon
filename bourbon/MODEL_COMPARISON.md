# Learned Index Model Comparison · Greedy-PLR vs. PGM-index vs. RadixSpline

Independent zero-dependency C++17 comparison (`bourbon/model_comparison.cpp`) evaluating **Greedy-PLR** (Bourbon OSDI '20), **recursive optimal PLA / PGM-index** (Ferragina & Vinciguerra VLDB '20), and **RadixSpline** (Kipf et al. aiDM@SIGMOD '20, 14-bit radix table) against `std::lower_bound` on **1,000,000 sorted 64-bit keys** across five distributions and $\varepsilon \in \{8, 16, 32, 64\}$.

Every model passes an exact `lower_bound` verification gate across 100,000 hits and gap/boundary misses before timing (`ctest` target `model_comparison_correctness`). Raw CSV: [model-comparison.csv](model-comparison.csv).

## Headline Comparison at $\varepsilon = 8$ (1M Keys, Median of 3 × 2M Lookups, Ubuntu 24.04 `g++ 13.3 -O3`)

| Dataset | Model | Levels | Units (Segs/Knots) | Metadata (KiB) | Build (ns/key) | Lookup (ns) | Speedup vs. `lower_bound` |
|---|---|---:|---:|---:|---:|---:|---:|
| **linear** | `binary_search` | 1 | 0 | 0.0 | 0.00 | 221.48 | 1.00× |
| **linear** | `greedy_plr` | 1 | 1 | 0.03 | 6.40 | **48.39** | **4.58×** |
| **linear** | `pgm_index` | 1 | 1 | 0.03 | 20.01 | 48.59 | 4.56× |
| **linear** | `radix_spline` | 1 | 2 | 64.04 | 8.73 | 79.90 | 2.77× |
| **segmented1p** | `binary_search` | 1 | 0 | 0.0 | 0.00 | 211.19 | 1.00× |
| **segmented1p** | `greedy_plr` | 1 | 10,000 | 312.5 | **3.24** | 117.08 | 1.80× |
| **segmented1p** | `pgm_index` | 2 | 10,001 | 312.5 | 19.17 | 83.05 | 2.54× |
| **segmented1p** | `radix_spline` | 1 | 20,000 | 376.5 | 4.35 | **66.82** | **3.16×** |
| **segmented10p** | `binary_search` | 1 | 0 | 0.0 | 0.00 | 369.08 | 1.00× |
| **segmented10p** | `greedy_plr` | 1 | 25,000 | 781.3 | 4.42 | 271.49 | 1.36× |
| **segmented10p** | `pgm_index` | 1 | **1** | **0.03** | 16.26 | **62.59** | **5.90×** |
| **segmented10p** | `radix_spline` | 1 | 100,002 | 1,626.5 | 4.12 | 113.02 | 3.27× |
| **normal** | `binary_search` | 1 | 0 | 0.0 | 0.00 | 196.09 | 1.00× |
| **normal** | `greedy_plr` | 1 | 5,209 | 162.8 | **2.34** | 165.28 | 1.19× |
| **normal** | `pgm_index` | 3 | **3,748** | **117.1** | 35.89 | 175.18 | 1.12× |
| **normal** | `radix_spline` | 1 | 11,437 | 242.7 | 3.48 | **88.61** | **2.21×** |
| **lognormal** | `binary_search` | 1 | 0 | 0.0 | 0.00 | 366.86 | 1.00× |
| **lognormal** | `greedy_plr` | 1 | 13,978 | 436.8 | **3.60** | 325.40 | 1.13× |
| **lognormal** | `pgm_index` | 3 | **10,448** | **326.5** | 47.19 | 303.91 | 1.21× |
| **lognormal** | `radix_spline` | 1 | 29,072 | 518.3 | 6.82 | **228.57** | **1.61×** |

## Matched-Metadata Takeaways

1. **Why Greedy-PLR fits multi-SSTable LSM trees:** Greedy-PLR builds in a single pass at `2.2–6.4 ns/key` with zero fixed per-table radix memory (important when an LSM holds hundreds of SSTables).
2. **Where PGM-index wins:** Optimal convex-hull PLA reduces segment count by **25–28%** vs. Greedy-PLR on smooth/skewed data (`normal`, `lognormal`) and eliminates anchor-pinning fragmentation on periodic step data (`segmented10p` $\varepsilon = 8$: `1` segment vs. `25,000`), trading off **5–15×** higher build CPU.
3. **Where RadixSpline wins:** On non-linear and skewed distributions (`normal`, `lognormal`, `segmented1p`), the $O(1)$ radix prefix lookup beats both flat segment binary search and 3-level PGM descent (up to **`3.71×`** on `lognormal` at $\varepsilon = 16$: `98.77 ns` vs. `366.86 ns`), making it strongest for large SSTables or whole-level models where a `64 KiB` radix table is amortized over millions of keys.
