# Bourbon C# implementation units

This .NET 8 project extends the C++ in-memory milestone with a fixed-width SSTable. It requires no third-party packages. The roadmap specifies C++17 on Linux for the independent build. This project runs on Windows and .NET, so its results support the design but do not replace the C++ reproduction. The roadmap's "Implementation status" section maps CS units to roadmap units.

| Unit | Deliverable | Status |
| --- | --- | --- |
| CS01 | Validate a Greedy-PLR model against the actual integer search windows. | Complete |
| CS02 | Compare learned and conventional point reads on immutable records. Preserve tombstones and snapshot visibility. Fall back for repeated keys and inconclusive searches. | Complete in memory |
| CS03 | Evaluate file eligibility, bootstrap and cost-benefit admission from supplied statistics. | Complete as a standalone decision |
| CS04 | Implement fixed-width SSTable serialization, verified block reads and reopen tests. Compare physical ordinals with the conventional reader. | Complete |
| CS05a | Integrate a value log, snapshots and single-table checkpoint publication. Exercise reopen on either side of publication. | Complete |
| CS05b | Add WAL replay, multi-table flush, compaction and process-termination recovery. | Complete |
| CS05c | Verify manifest publication across abrupt termination and device power loss. | Four process-kill cases pass. Device power loss remains unverified. |
| CS06 | Integrate model publication, retirement, bounded background scheduling and per-file statistics. | Complete |
| CS07a | Calibrate build cost and compare fixed-layout full-block paths on identical traces. | Complete |
| CS07b | Add a fence-pointer baseline, verified chunks, and a matched three-path benchmark. | Complete |
| CS07c | Compare against a separate conventional table layout and run mixed-workload admission experiments. | Complete on synthetic traces |
| CS08a | Implement adaptive admission and compare it with controls under steady reads, moving hotspots and write bursts. | Complete on synthetic traces |
| CS08b | Validate on public trace data. | CloudPhysics replay succeeded. Twitter parser has fixture coverage. |
| CS08c | Extend replay length and compare against an independently collected workload. | Complete for an 8,000-operation CloudPhysics window and one BrowseTrace capture. |
| CS09 | Implement learned lower-bound seeks, merged snapshot scans, and a range benchmark. | Complete on synthetic and CloudPhysics-derived keysets. |
| CS10 | Evaluate read-only level models and storage sensitivity. | Complete for warm Windows I/O and three engine-cache capacities. |
| CS11 | Compare the Workload E scan/insert profile on the C# engine. | Complete using the native C# driver. Official Java YCSB binding is outside this run. |

Run the Release checks from this directory:

```text
dotnet run --project Bourbon.csproj -c Release
```

An unrecognized argument prints the list of benchmark flags and exits with code 2. The executable checks empty and singleton tables, extreme unsigned keys, out-of-range queries, repeated versions, tombstones, segment counts and metadata size, and admission thresholds. It also compares 240,048 learned and conventional lookup pairs across four model error bounds. The C++ artifact remains the paper-reproduction reference. Compare C# learned and conventional paths within the same C# engine when evaluating performance.


## SSTable format and checks

Each file has a 24-byte versioned header followed by blocks of 32-byte records and a SHA-256 digest per block. Records use little-endian key, sequence, value pointer and presence tag. The final block can be short. The reader derives physical offsets from record ordinal and block geometry and verifies each full block it loads.

The reopen checks compare every physical ordinal with the written records and compare learned and conventional disk lookups against the in-memory reader. They exercise short final blocks, version runs crossing blocks, empty files, payload corruption, and truncation. Models are rebuilt on request at open. The indexed format (`BOURBON2`) adds a checksummed footer containing block fences and SHA-256 digests for independently verified eight-record chunks. The current format (`BOURBON3`) also stores one Bloom filter per block in that footer: 10 bits per key, 7 probes, at least 64 bits per block. Before any block is loaded, both the learned and the conventional path consult the filters of every block that exact fence routing could visit, and return a definitive miss if all of them reject the key. `TableStats.FilterRejections` counts those lookups. The checks confirm zero false negatives over 4,096 stored keys and a false-positive rate under 5%. Formats 1 and 2 remain readable, and format 2 can still be written with `Sstable.Write(..., format: 2)`. The C++ build reads and writes the same bytes (see `../bourbon/README.md`).


