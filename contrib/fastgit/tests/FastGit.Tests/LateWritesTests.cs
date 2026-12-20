using static FastGit.JournalFence;

namespace FastGit;

public sealed class LateWritesTests
{
    private const FileAttributes Regular = FileAttributes.Archive;
    private static readonly ParentId A = new(1, true), B = new(2, true), C = new(5, true);
    private static readonly UInt128 Created = ((UInt128)1 << 96) + 3;
    private static readonly PathChange Concurrent = new("c/other", ChangeKind.Modified);

    private static ImportedDirectories Batch()
    {
        var batch = new ImportedDirectories();
        batch.Locate(A, "a");
        batch.Locate(B, "b");
        batch.Locate(C, "c");
        batch.Record(A, 3, 0x80000002, Regular);
        batch.Record(A, 4, 0x80008000, Regular);
        batch.Record(B, Created, 0x102, Regular);
        batch.Record(B, Created, 0x80000102, Regular);
        batch.Record(B, Created, 0x80008002, Regular);
        batch.Record(C, 6, 2, Regular);
        return batch;
    }

    private static string Resolve(FileWrite write, bool _) =>
        write.Parent + "/" + (write.Child == Created ? "new" : write.Child.ToString());

    [Fact]
    public void ExternalLinkMustBeIndependentOfAllLocalParentsAndChildren()
    {
        var outside = new ParentId(20, true);
        var metadata = new ParentId(30, true);
        var batch = Batch();
        batch.Locate(metadata, ".git");
        batch.Record(outside, 21, 0x80010000, Regular);
        Assert.False(batch.OnlyExternalLinks());
        batch.Locate(outside, null);
        Assert.True(batch.OnlyExternalLinks());
        batch.Record(metadata, 21, 0x80000002, Regular);
        Assert.False(batch.OnlyExternalLinks());
        foreach (uint linked in new uint[] { 1, 3, 6 })
        {
            batch = Batch();
            batch.Locate(outside, null);
            batch.Record(outside, linked, 0x80010000, Regular);
            Assert.False(batch.OnlyExternalLinks());
        }
        batch = Batch();
        batch.Locate(outside, null);
        batch.Record(C, outside.Value, 0x80000100, FileAttributes.Directory);
        batch.Record(outside, 21, 0x80010000, Regular);
        Assert.False(batch.OnlyExternalLinks());
    }

    [Fact]
    public void TwoLateClosesCanArriveWithoutAnyNotifications()
    {
        var batch = new ImportedDirectories();
        batch.Locate(A, "a");
        batch.Record(A, 3, 0x80000002, Regular);
        batch.Record(A, 4, 0x80000002, Regular);
        List<PathChange> paths = [];
        Assert.False(batch.TryRecoverWrites(paths, ["a", "missing"], Resolve));
        Assert.Empty(paths);
        Assert.True(batch.TryRecoverWrites(paths, ["a"], Resolve));
        Assert.Equal(new PathChange[]
        {
            new("a/3", ChangeKind.Modified), new("a/4", ChangeKind.Modified)
        }, paths.OrderBy(item => item.Path, StringComparer.Ordinal));
    }

    [Fact]
    public void BareFileClosesAndDirectoryChangesUseTheRightIdentityChecks()
    {
        var batch = new ImportedDirectories();
        batch.Locate(A, "a");
        batch.Record(A, 3, 0x80000000, Regular);
        batch.Record(A, 3, 0x80000000, Regular);
        batch.Record(A, 4, 0x80000100, FileAttributes.Directory);
        batch.Record(A, 5, 0x80008000, FileAttributes.Directory);
        List<PathChange> paths = [];
        List<UInt128> observed = [];
        var visits = new HashSet<UInt128>();
        Assert.True(batch.TryRecoverWrites(paths, ["a"], (write, directory) =>
        {
            Assert.True(visits.Add(write.Child));
            Assert.Equal(write.Child != 3, directory);
            return Resolve(write, directory);
        }, observeFile: observed.Add));
        Assert.True(visits.SetEquals([3, 4, 5]));
        Assert.Equal((UInt128)3, Assert.Single(observed));
        Assert.Equal(new PathChange[]
        {
            new("a/3", ChangeKind.Modified), new("a/4", ChangeKind.Added),
            new("a/5", ChangeKind.Modified)
        }, paths.OrderBy(item => item.Path, StringComparer.Ordinal));
    }

