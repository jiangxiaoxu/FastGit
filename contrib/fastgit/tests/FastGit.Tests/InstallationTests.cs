using FastGit.Update;

namespace FastGit;

public sealed class InstallationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LocatesOneHiveAndChangesOnlyItsFastGitDisplayValues(bool machine)
    {
        using var test = new TestInstallation(machine);
        var selected = test.Locate();
        Assert.Equal(machine, selected.Machine);
        Assert.Equal(test.Root, selected.Root);
        var explicitPath = test.Locate(Path.Combine(test.Root.ToUpperInvariant(), "."));
        Assert.Equal(machine, explicitPath.Machine);
        Assert.Equal(test.Root, explicitPath.Root);
        selected.CheckVersion("0.5.6");
        selected.SetVersion("0.5.7");
        var keys = machine ? test.System : test.User;
        Assert.Equal(new[] { "DisplayName", "DisplayVersion" }, keys.Written);
        Assert.Equal("FastGit 0.5.7", keys.App("DisplayName"));
        Assert.Equal("0.5.7", keys.App("DisplayVersion"));
        Assert.Equal("2.56.1.2", keys.Git("CurrentVersion"));
        Assert.Empty((machine ? test.User : test.System).Written);
        test.Locate().CheckVersion("0.5.7");
    }

    [Fact]
    public void ExplicitDirectoryMustStillBeRegistered()
    {
        using var test = new TestInstallation();
        test.System.AppValues.Clear();
        test.System.GitValues.Clear();
        File.WriteAllText(test.At("README.portable"), "FastGit");
        Assert.Throws<InvalidOperationException>(() => test.Locate());
        Assert.Throws<InvalidOperationException>(() => test.Locate(test.Root));
    }

    [Theory]
    [InlineData("DisplayName", "Git 0.5.6")]
    [InlineData("DisplayName", "FastGit 0.5.6 preview")]
    [InlineData("DisplayVersion", "0.5.5")]
    [InlineData("DisplayVersion", "0.5.6.0")]
    [InlineData("Publisher", "another publisher")]
    [InlineData("InstallLocation", "relative")]
    [InlineData("Inno Setup: App Path", @"C:\OtherGit")]
    [InlineData("InstallPath", @"C:\OtherGit")]
    [InlineData("LibexecPath", @"C:\OtherGit\ucrt64\libexec\git-core")]
    [InlineData("CurrentVersion", "2.56.1.1")]
    public void RejectsPartialOrUnrelatedRegistration(string field, string value)
    {
        using var test = new TestInstallation();
        var keys = test.System;
        var values = keys.AppValues.ContainsKey(field) ? keys.AppValues : keys.GitValues;
        values[field] = value;
        Assert.Throws<InvalidOperationException>(() => test.Locate());
        Assert.Throws<InvalidOperationException>(() => test.Locate(test.Root));
        Assert.Empty(keys.Written);
    }

    [Fact]
    public void DoesNotJoinKeysFromDifferentHives()
    {
        using var test = new TestInstallation();
        test.User.Register(test.Root);
        test.User.AppValues.Clear();
        test.System.GitValues.Clear();
        Assert.Throws<InvalidOperationException>(() => test.Locate(test.Root));
    }

    [Fact]
    public void RequiresUnambiguousDirectoryAndScope()
    {
        using var system = new TestInstallation();
        using var user = new TestInstallation(false);
        system.User.Register(user.Root);
        Assert.Throws<InvalidOperationException>(() => system.Locate());
        Assert.True(system.Locate(system.Root).Machine);
        Assert.False(system.Locate(user.Root).Machine);
        system.User.Register(system.Root);
        Assert.Throws<InvalidOperationException>(() => system.Locate(system.Root));
        system.User.GitValues.Clear();
        Assert.Throws<InvalidOperationException>(() => system.Locate(system.Root));
    }

    [Fact]
    public void CanRecoverBetweenDisplayValueWritesBeforeInspectingBinaries()
    {
        using var test = new TestInstallation();
        test.System.FailAt = "DisplayVersion";
        Assert.Throws<IOException>(() => test.Locate().SetVersion("0.5.7"));
        Assert.Equal("FastGit 0.5.7", test.System.App("DisplayName"));
        Assert.Equal("0.5.6", test.System.App("DisplayVersion"));
        test.System.FailAt = null;
        var recovered = test.Locate();
        Assert.Throws<InvalidOperationException>(() => recovered.CheckVersion("0.5.6"));
        recovered.SetVersion("0.5.6");
        recovered.CheckVersion("0.5.6");
    }

    [Fact]
    public void RechecksOwnershipBeforePublishing()
    {
        using var test = new TestInstallation();
        var selected = test.Locate();
        Assert.Throws<InvalidDataException>(() => selected.SetVersion("0.05.7"));
        test.System.GitValues["InstallPath"] = test.At("Other");
        Assert.Throws<InvalidOperationException>(() => selected.SetVersion("0.5.7"));
        Assert.Empty(test.System.Written);
    }

    [Fact]
    public void UnchangedRegistrationCanBeRecoveredWithReadOnlyAccess()
    {
        using var test = new TestInstallation();
        var selected = test.Locate();
        test.System.ReadOnly = true;
        Assert.Throws<UnauthorizedAccessException>(() => selected.SetVersion("0.5.7"));
        selected.SetVersion("0.5.6");
        Assert.Empty(test.System.Written);
    }
}

