# Bourbon implementation units

The current executable is an in-memory correctness slice. It trains over immutable records and compares learned and conventional point reads through the same lookup API. The CBA unit evaluates one admission decision from supplied observations. The work units below track the remaining integration and experiments.

| Unit | Deliverable and acceptance check | Status |
| --- | --- | --- |
| U00 | Pin the authors’ artifact and capture a matched smoke run. Record provenance and build command. | Blocked in this session. Git could not connect to the lab origin or public mirror. |
| U01 | Build the conventional LSM and pin compiler, source, dataset and initial state. | Pending U00 or independent LevelDB checkout. |
| U02 | Implement value-log append, pointer reads and reopen. Verify durable write ordering and recovery boundaries. | Pending U01. |
| U03 | Implement fixed-width SSTable records and block addressing. Check every ordinal against iterator order and cover short blocks. | Pending U01. |
| U04 | Add point-path instrumentation and per-file lifecycle counters. Measure instrumented overhead. | Pending U01. |
| U05 | Implement integer-key PLR, segment bounds and validation using production rounding. Exercise singleton, extreme and duplicate keys. | Implemented and tested in memory. |
| U06 | Implement conservative learned point lookup with exact comparison, snapshot visibility and fallback. | Implemented and tested in memory. Integrating with the SSTable reader and block routing remains pending. |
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

The current session verified the test executable using MSVC 14.39 in C++17 Release mode and the Windows SDK 10.0.22000.0. Direct compiler invocation avoided a local MSBuild SDK discovery access error. WSL access was denied. The result validates the in-memory slice. Real SSTable I/O and the paper’s speedups require the remaining integration and benchmark units.
