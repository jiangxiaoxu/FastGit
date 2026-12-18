using System.Buffers;
using System.ComponentModel;
using static FastGit.JournalFence;

namespace FastGit;

// Git may have replaced config or index before the daemon started.
// ReFS can defer the final close until well into an otherwise quiet
// watch. A link change by itself does not prove the last name is gone.
internal sealed class InitialUnlinks
{
    private readonly Dictionary<UInt128, (UInt128 Parent, long Usn)> files = [];
    private readonly FileIdentity git;
    private readonly FileIdentity? common;
    private Watermark verified;
    internal ulong Volume => git.Volume;

    private InitialUnlinks(FileIdentity git, FileIdentity? common) =>
        (this.git, this.common) = (git, common);

    internal bool IsParent(UInt128 parent) =>
        parent == git.Id || common == new FileIdentity(Volume, parent);

    internal static InitialUnlinks? Capture(FileIdentity git, FileIdentity? common,
        Watermark start, ReadBudget budget, Func<long, bool, ReadOnlyMemory<byte>> read,
        Func<UInt128, UInt128, long, bool> confirm, Func<Watermark?> query)
    {
        if (git.Id == 0 || start.First < 0 || start.Next <= start.First) return null;
        budget.Extend();
        long recent = Math.Max(start.First, (start.Next - 2 * PageSize) & ~4095L);
        var result = new InitialUnlinks(git, common);
        if (!Verify(result, recent, start)) return null;

        // A busy volume may have pushed the unlink out of the recent
        // window. Filter only to find an earlier starting point. A new
        // proof still needs every record through the original watermark.
        long from = Math.Max(start.First, (start.Next - budget.BeginHistory()) & ~4095L);
        long oldest = recent;
        if (from < recent && !budget.Expired &&
            new HistoryReader(budget, p => read(p, true)).Replay(ref from, recent,
                Locate, int.MaxValue, filtered: true) && oldest < recent && !budget.Expired)
        {
            var extended = new InitialUnlinks(git, common);
            var previous = result.files.Count == 0 ? start : result.verified;
            if (Verify(extended, oldest, previous) && extended.files.Count != 0) result = extended;
        }
        return result.files.Count == 0 ? null : result;

        bool Eligible(UInt128 child, UInt128 parent, uint reason, uint source, FileAttributes attributes) =>
            reason == 0x80010000 && source == 0 && attributes == FileAttributes.Archive &&
            child != 0 && parent != 0 && child != parent && result.IsParent(parent);

        bool Locate(long usn, UInt128 child, UInt128 parent, uint reason,
            uint source, FileAttributes attributes)
        {
            if (oldest == recent && Eligible(child, parent, reason, source, attributes)) oldest = usn;
            return true;
        }

        bool Verify(InitialUnlinks proof, long position, Watermark previous)
        {
            var files = proof.files;
            if (!new HistoryReader(budget, p => read(p, false)).Replay(ref position,
                start.Next, Collect, int.MaxValue)) return false;
            foreach (var (child, link) in files)
            {
                if (budget.Expired) return false;
                if (!confirm(child, link.Parent, link.Usn)) files.Remove(child);
            }
            if (files.Count == 0) return true;
            if (budget.Expired || query() is not { } mark ||
                !mark.Covers(previous) || budget.Expired ||
                files.Values.Any(link => link.Usn < mark.First))
                return false;
            proof.verified = mark;
            return true;

            bool Collect(long usn, UInt128 child, UInt128 parent, uint reason,
                uint source, FileAttributes attributes)
            {
                files.Remove(child);
                if (Eligible(child, parent, reason, source, attributes))
                    files.Add(child, (parent, usn));
                return true;
            }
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
    // Use Git's resolved directories, including a linked worktree's private one.
    internal static InitialUnlinks? FindInitialUnlinks(RepositoryLayout layout)
    {
        string root = layout.Root;
        if (!OperatingSystem.IsWindows() || GetVolumeFormat(root) != "ReFS") return null;
        try
        {
            using var probe = TryOpen(root);
            if (probe?._cursor is not { } start ||
                FileIdentity.At(layout.GitDir) is not { } git ||
                git.Volume != FileIdentity.Read(probe._volume).Volume)
                return null;
            var common = layout.CommonDir == layout.GitDir
                ? null : FileIdentity.At(layout.CommonDir);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(PageSize);
            try
            {
                return InitialUnlinks.Capture(git, common, start, new(TimeProvider.System),
                    (position, links) => ReadPage(probe._volume, start.Journal, position,
                        buffer.AsSpan(0, PageSize), out int size, links ? 0x10000u : uint.MaxValue)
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
