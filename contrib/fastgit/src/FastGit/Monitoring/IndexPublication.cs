namespace FastGit;

// One stat refresh spans two validation drains and the drain after
// rename. Both watches of a linked Git directory report the same write.
// This proof only affects renewal, never permission to commit.
internal sealed class IndexPublication(FileIdentity directory,
    FileIdentity previous, string? linked)
{
    private struct Notifications
    {
        private enum Phase
        {
            Start, Created, Written, Removed, Moved, Renamed,
            Unlinked, Modified, Replaced, Invalid
        }

        private Phase phase;
        private bool createdParent, publishedParent;
        public readonly bool Complete =>
            phase is Phase.Renamed or Phase.Modified or Phase.Replaced;

        public bool Accept(ReadOnlySpan<char> path, ChangeKind kind,
            bool publishing)
        {
            if (path.IsEmpty)
            {
                // The parent timestamp can follow creation and rename.
                ref bool seen = ref (publishing ? ref publishedParent :
                    ref createdParent);
                if (seen || kind != ChangeKind.Modified ||
                    (publishing ? !Complete : phase != Phase.Created))
                    return false;
                seen = true;
                return true;
            }
            if (path is not ("index" or "index.lock")) return false;
            phase = (phase, path is "index.lock", kind, publishing) switch
            {
                (Phase.Start, true, ChangeKind.Added, false) => Phase.Created,
                (Phase.Created, true, ChangeKind.Modified, false) => Phase.Written,
                // NTFS removes the old index and reports a rename pair.
                (Phase.Written, false, ChangeKind.Removed, true) => Phase.Removed,
                (Phase.Removed, true, ChangeKind.RenamedFrom, true) => Phase.Moved,
                (Phase.Moved, false, ChangeKind.RenamedTo, true) => Phase.Renamed,
                // ReFS reports a removed lock and a modified index.
                (Phase.Written, true, ChangeKind.Removed, true) => Phase.Unlinked,
                (Phase.Unlinked, false, ChangeKind.Modified, true) => Phase.Modified,
                (Phase.Modified, false, ChangeKind.Modified, true) => Phase.Replaced,
                _ => Phase.Invalid
            };
            return phase != Phase.Invalid;
        }
    }

    private Notifications git, shared;
    private UInt128 created;
    private int position;

    public bool Accept(string path, ChangeKind kind, bool publishing, bool common)
    {
        if (!common) return git.Accept(path, kind, publishing);
        if (linked == null) return false;
        if (path == linked) return shared.Accept("", kind, publishing);
        return path.Length > linked.Length + 1 && path[linked.Length] == '/' &&
            path.StartsWith(linked, StringComparison.Ordinal) &&
            shared.Accept(path.AsSpan(linked.Length + 1), kind, publishing);
    }

    // Both filesystems log CREATE, EXTEND, deletion of the old file,
    // both names of the rename and CLOSE. A sibling under the same USN
    // parent must not be hidden by an otherwise matching notification.
    private const uint Create = 0x100, Extend = 0x2, Delete = 0x200,
        OldName = 0x1000, NewName = 0x2000, Close = 0x80000000;
    private static ReadOnlySpan<uint> Reasons =>
    [
        Create, Create | Extend, Delete | Close, Create | Extend | OldName,
        Create | Extend | NewName, Create | Extend | NewName | Close
    ];

    public void Observe(UInt128 parent, UInt128 child, uint reason)
    {
        if (child == directory.Id) position = -1;
        if (parent != directory.Id || position < 0) return;
        if (position == 0) created = child;
        if (position >= Reasons.Length || Reasons[position] != reason ||
            child == 0 || child != ((reason & Delete) != 0 ? previous.Id : created))
            position = -1;
        else
            position++;
    }

    public bool Confirmed(PublishedIndex published) =>
        git.Complete && (linked == null || shared.Complete) &&
        position == Reasons.Length && published.Previous == previous &&
        previous.Volume == directory.Volume && previous.Id != created &&
        published.Identity == new FileIdentity(directory.Volume, created);
}
