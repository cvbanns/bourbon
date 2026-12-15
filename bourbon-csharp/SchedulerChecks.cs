namespace Bourbon;

internal static class SchedulerChecks
{
    internal static void Run()
    {
        var rates = new RecentLookups(8, 4).After(RecentLookups.Decay);
        Require(Math.Abs(rates.Positive - 8 / Math.E) < 0.001, "Recent reads decay");
        TimeSpan remaining = AdaptiveAdmission.Remaining(TimeSpan.FromMilliseconds(20),
            [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(70)], TimeSpan.Zero);
        Require(remaining == TimeSpan.FromMilliseconds(50), "Residual life uses surviving ages");
        Require(!AdaptiveAdmission.Evaluate(default, new LookupCost(5000, 0), remaining, 1).Train,
            "No demand defers admission");
        Require(AdaptiveAdmission.Evaluate(new RecentLookups(1, 0), new LookupCost(5000, 0), remaining, 1).Train,
            "Recent demand makes training worthwhile");

        DirectoryInfo directory = Directory.CreateTempSubdirectory("bourbon-model-queue-");
        try
        {
            using (var store = new LsmStore(directory.FullName, LearningMode.Always, TimeSpan.FromMinutes(1), 1))
            {
                store.Commit([new(1, [10])]);
                store.Flush();
                store.Commit([new(2, [20])]);
                store.Flush();
                Require(store.LearningMetrics.Dropped == 1, "Bounded learning queue");
                Require(store.Get(1, 2).Value is [10], "Baseline serves during wait");
                Require(store.TableStatistics(1).BaselinePositive == 1, "Baseline hit counted");
                Require(store.TableStatistics(0).BaselineNegative == 1, "Baseline miss counted");
                store.Compact();
                Require(store.LearningMetrics.Discarded == 1, "Retired queued table discarded");
                Require(store.LearnedTableCount == 0, "Wait applied to replacement table");
            }

            using (var store = new LsmStore(directory.FullName, LearningMode.CostBenefit, TimeSpan.Zero))
            {
                Require(SpinWait.SpinUntil(() => store.LearnedTableCount == 1, TimeSpan.FromSeconds(5)),
                    "Bootstrapping publishes a model for a live table");
                Require(store.Get(1, 2, true).Value is [10], "Learned lookup reads original value");
                Require(store.Get(2, 2, false).Value is [20], "Explicit baseline is available");
                Require(store.Get(9, 2, true).Kind == LookupKind.Missing, "Learned miss");
                TableStats stats = store.TableStatistics(0);
                Require(stats.ModelPositive == 1 && stats.ModelNegative == 1 && stats.BaselinePositive == 1,
                    "Published model lookups tracked independently");
                Require(stats.FilterRejections == 1 && stats.ModelFallbacks == 0,
                    "A key past the last fence is rejected without a fallback");
            }

            using (var budget = new LsmStore(directory.FullName, LearningMode.Always, TimeSpan.Zero,
                trainingRecordBudget: 1))
            {
                Require(SpinWait.SpinUntil(() => budget.LearningWork.Rejected == 1, TimeSpan.FromSeconds(5)),
                    "Shared training budget rejects an oversized candidate");
                Require(budget.LearningWork.AdmittedRecords == 0, "Rejected table consumes no budget");
            }

            using (var repeated = new LsmStore(directory.FullName, LearningMode.Always, TimeSpan.Zero))
            {
                repeated.Commit([new(3, [30])]);
                repeated.Commit([new(3, [31])]);
                repeated.Flush();
                Require(SpinWait.SpinUntil(() => repeated.LearningValidationFailures == 1, TimeSpan.FromSeconds(5)),
                    "A table with repeated user keys fails model validation");
                Require(repeated.LearningMetrics.Discarded == 0, "Validation failure is not a discard");
                Require(repeated.Get(3, repeated.Snapshot).Value is [31], "Repeated keys stay on the conventional path");
            }

            using var disabled = new LsmStore(directory.FullName, LearningMode.Disabled, TimeSpan.Zero);
            Require(disabled.LearnedTableCount == 0 && disabled.LearningMetrics.Published == 0,
                "Disabled mode stays on conventional lookup");
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }

        RunEviction();
    }

    // A deferred adaptive candidate must not keep a newer table with demand out of the queue.
    private static void RunEviction()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("bourbon-model-evict-");
        try
        {
            using var store = new LsmStore(directory.FullName, LearningMode.RecentRate, TimeSpan.Zero, queueCapacity: 1);
            store.Commit([new(1, [10])]);
            store.Flush();
            Require(SpinWait.SpinUntil(() => store.LearningQueue.Deferrals > 0, TimeSpan.FromSeconds(5)),
                "A table without demand is deferred");

            store.Commit([new(2, [20])]);
            store.Flush();
            Require(store.LearningQueue.Evicted == 1 && store.LearningMetrics.Dropped == 1,
                "A full queue evicts the deferred candidate");
            Require(store.Get(2, store.Snapshot).Value is [20], "Demand on the new table");
            Require(SpinWait.SpinUntil(() => store.LearnedTableCount == 1, TimeSpan.FromSeconds(5)),
                "The new table is learned after eviction");
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    private static void Require(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException(scenario);
    }
}

