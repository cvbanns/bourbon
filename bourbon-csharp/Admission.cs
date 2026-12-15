namespace Bourbon;

internal readonly record struct LookupCost(double PositiveNs, double NegativeNs);

// Same-level history over a window of retired files. A modeled cost is null when no retired
// file in the window served a lookup of that kind through a model.
internal readonly record struct LevelHistory(
    double? ModeledPositiveNs, double? ModeledNegativeNs,
    double PositiveCount, double NegativeCount, double MeanFileBytes);

internal readonly record struct Decision(bool Train, double? NetSavingsNs);

internal static class Admission
{
    // Bourbon's cost-benefit analyzer (OSDI '20, section 4.4), estimated separately for each
    // lookup kind.
    //
    // For each kind (positive, negative), the predicted count is the level's mean count per file
    // scaled by candidate size over mean file size. A kind with no predicted lookups contributes
    // nothing. A kind with predicted lookups contributes count × (baseline − modeled) once both
    // costs have been observed. If no kind can be estimated this way, the bootstrap policy
    // trains the file.
    internal static Decision Evaluate(
        TimeSpan age, TimeSpan wait, double? baselinePositiveNs, double? baselineNegativeNs,
        LevelHistory? history, double fileBytes, double trainingNs)
    {
        if (age < wait)
            return new Decision(false, null);

        if (history is not LevelHistory level || !(level.MeanFileBytes > 0))
            return new Decision(true, null);

        double scale = fileBytes / level.MeanFileBytes;
        bool estimated = false;
        double benefit = 0;

        void Add(double count, double? baseline, double? modeled)
        {
            if (!(count > 0) || baseline is not double observed || modeled is not double model)
                return;
            benefit += scale * count * (observed - model);
            estimated = true;
        }

        Add(level.PositiveCount, baselinePositiveNs, level.ModeledPositiveNs);
        Add(level.NegativeCount, baselineNegativeNs, level.ModeledNegativeNs);
        if (!estimated)
            return new Decision(true, null);

        double net = benefit - trainingNs;
        return double.IsFinite(net) ? new Decision(net > 0, net) : new Decision(false, null);
    }
}