## Value log and checkpoint publication

CheckpointStore is a single-writer prototype. A commit assigns one sequence to the batch, with the final mutation per key taking precedence. It appends values, flushes the log, writes and flushes a new immutable SSTable, and publishes its identifier by replacing a same-directory CURRENT file. Reopen follows CURRENT. Snapshots retain historical entries and value addresses across checkpoints.

Verification injects exceptions immediately before and after publication and checks the visible state after reopening. It also checks old snapshots, tombstones, empty values, repeated keys in a batch, and value-log checksum errors. These are exception-injection and reopen checks. Process-kill and filesystem power-loss behavior still need validation. Each commit rewrites a single full table. Older tables and unreferenced log bytes are retained, and the multi-table engine below provides WAL replay, flush and compaction.


## WAL-backed multi-table engine

LsmStore appends values before flushing a checksummed WAL batch. It searches the memtable followed by SSTables in newest-to-oldest order. Flush publishes a new table through a versioned manifest, and full compaction publishes one merged table while preserving all historical sequences and tombstones. Replay skips batches covered by the manifest, trims an incomplete trailing frame, and rejects a complete frame with a bad checksum.

The checks terminate a separate process after a WAL commit acknowledgement and verify the value on reopen before any table flush. They also exercise replay across flush and compaction, incomplete WAL frames and checksum corruption. This is a single-writer prototype with synchronous flush/compaction and retained WAL, value-log and obsolete SSTable files. Forced process termination validates that recovery path. Power-loss guarantees for manifest replacement still require filesystem-specific testing.


## Background learning

The multi-table store opens conventional readers and sends newly published SSTables to one bounded background worker. Learning modes are disabled, always-learn, and cost-benefit. The default eligibility wait is 50 ms. Eligible cost-benefit candidates are ordered by estimated net savings. Each worker trains through an independent reader and attaches the validated model only while the target table remains live. Compaction removes queued retired tables, and shutdown cancels and joins the worker.

Each table counts and times positive and negative lookups by path. Model-path totals include the cost of any conventional fallback. `ModelFallbacks` and `ModelFallbackNs` count the model lookups whose window had no exact match and record their full elapsed time, giving the fallback rate and cost the roadmap asks for. A trained table whose model fails validation, for example because of repeated user keys, counts toward `ValidationFailures` rather than the discard count and stays on the conventional path.

The cost-benefit analyzer scores each lookup kind on its own. The predicted count for hits and for misses is the level's mean per retired file, scaled by file size. A kind with no predicted lookups contributes nothing. A kind with predicted lookups contributes count × (baseline − modeled) once both costs have been observed. If neither kind can be estimated, the bootstrap policy trains the file. Same-level history is a sliding window over the last 64 retired files that outlived the eligibility wait (`ModelScheduler.HistoryWindow`); files that retire sooner are excluded, as in the paper. The prototype has one logical table tier, so there is one history. When the queue is full, a new table replaces the deferred adaptive candidate with the lowest estimated net benefit rather than being dropped; `LearningQueue` reports evictions and deferrals, and evictions are also counted in `Dropped`. The default 500 ns per record is a configurable placeholder and needs calibration before benchmark runs.

The scheduler checks exercise queue saturation, baseline reads during the wait, retirement and cancellation, bootstrap publication, disabled mode, and separate lookup counters. The remaining benchmark work includes measuring instrumentation overhead and adding controlled full-block versus partial-read experiments.


## Full-block benchmark

The historical lookup-benchmark.csv predates the fence index and the Bloom filters. It contains 80 observations across two synthetic datasets, two workloads, four path/instrumentation settings, and five paired repeats with rotated order. Each image has 20,000 records in 64-record blocks. Each workload repeats a fixed 384-query trace, with seed 507 and PLR error bound 8. Both paths read and verify full blocks from the same warmed image. The run used Windows 11 build 22631, .NET 8.0.23 x64, and 12 visible logical CPUs. CPU affinity and cache residency were not independently controlled.

