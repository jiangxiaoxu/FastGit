using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.JournalFence;

namespace FastGit;

public sealed class JournalFenceTests
{
    [Fact]
    public void RequiresContinuousJournalCoverage()
    {
        var previous = new Watermark(12, 10, 200);
        Assert.True(previous.Covers(previous));
        Assert.True(new Watermark(12, 200, 300).Covers(previous));
        Assert.False(new Watermark(15, 10, 300).Covers(previous));
        Assert.False(new Watermark(12, 201, 300).Covers(previous));
        Assert.False(new Watermark(12, 10, 199).Covers(previous));
    }

    [Fact]
    public void ParentIdsUseBothHalvesAndDeduplicateAcrossPages()
    {
        UInt128 high = (UInt128)1 << 100;
        ParentId[] parents = new ParentId[3];
        int count = 0;
        long position = 100;
        byte[] first = Page(100, 300, (3, high), (3, high), (2, 24));
        byte[] second = Page(300, 500, (3, high), (3, high + 1), (2, 24));
        Assert.True(ParsePage(first, ref position, parents, ref count,
            out _));
        Assert.Equal(300, position);
        Assert.True(ParsePage(second, ref position, parents, ref count,
            out _));
        Assert.Equal(500, position);
        Assert.Equal(3, count);
        Assert.Equal(new ParentId(high, true), parents[0]);
        Assert.Equal(new ParentId(24, false), parents[1]);
        Assert.Equal(new ParentId(high + 1, true), parents[2]);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void ResolvesDeletedParentsOnlyOutsideTheWorktree(int format)
    {
        ushort version = (ushort)format;
        UInt128 high = version == 3 ? (UInt128)1 << 96 : 0;
        UInt128 parent = high + 8, child = high + 7;
        ParentId[] ids = new ParentId[3];
        int count = 0;
        long position = 100;
        var changes = Page(100, 200, (version, child), (version, parent));
        Assert.True(ParsePage(changes, ref position, ids, ref count,
            out _));
        var removal = DeletePage(200, version, child, parent);
        Assert.True(ParsePage(removal, ref position, ids, ref count,
            out _));
        Assert.Equal(1, count);
        Assert.Equal(parent, ids[0].Value);
        Assert.True(ids[0].DeletedSubtree);

        // The remaining parent can itself be deleted in another page.
        var next = DeletePage(300, version, parent, high + 9);
        Assert.True(ParsePage(next, ref position, ids, ref count,
            out _));
        Assert.Equal(1, count);
        Assert.Equal(high + 9, ids[0].Value);
        Assert.True(ids[0].DeletedSubtree);

        const string root = @"\\?\E:\Repo";
        List<string> changed = [];
        Assert.True(CollectDirectory(root, root + @"-other\Temp", changed,
            ids[0].DeletedSubtree));
        Assert.False(CollectDirectory(root, root, changed,
            ids[0].DeletedSubtree));
        Assert.False(CollectDirectory(root, root + @"\Src", changed,
            ids[0].DeletedSubtree));
        Assert.Empty(changed);
    }

    private static byte[] DeletePage(long start, ushort version,
        UInt128 child, UInt128 parent)
    {
        byte[] page = Page(start, start + 100, (version, parent));
        var record = page.AsSpan(8);
        if (version == 2)
            WriteUInt64LittleEndian(record[8..], (ulong)child);
        else
            WriteUInt128LittleEndian(record[8..], child);
        int reason = version == 2 ? 40 : 56;
        WriteUInt32LittleEndian(record[reason..], 0x80000200);
        WriteUInt32LittleEndian(record[(reason + 12)..], 0x10);
        return page;
    }

    [Fact]
    public void InvalidAndOversizedPagesRequireFullValidation()
    {
        byte[] valid = Page(100, 200, (3, 1));
        foreach (int length in new[] { 0, 7, 8, 9, valid.Length - 1 })
            Reject(valid[..length]);
        foreach (int length in new[] { -1, 0, 64, 79, 88 })
        {
            var invalid = valid.ToArray();
            WriteInt32LittleEndian(invalid.AsSpan(8), length);
            Reject(invalid);
        }
        Reject(Page(100, 100, (3, 1)));
        Reject(Page(99, 200, (3, 1)));
        Reject(Page(100, 200, (4, 1)));
        Reject(Page(100, 200, (2, 0)));
        Reject(Page(100, 200, (3, 1), (3, 2)), true);

        static void Reject(byte[] page, bool budget = false)
        {
            long position = 100;
            int count = 0;
            Assert.False(ParsePage(page, ref position, new ParentId[1],
                ref count, out bool full));
            Assert.Equal(budget, full);
            Assert.Equal(100, position);
        }
    }

    [Theory]
    [InlineData("fsmonitor--daemon/cookies", true)]
    [InlineData("worktrees/project one/fsmonitor--daemon/cookies", true)]
    [InlineData("worktrees//fsmonitor--daemon/cookies", false)]
    [InlineData("worktrees/one/fsmonitor--daemon/cookies/foo", false)]
    [InlineData("refs/heads/fsmonitor--daemon/cookies", false)]
    [InlineData("fsmonitor--daemon/cookies-new", false)]
    [InlineData("fsmonitor--daemon", false)]
    public void MatchesOnlyCookieDirectoriesUnderGitMetadata(string parent,
        bool expected)
    {
        Assert.Equal(expected, Observation.IsCookieDirectory(parent));
    }

    [Fact]
    public void DeletedSequencerDirectoriesStayInTheMetadataStream()
    {
        const string root = @"\\?\E:\Work\Repo";
        List<string> changed = [];
        Assert.True(CollectDirectory(root, root + @"\.git", changed, true));
        Assert.True(CollectDirectory(root, root + @"\.git\refs",
            changed, true));
        Assert.False(CollectDirectory(root, root + @"\.github",
            changed, true));
        Assert.False(CollectDirectory(root, root + @"\src\.git",
            changed, true));
        Assert.False(CollectDirectory(root, root, changed, true));
        Assert.Equal(new[] { ".git", ".git/refs" }, changed);
    }

    [Fact]
    public void PublishesOnlyRelativeDirectoriesInsideThePhysicalRoot()
    {
        const string root = @"\\?\E:\Work\Repo";
        List<string> changed = [];
        Assert.True(CollectDirectory(root, root + @"\", changed, false));
        Assert.True(CollectDirectory(root, root + "\\Code\\\u811a\u672c",
            changed, false));
        Assert.True(CollectDirectory(root, root + @"-2\Other", changed, false));
        Assert.True(CollectDirectory(root, @"\\?\E:\Work", changed, false));
        Assert.True(CollectDirectory(root, @"\\?\D:\Work\Repo\Other",
            changed, false));
        Assert.False(CollectDirectory(root, @"\\?\E:\Work\repo\Other",
            changed, false));
        Assert.Equal(new[] { "", "Code/脚本" }, changed);
    }

    [Fact]
    public void LocalJournalWhenAvailableSeparatesSiblingWorktrees()
    {
        var temp = Directory.CreateTempSubdirectory("fastgit-usn-");
        try
        {
            string root = temp.CreateSubdirectory("repo").FullName;
            string nested = temp.CreateSubdirectory(@"repo\Src\Child").FullName;
            string sibling = temp.CreateSubdirectory(@"repo-2\Other").FullName;
            using var fence = TryOpen(root);
            if (fence is null)
                return; // 支持关闭 USN 的本地卷, 不替用户启用.

            HashSet<string> changed = new(StringComparer.OrdinalIgnoreCase);
            // 测试进程共享整卷日志, 别处删除目录可让一次读取合法地失效.
            for (int attempt = 0; attempt < 8; attempt++)
            {
                var scratch = Directory.CreateDirectory(
                    Path.Combine(sibling, "scratch"));
                File.AppendAllText(Path.Combine(scratch.FullName, "x"), "a");
                scratch.Delete(recursive: true);
                File.AppendAllText(Path.Combine(sibling, "ignored"), "a");
                File.AppendAllText(Path.Combine(root, "a"), "a");
                File.AppendAllText(Path.Combine(nested, "b"), "b");
                if (fence.Drain(changed) != null)
                {
                    Assert.Empty(changed);
                    continue;
                }
                Assert.Equal(new[] { "", "Src/Child" }, changed.Order(StringComparer.Ordinal));
                return;
            }
            Assert.Fail("Unable to resolve any continuous USN batch.");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static byte[] Page(long start, long next, params (ushort Version, UInt128 Parent)[] records)
    {
        byte[] page = new byte[8 + records.Sum(record => record.Version == 2 ? 64 : 80)];
        WriteInt64LittleEndian(page, next);
        var data = page.AsSpan(8);
        foreach (var (version, parent) in records)
        {
            int length = version == 2 ? 64 : 80;
            WriteInt32LittleEndian(data, length);
            WriteUInt16LittleEndian(data[4..], version);
            if (version == 2)
                WriteUInt64LittleEndian(data[16..], (ulong)parent);
            else
                WriteUInt128LittleEndian(data[24..], parent);
            WriteInt64LittleEndian(data[(version == 2 ? 24 : 40)..], start++);
            data = data[length..];
        }
        return page;
    }
}
