using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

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

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(IgnoreInputs.Capacity + 1, false)]
    public void RequiresACompleteReply(int length, bool valid)
    {
        using var map = MemoryMappedFile.CreateNew(null, IgnoreInputs.Capacity);
        using var view = map.CreateViewAccessor();
        view.Write(0, length);
        Assert.Equal(valid, new IgnoreInputs().Read(map, Path.GetTempPath()));
    }

    [Fact]
    public void RetainsLongRuleNamesBeyondTheOldMapping()
    {
        using var map = MemoryMappedFile.CreateNew(null, IgnoreInputs.Capacity);
        using var view = map.CreateViewAccessor();
        int offset = sizeof(int);
        string component = new('文', 190);
        for (int i = 0; i < 256; i++)
        {
            var record = Record(First with { Id = First.Id + (uint)i },
                $"{i}/{component}/.gitignore");
            view.WriteArray(offset, record, 0, record.Length);
            offset += record.Length;
        }
        Assert.True(offset > 128 * 1024);
        view.Write(0, offset);
        var inputs = new IgnoreInputs();
        Assert.True(inputs.Read(map, Path.GetTempPath()));
        view.Write(0, offset - 1);
        Assert.False(new IgnoreInputs().Read(map, Path.GetTempPath()));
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
        Assert.True(inputs.Merge(reader));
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
            Assert.True(inputs.Remember(path, ref remaining));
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

    [Fact]
    public void RejectsAConflictingScopedReadUntilTheViewIsDiscarded()
    {
        string root = Path.GetTempPath();
        var inputs = new IgnoreInputs();
        var conflict = new IgnoreInputs();
        Assert.True(inputs.Read(Record(First, Name), root));
        Assert.True(conflict.Read(Record(Second, Name), root));
        Assert.False(inputs.Merge(conflict));
        Assert.True(inputs.Read(Record(First, Name), root));
        Assert.True(inputs.Changed(root, 7, []));
        inputs.Clear();
        Assert.True(inputs.Merge(conflict));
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
        var changes = new Changes(false, false, [], null, false, false, false, default)
        {
            RebuildWorktree = true
        };
        Assert.True(changes.Any);
        Assert.False((changes with { Refs = true }).RefsOrObjectsOnly);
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
            Assert.True(inputs.Remember(path, ref remaining));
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
            Assert.True(inputs.Remember(path, ref remaining));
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
            Assert.Equal(before == after, inputs.Remember(path, ref remaining));
            Assert.Equal(0, remaining);
            if (after.Length != 0)
                Assert.False(new IgnoreInputs().Remember(path, ref remaining));
        }
        finally { dir.Delete(recursive: true); }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string alias, string file, nint reserved);
}
