namespace Bourbon;

internal static class CheckpointChecks
{
    internal static void Run()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("bourbon-checkpoint-");
        try
        {
            using (var store = new CheckpointStore(directory.FullName))
            {
                Require(store.Snapshot == 0, "Empty checkpoint");
                Require(store.Commit([new(1, [10]), new(2, []), new(3, [30])]) == 1, "First commit");
                Require(store.Get(1, 1).Value is [10], "Learned value read");
                Require(store.Get(2, 1).Value is [], "Empty value survives");
                Interrupt(store, CommitStage.BeforePublish, [new(1, [99]), new(4, [40])]);
                Require(store.Get(1, 1).Value is [10], "Pre-publication failure preserves current view");
            }

            using (var store = new CheckpointStore(directory.FullName))
            {
                Require(store.Snapshot == 1 && store.Get(4, 1).Kind == LookupKind.Missing,
                    "Reopen ignores unreferenced checkpoint");
                Interrupt(store, CommitStage.AfterPublish, [new(1, [20]), new(3, null), new(1, [21])]);
                Require(store.Snapshot == 2, "Post-publication failure leaves commit visible");
            }

            using (var store = new CheckpointStore(directory.FullName))
            {
                Require(store.Snapshot == 2, "Published checkpoint recovered");
                Require(store.Get(1, 2, false).Value is [21], "Last write in batch wins");
                Require(store.Get(1, 1).Value is [10], "Prior snapshot survives reopen");
                Require(store.Get(3, 2).Kind == LookupKind.Deleted, "Published tombstone");
                Require(store.Get(3, 1).Value is [30], "Prior snapshot sees deleted value");
                Require(store.Commit([]) == 2, "Empty batch preserves snapshot");
            }

            string logPath = Path.Combine(directory.FullName, "values.log");
            using (var stream = File.Open(logPath, FileMode.Open, FileAccess.Write))
            {
                stream.Position = 4;
                stream.WriteByte(255);
            }

            using var corrupted = new CheckpointStore(directory.FullName);
            try
            {
                corrupted.Get(1, 1);
            }
            catch (InvalidDataException)
            {
                return;
            }
            throw new InvalidOperationException("Corrupt value must be rejected.");
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    private static void Interrupt(CheckpointStore store, CommitStage target, Mutation[] batch)
    {
        try
        {
            store.Commit(batch, stage =>
            {
                if (stage == target)
                    throw new InjectedFailure();
            });
        }
        catch (InjectedFailure)
        {
            return;
        }
        throw new InvalidOperationException("Fault injection did not run.");
    }

    private sealed class InjectedFailure : Exception;

    private static void Require(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException(scenario);
    }
}
