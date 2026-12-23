namespace FastGit;

// Each word is one stream of dependent steps. A merge can pause a stream,
// never run it backwards. The alphabet belongs to the replay fixture.
internal static class EventOrders
{
    internal static IEnumerable<string> Merge(params string[] streams)
    {
        int[] next = new int[streams.Length];
        char[] word = new char[streams.Sum(stream => stream.Length)];
        foreach (var order in Visit(0)) yield return order;

        IEnumerable<string> Visit(int at)
        {
            if (at == word.Length)
            {
                yield return new(word);
                yield break;
            }
            for (int i = 0; i < streams.Length; i++)
            {
                if (next[i] == streams[i].Length) continue;
                word[at] = streams[i][next[i]++];
                foreach (var order in Visit(at + 1)) yield return order;
                next[i]--;
            }
        }
    }

    // Bounded traces only. Test subsequences in increasing length, including
    // non-contiguous deletions. The caller keeps causal dependencies and
    // requires the same failure, not just any failure on an incomplete input.
    internal static string Smallest(string original, Func<string, bool> reproduces)
    {
        char[] word = new char[original.Length];
        for (int length = 0; length < word.Length; length++)
            if (Find(0, 0, length) is { } smaller) return smaller;
        return original;

        string? Find(int start, int at, int remaining)
        {
            if (remaining == 0)
            {
                string candidate = new(word, 0, at);
                return reproduces(candidate) ? candidate : null;
            }
            for (int i = start; i <= original.Length - remaining; i++)
            {
                word[at] = original[i];
                if (Find(i + 1, at + 1, remaining - 1) is { } found) return found;
            }
            return null;
        }
    }
}
