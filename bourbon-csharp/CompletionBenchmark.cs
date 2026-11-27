using System.Buffers.Binary;
using System.Diagnostics;

namespace Bourbon;

internal static class CompletionBenchmark
{
    private const int Tables = 16;
    private const int PerTable = 256;
    private const int Queries = 512;
    private const int PointModes = 4;

    internal static void Run(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("bourbon-completion-");
        try
        {
            string level = scratch.CreateSubdirectory("level").FullName;
            BuildLevel(level);
            RunPoint(level, Path.Combine(outputDirectory, "level-storage-benchmark.csv"));
            RunWorkloadE(scratch, Path.Combine(outputDirectory, "workload-e-benchmark.csv"));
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
    }

    private static void BuildLevel(string path)
    {
        using var writer = new LsmStore(path, LearningMode.Disabled);
        for (int table = 0; table < Tables; table++)
        {
            var batch = Enumerable.Range(table * PerTable, PerTable)
                .Select(i => new Mutation((ulong)i * 2, Value(i))).ToArray();
            writer.Commit(batch);
            writer.Flush();
        }
    }

    private static void RunPoint(string directory, string output)
    {
        using var csv = new StreamWriter(output) { AutoFlush = true };
        csv.WriteLine("cached_blocks_per_table,repeat,path,queries,total_ns,p99_ns,sstable_block_reads");
        var random = new Random(507);
        var trace = Enumerable.Range(0, Queries).Select(i =>
            (ulong)random.Next(Tables * PerTable) * 2 + (ulong)(i & 1)).ToArray();

        foreach (int cache in new[] { 0, 1, 4 })
        {
            using (var check = new LsmStore(directory, LearningMode.Offline, readOnlyLevel: true, cacheBlocks: cache))
            {
                if (!check.HasLevelModel || check.LearnedTableCount != Tables)
                    throw new InvalidOperationException("Expected validated models for disjoint ranges.");
                foreach (ulong key in trace.Append(0UL).Append(ulong.MaxValue))
                    for (int route = 0; route < PointModes; route++)
                        CheckPoint(check, key, route);
                if (check.Get(2, 0).Kind != LookupKind.Missing)
                    throw new InvalidOperationException("Level routing violated snapshot visibility.");
                try
                {
                    check.Commit([new Mutation(1, [1])]);
                    throw new Exception("Read-only mode accepted a write.");
                }
                catch (InvalidOperationException)
                {
                    // An immutable model cannot be used after its tables change.
                }
            }

            for (int repeat = 0; repeat < 5; repeat++)
            {
                for (int order = 0; order < PointModes; order++)
                {
                    int route = (repeat + order) % PointModes;
                    using var store = new LsmStore(directory, LearningMode.Offline,
                        readOnlyLevel: true, cacheBlocks: cache);
                    foreach (ulong key in trace)
                        _ = store.Get(key, store.Snapshot, route != 0, route >= 2, route == 3);
                    long reads = store.BlockReads;
                    var times = new long[trace.Length];
                    long begin = Stopwatch.GetTimestamp();
                    for (int i = 0; i < trace.Length; i++)
                    {
                        long start = Stopwatch.GetTimestamp();
                        _ = store.Get(trace[i], store.Snapshot, route != 0, route >= 2, route == 3);
                        times[i] = Elapsed(start);
                    }
                    long total = Elapsed(begin);
                    string label = route switch
                    {
                        0 => "fence-files",
                        1 => "file-model",
                        2 => "level-fence-file-model",
                        _ => "level-model"
                    };
                    csv.WriteLine(FormattableString.Invariant(
                        $"{cache},{repeat + 1},{label},{trace.Length},{total},{P99(times)},{store.BlockReads - reads}"));
                }
            }
        }
    }

    private static void CheckPoint(LsmStore store, ulong key, int route)
    {
        var actual = store.Get(key, store.Snapshot, route != 0, route >= 2, route == 3);
        bool found = key % 2 == 0 && key < (ulong)(Tables * PerTable) * 2;
        if (found ? actual.Kind != LookupKind.Found || actual.Value is null ||
            BinaryPrimitives.ReadInt32LittleEndian(actual.Value) != (int)(key / 2)
            : actual.Kind != LookupKind.Missing)
            throw new InvalidOperationException("Level point lookup differs from expected.");
    }

    private static void RunWorkloadE(DirectoryInfo scratch, string output)
    {
        using var csv = new StreamWriter(output) { AutoFlush = true };
        csv.WriteLine("repeat,path,scans,inserts,rows_returned,total_ns,scan_p99_ns,insert_p99_ns");
        // Use the E operation mix, Zipfian request ranks, and uniform scan lengths 1–100.
        const int initial = 2048;
        const int operations = 400;
        var random = new Random(507);
        var select = new double[initial];
        double mass = 0;
        for (int i = 0; i < select.Length; i++)
        {
            mass += 1 / Math.Pow(i + 1, 0.99);
            select[i] = mass;
        }
        var trace = new (bool Insert, int Rank, int Limit)[operations];
        for (int i = 0; i < operations; i++)
        {
            int rank = Array.BinarySearch(select, random.NextDouble() * mass);
            trace[i] = (i % 20 == 0, rank < 0 ? ~rank : rank, random.Next(1, 101));
        }

        for (int repeat = 0; repeat < 5; repeat++)
        {
            for (int order = 0; order < 2; order++)
            {
                bool learned = (repeat + order) % 2 == 1;
                string directory = scratch.CreateSubdirectory($"e-{repeat}-{order}").FullName;
                BuildWorkloadE(directory, initial);
                using var store = new LsmStore(directory, LearningMode.Offline);
                var expected = new int[initial + operations];
                for (int i = 0; i < initial; i++)
                    expected[i] = i;
                Array.Sort(expected, 0, initial, Comparer<int>.Create((a, b) => Key(a).CompareTo(Key(b))));
                int present = initial;
                var scans = new List<long>();
                var inserts = new List<long>();
                int returned = 0;
                long begin = Stopwatch.GetTimestamp();
                foreach (var request in trace)
                {
                    long start = Stopwatch.GetTimestamp();
                    if (request.Insert)
                    {
                        int ordinal = present;
                        byte[] value = Value(ordinal, 1000);
                        store.Commit([new Mutation(Key(ordinal), value)]);
                        inserts.Add(Elapsed(start));
                        int insertion = BinarySearch(expected, present, Key(ordinal));
                        Array.Copy(expected, insertion, expected, insertion + 1, present - insertion);
                        expected[insertion] = ordinal;
                        present++;
                    }
                    else
                    {
                        ulong startKey = Key(request.Rank);
                        int first = BinarySearch(expected, present, startKey);
                        var rows = store.Scan(startKey, request.Limit, store.Snapshot, learned);
                        scans.Add(Elapsed(start));
                        returned += rows.Count;
                        if (rows.Count != Math.Min(request.Limit, present - first))
                            throw new InvalidOperationException("Workload E scan length mismatch.");
                        for (int i = 0; i < rows.Count; i++)
                        {
                            int ordinal = expected[first + i];
                            if (rows[i].Key != Key(ordinal) ||
                                BinaryPrimitives.ReadInt32LittleEndian(rows[i].Value) != ordinal)
                                throw new InvalidOperationException("Workload E scan mismatch.");
                        }
                    }
                }
                long total = Elapsed(begin);
                csv.WriteLine(FormattableString.Invariant(
                    $"{repeat + 1},{(learned ? "learned-seek" : "fence-seek")},{scans.Count},{inserts.Count},{returned},{total},{P99(scans.ToArray())},{P99(inserts.ToArray())}"));
            }
        }
    }

    private static void BuildWorkloadE(string directory, int initial)
    {
        using var writer = new LsmStore(directory, LearningMode.Disabled);
        for (int begin = 0; begin < initial; begin += 256)
        {
            var batch = Enumerable.Range(begin, 256)
                .Select(i => new Mutation(Key(i), Value(i, 1000))).ToArray();
            writer.Commit(batch);
            writer.Flush();
        }
    }

    private static int BinarySearch(int[] ordinals, int count, ulong key)
    {
        int lo = 0;
        int hi = count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Key(ordinals[mid]) < key)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    // Odd multiplication permutes unsigned keys without collisions and scatters insert order.
    private static ulong Key(int ordinal) => unchecked((ulong)ordinal * 0x9e3779b97f4a7c15UL);

    private static byte[] Value(int ordinal, int length = sizeof(int))
    {
        var bytes = new byte[length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, ordinal);
        return bytes;
    }

    private static long Elapsed(long start) => (long)Stopwatch.GetElapsedTime(start).TotalNanoseconds;

    private static long P99(long[] samples)
    {
        Array.Sort(samples);
        return samples[(int)Math.Ceiling(samples.Length * 0.99) - 1];
    }
}

