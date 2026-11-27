namespace Bourbon;

internal static class RangeChecks
{
    internal static void Run()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("bourbon-range-");
        try
        {
            string path = Path.Combine(directory.FullName, "seek.sst");
            ulong[] keys = [0, 3, 8, 100, 101, 102, 500, ulong.MaxValue - 1, ulong.MaxValue];
            Record[] records = keys.Select(key => new Record(key, 1, key)).ToArray();
            Sstable.Write(path, records, 3);
            using (var table = Sstable.Open(path, 0))
            {
                Require(table.Learned, "Test requires a learned table.");
                foreach (ulong start in Enumerable.Range(0, 502).Select(key => (ulong)key)
                    .Append(ulong.MaxValue - 2).Append(ulong.MaxValue))
                {
                    var expected = records.Where(record => record.Key >= start);
                    Require(table.ScanFrom(start, true).SequenceEqual(expected), $"Learned lower bound at {start}");
                    Require(table.ScanFrom(start, false).SequenceEqual(expected), $"Fence lower bound at {start}");
                }
            }

            using (var store = new LsmStore(directory.FullName, LearningMode.Disabled))
            {
                store.Commit([new(2, [20]), new(4, [40]), new(8, [80]), new(ulong.MaxValue, [99])]);
                store.Flush();
                store.Commit([new(2, [21]), new(4, null), new(5, [50])]);
                store.Flush();
            }

            using (var store = new LsmStore(directory.FullName, LearningMode.Offline))
            {
                Require(store.LearnedTableCount == 2, "Both source tables have trained models.");
                store.Commit([new(2, null), new(4, [41]), new(7, [70])]);
                CheckScans(store);
                store.Flush();
                CheckScans(store);
                store.Compact();
                CheckScans(store);
            }

            using (var store = new LsmStore(directory.FullName, LearningMode.Offline))
                CheckScans(store);
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    private static void CheckScans(LsmStore store)
    {
        foreach (bool useModel in new[] { false, true })
        {
            Check(store.Scan(0, 10, 0, useModel), []);
            Check(store.Scan(3, 10, 1, useModel), [(4, 40), (8, 80), (ulong.MaxValue, 99)]);
            Check(store.Scan(2, 3, 2, useModel), [(2, 21), (5, 50), (8, 80)]);
            Check(store.Scan(0, 3, 3, useModel), [(4, 41), (5, 50), (7, 70)]);
            Check(store.Scan(5, 0, 3, useModel), []);
            Check(store.Scan(ulong.MaxValue, 1, 3, useModel), [(ulong.MaxValue, 99)]);
        }
    }

    private static void Check(List<(ulong Key, byte[] Value)> actual, (ulong Key, byte Value)[] expected) =>
        Require(actual.Select(entry => (entry.Key, entry.Value.Single())).SequenceEqual(expected),
            "Merged snapshot range mismatch.");

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

