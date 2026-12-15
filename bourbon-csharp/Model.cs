namespace Bourbon;

internal sealed class Model(List<Model.Segment> segments, int count, int error)
{
    // Bourbon's reference error bound, in records (OSDI '20, section 5).
    internal const int DefaultError = 8;

    internal readonly record struct Segment(ulong First, int Ordinal, double Slope);

    internal int SegmentCount => segments.Count;

    // Serialized size of the segment parameters: first key, ordinal and slope.
    internal long MetadataBytes => segments.Count * (long)(sizeof(ulong) + sizeof(int) + sizeof(double));

    internal static Model? Train(ReadOnlySpan<ulong> keys, int error, CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(error);
        if (keys.IsEmpty)
            return null;

        var segments = new List<Segment>();
        int start = 0;
        double low = 0;
        double high = double.PositiveInfinity;

        // A singleton segment never narrows its interval and gets slope zero.
        bool Finish(ulong first)
        {
            double slope = double.IsFinite(high) ? low + (high - low) / 2 : 0;
            if (!double.IsFinite(slope))
                return false;
            segments.Add(new Segment(first, start, slope));
            return true;
        }

        for (int i = 1; i < keys.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (keys[i] <= keys[i - 1])
                return null;

            double dx = keys[i] - keys[start];
            double dy = i - start;
            double nextLow = Math.Max(low, (dy - error) / dx);
            double nextHigh = Math.Min(high, (dy + error) / dx);
            if (nextLow > nextHigh)
            {
                if (!Finish(keys[start]))
                    return null;
                start = i;
                low = 0;
                high = double.PositiveInfinity;
            }
            else
            {
                low = nextLow;
                high = nextHigh;
            }
        }

        if (!Finish(keys[start]))
            return null;

        // Publish only if every training key lies inside the window the reader will search.
        var model = new Model(segments, keys.Length, error);
        for (int i = 0; i < keys.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var (begin, end) = model.Window(keys[i]);
            if (i < begin || i >= end)
                return null;
        }

        return model;
    }

    internal (int Begin, int End) Window(ulong key)
    {
        int lo = 0;
        int hi = segments.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (segments[mid].First <= key)
                lo = mid + 1;
            else
                hi = mid;
        }

        Segment segment = segments[Math.Max(0, lo - 1)];
        double estimate = segment.Ordinal;
        if (key >= segment.First)
            estimate += segment.Slope * (key - segment.First);

        int last = count - 1;
        int pos = (int)Math.Min(last, Math.Round(estimate, MidpointRounding.AwayFromZero));
        return (pos - Math.Min(pos, error), pos + Math.Min(last - pos, error) + 1);
    }
}

