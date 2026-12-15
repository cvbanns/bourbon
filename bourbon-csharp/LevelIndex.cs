namespace Bourbon;

// An immutable level can route to a single table only when its key ranges are disjoint.
internal sealed class LevelIndex
{
    private readonly record struct Entry(Sstable Table, ulong First, ulong Last, int End);
    private readonly Entry[] entries;
    private readonly Model model;

    private LevelIndex(Entry[] entries, Model model)
    {
        this.entries = entries;
        this.model = model;
    }

    internal static LevelIndex? Build(IEnumerable<Sstable> tables)
    {
        var ranges = tables.Where(table => table.Count > 0)
            .Select(table => (Table: table, First: table.ReadRecord(0).Key,
                Last: table.ReadRecord(table.Count - 1).Key))
            .OrderBy(range => range.First).ToArray();
        if (ranges.Length == 0)
            return null;

        var entries = new Entry[ranges.Length];
        int count = 0;
        for (int i = 0; i < ranges.Length; i++)
        {
            var range = ranges[i];
            if (i > 0 && ranges[i - 1].Last >= range.First)
                return null;
            count = checked(count + range.Table.Count);
            entries[i] = new Entry(range.Table, range.First, range.Last, count);
        }

        var keys = new ulong[count];
        int ordinal = 0;
        foreach (Entry entry in entries)
            foreach (Record record in entry.Table.ReadRecords())
                keys[ordinal++] = record.Key;
        Model? model = Model.Train(keys, Model.DefaultError);
        return model is null ? null : new LevelIndex(entries, model);
    }

    internal Sstable? Route(ulong key, bool usePrediction)
    {
        if (usePrediction)
        {
            var (begin, end) = model.Window(key);
            int first = FileAt(begin);
            Entry prediction = entries[first];
            if (end <= prediction.End && prediction.First <= key && key <= prediction.Last)
                return prediction.Table;
        }

        int candidate = LowerBound(entry => entry.Last < key);
        return candidate < entries.Length && entries[candidate].First <= key
            ? entries[candidate].Table : null;
    }

    private int FileAt(int ordinal) => LowerBound(entry => entry.End <= ordinal);

    private int LowerBound(Func<Entry, bool> before)
    {
        int low = 0;
        int high = entries.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (before(entries[middle]))
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }
}

