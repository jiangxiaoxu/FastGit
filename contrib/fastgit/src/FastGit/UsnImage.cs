using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

#if FASTGIT_UPDATE
namespace FastGit.Update;
#else
namespace FastGit;
#endif

// Both the updater and the two ends of the UAC request use this contract.
// A registered Git installation need not itself be protected from writes.
internal static partial class UsnImage
{
    internal const string ValueName = "FastGitUsnSHA256";
    internal const string FileName = "fastgit-usn.exe";

    internal static bool IsDigest(string? digest) =>
        digest is { Length: 64 } && digest.All(char.IsAsciiHexDigitUpper);

    internal static string DirectoryPath()
    {
        // FOLDERID_ProgramFiles, native 64-bit view. Never use the environment.
        Guid id = new("905e63b6-c1bf-494e-b29c-65b732d3d21a");
        int hr = SHGetKnownFolderPath(in id, 0, 0, out var path);
        try
        {
            string? root = hr == 0 ? Marshal.PtrToStringUni(path) : null;
            if (root is not [var drive, ':', '\\', ..] || !char.IsAsciiLetter(drive))
                throw new IOException("Cannot locate the system Program Files directory.");
            return Path.Combine(root, "FastGit", "USN");
        }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    internal static string PathFor(string digest)
    {
        if (!IsDigest(digest)) throw new InvalidDataException("Invalid FastGit USN digest.");
        return Path.Combine(DirectoryPath(), digest, FileName);
    }

    private static bool TrustedOwner(SecurityIdentifier? sid) => sid?.Value is
        "S-1-5-18" or "S-1-5-32-544" or // LocalSystem, Administrators, TrustedInstaller
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    internal static bool IsProtected(RawSecurityDescriptor descriptor)
    {
        const int genericWrite = 0x40000000, genericAll = 0x10000000;
        const int changes = genericWrite | genericAll | (int)(FileSystemRights.Write |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership);
        if (!TrustedOwner(descriptor.Owner) ||
            descriptor.DiscretionaryAcl is not { Count: > 0 } acl) return false;
        foreach (GenericAce ace in acl)
        {
            // Inherit-only rules (e.g. CREATOR OWNER on Program Files) are
            // evaluated on the children to which they actually apply.
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0 || ace.AceType == AceType.AccessDenied)
                continue;
            if (ace is not CommonAce { AceType: AceType.AccessAllowed } allow ||
                ((allow.AccessMask & changes) != 0 && !TrustedOwner(allow.SecurityIdentifier)))
                return false;
        }
        return true;
    }

    private static void RequireProtected(FileSystemSecurity security, string path)
    {
        if (!IsProtected(new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0)))
            throw new UnauthorizedAccessException($"Unprotected FastGit USN location: {path}");
    }

    internal static void RequireProtected(DirectoryInfo folder) =>
        RequireProtected(folder.GetAccessControl(AccessControlSections.Owner |
            AccessControlSections.Access), folder.FullName);

    internal static FileStream OpenVerified(string path, string digest)
    {
        var image = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            RequireProtected(image.GetAccessControl(), path);
            if (Convert.ToHexString(SHA256.HashData(image)) != digest)
                throw new InvalidDataException("FastGit USN image does not match its digest.");
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    // Hold this handle through ShellExecuteEx so removal cannot race consent.
    internal static FileStream OpenTrusted(string digest)
    {
        string path = PathFor(digest);
        var leaf = new FileInfo(path).Directory!;
        var usn = leaf.Parent!;
        var product = usn.Parent!;
        RequireProtected(product.Parent!);
        RequireProtected(product);
        RequireProtected(usn);
        RequireProtected(leaf);
        return OpenVerified(path, digest);
    }

    internal static bool IsTrusted(string digest)
    {
        try
        {
            using var image = OpenTrusted(digest);
            return true;
        }
        catch (Exception) { return false; }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);
}
