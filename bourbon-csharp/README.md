# Bourbon C# implementation units

This .NET 8 project extends the C++ in-memory milestone with a fixed-width SSTable. It requires no third-party packages.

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

The executable checks empty and singleton tables, extreme unsigned keys, out-of-range queries, repeated versions, tombstones and admission thresholds. It also compares 240,048 learned and conventional lookup pairs across four model error bounds. The C++ artifact remains the paper-reproduction reference. Compare C# learned and conventional paths within the same C# engine when evaluating performance.


## SSTable format and checks

Each file has a 24-byte versioned header followed by blocks of 32-byte records and a SHA-256 digest per block. Records use little-endian key, sequence, value pointer and presence tag. The final block can be short. The reader derives physical offsets from record ordinal and block geometry and verifies each full block it loads.

The reopen checks compare every physical ordinal with the written records and compare learned and conventional disk lookups against the in-memory reader. They exercise short final blocks, version runs crossing blocks, empty files, payload corruption, and truncation. Models are rebuilt on request at open. The indexed format adds a checksummed footer containing block fences and SHA-256 digests for independently verified eight-record chunks. The previous format remains readable through its original full-block path.


## Value log and checkpoint publication

CheckpointStore is a single-writer prototype. A commit assigns one sequence to the batch, with the final mutation per key taking precedence. It appends values, flushes the log, writes and flushes a new immutable SSTable, and publishes its identifier by replacing a same-directory CURRENT file. Reopen follows CURRENT. Snapshots retain historical entries and value addresses across checkpoints.

Verification injects exceptions immediately before and after publication and checks the visible state after reopening. It also checks old snapshots, tombstones, empty values, repeated keys in a batch, and value-log checksum errors. These are exception-injection and reopen checks. Process-kill and filesystem power-loss behavior still need validation. Each commit rewrites a single full table. Older tables and unreferenced log bytes are retained, and the multi-table engine below provides WAL replay, flush and compaction.


## WAL-backed multi-table engine

LsmStore appends values before flushing a checksummed WAL batch. It searches the memtable followed by SSTables in newest-to-oldest order. Flush publishes a new table through a versioned manifest, and full compaction publishes one merged table while preserving all historical sequences and tombstones. Replay skips batches covered by the manifest, trims an incomplete trailing frame, and rejects a complete frame with a bad checksum.

The checks terminate a separate process after a WAL commit acknowledgement and verify the value on reopen before any table flush. They also exercise replay across flush and compaction, incomplete WAL frames and checksum corruption. This is a single-writer prototype with synchronous flush/compaction and retained WAL, value-log and obsolete SSTable files. Forced process termination validates that recovery path. Power-loss guarantees for manifest replacement still require filesystem-specific testing.


## Background learning

The multi-table store opens conventional readers and sends newly published SSTables to one bounded background worker. Learning modes are disabled, always-learn, and cost-benefit. The default eligibility wait is 50 ms. Eligible cost-benefit candidates are ordered by estimated net savings. Each worker trains through an independent reader and attaches the validated model only while the target table remains live. Compaction removes queued retired tables, and shutdown cancels and joins the worker.

Each table counts and times positive and negative lookups by path. Model-path totals include the cost of any conventional fallback. The prototype uses a single pool of retired-file history because it has one logical table tier. Missing observations use the existing bootstrap policy. The default 500 ns per record is a configurable placeholder and needs calibration before benchmark runs.

The scheduler checks exercise queue saturation, baseline reads during the wait, retirement and cancellation, bootstrap publication, disabled mode, and separate lookup counters. The remaining benchmark work includes measuring instrumentation overhead and adding controlled full-block versus partial-read experiments.


## Full-block benchmark

The historical lookup-benchmark.csv contains 80 observations across two synthetic datasets, two workloads, four path/instrumentation settings, and five paired repeats with rotated order. Each image has 20,000 records in 64-record blocks. Each workload repeats a fixed 384-query trace, with seed 507 and PLR error bound 8. Both paths read and verify full blocks from the same warmed image. The run used Windows 11 build 22631, .NET 8.0.23 x64, and 12 visible logical CPUs. CPU affinity and cache residency were not independently controlled.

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

