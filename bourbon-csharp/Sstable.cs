using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace Bourbon;

internal sealed class Sstable : IDisposable
{
    internal const int RecordSize = 32;
    internal const int DefaultRecordsPerBlock = 64;
    private const int HeaderSize = 24;
    private const int DigestSize = 32;
    private const int MaxRecordsPerBlock = 4096;
    private const int RecordsPerChunk = 8;
    // Format 3: fences, chunk digests and per-block Bloom filters. Format 2: fences and chunk
    // digests. Format 1: blocks only. All three remain readable; new files use format 3.
    internal const int CurrentFormat = 3;
    private static ReadOnlySpan<byte> Magic => "BOURBON3"u8;
    private static ReadOnlySpan<byte> IndexedMagic => "BOURBON2"u8;
    private static ReadOnlySpan<byte> LegacyMagic => "BOURBON1"u8;

    private readonly SafeFileHandle handle;
    private readonly int count;
    private readonly int recordsPerBlock;
    private readonly ulong[]? fences;
    private readonly BlockCache? cache;
    private long blockReads;
    internal long BlockReads => Interlocked.Read(ref blockReads);
    private readonly byte[]? chunkDigests;
    private readonly byte[]? filters;
    private int ChunksPerBlock => ChunkCount(recordsPerBlock);
    private static int ChunkCount(int records) => (records + RecordsPerChunk - 1) / RecordsPerChunk;
    private static int BlockCount(int records, int blockSize) =>
        (int)((records + (long)blockSize - 1) / blockSize);
    private readonly object statsGate = new();
    private readonly long created = Stopwatch.GetTimestamp();
    private Model? model;
    private bool retired;
    private TableStats stats;
    private RecentLookups recent;
    private long lastLookup;

    internal RecentLookups Recent
    {
        get
        {
            lock (statsGate)
                return lastLookup == 0 ? default : recent.After(Stopwatch.GetElapsedTime(lastLookup));
        }
    }

    internal TimeSpan Age => Stopwatch.GetElapsedTime(created);
    internal TableStats Statistics { get { lock (statsGate) return stats; } }
    internal Model? TrainedModel => Volatile.Read(ref model);

    internal bool Install(Model? trained)
    {
        lock (statsGate)
        {
            if (retired || trained is null)
                return false;
            Volatile.Write(ref model, trained);
            return true;
        }
    }

    private Sstable(SafeFileHandle handle, int count, int recordsPerBlock, ulong[]? fences, byte[]? chunkDigests,
        byte[]? filters, int cacheBlocks)
    {
        this.filters = filters;
        this.handle = handle;
        this.count = count;
        this.recordsPerBlock = recordsPerBlock;
        this.fences = fences;
        cache = cacheBlocks == 0 ? null : new BlockCache(cacheBlocks);
        this.chunkDigests = chunkDigests;
    }

    internal int Count => count;
    internal bool Learned => TrainedModel is not null;

