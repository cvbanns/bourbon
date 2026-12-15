using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Bourbon;

internal sealed class LsmStore : IDisposable
{
    internal sealed record Manifest(ulong FlushedSequence, string[] Tables);

    private const int RecordBytes = 24;
    private const int DigestBytes = 32;
    private const int MaxBatch = 100_000;
    private readonly string directory;
    private readonly ValueLog values;
    private readonly ModelScheduler scheduler;
    private readonly LevelIndex? levelIndex;
    private readonly bool readOnlyLevel;
    private readonly int cacheBlocks;
    private readonly FileStream wal;
    private readonly List<Record> memory = [];
    private readonly List<Sstable> tables = [];
    private Manifest manifest = new(0, []);
    private ulong sequence;
    private bool disposed;
    private bool writeFailed;

    internal LsmStore(string directory, LearningMode mode = LearningMode.CostBenefit,
        TimeSpan? learningWait = null, int queueCapacity = 16, double trainingNsPerRecord = 500, long trainingRecordBudget = long.MaxValue,
        bool readOnlyLevel = false, int cacheBlocks = 0)
    {
        this.directory = directory;
        this.readOnlyLevel = readOnlyLevel;
        ArgumentOutOfRangeException.ThrowIfNegative(cacheBlocks);
        this.cacheBlocks = cacheBlocks;
        Directory.CreateDirectory(directory);
        if (File.Exists(ManifestPath))
            manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(ManifestPath))
                ?? throw new InvalidDataException("Missing manifest contents.");
        sequence = manifest.FlushedSequence;
        string valuePath = Path.Combine(directory, "lsm-values.log");
        if (sequence != 0 && !File.Exists(valuePath))
            throw new InvalidDataException("Missing committed value log.");

        values = new ValueLog(valuePath);
        try
        {
            wal = new FileStream(Path.Combine(directory, "WAL"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.Read);
            try
            {
                foreach (string id in manifest.Tables)
                {
                    if (!Guid.TryParseExact(id, "N", out _))
                        throw new InvalidDataException("Invalid manifest table identifier.");
                    tables.Add(Sstable.Open(TablePath(id), mode == LearningMode.Offline ? Model.DefaultError : null, cacheBlocks: cacheBlocks));
                }

                Replay();
                if (readOnlyLevel && memory.Count == 0)
                    levelIndex = LevelIndex.Build(tables);
                scheduler = new ModelScheduler(mode, learningWait ?? TimeSpan.FromMilliseconds(50),
                    queueCapacity, trainingNsPerRecord, trainingRecordBudget);
                for (int i = 0; i < tables.Count; i++)
                    scheduler.Enqueue(TablePath(manifest.Tables[i]), tables[i]);
            }
            catch
            {
                wal.Dispose();
                throw;
            }
        }
        catch
        {
            foreach (Sstable table in tables)
                table.Dispose();
            values.Dispose();
            throw;
        }
    }

    private string ManifestPath => Path.Combine(directory, "MANIFEST");
    private string TablePath(string id) => Path.Combine(directory, id + ".sst");
    internal ulong Snapshot => sequence;
    internal int TableCount => tables.Count;
    internal bool HasLevelModel => levelIndex is not null;
    internal long BlockReads => tables.Sum(table => table.BlockReads);
    internal int LearnedTableCount => tables.Count(table => table.Learned);
    internal (int Published, int Dropped, int Discarded, int Failed) LearningMetrics => scheduler.Metrics;
    internal int LearningValidationFailures => scheduler.ValidationFailures;
    internal (int Evicted, long Deferrals) LearningQueue => scheduler.Queueing;
    internal TableStats TableStatistics(int index) => tables[index].Statistics;
    internal (long TrainingNs, int Rejected, long AdmittedRecords) LearningWork => scheduler.Work;
    internal (long Modeled, long Baseline) LookupCounts { get; private set; }

    internal ulong Commit(ReadOnlySpan<Mutation> mutations)
    {
        EnsureWritable();
        if (readOnlyLevel)
            throw new InvalidOperationException("Read-only level mode cannot change tables.");
        if (mutations.IsEmpty)
            return sequence;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(mutations.Length, MaxBatch);

        var unique = new Dictionary<ulong, byte[]?>();
        foreach (Mutation mutation in mutations)
            unique[mutation.Key] = mutation.Value;
        ulong next = checked(sequence + 1);
        var records = new List<Record>(unique.Count);
        foreach (var (key, value) in unique)
            records.Add(new Record(key, next, value is null ? null : values.Append(value)));

        values.Flush();
        try
        {
            AppendBatch(next, records);
            wal.Flush(flushToDisk: true);
        }
        catch
        {
            writeFailed = true;
            throw;
        }

        memory.AddRange(records);
        sequence = next;
        return sequence;
    }

