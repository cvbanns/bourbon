namespace Bourbon;

internal sealed class Model(List<Model.Segment> segments, int count, int error)
{
    internal readonly record struct Segment(ulong First, int Ordinal, double Slope);

    internal static Model? Train(ReadOnlySpan<ulong> keys, int error, CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(error);
        if (keys.IsEmpty)
            return null;

        var segments = new List<Segment>();
        int start = 0;
        double low = 0;
        double high = double.PositiveInfinity;

        void Finish(ulong first)
        {
            double slope = double.IsFinite(high) ? low + (high - low) / 2 : 0;
            segments.Add(new Segment(first, start, slope));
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
                Finish(keys[start]);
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

        Finish(keys[start]);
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

