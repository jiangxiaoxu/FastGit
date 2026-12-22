using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;
using static FastGit.RepositoryFixture;

namespace FastGit;

[Collection("Volume journal")]
public sealed partial class CrossVolumeTests
{
    private static void WithLinkedIndex(Action<Repository, CacheRequest, Guid, byte[]> run)
    {
        if (!OperatingSystem.IsWindows()) return;
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates = [Path.Combine(local, "Temp"), AppContext.BaseDirectory];
        var temp = Directory.CreateTempSubdirectory("fastgit-linked-");
        DirectoryInfo? metadata = null;
        try
        {
            string root = temp.CreateSubdirectory("linked").FullName;
            using var journal = JournalFence.TryOpen(root);
            if (journal == null) return;
            ulong volume = FileIdentity.At(root)!.Value.Volume;
            string? other = candidates.FirstOrDefault(path =>
                Path.IsPathFullyQualified(path) && FileIdentity.At(path) is { } id &&
                id.Volume != volume && JournalFence.GetVolumeFormat(path) is "NTFS" or "ReFS");
            if (other == null) return;

            metadata = Directory.CreateDirectory(Path.Combine(other, $"fastgit-index-{Guid.NewGuid():N}"));
            string git = metadata.CreateSubdirectory(@"worktrees\linked").FullName;
            File.WriteAllText(Path.Combine(root, ".git"), $"gitdir: {git}\n");
            string path = Path.Combine(git, "index");
            byte[] bytes = Create(2, [Entry("a"), Entry("b")], skipHash: true);
            File.WriteAllBytes(path, bytes);
            var version = Metadata(path).WithData(GitIndex.Parse(bytes));
            Assert.NotEqual(volume, version.Id.Volume);

            byte[] records = new byte[40];
            Add(0, "a");
            Add(1, "b");
            byte[] key = new byte[CacheProtocol.KeySize];
            key[0] = 2;
            key[8] = 1;
            var view = new CacheRequest(root, git, metadata.FullName, path, version,
                CacheKind.Tracked, key);
            using var repo = new Repository(root);
            var cold = repo.Begin(1, view);
            Assert.NotNull(cold);
            Assert.False(cold.Hit);
            var pending = repo.Begin(2, view)!;
            Assert.True(repo.Publish(1, cold.Token, records, []));
            Assert.Equal(new byte[] { 3 }, repo.Begin(3, view)!.Data);
            run(repo, view, pending.Token, records);

            void Add(int position, string name)
            {
                string file = Path.Combine(root, name);
                File.WriteAllText(file, name);
                var record = records.AsSpan(position * 20);
                WriteInt32LittleEndian(record, position);
                WriteUInt128LittleEndian(record[4..], FileIdentity.At(file)!.Value.Id);
            }
        }
        finally
        {
            metadata?.Delete(true);
            temp.Delete(true);
        }
    }

    [Fact]
    public void MatchingMetadataAloneCannotCertifyExternalIndexBytes() =>
        WithIndex((_, view) =>
        {
            using var file = File.OpenRead(view.IndexPath);
            byte[] bytes = Create(2, [Entry("a")], skipHash: true);
            Assert.True(Repository.MatchesExternalIndex(file, view.IndexPath, view.Version, bytes));
            file.Position = 0;
            byte[] stale = Create(2, [Entry("b")], skipHash: true);
            var other = view.Version.Metadata.WithData(GitIndex.Parse(stale));
            Assert.Equal(view.Version.Metadata, other.Metadata);
            Assert.False(Repository.MatchesExternalIndex(file, view.IndexPath, other, stale));
        });

    [Fact]
    public void RedirectedGitFileCannotTransferHintsAcrossPendingWriters() =>
        WithLinkedIndex((repo, view, pending, records) =>
        {
            string git = Directory.CreateDirectory(Path.Combine(view.CommonDir, "worktrees", "other")).FullName;
            string path = Path.Combine(git, "index");
            File.Copy(view.IndexPath, path);
            string marker = Path.Combine(view.Root, ".git");
            var id = FileIdentity.At(marker);
            Assert.Equal("", repo.WriterHints(view.IndexPath, Environment.ProcessId)?.Utf8);
            Assert.Null(repo.WriterHints(path, Environment.ProcessId));
            File.WriteAllText(marker, $"gitdir: {git}\n");
            Assert.True(repo.WatchSignals![0].WaitOne(TimeSpan.FromSeconds(3)));
            Assert.Equal(id, FileIdentity.At(marker));
            Assert.Null(repo.Begin(4, view));
            Assert.False(repo.Publish(2, pending, records, []));

            var next = view with
            {
                GitDir = git, IndexPath = path, Version = Metadata(path).WithData(GitIndex.Read(path))
            };
            var cold = repo.Begin(5, next)!;
            Assert.False(cold.Hit);
            Assert.True(repo.Publish(5, cold.Token, records, []));
            Assert.Equal("", repo.WriterHints(path, Environment.ProcessId)?.Utf8);
            Assert.Null(repo.WriterHints(view.IndexPath, Environment.ProcessId));
        });

    [Fact]
    public void WorktreeJournalRevokesExternalWritesForLiveAndPendingPreloads() =>
        WithLinkedIndex((repo, view, pending, records) =>
        {
            string alias = Path.Combine(view.Root, "..", "alias");
            Assert.NotEqual(0, CreateHardLinkW(alias, Path.Combine(view.Root, "a"), 0));
            File.WriteAllText(alias, "x");
            Assert.Equal(new byte[] { 2 }, repo.Begin(4, view)!.Data);
            Assert.True(repo.Publish(2, pending, records, []));
            Assert.Equal(new byte[] { 2 }, repo.Begin(5, view)!.Data);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExternalIndexChangesRetireOldPreloads(bool replace) =>
        WithLinkedIndex((repo, view, pending, records) =>
        {
            string path = view.IndexPath;
            byte[] next = Create(2, [Entry("a", mode: 0x81ed), Entry("b")], skipHash: true);
            var lookup = view with
            {
                Kind = CacheKind.Lookup, Key = [0, (byte)'a'], Version = view.Version.Metadata
            };
            Assert.Equal(0x81a4, ReadInt32LittleEndian(repo.Begin(4, lookup)!.Data));
            if (replace)
            {
                File.WriteAllBytes(path + ".lock", next);
                File.Move(path + ".lock", path, true);
            }
            else
            {
                Assert.Equal("", repo.WriterHints(path, Environment.ProcessId)?.Utf8);
                File.WriteAllBytes(path, next);
                File.SetLastWriteTimeUtc(path, DateTime.FromFileTimeUtc(view.Version.LastWrite));
                Assert.Equal("/\0", repo.WriterHints(path, Environment.ProcessId)?.Utf8);
            }
            Assert.False(repo.Publish(2, pending, records, []));
            Assert.Null(repo.Begin(4, lookup));
            Assert.Null(repo.Begin(4, view));
            var updated = view with { Version = Metadata(path).WithData(GitIndex.Parse(next)) };
            Assert.Equal(new byte[] { 2 }, repo.Begin(5, updated)!.Data);
        });

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateHardLinkW(string link, string existing, nint security);
}
