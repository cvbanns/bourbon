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

internal static class AdaptiveAdmission
{
    internal static TimeSpan Remaining(TimeSpan age, IEnumerable<TimeSpan> lifetimes, TimeSpan fallback)
    {
        double sum = 0;
        int samples = 0;
        foreach (TimeSpan lifetime in lifetimes)
        {
            if (lifetime <= age)
                continue;
            sum += (lifetime - age).TotalMilliseconds;
            samples++;
        }
        return samples == 0 ? fallback : TimeSpan.FromMilliseconds(sum / samples);
    }

    internal static Decision Evaluate(RecentLookups ratePerMs, LookupCost savings, TimeSpan remaining, double cost)
    {
        double benefit = (ratePerMs.Positive * savings.PositiveNs +
            ratePerMs.Negative * savings.NegativeNs) * remaining.TotalMilliseconds;
        double net = benefit - cost;
        return new Decision(net > 0, net);
    }
}
