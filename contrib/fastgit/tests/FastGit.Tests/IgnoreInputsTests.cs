using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
using MergeResult = FastGit.IgnoreInputs.MergeResult;

namespace FastGit;

public sealed partial class IgnoreInputsTests
{
    private static readonly FileIdentity First = new(7, ((UInt128)1 << 80) | 9);
    private static readonly FileIdentity Second = new(7, 9);
    private const string Name = "docs/示例/.gitignore";

    private static byte[] Record(FileIdentity id, string path, long changeTime = 123,
        string contents = "")
    {
        var bytes = new byte[65 + Encoding.UTF8.GetByteCount(path)];
        WriteUInt64LittleEndian(bytes, id.Volume);
        WriteUInt128LittleEndian(bytes.AsSpan(8), id.Id);
        WriteInt64LittleEndian(bytes.AsSpan(24), changeTime);
        SHA256.HashData(Encoding.UTF8.GetBytes(contents), bytes.AsSpan(32, 32));
        Encoding.UTF8.GetBytes(path, bytes.AsSpan(64));
        return bytes;
    }

    [Fact]
    public void RetainsLongRuleNamesBeyondTheOldMapping()
    {
        using var records = new MemoryStream();
        string component = new('文', 190);
        for (int i = 0; i < 256; i++)
            records.Write(Record(First with { Id = First.Id + (uint)i },
                $"{i}/{component}/.gitignore"));
        var bytes = records.ToArray();
        Assert.True(bytes.Length > 128 * 1024);
        var inputs = new IgnoreInputs();
        Assert.True(inputs.Read(bytes, Path.GetTempPath()));
        Assert.True(inputs.Intersects([First.Id + 255]));
        Assert.False(inputs.Intersects([Second.Id]));
        Assert.False(new IgnoreInputs().Read(bytes.AsSpan()[..^1], Path.GetTempPath()));
        Assert.False(new IgnoreInputs().Read(new byte[IgnoreInputs.Capacity + 1], Path.GetTempPath()));
    }

    [Fact]
    public void AcceptsThousandsOfRulesInOneFrameAndRetiresOnlyChangedParents()
    {
        const int count = 8192;
        string root = Path.GetTempPath();
        using var records = new MemoryStream();
        List<PathChange> changes = [];
        for (int i = 0; i < count; i++)
        {
            records.Write(Record(First with { Id = First.Id + (uint)i }, $"{i}/deep/.gitignore"));
            if ((i & 1) == 0) changes.Add(new($"{i}", ChangeKind.Removed));
        }
        var inputs = new IgnoreInputs();
        Assert.True(inputs.Read(records.ToArray(), root));
        Assert.False(inputs.Changed(root, 7, changes));
        Assert.False(inputs.Intersects([First.Id, First.Id + 8190]));
        Assert.True(inputs.Intersects([First.Id + 1]));
        Assert.True(inputs.Intersects([First.Id + 8191]));
    }