| Dataset | Trace | Conventional µs/query | Learned µs/query | Relative elapsed |
| --- | --- | ---: | ---: | --- |
| Linear | Hits | 258.81 | 33.46 | 7.74× faster |
| Segmented | Hits | 215.09 | 27.54 | 7.81× faster |
| Linear | Misses | 232.18 | 266.46 | 14.8% slower |
| Segmented | Misses | 217.05 | 249.47 | 14.9% slower |

Values are medians of per-run means. The instrumentation switch was wired incorrectly in this historical run, so all observations collected statistics regardless of the CSV label. Use the rerun below for the three-path comparison.

The learned hit path avoids much of the conventional prototype's record-level binary search, which can read and verify several blocks. This baseline is weaker than a fence-pointer block index such as the one used in the paper. Misses pay for the prediction window and then fall back to conventional search. Treat these results as prototype measurements and complete the stronger baseline before comparing to published speedups.

Model build cost was estimated by subtracting conventional open time from model-enabled open time. The median was about 1,017 ns/record on linear data and 487 ns/record on segmented data. These figures include loading and verifying blocks, training, and model validation. The scheduler accepts the estimate as an input. Its default remains a placeholder for mixed-workload runs.


## Matched fence and chunk benchmark

Run `dotnet run -c Release -- --benchmark fence-chunk-benchmark.csv` in this directory, and `--benchmark-format2 fence-chunk-format2-benchmark.csv` for the matched control on a format-2 image without Bloom filters. Each CSV contains 140 results: two datasets, two workloads, three fixed-layout paths at two instrumentation settings plus the compressed control, and five repeats. Geometry, seed and trace lengths match the historical run. All three fixed-layout paths share one SSTable image. Conventional and learned full-block reads verify the block digest. The chunk path verifies each requested span against the loaded footer and uses conventional fence routing on a miss. The two runs below were taken back to back (12:30 on 2026-11-27) so the only difference between the columns of each pair is the filter.

| Dataset | Trace | Fence full µs/query (no filter → filter) | Learned full (no filter → filter) | Learned chunk (no filter → filter) |
| --- | --- | ---: | ---: | ---: |
| Linear | Hits | 13.08 → 13.42 | 13.99 → 14.50 | 9.89 → 10.25 |
| Segmented | Hits | 12.08 → 12.31 | 14.46 → 13.03 | 8.81 → 8.71 |
| Linear | Misses | 13.89 → 0.31 | 15.80 → 0.31 | 23.69 → 0.31 |
| Segmented | Misses | 11.80 → 0.24 | 13.53 → 0.24 | 20.16 → 0.31 |

Values are medians of per-run means with per-table statistics disabled. Without filters, chunk hits improve on the fence baseline by about 25%, while misses pay for the chunk search and then the conventional fallback, which is the 15–75% miss penalty the earlier runs reported. With filters, a miss on any path costs the fence lookup and a filter probe and never loads a block, so the miss columns no longer distinguish the paths; the hit columns are unchanged within about half a microsecond, which is the filter probe. The filters add 25 KB to the 733 KB image (10 bits per record). The build estimates in this run were about 330 ns/record for linear and 365 ns/record for segmented keys. Earlier runs on this machine reported 852 and 573 ns/record, so absolute numbers should only be compared within a run.


## Four-path layout comparison

The compressed control rows are written by the same `--benchmark` run (the `compressed-fence` path in `fence-chunk-benchmark.csv`; the earlier separate `layout-benchmark.csv` is kept under `results-previous/`). The control uses Brotli-compressed blocks, fence routing, a per-block Bloom filter (format `BOURCMP2`) and checksums for both its routing metadata and decoded block payloads. It serves as a C# layout control. The timed traces verify results across all four paths before collecting measurements.

| Synthetic trace | Compressed fence µs/query | Fixed fence µs/query | Learned full µs/query | Learned chunk µs/query |
| --- | ---: | ---: | ---: | ---: |
| Linear hits | 19.64 | 13.42 | 14.50 | 10.25 |
| Segmented hits | 18.53 | 12.31 | 13.03 | 8.71 |
| Linear misses | 0.34 | 0.31 | 0.31 | 0.31 |
| Segmented misses | 0.31 | 0.24 | 0.24 | 0.31 |

