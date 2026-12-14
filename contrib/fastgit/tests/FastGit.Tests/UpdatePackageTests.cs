using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FastGit.Update;
using BinaryVersion = FastGit.Update.UpdatePackage.BinaryVersion;

namespace FastGit;

public sealed class UpdatePackageTests
{
    private const string Git = "ucrt64/bin/git.exe";
    private const string Client = "ucrt64/bin/fastgit-client.dll";
    private const string Daemon = "ucrt64/libexec/fastgit/fastgit-daemon.exe";
    private const string Build = "ucrt64/libexec/fastgit/fastgit-daemon.build";
    private const string Lfs = "ucrt64/bin/git-lfs.exe";
    private const string Core = "ucrt64/libexec/git-core/";
    private const string Guide = "ucrt64/bin/git-update-git-for-windows";
    private const string Notes = "ReleaseNotes.html";
    private const string Previous = "0.5.6", Target = "0.5.7";
    private static readonly Dictionary<string, string> Links = new()
    {
        ["ucrt64/bin/git-upload-archive.exe"] = Git,
        ["ucrt64/bin/git-upload-pack.exe"] = Git,
        ["ucrt64/bin/git-receive-pack.exe"] = Git,
        [Core + "fastgit-client.dll"] = Client
    };

    [Fact]
    public void PlansEveryInstalledNameAndReusesTheVerifiedPayload()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        var files = Release(Target);
        using var package = Package(files);
        var plan = test.Plan(package);
        Assert.Equal(Previous, plan.PreviousVersion);
        Assert.Equal(Target, plan.NewVersion);
        Assert.Equal(22, plan.Files.Length);
        Assert.Equal(Build, plan.Files[^1].Path);
        var seen = new HashSet<string>();
        foreach (var file in plan.Files)
        {
            Assert.True(seen.Add(file.Path));
            Assert.True(UpdatePackage.IsTargetPath(file.Path));
            Assert.Equal(Links.GetValueOrDefault(file.Path), file.LinkTo);
            if (file.LinkTo != null) Assert.Contains(file.LinkTo, seen);
            if (file.Path == Core + "git.exe") Assert.Equal(Git, file.Entry);
            Assert.Equal(Hash(File.ReadAllBytes(test.At(file.Path))), file.OldHash);
            Assert.Equal(Hash(files[file.Entry]), file.NewHash);
            Assert.NotEqual(file.OldHash, file.NewHash);
            using var content = package.Open(file.Entry);
            Assert.Equal(file.NewHash, Convert.ToHexString(SHA256.HashData(content)));
        }
        Assert.Throws<InvalidDataException>(() => package.Open("../" + Git));
        Assert.Empty(test.Tree.System.Written);
    }

    [Fact]
    public void SkipsIdenticalFilesAndRechecksThePublishedInstallation()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        var files = Release(Target);
        files[Notes] = File.ReadAllBytes(test.At(Notes));
        using var package = Package(files);
        var plan = test.Plan(package);
        Assert.DoesNotContain(plan.Files, file => file.Path == Notes);
        var selected = test.Tree.Locate();
        Assert.True(UpdateTransaction.Apply(selected.Root, plan, package.Open, selected.SetVersion).Changed);
        selected.CheckVersion(Target);
        Assert.Empty(test.Plan(package, Target).Files);
        foreach (var link in Links)
            Assert.True(Installation.SameFile(test.At(link.Key), test.At(link.Value)));
        Assert.False(Installation.SameFile(test.At(Git), test.At(Core + "git.exe")));
    }

    [Fact]
    public void KeepsGitLfsAbsentOnlyWhenSetupExplicitlyDeselectedIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        File.Delete(test.At(Lfs));
        using var package = Package(Release(Target));
        Assert.Throws<FileNotFoundException>(() => test.Plan(package));
        var app = test.Tree.System.AppValues;
        app["Inno Setup: Selected Components"] = "assoc,scalar";
        app["Inno Setup: Deselected Components"] = "icons,gitlfs-extra";
        Assert.Throws<FileNotFoundException>(() => test.Plan(package));
        app["Inno Setup: Deselected Components"] = "icons,gitlfs,windowsterminal";
        test.ChangeVersion = (path, info) =>
        {
            Assert.NotEqual(Lfs, path);
            return info;
        };
        var plan = test.Plan(package);
        Assert.DoesNotContain(plan.Files, file => file.Path == Lfs);
        Assert.Equal(Build, plan.Files[^1].Path);
        var selected = test.Tree.Locate();
        Assert.True(UpdateTransaction.Apply(selected.Root, plan, package.Open, selected.SetVersion).Changed);
        Assert.Empty(test.Plan(package, Target).Files);
        Assert.False(File.Exists(test.At(Lfs)));
        Assert.False(File.Exists(test.At("cmd/git-lfs.exe")));
        Assert.Equal("icons,gitlfs,windowsterminal", app["Inno Setup: Deselected Components"]);
    }

    [Fact]
    public void RejectsConflictingLfsSelectionAndLeftoverBinaries()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        using var package = Package(Release(Target));
        var app = test.Tree.System.AppValues;
        app["Inno Setup: Deselected Components"] = "gitlfs";
        Assert.Throws<InvalidDataException>(() => test.Plan(package));
        File.Move(test.At(Lfs), test.At("cmd/git-lfs.exe"));
        Assert.Throws<InvalidDataException>(() => test.Plan(package));
        File.Delete(test.At("cmd/git-lfs.exe"));
        app["Inno Setup: Selected Components"] = "assoc,gitlfs";
        Assert.Throws<InvalidOperationException>(() => test.Plan(package));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void DeselectedLfsStillRequiresAnIntactReleaseFingerprint(int line)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        test.Tree.System.AppValues["Inno Setup: Deselected Components"] = "gitlfs";
        File.Delete(test.At(Lfs));
        var manifest = File.ReadAllBytes(test.At(Build));
        int start = line * 65;
        manifest[start] = line == 3 ? (byte)'x' :
            manifest[start] == 'A' ? (byte)'B' : (byte)'A';
        File.WriteAllBytes(test.At(Build), manifest);
        using var package = Package(Release(Target));
        Assert.Throws<InvalidDataException>(() => test.Plan(package));
    }

    [Fact]
    public void RejectsDifferentContentAtTheSameVersion()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        using var package = Package(Release(Previous), Previous);
        Assert.Empty(test.Plan(package).Files);
        File.AppendAllText(test.At(Notes), "modified");
        Assert.Throws<InvalidDataException>(() => test.Plan(package));
    }

    [Theory]
    [InlineData("DisplayName")]
    [InlineData("DisplayVersion")]
    public void RegistryFailureDoesNotRequireRewritingUnchangedValuesToRollBack(string denied)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        using var package = Package(Release(Target));
        var plan = test.Plan(package);
        var selected = test.Tree.Locate();
        test.Tree.System.FailAt = denied;
        Assert.Throws<IOException>(() =>
            UpdateTransaction.Apply(selected.Root, plan, package.Open, selected.SetVersion));
        Assert.False(UpdateTransaction.HasPendingRecovery(selected.Root));
        selected.CheckVersion(Previous);
        Assert.Equal(plan.Files, test.Plan(package).Files);
    }

    [Fact]
    public void RejectsDowngradesAndMismatchedRegistration()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout(Target);
        using var package = Package(Release(Previous), Previous);
        Assert.Throws<InvalidOperationException>(() => test.Plan(package, Target));
        test.Tree.System.Register(test.Tree.Root, Previous);
        Assert.Throws<InvalidOperationException>(() => test.Plan(package, Target));
        Assert.Empty(test.Tree.System.Written);
    }

    [Theory]
    [InlineData("cmd/git.exe")]
    [InlineData("bin/git.exe")]
    [InlineData(Git)]
    [InlineData(Client)]
    [InlineData(Daemon)]
    [InlineData(Lfs)]
    public void RejectsMixedInstalledProductVersions(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        using var package = Package(Release(Target));
        test.ChangeVersion = (name, info) => name == path ?
            info with { ProductVersion = "0.5.6+other" } : info;
        Assert.Throws<InvalidDataException>(() => test.Plan(package));
    }

    [Theory]
    [InlineData(Client)]
    [InlineData(Daemon)]
    public void RejectsMismatchedFastGitFileVersions(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        using var package = Package(Release(Target));
        test.ChangeVersion = (name, info) => name == path ?
            info with { FileVersion = "0.5.7.0" } : info;
        Assert.Throws<InvalidDataException>(() => test.Plan(package));
    }

    [Theory]
    [InlineData(Git)]
    [InlineData(Client)]
    [InlineData(Daemon)]
    [InlineData(Lfs)]
    [InlineData(Build)]
    [InlineData(Core + "git-update")]
    public void ChecksEveryBinaryDigestAndTheUpdateScriptsOnBothSides(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        var files = Release(Target);
        using var package = Package(files);
        files[path] = [.. files[path], 1];
        Assert.Throws<InvalidDataException>(() => Package(files));
        File.AppendAllText(test.At(path), "changed");
        Assert.Throws<InvalidDataException>(() => test.Plan(package));
    }

    [Theory]
    [InlineData("ucrt64/bin/git-upload-archive.exe")]
    [InlineData("ucrt64/bin/git-upload-pack.exe")]
    [InlineData("ucrt64/bin/git-receive-pack.exe")]
    [InlineData(Core + "fastgit-client.dll")]
    [InlineData(Core + "git.exe")]
    public void RequiresTheOriginalLinkLayoutEvenWhenBytesMatch(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        using var package = Package(Release(Target));
        File.Delete(test.At(path));
        Assert.Throws<FileNotFoundException>(() => test.Plan(package));
        if (Links.TryGetValue(path, out var master))
            File.Copy(test.At(master), test.At(path));
        else
            UpdateTransaction.CreateLink(test.At(path), test.At(Git));
        Assert.Throws<InvalidDataException>(() => test.Plan(package));
    }

    [Theory]
    [InlineData("../ReleaseNotes.html")]
    [InlineData("releasenotes.html")]
    [InlineData(@"ucrt64\bin\git.exe")]
    [InlineData("README.portable")]
    [InlineData(Core + "dlls-copied.exe")]
    [InlineData("cmd/git.exe")]
    [InlineData("bin/git.exe")]
    public void RejectsNonCanonicalAndNonInstalledNames(string unexpected)
    {
        Assert.False(UpdatePackage.IsTargetPath(unexpected));
        var files = Release(Target);
        files.Remove(Notes);
        files[unexpected] = [1];
        Assert.Throws<InvalidDataException>(() => Package(files));
    }

    [Fact]
    public void RejectsUnverifiedIncompleteDuplicateOrMislabelledArchives()
    {
        var files = Release(Target);
        Assert.Throws<InvalidDataException>(() => Package(files, digest: new string('0', 64)));
        Assert.Throws<InvalidDataException>(() => Package(files, Previous));
        Assert.Throws<InvalidDataException>(() => Package(files, git: "2.56.1.windows.1"));
        files[Notes] = [];
        Assert.Throws<InvalidDataException>(() => Package(files));
        files.Remove(Notes);
        Assert.Throws<InvalidDataException>(() => Package(files));
        Assert.Throws<InvalidDataException>(() => Package(files.Append(files.First())));
    }

    [Fact]
    public void RejectsAMixedGuideVersionEvenWhenAllThreeScriptsMatch()
    {
        var files = Release(Target);
        foreach (string name in new[] { Guide, Core + "git-update", Core + "git-update-git-for-windows" })
            files[name] = Encoding.ASCII.GetBytes($"echo 'FastGit {Previous}'");
        Assert.Throws<InvalidDataException>(() => Package(files));
    }

    [Fact]
    public void RecoveryReopensOnlyAnAbandonedLease()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        using var package = Package(Release(Target));
        var selected = test.Tree.Locate();
        var state = Directory.CreateDirectory(test.At(UpdateJournal.DirectoryName));
        var gate = Path.Combine(state.FullName, "lock");
        File.WriteAllText(UpdateJournal.Preparing(selected.Root), "{");
        using (File.Open(gate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            foreach (string action in new[] { "--check", "--apply", "--recover", "--cleanup" })
                Assert.ThrowsAny<IOException>(() => Update.Program.Run(selected, package, action));
            Assert.True(File.Exists(UpdateJournal.Preparing(selected.Root)));
        }
        Assert.Equal(new UpdateResult(false, 0), Update.Program.Run(selected, package, "--recover"));
        Assert.False(Directory.Exists(state.FullName));
        Assert.Empty(test.Tree.System.Written);
    }

    [Fact]
    public void SetupAndUninstallExcludeTheUpdater()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var test = new Layout();
        using var package = Package(Release(Target));
        var selected = test.Tree.Locate();
        string marker = Update.Program.SetupMarker(selected.Root);
        Assert.Equal(marker, Update.Program.SetupMarker(selected.Root.ToLowerInvariant() + "\\"));
        using (new Mutex(false, marker))
        {
            foreach (string action in new[] { "--check", "--apply", "--recover", "--cleanup" })
            {
                var error = Assert.Throws<IOException>(() =>
                    Update.Program.Run(selected, package, action));
                Assert.Contains("setup or uninstall", error.Message);
                Assert.False(Directory.Exists(test.At(UpdateJournal.DirectoryName)));
                Assert.Empty(test.Tree.System.Written);
            }
        }
        Assert.False(Update.Program.Run(selected, package, "--recover").Changed);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static Dictionary<string, byte[]> Release(string version)
    {
        byte[] Content(string name) => Encoding.ASCII.GetBytes(name + " " + version);
        var files = new Dictionary<string, byte[]>
        {
            [Git] = Encoding.ASCII.GetBytes($"git (FastGit {version})"),
            [Client] = Content("client"),
            [Daemon] = Content("daemon"),
            [Lfs] = Content("lfs")
        };
        files[Build] = Encoding.ASCII.GetBytes(
            string.Join('\n', files.Values.Select(Hash)) + "\n");
        foreach (string name in new[] { Guide, Core + "git-update", Core + "git-update-git-for-windows" })
            files[name] = Encoding.ASCII.GetBytes($"echo 'FastGit {version}'");
        foreach (string name in new[] { Notes, Core + "git-merge-one-file",
            "usr/share/fastgit/README.md", "usr/share/fastgit/COPYING", "usr/share/fastgit/source.zip",
            "usr/share/fastgit/dotnet/LICENSE.TXT", "usr/share/fastgit/dotnet/THIRD-PARTY-NOTICES.TXT",
            "usr/share/fastgit/lfs/LICENSE.md", "usr/share/fastgit/lfs/git-lfs-vendor-v3.8.1.tar.gz" })
            files[name] = Content(name);
        return files;
    }

    private static UpdatePackage Package(IEnumerable<KeyValuePair<string, byte[]>> files,
        string version = Target, string git = Installation.GitVersion, string? digest = null)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in files)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(bytes);
            }
        }
        return new UpdatePackage(stream, digest ?? Hash(stream.ToArray()), version, git);
    }

    private sealed class Layout : IDisposable
    {
        internal readonly TestInstallation Tree;
        internal Func<string, BinaryVersion, BinaryVersion>? ChangeVersion;
        internal string At(string path) => Tree.At(path);

        internal Layout(string version = Previous)
        {
            Tree = new TestInstallation(version: version);
            foreach (var (name, bytes) in Release(version))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
                File.WriteAllBytes(At(name), bytes);
            }
            File.Copy(At(Git), At(Core + "git.exe"));
            foreach (var (name, master) in Links)
                UpdateTransaction.CreateLink(At(name), At(master));
        }

        internal UpdatePlan Plan(UpdatePackage package, string version = Previous) =>
            package.Plan(Tree.Locate(), path =>
            {
                string name = Path.GetRelativePath(Tree.Root, path).Replace('\\', '/');
                BinaryVersion info = name switch
                {
                    Git or "cmd/git.exe" or "bin/git.exe" =>
                        new("Git", Installation.GitVersion, Installation.GitVersion),
                    Lfs => new("Git Large File Storage (LFS)", "3.8.1", "3.8.1.0"),
                    Client => new("fastgit-client", version + "+source", version + ".0"),
                    Daemon => new("FastGit", version + "+source", version + ".0"),
                    _ => throw new ArgumentException(name)
                };
                return ChangeVersion?.Invoke(name, info) ?? info;
            });

        public void Dispose() => Tree.Dispose();
    }
}
