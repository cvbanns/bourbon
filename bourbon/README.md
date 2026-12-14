# Bourbon C++17 Core Prototype & Model Comparison

Zero-dependency C++17 implementation units covering:
- **In-memory Bourbon lookup & CBA slice** (`lookup.hpp`, `admission.hpp`, `lookup_test.cpp`): integer-key Greedy-PLR training/validation, conservative learned point lookup with snapshot visibility and fallback, and CBA eligibility/scoring checks (`lookup_correctness`).
- **Learned index model comparison** (`model_comparison.cpp`, [MODEL_COMPARISON.md](MODEL_COMPARISON.md), [model-comparison.csv](model-comparison.csv)): head-to-head exactness gate (`model_comparison_correctness`) and 1M-key benchmark comparing **Greedy-PLR**, **recursive optimal PLA / PGM-index**, and **RadixSpline** against `std::lower_bound` across five distributions and $\varepsilon \in \{8, 16, 32, 64\}$.

Full end-to-end storage engine checks (WiscKey value log, SSTable layout/chunk reads, checkpoint recovery, CBA/adaptive scheduler, range seeks) live in [bourbon-csharp/README.md](../bourbon-csharp/README.md), and the Linux paper-scale reference reproduction (`edydfang/Bourbon`) lives in [benchmarks/paper-scale/REPORT.md](../benchmarks/paper-scale/REPORT.md).

## Build and verify

From this directory:

```bash
cmake -S . -B build -DCMAKE_BUILD_TYPE=Release
cmake --build build -j
ctest --test-dir build --output-on-failure
```

To run the full 1M-key model comparison benchmark (`Greedy-PLR` vs. `PGM-index` vs. `RadixSpline`):

```bash
./build/model_comparison --csv model-comparison.csv
```

On Windows multi-config generators (Visual Studio):

```powershell
cmake -S . -B build
cmake --build build --config Release
ctest --test-dir build -C Release --output-on-failure
```
