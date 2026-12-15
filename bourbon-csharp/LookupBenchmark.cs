using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Bourbon;

internal static class LookupBenchmark
{
    private const int RecordCount = 20_000;
    private const int RecordsPerBlock = 64;
    private const int QueryCount = 384;
    private const int Repeats = 5;
    private const int Error = 8;

    internal static void Run(string output, int format = Sstable.CurrentFormat)
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("bourbon-benchmark-");
        try
        {
            using var csv = new StreamWriter(output) { AutoFlush = true };
            csv.WriteLine("dataset,workload,repeat,order,path,instrumented,operations,total_ns,p50_ns,p99_ns,model_open_ns,baseline_open_ns,estimated_build_ns_per_record,fixed_bytes,compressed_bytes");
            foreach (string dataset in new[] { "linear", "segmented" })
                RunDataset(scratch.FullName, dataset, csv, format);
            Console.WriteLine($"Ran on {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}.");
            Console.WriteLine($"Wrote {output}");
        }
        finally
        {
            foreach (FileInfo file in scratch.EnumerateFiles())
                file.Delete();
            scratch.Delete();
        }
    }

    private static void RunDataset(string directory, string dataset, TextWriter csv, int format)
    {
        var records = new Record[RecordCount];
        ulong key = 0;
        for (int i = 0; i < records.Length; i++)
        {
            key += dataset == "segmented" && i % 100 == 0 ? 97UL : 2UL;
            records[i] = new Record(key, 1, (ulong)i);
        }

        string path = Path.Combine(directory, dataset + ".sst");
        Sstable.Write(path, records, RecordsPerBlock, format: format);
        long baselineOpen = TimeOpen(path, null);
        _ = TimeOpen(path, Error);

        var costs = new double[Repeats];
        var baselineCosts = new long[Repeats];
        var modelCosts = new long[Repeats];
        for (int i = 0; i < Repeats; i++)
        {
            if (i % 2 == 0)
            {
                baselineCosts[i] = TimeOpen(path, null);
                modelCosts[i] = TimeOpen(path, Error);
            }
            else
            {
                modelCosts[i] = TimeOpen(path, Error);
                baselineCosts[i] = TimeOpen(path, null);
            }
            costs[i] = Math.Max(0, modelCosts[i] - baselineCosts[i]) / (double)RecordCount;
        }
        Array.Sort(costs);
        double calibration = costs[costs.Length / 2];
        Console.WriteLine(FormattableString.Invariant(
            $"{dataset}: estimated model-build cost {calibration:F1} ns/record (first baseline open {baselineOpen} ns)"));

        using Sstable table = Sstable.Open(path, Error);
        if (!table.Learned)
            throw new InvalidOperationException($"Missing trained model for {dataset}.");

        string compressedPath = Path.Combine(directory, dataset + ".compressed");
        CompressedTable.Write(compressedPath, records, RecordsPerBlock);
        using CompressedTable compressed = CompressedTable.Open(compressedPath);
        long fixedBytes = new FileInfo(path).Length;
        long compressedBytes = new FileInfo(compressedPath).Length;

        var random = new Random(507);
        var hits = new ulong[QueryCount];
        var misses = new ulong[QueryCount];
        for (int i = 0; i < hits.Length; i++)
        {
            hits[i] = records[random.Next(records.Length)].Key;
            misses[i] = hits[i] + 1;
        }

        foreach (var (workload, trace, expected) in new[]
        {
            ("hit", hits, LookupKind.Found), ("miss", misses, LookupKind.Missing)
        })
        {
            foreach (ulong query in trace)
            {
                Lookup conventional = table.Get(query, 1, false, false);
                Lookup learned = table.Get(query, 1, true, false);
                if (conventional.Kind != expected || conventional != learned ||
                    conventional != table.Get(query, 1, true, false, readChunks: true) ||
                    conventional != compressed.Get(query, 1))
                    throw new InvalidOperationException("Benchmark trace failed the differential check.");
            }

            var conditions = new (string Name, bool Learned, bool Chunks, bool Instrumented)[]
            {
                ("fence-full", false, false, false),
                ("learned-full", true, false, false),
                ("learned-chunk", true, true, false),
                ("fence-full", false, false, true),
                ("learned-full", true, false, true),
                ("learned-chunk", true, true, true)
            };
            _ = Measure(trace, query => compressed.Get(query, 1));
            foreach (var condition in conditions)
                _ = Measure(trace, query => table.Get(query, 1, condition.Learned, condition.Instrumented, condition.Chunks));

            for (int repeat = 0; repeat < Repeats; repeat++)
            {
                for (int order = 0; order <= conditions.Length; order++)
                {
                    int condition = (repeat + order) % (conditions.Length + 1);
                    if (condition == conditions.Length)
                    {
                        WriteRow("compressed-fence", false, query => compressed.Get(query, 1));
                    }
                    else
                    {
                        var (name, learned, chunks, instrumented) = conditions[condition];
                        WriteRow(name, instrumented, query => table.Get(query, 1, learned, instrumented, chunks));
                    }

                    void WriteRow(string name, bool instrumented, Func<ulong, Lookup> lookup)
                    {
                        var (elapsed, p50, p99) = Measure(trace, lookup);
                        csv.WriteLine(FormattableString.Invariant(
                            $"{dataset},{workload},{repeat + 1},{order + 1},{name},{instrumented.ToString().ToLowerInvariant()},{trace.Length},{elapsed},{p50},{p99},{modelCosts[repeat]},{baselineCosts[repeat]},{calibration:F3},{fixedBytes},{compressedBytes}"));
                    }
                }
            }
        }
    }

    private static long TimeOpen(string path, int? error)
    {
        long start = Stopwatch.GetTimestamp();
        using var table = Sstable.Open(path, error);
        if (error.HasValue && !table.Learned)
            throw new InvalidOperationException("Calibration model failed validation.");
        return (long)Stopwatch.GetElapsedTime(start).TotalNanoseconds;
    }

    private static (long Elapsed, long P50, long P99) Measure(
        ulong[] trace, Func<ulong, Lookup> lookup)
    {
        var latency = new long[trace.Length];
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < trace.Length; i++)
        {
            long queryStart = Stopwatch.GetTimestamp();
            _ = lookup(trace[i]);
            latency[i] = (long)Stopwatch.GetElapsedTime(queryStart).TotalNanoseconds;
        }

        long elapsed = (long)Stopwatch.GetElapsedTime(start).TotalNanoseconds;
        Array.Sort(latency);
        return (elapsed, latency[(int)Math.Ceiling(latency.Length * 0.50) - 1],
            latency[(int)Math.Ceiling(latency.Length * 0.99) - 1]);
    }
}



