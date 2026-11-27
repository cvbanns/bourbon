using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Bourbon;

// One writer owns the log. Committed pointers remain stable across checkpoints.
internal sealed class ValueLog : IDisposable
{
    private const int MaxValueBytes = 16 * 1024 * 1024;
    private const int HeaderSize = 4;
    private const int DigestSize = 32;
    private readonly FileStream stream;

    internal ValueLog(string path)
    {
        stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
    }

    internal ulong Append(ReadOnlySpan<byte> value)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Length, MaxValueBytes);
        stream.Position = stream.Length;
        ulong offset = (ulong)stream.Position;
        Span<byte> header = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(header, value.Length);
        stream.Write(header);
        stream.Write(value);
        Span<byte> digest = stackalloc byte[DigestSize];
        SHA256.HashData(value, digest);
        stream.Write(digest);
        return offset;
    }

    internal void Flush() => stream.Flush(flushToDisk: true);

    internal byte[] Read(ulong offset)
    {
        if (offset > (ulong)stream.Length || stream.Length - (long)offset < HeaderSize + DigestSize)
            throw new InvalidDataException("Value pointer is outside the log.");
        stream.Position = (long)offset;
        Span<byte> header = stackalloc byte[HeaderSize];
        stream.ReadExactly(header);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 0 || length > MaxValueBytes || stream.Length - stream.Position < length + DigestSize)
            throw new InvalidDataException("Invalid value-log record length.");

        var value = new byte[length];
        stream.ReadExactly(value);
        Span<byte> digest = stackalloc byte[DigestSize];
        Span<byte> expected = stackalloc byte[DigestSize];
        stream.ReadExactly(digest);
        SHA256.HashData(value, expected);
        if (!digest.SequenceEqual(expected))
            throw new InvalidDataException("Value-log record checksum mismatch.");
        return value;
    }

    public void Dispose() => stream.Dispose();
}
