using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

internal static partial class UsnRegistration
{
    private const string Option = "PrivilegedUsn", PromptAfter = "PrivilegedUsnPromptAfter";
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Git_is1";
    private const int FileNotFound = 2, PathNotFound = 3;
    private static readonly string Version = Program.Version;
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars();

    private static RegistryKey? User(bool writable = false)
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        return hive.OpenSubKey(@"Software\FastGit", writable);
    }

    private static bool Enabled(RegistryKey key) =>
        key.GetValue(Option, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is 1 &&
        key.GetValueKind(Option) == RegistryValueKind.DWord;

    private static string? Read(RegistryKey key, string name) =>
        key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value &&
        key.GetValueKind(name) == RegistryValueKind.String ? value : null;

    // Keep this comparison lexical even for short names. The elevated helper
    // must never resolve a path or open a file under the Git installation.
    private static string? LocalPath(string? path)
    {
        path = path?.Replace('/', '\\').TrimEnd('\\');
        if (path is not [var drive, ':', '\\', _, ..] || !char.IsAsciiLetter(drive)) return null;
        var tail = path.AsSpan(3);
        foreach (var range in tail.Split('\\'))
        {
            var part = tail[range];
            if (part.IsEmpty || part[^1] is '.' or ' ' || part.ContainsAny(Invalid)) return null;
        }
        return path;
    }

    internal readonly record struct Product(string? Name, string? DisplayVersion, string? Publisher,
        string? Location, string? AppPath, string? GitPath, string? Digest)
    {
        internal string? Match(string? install)
        {
            if (Name != "FastGit " + Version || DisplayVersion != Version || Publisher != "jiangxiaoxu" ||
                !UsnImage.IsDigest(Digest) || LocalPath(GitPath) is not { } root ||
                !root.Equals(LocalPath(Location), StringComparison.OrdinalIgnoreCase) ||
                !root.Equals(LocalPath(AppPath), StringComparison.OrdinalIgnoreCase)) return null;
            if (install == null) return Digest;
            if (!root.Equals(LocalPath(install), StringComparison.OrdinalIgnoreCase)) return null;
            // Only the ordinary daemon checks the marker. Access errors, or a
            // directory in place of the marker, also block a launch.
            string marker = Path.Combine(root, ".fastgit-update", "pending");
            return GetFileAttributesW(DaemonProcess.ImagePath(marker)) == uint.MaxValue &&
                Marshal.GetLastPInvokeError() is FileNotFound or PathNotFound ? Digest : null;
        }
    }

    internal static string? Current(string? install = null)
    {
        try
        {
            using var user = User();
            if (user == null || !Enabled(user)) return null;
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var app = hive.OpenSubKey(Uninstall);
            if (app == null || Read(app, UsnImage.ValueName) is not { } digest) return null;
            using var git = hive.OpenSubKey(@"SOFTWARE\GitForWindows");
            if (git == null) return null;
            var product = new Product(Read(app, "DisplayName"), Read(app, "DisplayVersion"),
                Read(app, "Publisher"), Read(app, "InstallLocation"), Read(app, "Inno Setup: App Path"),
                Read(git, "InstallPath"), digest);
            return product.Match(install);
        }
        catch (Exception) { return null; }
    }

    internal static bool IsRuntimePath(string? image, string digest)
    {
        if (image == null || !UsnImage.IsDigest(digest)) return false;
        if (image.StartsWith(@"\\?\", StringComparison.Ordinal)) image = image[4..];
        return image.EndsWith($@"\FastGit\runtime\{digest}\fastgit-daemon.exe",
            StringComparison.OrdinalIgnoreCase) && LocalPath(image) != null;
    }

    internal static bool RuntimeMatches(string digest)
    {
        try
        {
            if (Environment.ProcessPath is not { } image || !IsRuntimePath(image, digest)) return false;
            using var file = File.OpenRead(image);
            return Convert.ToHexString(SHA256.HashData(file)) == digest;
        }
        catch (Exception) { return false; }
    }

    internal static bool Due(int status, long after, long now) =>
        status == FileNotFound || (status == 0 && after >= 0 && after <= now);

    private static bool Due(RegistryKey key)
    {
        // Missing is the first attempt. A wrong type or read failure must
        // not behave like a missing value (RegistryKey.GetValue's default).
        const uint qword = 0x40, noExpand = 0x10000000;
        int size = sizeof(long);
        int status = RegGetValueW(key.Handle, 0, PromptAfter, qword | noExpand, 0, out long after, ref size);
        return (status != 0 || size == sizeof(long)) && Due(status, after, DateTime.UtcNow.ToFileTimeUtc());
    }

    internal static bool CanPrompt()
    {
        try
        {
            using var key = User();
            return key != null && Enabled(key) && Due(key);
        }
        catch (Exception) { return false; }
    }

    internal static long Deadline(bool approved, DateTime utc) =>
        (approved ? utc.AddMinutes(5) : utc.AddHours(12)).ToFileTimeUtc();

    internal static bool SetCooldown(bool approved)
    {
        try
        {
            using var key = User(writable: true);
            if (key == null || !Enabled(key) || (!approved && !Due(key))) return false;
            key.SetValue(PromptAfter, Deadline(approved, DateTime.UtcNow), RegistryValueKind.QWord);
            return true;
        }
        catch (Exception) { return false; }
    }

    internal static Mutex? ReservePrompt()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            return identity.User is { } sid ? ReservePrompt(sid.Value) : null;
        }
        catch (Exception) { return null; }
    }

    // Reserve by object lifetime. Neither waiting nor thread-affine mutex
    // ownership is needed while a system consent dialog is on screen.
    internal static Mutex? ReservePrompt(string scope)
    {
        var gate = new Mutex(false, @"Local\FastGit.USN.prompt." + scope,
            new NamedWaitHandleOptions { CurrentSessionOnly = true, CurrentUserOnly = true }, out bool created);
        if (created) return gate;
        gate.Dispose();
        return null;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint GetFileAttributesW(string path);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegGetValueW(SafeRegistryHandle key, nint subkey, string name, uint flags,
        nint type, out long value, ref int size);
}
