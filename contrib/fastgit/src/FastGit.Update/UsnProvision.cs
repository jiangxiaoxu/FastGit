using System.Security.AccessControl;
using Microsoft.Win32;

namespace FastGit.Update;

// The Git transaction is already committed. Only this component is optional,
// can be retried with the same package and can outlive an older uninstaller.
internal static class UsnProvision
{
    internal static UpdateResult AfterCommit(UpdateResult git, bool machine, bool requested,
        Func<string?> publish)
    {
        if (!machine) return git;
        try
        {
            string? message = publish();
            return message == null ? git : git with { UsnMessage = message };
        }
        catch (Exception e)
        {
            return git with
            {
                UsnRequiredFailed = requested,
                UsnMessage = $"FastGit USN helper unavailable. {e.Message}\n" +
                    "The Git update is committed. Retry setup with /HOTUPDATE /FASTGITUSN."
            };
        }
    }

    private static RegistryKey? Registration(bool writable)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        return machine.OpenSubKey(Installation.UninstallKey, writable);
    }

    private static bool Registered()
    {
        using var key = Registration(false);
        return key != null && key.GetValue(UsnImage.ValueName, null,
            RegistryValueOptions.DoNotExpandEnvironmentNames) is string digest &&
            UsnImage.IsDigest(digest) && key.GetValueKind(UsnImage.ValueName) == RegistryValueKind.String;
    }

    private static string? Exclusive(Func<string?> action)
    {
        // The installation and even the protected directory may be gone
        // on removal. Serialize across sessions independently of either.
        using var gate = new Mutex(false, @"Global\FastGit.USN.provision.v1");
        try
        {
            if (!gate.WaitOne(0)) throw new IOException("Another USN component update is in progress.");
        }
        catch (AbandonedMutexException) { } // Acquired. Recheck all state below.
        try { return action(); }
        finally { gate.ReleaseMutex(); }
    }

    internal static string? Publish(Installation target, string version, UpdatePackage package,
        bool requested)
    {
        if (!requested && !Registered()) return null;
        return Exclusive(() =>
        {
            // A concurrent explicit removal cancels automatic upgrades.
            if (!requested && !Registered()) return null;
            target.CheckVersion(version);
            string digest = package.DaemonHash;
            string path = UsnImage.PathFor(digest);
            PrepareDirectory(new FileInfo(path).Directory!);
            if (!File.Exists(path)) Stage(package, path);
            using var verified = UsnImage.OpenTrusted(digest);
            CheckVersion(path, version);
            target.CheckVersion(version);
            using var key = Registration(true) ??
                throw new InvalidOperationException("The FastGit machine registration disappeared.");
            key.SetValue(UsnImage.ValueName, digest, RegistryValueKind.String);
            return $"FastGit USN helper ready. SHA256={digest}" + Cleanup(digest);
        });
    }

    internal static string? Remove() => Exclusive(() =>
    {
        // Revoke first, even when the old image is busy or no longer trusted.
        using var key = Registration(true);
        key?.DeleteValue(UsnImage.ValueName, throwOnMissingValue: false);
        return Cleanup(null);
    });

    private static void PrepareDirectory(DirectoryInfo leaf)
    {
        var root = leaf.Parent!;
        var product = root.Parent!;
        UsnImage.RequireProtected(product.Parent!);
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(
            "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;BU)");
        foreach (var folder in new[] { product, root, leaf })
        {
            // Apply security at creation only. Never repair existing ACLs.
            if (!folder.Exists) folder.Create(security);
            UsnImage.RequireProtected(folder);
        }
    }

    private static void Stage(UpdatePackage package, string path)
    {
        // Never copy from the installed Git tree or the user's daemon cache.
        using var source = package.Open(UpdatePackage.Daemon);
        var staging = new FileInfo(Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName()));
        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm("O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;BU)");
        var stream = staging.Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
            4096, FileOptions.None, security);
        try
        {
            using (stream)
            {
                source.CopyTo(stream);
                stream.Flush(true);
            }
            using (UsnImage.OpenVerified(staging.FullName, package.DaemonHash)) { }
            File.Move(staging.FullName, path);
        }
        catch
        {
            staging.Delete();
            throw;
        }
    }

    private static void CheckVersion(string path, string? expected)
    {
        var image = UpdatePackage.BinaryVersion.Read(path);
        string? version = image.ProductVersion?.Split('+')[0];
        if (image.Product != "FastGit" || !Installation.IsVersion(version) ||
            image.FileVersion != version + ".0" || (expected != null && version != expected))
            throw new InvalidDataException("Unexpected FastGit USN helper version.");
    }

    private static string? Cleanup(string? keep)
    {
        const string warning = "\nFastGit USN cleanup incomplete. Check permissions and unknown files " +
            "or retry after old helpers exit.";
        try
        {
            var root = new DirectoryInfo(UsnImage.DirectoryPath());
            var product = root.Parent!;
            UsnImage.RequireProtected(product.Parent!);
            foreach (var folder in new[] { product, root })
            {
                // Exists conflates a missing folder with an access failure
                // or a file occupying the expected name.
                FileAttributes attributes;
                try { attributes = File.GetAttributes(folder.FullName); }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    return null;
                }
                if ((attributes & FileAttributes.Directory) == 0) return warning;
                UsnImage.RequireProtected(folder);
            }

            bool pending = false;
            foreach (var item in root.EnumerateFileSystemInfos())
            {
                if (item is not DirectoryInfo leaf || !UsnImage.IsDigest(leaf.Name))
                {
                    pending = true;
                    continue;
                }
                try
                {
                    UsnImage.RequireProtected(leaf);
                    if (leaf.Name == keep)
                    {
                        if (leaf.EnumerateFileSystemInfos().Any(i => i.Name != UsnImage.FileName))
                            pending = true;
                        continue;
                    }
                    string path = Path.Combine(leaf.FullName, UsnImage.FileName);
                    if (File.Exists(path))
                    {
                        using (UsnImage.OpenVerified(path, leaf.Name)) CheckVersion(path, null);
                        File.Delete(path);
                    }
                    leaf.Delete(); // Nonrecursive. Preserve unrecognized or partial files.
                }
                catch (Exception) { pending = true; }
            }
            if (pending) return warning;
            if (keep == null)
            {
                root.Delete();
                if (!product.EnumerateFileSystemInfos().Any()) product.Delete();
            }
            return null;
        }
        catch (Exception) { return warning; }
    }
}
