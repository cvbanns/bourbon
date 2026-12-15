namespace Bourbon;

internal static class SstableChecks
{
    internal static void Run()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("bourbon-sstable-");
        try
        {
            string path = Path.Combine(directory.FullName, "unique.sst");
            Record[] records = Enumerable.Range(0, 53)
                .Select(i => new Record((ulong)i * 3, (ulong)i % 5, i % 4 == 0 ? null : (ulong)i))
                .ToArray();
            Sstable.Write(path, records, 19);
            Model? model;

            var expected = new Table(records, 8);
            using (var table = Sstable.Open(path, 8))
            {
                model = table.TrainedModel;
                Require(table.Learned && table.Count == records.Length, "Learned reopen");
                for (int i = 0; i < records.Length; i++)
                    Require(table.ReadRecord(i) == records[i], $"Physical ordinal {i}");

                for (ulong key = 0; key <= records[^1].Key + 3; key++)
                {
                    for (ulong snapshot = 0; snapshot < 6; snapshot++)
                    {
                        Lookup result = expected.Get(key, snapshot, false);
                        Require(table.Get(key, snapshot, true) == result, "Learned disk point lookup");
                        Require(table.Get(key, snapshot, false) == result, "Conventional disk point lookup");
                        Require(table.Get(key, snapshot, true, readChunks: true) == result, "Chunk point lookup");
                    }
                }
            }

            using (var table = Sstable.Open(path))
            {
                Require(!table.Learned, "Conventional reopen");
                Require(table.ReadRecord(records.Length - 1) == records[^1], "Short final block");
            }

            CheckFilters(directory.FullName, records, expected);

            string versionPath = Path.Combine(directory.FullName, "versions.sst");
            Sstable.Write(versionPath, [new(1, 3, null), new(1, 2, 0), new(1, 1, 7)], 1);
            using (var table = Sstable.Open(versionPath, 8))
            {
                Require(!table.Learned, "Version run spanning blocks falls back");
                Require(table.Get(1, 3, true).Kind == LookupKind.Deleted, "Tombstone on disk");
                Require(table.Get(1, 2, true) == new Lookup(LookupKind.Found, 0), "Pointer zero on disk");
                Require(table.Get(1, 1, true) == new Lookup(LookupKind.Found, 7), "Old snapshot on disk");
            }

            string emptyPath = Path.Combine(directory.FullName, "empty.sst");
            Sstable.Write(emptyPath, [], 1);
            using (var table = Sstable.Open(emptyPath, 0))
                Require(table.Get(1, 1, true).Kind == LookupKind.Missing, "Empty file");

            using (var stream = File.Open(path, FileMode.Open, FileAccess.Write))
            {
                stream.Position = 24;
                stream.WriteByte(255);
            }

            using (var table = Sstable.Open(path))
            {
                RejectInvalidData(() => table.ReadRecord(0), "Block corruption");
                Require(table.Install(model), "Attach pre-corruption model");
                RejectInvalidData(() => table.Get(0, 5, true, readChunks: true), "Chunk corruption");
            }
            RejectInvalidData(() => Sstable.Open(path, 8).Dispose(), "Model training on corrupt data");

            using (var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
            {
                stream.Position = stream.Length - 1;
                int original = stream.ReadByte();
                stream.Position--;
                stream.WriteByte((byte)(original ^ 1));
            }
            RejectInvalidData(() => Sstable.Open(path).Dispose(), "Corrupt fence and chunk index checksum");

            using (var stream = File.Open(path, FileMode.Open, FileAccess.Write))
                stream.SetLength(stream.Length - 1);
            RejectInvalidData(() => Sstable.Open(path).Dispose(), "Truncated file");
        }
        finally
        {
            File.Delete(Path.Combine(directory.FullName, "unique.sst"));
            File.Delete(Path.Combine(directory.FullName, "versions.sst"));
            File.Delete(Path.Combine(directory.FullName, "empty.sst"));
            directory.Delete();
        }
    }

    // Format 3 filters must never reject a stored key. They should reject most gap keys, and
    // format 2 files must stay readable, with gap misses reaching the conventional fallback.
    private static void CheckFilters(string directory, Record[] records, Table expected)
    {
        string v2 = Path.Combine(directory, "format2.sst");
        Sstable.Write(v2, records, 19, format: 2);
        using (var table = Sstable.Open(v2, 8))
        {
            Require(table.Learned, "Format 2 reopen");
            for (ulong key = 0; key <= records[^1].Key + 3; key++)
                Require(table.Get(key, 5, true) == expected.Get(key, 5, false), "Format 2 lookup");
            TableStats stats = table.Statistics;
            Require(stats.FilterRejections == 0 && stats.ModelFallbacks > 0,
                "Format 2 has no filters and falls back on gap misses");
        }
        File.Delete(v2);

        string dense = Path.Combine(directory, "filters.sst");
        Record[] wide = Enumerable.Range(0, 4096)
            .Select(i => new Record((ulong)i * 1000 + 17, 1, (ulong)i)).ToArray();
        Sstable.Write(dense, wide, 64);
        using (var table = Sstable.Open(dense, 8))
        {
            foreach (Record record in wide)
                Require(table.Get(record.Key, 1, true).Kind == LookupKind.Found, "No filter false negatives");
            Require(table.Statistics.FilterRejections == 0, "Stored keys pass every filter");

            int misses = 0;
            foreach (Record record in wide)
            {
                Require(table.Get(record.Key + 1, 1, true).Kind == LookupKind.Missing, "Gap miss");
                misses++;
            }
            TableStats stats = table.Statistics;
            double falsePositive = 1 - stats.FilterRejections / (double)misses;
            Require(falsePositive < 0.05, $"Filter false-positive rate {falsePositive:P1} is too high");
            Require(stats.ModelFallbacks == misses - stats.FilterRejections,
                "Only filter false positives reach the fallback");
        }
        File.Delete(dense);
    }

    private static void RejectInvalidData(Action action, string scenario)
    {
        try
        {
            action();
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException(scenario);
    }

    private static void Require(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException(scenario);
    }
}



