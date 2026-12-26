namespace FastGit;

public sealed class UsnRegistrationTests
{
    private static readonly string Digest = new('A', 64);

    private static UsnRegistration.Product Product(string? root) =>
        new("FastGit " + Program.Version, Program.Version, "jiangxiaoxu", root, root, root, Digest);

    [Fact]
    public void MachineRegistrationRequiresThisPublisherVersionAndDigest()
    {
        var product = Product(@"D:\Program Files\Git") with
        {
            Location = @"d:\PROGRAM FILES\Git\", AppPath = "D:/Program Files/Git"
        };
        Assert.Equal(Digest, product.Match(null));
        Assert.Null((product with { Name = "Git " + Program.Version }).Match(null));
        Assert.Null((product with { Name = "FastGit 0.0.0" }).Match(null));
        Assert.Null((product with { DisplayVersion = "0.0.0" }).Match(null));
        Assert.Null((product with { Publisher = "other" }).Match(null));
        Assert.Null((product with { Location = @"E:\Program Files\Git" }).Match(null));
        Assert.Null((product with { AppPath = null }).Match(null));
        Assert.Null((product with { GitPath = @"D:\Git" }).Match(null));
        Assert.Null(product.Match(@"D:\Other"));
        foreach (var digest in new[] { null, Digest.ToLowerInvariant(), Digest[1..], Digest + "0", Digest[1..] + "G" })
            Assert.Null((product with { Digest = digest }).Match(null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"D:Git")]
    [InlineData(@"%ProgramFiles%\Git")]
    [InlineData(@"\\server\share\Git")]
    [InlineData(@"\\?\D:\Git")]
    [InlineData(@"D:\foo\..\Git")]
    [InlineData(@"D:\Git.")]
    [InlineData(@"D:\Git ")]
    public void ThreeIdenticalInvalidPathsCannotEstablishALocalInstallation(string? root) =>
        Assert.Null(Product(root).Match(null));

    [Fact]
    public void OnlyTheOrdinaryDaemonInspectsThePendingUpdate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("fastgit-usn-registration-");
        try
        {
            var product = Product(directory.FullName);
            Assert.Equal(Digest, product.Match(directory.FullName));
            var update = directory.CreateSubdirectory(".fastgit-update");
            Assert.Equal(Digest, product.Match(directory.FullName));
            string marker = Path.Combine(update.FullName, "pending");
            File.WriteAllBytes(marker, []);
            Assert.Null(product.Match(directory.FullName));
            Assert.Equal(Digest, product.Match(null));
            File.Delete(marker);
            Assert.Equal(Digest, product.Match(directory.FullName));
            Directory.CreateDirectory(marker);
            Assert.Null(product.Match(directory.FullName));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void RuntimeIdentityUsesTheActualImagePathAndRegisteredHash()
    {
        string image = $@"C:\Local\FastGit\runtime\{Digest}\fastgit-daemon.exe";
        Assert.True(UsnRegistration.IsRuntimePath(image, Digest));
        Assert.True(UsnRegistration.IsRuntimePath(@"\\?\" + image, Digest));
        Assert.False(UsnRegistration.IsRuntimePath(null, Digest));
        Assert.False(UsnRegistration.IsRuntimePath(image[3..], Digest));
        Assert.False(UsnRegistration.IsRuntimePath(image, new string('B', 64)));
        Assert.False(UsnRegistration.IsRuntimePath(image, Digest.ToLowerInvariant()));
        Assert.False(UsnRegistration.IsRuntimePath(image.Replace("FastGit", "OtherFastGit"), Digest));
        Assert.False(UsnRegistration.IsRuntimePath(image.Replace("daemon", "usn"), Digest));
        Assert.False(UsnRegistration.IsRuntimePath(image + ".old", Digest));
    }

    [Theory]
    [InlineData(false, 720)]
    [InlineData(true, 5)]
    public void PromptDeadlineUsesUtcFileTimeAndRequiresExpiry(bool approved, int minutes)
    {
        var now = new DateTime(2026, 12, 26, 23, 59, 0, DateTimeKind.Utc);
        long deadline = UsnRegistration.Deadline(approved, now);
        Assert.Equal(now.AddMinutes(minutes).ToFileTimeUtc(), deadline);
        Assert.False(UsnRegistration.Due(0, deadline, deadline - 1));
        Assert.True(UsnRegistration.Due(0, deadline, deadline));
        Assert.True(UsnRegistration.Due(0, deadline, deadline + 1));
    }

    [Fact]
    public void OnlyMissingOrValidExpiredPromptValuesAllowConsent()
    {
        Assert.True(UsnRegistration.Due(2, 0, 10));
        Assert.False(UsnRegistration.Due(5, 0, 10));
        Assert.False(UsnRegistration.Due(1630, 0, 10));
        Assert.False(UsnRegistration.Due(0, -1, 10));
    }

    [Fact]
    public void ConcurrentPromptsAreRejectedUntilTheReservationIsClosed()
    {
        if (!OperatingSystem.IsWindows()) return;
        string scope = Guid.NewGuid().ToString("N");
        using (var first = UsnRegistration.ReservePrompt(scope))
        {
            Assert.NotNull(first);
            using var contender = UsnRegistration.ReservePrompt(scope);
            Assert.Null(contender);
            using var independent = UsnRegistration.ReservePrompt(scope + ".other");
            Assert.NotNull(independent);
        }
        using var next = UsnRegistration.ReservePrompt(scope);
        Assert.NotNull(next);
    }
}
