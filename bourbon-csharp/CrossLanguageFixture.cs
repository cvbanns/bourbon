namespace Bourbon;

// Deterministic files the C++ test (bourbon/storage_test.cpp) compares byte for byte with its own
// output and reads through its own reader. Keep the generators identical in both languages.
internal static class CrossLanguageFixture
{
    internal const int RecordsPerBlock = 19;

    internal static Record[] Records() => Enumerable.Range(0, 1000)
        .Select(i => new Record(5 + 3UL * (ulong)i + (ulong)(i / 100) * 1000, (ulong)(i % 7 + 1),
            i % 4 == 0 ? null : (ulong)i * 11))
        .ToArray();

    internal static byte[] Value(int i) => Enumerable.Range(0, i).Select(j => (byte)(i * 31 + j)).ToArray();

    internal static void Write(string directory)
    {
        Directory.CreateDirectory(directory);
        string[] names = ["fixture-v3.sst", "fixture-v2.sst", "fixture.values"];
        foreach (string name in names)
            File.Delete(Path.Combine(directory, name));

        Sstable.Write(Path.Combine(directory, names[0]), Records(), RecordsPerBlock);
        Sstable.Write(Path.Combine(directory, names[1]), Records(), RecordsPerBlock, format: 2);
        using var log = new ValueLog(Path.Combine(directory, names[2]));
        for (int i = 0; i < 10; i++)
            log.Append(Value(i));
        log.Flush();
        Console.WriteLine($"Wrote cross-language fixtures to {directory}");
    }
}
