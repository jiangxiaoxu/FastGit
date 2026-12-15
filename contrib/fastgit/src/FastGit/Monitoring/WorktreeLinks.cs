using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

internal static unsafe partial class WorktreeLinks
{
    private const int Capacity = 4096;

    // A count alone does not identify the tracked names. Require the
    // complete enumeration, including the exact notification spelling.
    internal static string[]? Resolve(string root, string modifiedPath,
        JournalFence.FileWrite? write = null, SafeFileHandle? observed = null)
    {
        if (Path.GetPathRoot(root) is not { Length: 3 } ||
            !ValidName(modifiedPath)) return null;
        string path = Path.Combine(root, modifiedPath.Replace('/', '\\'));
        // Keep the same identity that accounted for the journal write.
        // The notification name may already have been replaced.
        using var opened = observed == null ? FileIdentity.OpenLink(path) : null;
        var file = observed ?? opened!;
        if (file.IsInvalid || FileIdentity.Inspect(file, out uint count) !=
            FileIdentity.Links.Multiple || count is < 2 or > 64) return null;

        // FindFirstFileNameW returns volume-relative names with a leading
        // backslash. Include the separator to exclude sibling worktrees.
        string prefix = root[2..].TrimEnd('\\') + "\\";
        char* buffer = stackalloc char[Capacity];
        int length = Capacity;
        nint search = FindFirstFileNameW(path, 0, ref length, buffer);
        if (search == -1) return null;
        try
        {
            var identity = FileIdentity.Read(file);
            if (identity.Id == 0) return null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            do
            {
                if (names.Count >= count || length is < 2 or > Capacity ||
                    buffer[length - 1] != '\0') return null;
                var link = new ReadOnlySpan<char>(buffer, length - 1);
                if (!link.StartsWith(prefix, StringComparison.Ordinal) ||
                    link.Contains('/')) return null;
                string name = link[prefix.Length..].ToString().Replace('\\', '/');
                if (!ValidName(name) || !names.Add(name)) return null;

                string full = string.Concat(root.AsSpan(0, 2), link);
                using var other = FileIdentity.OpenLink(full);
                if (other.IsInvalid || FileIdentity.Read(other) != identity ||
                    FileIdentity.Inspect(other, out uint actual) !=
                    FileIdentity.Links.Multiple || actual != count) return null;
                // Reject short names, alternate roots and case mismatches.
                int size = GetFinalPathNameByHandleW(other, buffer, Capacity, 0);
                if (size <= 0 || size >= Capacity ||
                    !new ReadOnlySpan<char>(buffer, size).SequenceEqual(
                        @"\\?\" + full)) return null;
                length = Capacity;
            } while (FindNextFileNameW(search, ref length, buffer) != 0);

            const int handleEof = 38;
            if (Marshal.GetLastPInvokeError() != handleEof ||
                names.Count != count ||
                !names.TryGetValue(modifiedPath, out var original) ||
                original != modifiedPath ||
                write is { } entry && !Matches(root, names, identity, entry) ||
                FileIdentity.Inspect(file, out uint final) !=
                FileIdentity.Links.Multiple || final != count) return null;
            return [.. names];
        }
        catch (Win32Exception) { return null; }
        finally { FindClose(search); }
    }

    // USN can name the original parent while the directory watch reports
    // a different link. Match the immediate parent of an enumerated name
    // and both full IDs on the worktree volume.
    private static bool Matches(string root, HashSet<string> names,
        FileIdentity file, JournalFence.FileWrite write) =>
        write.Child == file.Id && write.ParentId != 0 &&
        write.ParentId != write.Child && !string.IsNullOrEmpty(write.Parent) &&
        names.Any(name => name.LastIndexOf('/') == write.Parent.Length &&
            name.StartsWith(write.Parent, StringComparison.Ordinal)) &&
        FileIdentity.At(root)?.Volume == file.Volume &&
        FileIdentity.At(Path.Combine(root, write.Parent)) ==
            new FileIdentity(file.Volume, write.ParentId);

    private static bool ValidName(string path) =>
        IgnoredDirectories.ValidPath(path) &&
        !path.AsSpan().ContainsAnyInRange('\0', '\x1f') &&
        !path.AsSpan().ContainsAny("<>\"|?*") &&
        !path.EnumerateRunes().Contains(Rune.ReplacementChar);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindFirstFileNameW(string file, int flags,
        ref int length, char* name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int FindNextFileNameW(nint search, ref int length,
        char* name);

    [LibraryImport("kernel32.dll")]
    private static partial int FindClose(nint search);

    [LibraryImport("kernel32.dll")]
    private static partial int GetFinalPathNameByHandleW(SafeFileHandle file,
        char* path, int capacity, int flags);
}
