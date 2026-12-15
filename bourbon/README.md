# Bourbon implementation units

The current executable is an in-memory correctness slice. It trains over immutable records and compares learned and conventional point reads through the same lookup API. The CBA unit evaluates one admission decision from supplied observations. The work units below track the remaining integration and experiments for the C++17 build that the roadmap specifies.

The .NET prototype in `../bourbon-csharp` implements many of the pending units below in C#, including the SSTable, value log, WAL, scheduler, chunk reads, range seeks and benchmarks. Those results do not close any C++ unit. The roadmap's "Implementation status" section maps the units across both codebases. The `Model`, `Table` and `admit` definitions here mirror the C# `Model`, `Table` and `Admission.Evaluate`. Changes to one should be made to the other.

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

From this directory, run:

```text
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

CMake builds both tests with warnings treated as errors (`/W4 /WX` on MSVC, `-Wall -Wextra -Wpedantic -Werror` elsewhere). The test executable was verified with MSVC 2022 at C++17, `/O2 /W4 /WX`, by direct compiler invocation. That run did not cover a Linux build. The result validates the in-memory slice. Real SSTable I/O and the paper’s speedups require the remaining integration and benchmark units.

**Numeric note.** The model uses `long double`. MSVC treats it as a 64-bit double, the same type C# uses, so both builds produce the same segments on Windows. On x86-64 Linux, GCC and Clang use 80-bit extended precision, so segment boundaries can differ from the C# build for very large keys. Both builds stay correct because each validates its model with its own inference code before publication.
