namespace FastGit;

public sealed class ResultCacheTests
{
    [Fact]
    public void AdmissionUsesTheSameByteBudgetAsEviction()
    {
        var cache = new ResultCache<string>(5);
        var complete = new Result(1, [1, 2, 3], [4, 5]);
        var oversized = complete with { Error = [4, 5, 6] };
        Assert.True(cache.CanStore(complete));
        Assert.False(cache.CanStore(oversized));
        cache.Add("first", Result.Ok([0]));
        cache.Add("second", complete);
        Assert.Equal(1, cache.Evictions);
        Assert.Equal(5, cache.Bytes);
        cache.Add("second", oversized);
        Assert.False(cache.TryGetValue("second", out _));
        Assert.Equal(0, cache.Bytes);
    }

    [Fact]
    public void AlternatingKeysKeepTheMostRecentlyReadBytes()
    {
        var cache = new ResultCache<string>(5);
        var first = Result.Ok([1, 2]);
        var difference = new Result(1, [3, 4, 5], []);
        cache.Add("first", first);
        cache.Add("second", Result.Ok([0, 0, 0]));
        Assert.True(cache.TryGetValue("first", out var hit));
        Assert.Same(first, hit);
        cache.Add("third", difference);
        Assert.False(cache.TryGetValue("second", out _));
        Assert.True(cache.TryGetValue("first", out _));
        Assert.True(cache.TryGetValue("third", out hit));
        Assert.Same(difference, hit);
        Assert.Equal(5, cache.Bytes);
        Assert.Equal(1, cache.Evictions);

        cache.Add("large", Result.Ok(new byte[6]));
        Assert.Equal(2, cache.Count);
        cache.Add("fourth", Result.Ok(new byte[5]));
        Assert.Equal(1, cache.Count);
        Assert.Equal(3, cache.Evictions);
        Assert.Equal(5, cache.Bytes);
    }

    [Fact]
    public void ManySmallEntriesDoNotFlushTheWholeCache()
    {
        var cache = new ResultCache<int>(1000);
        for (int i = 0; i < ResultCache<int>.Limit; i++)
            cache.Add(i, Result.Ok([]));
        Assert.True(cache.TryGetValue(0, out _));
        cache.Add(-1, Result.Ok([1]));
        Assert.Equal(ResultCache<int>.Limit, cache.Count);
        Assert.False(cache.TryGetValue(1, out _));
        Assert.True(cache.TryGetValue(0, out _));
        Assert.Equal(1, cache.Evictions);
    }

    [Fact]
    public void ReplacementAndInvalidationAreNotCapacityEvictions()
    {
        var cache = new ResultCache<(string Request, string? Names)>(5);
        cache.Add(("status", "a"), Result.Ok([1]));
        cache.Add(("status", null), Result.Ok([2, 3]));
        cache.Add(("diff", null), Result.Ok([4]));
        cache.Add(("status", null), Result.Ok([5, 6, 7]));
        Assert.Equal(3, cache.Count);
        Assert.Equal(5, cache.Bytes);
        cache.RemoveWhere(key => key.Names == null);
        Assert.Equal(1, cache.Bytes);
        Assert.True(cache.TryGetValue(("status", "a"), out _));
        Assert.False(cache.TryGetValue(("status", null), out _));
        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.Bytes);
        Assert.Equal(0, cache.Evictions);
    }
}
