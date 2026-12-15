# Documentation notes for the Bourbon review copy

Running log of what changed in this copy and why, kept for the write-up. Newest entries at the bottom. The originals under `Documents\Codex\2026-11-25\i-a\outputs` were not modified.

## 2026-11-27 — Review pass (behaviour-preserving)

Findings are in `REVIEW.md`. Changes, none of which alter benchmark behaviour:

| Area | Change | Files |
| --- | --- | --- |
| Constants | δ = 8, 64-record blocks and 32-byte records named: `Model.DefaultError`, `Sstable.DefaultRecordsPerBlock`, `Sstable.RecordSize`; C++ `Model::default_error` | Model.cs, Sstable.cs, LsmStore.cs, CheckpointStore.cs, ModelScheduler.cs, LevelIndex.cs, lookup.hpp |
| Model diagnostics | `SegmentCount` / `MetadataBytes` (C#), `segment_count()` / `metadata_bytes()` (C++); non-finite slopes rejected | Model.cs, lookup.hpp |
| Fallback accounting | `TableStats.ModelFallbacks` and `ModelFallbackNs` count model lookups whose window had no exact match | Sstable.cs, ModelScheduler.cs |
| Validation failures | `ModelScheduler.ValidationFailures` separates "model failed validation" from "table retired before install" | ModelScheduler.cs, LsmStore.cs |
| CLI | Unknown arguments print usage and exit 2 instead of running the test suite | Program.cs |
| Build | CMake treats warnings as errors on MSVC, GCC and Clang | CMakeLists.txt |
| Docs | Roadmap gains an "Implementation status" section mapping plan areas to both codebases; both READMEs cross-reference | Roadmap, both READMEs |

## 2026-11-27 — Result-changing improvements

These change scheduler decisions and the on-disk format, so every benchmark CSV was rerun. Pre-rerun CSVs are kept in `bourbon-csharp\results-previous\`.

### 1. Cost-benefit analyzer estimates each lookup kind separately

**Before.** `Admission.Evaluate` needed a baseline cost for *both* hits and misses and a modeled cost for both. If either was missing, the file was bootstrapped (trained unconditionally). A file that had seen only hits during its wait was therefore always trained, so CBA behaved like always-learn on read-only or hit-heavy workloads.

**After.** For each kind (positive, negative), the predicted count is the level's mean count per file scaled by file size. A kind with zero predicted lookups contributes nothing. A kind with predicted lookups contributes `count × (baseline − modeled)` only when both costs have been observed. If no kind can be estimated, bootstrap applies as before. `LevelHistory` now carries `double?` modeled costs instead of a `LookupCost`.

Mirrored in C++ `admit()` (admission.hpp). Tests: `CheckAdmission` in Program.cs, admission block in lookup_test.cpp.

### 2. CBA history is a sliding window of 64 retired files

**Before.** Cumulative sums over every retired file since open, so same-level averages reacted slowly to workload shifts (roadmap §6 names this as an open area).

**After.** `ModelScheduler` keeps a `Queue<RetiredFile>` of the last `HistoryWindow = 64` files that outlived the eligibility wait, and computes `LevelHistory` from the window on each decision. The residual-lifetime estimator reads its lifetimes from the same queue (it already used a 64-entry window).

### 3. Deferred adaptive candidates can be evicted

**Before.** Adaptive policies left a candidate without demand in the queue indefinitely. With a 16-slot queue, idle candidates could fill every slot and newer tables were dropped on arrival.

**After.** When the queue is full, `Enqueue` evicts the deferred candidate with the lowest recorded net estimate (`Candidate.DeferredNet`) instead of dropping the newcomer. A table that has never been deferred (still waiting, or CBA-scored) is never evicted. Counters: `ModelScheduler.Queueing` → `(Evicted, Deferrals)`, exposed as `LsmStore.LearningQueue`. Evictions are also included in `Dropped`. Test: `SchedulerChecks.RunEviction`.

### 4. Per-block Bloom filters (SSTable format 3)

**Before.** Learned misses searched the prediction window, found nothing, then fell back to fence routing: two block loads for every miss. The README reported misses 15–75% slower on the learned path.

**After.** `BlockFilter` (BlockFilter.cs): 10 bits per key (at least 64 bits per block), 7 probes, double hashing over the SplitMix64 finalizer. Filters are stored inside the checksummed index after the chunk digests. The header magic is `BOURBON3`; formats 1 and 2 remain readable and format 2 can still be written (`Sstable.Write(..., format: 2)`). `Sstable.Find` consults the filters of every block that exact fence routing could visit; the lookup is a definitive miss only if each rejects the key. Both the learned and conventional paths use the check, so the ablation stays matched. `TableStats.FilterRejections` counts rejected lookups. `CompressedTable` (format `BOURCMP2`) stores the same filter per block so the layout control keeps the same filter policy.

C++ has the same filter in sstable.hpp; files are byte-identical (see 5). Tests: `SstableChecks.CheckFilters` (no false negatives over 4,096 stored keys; false-positive rate under 5%; format 2 still falls back), `SchedulerChecks`.

Index size grows by about 10 bits per record (about 4% of the 32-byte record).

### 5. C++ storage layer (roadmap U02–U04)

New headers in `bourbon/`: `sha256.hpp` (FIPS 180-4, no dependencies, checked against the three standard test vectors), `file.hpp` (RAII stdio with 64-bit offsets and `fsync`/`_commit`), `value_log.hpp`, `sstable.hpp`. The C++ writer produces files byte-identical to the C# writer for formats 2 and 3 and for the value log; `storage_test <fixture-dir>` proves this against files written by `dotnet run -- --write-fixture <dir>` (`CrossLanguageFixture.cs`). The C++ reader has per-table counters (`TableCounters`: baseline/model lookups, fallbacks, filter rejections, block reads).

Not yet in C++: verified chunk reads (U08), WAL/engine (U01), scheduler (U07). `long double` note from the review still applies to the model.

### Benchmark reruns

All ten benchmarks were rerun sequentially on 2026-11-27 (12:23–12:27) with the commands the C# README lists. Trace windows were replayed from the pre-cut CSVs in `work\`, so the `--adaptive-cloud` offset argument is `0` and the scenario column reads `cloudphysics-0` rather than `cloudphysics-20000`; the rows are the same ones the original run used. Every trial passed its lookup checks, reported zero learner I/O failures, and stayed within its training-record budget.

### Rerun results (old → new, medians)

**Caveat for the write-up.** The two runs are not like-for-like. The machine was in a different state (the build-cost calibration moved from 852 to 357 ns/record on linear keys), and the Bloom filters serve the conventional path too, so even the "Disabled" controls changed. Compare policies *within* a run, not across runs. The one controlled filter comparison is the format-2 versus format-3 pair in the lookup benchmark (below).

*Cost-benefit selectivity (fix 1).* On the 8,000-operation CloudPhysics window, CBA previously admitted 4,208 records, identical to always-learn; it now admits 3,050 in 1.79 ms of worker time against always-learn's 3.54 ms. In the mixed synthetic runs CBA reaches the same model-path coverage as always-learn (7.57% at 5% writes, 26.0% at 50%) for 59% and 71% less worker time. The scoring change is visible; the bootstrap no longer trains everything.

*Queue eviction (fix 3).* BrowseTrace: recent-rate admitted 547 records (was 222) and always-learn 1,192 (was 856) within the unchanged cap, because deferred candidates no longer hold the slots.

*Bloom filters (fix 4).* Read p99 roughly halved in every mixed, adaptive and trace replay, for every policy including Disabled (for example mixed 5%: 81.8 → 37.4 µs disabled; CloudPhysics 20,000: 124.9 → 30.8 µs). The level/storage benchmark gives the cleanest evidence because it reports block loads, not just time: per-file fence probing over 16 tables went from 4,490 block loads per trace to 298, and from 128.5 to 16.6 µs/query, since the filters reject the negative probe on each non-owning table without a load. Level routing's advantage over per-file probing shrank accordingly (20.3 vs 128.5 µs before; 12.6 vs 16.6 now).

*Adaptive admission (§6).* Read p99 is now within about 2 µs of the disabled control for every policy in every scenario, and the paired read-time-saved-per-worker-ms column is negative or zero everywhere except residual-lifetime on steady (+0.36). The earlier BrowseTrace tail-latency advantage for the combined policy (55.6 vs 65.0 µs) did not persist (41.4 vs 42.3 µs). The default stays as it was.

*Range, level model, Workload E.* Learned seek still shows no consistent gain over fence seek (within a few percent either way). Workload E scan p99 1.63 ms fence / 1.58 ms learned.

*Lookup benchmark (fence/chunk/layout), matched pair.* `--benchmark-format2` and `--benchmark` were run back to back at 12:30, identical apart from the image format, so this is the one controlled measurement of the filter. Medians of per-run means, µs/query, statistics disabled:

| Path | Linear hits (fmt 2 → 3) | Linear misses (fmt 2 → 3) | Segmented hits | Segmented misses |
| --- | ---: | ---: | ---: | ---: |
| Fence full | 13.08 → 13.42 | 13.89 → 0.31 | 12.08 → 12.31 | 11.80 → 0.24 |
| Learned full | 13.99 → 14.50 | 15.80 → 0.31 | 14.46 → 13.03 | 13.53 → 0.24 |
| Learned chunk | 9.89 → 10.25 | 23.69 → 0.31 | 8.81 → 8.71 | 20.16 → 0.31 |
| Compressed fence (filters in both) | 20.72 → 19.64 | 0.34 → 0.34 | 18.70 → 18.53 | 0.33 → 0.31 |

Reading: the filter probe costs about 0.3–0.5 µs on a hit and turns every miss into a 0.3 µs answer on every path, which removes the learned-path miss penalty the earlier tables showed (and also removes the miss columns' power to distinguish routing strategies; the benchmark's misses are gap keys, which is the best case for a filter). Learned chunk reads remain about 25% faster than fence routing on hits. Image size 733 KB → 758 KB. Note that `CompressedTable` now always carries filters, so its format-2 row is not a filter-free control. The historical `lookup-benchmark.csv` and the earlier `layout-benchmark.csv` (now only in `results-previous/`) predate both the fence index and the filters.

Rerun outputs: `bourbon-csharp\*.csv` (format 3) and `fence-chunk-format2-benchmark.csv` (control). Pre-rerun outputs: `bourbon-csharp\results-previous\`.

## Open items

- Device power-loss verification (CS05c) still unverified.
- The original artifact smoke test (U00) remains blocked.
- Cold-cache and Linux measurements have not been taken.

## 2026-11-27 — Comparison against the GitHub version

The GitHub repository (`cvbanns/bourbon`, branch `main`, head `f8f53d9`, ten commits all dated 2026-11-27 12:12) was cloned into `Documents\bourbon-github-check` and compared with the Codex originals and with this copy.

**Provenance.** The GitHub tree is the Codex originals: 46 files, identical ignoring line endings (the Windows checkout converts to CRLF), plus a top-level `README.md` and `.gitignore` that exist only on GitHub. The thirteen CSVs committed there are byte-for-byte the files kept in `bourbon-csharp\results-previous\`. So "GitHub" below means the pre-review baseline, and every difference listed in the two sections above is a difference from GitHub.

**Build and tests.** GitHub C++ (`lookup_test.cpp` only; MSVC 2022, `/W4 /WX /O2`) compiles and passes. GitHub C# builds in Release with zero warnings and its full check suite passes. The reviewed copy's checks also pass. Code delta GitHub → reviewed, excluding CSVs and the two notes files: 24 files changed, about 1,700 lines added (five new C++ headers/tests, two new C# files), about 300 removed.

**Paired benchmark run.** Both suites were run back to back (GitHub 14:57–15:01, reviewed 15:01–15:05) with the same trace windows, the GitHub binary writing to `bourbon-github-check\bourbon-csharp\results-rerun\` and the reviewed binary to `bourbon-csharp\results-paired\`. Unlike the earlier old-versus-new table, this pair is like-for-like. Medians of per-run means; reviewed relative to GitHub.

| Measurement | GitHub | Reviewed | Change |
| --- | ---: | ---: | ---: |
| Lookup benchmark, linear hits, fence full / learned chunk (µs) | 13.90 / 10.47 | 13.93 / 10.62 | +0.2% / +1.4% |
| Lookup benchmark, segmented hits, fence full / learned chunk (µs) | 12.34 / 8.85 | 13.32 / 9.71 | +7.9% / +9.7% |
| Lookup benchmark, misses, every path (µs) | 12.2–22.2 | 0.25–0.60 | −96 to −98% |
| Mixed 5% writes, read p99, Disabled / CBA (µs) | 104.5 / 123.7 | 37.9 / 38.8 | −64% / −69% |
| Mixed 50% writes, read p99, Disabled / CBA (µs) | 150.7 / 125.2 | 43.2 / 52.1 | −71% / −58% |
| Mixed 50% writes, CBA admitted records / worker ms | 1,524 / 1.91 | 1,324 / 1.19 | −13% / −38% |
| CloudPhysics 8,000-op window, CBA admitted / worker ms | 4,251 / 3.57 | 3,050 / 1.93 | −28% / −46% |
| CloudPhysics 8,000-op window, Always admitted / worker ms | 4,261 / 3.56 | 4,208 / 3.51 | −1% / −1% |
| CloudPhysics 20,000, read total, Disabled (ms) | 56.7 | 7.0 | −88% |
| CloudPhysics 85,000, read total, Disabled (ms) | 46.6 | 2.4 | −95% |
| BrowseTrace, read p99, Disabled (µs) | 59.8 | 38.8 | −35% |
| BrowseTrace, RecentRate admitted / worker ms | 222 / 0.34 | 547 / 0.67 | +146% / +97% |
| Level benchmark, 0 cached blocks, per-file fence probing (µs, block loads) | 130.7, 4,490 | 16.4, 298 | −87%, −93% |
| Level benchmark, 0 cached blocks, level routing (µs) | 19.2–21.7 | 12.2–13.3 | −36 to −39% |
| Level benchmark, 4 cached blocks (fully cached), all paths (µs) | 4.7–9.5 | 5.8–9.8 | 0 to +22% |
| Range benchmark, all lengths and paths (µs/query) | 40.8–640 | 40.7–677 | within ±6% |
| Workload E scan p99, fence / learned (ms) | 1.66 / 1.71 | 1.55 / 1.63 | −6% / −5% |

**Reading.**

1. *Bloom filters dominate the read-side difference.* Every miss drops from 12–22 µs to under 0.6 µs on all paths, and every read p99 in the mixed, adaptive and trace replays falls by 30–80% for every policy, Disabled included. The trace replays are miss-heavy, so their read totals fall by 85–95%. This is the filter, not the learned index; the write-up must attribute it that way.
2. *The filter has a measurable hit cost when everything is cached.* Segmented hits in the lookup benchmark are 7–10% slower (about 0.9 µs), and in the fully cached level benchmark (4 blocks per table) all four paths are 0–22% slower, up to 1.1 µs. Linear hits are flat. This is the price of probing up to seven bits per candidate block before the block is read; it is small in absolute terms but not zero, and should be stated alongside the miss gains.
3. *CBA is now selective, at no read cost.* Where GitHub's CBA admitted the same records as always-learn (CloudPhysics 8,000: 4,251 vs 4,261), the reviewed CBA admits 28% fewer with 46% less worker time, and its read p99 (38.3 µs) matches Disabled (40.0). On mixed 50% it admits 13% fewer records for 38% less worker time. Always-learn's admissions are unchanged, which confirms the change is in the decision, not the pipeline.
4. *Queue eviction raises admissions under the adaptive policies without a read benefit on BrowseTrace.* RecentRate admits 547 records instead of 222 and spends twice the worker time; its read p99 (42.5 µs) is not better than Disabled (38.8). The fix removes a starvation bug, but on this trace the extra training does not pay. The default policy is unaffected.
5. *Coverage accounting changed.* "Modeled lookups" counts lookups that reach a model. Filter rejections never reach one, so at 5% writes the always-learn coverage reads 7.6% in the reviewed copy against 11.5% on GitHub, although both admit the same records (3,222 vs 3,242). Compare coverage only within a version.
6. *Range and Workload E are unchanged* within noise; the learned-seek-versus-fence-seek conclusion stands either way.
7. *The build-cost calibration is noisy run to run* (segmented 234 vs 413 ns/record between the two halves of the same session), which is the reason cross-run comparisons in the earlier section are flagged as not like-for-like.

**Caveat.** One paired run each, three repeats per cell, warm cache, Windows 11. The direction and size of the filter effect are far outside the noise; the hit-cost and eviction observations are a few percent and would need more repeats before being quoted as precise figures.