Run `dotnet run -c Release -- --benchmark fence-chunk-benchmark.csv` in this directory. The CSV contains 120 results: two datasets, two workloads, three paths, two instrumentation settings, and five repeats. Geometry, seed and trace lengths match the historical run. All three paths share the same indexed SSTable image. Conventional and learned full-block reads verify the block digest. The chunk path verifies each requested span against the loaded footer and uses conventional fence routing on a miss.

| Dataset | Trace | Fence full µs/query | Learned full µs/query | Learned chunk µs/query |
| --- | --- | ---: | ---: | ---: |
| Linear | Hits | 27.93 | 31.46 | 22.03 |
| Segmented | Hits | 30.13 | 26.56 | 16.78 |
| Linear | Misses | 23.36 | 24.19 | 41.22 |
| Segmented | Misses | 22.82 | 28.53 | 38.10 |

Values are medians of per-run means with per-table statistics disabled. Chunk hits improved over the fence baseline, while misses incurred both chunk search and a conventional fallback. The latest build estimates were 852 ns/record for linear and 573 ns/record for segmented keys. This isolates routing and read granularity within the indexed fixed-width layout. The following section adds both comparisons on synthetic traces.


## Four-path layout comparison

Run `dotnet run -c Release -- --benchmark layout-benchmark.csv`. The compressed control uses Brotli-compressed blocks, fence routing and checksums for both its routing metadata and decoded block payloads. It serves as a C# layout control. The timed traces verify results across all four paths before collecting measurements.

| Synthetic trace | Compressed fence µs/query | Fixed fence µs/query | Learned full µs/query | Learned chunk µs/query |
| --- | ---: | ---: | ---: | ---: |
| Linear hits | 20.37 | 13.09 | 14.49 | 9.82 |
| Segmented hits | 18.48 | 12.10 | 13.64 | 8.63 |
| Linear misses | 18.81 | 12.23 | 13.99 | 20.58 |
| Segmented misses | 18.34 | 12.05 | 13.70 | 20.51 |

These are medians of five per-run means with statistics disabled. The compressed image was about 108 KB versus 733 KB for the indexed fixed-width image. The result depends on the synthetic data's compressibility and the chosen codec. Fixed fence routing was fastest on misses. Verified chunks were fastest on hits.

## Mixed-workload admission comparison

Run `dotnet run -c Release -- --mixed mixed-benchmark.csv`. Each trial starts from four 256-record SSTables and replays 2,400 foreground operations at either 5% or 50% writes. Modes share the request seed and flush/compaction cadence. The order rotates across five repeats. Offline learning builds only the starting tables during open. Online learning uses a 50 ms wait. The CBA used a prototype estimate selected before this run of 850 ns per record from the earlier calibration, and all learned reads used the full-block path. Every foreground read is checked against the expected value.

| Writes | Policy | Foreground elapsed ms | Read p99 µs | Write p99 µs | Worker elapsed ms | Model-path coverage |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 5% | Disabled | 266.38 | 81.80 | 2022.90 | 0 | 0% |
| 5% | Offline | 257.05 | 102.80 | 1592.10 | 0 | 31.26% |
| 5% | Always | 240.80 | 77.60 | 1585.20 | 6.09 | 8.85% |
| 5% | Cost-benefit | 259.58 | 89.80 | 1867.20 | 3.28 | 9.44% |
| 50% | Disabled | 1159.57 | 93.60 | 1787.20 | 0 | 0% |
| 50% | Offline | 1194.20 | 110.80 | 1757.80 | 0 | 30.53% |
| 50% | Always | 1177.79 | 104.10 | 1767.50 | 9.42 | 26.00% |
| 50% | Cost-benefit | 1177.88 | 112.90 | 1755.20 | 4.19 | 26.00% |

