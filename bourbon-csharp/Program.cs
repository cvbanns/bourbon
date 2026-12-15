using Bourbon;

if (args is ["--wal-crash-worker", var directory])
{
    using var store = new LsmStore(directory);
    store.Commit([new Mutation(11, [110])]);
    Console.WriteLine("committed");
    Thread.Sleep(Timeout.Infinite);
    return;
}

if (args is ["--publication-worker", var publicationDirectory, var operation, var commitStage])
{
    PublicationChecks.Worker(publicationDirectory, operation, Enum.Parse<CommitStage>(commitStage));
    return;
}

if (args is ["--benchmark", var resultPath])
{
    LookupBenchmark.Run(resultPath);
    return;
}

// Same benchmark on a format-2 image (no Bloom filters), as the matched filter control.
if (args is ["--benchmark-format2", var unfilteredPath])
{
    LookupBenchmark.Run(unfilteredPath, format: 2);
    return;
}

if (args is ["--mixed", var mixedPath])
{
    MixedBenchmark.Run(mixedPath);
    return;
}

if (args is ["--adaptive", var adaptivePath])
{
    MixedBenchmark.Run(adaptivePath, adaptive: true);
    return;
}

if (args is ["--adaptive-twitter", var sourcePath, var twitterPath])
{
    MixedBenchmark.Run(twitterPath, adaptive: true, realTracePath: sourcePath);
    return;
}

if (args is ["--adaptive-cloud", var cloudPath, var offsetText, var cloudOutput])
{
    int offset = int.Parse(offsetText, System.Globalization.CultureInfo.InvariantCulture);
    MixedBenchmark.Run(cloudOutput, adaptive: true, realTracePath: cloudPath, cloudOffset: offset);
    return;
}

if (args is ["--adaptive-cloud", var longPath, var longOffset, var longOutput, var countText])
{
    int offset = int.Parse(longOffset, System.Globalization.CultureInfo.InvariantCulture);
    int count = int.Parse(countText, System.Globalization.CultureInfo.InvariantCulture);
    MixedBenchmark.Run(longOutput, adaptive: true, realTracePath: longPath,
        cloudOffset: offset, operationCount: count);
    return;
}

if (args is ["--adaptive-browse", var browsePath, var browseOutput])
{
    MixedBenchmark.Run(browseOutput, adaptive: true, realTracePath: browsePath, browseTrace: true);
    return;
}

if (args is ["--range-benchmark", var rangePath])
{
    RangeBenchmark.Run(rangePath);
    return;
}

if (args is ["--range-cloud", var rangeCloudInput, var rangeCloudOutput])
{
    RangeBenchmark.Run(rangeCloudOutput, rangeCloudInput);
    return;
}

if (args is ["--range-cloud", var rangeInput, var rangeOutput, var rangeOffsetText, var rangeRowsText])
{
    int offset = int.Parse(rangeOffsetText, System.Globalization.CultureInfo.InvariantCulture);
    int rows = int.Parse(rangeRowsText, System.Globalization.CultureInfo.InvariantCulture);
    RangeBenchmark.Run(rangeOutput, rangeInput, offset, rows);
    return;
}

if (args is ["--completion-benchmark", var outputDirectory])
{
    CompletionBenchmark.Run(outputDirectory);
    return;
}

if (args is ["--write-fixture", var fixtureDirectory])
{
    CrossLanguageFixture.Write(fixtureDirectory);
    return;
}

if (args.Length > 0)
{
    Console.Error.WriteLine("""
        Unrecognized arguments. Run with no arguments for the correctness checks, or use:
          --benchmark <out.csv>
          --benchmark-format2 <out.csv>   (same benchmark on a filter-less format-2 image)
          --mixed <out.csv>
          --adaptive <out.csv>
          --adaptive-twitter <cluster052.csv> <out.csv>
          --adaptive-cloud <cloudPhysicsIO.csv> <offset> <out.csv> [operations]
          --adaptive-browse <cache_trace.csv> <out.csv>
          --range-benchmark <out.csv>
          --range-cloud <cloudPhysicsIO.csv> <out.csv> [offset rows]
          --completion-benchmark <output-directory>
          --write-fixture <directory>   (files for the C++ storage_test cross-check)
        """);
    Environment.ExitCode = 2;
    return;
}

CheckLookup();
CheckModel();
CheckAdmission();
SstableChecks.Run();
CheckpointChecks.Run();
LsmChecks.Run();
SchedulerChecks.Run();
RangeChecks.Run();
PublicationChecks.Run();
Console.WriteLine("Point lookup, admission, SSTable, checkpoint, LSM, scheduler, range and publication checks passed.");

static void Check(bool condition, string scenario)
{
    if (!condition)
        throw new InvalidOperationException(scenario);
}