    internal (LookupKind Kind, byte[]? Value) Get(ulong key, ulong snapshot, bool useModel = true, bool useLevel = true, bool useLevelPrediction = true)
    {
        EnsureWritable();
        ArgumentOutOfRangeException.ThrowIfGreaterThan(snapshot, sequence);
        if (useLevel && useModel && levelIndex is not null)
        {
            Lookup result = levelIndex.Route(key, useLevelPrediction)?.Get(key, snapshot, useModel) ?? new Lookup(LookupKind.Missing);
            return (result.Kind, result.Kind == LookupKind.Found ? values.Read(result.Pointer) : null);
        }

        for (int i = memory.Count - 1; i >= 0; i--)
        {
            Record record = memory[i];
            if (record.Key == key && record.Sequence <= snapshot)
                return record.ValuePointer is ulong pointer
                    ? (LookupKind.Found, values.Read(pointer))
                    : (LookupKind.Deleted, null);
        }

        foreach (Sstable table in tables)
        {
            Lookup lookup = table.Get(key, snapshot, useModel, out bool modeled);
            var counts = LookupCounts;
            LookupCounts = modeled ? (counts.Modeled + 1, counts.Baseline)
                : (counts.Modeled, counts.Baseline + 1);
            if (lookup.Kind != LookupKind.Missing)
                return (lookup.Kind, lookup.Kind == LookupKind.Found ? values.Read(lookup.Pointer) : null);
        }

        return (LookupKind.Missing, null);
    }

    internal List<(ulong Key, byte[] Value)> Scan(ulong start, int limit, ulong snapshot, bool useModel = true)
    {
        EnsureWritable();
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(snapshot, sequence);
        var results = new List<(ulong, byte[])>();
        if (limit == 0)
            return results;

        var sources = new List<IEnumerator<Record>>(tables.Count + 1);
        var pending = new PriorityQueue<IEnumerator<Record>, (ulong Key, ulong NewestFirst)>();
        void Add(IEnumerable<Record> source)
        {
            var iterator = source.GetEnumerator();
            sources.Add(iterator);
            Advance(iterator);
        }

        void Advance(IEnumerator<Record> iterator)
        {
            if (iterator.MoveNext())
            {
                Record record = iterator.Current;
                pending.Enqueue(iterator, (record.Key, ulong.MaxValue - record.Sequence));
            }
        }

        try
        {
            Add(memory.Where(record => record.Key >= start)
                .OrderBy(record => record.Key).ThenByDescending(record => record.Sequence));
            foreach (Sstable source in tables)
                Add(source.ScanFrom(start, useModel));

            ulong? resolvedKey = null;
            while (pending.TryDequeue(out var iterator, out _))
            {
                Record record = iterator.Current;
                if (resolvedKey != record.Key && record.Sequence <= snapshot)
                {
                    resolvedKey = record.Key;
                    if (record.ValuePointer is ulong pointer)
                    {
                        results.Add((record.Key, values.Read(pointer)));
                        if (results.Count == limit)
                            break;
                    }
                }

                Advance(iterator);
            }
        }
        finally
        {
            foreach (var iterator in sources)
                iterator.Dispose();
        }

        return results;
    }

    internal void Flush(Action<CommitStage>? publicationProbe = null)
    {
        EnsureWritable();
        if (readOnlyLevel)
            throw new InvalidOperationException("Read-only level mode cannot change tables.");
        if (memory.Count == 0)
            return;
        string id = Guid.NewGuid().ToString("N");
        using var pending = Publish(id, Ordered(memory), [id, .. manifest.Tables], publicationProbe);
        Sstable table = pending.Take();
        tables.Insert(0, table);
        scheduler.Enqueue(TablePath(id), table);
        memory.Clear();
    }

    internal void Compact(Action<CommitStage>? publicationProbe = null)
    {
        EnsureWritable();
        if (readOnlyLevel)
            throw new InvalidOperationException("Read-only level mode cannot change tables.");
        if (tables.Count < 2)
            return;
        string id = Guid.NewGuid().ToString("N");
        var records = Ordered(tables.SelectMany(table => table.ReadRecords()));
        using var pending = Publish(id, records, [id], publicationProbe);
        foreach (Sstable table in tables)
            scheduler.Retire(table);
        tables.Clear();
        Sstable merged = pending.Take();
        tables.Add(merged);
        scheduler.Enqueue(TablePath(id), merged);
    }

