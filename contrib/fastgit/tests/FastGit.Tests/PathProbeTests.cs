namespace FastGit;

public sealed class PathProbeTests
{
    [Fact]
    public void DistinguishesAReadConflictFromAMissingFile()
    {
        string root = Directory.CreateTempSubdirectory("fastgit-probe-").FullName;
        try
        {
            string file = Path.Combine(root, "data [1].txt");
            PathProbe.RequireMissing(file);
            File.WriteAllText(file, "actual");
            Assert.Equal(new PathProbe(true, true, 6), PathProbe.Read(file));
            Assert.Throws<UnconfirmedDeletionException>(() => PathProbe.RequireMissing(file));
            using (File.Open(file, FileMode.Open, FileAccess.Write, FileShare.None))
                Assert.Throws<UnconfirmedDeletionException>(() => PathProbe.RequireMissing(file));
            File.Delete(file);
            Assert.Equal(new PathProbe(false, false, null), PathProbe.Read(file));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
