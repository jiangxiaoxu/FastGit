namespace FastGit;

// Only a verified LFS temporary file can explain an unlink from Git
// metadata. The NTFS history check separately verifies its destination.
internal sealed class LfsSnapshots(string directory, FileIdentity identity, FileIdentity storage)
{
    internal const int Limit = 4096;
    private const uint Create = 0x100, Extend = Create | 0x2,
        Overwrite = Extend | 0x1, Close = 0x80000000, Deleted = Close | 0x200;
    private const uint OldName = 0x1000, NewName = 0x2000,
        Unlinked = NewName | Deleted;
    private readonly Dictionary<UInt128, uint> files = [];
    private HashSet<UInt128>? links;
    private bool invalid;
    private UInt128 destination;

    internal FileIdentity TemporaryDirectory => identity;
    internal int PendingUnlinks { get; private set; }
    internal LfsSnapshots ForProbe() => new(directory, identity, storage);

    internal LfsSnapshots NextBatch()
    {
        if (invalid || files.Count != 0) return ForProbe();
        links?.Clear();
        return this;
    }

    internal void Observe(UInt128 parent, UInt128 file, uint reason,
        FileAttributes attributes, uint source)
    {
        if (invalid) return;
        const uint link = 0x10000;
        if (parent != identity.Id)
        {
            if (file == identity.Id || file == storage.Id)
                invalid = true;
            else if (files.TryGetValue(file, out var state))
            {
                if (source == 0 && attributes == FileAttributes.Archive &&
                    parent != 0 && parent != file &&
                    (destination == 0 || parent == destination) &&
                    (state, reason) is (OldName, NewName) or (NewName, Unlinked))
                {
                    destination = parent;
                    files[file] = reason;
                    if (reason == NewName) PendingUnlinks++;
                }
                else invalid = true;
            }
            // A hard link can precede the first event in tmp.
            else if ((reason & link) != 0)
            {
                (links ??= []).Add(file);
                if (file == 0 || links.Count > Limit) invalid = true;
            }
            return;
        }
        if (file == 0 || file == identity.Id || attributes != FileAttributes.Archive ||
            source != 0 || (reason & link) != 0 || links?.Contains(file) == true ||
            reason == Create && files.Count == Limit)
        {
            invalid = true;
            return;
        }
        files.TryGetValue(file, out uint last);
        if (!((last, reason) switch
        {
            (0, Create) or (Create, Extend) or (Extend, Overwrite) => true,
            (Extend or Overwrite, _) when reason == (last | Close) => true,
            (_, Deleted or OldName) => last == (Extend | Close) || last == (Overwrite | Close),
            _ => false
        }))
        {
            invalid = true;
            return;
        }
        files[file] = reason;
    }

    internal bool IsUnlinkSource(UInt128 source, UInt128 target) =>
        !invalid && source == identity.Id && PendingUnlinks > 0 && target == destination &&
        FileIdentity.At(directory) == identity &&
        FileIdentity.At(Path.GetDirectoryName(directory)!) == storage;
}
