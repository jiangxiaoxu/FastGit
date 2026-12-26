using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static FastGit.JournalFence;

namespace FastGit;

[Collection("Volume journal")]
public sealed partial class IndexSampleTests
{
    [Theory]
    [InlineData(@"G:\tree", false)]
    [InlineData(@"G:\tree\.git", true)]
    [InlineData(@"G:\tree\.git\worktrees\slot", false)]
    [InlineData(@"G:\tree\store", false)]
    [InlineData(@"G:\TREE\store", false)]
    [InlineData(@"G:\tree-other\.git", true)]
    public void PhysicalLocationLimitsTheMetadataException(string path, bool allowed) =>
        Assert.Equal(allowed, MetadataLocation(@"G:\tree", path));

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "journal")]
    private static extern ref JournalFence? Journal(Observation watch);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sampledIndex")]
    private static extern ref IndexUnlinks? Own(JournalFence reader);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sampledCommon")]
    private static extern ref IndexUnlinks? Shared(JournalFence reader);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_cursor")]
    private static extern ref Watermark? Cursor(JournalFence reader);

    private static Watermark Mark(string root)
    {
        using var probe = TryOpen(root);
        return Cursor(Assert.IsType<JournalFence>(probe))!.Value;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string path, int access, FileShare share,
        nint security, FileMode mode, int flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int SetFileInformationByHandle(SafeFileHandle file,
        int type, byte* buffer, int size);

    private static unsafe void Replace(string path, byte value)
    {
        // Match mingw_rename in compat/mingw.c. A legacy MoveFileEx
        // cannot replace a held target even when it shares DELETE.
        const int delete = 0x10000, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        const int renameInfoEx = 22, replaceIfExists = 1, posixSemantics = 2;
        string temporary = path + ".lock";
        File.WriteAllBytes(temporary, new byte[] { value });
        using var file = CreateFileW(temporary, delete, FileShare.ReadWrite | FileShare.Delete,
            0, FileMode.Open, backupSemantics | openReparsePoint, 0);
        if (file.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        // FILE_RENAME_INFO, x64: null root handle and a full UTF-16 path.
        byte[] info = new byte[24 + Encoding.Unicode.GetByteCount(path)];
        BitConverter.TryWriteBytes(info, replaceIfExists | posixSemantics);
        BitConverter.TryWriteBytes(info.AsSpan(16), Encoding.Unicode.GetBytes(path, info.AsSpan(20)));
        fixed (byte* data = info)
            if (SetFileInformationByHandle(file, renameInfoEx, data, info.Length) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [Fact]
    public void SharedIndexHintsAreOptionalAndNeverConsumeTheRealWatches()
    {
        if (!OperatingSystem.IsWindows() || GetVolumeFormat(Path.GetTempPath()) != "ReFS") return;
        var temp = Directory.CreateTempSubdirectory("fastgit-common-notice-");
        try
        {
            string root = temp.CreateSubdirectory("tree").FullName;
            string git = temp.CreateSubdirectory("private").FullName;
            string common = temp.CreateSubdirectory("common").FullName;
            string own = Path.Combine(git, "index");
            File.WriteAllText(own, "private");
            File.WriteAllText(Path.Combine(common, "index"), "public");
            using var watch = new Observation(new(root, git, common, own, 20), true, new(), null);
            if (!watch.HasJournal) return;
            var signals = watch.Signals;
            Assert.Equal(3, signals.Length);
            File.WriteAllText(Path.Combine(common, "HEAD"), "not an index");
            Assert.True(signals[2].WaitOne(TimeSpan.FromSeconds(3)));
            watch.Collect(null, out _);
            watch.WarmJournal();
            Assert.Null(Shared(Journal(watch)!));
            Assert.Equal(0, watch.QueuedPaths);

            string moved = Path.Combine(temp.FullName, "retired");
            Directory.Move(common, moved);
            File.WriteAllText(Path.Combine(moved, "index.lock"), "unrelated");
            Assert.True(signals[2].WaitOne(TimeSpan.FromSeconds(3)));
            watch.Collect(null, out _);
            Assert.NotSame(signals, watch.Signals);
            Assert.Equal(2, watch.Signals.Length);
            Assert.Same(signals[0], watch.Signals[0]);
            Assert.Same(signals[1], watch.Signals[1]);
            Assert.True(watch.CanCollect);
            File.WriteAllText(Path.Combine(root, "edit"), "ordinary");
            Assert.True(signals[0].WaitOne(TimeSpan.FromSeconds(3)));
            watch.Collect(null, out _);
            Assert.True(watch.QueuedPaths > 0);
        }
        finally { temp.Delete(true); }
    }

    // This test drives the same serial collector as the service. No Git
    // request runs between the two publications of the index.
    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    public void ReFSDelayedIndexCloseBetweenDrains(bool linked, bool sample, bool defer)
    {
        if (!OperatingSystem.IsWindows() || GetVolumeFormat(Path.GetTempPath()) != "ReFS") return;
        var temp = Directory.CreateTempSubdirectory("fastgit-observe-index-");
        try
        {
            string root = temp.CreateSubdirectory("work").FullName;
            string common = Directory.CreateDirectory(Path.Combine(linked ? temp.FullName : root, ".git")).FullName;
            string git = linked ? Directory.CreateDirectory(Path.Combine(common, "worktrees", "work")).FullName : common;
            string index = Path.Combine(common, "index"), own = Path.Combine(git, "index");
            string edit = Path.Combine(root, "tracked");
            File.WriteAllText(edit, "before");
            File.WriteAllText(index, "previous");
            if (linked)
            {
                File.WriteAllText(Path.Combine(root, ".git"), $"gitdir: {git}");
                File.WriteAllText(own, "private");
            }
            using var watch = new Observation(new(root, git, common, own, 20), true, new(), null);
            if (!watch.HasJournal) return;
            Assert.Equal(linked ? 3 : 1, watch.Signals.Length);
            var reader = Assert.IsType<JournalFence>(Journal(watch));
            var cursor = Cursor(reader);

            Replace(index, 1);
            var old = FileIdentity.At(index)!.Value;
            using (File.OpenHandle(index, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (sample)
                {
                    var before = Mark(root);
                    Assert.True(watch.Signals[^1].WaitOne(TimeSpan.FromSeconds(3)));
                    watch.Collect(null, out _);
                    watch.WarmJournal();
                    var after = Mark(root);
                    var samples = Assert.IsType<IndexUnlinks>(linked ? Shared(reader) : Own(reader));
                    Assert.Equal(FileIdentity.At(common), samples.Directory);
                    // Check both limits without exposing private IDs or
                    // timestamps through the daemon's public counters.
                    var other = old with { Id = old.Id + 1 };
                    Assert.True(samples.Matches(other, old.Id, before.Next - 1,
                        after.Next, after.Next + 1, after with { Next = after.Next + 2 }));
                    Assert.Equal(cursor, Cursor(reader));
                }
                File.AppendAllText(edit, " changed");
                Replace(index, 2);
            }
            Assert.NotEqual(old, FileIdentity.At(index));
            var edited = FileIdentity.At(edit)!.Value;
            if (!sample)
            {
                Assert.Null(Shared(reader));
                var attempt = Probe(watch, defer);
                if (!defer)
                {
                    Assert.True(attempt.Lost, attempt.Reason);
                    Assert.Equal("delete in Git metadata", attempt.GapDetail);
                    return;
                }
                Assert.True(attempt.Deferred, attempt.Reason);
                Assert.Equal(cursor, Cursor(reader));
                Assert.Equal(0, watch.RecoveredDeletes);
            }

            HashSet<UInt128> invalid = [];
            var result = watch.Drain(id => invalid.Add(id), true, clock: new Frozen());
            Assert.Contains(edited.Id, invalid);
            if (!sample)
            {
                Assert.True(result.Lost, result.Reason);
                Assert.Equal("delete in Git metadata", result.GapDetail);
                Assert.Equal(0, watch.RecoveredDeletes);
                return;
            }
            Assert.Equal(DrainOutcome.Complete, result.Outcome);
            Assert.Equal("index sampled", result.Deletes?.Stage);
            Assert.Equal(1, watch.RecoveredDeletes);
            Assert.Contains(result.Paths, item => item.Path == "tracked");
            Assert.True(linked || result.Index);
        }
        finally { temp.Delete(true); }
    }

    private sealed class Frozen : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    // Supply only the thread-local, in-memory eligibility flag. The
    // short reader must never contact the privileged reader.
    private static Changes Probe(Observation watch, bool enabled)
    {
        var context = typeof(NamedUsn).GetField("current", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Null(context.GetValue(null));
        if (enabled)
        {
            var owner = RuntimeHelpers.GetUninitializedObject(typeof(NamedUsn));
            typeof(NamedUsn).GetField("mayTry", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(owner, true);
            context.SetValue(null, owner);
        }
        try
        {
            Assert.Equal(enabled, NamedUsn.MayTry);
            return watch.Drain(_ => { }, false, clock: new Frozen());
        }
        finally { context.SetValue(null, null); }
    }
}
