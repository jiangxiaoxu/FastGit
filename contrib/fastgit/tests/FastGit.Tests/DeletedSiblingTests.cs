using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private const string Live = Root + "/editor", Final = Live + "/state", Draft = Live + "/draft";
    private static readonly Row[] Publication =
    [
        new(2, 5, 0x100), new(2, 5, 0x102), new(2, 5, 0x80000102),
        new(2, 4, Deleted), new(2, 5, 0x1000), new(2, 5, 0x2000), new(2, 5, 0x80002000)
    ];

    private static readonly PathChange[] ExplicitMove =
    [
        new(Draft, Added), new(Final, Removed), new(Draft, RenamedFrom), new(Final, RenamedTo)
    ];

    private static bool Published(IEnumerable<Row> rows, List<PathChange> own,
        string? live = Final, bool gone = true, bool suffix = true)
    {
        var batch = RotationBatch(rows);
        batch.Locate(new(Id(1), true) { DeletedSubtree = true }, Root);
        batch.Locate(new(Id(2), true), Live);
        return batch.CheckReplacement(Live, own, default,
            file => file == new FileWrite(Live, Id(5), Id(2), true) ? live : null,
            id => gone && (id == Id(3) || id == Id(4)),
            (ids, _) => suffix && ids.IsSupersetOf([Id(2), Id(4), Id(5)]));
    }

    [Fact]
    public void DeletedSiblingRequiresTheExactStagedNameAndDeletedDestination()
    {
        List<PathChange> events = [.. ExplicitMove];
        Assert.True(Published(Publication, events));
        Assert.False(Published(Publication, events, live: null));
        Assert.False(Published(Publication, events, live: Live + "/State"));
        Assert.False(Published(Publication, events, gone: false));
        Assert.False(Published(Publication, events, suffix: false));
        for (int i = 0; i < Publication.Length; i++)
        {
            var incomplete = Publication.ToList();
            incomplete.RemoveAt(i);
            Assert.False(Published(incomplete, events), Publication[i].ToString());
        }
        for (int i = 0; i < events.Count; i++)
        {
            var changes = events.ToList();
            changes.RemoveAt(i);
            Assert.False(Published(Publication, changes), events[i].ToString());
            changes.Insert(i, events[i] with { Path = Live + "/different" });
            Assert.False(Published(Publication, changes), events[i].ToString());
        }
        foreach (var extra in new Row[]
        {
            new(2, 5, 0x80010000), new(20, 4, Deleted), new(20, 2, 0x1000, Dir),
            new(20, 5, 2), new(5, 20, 2), new(20, 21, 1, Source: 1)
        }) Assert.False(Published([extra, .. Publication], events));
        foreach (string bad in new[] { Draft, Live + "/.gitignore", Live + "/sub/target" })
            Assert.False(Published(Publication,
                events.ConvertAll(p => p.Path == Final ? p with { Path = bad } : p), live: bad));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletedSiblingKeepsUnrelatedProofsAndRevokesBothBranchesInLateFills(bool repeated)
    {
        List<Row> rows = [];
        List<PathChange> events = [];
        for (uint i = 0; i < 8; i++)
        {
            rows.Add(new(10, 11 + i, Deleted));
            events.Add(new(Current + "/" + i, Removed));
        }
        rows.Add(new(1, 10, Deleted, Dir));
        events.AddRange([new(Current, Modified), new(Current, Removed), new(Root, Modified),
            new(Root + "/logs/sub/old", Removed), new(Root + "/logs/sub/new", Added),
            new("Code/edited", Modified), new(Live, Modified)]);
        if (repeated)
        {
            rows.AddRange(Publication.Select(row => row with { Child = row.Child - 1 }));
            events.AddRange([new(Draft, Added), new(Draft, Modified), new(Draft, Removed),
                new(Final, Modified), new(Draft, Added), new(Draft, Removed)]);
        }
        else events.AddRange([.. ExplicitMove, new(Final, Modified)]);
        rows.AddRange(Publication);
        var edits = new FileEdits { StructuralParents = [Live, Root + "/logs/sub"] };
        var tree = new DeletedTree(Root, 9);
        bool rules = false;
        bool Verify(Dictionary<string, List<PathChange>> groups) => groups.Count == 1 &&
            groups.TryGetValue(Live, out var own) && Published(rows, own);
        bool Match(List<PathChange> paths, DeletedTree deleted, FileEdits data) =>
            Observation.ScopeDeletions([deleted], paths, ref rules, data, (Verify, new()));
        for (int i = 0; i < 8; i++)
        {
            var incomplete = events.ToList();
            incomplete.RemoveAt(i);
            Assert.False(Match(incomplete, tree, edits));
        }
        Assert.False(Match([.. events], tree, default));
        Assert.False(Match([.. events], tree, edits with { UnsafeDirectory = true }));
        Assert.False(Match([.. events], tree with { KnownPath = Live }, edits));
        foreach (var bad in new PathChange[]
        {
            new(Live, Removed), new(Live, Added), new(Root, Added), new("Assets", Removed),
            new(Root + "/Editor", Modified), new(Live + "/.gitignore", Modified),
            new(Current + "/incomplete", Modified), new(Root + "/unknown", Modified)
        }) Assert.False(Match([bad, .. events], tree, edits), bad.ToString());

        Assert.True(Match(events, tree, edits));
        Assert.False(rules);
        Assert.Contains(new PathChange(Current, Removed), events);
        Assert.Contains(new PathChange(Live, Removed), events);
        Assert.Contains(new PathChange(Root, Modified), events);
        Assert.Contains(new PathChange(Root + "/logs/sub", Modified), events);
        Assert.Contains(new PathChange("Code/edited", Modified), events);

        string[] files = [Current + "/0", Live + "/other", Final, Root + "/keep", "Code/edited", "Code/keep"];
        var index = GitIndex.Parse(IndexFixture.Create(2, files.Select(p => IndexFixture.Entry(p)).ToArray()));
        var cache = new TrackedCache(index);
        byte[] clean = new byte[files.Length * 20];
        for (int i = 0; i < files.Length; i++)
        {
            WriteInt32LittleEndian(clean.AsSpan(i * 20), i);
            WriteUInt128LittleEndian(clean.AsSpan(i * 20 + 4), Id((uint)i + 1));
        }
        Assert.True(cache.Apply(clean, []));
        var fills = new CacheFills();
        var ticket = fills.Begin(10, CacheKind.Tracked, "stat", false);
        cache.Invalidate(events);
        fills.Observe(events);
        Assert.Equal(new byte[] { 0x28 }, cache.Bitmap());
        Assert.NotNull(fills.Take(10, ticket, out var ids, out var delta));
        Assert.True(cache.Apply(clean, ids, delta));
        Assert.Equal(new byte[] { 0x28 }, cache.Bitmap());
    }

    [Fact]
    public void DeletedSiblingSeparatesInterleavedParentsWithoutBorrowingChildEvents()
    {
        const string logs = Root + "/logs", nested = logs + "/stream";
        PathChange from = new(logs + "/active", RenamedFrom), to = new(logs + "/retired", RenamedTo);
        List<PathChange> events =
        [
            from, to, new(logs, Modified), new(nested, Modified),
            new(Current + "/leaf", Removed), new(Current, Removed),
            ExplicitMove[0], new(nested + "/before", Removed), ExplicitMove[1],
            new(nested + "/after", Added), ExplicitMove[2], ExplicitMove[3], new(Live, Modified)
        ];
        bool rules = false;
        int calls = 0;
        bool Verify(Dictionary<string, List<PathChange>> groups)
        {
            calls++;
            return groups.Count == 2 && groups[logs].SequenceEqual([from, to]) &&
                groups[Live].SequenceEqual(ExplicitMove);
        }
        bool Match(List<PathChange> paths, string child = nested) =>
            Observation.ScopeDeletions([new(Root, 2)], paths, ref rules,
                new() { StructuralParents = [logs, Live, child] }, (Verify, new()));

        string alias = Root + "/LOGS/stream";
        Assert.False(Match(events.ConvertAll(p => p with { Path = p.Path.Replace(nested, alias) }), alias));
        Assert.False(Match([.. events], child: logs + "/elsewhere"));
        Assert.False(Match([.. events, new(nested, Removed)]));
        Assert.False(Match([.. events, new(nested + "/from", RenamedFrom),
            new(nested + "/to", RenamedTo)]));
        Assert.Equal(0, calls);
        Assert.True(Match(events));
        Assert.Equal(1, calls);
        Assert.False(rules);
        foreach (string parent in new[] { Live, logs, Current })
            Assert.Contains(new PathChange(parent, Removed), events);
        Assert.Contains(new PathChange(nested + "/before", Removed), events);
        Assert.Contains(new PathChange(nested + "/after", Added), events);
    }

    [Fact]
    public void DeletedSiblingRequiresOneSuffixForReplacementAndSeparateLinkIds()
    {
        const string links = Root + "/scratch";
        var batch = RotationBatch([new(10, 11, Deleted), new(1, 10, Deleted, Dir),
            .. Publication, new(20, 21, 0x100), new(20, 21, 0x102), new(20, 21, 0x80000102),
            new(20, 21, 0x80010000), new(20, 21, 0x80010000)]);
        batch.Locate(new(Id(1), true) { DeletedSubtree = true }, Root);
        batch.Locate(new(Id(2), true), Live);
        batch.Locate(new(Id(20), true), links);
        HashSet<UInt128> members = [Id(2), Id(4), Id(5)];
        bool Confirm(string parent = links, bool live = true, bool suffix = true) =>
            batch.ConfirmReplacementLinks(members, [parent],
                (file, dir) => live && !dir && file == new FileWrite(links, Id(21), Id(20), true)
                    ? links + "/cache" : null,
                new(_ => false, _ => true, _ => false,
                    (ids, _) => suffix && ids.SetEquals([Id(2), Id(4), Id(5), Id(20), Id(21)])), default);
        Assert.True(Confirm());
        Assert.False(Confirm(parent: Live));
        Assert.False(Confirm(live: false));
        Assert.False(Confirm(suffix: false));
        members.Add(Id(21));
        Assert.False(Confirm());
    }
}