    [Fact]
    public void BoundsMergedFramesByLiveBytesAndReusesReleasedSpace()
    {
        string root = Path.GetTempPath();
        string tree = string.Join("/", Enumerable.Repeat(new string('文', 200), 14));
        IgnoreInputs Frame(int group, HashSet<UInt128>? ids = null)
        {
            using var stream = new MemoryStream();
            for (int i = 0; ; i++)
            {
                // The short first rule still fits after four nearly full frames.
                string path = i == 0 ? $"{group}/.gitignore" : $"{group}/{tree}/{i:D4}/.gitignore";
                var id = First with { Id = First.Id + (uint)(group * 1024 + i) };
                var bytes = Record(id, path);
                if (stream.Length + bytes.Length > IgnoreInputs.Capacity) break;
                stream.Write(bytes);
                ids?.Add(id.Id);
            }
            var frame = new IgnoreInputs();
            Assert.True(frame.Read(stream.ToArray(), root));
            return frame;
        }

        var inputs = new IgnoreInputs();
        HashSet<UInt128> retained = [];
        var frames = Enumerable.Range(0, 4).Select(i => ($"{i}", Frame(i, retained))).ToArray();
        foreach (var (key, frame) in frames)
            Assert.Equal(MergeResult.Merged, inputs.Merge(key, frame));

        HashSet<UInt128> added = [];
        var fifth = Frame(4, added);
        Assert.Equal(MergeResult.Full, inputs.Merge("4", fifth));
        Assert.All(retained, id => Assert.True(inputs.Intersects([id])));
        Assert.False(inputs.Intersects(added));
        Assert.False(inputs.RemoveViews(key => key == "4"));
        foreach (var (key, frame) in frames)
            Assert.Equal(MergeResult.Merged, inputs.Merge(key, frame));

        Assert.True(inputs.RemoveViews(key => key == "1"));
        Assert.Equal(MergeResult.Merged, inputs.Merge("4", fifth));
        Assert.All(added, id => Assert.True(inputs.Intersects([id])));
        Assert.False(inputs.Changed(root, 7, [new("4", ChangeKind.Removed)]));
        Assert.False(inputs.Intersects(added));
        Assert.Equal(MergeResult.Merged, inputs.Merge("4", fifth));

        // A version mismatch beyond the byte limit must still invalidate the view.
        var sixth = Frame(5);
        Assert.True(sixth.Read(Record(First, "0/.gitignore", contents: "changed"), root));
        Assert.Equal(MergeResult.Conflict, inputs.Merge("5", sixth));
        Assert.True(inputs.Changed(root, 7, []));
    }

    [Fact]
    public void ReusingAViewSlotDoesNotKeepItsFormerRulesAlive()
    {
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        var shared = new IgnoreInputs();
        var replacement = new IgnoreInputs();
        Assert.True(shared.Read([.. Record(First, Name), .. Record(Second, ".gitignore")], root));
        Assert.True(replacement.Read(Record(Second, "books/.gitignore"), root));
        for (int i = 0; i < 64; i++)
            Assert.Equal(MergeResult.Merged, inputs.Merge($"{i}", shared));
        Assert.Equal(MergeResult.Merged, inputs.Merge("63", shared));
        Assert.Equal(MergeResult.Merged, inputs.Merge("empty", new IgnoreInputs()));
        Assert.Equal(MergeResult.Full, inputs.Merge("new", replacement));

        Assert.True(inputs.RemoveViews(key => key == "0"));
        Assert.Equal(MergeResult.Merged, inputs.Merge("new", replacement));
        Assert.True(inputs.RemoveViews(key => key != "new" && key != "63"));
        Assert.True(inputs.Intersects([First.Id]));
        Assert.True(inputs.RemoveViews(key => key == "63"));
        Assert.False(inputs.Intersects([First.Id]));

        // A different name of the second file still belongs to the new view.
        inputs.Observe(Second.Id);
        Assert.True(inputs.Changed(root, 7, [new(".gitignore", ChangeKind.Removed)]));
        Assert.True(inputs.RemoveViews(key => key == "new"));
        Assert.False(inputs.Intersects([Second.Id]));
    }

    [Fact]
    public void AColdRefillOfTheSameKeyLeavesOnlyItsOldRulesForReclamation()
    {
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        var old = new IgnoreInputs();
        var shared = new IgnoreInputs();
        var fresh = new IgnoreInputs();
        var third = First with { Id = First.Id + 1 };
        Assert.True(old.Read([.. Record(First, Name), .. Record(Second, ".gitignore")], root));
        Assert.True(shared.Read(Record(Second, ".gitignore"), root));
        Assert.True(fresh.Read(Record(third, "books/.gitignore"), root));
        Assert.Equal(MergeResult.Merged, inputs.Merge("all", old));
        for (int i = 0; i < 62; i++)
            Assert.Equal(MergeResult.Merged, inputs.Merge($"{i}", shared));

        Assert.True(inputs.Detach("all"));
        Assert.Equal(MergeResult.Merged, inputs.Merge("all", fresh));
        Assert.True(inputs.Intersects([First.Id]));
        Assert.Equal(MergeResult.Full, inputs.Merge("next", shared));
        Assert.True(inputs.RemoveViews(_ => false));
        Assert.False(inputs.Intersects([First.Id]));
        Assert.True(inputs.Intersects([Second.Id]));
        Assert.True(inputs.Intersects([third.Id]));
        Assert.Equal(MergeResult.Merged, inputs.Merge("next", shared));
    }

