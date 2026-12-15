namespace Bourbon;

// A Bloom filter over the user keys of one SSTable block, stored in the checksummed index.
// The C++ build (bourbon/sstable.hpp) uses the same layout and hash, so filters are byte-identical.
internal static class BlockFilter
{
    internal const int BitsPerKey = 10;
    internal const int Probes = 7;

    // At least 64 bits, so a short final block still has a usable filter.
    internal static int Bytes(int keys) => Math.Max(8, (keys * BitsPerKey + 7) / 8);

    internal static void Add(Span<byte> filter, ulong key)
    {
        ulong bits = (ulong)filter.Length * 8;
        (ulong hash, ulong step) = Hash(key);
        for (int i = 0; i < Probes; i++, hash += step)
        {
            ulong bit = hash % bits;
            filter[(int)(bit / 8)] |= (byte)(1 << (int)(bit % 8));
        }
    }

    internal static bool MayContain(ReadOnlySpan<byte> filter, ulong key)
    {
        ulong bits = (ulong)filter.Length * 8;
        (ulong hash, ulong step) = Hash(key);
        for (int i = 0; i < Probes; i++, hash += step)
        {
            ulong bit = hash % bits;
            if ((filter[(int)(bit / 8)] & (1 << (int)(bit % 8))) == 0)
                return false;
        }
        return true;
    }

    // Double hashing over the SplitMix64 finalizer. The step is odd so probes do not repeat early.
    private static (ulong Hash, ulong Step) Hash(ulong key)
    {
        ulong z = unchecked(key + 0x9E3779B97F4A7C15UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        z ^= z >> 31;
        return (z, (z >> 33) | 1);
    }
}
