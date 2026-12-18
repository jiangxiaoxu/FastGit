using static FastGit.JournalFence;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

public sealed class ImportedDirectoriesTests
{
    private const FileAttributes Dir = FileAttributes.Directory;
    private const string Parent = "Cache/Incoming";
    private const string Moved = Parent + "/moved";
    private const string Nested = Moved + "/child";
    private static readonly ParentId Outside = new(1, true);
    private static readonly ParentId Target = new(2, true);
    private static readonly ParentId Folder = new(3, true);
    private static readonly ParentId Leaf = new(4, true);
    private static List<PathChange> Events =>
        [new(Moved, ChangeKind.Added), new(Parent, ChangeKind.Modified)];

    private static ImportedDirectories Import(bool source = true)
    {
        var batch = new ImportedDirectories();
        batch.Locate(Outside, null);
        batch.Locate(Target, Parent);
        batch.Locate(Folder, Moved);
        batch.Locate(Leaf, Nested);
        batch.Record(Folder, Leaf.Value, 0x80000100, Dir);
        batch.Record(Leaf, 5, 0x102, 0);
        batch.Record(Leaf, 5, 0x80000102, 0);
        batch.Record(Leaf, 6, 0x80008000, 0);
        if (source) batch.Record(Outside, Folder.Value, 0x1000, Dir);
        batch.Record(Target, Folder.Value, 0x2000, Dir);
        batch.Record(Target, Folder.Value, 0x80002000, Dir);
        return batch;
    }

    private static bool SameDirectory(string name) => name == "Cache";
    private static string Resolve(FileWrite child, bool directory) =>
        child.Parent + "/" + (directory
            ? child.Child == Folder.Value ? "moved" : "child"
            : child.Child.ToString());

