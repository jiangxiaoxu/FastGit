using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.ListingFixture;

namespace FastGit;

internal static class ListingFixture
{
    // A full path, one DT_REG entry and the end of the directory.
    internal static byte[] Page(byte marker) =>
        [1, 0, 0, 0, 0, 0, .. "src/\0"u8, 2, (byte)('a' + marker), 0, 0];

    // The next path is src/ itself. Its entire name is a prefix of
    // src/Lib/, so save_page emits only the shared length and two NULs.
    internal static byte[] ChildThenParent() =>
        [2, 0, 0, 0, 0, 0, .. "src/Lib/\0\0"u8, 4, 0, 0, 0];

    internal static byte[] Frame(byte[] exact, byte marker)
    {
        var body = Page(marker);
        byte[] result = [.. "RAW1"u8, .. new byte[8], .. exact, .. body];
        WriteInt32LittleEndian(result.AsSpan(4), exact.Length);
        WriteInt32LittleEndian(result.AsSpan(8), body.Length);
        return result;
    }
}

[Collection("Volume journal")]
public sealed class ListingCheckpointTests
{
    private static byte[] WithDirty(byte marker, ReadOnlySpan<byte> dirty, params byte[] more)
    {
        var frame = Frame([], marker);
        foreach (var part in more) frame = [.. frame, .. Page(part).AsSpan(4)];
        WriteInt32LittleEndian(frame.AsSpan(4), dirty.Length);
        WriteInt32LittleEndian(frame.AsSpan(8), frame.Length - 12);
        WriteInt32LittleEndian(frame.AsSpan(12), more.Length + 1);
        return [.. frame, .. dirty];
    }

    [Fact]
    public void ListingTicketsCannotReadOrPublishExactViews() =>
        RepositoryFixture.WithIndex((repo, view) =>
        {
            var request = view with { Kind = CacheKind.Listings, Key = [] };
            Assert.Null(repo.BorrowListings(1, request));
            var walk = repo.Begin(1, view)!;
            Assert.Null(repo.Begin(1, request));
            Assert.Null(repo.BorrowListings(1, view));
            var reader = repo.BorrowListings(1, request)!;
            Assert.False(reader.Hit);
            Assert.NotEqual(Guid.Empty, reader.Token);
            Assert.False(repo.TryListingCheckpoint(1, walk.Token, Page(1)));
            Assert.False(repo.TryListingCheckpoint(2, reader.Token, Page(1)));
            Assert.False(repo.TryListingCheckpoint(1, reader.Token, Frame([7], 1)));
            Assert.False(repo.Publish(1, reader.Token, [7], []));
            Assert.True(repo.TryListingCheckpoint(1, reader.Token, Page(1)));
            Assert.False(repo.Begin(2, view)!.Hit);

            // A broken optional page cannot displace the checkpoint or
            // prevent a separately framed exact result from being used.
            var malformed = Frame([7], 2);
            malformed[^1] = 1;
            Assert.True(repo.Publish(1, walk.Token, malformed, []));
            Assert.Equal(new byte[] { 7 }, repo.Begin(2, view)!.Data);
            Assert.Equal(Frame([], 1), repo.BorrowListings(2, request)!.Data);
            repo.ApplyChanges(new(false, true, []));
            Assert.False(repo.TryListingCheckpoint(1, reader.Token, Page(3)));
            Assert.False(repo.BorrowListings(2, request)!.Hit);
        });