    [Fact]
    public void RejectsAnIncompleteRecordEvenAfterAValidOne()
    {
        var bytes = Record(First, Name);
        var next = Record(Second, ".gitignore");
        foreach (int length in new[] { 1, 31, 32, 63, 64, next.Length - 1 })
        {
            byte[] truncated = [.. bytes, .. next[..length]];
            Assert.False(new IgnoreInputs().Read(truncated, Path.GetTempPath()));
        }
        Assert.False(new IgnoreInputs().Read(Record(default, Name), Path.GetTempPath()));
        Assert.False(new IgnoreInputs().Read(Record(First, ""), Path.GetTempPath()));
    }

    [Fact]
    public void CombinesReadersAndMatchesTheFullIdBeforeFilteringParents()
    {
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        var reader = new IgnoreInputs();
        Assert.True(inputs.Read(Record(First, Name), root));
        inputs.Observe(Second.Id);
        Assert.False(inputs.Changed(root, 7, []));
        Assert.True(reader.Read(Record(Second, ".gitignore"), root));
        Assert.Equal(MergeResult.Merged, inputs.Merge("reader", reader));
        inputs.Observe(Second.Id);
        Assert.True(inputs.Changed(root, 7, []));
        inputs.Observe(First.Id);
        Assert.True(inputs.Changed(root, 7, [new(".gitignore", ChangeKind.Modified)]));
        inputs.Clear();
        inputs.Observe(First.Id);
        Assert.False(inputs.Changed(root, 7, []));
    }

