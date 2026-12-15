# Bourbon C++17 Core Prototype & Model Comparison

Zero-dependency C++17 implementation units covering:
- **In-memory Bourbon lookup & CBA slice** (`lookup.hpp`, `admission.hpp`, `lookup_test.cpp`): integer-key Greedy-PLR training/validation, conservative learned point lookup with snapshot visibility and fallback, and CBA eligibility/scoring checks (`lookup_correctness`).
- **Storage layer** (`sha256.hpp`, `file.hpp`, `value_log.hpp`, `sstable.hpp`, `storage_test.cpp`): WiscKey-style value log, fixed-width SSTables with fence index and per-block Bloom filters, and a dependency-free SHA-256, all byte-identical to the C# writer (`storage_correctness`).
- **Learned index model comparison** (`model_comparison.cpp`, [MODEL_COMPARISON.md](MODEL_COMPARISON.md), [model-comparison.csv](model-comparison.csv)): head-to-head exactness gate (`model_comparison_correctness`) and 1M-key benchmark comparing **Greedy-PLR**, **recursive optimal PLA / PGM-index**, and **RadixSpline** against `std::lower_bound` across five distributions and $\varepsilon \in \{8, 16, 32, 64\}$.

Full end-to-end storage engine checks (WiscKey value log, SSTable layout/chunk reads, checkpoint recovery, CBA/adaptive scheduler, range seeks) live in [bourbon-csharp/README.md](../bourbon-csharp/README.md), and the Linux paper-scale reference reproduction (`edydfang/Bourbon`) lives in [benchmarks/paper-scale/REPORT.md](../benchmarks/paper-scale/REPORT.md).

The .NET prototype in `../bourbon-csharp` implements several of the units below in C#, including the WAL, scheduler, chunk reads, range seeks and benchmarks. Those results do not close any C++ unit. The roadmap's "Implementation status" section maps the units across both codebases. The `Model`, `Table` and `admit` definitions here mirror the C# `Model`, `Table` and `Admission.Evaluate`, and the storage headers mirror `Sstable`, `ValueLog` and `BlockFilter`. Changes to one should be made to the other.

| Unit | Deliverable and acceptance check | Status |
| --- | --- | --- |
| U00 | Pin the authors’ artifact and capture a matched smoke run. Record provenance and build command. | Blocked in this session. Git could not connect to the lab origin or public mirror. |
| U01 | Build the conventional LSM and pin compiler, source, dataset and initial state. | Pending U00 or independent LevelDB checkout. |
| U02 | Implement value-log append, pointer reads and reopen. Verify durable write ordering and recovery boundaries. | Append, checksummed reads, reopen and corruption detection implemented (`value_log.hpp`), byte-identical to the C# log. Durable ordering with a WAL and recovery boundaries pending U01. |
| U03 | Implement fixed-width SSTable records and block addressing. Check every ordinal against iterator order and cover short blocks. | Implemented (`sstable.hpp`). Reads formats 1–3 and writes 2–3, byte-identical to the C# writer. Checks cover every ordinal, short final blocks, version runs, corruption and truncation. |
| U04 | Add point-path instrumentation and per-file lifecycle counters. Measure instrumented overhead. | Per-table counters for baseline and model lookups, fallbacks, filter rejections and block reads. Lifecycle counters and overhead measurement pending U07. |
| U05 | Implement integer-key PLR, segment bounds and validation using production rounding. Exercise singleton, extreme and duplicate keys. | Implemented and tested in memory. Reports segment count and metadata bytes, and rejects non-finite slopes. |
| U06 | Implement conservative learned point lookup with exact comparison, snapshot visibility and fallback. | Implemented in memory (`Table`) and on disk (`Sstable::get`) with fence routing and per-block Bloom filter rejection. |
| U07 | Add table retirement, bounded candidate queue and model publication. Verify with concurrent flush, compaction and shutdown. | Pending U03–U06. |
| U08 | Implement verified partial reads. Use physically shared fixed-layout files for full-block and chunk configurations. | Pending U03. |
| U09 | Implement CBA eligibility, bootstrap and scoring. Collect candidate observations and level history, then wire scheduling. | Scoring and eligibility implemented and tested. Runtime statistics and queue integration pending. |
| U10 | Run the four-way ablation on synthetic and real traces, keeping verification policy equivalent. | Pending U01–U08. |
| U11 | Run baseline, offline, always-learn and CBA mixed-workload comparisons with tail latency and CPU accounting. | Pending U07 and U09. |
| U12 | Add learned lower-bound Seek and test merged iteration across tables, versions and tombstones. Run range workloads. | Pending integrated U06. |
| U13 | Add static level models and run storage/cache sensitivity and the remaining reproduction matrix. | Pending core ablation. |
| U14 | Compare adaptive admission with fixed-budget controls on steady demand, moving hotspots and write bursts. | Pending U11. |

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

`lookup_test` covers the in-memory model, lookup and admission units. `storage_test` covers the SSTable, value log and SHA-256 (checked against the standard test vectors). To prove the two builds agree on the file formats, write the fixture from the C# project and pass its directory:

```text
dotnet run --project ../bourbon-csharp -c Release -- --write-fixture <dir>
build/Release/storage_test <dir>
```

This checks that C++ produces byte-identical SSTable (formats 2 and 3) and value-log files, and that the C++ reader returns the same lookups over the C#-written files.

CMake builds the two test executables with warnings treated as errors (`/W4 /WX` on MSVC, `-Wall -Wextra -Wpedantic -Werror` elsewhere); `model_comparison` builds with the default warning level. The tests were verified with MSVC 2022 at C++17, `/O2 /W4 /WX`, by direct compiler invocation. The result validates the in-memory slice and the storage layer. Real LSM integration and the paper’s speedups require the remaining units.

**Numeric note.** The model uses `long double`. MSVC treats it as a 64-bit double, the same type C# uses, so both builds produce the same segments on Windows. On x86-64 Linux, GCC and Clang use 80-bit extended precision, so segment boundaries can differ from the C# build for very large keys. Both builds stay correct because each validates its model with its own inference code before publication.
