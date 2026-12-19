using static FastGit.JournalFence;

namespace FastGit;

public sealed class TransientRootProbeTests
{
    private const FileAttributes Dir = FileAttributes.Directory;
    private const FileAttributes LinkDir = Dir | FileAttributes.ReparsePoint;
    private static readonly ParentId Folder = new(2, true);
    private static readonly ParentId Root = new(1, true)
        { FirstChild = Folder.Value, DeletedSubtree = true };
    private static readonly ParentId Target = new(3, true);
    private static readonly ParentId Link = new(((UInt128)1 << 80) + 3, true);
    private static readonly ParentId Other = new(4, true);
    private static readonly DeletedTree Probe =
        new("", 3, Created: 3, DirectCreated: 1) { TransientProbe = true };

    internal readonly record struct Entry(ParentId Parent, UInt128 Child, uint Reason,
        FileAttributes Attributes = Dir);

    // ReFS sets the reparse attribute only after the initial create and
    // clears it before the final delete. The two leaf IDs share their low bits.
    internal static Entry[] Journal =>
    [
        new(Root, Folder.Value, 0x100), new(Root, Folder.Value, 0x80000100),
        new(Folder, Target.Value, 0x100), new(Folder, Target.Value, 0x80000100),
        new(Folder, Link.Value, 0x100), new(Folder, Link.Value, 0x100100, LinkDir),
        new(Folder, Link.Value, 0x80100100, LinkDir),
        new(Folder, Link.Value, 0x80000200), new(Folder, Target.Value, 0x80000200),
        new(Root, Folder.Value, 0x80000200)
    ];

    private static ImportedDirectories Batch(Entry[] entries)
    {
        var batch = new ImportedDirectories();
        foreach (var e in entries) batch.Record(e.Parent, e.Child, e.Reason, e.Attributes);
        return batch;
    }

    [Fact]
    public void OnlyACompleteJournalIdentifiesTheDeletedRootChild()
    {
        var batch = Batch(Journal);
        Assert.True(batch.IsTransientRootProbe(Root));
        batch.Locate(Other with { DeletedSubtree = true }, null);
        Assert.True(batch.IsTransientRootProbe(Root));
        Assert.False(batch.IsTransientRootProbe(Root with { Extended = false }));
        Assert.False(batch.IsTransientRootProbe(Root with { DeletedSubtree = false }));
        Assert.False(batch.IsTransientRootProbe(Root with { FirstChild = Target.Value }));
        batch.RejectIncompleteJournal();
        Assert.False(batch.IsTransientRootProbe(Root));
        batch = Batch(Journal);
        batch.Record(Other, 5, 2, FileAttributes.Archive, source: 1);
        Assert.False(batch.IsTransientRootProbe(Root));
    }