    private Publication Publish(string id, Record[] records, string[] nextTables, Action<CommitStage>? publicationProbe)
    {
        Sstable.Write(TablePath(id), records, Sstable.DefaultRecordsPerBlock, flushToDisk: true);
        var pending = new Publication(Sstable.Open(TablePath(id), cacheBlocks: cacheBlocks));
        string temp = Path.Combine(directory, id + ".manifest");
        try
        {
            ulong flushedSequence = records.Max(record => record.Sequence);
            var next = new Manifest(flushedSequence, nextTables);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(next));
                stream.Flush(flushToDisk: true);
            }

            publicationProbe?.Invoke(CommitStage.BeforePublish);
            File.Move(temp, ManifestPath, overwrite: true);
            publicationProbe?.Invoke(CommitStage.AfterPublish);
            manifest = next;
            return pending;
        }
        catch
        {
            writeFailed = true;
            pending.Dispose();
            throw;
        }
    }

    private static Record[] Ordered(IEnumerable<Record> records) =>
        records.OrderBy(record => record.Key).ThenByDescending(record => record.Sequence).ToArray();

    private void AppendBatch(ulong batchSequence, List<Record> records)
    {
        var frame = new byte[4 + 8 + records.Count * RecordBytes + DigestBytes];
        Span<byte> payload = frame.AsSpan(0, frame.Length - DigestBytes);
        BinaryPrimitives.WriteInt32LittleEndian(payload, records.Count);
        BinaryPrimitives.WriteUInt64LittleEndian(payload[4..], batchSequence);
        for (int i = 0; i < records.Count; i++)
        {
            Record record = records[i];
            Span<byte> bytes = payload[(12 + i * RecordBytes)..];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, record.Key);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], record.ValuePointer.GetValueOrDefault());
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[16..], record.ValuePointer.HasValue ? 1UL : 0UL);
        }

        SHA256.HashData(payload, frame.AsSpan(payload.Length));
        wal.Position = wal.Length;
        wal.Write(frame);
    }

    private void Replay()
    {
        Span<byte> header = stackalloc byte[4];
        Span<byte> digest = stackalloc byte[DigestBytes];
        ulong previous = 0;
        while (wal.Position < wal.Length)
        {
            long start = wal.Position;
            if (wal.Length - start < header.Length)
            {
                TrimTail(start);
                break;
            }

            wal.ReadExactly(header);
            int count = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (count is < 1 or > MaxBatch)
                throw new InvalidDataException("Invalid WAL record count.");
            int payloadLength = 12 + count * RecordBytes;
            if (wal.Length - start < payloadLength + DigestBytes)
            {
                TrimTail(start);
                break;
            }

            var frame = new byte[payloadLength + DigestBytes];
            header.CopyTo(frame);
            wal.ReadExactly(frame.AsSpan(header.Length));
            SHA256.HashData(frame.AsSpan(0, payloadLength), digest);
            if (!digest.SequenceEqual(frame.AsSpan(payloadLength)))
                throw new InvalidDataException("WAL checksum mismatch.");

            ulong batchSequence = BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(4));
            if (batchSequence != checked(previous + 1))
                throw new InvalidDataException("WAL sequence discontinuity.");
            previous = batchSequence;
            if (batchSequence <= manifest.FlushedSequence)
                continue;

            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> bytes = frame.AsSpan(12 + i * RecordBytes);
                ulong key = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
                ulong pointer = BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]);
                ulong tag = BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]);
                ulong? value = tag switch
                {
                    0 when pointer == 0 => null,
                    1 => pointer,
                    _ => throw new InvalidDataException("Invalid WAL record tag.")
                };
                memory.Add(new Record(key, batchSequence, value));
            }

            sequence = batchSequence;
        }

        if (previous < manifest.FlushedSequence)
            throw new InvalidDataException("WAL is missing published history.");
    }

    private void TrimTail(long start)
    {
        wal.SetLength(start);
        wal.Flush(flushToDisk: true);
    }

    private void EnsureWritable()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (writeFailed)
            throw new InvalidOperationException("Reopen the store after a WAL write failure.");
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        scheduler.Dispose();
        foreach (Sstable table in tables)
            table.Dispose();
        wal.Dispose();
        values.Dispose();
    }

    private sealed class Publication(Sstable table) : IDisposable
    {
        private Sstable? owned = table;
        internal Sstable Take()
        {
            Sstable result = owned ?? throw new InvalidOperationException("Table already taken.");
            owned = null;
            return result;
        }

        public void Dispose() => owned?.Dispose();
    }
}
