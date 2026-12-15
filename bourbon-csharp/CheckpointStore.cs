using System.Text;

namespace Bourbon;

internal readonly record struct Mutation(ulong Key, byte[]? Value);
internal enum CommitStage { BeforePublish, AfterPublish }

internal sealed class CheckpointStore : IDisposable
{
    private const string Current = "CURRENT";
    private readonly string directory;
    private readonly ValueLog log;
    private Sstable? table;
    private ulong sequence;
    private bool disposed;

    internal CheckpointStore(string directory)
    {
        this.directory = directory;
        Directory.CreateDirectory(directory);
        string current = Path.Combine(directory, Current);
        bool hasCheckpoint = File.Exists(current);
        string logPath = Path.Combine(directory, "values.log");
        if (hasCheckpoint && !File.Exists(logPath))
            throw new InvalidDataException("Published checkpoint is missing its value log.");

        log = new ValueLog(logPath);
        try
        {
            if (hasCheckpoint)
            {
                string name = File.ReadAllText(current);
                if (!Guid.TryParseExact(name, "N", out _))
                    throw new InvalidDataException("Invalid CURRENT checkpoint identifier.");
                table = Sstable.Open(TablePath(name), Model.DefaultError);
                var reader = table.ReadRecords();
                foreach (Record record in reader)
                    sequence = Math.Max(sequence, record.Sequence);
            }
        }
        catch
        {
            table?.Dispose();
            log.Dispose();
            throw;
        }
    }

    internal ulong Snapshot
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return sequence;
        }
    }

    internal (LookupKind Kind, byte[]? Value) Get(ulong key, ulong snapshot, bool useModel = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(snapshot, sequence);
        Lookup result = table?.Get(key, snapshot, useModel) ?? new Lookup(LookupKind.Missing);
        return (result.Kind, result.Kind == LookupKind.Found ? log.Read(result.Pointer) : null);
    }

    internal ulong Commit(ReadOnlySpan<Mutation> mutations, Action<CommitStage>? fault = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (mutations.IsEmpty)
            return sequence;

        ulong nextSequence = checked(sequence + 1);
        var latest = new Dictionary<ulong, byte[]?>();
        foreach (Mutation mutation in mutations)
            latest[mutation.Key] = mutation.Value;

        var records = table is null ? new List<Record>() : table.ReadRecords().ToList();
        foreach (var (key, value) in latest)
            records.Add(new Record(key, nextSequence, value is null ? null : log.Append(value)));

        records.Sort(static (a, b) =>
        {
            int order = a.Key.CompareTo(b.Key);
            return order != 0 ? order : b.Sequence.CompareTo(a.Sequence);
        });
        log.Flush();

        string id = Guid.NewGuid().ToString("N");
        string file = TablePath(id);
        Sstable.Write(file, records.ToArray(), Sstable.DefaultRecordsPerBlock, flushToDisk: true);

        string pending = Path.Combine(directory, id + ".pending");
        Sstable? next = Sstable.Open(file, Model.DefaultError);
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.ASCII.GetBytes(id));
                stream.Flush(flushToDisk: true);
            }

            fault?.Invoke(CommitStage.BeforePublish);
            File.Move(pending, Path.Combine(directory, Current), overwrite: true);
            Sstable? previous = table;
            table = next;
            next = null;
            sequence = nextSequence;
            previous?.Dispose();
            fault?.Invoke(CommitStage.AfterPublish);
            return sequence;
        }
        finally
        {
            next?.Dispose();
            File.Delete(pending);
        }
    }

    private string TablePath(string id) => Path.Combine(directory, id + ".sst");

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        table?.Dispose();
        log.Dispose();
    }
}
