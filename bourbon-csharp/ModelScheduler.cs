using System.Diagnostics;

namespace Bourbon;

internal enum LearningMode { Disabled, Offline, Always, CostBenefit, RecentRate, ResidualLifetime, Adaptive }

internal sealed class ModelScheduler : IDisposable
{
    private sealed class Candidate(string path, Sstable table, long created)
    {
        internal string Path => path;
        internal Sstable Table => table;
        internal long Created => created;
        // Set when an adaptive policy defers the candidate; used to pick an eviction victim.
        internal double? DeferredNet { get; set; }
    }

    // A retired file that outlived the eligibility wait, kept in a sliding window.
    private readonly record struct RetiredFile(TimeSpan Lifetime, double Bytes, long Positive, long Negative,
        double ModelPositiveNs, long ModelPositive, double ModelNegativeNs, long ModelNegative);

    internal const int HistoryWindow = 64;
    private readonly object gate = new();
    private readonly List<Candidate> queue = [];
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private readonly LearningMode mode;
    private readonly TimeSpan wait;
    private readonly int capacity;
    private readonly double trainingNsPerRecord;
    private readonly Queue<RetiredFile> history = new();
    private int dropped, published, discarded, failed, rejected, invalid, evicted;
    private long deferrals;
    private long trainingNs;
    private readonly long recordBudget;
    private long admittedRecords;
    private bool IsAdaptive => mode is LearningMode.RecentRate or LearningMode.ResidualLifetime or LearningMode.Adaptive;
    private static readonly TimeSpan Horizon = TimeSpan.FromMilliseconds(80);