    [Fact]
    public void OnlyMissingChildrenAreVerifiedOnceAndAppended()
    {
        List<PathChange> paths = [Concurrent];
        var visits = new HashSet<FileWrite>();
        Assert.True(Batch().TryRecoverWrites(paths, ["a", "b"], (write, directory) =>
        {
            Assert.False(directory);
            Assert.True(visits.Add(write));
            return Resolve(write, directory);
        }));
        Assert.True(visits.SetEquals([new("a", 3, A.Value, true),
            new("a", 4, A.Value, true), new("b", Created, B.Value, true)]));
        Assert.Equal(Concurrent, paths[0]);
        Assert.Equal(new PathChange[]
        {
            new("a/3", ChangeKind.Modified), new("a/4", ChangeKind.Modified),
            new("b/new", ChangeKind.Added)
        }, paths.Skip(1).OrderBy(item => item.Path, StringComparer.Ordinal));
    }

    private static void Reject(ImportedDirectories batch,
        Func<FileWrite, bool, string?>? resolve = null, ReadBudget budget = default)
    {
        List<PathChange> paths = [Concurrent];
        Assert.False(batch.TryRecoverWrites(paths, ["a", "b"], resolve ?? Resolve, budget));
        Assert.Equal(Concurrent, Assert.Single(paths));
    }

    [Theory]
    [InlineData(0x80000000u)]
    [InlineData(0x80000102u)]
    public void ADirectoryNeedsCreateOrBasicWithoutData(uint reason)
    {
        var batch = Batch();
        batch.Record(A, 7, reason, FileAttributes.Directory);
        Reject(batch);
    }

    [Theory]
    [InlineData(0x200u)]
    [InlineData(0x1000u)]
    [InlineData(0x2000u)]
    [InlineData(0x80010000u)]
    [InlineData(0x80008000u, FileAttributes.Directory)]
    [InlineData(2u, FileAttributes.ReparsePoint)]
    [InlineData(2u, FileAttributes.Device)]
    [InlineData(2u, Regular, 1u)]
    public void ASubsequentWriteCannotClearUnsafeEvidence(uint reason,
        FileAttributes attributes = Regular, uint source = 0)
    {
        var batch = Batch();
        batch.Record(A, 3, reason, attributes, source);
        batch.Record(A, 3, 0x80000002, Regular);
        Reject(batch);
    }

    [Fact]
    public void IncompleteJournalAndConflictingIdentitiesVetoAllWrites()
    {
        var batch = Batch();
        batch.RejectIncompleteJournal();
        Reject(batch);
        foreach (var (parent, child) in new[] { (B, 3u), (C, 3u), (A, 2u), (A, 0u) })
        {
            batch = Batch();
            batch.Record(parent, child, 0x80000002, Regular);
            Reject(batch);
        }
    }

    [Theory]
    [InlineData("a/3")]
    [InlineData("A/4")]
    [InlineData("a/sub/4")]
    [InlineData("a/.gitignore")]
    public void EachChildNeedsADistinctOrdinaryNameInItsExactParent(string path) =>
        Reject(Batch(), (write, dir) => write.Child == 4 ? path : Resolve(write, dir));

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    [Fact]
    public void OnlyDistinctLocalClosesCanDeferAProbe()
    {
        var clock = new Clock();
        var budget = new ReadBudget(clock);
        var batch = new ImportedDirectories();
        batch.Locate(A, "a");
        batch.Locate(B, ".git");
        batch.Locate(C, null);
        for (uint i = 10; i < 30; i++)
        {
            batch.Record(A, 3, 0x80000000, Regular);
            batch.Record(B, i, 0x80000000, Regular);
            batch.Record(C, i + 20, 0x80000000, Regular);
            batch.Record(A, i + 40, 0x80000002, Regular);
        }
        Assert.False(batch.NeedsFullCloseRead(budget));
        batch.Record(A, 4, 0x80000000, Regular);
        Assert.False(batch.NeedsFullCloseRead(budget));
        clock.Now = 10;
        Assert.True(batch.NeedsFullCloseRead(budget));
        batch.RejectIncompleteJournal();
        Assert.False(batch.NeedsFullCloseRead(budget));
        batch.Begin();
        Assert.False(batch.NeedsFullCloseRead(budget));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LastLookupCanStillVetoTheWholeBatch(bool timeout)
    {
        var clock = new Clock();
        var budget = new ReadBudget(clock);
        budget.Extend();
        int visits = 0;
        Reject(Batch(), (write, directory) =>
        {
            if (++visits == 3)
            {
                if (!timeout) return null;
                clock.Now = 100;
            }
            return Resolve(write, directory);
        }, budget);
        Assert.Equal(3, visits);
    }
}
