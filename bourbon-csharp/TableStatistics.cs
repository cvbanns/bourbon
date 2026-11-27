namespace Bourbon;

internal readonly record struct RecentLookups(double Positive, double Negative)
{
    internal static readonly TimeSpan Decay = TimeSpan.FromMilliseconds(40);

    internal RecentLookups After(TimeSpan elapsed)
    {
        double factor = Math.Exp(-elapsed.TotalMilliseconds / Decay.TotalMilliseconds);
        return new RecentLookups(Positive * factor, Negative * factor);
    }
}

internal readonly record struct TableStats(
    long BaselinePositive, long BaselineNegative, double BaselinePositiveNs, double BaselineNegativeNs,
    long ModelPositive, long ModelNegative, double ModelPositiveNs, double ModelNegativeNs);