These are medians of five per-run means with statistics disabled, from the format-3 run above. The compressed image was about 133 KB versus 758 KB for the indexed fixed-width image; both include 25 KB of filters. The result depends on the synthetic data's compressibility and the chosen codec. Verified chunks were fastest on hits. Misses are settled by the filters on every layout.

## Mixed-workload admission comparison

Run `dotnet run -c Release -- --mixed mixed-benchmark.csv`. Each trial starts from four 256-record SSTables and replays 2,400 foreground operations at either 5% or 50% writes. Modes share the request seed and flush/compaction cadence. The order rotates across five repeats. Offline learning builds only the starting tables during open. Online learning uses a 50 ms wait. The CBA used a prototype estimate selected before this run of 850 ns per record from the earlier calibration, and all learned reads used the full-block path. Every foreground read is checked against the expected value.

| Writes | Policy | Foreground elapsed ms | Read p99 µs | Write p99 µs | Worker elapsed ms | Model-path coverage |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 5% | Disabled | 248.40 | 37.40 | 1906.20 | 0 | 0% |
| 5% | Offline | 261.90 | 44.40 | 1880.50 | 0 | 31.26% |
| 5% | Always | 251.48 | 40.10 | 2019.40 | 1.87 | 7.57% |
| 5% | Cost-benefit | 261.35 | 41.00 | 1795.90 | 0.77 | 7.57% |
| 50% | Disabled | 1145.61 | 40.80 | 1728.30 | 0 | 0% |
| 50% | Offline | 1118.48 | 48.30 | 1721.50 | 0 | 30.53% |
| 50% | Always | 1139.10 | 45.60 | 1689.30 | 3.77 | 26.00% |
| 50% | Cost-benefit | 1113.90 | 45.30 | 1643.70 | 1.10 | 26.00% |

Each column is a median across five repeats, from the rerun on format-3 images with per-kind cost-benefit scoring (`results-previous/` holds the earlier run). Worker elapsed time covers completed training attempts measured during the workload. It can include I/O and scheduling and excludes offline training, which is reflected in the open time in the CSV. Foreground elapsed includes synchronous flush and compaction. CBA reached the same model-path coverage as always-learn with about 59% less worker elapsed time at 5% writes and about 71% less at 50%, at essentially the same foreground duration and read p99. Read p99 fell for every mode including the disabled control, because the Bloom filters serve both lookup paths. The 850 ns per-record estimate was kept from the earlier calibration for comparability; the rerun's calibration was about 360 ns per record. These short synthetic trials characterize the C# prototype and its single-tier admission policy.



## Adaptive admission

Run `dotnet run -c Release -- --adaptive adaptive-benchmark.csv`. Five rotated repeats compare disabled, always-learn, cost-benefit, recent-rate, residual-lifetime, and combined adaptive policies. Each trial has one learner and a shared cap of 1,280 admitted training records, including attempts that fail to publish. The cap is a proxy for training work. Worker elapsed time is reported separately from the cap. The scheduler uses the same 50 ms initial wait and 850 ns per-record estimate across online policies.

Recent demand uses a 40 ms exponential decay of per-file positive and negative lookups. Estimated rates are multiplied by positive and negative per-lookup savings and a remaining-life estimate, then compared with estimated build cost. The initial savings estimates are 5 µs for positive lookups and zero for negatives, with observed same-tier model history used when available. The residual estimator averages remaining life over up to 64 retired files whose lifetimes exceeded the candidate's age, using an 80 ms fallback. The recent-rate-only policy uses a constant 80 ms horizon. The lifetime-only policy uses cumulative read rate. Adaptive candidates with insufficient benefit stay queued for re-evaluation.

Each trace runs 2,400 operations. Steady uses 5% writes and uniform keys. Moving-hotspot uses 5% writes, with 85% of reads directed to a 256-key band that changes every 600 operations. Write-burst uses 50% writes in the middle third and 5% elsewhere. Each policy replays the same requests within each scenario. All 90 trials stayed within the budget and reported zero learner I/O failures.

