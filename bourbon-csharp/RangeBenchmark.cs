using System.Buffers.Binary;
using System.Diagnostics;

namespace Bourbon;

internal static class RangeBenchmark
{
    private const int TableCount = 4;
    private const int RecordsPerTable = 3_000;
    private const int QueryCount = 256;
    private const int Repeats = 5;

    internal static void Run(string output, string? cloudPath = null, int cloudOffset = 0, int cloudRows = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cloudOffset);
        ArgumentOutOfRangeException.ThrowIfLessThan(cloudRows, 1);
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("bourbon-range-bench-");
        try
        {
            using var csv = new StreamWriter(output) { AutoFlush = true };
            csv.WriteLine("dataset,range_length,repeat,order,path,queries,records_returned,total_ns,p50_ns,p99_ns");
            string[] datasets = cloudPath is null ? ["linear", "segmented"] : ["cloudphysics"];
            foreach (string dataset in datasets)
            {
                string path = scratch.CreateSubdirectory(dataset).FullName;
                RunDataset(path, dataset, csv, cloudPath, cloudOffset, cloudRows);
            }
        }
        finally
        {
            foreach (DirectoryInfo directory in scratch.EnumerateDirectories())
            {
                foreach (FileInfo file in directory.EnumerateFiles())
                    file.Delete();
                directory.Delete();
            }
            scratch.Delete();
        }
        Console.WriteLine($"Wrote {output}");
    }

    private static void RunDataset(string directory, string dataset, TextWriter csv, string? cloudPath, int cloudOffset, int cloudRows)
    {
        ulong[] keys = cloudPath is null
            ? MakeSyntheticKeys(dataset)
            : File.ReadLines(cloudPath).Skip(1).Skip(cloudOffset).Take(cloudRows).Select(row => ulong.Parse(row.Split(',')[4]))
                .Distinct().Order().Take(TableCount * RecordsPerTable).ToArray();
        if (keys.Length < 512)
            throw new InvalidDataException("Range benchmark requires at least 512 distinct keys.");
        int perTable = (keys.Length + TableCount - 1) / TableCount;
        using (var writer = new LsmStore(directory, LearningMode.Disabled))
        {

            for (int table = 0; table < TableCount; table++)
            {
                var batch = new Mutation[Math.Min(perTable, keys.Length - table * perTable)];
                for (int i = 0; i < batch.Length; i++)
                {
                    int ordinal = table * perTable + i;


                    var value = new byte[sizeof(int)];
                    BinaryPrimitives.WriteInt32LittleEndian(value, ordinal);
                    batch[i] = new Mutation(keys[ordinal], value);
                }
                writer.Commit(batch);
                writer.Flush();
            }
        }

        using var store = new LsmStore(directory, LearningMode.Offline, readOnlyLevel: true);
        if (store.LearnedTableCount != TableCount)
            throw new InvalidOperationException("Range benchmark requires four validated file models.");

        var random = new Random(507);
        var queries = new ulong[QueryCount];
        for (int i = 0; i < queries.Length; i++)
            queries[i] = keys[random.Next(keys.Length - 100)] + (ulong)(i % 2);

        foreach (int length in new[] { 1, 10, 100 })
        {
            foreach (ulong start in queries)
            {
                int first = Array.BinarySearch(keys, start);
                if (first < 0)
                    first = ~first;
                foreach (bool learned in new[] { false, true })
                {
                    var rows = store.Scan(start, length, store.Snapshot, learned);
                    if (rows.Count != length)
                        throw new InvalidOperationException("Unexpected scan length.");
                    for (int i = 0; i < rows.Count; i++)
                    {
                        if (rows[i].Key != keys[first + i] ||
                            BinaryPrimitives.ReadInt32LittleEndian(rows[i].Value) != first + i)
                            throw new InvalidOperationException("Range trace failed the reference check.");
                    }
                }
            }

            for (int repeat = 0; repeat < Repeats; repeat++)
            {
                for (int order = 0; order < 2; order++)
                {
                    bool learned = (repeat + order) % 2 == 1;
                    var times = new long[queries.Length];
                    int returned = 0;
                    long started = Stopwatch.GetTimestamp();
                    for (int i = 0; i < queries.Length; i++)
                    {
                        long queryStart = Stopwatch.GetTimestamp();
                        returned += store.Scan(queries[i], length, store.Snapshot, learned).Count;
                        times[i] = (long)Stopwatch.GetElapsedTime(queryStart).TotalNanoseconds;
                    }
                    long elapsed = (long)Stopwatch.GetElapsedTime(started).TotalNanoseconds;
                    Array.Sort(times);
                    long p50 = times[(int)Math.Ceiling(times.Length * 0.50) - 1];
                    long p99 = times[(int)Math.Ceiling(times.Length * 0.99) - 1];
                    string name = learned ? "learned-seek" : "fence-seek";
                    csv.WriteLine(FormattableString.Invariant(
                        $"{dataset},{length},{repeat + 1},{order + 1},{name},{queries.Length},{returned},{elapsed},{p50},{p99}"));
                }
            }
        }
    }
    private static ulong[] MakeSyntheticKeys(string dataset)
    {
        var keys = new ulong[TableCount * RecordsPerTable];
        ulong key = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            key += dataset == "segmented" && i % 100 == 0 ? 97UL : 2UL;
            keys[i] = key;
        }
        return keys;
    }
}


