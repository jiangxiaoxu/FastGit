namespace FastGit;

// A worktree serves several clients with different display options and
// pathspecs. Keep their immutable replies in recency order. The small
// entry limit also bounds the cost of moving a hit to the end.
internal sealed class ResultCache<TKey>(int byteLimit) where TKey : notnull
{
    internal const int Limit = 32;
    private readonly List<(TKey Key, Result Value)> entries = [];

    public int Count => entries.Count;
    public long Bytes { get; private set; }
    public long Evictions { get; private set; }
    public IReadOnlyList<(TKey Key, Result Value)> Entries => entries;
    public bool CanStore(Result value) => Size(value) <= byteLimit;

    public bool TryGetValue(TKey key, out Result? result)
    {
        int i = Find(key);
        if (i < 0)
        {
            result = null;
            return false;
        }
        var hit = entries[i];
        if (i != entries.Count - 1)
        {
            entries.RemoveAt(i);
            entries.Add(hit);
        }
        result = hit.Value;
        return true;
    }

    public void Add(TKey key, Result value)
    {
        int prior = Find(key);
        if (prior >= 0) RemoveAt(prior);
        if (!CanStore(value)) return;
        long size = Size(value);
        while (entries.Count == Limit || Bytes + size > byteLimit)
        {
            RemoveAt(0);
            Evictions++;
        }
        entries.Add((key, value));
        Bytes += size;
    }

    public void RemoveWhere(Predicate<TKey> remove)
    {
        for (int i = entries.Count - 1; i >= 0; --i)
            if (remove(entries[i].Key)) RemoveAt(i);
    }

    public void Clear()
    {
        entries.Clear();
        Bytes = 0;
    }

    private int Find(TKey key)
    {
        for (int i = entries.Count - 1; i >= 0; --i)
            if (EqualityComparer<TKey>.Default.Equals(entries[i].Key, key)) return i;
        return -1;
    }

    private void RemoveAt(int index)
    {
        Bytes -= Size(entries[index].Value);
        entries.RemoveAt(index);
    }

    private static long Size(Result result) =>
        result.Output.LongLength + result.Error.LongLength;
}