| Scenario | Policy | Foreground ms | Read p99 µs | Worker elapsed ms | Read-time saved per worker ms |
| --- | --- | ---: | ---: | ---: | ---: |
| Steady | Cost-benefit | 257.74 | 41.90 | 0.73 | -0.44 |
| Steady | Recent rate | 257.40 | 40.10 | 0.77 | -0.30 |
| Steady | Combined | 246.68 | 39.60 | 0.64 | -0.60 |
| Moving hotspot | Cost-benefit | 259.64 | 41.40 | 0.71 | -1.26 |
| Moving hotspot | Recent rate | 255.81 | 41.40 | 0.69 | -0.45 |
| Moving hotspot | Combined | 262.08 | 41.00 | 0.61 | -0.32 |
| Write burst | Cost-benefit | 560.90 | 41.00 | 0.65 | -0.00 |
| Write burst | Recent rate | 566.62 | 43.30 | 0.57 | -0.39 |
| Write burst | Combined | 568.33 | 43.70 | 0.63 | -0.74 |

Columns are medians from the rerun. The final column uses paired differences against disabled mode for total read time, divided by worker elapsed time in the same repeat. Negative values indicate extra read time. The CSV includes the controls and both ablations. With the Bloom filters in place, every policy's read p99 sits within about 2 µs of the disabled control, and no policy recovered more read time than it spent training in any scenario. The combined policy used the least worker time in the steady and moving-hotspot scenarios, and recent rate the least under the write burst. The trials provide no consistent reason to switch the default.

### Production-trace replay

