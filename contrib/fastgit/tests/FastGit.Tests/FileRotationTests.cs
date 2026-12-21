using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private const string Streams = Root + "/streams", Left = Streams + "/left", Right = Streams + "/right";

    private static (List<Row> Rows, List<PathChange> Paths) FileCycles(int deletion, int rounds)
    {
        List<Row> rows = [];
        List<PathChange> paths = [];
        for (uint i = 0; i < rounds; i++)
        {
            uint first = 3 + 2 * i;
            foreach (uint child in new[] { first, first + 1 })
            {
                rows.AddRange([new(2, child, 0x1000), new(2, child, 0x2000), new(2, child, 0x80002000)]);
                string target = Streams + "/old-" + child;
                paths.AddRange([new(child == first ? Left : Right, RenamedFrom),
                    new(target, RenamedTo), new(target, Modified)]);
            }
            paths.AddRange([new(Left, Added), new(Right, Added)]);
            uint[] reasons = [0x100, 0x102, 0x80000102];
            for (int step = 0; step < reasons.Length; step++)
            {
                rows.AddRange([new(2, first + 2, reasons[step]), new(2, first + 3, reasons[step])]);
                if (step != 0) paths.AddRange([new(Left, Modified), new(Right, Modified)]);
                if (i + 1 != rounds || step != deletion) continue;
                for (uint n = 20; n < 24; n++)
                {
                    rows.Add(new(2, n, Deleted));
                    paths.Add(new(Streams + "/expired-" + n, Removed));
                }
            }
        }
        return (rows, paths);
    }

    private static bool CheckCycles(List<Row> rows, List<PathChange> paths, int rounds = 1,
        uint missing = 0, bool suffix = true)
    {
        var batch = RotationBatch(rows);
        batch.Locate(new(Id(2), true), Streams);
        var live = new Dictionary<UInt128, string>();
        uint current = 3 + 2 * (uint)rounds;
        for (uint i = 3; i < current; i++) live.Add(Id(i), Streams + "/old-" + i);
        live.Add(Id(current), Left);
        live.Add(Id(current + 1), Right);
        HashSet<UInt128> gone = [Id(20), Id(21), Id(22), Id(23)];
        HashSet<UInt128> expected = [Id(2), .. live.Keys, .. gone];
        return batch.CheckReplacement(Streams, paths, default,
            file => file.ParentId == Id(2) && file.Parent == Streams && file.Extended &&
                file.Child != Id(missing) && live.Remove(file.Child, out string? name) ? name : null,
            id => id != Id(missing) && gone.Remove(id),
            (ids, _) => suffix && gone.Count == 0 && live.Count == 0 && ids.SetEquals(expected));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(2, 3)]
    public void FileRotationRequiresEveryNameAndClosedRecord(int deletion, int rounds)
    {
        var (rows, paths) = FileCycles(deletion, rounds);
        Assert.True(CheckCycles(rows, paths, rounds));
        for (int i = 0; i < rows.Count; i++)
        {
            var incomplete = rows.ToList();
            incomplete.RemoveAt(i);
            Assert.False(CheckCycles(incomplete, paths, rounds), rows[i].ToString());
        }
        for (int i = 0; i < paths.Count; i++)
        {
            if (paths[i].Kind == Modified) continue;
            var incomplete = paths.ToList();
            incomplete.RemoveAt(i);
            Assert.False(CheckCycles(rows, incomplete, rounds), paths[i].ToString());
        }
    }

    [Fact]
    public void FileRotationMatchesEarlyAndInterleavedExpirations()
    {
        var (rows, paths) = FileCycles(2, 1);
        var first = rows.Take(12).ToList();
        var retired = rows.Skip(12).ToList();
        Assert.True(CheckCycles([.. retired, .. first], [.. paths.TakeLast(4), .. paths.SkipLast(4)]));
        first.InsertRange(11, retired);
        Assert.True(CheckCycles(first, paths));
        var (writes, events) = FileCycles(0, 1);
        writes.Insert(9, writes[12]);
        writes.RemoveAt(13);
        Assert.True(CheckCycles(writes, events));
    }

    [Fact]
    public void FileRotationRejectsAliasingReusedIdsAndIncompletePhysicalChecks()
    {
        var (rows, paths) = FileCycles(1, 1);
        foreach (uint child in new uint[] { 3, 4, 5, 6, 20, 21, 22, 23 })
            Assert.False(CheckCycles(rows, paths, missing: child));
        Assert.False(CheckCycles(rows, paths, suffix: false));
        foreach (var bad in new Row[]
        {
            new(2, 3, 0x80010000), new(2, 21, Deleted), new(3, 90, 2),
            new(90, 2, 2), new(90, 6, 2), new(90, 21, 2), new(90, 91, 2, Source: 1)
        }) Assert.False(CheckCycles([bad, .. rows], paths));
        foreach (string bad in new[] { Left, Streams + "/LEFT", Streams + "/OLD-3",
            Streams + "/expired-20", Streams + "/.gitignore", Streams + "/nested/file" })
            Assert.False(CheckCycles(rows, paths.ConvertAll(p => p.Path == Streams + "/expired-21"
                ? p with { Path = bad } : p)));
        Assert.False(CheckCycles(rows, [.. paths, new(Streams + "/extra", Modified)]));
        Assert.False(CheckCycles(rows, paths.ConvertAll(p => p == new PathChange(Left, Added)
            ? new(Streams + "/Left", Added) : p)));
        Assert.False(CheckCycles(rows.ConvertAll(r => r.Child == 5 ? r with { Attributes = Dir } : r), paths));
        Assert.False(CheckCycles(rows.ConvertAll(r => r.Child == 21 ? r with { Child = 3 } : r), paths));
        var (repeated, events) = FileCycles(2, 3);
        Assert.False(CheckCycles(repeated.ConvertAll(r => r.Child == 5 && r.Reason is 0x1000 or 0x2000 or 0x80002000
            ? r with { Child = 90 } : r), events, 3));
    }
}
