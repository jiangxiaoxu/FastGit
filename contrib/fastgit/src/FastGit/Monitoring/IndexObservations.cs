using static FastGit.JournalFence;

namespace FastGit;

// A live, single-link index has a stronger starting point than its
// creation record. Follow that exact ID through every subsequent drain.
// The active reader still delivers all file and directory changes.
internal sealed class IndexObservations(ulong volume, Watermark start)
{
    private readonly record struct File(UInt128 Parent, long Since,
        long Unlink = -1, long Terminal = -1);

    private readonly Dictionary<UInt128, File> files = [];
    private readonly Dictionary<UInt128, int> parents = [];
    private Watermark cursor = start;
    internal ulong Volume => volume;
    internal bool Refresh { get; private set; }

    internal void Remember(FileIdentity directory, FileIdentity index, Watermark sample)
    {
        if (directory.Volume != volume || index.Volume != volume || directory.Id == 0 ||
            index.Id == 0 || directory == index || !sample.Covers(cursor) ||
            files.ContainsKey(directory.Id) || parents.ContainsKey(index.Id)) return;
        if (files.Count == files.Capacity &&
            !ReadBudget.CanGrow((long)files.Count * 2 * 128)) return;
        Forget(index.Id);
        files.Add(index.Id, new(directory.Id, sample.Next));
        parents[directory.Id] = parents.GetValueOrDefault(directory.Id) + 1;
    }

    // A short probe may decline after processing a link loss. Leave the
    // original evidence intact for the full reader in that case.
    internal IndexObservations Copy()
    {
        var copy = new IndexObservations(volume, cursor) { Refresh = Refresh };
        foreach (var entry in files) copy.files.Add(entry.Key, entry.Value);
        foreach (var entry in parents) copy.parents.Add(entry.Key, entry.Value);
        return copy;
    }

    internal void Observe(long usn, UInt128 child, UInt128 parent, uint reason,
        uint source, FileAttributes attributes, bool valid)
    {
        const uint create = 0x100, delete = 0x200, rename = 0x3000,
            link = 0x10000, reparse = 0x100000, close = 0x80000000;
        if (files.Count == 0) return;
        bool directory = (attributes & FileAttributes.Directory) != 0;
        if (!valid || directory && (reason & (rename | reparse)) != 0 ||
            files.ContainsKey(parent) ||
            parents.ContainsKey(child) && (!directory || (reason & (create | delete | link)) != 0))
        {
            // An ancestor may have moved. The next sample has to start
            // from the new physical location, never from an old hint.
            files.Clear();
            parents.Clear();
            Refresh = true;
            return;
        }
        if (!files.TryGetValue(child, out var file)) return;
        if (usn >= file.Since && source == 0 && attributes == FileAttributes.Archive &&
            file.Terminal < 0)
        {
            // With only one live name at the sample, any extra link,
            // rename, write or reuse contradicts this explanation.
            if (file.Unlink < 0 && parent == file.Parent && reason == (link | close))
            {
                files[child] = file with { Unlink = usn };
                return;
            }
            if (file.Unlink >= 0 && usn > file.Unlink && parent == 0 && reason == (delete | close))
            {
                files[child] = file with { Terminal = usn };
                return;
            }
        }
        Forget(child);
    }

    internal bool Advance(Watermark before, Watermark after)
    {
        if (before.Journal != cursor.Journal || before.Next != cursor.Next ||
            !after.Covers(before)) return false;
        if (after.First > cursor.First)
            foreach (var (id, file) in files)
                if (file.Unlink >= 0 && file.Unlink < after.First) Forget(id);
        cursor = after;
        return true;
    }

    internal bool Closed(UInt128 id, long terminal, Watermark end, out UInt128 parent,
        out long unlink)
    {
        parent = 0;
        unlink = -1;
        if (end != cursor || !files.TryGetValue(id, out var file) ||
            file.Terminal != terminal || terminal >= end.Next ||
            file.Unlink < end.First || file.Unlink >= terminal)
            return false;
        parent = file.Parent;
        unlink = file.Unlink;
        return true;
    }

    internal void Forget(UInt128 id)
    {
        if (files.Remove(id, out var file) && --parents[file.Parent] == 0)
            parents.Remove(file.Parent);
    }

    internal void Refreshed() => Refresh = false;
}