    internal ModelScheduler(LearningMode mode, TimeSpan wait, int capacity, double trainingNsPerRecord, long recordBudget = long.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero);
        if (!double.IsFinite(trainingNsPerRecord) || trainingNsPerRecord < 0)
            throw new ArgumentOutOfRangeException(nameof(trainingNsPerRecord));
        ArgumentOutOfRangeException.ThrowIfNegative(recordBudget);
        this.recordBudget = recordBudget;
        this.mode = mode;
        this.wait = wait;
        this.capacity = capacity;
        this.trainingNsPerRecord = trainingNsPerRecord;
        worker = mode is LearningMode.Disabled or LearningMode.Offline ? Task.CompletedTask : Task.Run(Run);
    }

    internal (int Published, int Dropped, int Discarded, int Failed) Metrics
    {
        get { lock (gate) return (published, dropped, discarded, failed); }
    }

    // Trained tables whose model failed validation (for example, repeated user keys).
    // They stay on the conventional path and are not counted as discarded.
    internal int ValidationFailures
    {
        get { lock (gate) return invalid; }
    }

    // Evicted counts deferred candidates replaced by a newer table when the queue was full
    // (also included in Dropped). Deferrals counts adaptive evaluations that postponed a candidate.
    internal (int Evicted, long Deferrals) Queueing
    {
        get { lock (gate) return (evicted, deferrals); }
    }

    internal (long TrainingNs, int Rejected, long AdmittedRecords) Work
    {
        get { lock (gate) return (trainingNs, rejected, admittedRecords); }
    }

    internal void Enqueue(string path, Sstable table)
    {
        if (mode is LearningMode.Disabled or LearningMode.Offline)
            return;
        lock (gate)
        {
            if (queue.Count == capacity)
            {
                // Replace the weakest deferred candidate, so tables that never qualify cannot
                // hold every slot. Without a deferred candidate, the new table is dropped.
                int victim = -1;
                for (int i = 0; i < queue.Count; i++)
                {
                    if (queue[i].DeferredNet is double net &&
                        (victim < 0 || net < queue[victim].DeferredNet))
                        victim = i;
                }
                dropped++;
                if (victim < 0)
                    return;
                queue.RemoveAt(victim);
                evicted++;
            }
            queue.Add(new Candidate(path, table, Stopwatch.GetTimestamp()));
            Monitor.Pulse(gate);
        }
    }

    internal void Retire(Sstable table)
    {
        lock (gate)
        {
            TableStats stats = table.Statistics;
            int index = queue.FindIndex(candidate => ReferenceEquals(candidate.Table, table));
            if (index >= 0)
            {
                queue.RemoveAt(index);
                discarded++;
            }

            // Files that retire before the wait are excluded, as in the paper.
            if (table.Age >= wait)
            {
                if (history.Count == HistoryWindow)
                    history.Dequeue();
                history.Enqueue(new RetiredFile(table.Age, table.Count * (double)Sstable.RecordSize,
                    stats.BaselinePositive + stats.ModelPositive, stats.BaselineNegative + stats.ModelNegative,
                    stats.ModelPositiveNs, stats.ModelPositive, stats.ModelNegativeNs, stats.ModelNegative));
            }
            table.Dispose();
            Monitor.Pulse(gate);
        }
    }

    private Decision Score(Candidate candidate)
    {
        if (mode == LearningMode.Always)
            return new Decision(true, null);

        TableStats stats = candidate.Table.Statistics;
        double? baselinePositive = Mean(stats.BaselinePositiveNs, stats.BaselinePositive);
        double? baselineNegative = Mean(stats.BaselineNegativeNs, stats.BaselineNegative);
        LevelHistory? level = History();
        if (IsAdaptive)
        {
            TimeSpan age = Stopwatch.GetElapsedTime(candidate.Created);
            double ageMs = Math.Max(1, age.TotalMilliseconds);
            RecentLookups recent = candidate.Table.Recent;
            double decayMs = RecentLookups.Decay.TotalMilliseconds;
            var rate = mode == LearningMode.ResidualLifetime
                ? new RecentLookups(stats.BaselinePositive / ageMs, stats.BaselineNegative / ageMs)
                : new RecentLookups(recent.Positive / decayMs, recent.Negative / decayMs);
            TimeSpan remaining = mode == LearningMode.RecentRate
                ? Horizon : AdaptiveAdmission.Remaining(age, history.Select(file => file.Lifetime), Horizon);
            // Observed per-kind savings when both costs are known; otherwise the initial estimates.
            var savings = new LookupCost(
                baselinePositive - level?.ModeledPositiveNs ?? 5_000,
                baselineNegative - level?.ModeledNegativeNs ?? 0);
            return AdaptiveAdmission.Evaluate(rate, savings, remaining, trainingNsPerRecord * candidate.Table.Count);
        }

        return Admission.Evaluate(Stopwatch.GetElapsedTime(candidate.Created), wait, baselinePositive,
            baselineNegative, level, candidate.Table.Count * (double)Sstable.RecordSize,
            trainingNsPerRecord * candidate.Table.Count);
    }

    private static double? Mean(double totalNs, long count) => count > 0 ? totalNs / count : null;

    // Called under the gate. Null until a file has retired after the wait.
    private LevelHistory? History()
    {
        if (history.Count == 0)
            return null;
        double bytes = 0, positive = 0, negative = 0, modelPositiveNs = 0, modelNegativeNs = 0;
        long modelPositive = 0, modelNegative = 0;
        foreach (RetiredFile file in history)
        {
            bytes += file.Bytes;
            positive += file.Positive;
            negative += file.Negative;
            modelPositiveNs += file.ModelPositiveNs;
            modelPositive += file.ModelPositive;
            modelNegativeNs += file.ModelNegativeNs;
            modelNegative += file.ModelNegative;
        }
        int files = history.Count;
        return new LevelHistory(Mean(modelPositiveNs, modelPositive), Mean(modelNegativeNs, modelNegative),
            positive / files, negative / files, bytes / files);
    }

    private void Run()
    {
        while (!stop.IsCancellationRequested)
        {
            Candidate? selected = null;
            lock (gate)
            {
                TimeSpan remaining = TimeSpan.FromSeconds(1);
                double best = double.NegativeInfinity;
                for (int i = 0; i < queue.Count; i++)
                {
                    Candidate candidate = queue[i];
                    TimeSpan delay = wait - Stopwatch.GetElapsedTime(candidate.Created);
                    if (delay > TimeSpan.Zero)
                    {
                        remaining = delay < remaining ? delay : remaining;
                        continue;
                    }

                    if (candidate.Table.Count > recordBudget - admittedRecords)
                    {
                        rejected++;
                        queue.RemoveAt(i--);
                        continue;
                    }

                    Decision decision = Score(candidate);
                    if (!decision.Train && IsAdaptive)
                    {
                        candidate.DeferredNet = decision.NetSavingsNs ?? double.NegativeInfinity;
                        deferrals++;
                        if (remaining > TimeSpan.FromMilliseconds(10))
                            remaining = TimeSpan.FromMilliseconds(10);
                        continue;
                    }
                    if (!decision.Train)
                    {
                        rejected++;
                        queue.RemoveAt(i--);
                        continue;
                    }

                    double priority = decision.NetSavingsNs ?? 0;
                    if (selected is null || priority > best)
                    {
                        selected = candidate;
                        best = priority;
                    }
                }

                if (selected is null)
                {
                    if (!stop.IsCancellationRequested)
                        Monitor.Wait(gate, remaining);
                    continue;
                }

                queue.Remove(selected);
                admittedRecords += selected.Table.Count;
            }

            long started = Stopwatch.GetTimestamp();
            try
            {
                using Sstable training = Sstable.Open(selected.Path, Model.DefaultError, stop.Token);
                lock (gate)
                {
                    if (training.TrainedModel is null)
                        invalid++;
                    else if (stop.IsCancellationRequested || !selected.Table.Install(training.TrainedModel))
                        discarded++;
                    else
                        published++;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                lock (gate) failed++;
            }
            finally
            {
                lock (gate)
                    trainingNs += (long)Stopwatch.GetElapsedTime(started).TotalNanoseconds;
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            stop.Cancel();
            queue.Clear();
            Monitor.PulseAll(gate);
        }
        worker.GetAwaiter().GetResult();
        stop.Dispose();
    }
}

// Model-path totals include any conventional fallback. ModelFallbacks counts those lookups,
// and ModelFallbackNs is their full elapsed time (model window plus fallback).
internal readonly record struct TableStats(
    long BaselinePositive, long BaselineNegative, double BaselinePositiveNs, double BaselineNegativeNs,
    long ModelPositive, long ModelNegative, double ModelPositiveNs, double ModelNegativeNs,
    long ModelFallbacks = 0, double ModelFallbackNs = 0, long FilterRejections = 0);

