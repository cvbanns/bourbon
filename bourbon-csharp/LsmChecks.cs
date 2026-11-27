using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;

namespace Bourbon;

internal static class LsmChecks
{
    internal static void Run()
    {
        VerifyProcessTermination();
        DirectoryInfo directory = Directory.CreateTempSubdirectory("bourbon-lsm-");
        try
        {
            using (var store = new LsmStore(directory.FullName))
            {
                Require(store.Commit([new(3, [30]), new(5, [50])]) == 1, "First WAL batch");
                store.Flush();
                Require(store.TableCount == 1, "First flush");
                store.Commit([new(3, [31]), new(5, null)]);
                store.Flush();
                Require(store.TableCount == 2, "Second flush");
                store.Commit([new(3, [32]), new(7, [70])]);
                store.Compact();
                Require(store.TableCount == 1, "Compaction with unflushed batch");
            }

            string wal = Path.Combine(directory.FullName, "WAL");
            long validLength = new FileInfo(wal).Length;
            using (var stream = new FileStream(wal, FileMode.Append))
            {
                Span<byte> partial = stackalloc byte[6];
                partial.Clear();
                BinaryPrimitives.WriteInt32LittleEndian(partial, 1);
                stream.Write(partial);
            }

            using (var store = new LsmStore(directory.FullName))
            {
                Require(new FileInfo(wal).Length == validLength, "Incomplete WAL frame trimmed");
                Require(store.TableCount == 1 && store.Snapshot == 3, "Replay after compaction");
                Require(store.Get(3, 3).Value is [32], "Replay supplies newest record");
                Require(store.Get(3, 2).Value is [31], "Prior snapshot after compaction");
                Require(store.Get(3, 1, false).Value is [30], "Oldest snapshot after compaction");
                Require(store.Get(5, 2).Kind == LookupKind.Deleted, "Compacted tombstone");
                Require(store.Get(5, 1).Value is [50], "Version before delete");
                Require(store.Commit([new(7, [71])]) == 4, "Commit after tail repair");
                store.Flush();
            }

            using (var store = new LsmStore(directory.FullName))
            {
                Require(store.TableCount == 2 && store.Snapshot == 4, "Reopen multiple tables");
                Require(store.Get(7, 3).Value is [70], "Snapshot in newest table");
                Require(store.Get(7, 4).Value is [71], "Latest persisted value");
            }

            using (var stream = new FileStream(wal, FileMode.Open, FileAccess.Write))
            {
                stream.Position = 12;
                stream.WriteByte(255);
            }

            try
            {
                using var corrupted = new LsmStore(directory.FullName);
            }
            catch (InvalidDataException exception) when (exception.Message.Contains("checksum"))
            {
                return;
            }
            throw new InvalidOperationException("Complete corrupt WAL frame must be rejected.");
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    private static void VerifyProcessTermination()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("bourbon-wal-crash-");
        try
        {
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path.");
            var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            start.ArgumentList.Add("--wal-crash-worker");
            start.ArgumentList.Add(directory.FullName);
            using (var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start crash worker."))
            {
                try
                {
                    Task<string?> marker = child.StandardOutput.ReadLineAsync();
                    Require(marker.Wait(TimeSpan.FromSeconds(15)) && marker.Result == "committed",
                        "Crash worker must acknowledge its WAL commit.");
                    Require(!child.HasExited, "Crash worker exited before termination.");
                }
                finally
                {
                    if (!child.HasExited)
                        child.Kill();
                    Require(child.WaitForExit(15_000), "Crash worker did not exit.");
                }
            }

            using var reopened = new LsmStore(directory.FullName);
            Require(reopened.TableCount == 0 && reopened.Snapshot == 1, "WAL-only process recovery");
            Require(reopened.Get(11, 1).Value is [110], "Acknowledged value survives process kill");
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

