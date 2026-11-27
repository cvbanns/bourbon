using System.Diagnostics;

namespace Bourbon;

internal static class MixedBenchmark
{
    private const int InitialKeys = 1024;
    private const int KeySpace = 1536;
    private const int Rounds = 12;
    private const int OperationsPerRound = 200;
    private const int Repeats = 5;
    private const double BuildNsPerRecord = 850;
    private const long AdaptiveBudget = 1_280;
    private readonly record struct Request(ulong Key, bool Write, bool Delete = false);

    internal static void Run(string output, bool adaptive = false, string? realTracePath = null,
        int? cloudOffset = null, int operationCount = Rounds * OperationsPerRound, bool browseTrace = false)
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("bourbon-mixed-");
        try
        {
            using var csv = new StreamWriter(output) { AutoFlush = true };
            csv.WriteLine("scenario,write_pct,repeat,order,mode,reads,writes,foreground_ns,read_p99_ns,write_p99_ns,flush_ns,compaction_ns,open_ns,training_during_workload_ns,published,dropped,discarded,failed,rejected,modeled_lookups,baseline_lookups,admitted_records,read_total_ns,training_record_budget");
            string[] scenarios = browseTrace ? ["browsetrace-news"]
                : realTracePath is not null ? [cloudOffset.HasValue ? $"cloudphysics-{cloudOffset}" : "twitter-sample"]
                : adaptive ? ["steady", "moving-hotspot", "write-burst"] : ["steady-5", "steady-50"];
            LearningMode[] modes = adaptive
                ? [LearningMode.Disabled, LearningMode.Always, LearningMode.CostBenefit,
                    LearningMode.RecentRate, LearningMode.ResidualLifetime, LearningMode.Adaptive]
                : [LearningMode.Disabled, LearningMode.Offline, LearningMode.Always, LearningMode.CostBenefit];
            ulong[] initialKeys = Enumerable.Range(0, InitialKeys).Select(key => (ulong)key).ToArray();
            Request[]? realTrace = null;
            if (realTracePath is not null)
            {
                if (browseTrace)
                    (initialKeys, realTrace) = ReadBrowseTrace(realTracePath);
                else if (cloudOffset is int offset)
                    (initialKeys, realTrace) = ReadCloudTrace(realTracePath, offset, operationCount);
                else
                    realTrace = ReadTwitterTrace(realTracePath);
            }
            foreach (string scenario in scenarios)
            {
                var trace = realTrace ?? MakeTrace(scenario);
                long budget = adaptive
                    ? AdaptiveBudget * trace.Length / (Rounds * OperationsPerRound)
                    : long.MaxValue;
                for (int repeat = 0; repeat < Repeats; repeat++)
                {
                    for (int order = 0; order < modes.Length; order++)
                    {
                        var mode = modes[(repeat + order) % modes.Length];
                        RunTrial(scratch.FullName, scenario, initialKeys, trace, repeat + 1, order + 1, mode,
                            budget, csv);
                    }
                }
            }
        }
        finally
        {
            foreach (FileInfo file in scratch.EnumerateFiles())
                file.Delete();
            scratch.Delete();
        }
        Console.WriteLine($"Wrote {output}");
    }

    private static void RunTrial(string directory, string scenario, ulong[] initialKeys, Request[] trace, int repeat, int order,
        LearningMode mode, long recordBudget, TextWriter csv)
    {
        var expected = new Dictionary<ulong, int?>();
        using (var initial = new LsmStore(directory, LearningMode.Disabled))
        {
            for (int start = 0; start < initialKeys.Length; start += 256)
            {
                var batch = new Mutation[Math.Min(256, initialKeys.Length - start)];
                for (int i = 0; i < batch.Length; i++)
                {
                    ulong key = initialKeys[start + i];
                    expected[key] = start + i;
                    batch[i] = new Mutation(key, BitConverter.GetBytes(start + i));
                }
                initial.Commit(batch);
                initial.Flush();
            }
        }

        long open = Stopwatch.GetTimestamp();
        using (var store = new LsmStore(directory, mode, trainingNsPerRecord: BuildNsPerRecord, trainingRecordBudget: recordBudget))
        {
            long openNs = Elapsed(open);

            var reads = new List<long>();
            var writes = new List<long>();
            long flushNs = 0;
            long compactionNs = 0;
            long started = Stopwatch.GetTimestamp();
            int roundCount = (trace.Length + OperationsPerRound - 1) / OperationsPerRound;
            for (int round = 0; round < roundCount; round++)
            {
                int offset = round * OperationsPerRound;
                int end = Math.Min(offset + OperationsPerRound, trace.Length);
                for (int i = offset; i < end; i++)
                {
                    Request request = trace[i];
                    ulong key = request.Key;
                    if (request.Write)
                    {
                        int? value = request.Delete ? null : InitialKeys + i;
                        byte[]? bytes = value is int number ? BitConverter.GetBytes(number) : null;
                        long before = Stopwatch.GetTimestamp();
                        store.Commit([new Mutation(key, bytes)]);
                        writes.Add(Elapsed(before));
                        expected[key] = value;
                    }
                    else
                    {
                        long before = Stopwatch.GetTimestamp();
                        var result = store.Get(key, store.Snapshot);
                        reads.Add(Elapsed(before));
                        if (expected.TryGetValue(key, out int? seen) && seen is int value)
                        {
                            if (result.Kind != LookupKind.Found || result.Value is null ||
                                BitConverter.ToInt32(result.Value) != value)
                                throw new InvalidOperationException("Mixed workload returned the wrong value.");
                        }
                        else if (result.Kind == LookupKind.Found)
                            throw new InvalidOperationException("Mixed workload returned an unexpected key.");
                    }
                }

                long flush = Stopwatch.GetTimestamp();
                store.Flush();
                flushNs += Elapsed(flush);
                if ((round + 1) % 4 == 0)
                {
                    long compact = Stopwatch.GetTimestamp();
                    store.Compact();
                    compactionNs += Elapsed(compact);
                }
            }

            long elapsed = Elapsed(started);
            var work = store.LearningWork;
            var metrics = store.LearningMetrics;
            var lookups = store.LookupCounts;
            double writePercentage = 100.0 * writes.Count / trace.Length;
            csv.WriteLine(FormattableString.Invariant(
                $"{scenario},{writePercentage:F3},{repeat},{order},{mode},{reads.Count},{writes.Count},{elapsed},{P99(reads)},{P99(writes)},{flushNs},{compactionNs},{openNs},{work.TrainingNs},{metrics.Published},{metrics.Dropped},{metrics.Discarded},{metrics.Failed},{work.Rejected},{lookups.Modeled},{lookups.Baseline},{work.AdmittedRecords},{reads.Sum()},{recordBudget}"));
        }

        foreach (string path in Directory.EnumerateFiles(directory))
            File.Delete(path);
    }

    private static Request[] MakeTrace(string scenario)
    {
        var random = new Random(507);
        var trace = new Request[Rounds * OperationsPerRound];
        // Change the request mix at the same replay positions for every policy.
        for (int i = 0; i < trace.Length; i++)
        {
            int round = i / OperationsPerRound;
            int percent = scenario == "steady-50" || (scenario == "write-burst" && round is >= 4 and < 8)
                ? 50 : 5;
            bool write = i % 100 < percent;
            int key = random.Next(KeySpace);
            if (scenario == "moving-hotspot" && !write && random.Next(100) < 85)
                key = (round / 3) * 256 + random.Next(256);
            trace[i] = new Request((ulong)key, write);
        }
        return trace;
    }

    private static Request[] ReadTwitterTrace(string path)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var trace = new List<Request>();
        foreach (string line in File.ReadLines(path).Take(100_000))
        {
            string[] columns = line.Split(',');
            if (columns.Length != 7 ||
                columns[5] is not ("get" or "gets" or "set" or "delete"))
                continue;
            if (!ids.TryGetValue(columns[1], out int key))
            {
                key = ids.Count;
                ids.Add(columns[1], key);
            }
            // The first 1,024 distinct admitted keys form the initial database.
            if (ids.Count <= InitialKeys)
                continue;
            trace.Add(new Request((ulong)key, columns[5] is "set" or "delete", columns[5] == "delete"));
            if (trace.Count == Rounds * OperationsPerRound)
                break;
        }
        if (trace.Count != Rounds * OperationsPerRound || trace.All(request => request.Write))
            throw new InvalidDataException("The sample needs a warmup followed by 2,400 supported requests, including reads.");
        return trace.ToArray();
    }

    private static (ulong[] Initial, Request[] Trace) ReadCloudTrace(string path, int offset, int operationCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(operationCount, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(operationCount, 100_000);
        using var input = File.ReadLines(path).GetEnumerator();
        if (!input.MoveNext() || input.Current != "version,time,op,size,lbn")
            throw new InvalidDataException("Expected the CloudPhysics CSV header.");

        var initial = new HashSet<ulong>();
        var trace = new List<Request>();
        int row = 0;
        while (input.MoveNext())
        {
            if (row++ < offset)
                continue;
            string[] fields = input.Current.Split(',');
            if (fields.Length != 5 || !ulong.TryParse(fields[4], out ulong key))
                throw new InvalidDataException($"Invalid CloudPhysics row {row}.");
            if (fields[2] is not ("28" or "2a"))
                continue;
            if (initial.Count < InitialKeys)
            {
                initial.Add(key);
                continue;
            }

            trace.Add(new Request(key, fields[2] == "2a"));
            if (trace.Count == operationCount)
                break;
        }

        if (trace.Count != operationCount ||
            !trace.Any(request => request.Write) || !trace.Any(request => !request.Write))
            throw new InvalidDataException($"The window needs {InitialKeys} warmup keys and {operationCount:N0} requests including reads and writes.");
        return (initial.Order().ToArray(), trace.ToArray());
    }

    private static (ulong[] Initial, Request[] Trace) ReadBrowseTrace(string path)
    {
        const int warmup = 128;
        using var parser = new Microsoft.VisualBasic.FileIO.TextFieldParser(path);
        parser.SetDelimiters(",");
        string[]? header = parser.ReadFields();
        if (header is null || !header.SequenceEqual(
            new[] { "timestamp_us", "cache_key", "object_size_bytes", "session_id", "agent_type" }))
            throw new InvalidDataException("Expected the BrowseTrace cache replay CSV header.");

        var keys = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var requests = new List<Request>();
        while (!parser.EndOfData)
        {
            string[]? fields = parser.ReadFields();
            if (fields is null || fields.Length != header.Length || string.IsNullOrEmpty(fields[1]))
                throw new InvalidDataException("Invalid BrowseTrace request.");

            bool first = keys.TryAdd(fields[1], (ulong)keys.Count);
            ulong key = keys[fields[1]];
            if (keys.Count <= warmup)
                continue;

            requests.Add(new Request(key, false));
            if (first)
                requests.Add(new Request(key, true));
        }

        if (requests.Count == 0)
            throw new InvalidDataException("No BrowseTrace requests after the warmup.");
        return (Enumerable.Range(0, warmup).Select(key => (ulong)key).ToArray(), requests.ToArray());
    }

    private static long Elapsed(long start) => (long)Stopwatch.GetElapsedTime(start).TotalNanoseconds;

    private static long P99(List<long> samples)
    {
        if (samples.Count == 0)
            return 0;
        samples.Sort();
        return samples[(int)Math.Ceiling(samples.Count * 0.99) - 1];
    }
}



