# Bourbon Implementation and Evaluation

Independent C++17 and C#/.NET 8 implementations and Linux reproductions of learned indexing for WiscKey-style LSM trees (*From WiscKey to Bourbon*, OSDI '20).

## Linux Reference Benchmark vs. Figure 9(a)

Measured on Ubuntu 24.04 (Linux Docker, `edydfang/Bourbon` pinned at `a51084b`) with **10,000,000 verified lookups** per mode (`mode 8` = WiscKey baseline, `mode 7` = Bourbon file models, `10M/10M` file-model hits):

| Dataset | Scale / DB | Regime | WiscKey (µs) | Bourbon (µs) | Measured Speedup | Paper Fig. 9(a) | SSTable Search (`Timer 6`) |
|---|---|---|---|---:|---:|---:|---:|
| **Linear** | 16M / 2.1 GB | In-RAM | 5.44 | 3.74 | **1.46×** | 1.78× | **2.32×** |
| **Segmented 1%** | 16M / 2.1 GB | In-RAM | 5.05 | 3.82 | **1.32×** | 1.43× | **1.94×** |
| **Normal** | 16M / 2.2 GB | In-RAM | 5.06 | 3.90 | **1.30×** | 1.35× | **1.88×** |
| **Segmented 10%** | 16M / 2.2 GB | In-RAM | 5.04 | 3.96 | **1.27×** | 1.23× | **1.78×** |
| **Linear (64M)** | 64M / 8.4 GB | Out-of-RAM (7.7 GiB VM) | 605.48 | 603.72 | **1.003×** | *(1.78× in-RAM)* | **1.04×** |

Full analysis, hardware environment, and input checksums: [benchmarks/paper-scale/REPORT.md](benchmarks/paper-scale/REPORT.md) · [results-summary.csv](benchmarks/paper-scale/results-summary.csv)

## Repository Map

- [Canonical research roadmap](Bourbon%20Canonical%20Implementation%20Roadmap.md)
- [Linux paper-scale benchmark report (Figure 9 at 16M/32M physical-DRAM & 64M cloud NVMe, SOSD real keysets, δ sweep, and mixed-workload CBA)](benchmarks/paper-scale/REPORT.md)
- [C++17 model comparison (Greedy-PLR vs. PGM-index vs. RadixSpline)](bourbon/MODEL_COMPARISON.md)
- [C++17 prototype and correctness checks](bourbon/README.md)
- [C#/.NET 8 implementation, verification, and benchmarks](bourbon-csharp/README.md)