    internal static void Write(string path, ReadOnlySpan<Record> records, int recordsPerBlock, bool flushToDisk = false,
        int format = CurrentFormat)
    {
        if (format is not (2 or CurrentFormat))
            throw new ArgumentOutOfRangeException(nameof(format), "Only formats 2 and 3 can be written.");
        ArgumentOutOfRangeException.ThrowIfLessThan(recordsPerBlock, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(recordsPerBlock, MaxRecordsPerBlock);
        for (int i = 1; i < records.Length; i++)
        {
            if (!InOrder(records[i - 1], records[i]))
                throw new ArgumentException("Records must follow internal-key order.", nameof(records));
        }

        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        Span<byte> header = stackalloc byte[HeaderSize];
        header.Clear();
        (format == CurrentFormat ? Magic : IndexedMagic).CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], records.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], recordsPerBlock);
        stream.Write(header);

        var buffer = new byte[recordsPerBlock * RecordSize + DigestSize];
        int blocks = BlockCount(records.Length, recordsPerBlock);
        bool filtered = format == CurrentFormat;
        var index = new byte[IndexBytes(records.Length, recordsPerBlock, filtered)];
        int digestOffset = blocks * sizeof(ulong);
        int filterOffset = IndexBytes(records.Length, recordsPerBlock, filtered: false);
        int block = 0;
        int ordinal = 0;
        while (ordinal < records.Length)
        {
            int length = Math.Min(recordsPerBlock, records.Length - ordinal);
            Span<byte> payload = buffer.AsSpan(0, length * RecordSize);
            for (int i = 0; i < length; i++)
                Encode(records[ordinal + i], payload[(i * RecordSize)..]);

            SHA256.HashData(payload, buffer.AsSpan(payload.Length, DigestSize));
            stream.Write(buffer.AsSpan(0, payload.Length + DigestSize));
            BinaryPrimitives.WriteUInt64LittleEndian(index.AsSpan(block * sizeof(ulong)),
                records[ordinal + length - 1].Key);
            for (int first = 0; first < length; first += RecordsPerChunk)
            {
                int size = Math.Min(RecordsPerChunk, length - first) * RecordSize;
                SHA256.HashData(payload.Slice(first * RecordSize, size), index.AsSpan(digestOffset, DigestSize));
                digestOffset += DigestSize;
            }
            if (filtered)
            {
                Span<byte> filter = index.AsSpan(filterOffset, BlockFilter.Bytes(length));
                for (int i = 0; i < length; i++)
                    BlockFilter.Add(filter, records[ordinal + i].Key);
                filterOffset += filter.Length;
            }
            block++;
            ordinal += length;
        }

        Span<byte> indexDigest = stackalloc byte[DigestSize];
        SHA256.HashData(index, indexDigest);
        stream.Write(index);
        stream.Write(indexDigest);

        if (flushToDisk)
            stream.Flush(flushToDisk: true);
    }

    internal static Sstable Open(string path, int? modelError = null, CancellationToken cancellation = default, int cacheBlocks = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cacheBlocks);
        if (modelError is int error)
            ArgumentOutOfRangeException.ThrowIfNegative(error);
        SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            ReadExactly(handle, header, 0);
            int format = header[..8].SequenceEqual(Magic) ? 3
                : header[..8].SequenceEqual(IndexedMagic) ? 2
                : header[..8].SequenceEqual(LegacyMagic) ? 1 : 0;
            if (format == 0 || BinaryPrimitives.ReadUInt64LittleEndian(header[16..]) != 0)
                throw new InvalidDataException("Unsupported SSTable header.");
            bool indexed = format >= 2;

            int count = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            int recordsPerBlock = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
            if (count < 0 || recordsPerBlock is < 1 or > MaxRecordsPerBlock)
                throw new InvalidDataException("Invalid SSTable geometry.");

            int blockCount = BlockCount(count, recordsPerBlock);
            long dataEnd = HeaderSize + (long)count * RecordSize + (long)blockCount * DigestSize;
            int indexBytes = indexed ? IndexBytes(count, recordsPerBlock, filtered: format == 3) : 0;
            long expectedLength = dataEnd + (indexed ? indexBytes + (long)DigestSize : 0);
            if (RandomAccess.GetLength(handle) != expectedLength)
                throw new InvalidDataException("SSTable length does not match its header.");

            ulong[]? fences = null;
            byte[]? digests = null;
            byte[]? filters = null;
            if (indexed)
            {
                var index = new byte[indexBytes];
                Span<byte> checksum = stackalloc byte[DigestSize];
                Span<byte> expected = stackalloc byte[DigestSize];
                ReadExactly(handle, index, dataEnd);
                ReadExactly(handle, checksum, dataEnd + indexBytes);
                SHA256.HashData(index, expected);
                if (!checksum.SequenceEqual(expected))
                    throw new InvalidDataException("SSTable index checksum mismatch.");

                fences = new ulong[blockCount];
                for (int i = 0; i < fences.Length; i++)
                {
                    fences[i] = BinaryPrimitives.ReadUInt64LittleEndian(index.AsSpan(i * sizeof(ulong)));
                    if (i > 0 && fences[i] < fences[i - 1])
                        throw new InvalidDataException("Unsorted SSTable fences.");
                }
                int digestsEnd = IndexBytes(count, recordsPerBlock, filtered: false);
                digests = index[(blockCount * sizeof(ulong))..digestsEnd];
                if (format == 3)
                    filters = index[digestsEnd..];
            }

            var table = new Sstable(handle, count, recordsPerBlock, fences, digests, filters, cacheBlocks);
            if (modelError is null)
                return table;

            var keys = new ulong[count];
            var reader = new BlockReader(table);
            Record previous = default;
            for (int i = 0; i < count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                Record current = reader.Read(i);
                if (i > 0 && !InOrder(previous, current))
                    throw new InvalidDataException("Records violate internal-key order.");
                keys[i] = current.Key;
                previous = current;
            }

            table.model = Model.Train(keys, modelError.Value, cancellation);
            return table;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal IEnumerable<Record> ReadRecords()
    {
        var reader = new BlockReader(this);
        for (int i = 0; i < count; i++)
            yield return reader.Read(i);
    }

    internal IEnumerable<Record> ScanFrom(ulong key, bool useModel)
    {
        var reader = new BlockReader(this);
        int start = Seek(reader, key, useModel ? TrainedModel : null);
        for (int i = start; i < count; i++)
            yield return reader.Read(i);
    }

    private int Seek(BlockReader reader, ulong key, Model? selected)
    {
        if (count == 0 || (fences is not null && key > fences[^1]))
            return count;

        if (selected is not null)
        {
            var (begin, end) = selected.Window(key);
            int position = Table.LowerBound(reader.Read, key, begin, end);
            // A bound on stored keys alone gives no guarantee for a key in a gap.
            bool left = position > begin || begin == 0 || reader.Read(begin - 1).Key < key;
            bool right = position < end || end == count || reader.Read(end).Key >= key;
            if (left && right)
                return position;
        }

        if (fences is null)
            return Table.LowerBound(reader.Read, key, 0, count);

        int block = FindFence(key, fences);
        if (block == fences.Length)
            return count;

        int first = block * recordsPerBlock;
        return Table.LowerBound(reader.Read, key, first, first + Math.Min(count - first, recordsPerBlock));
    }

    internal Record ReadRecord(int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ordinal, count);
        return new BlockReader(this).Read(ordinal);
    }

    internal Lookup Get(ulong key, ulong snapshot, bool useModel, bool collectStatistics = true, bool readChunks = false)
    {
        return Get(key, snapshot, useModel, out _, collectStatistics, readChunks);
    }

    internal Lookup Get(ulong key, ulong snapshot, bool useModel, out bool modeled,
        bool collectStatistics = true, bool readChunks = false)
    {
        Model? selected = useModel ? TrainedModel : null;
        modeled = selected is not null;
        if (!collectStatistics)
            return Find(key, snapshot, selected, readChunks, out _, out _);

        long started = Stopwatch.GetTimestamp();
        Lookup result = Find(key, snapshot, selected, readChunks, out bool fellBack, out bool filtered);
        double elapsed = Stopwatch.GetElapsedTime(started).TotalNanoseconds;
        lock (statsGate)
        {
            bool positive = result.Kind != LookupKind.Missing;
            long now = Stopwatch.GetTimestamp();
            if (lastLookup != 0)
                recent = recent.After(Stopwatch.GetElapsedTime(lastLookup, now));
            recent = positive ? recent with { Positive = recent.Positive + 1 }
                : recent with { Negative = recent.Negative + 1 };
            lastLookup = now;
            stats = (selected is not null, positive) switch
            {
                (false, true) => stats with { BaselinePositive = stats.BaselinePositive + 1,
                    BaselinePositiveNs = stats.BaselinePositiveNs + elapsed },
                (false, false) => stats with { BaselineNegative = stats.BaselineNegative + 1,
                    BaselineNegativeNs = stats.BaselineNegativeNs + elapsed },
                (true, true) => stats with { ModelPositive = stats.ModelPositive + 1,
                    ModelPositiveNs = stats.ModelPositiveNs + elapsed },
                (true, false) => stats with { ModelNegative = stats.ModelNegative + 1,
                    ModelNegativeNs = stats.ModelNegativeNs + elapsed }
            };
            if (fellBack)
                stats = stats with { ModelFallbacks = stats.ModelFallbacks + 1,
                    ModelFallbackNs = stats.ModelFallbackNs + elapsed };
            if (filtered)
                stats = stats with { FilterRejections = stats.FilterRejections + 1 };
        }
        return result;
    }

    // A model window without an exact match is inconclusive, so it falls back to fence routing.
    private Lookup Find(ulong key, ulong snapshot, Model? selected, bool readChunks, out bool fellBack,
        out bool filtered)
    {
        fellBack = false;
        filtered = FilterExcludes(key);
        if (filtered)
            return new Lookup(LookupKind.Missing);
        BlockReader? reader = null;
        if (selected is not null)
        {
            var (begin, end) = selected.Window(key);
            Func<int, Record> read;
            if (readChunks && chunkDigests is not null)
                read = new ChunkReader(this).Read;
            else
            {
                reader = new BlockReader(this);
                read = reader.Read;
            }

            Lookup result = Table.Search(read, key, snapshot, begin, end);
            if (result.Kind != LookupKind.Missing)
                return result;
            fellBack = true;
        }

        reader ??= new BlockReader(this);
        if (fences is null)
            return Table.Search(reader.Read, key, snapshot, 0, count);

        int lo = FindFence(key, fences);
        for (int block = lo; block < fences.Length; block++)
        {
            int first = block * recordsPerBlock;
            int length = Math.Min(count - first, recordsPerBlock);
            Lookup result = Table.Search(reader.Read, key, snapshot, first, first + length);
            if (result.Kind != LookupKind.Missing)
                return result;
            if (fences[block] > key)
                break;
        }

        return new Lookup(LookupKind.Missing);
    }

    // Exact fence routing finds every block that could hold the key: the first block whose
    // fence is at or above it, plus following blocks while a version run continues. The lookup is
    // a definitive miss only if each of those blocks' filters rejects the key. Both the model and
    // the conventional path use this check.
    private bool FilterExcludes(ulong key)
    {
        if (filters is null || fences is null)
            return false;
        for (int block = FindFence(key, fences); block < fences.Length; block++)
        {
            if (BlockFilter.MayContain(FilterFor(block), key))
                return false;
            if (fences[block] > key)
                break;
        }
        return true;
    }

    private ReadOnlySpan<byte> FilterFor(int block)
    {
        int length = Math.Min(recordsPerBlock, count - block * recordsPerBlock);
        return filters!.AsSpan(block * BlockFilter.Bytes(recordsPerBlock), BlockFilter.Bytes(length));
    }

    private static int FindFence(ulong key, ulong[] fences)
    {
        int lo = 0;
        int hi = fences.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (fences[mid] < key)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public void Dispose()
    {
        lock (statsGate)
            retired = true;
        handle.Dispose();
    }

    private static bool InOrder(Record a, Record b) =>
        a.Key < b.Key || (a.Key == b.Key && a.Sequence > b.Sequence);

    private static int IndexBytes(int count, int blockSize, bool filtered)
    {
        int full = count / blockSize;
        int tail = count % blockSize;
        long chunks = (long)full * ChunkCount(blockSize) + ChunkCount(tail);
        long size = (long)BlockCount(count, blockSize) * sizeof(ulong) + chunks * DigestSize;
        if (filtered)
            size += (long)full * BlockFilter.Bytes(blockSize) + (tail > 0 ? BlockFilter.Bytes(tail) : 0);
        if (size > Array.MaxLength)
            throw new InvalidDataException("SSTable index exceeds the supported size.");
        return (int)size;
    }

    internal static Record Decode(ReadOnlySpan<byte> bytes)
    {
        ulong key = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]);
        ulong pointer = BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]);
        ulong tag = BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..]);
        return tag switch
        {
            0 when pointer == 0 => new Record(key, sequence, null),
            1 => new Record(key, sequence, pointer),
            _ => throw new InvalidDataException("Invalid SSTable record tag.")
        };
    }

    private long BlockOffset(int block) =>
        HeaderSize + (long)block * (recordsPerBlock * RecordSize + DigestSize);

    private sealed class ChunkReader(Sstable table)
    {
        private readonly byte[] buffer = new byte[RecordsPerChunk * RecordSize];
        private int loadedChunk = -1;

        internal Record Read(int ordinal)
        {
            int block = ordinal / table.recordsPerBlock;
            int withinBlock = ordinal % table.recordsPerBlock;
            int chunk = withinBlock / RecordsPerChunk;
            int index = block * table.ChunksPerBlock + chunk;
            if (index != loadedChunk)
            {
                int first = chunk * RecordsPerChunk;
                int blockLength = Math.Min(table.recordsPerBlock, table.count - block * table.recordsPerBlock);
                int length = Math.Min(RecordsPerChunk, blockLength - first) * RecordSize;
                Span<byte> payload = buffer.AsSpan(0, length);
                ReadExactly(table.handle, payload, table.BlockOffset(block) + first * RecordSize);
                Span<byte> digest = stackalloc byte[DigestSize];
                SHA256.HashData(payload, digest);
                if (!digest.SequenceEqual(table.chunkDigests!.AsSpan(index * DigestSize, DigestSize)))
                    throw new InvalidDataException("SSTable chunk checksum mismatch.");
                loadedChunk = index;
            }

            return Decode(buffer.AsSpan(withinBlock % RecordsPerChunk * RecordSize, RecordSize));
        }
    }

    internal static void Encode(Record record, Span<byte> bytes)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, record.Key);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], record.Sequence);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[16..], record.ValuePointer.GetValueOrDefault());
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[24..], record.ValuePointer.HasValue ? 1UL : 0UL);
    }

    internal static void ReadExactly(SafeFileHandle handle, Span<byte> destination, long offset)
    {
        while (!destination.IsEmpty)
        {
            int read = RandomAccess.Read(handle, destination, offset);
            if (read == 0)
                throw new InvalidDataException("Unexpected end of SSTable.");
            offset += read;
            destination = destination[read..];
        }
    }

    private sealed class BlockReader(Sstable table)
    {
        private readonly byte[]? reusable = table.cache is null
            ? new byte[table.recordsPerBlock * RecordSize + DigestSize] : null;
        private byte[]? loaded;
        private int loadedBlock = -1;

        internal Record Read(int ordinal)
        {
            int block = ordinal / table.recordsPerBlock;
            if (block != loadedBlock)
            {
                if (table.cache is null)
                    loaded = Load(block, reusable);
                else
                    loaded = table.cache.Get(block, () => Load(block, null));
                loadedBlock = block;
            }
            return Decode(loaded!.AsSpan(ordinal % table.recordsPerBlock * RecordSize, RecordSize));
        }

        private byte[] Load(int block, byte[]? buffer)
        {
            int first = block * table.recordsPerBlock;
            int length = Math.Min(table.recordsPerBlock, table.count - first) * RecordSize;
            buffer ??= new byte[length + DigestSize];
            Interlocked.Increment(ref table.blockReads);
            ReadExactly(table.handle, buffer.AsSpan(0, length + DigestSize), table.BlockOffset(block));

            Span<byte> digest = stackalloc byte[DigestSize];
            SHA256.HashData(buffer.AsSpan(0, length), digest);
            if (!digest.SequenceEqual(buffer.AsSpan(length, DigestSize)))
                throw new InvalidDataException("SSTable block checksum mismatch.");
            return buffer;
        }
    }
}
