using System.Diagnostics;

namespace Bourbon;

internal enum LearningMode { Disabled, Offline, Always, CostBenefit, RecentRate, ResidualLifetime, Adaptive }

internal sealed class ModelScheduler : IDisposable
{
    private sealed record Candidate(string Path, Sstable Table, long Created);
    private readonly object gate = new();
    private readonly List<Candidate> queue = [];
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private readonly LearningMode mode;
    private readonly TimeSpan wait;
    private readonly int capacity;
    private readonly double trainingNsPerRecord;
    private long retiredFiles;
    private double retiredBytes, retiredPositive, retiredNegative;
    private double modeledPositiveNs, modeledNegativeNs;
    private long modeledPositiveCount, modeledNegativeCount;
    private int dropped, published, discarded, failed, rejected;
    private long trainingNs;
    private readonly Queue<TimeSpan> lifetimes = new();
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
                dropped++;
                return;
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

            if (table.Age >= wait)
            {
                if (lifetimes.Count == 64)
                    lifetimes.Dequeue();
                lifetimes.Enqueue(table.Age);
                retiredFiles++;
                retiredBytes += table.Count * 32.0;
                retiredPositive += stats.BaselinePositive + stats.ModelPositive;
                retiredNegative += stats.BaselineNegative + stats.ModelNegative;
                modeledPositiveNs += stats.ModelPositiveNs;
                modeledNegativeNs += stats.ModelNegativeNs;
                modeledPositiveCount += stats.ModelPositive;
                modeledNegativeCount += stats.ModelNegative;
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
        LookupCost? baseline = stats.BaselinePositive > 0 && stats.BaselineNegative > 0
            ? new LookupCost(stats.BaselinePositiveNs / stats.BaselinePositive,
                             stats.BaselineNegativeNs / stats.BaselineNegative)
            : null;
        LevelHistory? history = retiredFiles > 0 && modeledPositiveCount > 0 && modeledNegativeCount > 0
            ? new LevelHistory(new LookupCost(modeledPositiveNs / modeledPositiveCount,
                                              modeledNegativeNs / modeledNegativeCount),
                               retiredPositive / retiredFiles, retiredNegative / retiredFiles,
                               retiredBytes / retiredFiles)
            : null;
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
                ? Horizon : AdaptiveAdmission.Remaining(age, lifetimes, Horizon);
            var savings = new LookupCost(
                history.HasValue && stats.BaselinePositive > 0
                    ? stats.BaselinePositiveNs / stats.BaselinePositive - history.Value.Modeled.PositiveNs : 5_000,
                history.HasValue && stats.BaselineNegative > 0
                    ? stats.BaselineNegativeNs / stats.BaselineNegative - history.Value.Modeled.NegativeNs : 0);
            return AdaptiveAdmission.Evaluate(rate, savings, remaining, trainingNsPerRecord * candidate.Table.Count);
        }

        return Admission.Evaluate(Stopwatch.GetElapsedTime(candidate.Created), wait, baseline, history,
            candidate.Table.Count * 32.0, trainingNsPerRecord * candidate.Table.Count);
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
                using Sstable training = Sstable.Open(selected.Path, 8, stop.Token);
                lock (gate)
                {
                    if (stop.IsCancellationRequested || !selected.Table.Install(training.TrainedModel))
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

internal readonly record struct TableStats(
    long BaselinePositive, long BaselineNegative, double BaselinePositiveNs, double BaselineNegativeNs,
    long ModelPositive, long ModelNegative, double ModelPositiveNs, double ModelNegativeNs);