Run `dotnet run -c Release -- --adaptive-twitter path-to-cluster052.csv twitter-results.csv` with the uncompressed [Twitter cluster052 sample](https://github.com/twitter/cache-trace/blob/master/samples/2020Mar/cluster052). The replay preserves supported operation order, assigns integer IDs in first-seen order, uses the first 1,024 distinct supported keys as prefilled values, and replays the next 2,400 get, gets, set and delete requests after that warmup. It uses fixed values and runs requests as fast as the store permits. Source timestamps, value sizes, TTLs and unsupported cache operations are outside this replay projection. The importer passed a 30-trial generated-fixture smoke test. The actual sample could not be retrieved in this session, so the reported measurements use synthetic data.


### CloudPhysics validation

The source is libCacheSim's [CloudPhysics I/O sample](https://github.com/cacheMon/libCacheSim/blob/develop/data/cloudPhysicsIO.csv), Git blob `fd9dd5905a58ed7d2a12bd2fb0bcefd4928d07cb`. Replay keeps the original logical block address as the key and maps SCSI READ(10) and WRITE(10) to point reads and puts. The first 1,024 distinct addresses in each window form a prefilled database. The following 2,400 supported operations run in order against the same six policies and 1,280-record budget used for synthetic runs. Request sizes and arrival times are outside this projection. Both windows are drawn from one trace. [T10 SCSI operation codes](https://t10.t10.org/lists/op-num.htm)

To reproduce with the uncompressed source CSV, run:

```text
dotnet run -c Release -- --adaptive-cloud cloudPhysicsIO.csv 20000 cloudphysics-20000-benchmark.csv
dotnet run -c Release -- --adaptive-cloud cloudPhysicsIO.csv 85000 cloudphysics-85000-benchmark.csv
```

Offsets count source rows after the header. Row selection was based on having both reads and writes, before running policy comparisons. Each trial verifies lookup results against a reference map. The replay is a point-key projection of the production trace, with synthetic values and a single starting block address per I/O.

| Window offset | Policy | Foreground ms | Read p99 µs | Worker elapsed ms | Admitted records |
| ---: | --- | ---: | ---: | ---: | ---: |
| 20,000 | Disabled | 907.62 | 30.80 | 0 | 0 |
| 20,000 | Cost-benefit | 901.05 | 32.60 | 1.17 | 1,223 |
| 20,000 | Recent rate | 900.45 | 32.90 | 0.39 | 144 |
| 20,000 | Combined | 911.03 | 28.40 | 0.48 | 171 |
| 85,000 | Disabled | 889.32 | 25.50 | 0 | 0 |
| 85,000 | Cost-benefit | 855.23 | 24.80 | 1.17 | 1,244 |
| 85,000 | Recent rate | 858.96 | 24.10 | 0 | 0 |
| 85,000 | Combined | 858.84 | 24.30 | 0 | 0 |

Values are medians of five repeats. The rerun replayed the pre-cut windows in `../work/`, so the offset argument was 0 and the CSV scenario column reads `cloudphysics-0`; the rows are the same as in the original extraction. Across the 60 trials, the first window replayed 1,442 reads and 958 writes per trial. The second replayed 1,483 reads and 917 writes. All verified reads passed, and no worker I/O failures were reported. Recent rate used about a third of CBA's training time in the first window at a similar read p99. In the second window, median admission was zero for each adaptive variant. Treat any latency differences there in light of low or absent model use and variation between runs. These sample windows give evidence about admission selectivity. They leave full-trace and independent-workload generalization open.


### Extended and independent trace replay

The longer CloudPhysics window starts at source row offset 27,000, disjoint from the two exploratory windows above. It replays 8,000 operations after the same 1,024-key warmup. The independent workload uses the [BrowseTrace news-aggregation capture](https://github.com/landigf/BrowseTrace/blob/29b395aeae670786725e02b7d97ba675b10e2012/data/release-v3/scraping/news-aggregation-1/cache_trace.csv). This is a recorded scripted browsing workload. The requests are observed, while cache fills are generated by the benchmark.

BrowseTrace prefills the first 128 distinct cache keys and replays the remaining 3,523 requests in file order. It adds a put immediately after the first miss for each of the 228 newly seen keys. The replay maps keys to first-seen integer IDs, uses fixed values, and models a cache without eviction. It preserves key equality and request order. It does not preserve URL sort order, object sizes, or arrival timing. Both workloads compare the same six learning policies over five rotated repeats and scale the cap to 1,280 training records per 2,400 replay operations.

```text
dotnet run -c Release -- --adaptive-cloud cloudPhysicsIO.csv 27000 cloudphysics-27000-long-benchmark.csv 8000
dotnet run -c Release -- --adaptive-browse cache_trace.csv browsetrace-news-benchmark.csv
```

The BrowseTrace source file SHA-256 was `d3d0c82384e2881797fdfa79cebbdb9c76b3bf5b97108edc4f9b9fbdbbd6cf7a`. Each CSV includes the applied training cap, read and write p99, total read time, foreground elapsed time, model-path coverage, and worker elapsed time. Worker elapsed time still includes I/O and scheduling.

On BrowseTrace, median read p99 was 41.4 µs for the combined policy, 42.3 µs for CBA and 39.9 µs with learning disabled, with median foreground durations of 411.6 ms, 401.7 ms and 414.7 ms. The earlier run had shown a lower tail for the combined policy; after the filter and admission changes the policies are within about 3 µs of each other at p99, so that effect did not persist. Queue eviction let recent-rate admit 547 records (previously 222) and always-learn 1,192 (previously 856) within the same cap.

On the longer CloudPhysics replay, each trial ran 5,848 reads and 2,152 writes. Per-kind scoring made CBA selective here: it admitted a median of 3,050 records in 1.79 ms of worker time, where always-learn admitted 4,208 in 3.54 ms (in the earlier run CBA matched always-learn). The median admission for all three adaptive variants was zero. Learning disabled recorded 38.0 µs read p99, versus 36.5 µs for CBA and 38.5 µs for the combined policy. These results support keeping the existing default for the prototype and reporting disabled learning as an explicit control. Neither capture establishes a consistent improvement in foreground elapsed time. All 60 extended trials passed their lookup checks and stayed within their workload-specific budget.


## Learned range seeks

`LsmStore.Scan(start, limit, snapshot, useModel)` returns visible key-value pairs in key order starting at the first key at or above `start`. It merges ordered memtable and SSTable records, resolves the newest visible version, and suppresses deletes. A learned SSTable seek verifies the lower bound at the edges of its prediction window and uses the fence index if the window cannot prove the bound. Both paths skip SSTables whose last key is below the seek and use the same verified full-block reader for the subsequent iteration.

The checks cover gaps, record and block boundaries, the largest unsigned key, limits, and versions across the memtable and multiple SSTables before and after flush, compaction, and reopen.

Run `dotnet run -c Release -- --range-benchmark range-benchmark.csv`. Each synthetic dataset has four SSTables and 12,000 values. The paired modes use the same 256 seek keys, split evenly between stored keys and gaps, with query lengths of 1, 10 and 100. Both modes return actual values through the value log. All benchmark queries are validated against the sorted source data before timing.

| Trace | Returned rows | Fence µs/query | Learned µs/query |
| --- | ---: | ---: | ---: |
| Linear | 1 | 45.48 | 46.75 |
| Linear | 10 | 111.60 | 121.67 |
| Linear | 100 | 652.51 | 653.56 |
| Segmented | 1 | 41.49 | 43.89 |
| Segmented | 10 | 96.73 | 97.97 |
| Segmented | 100 | 635.41 | 637.02 |

Values are medians of five per-run means. The full-block learned seek did not show a consistent improvement on these files. The optional flag exposes both paths for comparison. The following benchmarks extend the range and scan/insert evaluation.


## Level routing and storage sensitivity

Read-only level mode builds one model over the concatenated key ordinals of nonoverlapping SSTables. Candidate predictions are checked against exact file bounds. Spanning windows and gaps use the exact level fence lookup. Duplicate keys, overlapping ranges, or unflushed WAL records disable the level model. Read-only level mode rejects commits, flushes and compactions. It preserves the normal store's open and recovery behavior.

The point benchmark verifies 512 mixed hits and misses over 16 disjoint tables. Each mode is warmed on the same trace before timing. It compares conventional per-file probes, learned per-file probes, exact level routing followed by learned file lookup, and level-model routing followed by the same file lookup. Engine cache capacities of zero, one and four blocks per file represent no reuse, partial cache and full cache for this image.

| Engine cache blocks per file | Per-file fence µs/query | File model µs/query | Exact level route µs/query | Learned level route µs/query |
| ---: | ---: | ---: | ---: | ---: |
| 0 | 16.56 | 16.89 | 12.60 | 13.10 |
| 1 | 14.87 | 14.77 | 11.25 | 10.95 |
| 4 | 9.25 | 9.24 | 5.92 | 5.92 |

These are medians of five per-run means on format-3 images. Without the engine cache, both level routes caused a median of 274 full-block loads per trace, compared with 298 for per-file fence probes. Before the Bloom filters, those figures were 558 and 4,490: per-file probing loaded a block from most of the 16 tables for every key, and the filters now reject nearly all of those negative probes without a load. That removed most of the gap between per-file probing and level routing (128 µs versus 20 µs in the earlier run; 16.6 µs versus 12.6 µs now). With four cached blocks, all timed conditions registered zero SSTable block loads through the file API. This measures engine-cache sensitivity on an already warmed host. It does not measure physical drive reads or cold-cache latency. Exact routing still gives the lower latency, and the learned level model did not consistently beat the exact route.

## CloudPhysics range and Workload E profile

The range replay uses 9,315 distinct block addresses from 10,000 CloudPhysics source rows beginning at offset 27,000, with generated four-byte values and seek starts. Fence/learned median microseconds per query were 46.55/47.92 for one row, 115.59/113.03 for ten, and 654.94/678.28 for 100. The recorded data supplies the key distribution. The scan requests are generated.

The independent C# Workload E driver follows the 95% scan and 5% insert mix, Zipfian access ranks, 1 KB values and uniform scan lengths from one through 100. A deterministic key permutation scatters insertion order. Each of five paired repeats runs 380 scans and 20 inserts from an identical initial image and checks every returned row. Measured scan p99 was 1.63 ms for fence seek and 1.58 ms for learned seek. Median foreground duration was 317.44 ms and 328.70 ms, respectively. These are C# workload-profile measurements. The official Java client, its exact key distribution, and its language binding are outside the comparison. [YCSB Workload E configuration](https://raw.githubusercontent.com/brianfrankcooper/YCSB/master/workloads/workloade)

```text
dotnet run -c Release -- --completion-benchmark .
dotnet run -c Release -- --range-cloud cloudPhysicsIO.csv range-cloudphysics-benchmark.csv 27000 10000
```

## Publication recovery

The test runner kills separate writers at four boundaries: immediately before and after manifest replacement for both flush and compaction. Reopen checks the expected table count, WAL replay, visible values, and historical snapshots. This adds real process-termination coverage to the existing WAL crash and checkpoint exception checks. The host remains powered on throughout these tests. Filesystem or drive power-loss guarantees, durability under host failure, and the original C++ artifact reproduction remain separate validation tasks.
