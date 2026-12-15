# Bourbon Research Roadmap and Implementation Plan

Implement and evaluate Bourbon’s learned indexing for immutable SSTables in a WiscKey-style LSM. Start with point lookups, prove that the learned path preserves database semantics, and measure how much of the benefit comes from model routing versus reading fewer bytes. Once those results are reproducible, test whether file-specific admission makes background learning more effective under changing workloads.

## 1. Reproduction scope and reference implementation

Bourbon predicts a **record ordinal**. The error bound δ is measured in records. The reader maps an ordinal interval to byte spans using the SSTable layout. Bourbon’s reported point-lookup improvements of 1.23×–1.78× and its choices of δ = 8 and a 50 ms wait are reference results and settings for the paper’s experiments. Start with those settings in the comparable runs and record the local build costs. [Bourbon, §§4–5](https://www.usenix.org/system/files/osdi20-dai_0.pdf)

- **P0 artifact check.** Start with the authors’ lab-listed Bitbucket repository. Record a commit hash, build command, compiler, dependencies, and which baseline and learned modes actually run. Run one matched warm-cache baseline/model smoke test and save the raw output. If the authors’ checkout cannot be used, record the failure and assess the public GitHub implementation. Its maintainer documents additional level-model behavior, so inspect its switches before using it as a reference. Use a pinned LevelDB fork and a scoped WiscKey-style layer as the independent-build option. [UW–Madison publication listing](https://research.cs.wisc.edu/adsl/Publications/) · [Lab-linked source](https://bitbucket.org/daiyifandanny/learned-leveldb/src/master/) · [Public GitHub implementation](https://github.com/edydfang/Bourbon)
- **Core deliverable.** A model-on/model-off point-lookup engine, correctness results, and matched experiments covering search, chunk reads, and training admission. Run the first end-to-end comparison on one synthetic and one real dataset. Broaden coverage after the core results are stable.
- **Extended deliverables.** Learned range seeks, YCSB scan coverage, level learning, and storage sensitivity each have their own implementation and validation gates. For an independent build, define the supported runtime and recovery semantics before collecting results.
- **Reading alongside implementation.** Trace a LevelDB Get and iterator Seek, then trace a flush and a compaction through version publication. Read Bourbon §§3–4 while implementing the first SSTable, then use §5 to write the run manifests. Use WiscKey to review value-log durability and recovery. [LevelDB source](https://github.com/google/leveldb) · [WiscKey, FAST ’16](https://www.usenix.org/conference/fast16/technical-sessions/presentation/lu)

## 2. P1–P2 — Storage baseline and instrumentation

Use C++17 on Linux for the independent build. Preserve the engine’s internal-key comparator, sequence-number ordering, deletion semantics and file search order. Store values in an append-only log and keep fixed-width pointers in the LSM for the fixed-layout variants. A pointer must identify a valid committed value record. If the prototype exposes durable writes, specify the value-log and WAL sync order, handle torn log tails on recovery, and test crashes at the boundaries between append, index publication and acknowledgement. For finite experiments with GC disabled, start from identical database images, bound write volume, and report log growth and disk footprint.

For fixed-size data records, write down exactly what **R bytes** covers, including internal-key metadata and pointer fields. Specify endianness, records per block, padding, block headers and trailers, block handles, checksum coverage, and the short final block. Use block handles and the serialized format to translate ordinals. A record address derived from index arithmetic must match the normal iterator for every ordinal, including the last record. Define how the chunk reader verifies integrity. If the checksum covers the full block, use a full-block verified read or specify and test an independently verifiable chunk format before enabling partial reads in checksum-verifying mode.

Instrument candidate selection, index/filter access, model inference, filter rejections, data loads, local search and value-log reads. Track positive and negative **internal file lookups** separately from API-level hits and misses. Record logical bytes requested, physical I/O where observable, file creation and retirement, compaction work and model-path coverage. Collect detailed timings in a sampled or dedicated run and quantify probe overhead with instrumentation disabled for headline measurements.

**Gate.** Build and reopen the database, confirm insert/update/delete and snapshot visibility against the conventional reader, compare iterator ordinals with computed addresses, and produce a baseline latency breakdown before adding the model.

## 3. P3–P5 — Model, lookup contract and lifecycle

### Key encoding and PLR

Start with an unsigned 64-bit **user-key** domain and an order-preserving encoding under the configured comparator. A wider fixed-size on-disk key field may carry that domain. Keep the internal-key sequence and type fields for engine comparisons. If a dataset needs the full width, use verified comparator-compatible wider arithmetic or route its tables through the conventional reader. Record the encoding and its supported domain alongside the model.

Train Greedy-PLR over eligible records in increasing model-key order. Build each segment with a feasible slope interval and explicitly handle singletons with slope zero. Reject unsupported input, zero denominators and non-finite parameters before publication. Compute differences in the integer domain before conversion where feasible. Validate that every training record falls within the window emitted by the actual inference code, including segment selection, rounding, clipping and integer conversion. A table that fails validation stays on the conventional path. Measure model construction, validation, segment count and metadata bytes separately.

### Point lookup and iteration

1. The engine selects candidate tables in its usual order. A learned file lookup must return the same internal result the conventional path would return at the requested snapshot, including a visible tombstone.
2. Initially enable the model on tables with one internal entry per user key and a validated model. Search the predicted ordinal window using full keys. Handle cross-block windows by routing with the ordinary index or using the conventional path. A Bloom filter can exclude only its own correctly identified candidate block. Pass through all comparator, visibility, checksum, and error-handling rules.
3. In the initial correctness implementation, a window with no exact user-key match falls back to the conventional reader. Measure the fallback frequency and cost. An optimized negative path may return a definitive miss only when a validated bound or exact index/filter routing covers every possible matching record.
4. Extend support to repeated user keys only after defining a bound on the complete version run, or using exact routing to find it. Never resolve snapshot visibility from a truncated run. Add learned iterator Seek as a separate milestone with lower-bound semantics across gaps, blocks and files, then use the normal merged iteration path for subsequent entries.

### Publication and retirement

Enroll files after version publication. Train against a pinned immutable table handle and install a fully constructed model only if the corresponding file remains eligible. Readers acquire owned model references and release them when done. Distinguish a file leaving the current version from physical deletion while an older version still holds a reference. Recheck eligibility at dequeue and installation, handle trivial moves between levels, and bound the candidate queue and model memory. On reopen, use baseline lookup while rebuilding in-memory models.

**Gate.** Compare results to the conventional implementation on deterministic edge cases and seeded operation traces. Include singleton segments, extreme integer keys, colliding prefixes, rounding at window edges, absent keys in gaps, cross-block windows, old snapshots, deletes, repeated updates, flushes and compactions. Include restart and concurrent retirement during learning. Run AddressSanitizer and ThreadSanitizer where supported. An unexplained divergence blocks learned mode in the affected cases.

## 4. P6 — Reproduce the cost-benefit analyzer

Use four modes for mixed-workload experiments: WiscKey-style baseline, offline models for the initial database only, always-learn for newly eligible files, and the published CBA. Document the timing of initial training and the eligibility wait for each mode. For the CBA, start with the paper’s 50 ms eligibility delay. Estimate each candidate’s positive and negative baseline lookup costs from its own observations during the wait. Use same-level history for model lookup costs and counts, exclude very short-lived files as in the paper, and scale predicted counts by candidate size divided by average file size at that level. Specify historical windows, minimum samples and how the bootstrap applies when a category has no observations. [Bourbon §§4.4, 5.4](https://www.usenix.org/system/files/osdi20-dai_0.pdf)

Compute expected benefit as the sum, over positive and negative internal lookups, of predicted count times the estimated latency saving. Estimate cost as per-record build time times record count. Learn when expected benefit exceeds cost, and prioritize eligible files by the difference. Record queue delay, dead candidates, and wasted training. Treat the two-competitive analogy as a model of accumulated forgone savings under simplified assumptions. Fixed elapsed time can correspond to very different savings under bursty traffic.

**Gate.** Replay a short fixed trace to check decisions, including empty or sparse samples and files retired during training. Then run a mixed AR workload or a clearly labeled substitute. Plot foreground elapsed time, read and write p99, training and compaction work, and model coverage. Report the sum of component work separately from wall-clock duration.

## 5. P7–P8 — Evaluation and acceptance

### Isolate the source of the speedup

| Configuration | Layout | Routing | Data read |
| --- | --- | --- | --- |
| A | Conventional | Conventional index | Full block |
| B | Fixed records | Conventional index | Full block |
| C | Same files as B | Greedy-PLR | Full block |
| D | Same files as B | Greedy-PLR | Verified chunk where eligible |

A to B measures the net layout change. B to C measures the model path with full-block access held constant. C to D measures the incremental chunk-read path. Reuse the same physical image for B through D, use equivalent verification policies, and report any mode-specific fallbacks. If the layout cannot support equivalent partial-read verification, report that constraint alongside C and leave D pending until the storage format supports it.

- **First runs.** Run warm point lookups on consecutive synthetic keys and one real dataset. Preserve dataset source, extraction, seed, deduplication, record counts and checksums. Record gap size and distribution for segmented inputs, and quantization and collision handling for normal inputs. If exact AR or OSM extraction is unavailable, identify the substitute explicitly. Separate the six main datasets from the six SOSD datasets.
- **Measurement.** Pin the commit, build, input trace, initial database image, hardware, cache settings, worker budget and affinity. Distinguish warm filesystem page cache from engine block cache. Measure both isolated learner cores and shared CPU when making resource-contention claims. Use at least three paired runs with varied order and show per-run spread, median, throughput, p50 and p99. Break down positive and negative accesses. Add cold or memory-constrained runs with measured cache and I/O behavior.
- **Further reproduction.** Add dataset, load-order, request-distribution, error-bound and metadata-size sweeps. Run AR and OSM range throughput and YCSB E after the learned Seek gate. Test YCSB F only with a defined read-modify-write operation. Treat static read-only level models as optional and add mixed-workload level results only if model rebuild and invalidation are implemented. Treat Optane results as hardware-specific and label any alternative device.
- **Acceptance.** Require zero unexplained semantic differences, reproducible run manifests and an explanation of the observed gains or losses using the measurements. Retain the paper’s numbers as comparison points. For the paper’s reported roughly 10× learning-time reduction at 50% writes, show the local ratio and its foreground trade-off regardless of whether it matches. [Bourbon §§5.2–5.8](https://www.usenix.org/system/files/osdi20-dai_0.pdf)

## 6. Research extension — Learning admission when hotspots move

Test whether file-specific demand signals recover more lookup time per training CPU-second than the published CBA at a fixed learner budget. Hold the model, layout, compaction policy, worker count and queue budget constant. Compare published CBA, always-learn, no learning, and an adaptive policy. Start the adaptive policy with a recent per-file lookup rate and a same-level residual-lifetime estimate conditioned on file age. Add compaction backlog only as a separate ablation. Estimate online state using past observations from the run or a designated calibration trace.

Run steady demand, a hotspot that shifts to another file range, and a write burst that increases file turnover. Report read and write p99, throughput, compaction stalls, training CPU, discarded training, coverage, fallback rate and estimated lookup time saved per training CPU-second. Compare recent lookup rate alone, lifetime alone, and the combination. Keep the simpler policy if the combined policy yields no repeatable gains. Bourbon identifies same-level averages and workload-aware estimation as an open area. [Bourbon §4.4.2](https://www.usenix.org/system/files/osdi20-dai_0.pdf)

Two alternate projects fit the same test harness. A model over **block boundaries** can preserve compressed SSTables and compete with conventional fence-pointer routing at matched cache and compression settings. A **model comparison** can evaluate Greedy-PLR, PGM and RadixSpline against a common metadata budget, tracking build cost, correction work and full-engine latency. If the project moves into adaptive error bounds or compaction sizing, include Wild Turkey in the related-work comparison. [PGM-index](https://github.com/gvinciguerra/PGM-index) · [RadixSpline](https://github.com/learnedsystems/RadixSpline) · [Wild Turkey, VLDB 2026](https://vldb.org/2026/program.html)

## Milestone order

1. Pin the reference artifact or record the reason for using the independent baseline. Run the matched smoke test.
2. Pass the single-SSTable correctness gate and run the first warm point-lookup comparison.
3. Complete configurations A–D and report routing and chunk-read effects.
4. Reproduce the mixed-workload CBA comparison and test admission under workload shifts.
5. Expand range, level and storage coverage after their respective implementation gates.

The first three milestones define the initial implementation deliverable. Re-estimate the broader schedule after the artifact smoke test and the first controlled experiment.

## Implementation status

There are two codebases. `bourbon/` is the C++17 build this plan specifies. It covers model training and validation, conservative point lookup, CBA scoring, and the on-disk SSTable and value log with per-table counters. `bourbon-csharp/` is a .NET 8 prototype on Windows that runs most of the plan end to end. It departs from §2 on language and platform and uses a single table tier. Both builds write byte-identical SSTable and value-log files, and both store a Bloom filter per block that the learned and conventional paths consult before loading any block. The C# results are evidence for the design. They do not complete the C++ gates.

| Plan area | C++ (`bourbon/`) | C# (`bourbon-csharp/`) |
| --- | --- | --- |
| P0 artifact check (U00) | Blocked: the lab origin and mirror were unreachable | Not attempted |
| P1–P2 storage and instrumentation (U01–U04) | U02–U04 done: value log, SSTable (formats 1–3) and lookup counters, byte-identical to C#. U01 (engine, WAL) pending | CS04, CS05a–c. Process-kill recovery passes. Power loss is unverified |
| P3 PLR and validation (U05) | Done in memory | CS01 |
| P3 point lookup (U06) | Done in memory and on disk, with fence routing and filter rejection | CS02, CS04, including fallback and filter counters |
| P3 publication and retirement (U07) | Pending | CS06 |
| Verified chunk reads (U08) | Pending | CS07b |
| P6 CBA (U09, U11) | Scoring only | CS03, CS06, CS07c |
| P7 configurations A–D (U10) | Pending | CS07b–c on synthetic traces |
| Learned Seek and range (U12) | Pending | CS09, CS11 (C# Workload E driver) |
| Level models and storage (U13) | Pending | CS10, warm cache only |
| §6 adaptive admission (U14) | Pending | CS08a–c |

The C# CBA follows §4 as follows. History is a sliding window over the last 64 retired files that outlived the eligibility wait. Positive and negative lookups are estimated separately: each kind's predicted count is the window's mean per file scaled by file size, and a kind contributes to the estimate only when both its baseline and modeled costs have at least one observation. A kind with no predicted lookups contributes nothing. When no kind can be estimated, the bootstrap policy trains the file. File size is records × 32 bytes. Point lookups use δ = 8 (`Model.DefaultError`) and 64-record blocks. The C++ `admit()` applies the same rules.