static void CheckLookup()
{
    var empty = new Table([], 8);
    Check(empty.Get(0, 0, true).Kind == LookupKind.Missing, "Empty table.");

    var singleton = new Table([new(ulong.MaxValue, 4, 0)], 0);
    Check(singleton.Learned, "Singleton model.");
    Check(singleton.Get(ulong.MaxValue, 3, true).Kind == LookupKind.Missing, "Hidden version.");
    Check(singleton.Get(ulong.MaxValue, 4, true) == new Lookup(LookupKind.Found, 0), "Pointer zero.");
    Check(singleton.Get(0, 4, true).Kind == LookupKind.Missing, "Key below first segment.");

    var history = new Table([new(5, 9, null), new(5, 7, 42), new(5, 2, 12), new(7, 8, 3)], 8);
    Check(!history.Learned, "A duplicate-key table uses the conventional reader.");
    Check(history.Get(5, 9, true).Kind == LookupKind.Deleted, "Visible tombstone.");
    Check(history.Get(5, 8, true) == new Lookup(LookupKind.Found, 42), "Earlier version.");
    Check(history.Get(5, 4, true) == new Lookup(LookupKind.Found, 12), "Oldest version.");
    Check(history.Get(5, 1, true).Kind == LookupKind.Missing, "No visible version.");

    var random = new Random(507);
    var records = new List<Record>();
    ulong key = 0;
    for (int i = 0; i < 10_000; i++)
    {
        key += 2 + (ulong)random.Next(i % 13 == 0 ? 10_000 : 16);
        records.Add(new Record(key, (ulong)(i % 30), i % 3 == 0 ? null : (ulong)i));
    }

    records.Add(new Record(ulong.MaxValue - 1, 1, 17));
    records.Add(new Record(ulong.MaxValue, 1, null));
    ulong[] snapshots = [0, 11, 30];
    foreach (int error in new[] { 0, 1, 8, 32 })
    {
        var table = new Table(records, error);
        Check(table.Learned, $"Validated model with error {error}.");
        foreach (Record record in records)
        {
            foreach (ulong snapshot in snapshots)
            {
                Check(table.Get(record.Key, snapshot, true) == table.Get(record.Key, snapshot, false),
                    "Stored key lookup differs.");
                Check(table.Get(record.Key - 1, snapshot, true) ==
                    table.Get(record.Key - 1, snapshot, false), "Adjacent key lookup differs.");
            }
        }
    }
}

static void CheckModel()
{
    Model? singleton = Model.Train([ulong.MaxValue], 0);
    Check(singleton is { SegmentCount: 1, MetadataBytes: 20 }, "Singleton segment and metadata size.");

    var linear = new ulong[1000];
    for (int i = 0; i < linear.Length; i++)
        linear[i] = 1000 + 7UL * (ulong)i;
    Check(Model.Train(linear, 0)?.SegmentCount == 1, "Evenly spaced keys fit one segment.");

    ulong[] steps = [0, 1, 2, 3, 1_000_000, 1_000_001, 1_000_002, 1_000_003];
    Model? stepped = Model.Train(steps, 0);
    Check(stepped is not null && stepped.SegmentCount > 1, "A step in the key distribution splits segments.");
    Check(Model.Train([5, 5], Model.DefaultError) is null, "Repeated keys are rejected.");
}

static void CheckAdmission()
{
    var wait = TimeSpan.FromMilliseconds(50);
    var stats = new LevelHistory(40, 10, 10, 20, 100);
    Check(!Admission.Evaluate(TimeSpan.FromMilliseconds(49), wait, null, null, stats, 200, 100).Train,
        "A file below the eligibility age must wait.");
    Check(Admission.Evaluate(wait, wait, null, null, stats, 200, 100) == new Decision(true, null),
        "Bootstrap trains at the wait threshold.");
    Check(Admission.Evaluate(wait, wait, 50, 15, null, 200, 100) == new Decision(true, null),
        "Bootstrap trains before any file has retired.");
    Check(Admission.Evaluate(wait, wait, 50, 15, stats, 200, 300) == new Decision(true, 100),
        "Observed benefit scales with file size.");
    Check(!Admission.Evaluate(wait, wait, 50, 15, stats, 200, 400).Train, "Break-even decision.");
    Check(!Admission.Evaluate(wait, wait, 50, 15, stats, 200, 401).Train, "Negative decision.");

    // Hit-only history: no predicted misses, so the missing negative cost does not force bootstrap.
    var hitsOnly = new LevelHistory(40, null, 10, 0, 100);
    Check(Admission.Evaluate(wait, wait, 50, null, hitsOnly, 200, 300) == new Decision(false, -100),
        "Hit-only workload is scored rather than bootstrapped.");
    Check(Admission.Evaluate(wait, wait, 50, null, hitsOnly, 200, 100) == new Decision(true, 100),
        "Hit-only benefit above cost trains.");
    // Predicted misses whose cost is unknown are left out of the estimate.
    Check(Admission.Evaluate(wait, wait, 50, null, stats, 200, 300) == new Decision(false, -100),
        "Unobserved category contributes nothing.");
    Check(Admission.Evaluate(wait, wait, null, null, hitsOnly, 200, 300) == new Decision(true, null),
        "No estimable category falls back to bootstrap.");
}