Each column is a median across five repeats. Worker elapsed time covers completed training attempts measured during the workload. It can include I/O and scheduling and excludes offline training, which is reflected in the open time in the CSV. Foreground elapsed includes synchronous flush and compaction. At 50% writes, CBA spent about 56% less worker elapsed time than always-learn at essentially the same foreground duration, with a higher observed read p99. These short synthetic trials characterize the C# prototype and its single-tier admission policy.



## Adaptive admission

Run `dotnet run -c Release -- --adaptive adaptive-benchmark.csv`. Five rotated repeats compare disabled, always-learn, cost-benefit, recent-rate, residual-lifetime, and combined adaptive policies. Each trial has one learner and a shared cap of 1,280 admitted training records, including attempts that fail to publish. The cap is a proxy for training work. Worker elapsed time is reported separately from the cap. The scheduler uses the same 50 ms initial wait and 850 ns per-record estimate across online policies.

Recent demand uses a 40 ms exponential decay of per-file positive and negative lookups. Estimated rates are multiplied by positive and negative per-lookup savings and a remaining-life estimate, then compared with estimated build cost. The initial savings estimates are 5 µs for positive lookups and zero for negatives, with observed same-tier model history used when available. The residual estimator averages remaining life over up to 64 retired files whose lifetimes exceeded the candidate's age, using an 80 ms fallback. The recent-rate-only policy uses a constant 80 ms horizon. The lifetime-only policy uses cumulative read rate. Adaptive candidates with insufficient benefit stay queued for re-evaluation.

Each trace runs 2,400 operations. Steady uses 5% writes and uniform keys. Moving-hotspot uses 5% writes, with 85% of reads directed to a 256-key band that changes every 600 operations. Write-burst uses 50% writes in the middle third and 5% elsewhere. Each policy replays the same requests within each scenario. All 90 trials stayed within the budget and reported zero learner I/O failures.

| Scenario | Policy | Foreground ms | Read p99 µs | Worker elapsed ms | Read-time saved per worker ms |
| --- | --- | ---: | ---: | ---: | ---: |
| Steady | Cost-benefit | 243.48 | 85.80 | 2.36 | -2.17 |
| Steady | Recent rate | 244.69 | 72.90 | 1.92 | -1.29 |
| Steady | Combined | 240.46 | 79.80 | 2.39 | -1.59 |
| Moving hotspot | Cost-benefit | 260.15 | 87.60 | 2.81 | -0.43 |
| Moving hotspot | Recent rate | 242.51 | 87.00 | 1.54 | 0.95 |
| Moving hotspot | Combined | 252.00 | 89.80 | 1.58 | -0.94 |
| Write burst | Cost-benefit | 572.24 | 86.10 | 3.39 | -1.52 |
| Write burst | Recent rate | 560.76 | 76.40 | 2.61 | -1.45 |
| Write burst | Combined | 571.83 | 81.80 | 2.75 | -1.26 |

Columns are medians. The final column uses paired differences against disabled mode for total read time, divided by worker elapsed time in the same repeat. Negative values indicate extra read time. The CSV includes the controls and both ablations. Recent rate alone gave the best observed moving-hotspot read efficiency among these three policies. The combined policy used less worker time than CBA in that scenario, with higher read p99 and lower paired read efficiency. The trials provide no consistent reason to switch the default.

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
| 20,000 | Disabled | 927.12 | 124.90 | 0 | 0 |
| 20,000 | Cost-benefit | 935.30 | 125.30 | 3.67 | 1,265 |
| 20,000 | Recent rate | 930.18 | 119.70 | 1.11 | 144 |
| 20,000 | Combined | 925.45 | 124.10 | 1.71 | 171 |
| 85,000 | Disabled | 884.56 | 74.50 | 0 | 0 |
| 85,000 | Cost-benefit | 890.52 | 89.50 | 3.41 | 1,244 |
| 85,000 | Recent rate | 880.80 | 77.70 | 0 | 0 |
| 85,000 | Combined | 864.66 | 71.60 | 0 | 0 |

