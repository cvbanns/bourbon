using System.Diagnostics;
using System.Reflection;

namespace Bourbon;

internal static class PublicationChecks
{
    internal static void Worker(string path, string operation, CommitStage stage)
    {
        using var store = new LsmStore(path, LearningMode.Disabled);
        Action<CommitStage> probe = reached =>
        {
            if (reached == stage)
            {
                Console.WriteLine("publication-boundary");
                Console.Out.Flush();
                Thread.Sleep(Timeout.Infinite);
            }
        };
        if (operation == "flush")
        {
            store.Commit([new Mutation(1, [11]), new Mutation(3, [30])]);
            store.Flush(probe);
        }
        else if (operation == "compact")
        {
            store.Compact(probe);
        }
        else
        {
            throw new ArgumentException("Unknown publication operation.", nameof(operation));
        }
    }

    internal static void Run()
    {
        foreach (string operation in new[] { "flush", "compact" })
        {
            foreach (CommitStage stage in Enum.GetValues<CommitStage>())
            {
                DirectoryInfo directory = Directory.CreateTempSubdirectory("bourbon-publication-");
                try
                {
                    using (var store = new LsmStore(directory.FullName, LearningMode.Disabled))
                    {
                        store.Commit([new Mutation(1, [10])]);
                        store.Flush();
                        store.Commit([new Mutation(2, [20])]);
                        store.Flush();
                    }
                    TerminateWorker(directory.FullName, operation, stage);
                    using var reopened = new LsmStore(directory.FullName, LearningMode.Disabled);
                    bool published = stage == CommitStage.AfterPublish;
                    int tables = published ? operation == "flush" ? 3 : 1 : 2;
                    ulong snapshot = operation == "flush" ? 3UL : 2UL;
                    if (reopened.TableCount != tables || reopened.Snapshot != snapshot ||
                        reopened.Get(1, 1).Value is not [10] || reopened.Get(2, snapshot).Value is not [20] ||
                        (operation == "flush" && (reopened.Get(1, snapshot).Value is not [11] ||
                                                  reopened.Get(3, snapshot).Value is not [30])))
                        throw new InvalidOperationException($"Recovery mismatch after {operation}/{stage}.");
                }
                finally
                {
                    foreach (FileInfo file in directory.EnumerateFiles())
                        file.Delete();
                    directory.Delete();
                }
            }
        }
    }

    private static void TerminateWorker(string directory, string operation, CommitStage stage)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path.");
        var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (string argument in new[] { "--publication-worker", directory, operation, stage.ToString() })
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start worker.");
        try
        {
            Task<string?> marker = child.StandardOutput.ReadLineAsync();
            if (!marker.Wait(TimeSpan.FromSeconds(15)) || marker.Result != "publication-boundary")
                throw new InvalidOperationException("Worker failed to reach publication boundary.");
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
            if (!child.WaitForExit(15_000))
                throw new InvalidOperationException("Publication worker failed to exit.");
        }
    }
}
