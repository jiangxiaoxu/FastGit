using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

internal static unsafe partial class WorktreeLinks
{
    private const int Capacity = 4096;

    // A single journal write can name a different hard link from every
    // watch event, including when the writer used a name outside the tree.
    // Start with the journal's live file handle, never a guessed sibling.
    internal static string[]? Resolve(string root, JournalFence.FileWrite write,
        SafeFileHandle file, List<PathChange> notifications, bool localOnly = false,
        JournalFence.ReadBudget budget = default)
    {
        if (Path.GetPathRoot(root) is not { Length: 3 } || write.Parent == null ||
            write.Child == 0 || write.ParentId == 0 || write.ParentId == write.Child ||
            file.IsInvalid || FileIdentity.Inspect(file, out uint count) !=
            FileIdentity.Links.Multiple || count is < 2 or > 64) return null;
        char* buffer = stackalloc char[Capacity];
        int size = GetFinalPathNameByHandleW(file, buffer, Capacity, 0);
        if (size <= 7 || size >= Capacity) return null;
        var canonical = new ReadOnlySpan<char>(buffer, size);
        if (!canonical.StartsWith(@"\\?\" + root[..3],
            StringComparison.OrdinalIgnoreCase)) return null;
        string path = canonical[4..].ToString();
        string prefix = root[2..].TrimEnd('\\') + "\\";
        int length = Capacity;
        nint search = FindFirstFileNameW(path, 0, ref length, buffer);
        if (search == -1) return null;
        try
        {
            var identity = FileIdentity.Read(file);
            if (identity.Id != write.Child || FileIdentity.At(root)?.Volume != identity.Volume)
                return null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                if (budget.Expired || seen.Count >= count || length is < 3 or > Capacity ||
                    buffer[length - 1] != '\0') return null;
                var link = new ReadOnlySpan<char>(buffer, length - 1);
                if (link[0] != '\\' || link.Contains('/')) return null;
                string full = string.Concat(path.AsSpan(0, 2), link);
                if (!seen.Add(full)) return null;
                bool local = link.StartsWith(prefix, StringComparison.Ordinal);
                if (!local && (localOnly || link.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    return null;
                string name = link[(local ? prefix.Length : 1)..].ToString().Replace('\\', '/');
                if (!ValidName(name)) return null;
                if (local) names.Add(name);

                // Verify the full set, including external names. Only the
                // relative worktree paths ever leave this method.
                using var other = FileIdentity.OpenLink(full);
                if (other.IsInvalid || FileIdentity.Read(other) != identity ||
                    FileIdentity.Inspect(other, out uint actual) !=
                    FileIdentity.Links.Multiple || actual != count) return null;
                size = GetFinalPathNameByHandleW(other, buffer, Capacity, 0);
                if (size <= 0 || size >= Capacity ||
                    !new ReadOnlySpan<char>(buffer, size).SequenceEqual(
                        @"\\?\" + full)) return null;
                length = Capacity;
            } while (FindNextFileNameW(search, ref length, buffer) != 0);

            const int handleEof = 38;
            if (Marshal.GetLastPInvokeError() != handleEof || budget.Expired ||
                seen.Count != count || !seen.Contains(path) ||
                !notifications.TrueForAll(item =>
                    item.Kind == ChangeKind.Modified && names.Contains(item.Path)) ||
                !names.Any(name => write.Parent.Length == 0 ? !name.Contains('/') :
                    name.LastIndexOf('/') == write.Parent.Length &&
                    name.StartsWith(write.Parent, StringComparison.Ordinal)) ||
                FileIdentity.At(Path.Combine(root, write.Parent)) !=
                    new FileIdentity(identity.Volume, write.ParentId) ||
                FileIdentity.Inspect(file, out uint final) !=
                    FileIdentity.Links.Multiple || final != count) return null;
            return [.. names];
        }
        catch (Win32Exception) { return null; }
        finally { FindClose(search); }
    }

    private static bool ValidName(string path) =>
        RepositoryLayout.OrdinaryPath(path) &&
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
