using Bourbon;

CheckLookup();

static void Check(bool condition, string scenario)
{
    if (!condition)
        throw new InvalidOperationException(scenario);
}

static void CheckLookup()
{
    var empty = new Table([], 8);
    Check(empty.Get(0, 0, true).Kind == LookupKind.Missing, "Empty table.");

    var singleton = new Table([new(ulong.MaxValue, 4, 0)], 0);
    Check(singleton.Learned, "Singleton model.");
    Check(singleton.Get(ulong.MaxValue, 3, true).Kind == LookupKind.Missing, "Hidden version.");
    Check(singleton.Get(ulong.MaxValue, 4, true) == new Lookup(LookupKind.Found, 0), "Pointer zero.");
    Check(singleton.Get(0, 4, true).Kind == LookupKind.Missing, "Key below first segment.");

    var history = new Table([new(5, 9, null), new(5, 7, 42), new(5, 2, 12), new(7, 8, 3)], 8);
    Check(!history.Learned, "A duplicate-key table uses the conventional reader.");
    Check(history.Get(5, 9, true).Kind == LookupKind.Deleted, "Visible tombstone.");
    Check(history.Get(5, 8, true) == new Lookup(LookupKind.Found, 42), "Earlier version.");
    Check(history.Get(5, 4, true) == new Lookup(LookupKind.Found, 12), "Oldest version.");
    Check(history.Get(5, 1, true).Kind == LookupKind.Missing, "No visible version.");

    var random = new Random(507);
    var records = new List<Record>();
    ulong key = 0;
    for (int i = 0; i < 10_000; i++)
    {
        key += 2 + (ulong)random.Next(i % 13 == 0 ? 10_000 : 16);
        records.Add(new Record(key, (ulong)(i % 30), i % 3 == 0 ? null : (ulong)i));
    }

    records.Add(new Record(ulong.MaxValue - 1, 1, 17));
    records.Add(new Record(ulong.MaxValue, 1, null));
    ulong[] snapshots = [0, 11, 30];
    foreach (int error in new[] { 0, 1, 8, 32 })
    {
        var table = new Table(records, error);
        Check(table.Learned, $"Validated model with error {error}.");
        foreach (Record record in records)
        {
            foreach (ulong snapshot in snapshots)
            {
                Check(table.Get(record.Key, snapshot, true) == table.Get(record.Key, snapshot, false),
                    "Stored key lookup differs.");
                Check(table.Get(record.Key - 1, snapshot, true) ==
                    table.Get(record.Key - 1, snapshot, false), "Adjacent key lookup differs.");
            }
        }
    }
}


