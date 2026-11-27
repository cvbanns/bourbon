namespace Bourbon;

internal sealed class BlockCache(int capacity)
{
    private readonly Dictionary<int, LinkedListNode<(int Block, byte[] Bytes)>> entries = [];
    private readonly LinkedList<(int Block, byte[] Bytes)> recency = [];

    internal byte[] Get(int block, Func<byte[]> load)
    {
        lock (entries)
        {
            if (entries.TryGetValue(block, out var hit))
            {
                recency.Remove(hit);
                recency.AddFirst(hit);
                return hit.Value.Bytes;
            }

            byte[] bytes = load();
            if (entries.Count == capacity)
            {
                entries.Remove(recency.Last!.Value.Block);
                recency.RemoveLast();
            }
            entries.Add(block, recency.AddFirst((block, bytes)));
            return bytes;
        }
    }
}