    [Fact]
    public void RequiresEveryDirectoryRecordInOrderExceptForTheLeafDeletes()
    {
        var entries = Journal;
        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            bool Accepts(params Entry[] replacement) =>
                Batch([.. entries[..i], .. replacement, .. entries[(i + 1)..]])
                    .IsTransientRootProbe(Root);

            Assert.False(Accepts(), e.ToString());
            Assert.False(Accepts(e with { Attributes = 0 }));
            Assert.False(Accepts(e with { Attributes = e.Attributes ^ FileAttributes.ReparsePoint }));
            Assert.False(Accepts(e with { Child = e.Child ^ ((UInt128)1 << 80) }));
            if (i == 0) continue;
            (entries[i - 1], entries[i]) = (entries[i], entries[i - 1]);
            Assert.Equal(i == 8, Batch(entries).IsTransientRootProbe(Root));
            (entries[i - 1], entries[i]) = (entries[i], entries[i - 1]);
        }
    }

    [Fact]
    public void IndependentWritesCannotUseAnyOfTheTemporaryIds()
    {
        var entries = Journal;
        Assert.True(Batch([.. entries[..4], new(Other, 5, 2, FileAttributes.Archive),
            new(Other, 5, 0x80000002, FileAttributes.Archive), .. entries[4..]])
            .IsTransientRootProbe(Root));
        foreach (var reused in new[] { Target.Value, Root.Value })
            Assert.False(Batch([.. entries.Select(e => e.Child == Link.Value
                ? e with { Child = reused } : e)]).IsTransientRootProbe(Root));
        Entry[] conflicts =
        [
            new(Other, Folder.Value, 0x8000), new(Other, Target.Value, 0x1000),
            new(Other, Link.Value, 2, FileAttributes.Archive), new(Target, 5, 0x100),
            new(Link, 5, 0x100), new(Folder, 5, 0x100), new(Root, 5, 0x80000200)
        ];
        foreach (var other in conflicts)
        {
            Assert.False(Batch([other, .. entries]).IsTransientRootProbe(Root), other.ToString());
            Assert.False(Batch([.. entries, other]).IsTransientRootProbe(Root), other.ToString());
        }
    }

    internal static PathChange[] Events(string folder = "Probe", string leaf = "link") =>
    [
        new(folder, ChangeKind.Added), new(folder + "/target", ChangeKind.Added),
        new(folder + "/" + leaf, ChangeKind.Added), new(folder + "/" + leaf, ChangeKind.Removed),
        new(folder + "/target", ChangeKind.Removed), new(folder, ChangeKind.Removed)
    ];

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void BothLeafDeleteOrdersPreserveTheWatchAndRules(bool targetFirst, bool priorRules)
    {
        var e = Events();
        if (targetFirst) (e[3], e[4]) = (e[4], e[3]);
        List<PathChange> paths =
            [new("Code/before", ChangeKind.Modified), e[0], new("Probe", ChangeKind.Modified), e[1], e[2],
             new("Probe/link", ChangeKind.Modified), new("Probe2/file", ChangeKind.Modified),
             .. e[3..], new("Code/after", ChangeKind.Modified)];
        var original = paths.ToArray();
        bool rules = priorRules;
        Assert.True(Observation.ScopeDeletions([Probe], paths, ref rules));
        Assert.Equal(priorRules, rules);
        Assert.Equal(original, paths);
    }

    [Fact]
    public void WatchRequiresTwoDistinctDirectChildrenAndEveryExactName()
    {
        bool rules = false;
        bool Accepts(List<PathChange> paths) => Observation.ScopeDeletions([Probe], paths, ref rules);
        var e = Events();
        Assert.True(Accepts([.. e]));
        Assert.False(rules);
        for (int i = 0; i < e.Length; i++)
            Assert.False(Accepts([.. e[..i], .. e[(i + 1)..]]), e[i].ToString());
        Assert.False(Accepts([e[0], e[1], e[3], e[2], e[4], e[5]]));
        Assert.False(Accepts([.. e[..4], e[5], e[4]]));
        Assert.False(Accepts([.. e[..3], new("probe/link", ChangeKind.Removed), .. e[4..]]));
        foreach (var folder in new[] { ".git", ".gitignore", "Parent/Probe" })
            Assert.False(Accepts([.. Events(folder)]), folder);
        foreach (var leaf in new[] { "TARGET", "other/link", ".gitattributes", "../link" })
            Assert.False(Accepts([.. Events(leaf: leaf)]), leaf);
        foreach (var name in new[] { "Probe/extra", "PROBE/target", "Code/.gitignore" })
            Assert.False(Accepts([.. e[..3], new(name, ChangeKind.Modified), .. e[3..]]), name);
        Assert.False(Accepts([.. e[..4], new("Probe/link", ChangeKind.Modified), .. e[4..]]));
        Assert.False(Accepts([.. e, new("Code/other", ChangeKind.Added)]));
        Assert.False(Accepts([.. e, new("Code/file", ChangeKind.RenamedFrom)]));
    }

    [Fact]
    public void AProbeCannotExplainAnotherTreeOrStructuralEdit()
    {
        bool rules = false;
        List<PathChange> paths = [.. Events()];
        Assert.False(Observation.ScopeDeletions([Probe, new("Other", 2)], paths, ref rules));
        foreach (var tree in new[] { Probe with { Parent = "Code" }, Probe with { Roots = 2 },
            Probe with { Created = 2 }, Probe with { Count = 4 }, Probe with { DirectCreated = 2 },
            Probe with { Rewritten = true }, Probe with { LeafLinkChanged = true },
            Probe with { KnownPath = "Other" } })
            Assert.False(Observation.ScopeDeletions([tree], paths, ref rules), tree.ToString());
        foreach (var edits in new FileEdits[] { new() { UnsafeDirectory = true },
            new() { StructuralParents = ["Code"] }, new() { LinkParents = ["Code"] } })
            Assert.False(Observation.ScopeDeletions([Probe], paths, ref rules, edits));
    }
}
