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
        Assert.Null(batch.CheckWrites(["a", "missing"], Resolve));
        var plan = Assert.NotNull(batch.CheckWrites(["a"], Resolve));
        List<PathChange> paths = [];
        plan.Apply(paths, id => Assert.Fail($"Already observed {id}"));
        Assert.Equal(new PathChange[]
        {
            new("a/3", ChangeKind.Modified), new("a/4", ChangeKind.Modified)
        }, paths);
    }

    [Fact]
    public void BareFileClosesAndDirectoryChangesUseTheRightIdentityChecks()
    {
        var batch = new ImportedDirectories();
        batch.Locate(A, "a");
        batch.Record(A, Created, 0x80000100, Regular);
        batch.Record(A, 3, 0x80000000, Regular);
        batch.Record(A, 3, 0x80000000, Regular);
        batch.Record(A, 4, 0x80000100, FileAttributes.Directory);
        batch.Record(A, 5, 0x80008000, FileAttributes.Directory);
        var visits = new HashSet<UInt128>();
        var plan = Assert.NotNull(batch.CheckWrites(["a"], (write, directory) =>
        {
            Assert.True(visits.Add(write.Child));
            Assert.Equal(write.Child == 4 || write.Child == 5, directory);
            return Resolve(write, directory);
        }));
        Assert.True(visits.SetEquals([Created, 3, 4, 5]));
        List<PathChange> paths = [];
        List<UInt128> observed = [];
        plan.Apply(paths, id =>
        {
            Assert.Empty(paths);
            observed.Add(id);
        });
        Assert.Equal(new UInt128[] { Created, 3 }, observed);
        Assert.Equal(new PathChange[]
        {
            new("a/new", ChangeKind.Added),
            new("a/3", ChangeKind.Modified), new("a/4", ChangeKind.Added),
            new("a/5", ChangeKind.Modified)
        }, paths);
    }

    [Fact]
    public void OnlyMissingChildrenAreVerifiedOnceAndAppended()
    {
        var visits = new HashSet<FileWrite>();
        var plan = Assert.NotNull(Batch().CheckWrites(["a", "b"], (write, directory) =>
        {
            Assert.False(directory);
            Assert.True(visits.Add(write));
            return Resolve(write, directory);
        }));
        Assert.True(visits.SetEquals([new("a", 3, A.Value, true),
            new("a", 4, A.Value, true), new("b", Created, B.Value, true)]));
        List<PathChange> paths = [Concurrent];
        plan.Apply(paths, id => Assert.Fail($"Already observed {id}"));
        Assert.Equal(new PathChange[]
        {
            Concurrent,
            new("a/3", ChangeKind.Modified), new("a/4", ChangeKind.Modified),
            new("b/new", ChangeKind.Added)
        }, paths);
    }

    private static void Reject(ImportedDirectories batch,
        Func<FileWrite, bool, string?>? resolve = null, ReadBudget budget = default) =>
        Assert.Null(batch.CheckWrites(["a", "b"], resolve ?? Resolve, budget));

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
    public void DelayedRenameClosesDeferBeforeAProbeConsumesTheBatch(bool folded)
    {
        var clock = new Clock();
        var batch = new ImportedDirectories();
        for (uint i = 10; i < 22; i++)
        {
            batch.Record(A, i, 0x80002000, Regular);
            batch.Record(B, i + 20, 0x80002000, Regular);
        }
        batch.Locate(A, "a");
        batch.Locate(B, null);
        if (folded) batch.Locate(C with { DeletedSubtree = true }, "b");
        Assert.True(batch.NeedsFullCloseRead(new ReadBudget(clock)));
        if (folded) return;

        // Spend exactly one millisecond per physical lookup. The short
        // probe cannot finish, while a fresh foreground read can.
        ImportedDirectories.BoundaryPlan? Check(bool foreground)
        {
            var budget = new ReadBudget(clock, largeRead: foreground);
            budget.Extend(busy: true);
            return batch.CheckBoundaries(["a"], false, (file, _) =>
            {
                clock.Now++;
                return $"a/{file.Child}";
            }, new(_ => true, _ => true, _ => false, (_, _) => true), budget);
        }
        Assert.Null(Check(false));
        Assert.NotNull(Check(true));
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
