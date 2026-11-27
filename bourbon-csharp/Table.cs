namespace Bourbon;

internal readonly record struct Record(ulong Key, ulong Sequence, ulong? ValuePointer);
internal enum LookupKind { Missing, Deleted, Found }
internal readonly record struct Lookup(LookupKind Kind, ulong Pointer = 0);

internal sealed class Table
{
    private readonly Record[] records;
    private readonly Model? model;

    internal Table(IEnumerable<Record> records, int error)
    {
        this.records = records.ToArray();
        var keys = new ulong[this.records.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            Record current = this.records[i];
            if (i > 0)
            {
                Record prior = this.records[i - 1];
                if (prior.Key > current.Key ||
                    (prior.Key == current.Key && prior.Sequence <= current.Sequence))
                    throw new ArgumentException("Records must follow internal-key order.", nameof(records));
            }

            keys[i] = current.Key;
        }

        model = Model.Train(keys, error);
    }

    internal bool Learned => model is not null;

    internal Lookup Get(ulong key, ulong snapshot, bool useModel)
    {
        if (useModel && model is not null)
        {
            var (begin, end) = model.Window(key);
            Lookup result = Search(Read, key, snapshot, begin, end);
            if (result.Kind != LookupKind.Missing)
                return result;
        }

        return Search(Read, key, snapshot, 0, records.Length);
    }

    private Record Read(int ordinal) => records[ordinal];

    internal static int LowerBound(Func<int, Record> read, ulong key, int begin, int end)
    {
        int lo = begin;
        int hi = end;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (read(mid).Key < key)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo;
    }

    internal static Lookup Search(Func<int, Record> read, ulong key, ulong snapshot, int begin, int end)
    {
        int lo = LowerBound(read, key, begin, end);
        for (int i = lo; i < end; i++)
        {
            Record record = read(i);
            if (record.Key != key)
                break;
            if (record.Sequence > snapshot)
                continue;
            return record.ValuePointer is ulong pointer
                ? new Lookup(LookupKind.Found, pointer)
                : new Lookup(LookupKind.Deleted);
        }

        return new Lookup(LookupKind.Missing);
    }
}