    [Fact]
    public void LateBatchesKeepAllChangesSinceTheirOwnTicket() =>
        RepositoryFixture.WithIndex((repo, view) =>
        {
            Assert.NotNull(repo.Begin(1, view));
            var request = view with { Kind = CacheKind.Listings, Key = [] };
            var first = repo.BorrowListings(1, request)!;
            repo.ApplyChanges(new(false, false, [new("src/x", ChangeKind.Added)]));
            Assert.True(repo.TryListingCheckpoint(1, first.Token, Page(1)));
            var next = repo.BorrowListings(2, request)!;
            Assert.Equal("src/x\0"u8.ToArray(), next.Dirty);
            Assert.True(repo.TryListingCheckpoint(2, next.Token, Page(2)));
            repo.ApplyChanges(new(false, false, [new("lib/y", ChangeKind.Removed)]));
            Assert.True(repo.TryListingCheckpoint(1, first.Token, Page(3)));
            Assert.False(repo.TryListingCheckpoint(1, first.Token, Page(2)));

            // Newest observations come last even when they arrive first.
            // Two batches under the same ticket carry the dirty list once.
            byte[] expected = [.. WithDirty(1, "src/x\0lib/y\0"u8, 3), .. WithDirty(2, "lib/y\0"u8)];
            var borrowed = repo.BorrowListings(3, request)!;
            Assert.True(borrowed.Hit);
            Assert.Empty(borrowed.Dirty);
            Assert.Equal(expected, borrowed.Data);
        });

    [Fact]
    public void InvalidSecondPageRejectsTheWholeBatch()
    {
        var cache = new DirectoryCache();
        Assert.True(cache.PutListings(Page(1), [], 1));
        var before = cache.GetListings(out _);
        var valid = ChildThenParent();
        var overlong = ChildThenParent();
        overlong[^4] = 9;
        var partial = ChildThenParent();
        partial[^4] = 3; // "src" without its trailing slash
        byte[][] invalid = [
            valid[..^1], [.. valid, 0], overlong, partial,
            [.. valid[..^1], 2, .. "file\0"u8],
            [.. valid[..^1], 4, .. "file\0\0"u8],
            [.. valid[..^1], 2, .. ".GitIgnore\0\0"u8]
        ];
        foreach (var batch in invalid)
        {
            Assert.False(cache.PutListings(batch, [], 2, Guid.NewGuid()));
            Assert.Same(before, cache.GetListings(out _));
        }
        Assert.True(cache.PutListings(valid, [], 2, Guid.NewGuid()));
    }

    [Fact]
    public void RollingBatchEvictionPreservesOtherPagesAndTheirInvalidations()
    {
        var cache = new DirectoryCache();
        var ticket = Guid.NewGuid();
        for (int i = 0; i < 513; i++)
        {
            byte[] page = [1, 0, 0, 0, 0, 0, .. System.Text.Encoding.UTF8.GetBytes($"src/{i}/\0\0")];
            Assert.True(cache.PutListings(page, [], 1, ticket));
            if (i == 0) cache.Invalidate([new("dir/x", ChangeKind.Removed)]);
        }
        var data = cache.GetListings(out var dirty)!;
        Assert.Equal("dir/x\0"u8.ToArray(), dirty);
        Assert.Equal(512, ReadInt32LittleEndian(data.AsSpan(12)));
        Assert.True(data.AsSpan(18).StartsWith("src/1/\0"u8));
        Assert.True(data.AsSpan().EndsWith("src/512/\0\0"u8));
    }

    [Fact]
    public void OnlyTheOverflowingBatchIsEvictedAndClearFencesBothKinds()
    {
        var cache = new DirectoryCache(2);
        Assert.True(cache.PutListings(Page(1), [new("a", ChangeKind.Removed)], 1));
        Assert.True(cache.PutListings(Page(2), [], 2, Guid.NewGuid()));
        byte[] both = [.. WithDirty(1, "a\0"u8), .. Frame([], 2)];
        Assert.Equal(both, cache.GetListings(out _));
        cache.Invalidate([new("b", ChangeKind.Added)]);
        Assert.Equal(Frame([], 2), cache.GetListings(out var dirty));
        Assert.Equal("b\0"u8.ToArray(), dirty);
        cache.Clear();
        Assert.False(cache.PutListings(Page(3), [], 1));
        Assert.False(cache.PutListings(Page(4), [], 2, Guid.NewGuid()));
        Assert.Null(cache.GetListings(out _));
        Assert.Equal(0, cache.Bytes);
    }
}
