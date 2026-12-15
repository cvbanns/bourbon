# Review of the Bourbon implementations (2026-11-27)

This folder is a reviewed copy of `Documents\Codex\2026-11-25\i-a\outputs`, which was left unchanged. `work\` holds copies of the trace CSVs.

## Alignment

- **Shared core.** The C++ and C# `Model`, `Table` and admission code match. Both use the same Greedy-PLR, round half away from zero, use the same window clipping, fall back to the conventional search on an inconclusive window and use the same CBA formula. Both sets of tests use the same edge cases. On Linux, C++ `long double` can give different segments for very large keys. The C++ README now explains this.
- **Docs and code.** Every constant the C# README cites matches the code: 500 and 850 ns/record, the 40 ms decay, the 80 ms horizon, 64 lifetimes, the 5 µs initial saving, the 32-byte records, eight-record chunks and the 240,048 lookup pairs.
- **Gaps fixed in the docs:**
  - The C++ README did not mention the C# work.
  - The C# README called C++ "the paper-reproduction reference", although C++ covers only the in-memory slice.
  - The roadmap specifies C++17 on Linux, and nothing recorded that the C# build departs from it.
  - The roadmap asks for the CBA history window, minimum samples and bootstrap rules to be specified, and the C# docs did not state them.

  The roadmap now has an "Implementation status" section that addresses all four.
- **Gaps fixed in the code:**
  - The roadmap asks for the fallback rate and cost. They were folded into model-path negatives and are now counted separately.
  - The roadmap asks for segment count and metadata bytes. Neither build reported them, and both now do.
  - The roadmap asks for non-finite parameters to be rejected. Neither build checked explicitly, and both now do.

## Code quality

Overall the code is careful. Checksums are verified on every read path. Recovery handles torn tails. Lock ordering is consistent (scheduler gate, then table stats). The test coverage is good. Changes made:

1. The δ = 8, 64-record block and 32-byte record values appeared as magic numbers in 7 places. They are now `Model.DefaultError`, `Sstable.DefaultRecordsPerBlock` and `Sstable.RecordSize`. C++ has `Model::default_error`.
2. A model that failed validation was counted as "discarded", the same as a retired table. It is now counted separately (`ValidationFailures`).
3. An unknown or mistyped CLI flag silently ran the full test suite. It now prints usage and exits with code 2.
4. CMake now treats warnings as errors.
5. New checks cover segment counts, metadata size, repeated-key rejection, fallback counting and validation-failure accounting.

None of these changes alter benchmark behavior, so the published CSVs and README tables are still valid. The benchmarks were not rerun as a whole. A `--mixed` smoke run completed.

## Result-changing improvements (implemented in the second pass, same day)

These were first flagged as suggestions because each changes scheduler decisions or the file format and so invalidates the published benchmark tables. They were then implemented and every benchmark was rerun; details and before/after numbers are in `DOCUMENTATION-NOTES.md`.

1. **CBA bootstrap was too eager.** A candidate with hits but no misses (or the reverse) fell back to bootstrap and always trained, so CBA behaved like always-learn on hit-only workloads. Now each kind is estimated separately and an unobserved kind contributes nothing. (`Admission.cs`, `admission.hpp`)
2. **Adaptive queue starvation.** Deferred adaptive candidates could fill the 16-slot queue so newer tables were dropped. The queue now evicts the lowest-scoring deferred candidate. (`ModelScheduler.cs`)
3. **CBA history had no window.** Same-level history is now a sliding window over the last 64 retired files. (`ModelScheduler.cs`)
4. **No Bloom filters.** Learned misses paid for the window search plus the fallback (the 15–75% miss slowdown in the old tables). SSTable format 3 stores a per-block filter in the checksummed index; both lookup paths consult it. (`BlockFilter.cs`, `Sstable.cs`, `CompressedTable.cs`, `sstable.hpp`)
5. **The C++ build trailed the plan.** U02–U04 are now implemented in C++ with byte-identical files to C#, proven by a cross-language fixture test. U01 (WAL/engine) and U07–U08 remain. (`sha256.hpp`, `file.hpp`, `value_log.hpp`, `sstable.hpp`, `storage_test.cpp`)
