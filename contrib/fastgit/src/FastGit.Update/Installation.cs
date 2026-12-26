using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FastGit.Update;

internal sealed partial class Installation
{
    internal const string GitVersion = "2.56.1.windows.2";
    internal const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Git_is1";
    private const string Brand = "FastGit ";
    private static readonly Version MinimumVersion = new(0, 5, 6);

    internal string Root { get; }
    internal bool Machine { get; }
    internal bool IncludesLfs { get; }
    private readonly OpenKeys open;

    private Installation(string root, bool machine, bool includesLfs, OpenKeys open)
    {
        Root = root;
        Machine = machine;
        IncludesLfs = includesLfs;
        this.open = open;
    }

    internal static Installation Locate(string? directory) =>
        Locate(directory, (machine, writable) => new WindowsKeys(machine, writable));

    internal static Installation Locate(string? directory, OpenKeys open)
    {
        using var machine = open(true, false);
        using var user = open(false, false);
        string? systemRoot = RegisteredRoot(machine);
        string? userRoot = RegisteredRoot(user);
        if (directory == null && systemRoot != null && userRoot != null)
            throw new InvalidOperationException("Multiple FastGit installations found. Specify --dir.");

        string root = directory == null
            ? systemRoot ?? userRoot ?? throw new InvalidOperationException(
                "No compatible registered FastGit installation found.")
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        bool system = SamePath(root, systemRoot);
        bool currentUser = SamePath(root, userRoot);
        if (system == currentUser || Claims(system ? user : machine, root))
            throw new InvalidOperationException("Expected one compatible FastGit registration for this directory.");
        // --dir selects a registration. Always use the path stored in that hive.
        root = (system ? systemRoot : userRoot)!;

        // Recovery can see a mixture of old and new binaries, scripts and
        // registry versions. Identify the location before checking any of them.
        if (!File.Exists(Path.Combine(root, "cmd/git.exe")) ||
            !File.Exists(Path.Combine(root, "bin/git.exe")) ||
            !Directory.Exists(Path.Combine(root, "ucrt64/libexec/fastgit")))
            throw new InvalidOperationException("Expected a FastGit installation directory.");
        return new(root, system, LfsSelected(system ? machine : user), open);
    }

    internal static bool IsVersion(string? text) =>
        Version.TryParse(text, out var version) && version.Build >= 0 &&
        version.Revision == -1 && version >= MinimumVersion && version.ToString(3) == text;

    private static bool SamePath(string root, string? path) =>
        string.Equals(root, path, StringComparison.OrdinalIgnoreCase);

    private static string? FullPath(string? path)
    {
        if (path == null || !Path.IsPathFullyQualified(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception e) when (e is ArgumentException or IOException) { return null; }
    }

    private static bool Claims(IKeys keys, string root) =>
        SamePath(root, FullPath(keys.App("InstallLocation"))) ||
        SamePath(root, FullPath(keys.App("Inno Setup: App Path"))) ||
        SamePath(root, FullPath(keys.Git("InstallPath")));

    private static string? RegisteredRoot(IKeys keys)
    {
        string? root = FullPath(keys.Git("InstallPath"));
        string? name = keys.App("DisplayName");
        if (root == null || !SamePath(root, FullPath(keys.App("InstallLocation"))) ||
            !SamePath(root, FullPath(keys.App("Inno Setup: App Path"))) ||
            !SamePath(Path.Combine(root, "ucrt64", "libexec", "git-core"),
                FullPath(keys.Git("LibexecPath"))) ||
            keys.Git("CurrentVersion") != GitVersion.Replace(".windows.", ".") ||
            keys.App("Publisher") != "jiangxiaoxu" ||
            name == null || !name.StartsWith(Brand, StringComparison.Ordinal) ||
            !IsVersion(name[Brand.Length..]) || !IsVersion(keys.App("DisplayVersion")) ||
            !Directory.Exists(root))
            return null;
        return root;
    }

    private static bool LfsSelected(IKeys keys)
    {
        static bool ContainsLfs(string? components) =>
            components?.Split(',', StringSplitOptions.TrimEntries)
                .Contains("gitlfs", StringComparer.OrdinalIgnoreCase) == true;

        // Missing component metadata never authorizes a missing executable.
        if (!ContainsLfs(keys.App("Inno Setup: Deselected Components"))) return true;
        if (ContainsLfs(keys.App("Inno Setup: Selected Components")))
            throw new InvalidOperationException("Conflicting Git LFS installation options.");
        return false;
    }

    private void CheckOwner(IKeys keys)
    {
        if (!SamePath(Root, RegisteredRoot(keys)) || LfsSelected(keys) != IncludesLfs)
            throw new InvalidOperationException("FastGit registration changed during the update.");
    }

    private bool HasVersion(string version)
    {
        using var keys = open(Machine, false);
        CheckOwner(keys);
        return keys.App("DisplayVersion") == version && keys.App("DisplayName") == Brand + version;
    }

    internal void CheckVersion(string version)
    {
        if (!HasVersion(version))
            throw new InvalidOperationException("FastGit registration does not match the installed files.");
    }

    internal void SetVersion(string version)
    {
        if (!IsVersion(version))
            throw new InvalidDataException("Invalid FastGit registration version.");
        // If publishing failed due to registry permissions, rollback can
        // still finish without writing values that never changed.
        if (HasVersion(version)) return;
        using var keys = open(Machine, true);
        CheckOwner(keys);
        if (keys.App("DisplayName") != Brand + version)
            keys.SetApp("DisplayName", Brand + version);
        if (keys.App("DisplayVersion") != version)
            keys.SetApp("DisplayVersion", version);
    }

    internal delegate IKeys OpenKeys(bool machine, bool writable);

    internal interface IKeys : IDisposable
    {
        string? App(string name);
        string? Git(string name);
        void SetApp(string name, string value);
    }

    private sealed class WindowsKeys : IKeys
    {
        private readonly RegistryKey? app, git;

        internal WindowsKeys(bool machine, bool writable)
        {
            using var hive = RegistryKey.OpenBaseKey(
                machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Registry64);
            git = hive.OpenSubKey(@"SOFTWARE\GitForWindows");
            try
            {
                app = hive.OpenSubKey(UninstallKey, writable);
            }
            catch
            {
                git?.Dispose();
                throw;
            }
        }

        public string? App(string name) =>
            app?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

        public string? Git(string name) =>
            git?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

        public void SetApp(string name, string value) =>
            app!.SetValue(name, value, RegistryValueKind.String);

        public void Dispose()
        {
            app?.Dispose();
            git?.Dispose();
        }
    }

    // FILE_ID_INFO includes the full 128-bit ID used by ReFS.
    private readonly record struct FileId(ulong Volume, ulong Low, ulong High);

    internal static bool SameFile(string path, string otherPath)
    {
        const FileShare share = FileShare.ReadWrite | FileShare.Delete;
        using var a = File.OpenHandle(path, FileMode.Open, FileAccess.Read, share);
        using var b = File.OpenHandle(otherPath, FileMode.Open, FileAccess.Read, share);
        return ReadId(a) == ReadId(b);
    }

    private static unsafe FileId ReadId(SafeFileHandle file)
    {
        const int fileIdInfo = 18;
        if (GetFileInformationByHandleEx(file, fileIdInfo, out var id, sizeof(FileId)) == 0)
            throw new IOException("Cannot verify file identity.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        return id;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetFileInformationByHandleEx(SafeFileHandle file,
        int type, out FileId info, int size);
}