Values are medians of five repeats. Across the 60 trials, the first window replayed 1,442 reads and 958 writes per trial. The second replayed 1,483 reads and 917 writes. All verified reads passed, and no worker I/O failures were reported. Recent rate reduced training time and read p99 relative to CBA in the first window. In the second window, median admission was zero for each adaptive variant. Treat any latency differences there in light of low or absent model use and variation between runs. These sample windows give evidence about admission selectivity. They leave full-trace and independent-workload generalization open.


### Extended and independent trace replay

The longer CloudPhysics window starts at source row offset 27,000, disjoint from the two exploratory windows above. It replays 8,000 operations after the same 1,024-key warmup. The independent workload uses the [BrowseTrace news-aggregation capture](https://github.com/landigf/BrowseTrace/blob/29b395aeae670786725e02b7d97ba675b10e2012/data/release-v3/scraping/news-aggregation-1/cache_trace.csv). This is a recorded scripted browsing workload. The requests are observed, while cache fills are generated by the benchmark.

BrowseTrace prefills the first 128 distinct cache keys and replays the remaining 3,523 requests in file order. It adds a put immediately after the first miss for each of the 228 newly seen keys. The replay maps keys to first-seen integer IDs, uses fixed values, and models a cache without eviction. It preserves key equality and request order. It does not preserve URL sort order, object sizes, or arrival timing. Both workloads compare the same six learning policies over five rotated repeats and scale the cap to 1,280 training records per 2,400 replay operations.

```text
dotnet run -c Release -- --adaptive-cloud cloudPhysicsIO.csv 27000 cloudphysics-27000-long-benchmark.csv 8000
dotnet run -c Release -- --adaptive-browse cache_trace.csv browsetrace-news-benchmark.csv
```

The BrowseTrace source file SHA-256 was `d3d0c82384e2881797fdfa79cebbdb9c76b3bf5b97108edc4f9b9fbdbbd6cf7a`. Each CSV includes the applied training cap, read and write p99, total read time, foreground elapsed time, model-path coverage, and worker elapsed time. Worker elapsed time still includes I/O and scheduling.

On BrowseTrace, the combined policy recorded a median read p99 of 55.6 µs, compared with 65.0 µs for CBA and 64.1 µs with learning disabled. In the five paired comparisons with CBA, the p99 change ranged from 25.6 µs lower to 7.0 µs higher and improved in four repeats. Median foreground duration was 397.2 ms for the combined policy and 376.6 ms with learning disabled. This is a tail-latency effect for one captured browser workload, with no overall speedup against disabled learning.


On the longer CloudPhysics replay, each trial ran 5,848 reads and 2,152 writes. CBA admitted a median of 4,208 records and spent 8.62 ms of worker elapsed time. The median admission for all three adaptive variants was zero. Learning disabled recorded 72.2 µs read p99, versus 92.7 µs for CBA and 84.2 µs for the combined policy. These results support keeping the existing default for the prototype and reporting disabled learning as an explicit control. Neither capture establishes a consistent improvement in foreground elapsed time. All 60 extended trials passed their lookup checks and stayed within their workload-specific budget.


## Learned range seeks

`LsmStore.Scan(start, limit, snapshot, useModel)` returns visible key-value pairs in key order starting at the first key at or above `start`. It merges ordered memtable and SSTable records, resolves the newest visible version, and suppresses deletes. A learned SSTable seek verifies the lower bound at the edges of its prediction window and uses the fence index if the window cannot prove the bound. Both paths skip SSTables whose last key is below the seek and use the same verified full-block reader for the subsequent iteration.

The checks cover gaps, record and block boundaries, the largest unsigned key, limits, and versions across the memtable and multiple SSTables before and after flush, compaction, and reopen.

Run `dotnet run -c Release -- --range-benchmark range-benchmark.csv`. Each synthetic dataset has four SSTables and 12,000 values. The paired modes use the same 256 seek keys, split evenly between stored keys and gaps, with query lengths of 1, 10 and 100. Both modes return actual values through the value log. All benchmark queries are validated against the sorted source data before timing.

| Trace | Returned rows | Fence µs/query | Learned µs/query |
| --- | ---: | ---: | ---: |
| Linear | 1 | 45.43 | 47.07 |
| Linear | 10 | 111.17 | 110.58 |
| Linear | 100 | 665.98 | 654.70 |
| Segmented | 1 | 43.43 | 43.99 |
| Segmented | 10 | 97.36 | 98.67 |
| Segmented | 100 | 647.46 | 698.79 |

Values are medians of five per-run means. The full-block learned seek did not show a consistent improvement on these files. The optional flag exposes both paths for comparison. The following benchmarks extend the range and scan/insert evaluation.


## Level routing and storage sensitivity

Read-only level mode builds one model over the concatenated key ordinals of nonoverlapping SSTables. Candidate predictions are checked against exact file bounds. Spanning windows and gaps use the exact level fence lookup. Duplicate keys, overlapping ranges, or unflushed WAL records disable the level model. Read-only level mode rejects commits, flushes and compactions. It preserves the normal store's open and recovery behavior.

The point benchmark verifies 512 mixed hits and misses over 16 disjoint tables. Each mode is warmed on the same trace before timing. It compares conventional per-file probes, learned per-file probes, exact level routing followed by learned file lookup, and level-model routing followed by the same file lookup. Engine cache capacities of zero, one and four blocks per file represent no reuse, partial cache and full cache for this image.

| Engine cache blocks per file | Per-file fence µs/query | File model µs/query | Exact level route µs/query | Learned level route µs/query |
| ---: | ---: | ---: | ---: | ---: |
| 0 | 128.46 | 171.55 | 20.32 | 27.87 |
| 1 | 25.46 | 65.11 | 15.84 | 15.83 |
| 4 | 8.31 | 10.48 | 4.93 | 4.83 |

These are medians of five per-run means. Without the engine cache, both level routes caused a median of 558 full-block loads per trace, compared with 4,490 for per-file fence probes. With four cached blocks, all timed conditions registered zero SSTable block loads through the file API. This measures engine-cache sensitivity on an already warmed host. It does not measure physical drive reads or cold-cache latency. Exact routing explains most of the observed benefit. The learned level model did not consistently beat the exact route.

## CloudPhysics range and Workload E profile

The range replay uses 9,315 distinct block addresses from 10,000 CloudPhysics source rows beginning at offset 27,000, with generated four-byte values and seek starts. Fence/learned median microseconds per query were 47.86/49.97 for one row, 110.23/111.71 for ten, and 670.88/655.47 for 100. The recorded data supplies the key distribution. The scan requests are generated.

The independent C# Workload E driver follows the 95% scan and 5% insert mix, Zipfian access ranks, 1 KB values and uniform scan lengths from one through 100. A deterministic key permutation scatters insertion order. Each of five paired repeats runs 380 scans and 20 inserts from an identical initial image and checks every returned row. Measured scan p99 was 2.42 ms for fence seek and 2.50 ms for learned seek. Median foreground duration was 382.76 ms and 379.87 ms, respectively. These are C# workload-profile measurements. The official Java client, its exact key distribution, and its language binding are outside the comparison. [YCSB Workload E configuration](https://raw.githubusercontent.com/brianfrankcooper/YCSB/master/workloads/workloade)

```text
dotnet run -c Release -- --completion-benchmark .
dotnet run -c Release -- --range-cloud cloudPhysicsIO.csv range-cloudphysics-benchmark.csv 27000 10000
```

## Publication recovery

The test runner kills separate writers at four boundaries: immediately before and after manifest replacement for both flush and compaction. Reopen checks the expected table count, WAL replay, visible values, and historical snapshots. This adds real process-termination coverage to the existing WAL crash and checkpoint exception checks. The host remains powered on throughout these tests. Filesystem or drive power-loss guarantees, durability under host failure, and the original C++ artifact reproduction remain separate validation tasks.
