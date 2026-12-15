using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Bourbon;

// Conventional compressed-block comparison format for immutable benchmark images.
// Format BOURCMP2 stores a Bloom filter per block (same filter as Sstable format 3), so the
// layout comparison holds the filter policy constant.
internal sealed class CompressedTable : IDisposable
{
    private readonly record struct Block(ulong Fence, long Offset, int Length, int Count, byte[] Filter);
    private static ReadOnlySpan<byte> Magic => "BOURCMP2"u8;
    private const int HeaderSize = 16;
    private const int RecordSize = 32;
    private const int BlockHeaderSize = 16;
    private const int DigestSize = 32;
    private readonly SafeFileHandle handle;
    private readonly Block[] blocks;

    private CompressedTable(SafeFileHandle handle, Block[] blocks)
    {
        this.handle = handle;
        this.blocks = blocks;
    }

    internal static void Write(string path, ReadOnlySpan<Record> records, int blockSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(blockSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(blockSize, 4096);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        int count = (int)((records.Length + (long)blockSize - 1) / blockSize);
        Span<byte> header = stackalloc byte[HeaderSize];
        header.Clear();
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], count);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], blockSize);
        stream.Write(header);
        using var indexHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        indexHash.AppendData(header);

        var payload = new byte[blockSize * RecordSize];
        var compressed = new byte[BrotliEncoder.GetMaxCompressedLength(payload.Length)];
        Span<byte> metadata = stackalloc byte[BlockHeaderSize];
        Span<byte> digest = stackalloc byte[DigestSize];
        for (int i = 0; i < count; i++)
        {
            var entries = records.Slice(i * blockSize, Math.Min(blockSize, records.Length - i * blockSize));
            var bytes = payload.AsSpan(0, entries.Length * RecordSize);
            for (int j = 0; j < entries.Length; j++)
                Sstable.Encode(entries[j], bytes[(j * RecordSize)..]);
            if (!BrotliEncoder.TryCompress(bytes, compressed, out int length, quality: 1, window: 15))
                throw new InvalidOperationException("Compressed block exceeded its buffer.");

            BinaryPrimitives.WriteUInt64LittleEndian(metadata, entries[^1].Key);
            BinaryPrimitives.WriteInt32LittleEndian(metadata[8..], length);
            BinaryPrimitives.WriteInt32LittleEndian(metadata[12..], entries.Length);
            SHA256.HashData(bytes, digest);
            var filter = new byte[BlockFilter.Bytes(entries.Length)];
            foreach (Record record in entries)
                BlockFilter.Add(filter, record.Key);
            stream.Write(metadata);
            indexHash.AppendData(metadata);
            stream.Write(filter);
            indexHash.AppendData(filter);
            stream.Write(digest);
            stream.Write(compressed.AsSpan(0, length));
        }
        stream.Write(indexHash.GetHashAndReset());
    }

    internal static CompressedTable Open(string path)
    {
        SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            long fileLength = RandomAccess.GetLength(handle);
            Span<byte> header = stackalloc byte[HeaderSize];
            Sstable.ReadExactly(handle, header, 0);
            int count = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            int blockSize = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
            if (!header[..8].SequenceEqual(Magic) || count < 0 ||
                blockSize is < 1 or > 4096 || fileLength < HeaderSize + DigestSize ||
                count > (fileLength - HeaderSize - DigestSize) / (BlockHeaderSize + DigestSize))
                throw new InvalidDataException("Invalid compressed table header.");

            long dataEnd = fileLength - DigestSize;
            using var indexHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            indexHash.AppendData(header);
            var blocks = new Block[count];
            long offset = HeaderSize;
            Span<byte> metadata = stackalloc byte[BlockHeaderSize];
            for (int i = 0; i < blocks.Length; i++)
            {
                Sstable.ReadExactly(handle, metadata, offset);
                indexHash.AppendData(metadata);
                ulong fence = BinaryPrimitives.ReadUInt64LittleEndian(metadata);
                int length = BinaryPrimitives.ReadInt32LittleEndian(metadata[8..]);
                int entries = BinaryPrimitives.ReadInt32LittleEndian(metadata[12..]);
                offset += BlockHeaderSize;
                if (entries < 1 || entries > blockSize || (i + 1 < count && entries != blockSize) ||
                    length < 1 || length > BrotliEncoder.GetMaxCompressedLength(entries * RecordSize) ||
                    BlockFilter.Bytes(entries) + length + DigestSize > dataEnd - offset ||
                    (i > 0 && fence < blocks[i - 1].Fence))
                    throw new InvalidDataException("Invalid compressed block metadata.");
                var filter = new byte[BlockFilter.Bytes(entries)];
                Sstable.ReadExactly(handle, filter, offset);
                indexHash.AppendData(filter);
                offset += filter.Length;
                blocks[i] = new Block(fence, offset, length, entries, filter);
                offset += DigestSize + length;
            }
            if (offset != dataEnd)
                throw new InvalidDataException("Unexpected compressed table bytes.");
            Span<byte> digest = stackalloc byte[DigestSize];
            Sstable.ReadExactly(handle, digest, dataEnd);
            if (!digest.SequenceEqual(indexHash.GetHashAndReset()))
                throw new InvalidDataException("Compressed table index checksum mismatch.");
            return new CompressedTable(handle, blocks);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal Lookup Get(ulong key, ulong snapshot)
    {
        int lo = 0;
        int hi = blocks.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (blocks[mid].Fence < key)
                lo = mid + 1;
            else
                hi = mid;
        }

        for (int i = lo; i < blocks.Length; i++)
        {
            Block block = blocks[i];
            if (!BlockFilter.MayContain(block.Filter, key))
            {
                if (block.Fence > key)
                    break;
                continue;
            }
            var frame = new byte[block.Length + DigestSize];
            var payload = new byte[block.Count * RecordSize];
            Sstable.ReadExactly(handle, frame, block.Offset);
            if (!BrotliDecoder.TryDecompress(frame.AsSpan(DigestSize), payload, out int size) ||
                size != payload.Length || !SHA256.HashData(payload).AsSpan().SequenceEqual(frame.AsSpan(0, DigestSize)))
                throw new InvalidDataException("Compressed block verification failed.");

            Lookup result = Table.Search(ordinal => Sstable.Decode(payload.AsSpan(ordinal * RecordSize)),
                key, snapshot, 0, block.Count);
            if (result.Kind != LookupKind.Missing)
                return result;
            if (block.Fence > key)
                break;
        }
        return new Lookup(LookupKind.Missing);
    }

    public void Dispose() => handle.Dispose();
}