    [Fact]
    public void ChecksEveryChildOnceIncludingBasicInformationChanges()
    {
        var batch = Import();
        var visited = new HashSet<UInt128>();
        Assert.True(batch.Matches(Events, [Moved, Nested], SameDirectory,
            (child, directory) =>
            {
                Assert.True(visited.Add(child.Child));
                return Resolve(child, directory);
            }));
        Assert.True(visited.SetEquals([3, 4, 5, 6]));
        foreach (var id in visited)
            Assert.False(batch.Matches(Events, [Moved, Nested], SameDirectory,
                (child, dir) => child.Child == id
                    ? null : Resolve(child, dir)));
        Assert.False(batch.Matches(Events, [Moved, Nested], _ => false,
            Resolve));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0x200)]
    [InlineData(0x800)]
    [InlineData(0x1000)]
    [InlineData(0x10000)]
    [InlineData(0x100000)]
    [InlineData(0x2000000)]
    [InlineData(2, FileAttributes.ReparsePoint)]
    [InlineData(2, FileAttributes.Device)]
    public void UnsafeRecordsCannotBeClearedByLaterData(int reason,
        FileAttributes attributes = 0)
    {
        var batch = Import();
        batch.Record(Leaf, 6, (uint)reason, attributes);
        batch.Record(Leaf, 6, 0x80000002, 0);
        Assert.False(batch.Matches(Events, [Moved, Nested], SameDirectory, Resolve));
    }

    [Fact]
    public void TheOldParentCanStillVetoTheMovedDirectory()
    {
        var batch = Import();
        batch.Record(Outside, 99, 0x800, Dir);
        Assert.True(batch.Matches(Events, [Moved, Nested], SameDirectory, Resolve));
        batch.Record(Outside, Folder.Value, 0x800, Dir);
        batch.Record(Outside, Folder.Value, 0x1000, Dir);
        Assert.False(batch.Matches(Events, [Moved, Nested], SameDirectory, Resolve));
    }

    [Theory]
    [InlineData("Cache/Incoming/moved2")]
    [InlineData("Cache/Incoming/Moved")]
    [InlineData("Cache/Incoming/moved/.git")]
    [InlineData("Cache/Incoming/moved/.gitignore")]
    [InlineData("Cache/Incoming/moved/../outside")]
    [InlineData("Cache/Incoming/moved/.gitattributes")]
    [InlineData("Tracked")]
    public void UnmatchedParentsNeedAnExactDirectoryAncestor(string name)
    {
        var batch = Import();
        batch.Locate(new(7, true), name);
        Assert.False(batch.Matches(Events, [Moved, Nested, name],
            SameDirectory, Resolve));
    }

    [Fact]
    public void MatchedParentsCannotHideTrackedChangesOrLinks()
    {
        var batch = Import();
        batch.Record(Target, 8, 1, 0);
        Assert.False(batch.Matches(Events, [Moved, Nested], SameDirectory,
            (child, dir) => child.Child == 8 ? null : Resolve(child, dir)));
        batch.Locate(new(9, true), "Tracked");
        var events = Events;
        events.Add(new("Tracked/a", ChangeKind.Modified));
        Assert.False(batch.Matches(events, [Moved, Nested], SameDirectory,
            Resolve));
    }

    [Fact]
    public void RequiresAnActualAddedDirectoryAndTheOldName()
    {
        var batch = Import();
        Assert.False(Import(false).Matches(Events, [Moved, Nested],
            SameDirectory, Resolve));
        Assert.False(batch.Matches(Events, [Moved], SameDirectory, Resolve));
        Assert.False(batch.Matches(Events, [Moved, Nested], SameDirectory,
            (child, dir) => child.Child == 3 ? Moved + "2" :
                Resolve(child, dir)));
        var events = Events;
        events[0] = new(Moved, ChangeKind.RenamedTo);
        Assert.False(batch.Matches(events, [Moved, Nested], SameDirectory, Resolve));
    }

    [Fact]
    public void InvalidIdsAndOverBudgetBatchesAreNeverSampled()
    {
        foreach (UInt128 id in new UInt128[] { 0, Leaf.Value })
        {
            var invalid = Import();
            invalid.Record(Leaf, id, 2, 0);
            Assert.False(invalid.Matches(Events, [Moved, Nested], SameDirectory,
                Resolve));
        }
        var children = Import();
        var records = Import();
        for (uint i = 0; i < ImportedDirectories.ChildLimit; i++)
            children.Record(Leaf, i + 10, 2, 0);
        for (int i = 0; i < ImportedDirectories.RecordLimit; i++)
            records.Record(Leaf, 5, 2, 0);
        Assert.False(children.Matches(Events, [Moved, Nested], SameDirectory,
            Resolve));
        Assert.False(records.Matches(Events, [Moved, Nested], SameDirectory,
            Resolve));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void ReportsWritesBeforeParentFilteringAndDeletion(int version)
    {
        var root = Directory.CreateTempSubdirectory("fastgit-observe-");
        try
        {
            using var journal = TryOpen(root.FullName);
            if (journal == null) return;
            UInt128 high = version == 3 ? (UInt128)1 << 90 : 0;
            var budget = new ReadBudget(TimeProvider.System);
            var watched = new List<UInt128>();
            var parents = new ParentId[4];
            int count = 0;
            long position = 1;
            void Record(uint parent, uint child, uint reason, bool dir = false)
            {
                bool extended = version == 3;
                int size = extended ? 80 : 64;
                var page = new byte[8 + size];
                WriteInt64LittleEndian(page, position + 1);
                var record = page.AsSpan(8);
                WriteInt32LittleEndian(record, size);
                WriteUInt16LittleEndian(record[4..], (ushort)version);
                if (extended)
                {
                    WriteUInt128LittleEndian(record[8..], high + child);
                    WriteUInt128LittleEndian(record[24..], high + parent);
                }
                else
                {
                    WriteUInt64LittleEndian(record[8..], child);
                    WriteUInt64LittleEndian(record[16..], parent);
                }
                WriteInt64LittleEndian(record[(extended ? 40 : 24)..],
                    position);
                int offset = extended ? 56 : 40;
                WriteUInt32LittleEndian(record[offset..], reason);
                if (dir) WriteUInt32LittleEndian(record[(offset + 12)..], 16);
                Assert.True(ParsePage(page, ref position, parents, ref count,
                    ref budget, out _, journal, watched.Add));
            }
            Record(2, 3, 0x100);
            Record(2, 4, 0x8000);
            Record(2, 5, 0x2);
            Record(2, 6, 0x80010000);
            Record(2, 7, 0x8000, true);
            Record(2, 8, 0x80000200);
            Record(2, 9, 0x1000);
            Record(2, 10, 0x800);
            Record(1, 2, 0x80000200, true);
            Assert.True(journal.LinksChanged);
            Assert.Equal(1, count);
            Assert.True(parents[0].DeletedSubtree);
            Assert.Equal(new[] { high + 4, high + 5, high + 6, high + 8, high + 9, high + 10 }, watched);
        }
        finally { root.Delete(recursive: true); }
    }
}