    [Fact]
    public void PreservesOrdinaryIncrementalRuleEdits()
    {
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        byte[] bytes = [.. Record(First, Name), .. Record(Second, ".gitignore")];
        Assert.True(inputs.Read(bytes, root));
        inputs.Observe(First.Id);
        Assert.False(inputs.Changed(root, 7, [new(Name, ChangeKind.Modified)]));
        Assert.True(inputs.Read(Record(Second, Name), root));
        inputs.Observe(Second.Id);
        Assert.True(inputs.Changed(root, 7, []));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ALocalLinkWriteRequiresOneKnownRule(bool replaced, bool mixed)
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("fastgit-rule-link-");
        try
        {
            string path = Path.Combine(dir.FullName, ".gitignore");
            File.WriteAllText(path, "foo");
            var id = FileIdentity.VersionAt(path)!.Value.Id;
            var inputs = new IgnoreInputs();
            long remaining = IgnoreInputs.ReadLimit;
            Assert.True(inputs.Remember(dir.FullName, path, ref remaining));
            if (replaced)
            {
                File.Move(path, path + ".old");
                File.WriteAllText(path, "bar");
            }
            Assert.True(CreateHardLinkW(Path.Combine(dir.FullName, "alias"), path, 0));
            inputs.Observe(id.Id);
            var edit = new PathChange(".gitignore", ChangeKind.Modified);
            var second = mixed ? new PathChange("other", ChangeKind.Modified) : edit;
            bool confirmed = !replaced && !mixed;
            Assert.Equal(confirmed, inputs.Changed(dir.FullName, id.Volume, [edit, second]));
            Assert.Equal(confirmed, inputs.Matches(dir.FullName, id.Volume, new("",
                id.Id, FileIdentity.At(dir.FullName)!.Value.Id, true)));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    public void RejectsAConflictingScopedReadUntilTheViewIsDiscarded(int views)
    {
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        var original = new IgnoreInputs();
        var conflict = new IgnoreInputs();
        Assert.True(original.Read(Record(First, Name), root));
        for (int i = 0; i < views; i++)
            Assert.Equal(MergeResult.Merged, inputs.Merge($"{i}", original));
        Assert.True(conflict.Read(Record(Second, Name), root));
        Assert.Equal(MergeResult.Conflict, inputs.Merge("scoped", conflict));
        Assert.True(inputs.Read(Record(First, Name), root));
        Assert.True(inputs.Changed(root, 7, []));
        inputs.Clear();
        Assert.Equal(MergeResult.Merged, inputs.Merge("scoped", conflict));
        Assert.False(inputs.Changed(root, 7, []));
    }

    [Fact]
    public void ReplacesAnInputOnAnAtomicLocalSaveWithoutAnOldIdWrite()
    {
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        Assert.True(inputs.Read(Record(First, Name), root));
        Assert.False(inputs.Changed(root, 7, [new(Name, ChangeKind.Added)]));
        Assert.True(inputs.Read(Record(Second, Name), root));
        Assert.False(inputs.Changed(root, 7, []));
        Assert.True(new Changes(false, true, []).Any);
    }

    [Fact]
    public void RepeatedAtomicSavesDoNotRetainHistoricalFileIds()
    {
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        for (uint i = 0; i < 4097; i++)
        {
            var id = First with { Id = First.Id + i };
            Assert.True(inputs.Read(Record(id, Name), root));
            Assert.False(inputs.Changed(root, 7, [new(Name, ChangeKind.Added)]));
            Assert.False(inputs.Intersects([id.Id]));
        }
    }

    [Theory]
    [InlineData((int)ChangeKind.Added)]
    [InlineData((int)ChangeKind.Removed)]
    [InlineData((int)ChangeKind.RenamedFrom)]
    [InlineData((int)ChangeKind.RenamedTo)]
    public void StructuralChangesCoverCaseAliasesButNotSiblingPrefixes(int action)
    {
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        byte[] bytes = [.. Record(First, Name), .. Record(Second, "docs-old/.gitignore")];
        Assert.True(inputs.Read(bytes, root));
        Assert.False(inputs.Changed(root, 7, [new("DOCS", (ChangeKind)action)]));
        Assert.False(inputs.Intersects([First.Id]));
        Assert.True(inputs.Intersects([Second.Id]));
        Assert.True(inputs.Read(Record(Second, Name), root));
    }

    [Fact]
    public void LateReplacementForgetsLocalRulesAndDirtiesCurrentAndPendingWalks()
    {
        string root = Path.GetTempPath();
        const string rule = "docs/.gitignore";
        var rules = new IgnoreInputs();
        Assert.True(rules.Read([.. Record(First, rule), .. Record(Second, "docs-old/.gitignore")], root));
        var cache = new DirectoryCache();
        Assert.True(cache.Put("live", [1], []));
        var fills = new CacheFills();
        var ticket = fills.Begin(1, CacheKind.Directory, "late", false);

        // The previous watch batch consumed the names. The old name
        // might have supplied a rule, even when the new one is ordinary.
        var batch = new ImportedDirectories();
        var parent = new JournalFence.ParentId(2, true);
        batch.Record(parent, First.Id, 0x80000200, FileAttributes.Archive);
        foreach (uint reason in new uint[] { 0x1000, 0x2000, 0x80002000 })
            batch.Record(parent, 4, reason, FileAttributes.Archive);
        batch.Locate(parent, "DOCS");
        var plan = Assert.NotNull(batch.CheckWrites(["DOCS"], (_, _) => "DOCS/file",
            checks: new(id => id == First.Id, _ => false, _ => false, (_, _) => true)));
        rules.Observe(First.Id);
        fills.Observe(First.Id);
        fills.Observe((UInt128)4);
        List<PathChange> paths = [];
        plan.Apply(paths, _ => Assert.Fail("Both IDs were already revoked."));
        Assert.False(rules.Changed(root, First.Volume, paths));
        Assert.False(rules.Intersects([First.Id]));
        Assert.True(rules.Intersects([Second.Id]));

        Assert.Equal(1, cache.Invalidate(paths));
        fills.Observe(paths);
        Assert.NotNull(fills.Take(1, ticket, out var ids, out var delta));
        var stale = new IgnoreInputs();
        Assert.True(stale.Read(Record(First, rule), root));
        Assert.True(stale.Intersects(ids));
        Assert.True(cache.Put("late", [2], delta));
        foreach (string key in new[] { "live", "late" })
        {
            Assert.Null(cache.GetClean(key));
            Assert.NotNull(cache.Get(key, out var dirty));
            Assert.Equal("DOCS\0"u8.ToArray(), dirty);
        }
    }

    [Fact]
    public void IndependentReplacementForgetsRulesOnlyAfterBothBranchesMatch()
    {
        const string parent = "docs";
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        Assert.True(inputs.Read([.. Record(First, Name), .. Record(Second, "docs-old/.gitignore")], root));
        PathChange from = new("docs/draft", ChangeKind.RenamedFrom);
        PathChange to = new("docs/final", ChangeKind.RenamedTo);
        List<PathChange> batch = [from, to, new("cache/gone", ChangeKind.Removed)];
        var edits = new JournalFence.FileEdits { StructuralParents = [parent] };
        bool rules = inputs.Changed(root, First.Volume, batch);
        bool Verified(Dictionary<string, List<PathChange>> groups) =>
            groups.Count == 1 && groups[parent] is [var a, var b] && a == from && b == to;

        // The rename is valid but the directory deletion is incomplete.
        Assert.False(Observation.ScopeDeletions([new("cache", 2)], batch, ref rules, edits,
            (Verified, inputs)));
        Assert.True(inputs.Intersects([First.Id]));
        batch.Insert(2, new("cache/gone/item", ChangeKind.Removed));
        Assert.False(Observation.ScopeDeletions([new("cache", 2)], batch, ref rules, edits,
            (_ => false, inputs)));
        Assert.True(inputs.Intersects([First.Id]));
        List<PathChange> withConflict = [.. batch];
        Assert.True(Observation.ScopeDeletions([new("cache", 2)], batch, ref rules, edits,
            (Verified, inputs)));
        Assert.False(rules);
        Assert.Contains(new PathChange(parent, ChangeKind.Removed), batch);
        Assert.False(inputs.Intersects([First.Id]));
        Assert.True(inputs.Intersects([Second.Id]));

        // An unrelated rule write still requires a full reset.
        inputs.Observe(Second.Id);
        rules = inputs.Changed(root, First.Volume, withConflict);
        Assert.True(Observation.ScopeDeletions([new("cache", 2)], withConflict,
            ref rules, edits, (Verified, inputs)));
        Assert.True(rules);
    }

    [Fact]
    public void DirectoryRenameRetiresBothEndpointsWithoutFileEvents()
    {
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        const string next = "books/示例/.gitignore";
        var other = First with { Id = First.Id + 17 };
        Assert.True(inputs.Read([.. Record(First, Name), .. Record(Second, next),
            .. Record(other, "tools/.gitignore")], root));
        Assert.False(inputs.Changed(root, 7, [new("docs", ChangeKind.Modified)]));
        Assert.True(inputs.Intersects([First.Id]));
        Assert.False(inputs.Changed(root, 7, [
            new("docs", ChangeKind.RenamedFrom), new("books", ChangeKind.RenamedTo)]));
        Assert.False(inputs.Intersects([First.Id, Second.Id]));

        // A late fill still contributes its unaffected rules.
        var refreshed = new IgnoreInputs();
        Assert.True(refreshed.Read([.. Record(First, next), .. Record(Second, Name)], root));
        Assert.Equal(MergeResult.Merged, refreshed.Merge("late", inputs));
        Assert.True(refreshed.Intersects([other.Id]));
        Assert.False(refreshed.Changed(root, 7, [new("BOOKS/示例/.GITIGNORE", ChangeKind.Modified)]));
        Assert.False(refreshed.Intersects([First.Id]));
        Assert.True(refreshed.Intersects([Second.Id]));
    }

    [Fact]
    public void ALocalChangeCannotConsumeEvidenceForAnotherNameOfTheSameFile()
    {
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        Assert.True(inputs.Read([.. Record(First, Name), .. Record(First, ".gitignore")], root));
        inputs.Observe(First.Id);
        Assert.True(inputs.Changed(root, 7, [new("docs", ChangeKind.Removed)]));
        Assert.True(inputs.Intersects([First.Id]));
        inputs.Observe(First.Id);
        Assert.True(inputs.Changed(root, 7, []));
        Assert.False(inputs.Changed(root, 7, [new(".gitignore", ChangeKind.Removed)]));
        Assert.False(inputs.Intersects([First.Id]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Code/Sub")]
    public void RequiresTheRecordedRuleAndItsCurrentParent(string relative)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("fastgit-rule-");
        try
        {
            string parent = Directory.CreateDirectory(Path.Combine(root.FullName, relative)).FullName;
            string path = Path.Combine(parent, ".gitignore");
            File.WriteAllText(path, "foo");
            var version = FileIdentity.VersionAt(path)!.Value;
            var write = new JournalFence.FileWrite(relative, version.Id.Id,
                FileIdentity.At(parent)!.Value.Id, true);
            var inputs = new IgnoreInputs();
            bool Matches(JournalFence.FileWrite candidate) =>
                inputs.Matches(root.FullName, version.Id.Volume, candidate);
            Assert.False(Matches(write));
            long remaining = IgnoreInputs.ReadLimit;
            Assert.True(inputs.Remember(root.FullName, path, ref remaining));
            Assert.True(Matches(write));
            Assert.False(inputs.Matches(root.FullName, version.Id.Volume ^ 1, write));
            Assert.False(Matches(write with { ParentId = write.ParentId ^ 1 }));
            Assert.False(Matches(write with { Child = write.Child ^ 1 }));
            File.Move(path, path + ".bak");
            File.WriteAllText(path, "bar");
            Assert.False(Matches(write));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RechecksRulesBeyondTheJournalEvenAfterTheAliasIsGone(bool otherVolume)
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("fastgit-exclude-");
        try
        {
            string path = Path.Combine(dir.FullName, ".gitignore");
            string alias = Path.Combine(dir.FullName, "alias");
            File.WriteAllText(path, "foo");
            var stamp = File.GetLastWriteTimeUtc(path);
            var version = FileIdentity.VersionAt(path)!.Value;
            ulong? volume = otherVolume ? version.Id.Volume ^ 1 : null;
            var inputs = new IgnoreInputs();
            long remaining = IgnoreInputs.ReadLimit;
            Assert.True(inputs.Remember(dir.FullName, path, ref remaining));
            Assert.False(inputs.Changed(dir.FullName, volume, []));
            Assert.True(CreateHardLinkW(alias, path, 0));
            Assert.True(inputs.Changed(dir.FullName, volume, []));
            File.WriteAllText(alias, "bar");
            File.SetLastWriteTimeUtc(alias, stamp);
            File.Delete(alias);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            Assert.Equal(version.Id, FileIdentity.At(path));
            Assert.True(inputs.Changed(dir.FullName, volume, []));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("foo", "bar")]
    [InlineData("foo\r\n", "foo\n")]
    public void ComparesRuleBytesWhenTheIdAndChangeTimeAreIdentical(string before, string after)
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("fastgit-exclude-");
        try
        {
            string path = Path.Combine(dir.FullName, ".gitignore");
            File.WriteAllText(path, after);
            var version = FileIdentity.VersionAt(path)!.Value;
            var inputs = new IgnoreInputs();
            Assert.True(inputs.Read(Record(version.Id, path, version.ChangeTime, before), dir.FullName));
            Assert.Equal(before != after, inputs.Changed(dir.FullName, null, []));
            long remaining = Encoding.UTF8.GetByteCount(after);
            Assert.Equal(before == after, inputs.Remember(dir.FullName, path, ref remaining));
            Assert.Equal(0, remaining);
            if (after.Length != 0)
                Assert.False(new IgnoreInputs().Remember(dir.FullName, path, ref remaining));
        }
        finally { dir.Delete(recursive: true); }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string alias, string file, nint reserved);
}
