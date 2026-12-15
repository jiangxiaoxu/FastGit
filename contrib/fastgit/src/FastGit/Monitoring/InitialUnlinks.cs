using System.Buffers;
using System.ComponentModel;
using static FastGit.JournalFence;

namespace FastGit;

// Git may have replaced config or index before the daemon started.
// ReFS can defer the final close until well into an otherwise quiet
// watch. A link change by itself does not prove the last name is gone.
internal sealed class InitialUnlinks
{
    internal const int Limit = 16;
    private readonly Dictionary<UInt128, (UInt128 Parent, long Usn)> files = [];
    private Watermark verified;
    internal ulong Volume { get; }

    private InitialUnlinks(ulong volume) => Volume = volume;

    internal static InitialUnlinks? Capture(FileIdentity git, FileIdentity? common,
        Watermark start, ReadBudget budget, Func<long, ReadOnlyMemory<byte>> read,
        Func<UInt128, UInt128, long, bool> confirm, Func<Watermark?> query)
    {
        if (git.Id == 0 || start.First < 0 || start.Next <= start.First) return null;
        budget.Extend();
        long position = Math.Max(start.First, (start.Next - 2 * PageSize) & ~4095L);
        var result = new InitialUnlinks(git.Volume);
        var files = result.files;
        if (!new HistoryReader(budget, read).Replay(ref position, start.Next, Collect))
            return null;
        foreach (var (child, link) in files)
        {
            if (budget.Expired) return null;
            if (!confirm(child, link.Parent, link.Usn)) files.Remove(child);
        }
        if (files.Count == 0 || budget.Expired || query() is not { } mark ||
            !mark.Covers(start) || budget.Expired ||
            files.Values.Any(link => link.Usn < mark.First))
            return null;
        result.verified = mark;
        return result;

        bool Collect(long usn, UInt128 child, UInt128 parent, uint reason,
            uint source, FileAttributes attributes)
        {
            files.Remove(child);
            if (reason != 0x80010000 || source != 0 || attributes != FileAttributes.Archive ||
                child == 0 || parent == 0 || child == parent ||
                parent != git.Id && common != new FileIdentity(git.Volume, parent))
                return true;
            if (files.Count == Limit) return false;
            files.Add(child, (parent, usn));
            return true;
        }
    }

    internal bool Matches(FileIdentity parent, UInt128 child, long unlink,
        long terminal, Watermark end) =>
        parent.Volume == Volume && end.Covers(verified) && end.First <= unlink &&
        verified.Next <= terminal && terminal < end.Next &&
        files.TryGetValue(child, out var link) && link == (parent.Id, unlink);
}

internal sealed unsafe partial class JournalFence
{
    // Do this before the first rev-parse. Directory names here are only
    // hints. The completed replay must also match Git's actual layout.
    internal static InitialUnlinks? FindInitialUnlinks(string root)
    {
        if (!OperatingSystem.IsWindows() || GetVolumeFormat(root) != "ReFS") return null;
        try
        {
            using var probe = TryOpen(root);
            if (probe?._cursor is not { } start ||
                Path.GetDirectoryName(IndexLock.DefaultIndex(root)) is not { } dir ||
                FileIdentity.At(dir) is not { } git ||
                git.Volume != FileIdentity.Read(probe._volume).Volume)
                return null;
            FileIdentity? common = null;
            if (Directory.GetParent(dir) is { Name: "worktrees", Parent: { } parent })
                common = FileIdentity.At(parent.FullName);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(PageSize);
            try
            {
                return InitialUnlinks.Capture(git, common, start, new(TimeProvider.System),
                    position => ReadPage(probe._volume, start.Journal, position,
                        buffer.AsSpan(0, PageSize), out int size)
                        ? buffer.AsMemory(0, size) : default,
                    (child, directory, usn) =>
                    {
                        using var file = probe.OpenById(child, true);
                        return !file.IsInvalid &&
                            FileIdentity.Read(file) == new FileIdentity(git.Volume, child) &&
                            FileIdentity.IsUnlinkedFile(file) &&
                            HasFileUsn(file, child, directory, usn);
                    }, () => Query(probe._volume));
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or Win32Exception)
        {
            return null;
        }
    }
}
