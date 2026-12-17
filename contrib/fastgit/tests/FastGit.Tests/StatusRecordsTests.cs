using System.Text;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class StatusRecordsTests
{
    private const string Oid = "0102030405060708090a0b0c0d0e0f1011121314";
    private const string Regular = $"N... 100644 100644 100644 {Oid} {Oid} ";
    private const string Conflict = $"u UU N... 100644 100644 100644 100644 {Oid} {Oid} {Oid} ";
    private const string Rename = $"2 R. {Regular}R100 ";
    private const string Modified = $"1 .M {Regular}";

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void ContentChecksSeparateWorkingFilesFromUnrelatedStagedChanges()
    {
        var status = StatusRecords.Parse(Bytes(
            $"1 M. {Regular}staged\0{Modified}dirty\0" +
            $"1 MM {Regular}both\0" + $"1 A. {Regular}added\0"));
        HashSet<string> changed = new(StringComparer.Ordinal);
        status.CollectModified(["dirty", "both", "added", "clean"], changed);
        Assert.True(changed.SetEquals(["dirty", "both"]));
        Assert.Throws<NotSupportedException>(() => status.CollectModified(["both"], []));
        foreach (var record in new[] { Conflict, Rename + "new\0", "? ", $"1 .D {Regular}" })
            Assert.Throws<NotSupportedException>(() =>
                StatusRecords.Parse(Bytes(record + "path\0")).CollectModified(["path"], []));
    }

    [Fact]
    public void CachedNamesCanExceedTheCommandLineBudget()
    {
        var records = StatusRecords.Parse([]);
        var names = Enumerable.Range(0, 4096).Select(i => $"dir/{i:D4}").ToArray();
        Assert.True(records.ReplaceUntracked(null, names));
        Assert.Equal(string.Join('\0', names), records.UntrackedKey);
        Assert.False(StatusRecords.Fits([.. names]));
        Assert.Equal("dir", Assert.Single(StatusRecords.Compact(names)!));
        var before = records.UntrackedKey;
        names[^1] = "dir/last";
        Assert.True(records.ReplaceUntracked(null, names));
        Assert.NotEqual(before, records.UntrackedKey);
        Assert.True(records.ReplaceUntracked(null, [.. names, "extra"]));
        Assert.Null(records.UntrackedKey);
        var longNames = names.Select(x => x + new string('a', 64)).ToArray();
        Assert.True(records.ReplaceUntracked(null, longNames));
        Assert.Null(records.UntrackedKey);
    }

    [Fact]
    public void PreservesNulRecordsAndHandlesQuotedRenameDirections()
    {
        byte[] raw = Bytes($"{Rename}new name\0old é\0?  spaced\0? é\nfile\0");
        var records = StatusRecords.Parse(raw);
        Assert.Same(raw, records.Render(StatusFormat.V2, true, true));
        Assert.Equal(Bytes($"{Rename}new name\t\"old \\303\\251\"\n?  spaced\n? \"\\303\\251\\nfile\"\n"),
            records.Render(StatusFormat.V2, false, true));
        Assert.Equal(Bytes($"{Rename}new name\told é\n?  spaced\n? \"é\\nfile\"\n"),
            records.Render(StatusFormat.V2, false, false));
        foreach (var format in new[] { StatusFormat.V1, StatusFormat.Short })
        {
            Assert.Equal(Bytes("R  new name\0old é\0??  spaced\0?? é\nfile\0"), records.Render(format, true, true));
            Assert.Equal(Bytes("R  \"old \\303\\251\" -> \"new name\"\n?? \" spaced\"\n?? \"\\303\\251\\nfile\"\n"),
                records.Render(format, false, true));
            Assert.Equal(Bytes("R  \"old é\" -> \"new name\"\n?? \" spaced\"\n?? \"é\\nfile\"\n"),
                records.Render(format, false, false));
        }
    }

    [Fact]
    public void ShortAndV1MergeConflictsByUtf8OrderButV2PrintsThemLast()
    {
        string zero = new('0', 40);
        string deleted = $"1 D. N... 100644 000000 000000 {Oid} {zero} b";
        string raw = $"{deleted}\0{Modified}\U00010000\0{Conflict}a b\0{Conflict}\ue000\0? b\0";
        var records = StatusRecords.Parse(Bytes(raw));
        Assert.Equal(Bytes(raw.Replace('\0', '\n')), records.Render(StatusFormat.V2, false, false));
        Assert.Equal(Bytes("UU \"a b\"\nD  b\nUU \ue000\n M \U00010000\n?? b\n"),
            records.Render(StatusFormat.Short, false, false));
        Assert.Equal(Bytes("UU a b\0D  b\0UU \ue000\0 M \U00010000\0?? b\0"),
            records.Render(StatusFormat.V1, true, true));
    }

    [Theory]
    [InlineData("S..U", "?")]
    [InlineData("S.MU", "m")]
    [InlineData("SC.U", "M")]
    [InlineData("SCMU", "M")]
    public void OnlyShortFormatExpandsSubmoduleState(string sub, string expected)
    {
        var records = StatusRecords.Parse(Bytes($"1 .M {sub} 160000 160000 160000 {Oid} {Oid} lib\0"));
        Assert.Equal(Bytes($" {expected} lib\0"), records.Render(StatusFormat.Short, true, false));
        Assert.Equal(Bytes($" {expected} lib\n"), records.Render(StatusFormat.Short, false, true));
        Assert.Equal(" M lib\0"u8.ToArray(), records.Render(StatusFormat.V1, true, false));
    }

    [Fact]
    public void OthersOnlyListsUntrackedFilesUsingLsFilesQuoting()
    {
        var records = StatusRecords.Parse(Bytes($"{Modified}dir/é\0? a a\0? é\0"));
        Assert.Equal(Bytes("a a\0\u00e9\0"), records.Others(true, true, true));
        Assert.Equal(Bytes("a a\n\"\\303\\251\"\n"),
            records.Others(false, true, true));
        Assert.Equal(Bytes("a a\n\u00e9\n"),
            records.Others(false, false, true));
        var nested = StatusRecords.Parse("? repo/\0"u8.ToArray());
        Assert.Throws<NotSupportedException>(() =>
            nested.Others(true, true, allowDirectories: false));
        Assert.Equal("repo/\0"u8.ToArray(),
            nested.Others(true, true, allowDirectories: true));
        Assert.Equal("?? repo/\n"u8.ToArray(), nested.Render(StatusFormat.Short, false, true));
    }

    [Fact]
    public void UpdatesOnlyMatchingUnstagedRecordsAndInvalidatesTheOriginalBytes()
    {
        var index = GitIndex.Parse(Create(2, [Entry("b"), Entry("d")]));
        byte[] raw = Bytes($"{Modified}d\0{Rename}z\0old\0{Conflict}a\0? f\0");
        var records = StatusRecords.Parse(raw);
        Assert.True(records.TrySetModified(index, index.Entries[1], true));
        Assert.Same(raw, records.Render(StatusFormat.V2, true, false));
        Assert.True(records.TrySetModified(index, index.Entries[0], true));
        Assert.Equal(Bytes($"{Modified}b\0{Modified}d\0{Rename}z\0old\0{Conflict}a\0? f\0"),
            records.Render(StatusFormat.V2, true, true));
        Assert.True(records.TrySetModified(index, index.Entries[1], false));
        Assert.True(records.TrySetModified(index, index.Entries[1], false));
        Assert.Equal(Bytes("UU a\n M b\nR  old -> z\n?? f\n"), records.Render(StatusFormat.V1, false, false));
        Assert.Equal("f\0"u8.ToArray(), records.Others(true, true, true));
    }

    [Fact]
    public void BuildsAnExecutableSha256RecordFromTheIndexAndRestoresCleanState()
    {
        var index = GitIndex.Parse(Create(2, [Entry("x", hashLength: 32, mode: 0x81ed)], 32), 32);
        var records = StatusRecords.Parse([]);
        Assert.True(records.TrySetModified(index, index.Entries[0], true));
        const string digest = Oid + "15161718191a1b1c1d1e1f20";
        Assert.Equal(Bytes($"1 .M N... 100755 100755 100755 {digest} {digest} x\0"),
            records.Render(StatusFormat.V2, true, false));
        Assert.True(records.TrySetModified(index, index.Entries[0], false));
        Assert.Empty(records.Render(StatusFormat.V2, true, false));
        Assert.Empty(records.Render(StatusFormat.V1, false, false));
    }

    [Fact]
    public void DefersBothSidesOfRenamesAndCopiesEvenWhenTheSourceLooksClean()
    {
        var index = GitIndex.Parse(Create(2, [Entry("x")]));
        foreach (string change in new[]
        {
            $"{Rename}x\0old\0",
            $"{Rename}X\0old\0",
            $"{Rename}dst\0x\0",
            $"2 .R {Regular}R90 dst\0X\0",
            $"2 C. {Regular}C75 dst\0x\0{Modified}x\0",
            $"1 MM {Regular}x\0",
            $"{Conflict}x\0",
            "? x\0",
            $"{Modified.Replace("100644", "100755")}x\0",
            $"{Modified.Replace(Oid, new string('a', 40))}x\0"
        })
        {
            byte[] bytes = Bytes(change);
            var records = StatusRecords.Parse(bytes);
            Assert.False(records.TrySetModified(index, index.Entries[0], true));
            Assert.False(records.TrySetModified(index, index.Entries[0], false));
            Assert.Same(bytes, records.Render(StatusFormat.V2, true, false));
        }
    }

    [Fact]
    public void DefersWhenChangingTheCandidateSourcesCouldTurnIntentToAddIntoACopy()
    {
        var index = GitIndex.Parse(Create(3, [Entry("copy", 3, extra: 0x2000), Entry("source", 3)]));
        string zero = new('0', 40);
        byte[] raw = Bytes($"1 .A N... 000000 000000 100644 {zero} {zero} copy\0");
        var records = StatusRecords.Parse(raw);
        Assert.True(records.TrySetModified(index, index.Entries[1], false));
        Assert.False(records.TrySetModified(index, index.Entries[1], true));
        Assert.Same(raw, records.Render(StatusFormat.V2, true, true));
    }

    [Fact]
    public void DefersNonRegularOrFlaggedEntries()
    {
        var index = GitIndex.Parse(Create(3, [
            Entry("a", 3, stage: 2), Entry("b", 3, mode: 0xa000), Entry("c", 3, mode: 0xe000),
            Entry("d", 3, assumeValid: true), Entry("e", 3, extra: 0x2000), Entry("f", 3, extra: 0x4000)
        ]));
        var records = StatusRecords.Parse([]);
        foreach (var entry in index.Entries)
            Assert.False(records.TrySetModified(index, entry, true));
        Assert.Empty(records.Render(StatusFormat.V1, true, false));
    }

    [Theory]
    [InlineData("? missing-nul")]
    [InlineData("? \0")]
    [InlineData("1 .M N... path\0")]
    [InlineData(Modified + "\0")]
    [InlineData(Modified + "same\0" + Modified + "same\0")]
    [InlineData("1 R. " + Regular + "a\0")]
    [InlineData("1 .M N..U 100644 100644 100644 " + Oid + " " + Oid + " a\0")]
    [InlineData("1 .M N... 100648 100644 100644 " + Oid + " " + Oid + " a\0")]
    [InlineData("1 .M N... 100644 100644 100644 " + Oid + " " + Oid + "0 a\0")]
    [InlineData("2 R. " + Regular + "R101 a\0b\0")]
    [InlineData(Rename + "new\0")]
    [InlineData(Rename + "new\0\0")]
    [InlineData("u XY N... 100644 100644 100644 100644 " + Oid + " " + Oid + " " + Oid + " a\0")]
    public void RejectsInvalidOrTruncatedData(string raw)
    {
        Assert.Throws<InvalidDataException>(() => StatusRecords.Parse(Bytes(raw)));
    }

    [Fact]
    public void DefersUnsupportedRecordTypesAndPathEncodings()
    {
        Assert.Throws<NotSupportedException>(() => StatusRecords.Parse("# branch.head main\0"u8.ToArray()));
        Assert.Throws<NotSupportedException>(() => StatusRecords.Parse("! ignored\0"u8.ToArray()));
        Assert.Throws<NotSupportedException>(() => StatusRecords.Parse([(byte)'?', (byte)' ', 0xff, 0]));
    }
}