// Keep all registry access in memory, including discovery of both hives.
internal sealed class TestInstallation : IDisposable
{
    internal sealed class Keys : Installation.IKeys
    {
        internal readonly Dictionary<string, string> AppValues = new();
        internal readonly Dictionary<string, string> GitValues = new();
        internal readonly List<string> Written = [];
        internal bool Writable, ReadOnly;
        internal string? FailAt;

        internal void Register(string root, string version = "0.5.6")
        {
            AppValues["InstallLocation"] = root + Path.DirectorySeparatorChar;
            AppValues["Inno Setup: App Path"] = root;
            AppValues["Publisher"] = "jiangxiaoxu";
            AppValues["DisplayName"] = "FastGit " + version;
            AppValues["DisplayVersion"] = version;
            GitValues["InstallPath"] = root;
            GitValues["LibexecPath"] = Path.Combine(root, "ucrt64/libexec/git-core");
            GitValues["CurrentVersion"] = "2.56.1.2";
        }

        public string? App(string name) => AppValues.GetValueOrDefault(name);
        public string? Git(string name) => GitValues.GetValueOrDefault(name);

        public void SetApp(string name, string value)
        {
            Assert.True(Writable);
            if (FailAt == name) throw new IOException("Simulated registry write failure.");
            Written.Add(name);
            AppValues[name] = value;
        }

        public void Dispose() => Writable = false;
    }

    internal readonly Keys System = new(), User = new();
    internal string Root { get; } = Directory.CreateTempSubdirectory("FastGit install ").FullName;
    internal string At(string path) => Path.Combine(Root, path);

    internal TestInstallation(bool machine = true, string version = "0.5.6")
    {
        (machine ? System : User).Register(Root, version);
        Directory.CreateDirectory(At("ucrt64/libexec/fastgit"));
        foreach (string dir in new[] { "cmd", "bin" })
        {
            Directory.CreateDirectory(At(dir));
            File.WriteAllText(At(dir + "/git.exe"), "stock launcher");
        }
    }

    internal Installation Locate(string? path = null) =>
        Installation.Locate(path, (machine, writable) =>
        {
            var keys = machine ? System : User;
            if (writable && keys.ReadOnly) throw new UnauthorizedAccessException();
            keys.Writable = writable;
            return keys;
        });

    public void Dispose() => Directory.Delete(Root, true);
}
