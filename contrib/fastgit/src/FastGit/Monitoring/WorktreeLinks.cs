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
        if (write.Parent == null || write.ParentId == 0 || write.ParentId == write.Child)
            return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (!CheckNames(root, write.Child, file, budget, localOnly, names, null,
                out var identity, out var count) ||
            !notifications.TrueForAll(item =>
                item.Kind == ChangeKind.Modified && names.Contains(item.Path)) ||
            !names.Any(name => write.Parent.Length == 0 ? !name.Contains('/') :
                name.LastIndexOf('/') == write.Parent.Length &&
                name.StartsWith(write.Parent, StringComparison.Ordinal)) ||
            FileIdentity.At(Path.Combine(root, write.Parent)) !=
                new FileIdentity(identity.Volume, write.ParentId) ||
            FileIdentity.Inspect(file, out uint final) != FileIdentity.Links.Multiple ||
            final != count) return null;
        return [.. names];
    }

    // An unlink can leave just the original exterior name. Verify it
    // like every other alias and retain only the physical parent IDs.
    internal static bool Outside(string root, UInt128 id, SafeFileHandle file,
        HashSet<UInt128> parents, JournalFence.ReadBudget budget) =>
        CheckNames(root, id, file, budget, false, null, parents, out _, out var count) &&
        FileIdentity.Inspect(file, out uint final) != FileIdentity.Links.Unknown && final == count;

    private static bool CheckNames(string root, UInt128 id, SafeFileHandle file,
        JournalFence.ReadBudget budget, bool localOnly, HashSet<string>? names,
        HashSet<UInt128>? exterior, out FileIdentity identity, out uint count)
    {
        identity = default;
        count = 0;
        if (Path.GetPathRoot(root) is not { Length: 3 } || id == 0 || file.IsInvalid)
            return false;
        var kind = FileIdentity.Inspect(file, out count);
        if (count is 0 or > 64 || kind != FileIdentity.Links.Multiple && exterior == null)
            return false;
        char* buffer = stackalloc char[Capacity];
        int size = GetFinalPathNameByHandleW(file, buffer, Capacity, 0);
        if (size <= 7 || size >= Capacity) return false;
        var canonical = new ReadOnlySpan<char>(buffer, size);
        if (!canonical.StartsWith(@"\\?\" + root[..3],
            StringComparison.OrdinalIgnoreCase)) return false;
        string path = canonical[4..].ToString();
        string prefix = root[2..].TrimEnd('\\') + "\\";
        int length = Capacity;
        nint search = FindFirstFileNameW(path, 0, ref length, buffer);
        if (search == -1) return false;
        try
        {
            identity = FileIdentity.Read(file);
            if (identity.Id != id || FileIdentity.At(root)?.Volume != identity.Volume)
                return false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            do
            {
                if (budget.Expired || seen.Count >= count || length is < 3 or > Capacity ||
                    buffer[length - 1] != '\0') return false;
                var link = new ReadOnlySpan<char>(buffer, length - 1);
                if (link[0] != '\\' || link.Contains('/')) return false;
                string full = string.Concat(path.AsSpan(0, 2), link);
                if (!seen.Add(full)) return false;
                bool local = link.StartsWith(prefix, StringComparison.Ordinal);
                if (local ? exterior != null : localOnly ||
                    link.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
                string name = link[(local ? prefix.Length : 1)..].ToString().Replace('\\', '/');
                if (!ValidName(name)) return false;
                if (local) names!.Add(name);

                // Verify the full set, including external names. Only the
                // relative worktree paths ever leave this method.
                using var other = FileIdentity.OpenLink(full);
                if (other.IsInvalid || FileIdentity.Read(other) != identity ||
                    FileIdentity.Inspect(other, out uint actual) != kind || actual != count)
                    return false;
                size = GetFinalPathNameByHandleW(other, buffer, Capacity, 0);
                if (size <= 0 || size >= Capacity ||
                    !new ReadOnlySpan<char>(buffer, size).SequenceEqual(
                        @"\\?\" + full)) return false;
                if (exterior != null)
                {
                    if (Path.GetDirectoryName(full) is not { } parent ||
                        FileIdentity.At(parent) is not { } folder || folder.Volume != identity.Volume ||
                        folder.Id == 0) return false;
                    exterior.Add(folder.Id);
                }
                length = Capacity;
            } while (FindNextFileNameW(search, ref length, buffer) != 0);

            const int handleEof = 38;
            return Marshal.GetLastPInvokeError() == handleEof && !budget.Expired &&
                seen.Count == count && seen.Contains(path);
        }
        catch (Win32Exception) { return false; }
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
