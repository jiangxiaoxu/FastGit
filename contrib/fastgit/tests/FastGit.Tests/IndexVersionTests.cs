using static FastGit.IndexFixture;

namespace FastGit;

[Collection("Volume journal")]
public sealed class IndexVersionTests
{
    [Theory]
    [InlineData(20, false)]
    [InlineData(20, true)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public void IdenticalMetadataCannotRebindAReaderToDifferentIndexBytes(int hashLength, bool skip)
    {
        var metadata = new IndexVersion(new(1, 12), 50, 37, 256, -1, hashLength);
        var old = GitIndex.Parse(Create(2, [Entry("a", hashLength: hashLength),
            Entry("b", hashLength: hashLength)], hashLength, skipHash: skip), hashLength);
        var replacement = GitIndex.Parse(Create(2, [Entry("b", hashLength: hashLength),
            Entry("c", hashLength: hashLength)], hashLength, skipHash: skip), hashLength);
        var a = metadata.WithData(old);
        var b = metadata.WithData(replacement);
        Assert.Equal(a.Metadata, b.Metadata);
        Assert.NotEqual(a, b);
        Assert.Equal(2, b.Entries);
    }

    [Fact]
    public void BothColdAndWarmReadersMustIdentifyTheSameSkipHashIndex()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("fastgit-index-binding-");
        try
        {
            string gitdir = root.CreateSubdirectory(".git").FullName;
            string path = Path.Combine(gitdir, "index");
            byte[] bytes = Create(2, [Entry("a"), Entry("b")], skipHash: true);
            File.WriteAllBytes(path, bytes);
            using var file = File.OpenRead(path);
            var version = FileIdentity.IndexVersionOf(file, 20).WithData(GitIndex.Parse(bytes));
            var request = new CacheRequest(root.FullName, gitdir, gitdir, path,
                version, CacheKind.Seed, []);
            var stale = request with
            {
                Version = version.Metadata.WithData(
                    GitIndex.Parse(Create(2, [Entry("b"), Entry("c")], skipHash: true)))
            };

            using var repository = new Repository(root.FullName);
            Assert.Null(repository.Begin(1, stale));
            Assert.False(repository.Begin(1, request)!.Hit);
            Assert.Null(repository.Begin(2, stale));
            Assert.Null(repository.Begin(2, request with
            {
                Version = version with { Entries = 1 }
            }));
            Assert.Null(repository.Begin(2, request with
            {
                Version = version with { Id = new(version.Id.Volume, version.Id.Id ^ 1) }
            }));
            var warm = repository.Begin(2, request);
            if (warm?.Hit != true)
                Assert.Fail(repository.Execute(new(root.FullName, ["stats", "--json"])).Utf8);
        }
        finally { root.Delete(true); }
    }
}
