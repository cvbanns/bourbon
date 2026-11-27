namespace Bourbon;

internal readonly record struct LookupCost(double PositiveNs, double NegativeNs);
internal readonly record struct LevelHistory(
    LookupCost Modeled, double PositiveCount, double NegativeCount, double MeanFileBytes);
internal readonly record struct Decision(bool Train, double? NetSavingsNs);

internal static class Admission
{
    internal static Decision Evaluate(
        TimeSpan age, TimeSpan wait, LookupCost? baseline, LevelHistory? history,
        double fileBytes, double trainingNs)
    {
        if (age < wait)
            return new Decision(false, null);

        if (baseline is not LookupCost observed || history is not LevelHistory level ||
            level.MeanFileBytes <= 0)
            return new Decision(true, null);

        double positive = (observed.PositiveNs - level.Modeled.PositiveNs) * level.PositiveCount;
        double negative = (observed.NegativeNs - level.Modeled.NegativeNs) * level.NegativeCount;
        double net = fileBytes / level.MeanFileBytes * (positive + negative) - trainingNs;
        return double.IsFinite(net) ? new Decision(net > 0, net) : new Decision(false, null);
    }
}
