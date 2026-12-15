using System.Globalization;

namespace FastGit;

// The default LFS store is shared by linked worktrees. A read by another
// daemon leaves the same evidence as stock Git. Verify each temporary
// name and each journal ID independently, even if the filters overlap.
internal sealed class LfsSnapshots(string directory, FileIdentity identity, FileIdentity storage)
{
    internal const int Limit = 4096;
    private const string Prefix = "lfs/tmp/";
    private const uint Create = 0x100, Extend = Create | 0x2,
        Overwrite = Extend | 0x1, Close = 0x80000000, Deleted = Close | 0x200;
    private const uint OldName = 0x1000, NewName = 0x2000,
        Unlinked = NewName | Deleted;
    private readonly Dictionary<uint, int> names = [];
    private readonly Dictionary<UInt128, uint> files = [];
    private HashSet<UInt128>? links;
    private int checking, removed, deleted, timestamps;
    private bool storageTimestamp, storageChild;
    private int unlinks;
    private UInt128 destination;
    private string? journalIssue;

    internal static bool IsDetail(string? value) => value is
        "storage location" or "unverified storage" or "object store" or
        "storage change" or "temporary directory" or "temporary name" or
        "temporary file limit" or "temporary notifications" or
        "temporary journal" or "temporary link" or "link evidence limit" or
        "incomplete temporary file" or "unfinished check" or "lost notifications";

    internal bool Active => checking != 0 || names.Count != 0 || files.Count != 0 ||
        timestamps != 0 || storageTimestamp || storageChild || journalIssue != null;

    // The scan worker may still be updating this batch. Only share
    // the original path and directory identities with a journal preview.
    internal LfsSnapshots ForProbe() => new(directory, identity, storage);
    internal FileIdentity TemporaryDirectory => identity;
    internal int PendingUnlinks => unlinks;

    internal LfsSnapshots NextBatch()
    {
        if (Active) return new(directory, identity, storage);
        links?.Clear();
        return this;
    }

    // Git can decide that a path needs no filter at all. A successful
    // status need not create a file. An interrupted check cannot renew.
    internal void BeginCheck() => checking++;
    internal void EndCheck() => checking--;

    internal string? ObservePath(string path, ChangeKind kind)
    {
        // On NTFS the first lookup of tmp can deliver a delayed
        // timestamp for lfs itself. Verify both original directories.
        if (path == "lfs")
        {
            if (kind != ChangeKind.Modified || storageTimestamp)
                return "storage change";
            storageTimestamp = true;
            return null;
        }
        if (path == "lfs/tmp")
        {
            if (kind != ChangeKind.Modified) return "temporary directory";
            timestamps++;
            return null;
        }
        if (!path.StartsWith(Prefix, StringComparison.Ordinal))
            return path == "lfs/objects" || path.StartsWith("lfs/objects/", StringComparison.Ordinal)
                ? "object store" : "storage change";

        // Go's CreateTemp appends a canonical decimal uint32. Parse
        // every event so two spellings cannot stand for the same name.
        var suffix = path.AsSpan(Prefix.Length);
        if (suffix is ['0', _, ..] || suffix.ContainsAnyExceptInRange('0', '9') ||
            !uint.TryParse(suffix, NumberStyles.None,
                CultureInfo.InvariantCulture, out uint name))
            return "temporary name";
        if (kind == ChangeKind.Added)
        {
            if (names.Count == Limit) return "temporary file limit";
            return names.TryAdd(name, 0) ? null : "temporary notifications";
        }
        if (!names.TryGetValue(name, out int writes) || writes < 0)
            return "temporary notifications";
        if (kind == ChangeKind.Modified && writes < 2)
            names[name] = writes + 1;
        else if (kind == ChangeKind.Removed && writes > 0)
        {
            names[name] = -1;
            removed++;
        }
        else return "temporary notifications";
        return null;
    }

    // USN omits names. Each new file must close, then disappear by its
    // original ID. ReFS can log an overwrite after extending the clone.
    internal void Observe(UInt128 parent, UInt128 file, uint reason,
        FileAttributes attributes, uint source)
    {
        if (journalIssue != null) return;
        const uint link = 0x10000;
        if (parent != identity.Id)
        {
            // A sibling blocks renewal without revoking a separately
            // verified unlink from tmp, even for a shared worktree.
            if (parent == storage.Id) storageChild = true;
            if (file == identity.Id) journalIssue = "temporary directory";
            else if (file == storage.Id) journalIssue = "storage change";
            else if (files.TryGetValue(file, out var state))
            {
                // A rename alone never proves a deletion. Wait for
                // JournalFence to verify every file at this destination.
                if (source == 0 && attributes == FileAttributes.Archive &&
                    parent != 0 && parent != file &&
                    (destination == 0 || parent == destination) &&
                    (state, reason) is (OldName, NewName) or (NewName, Unlinked))
                {
                    destination = parent;
                    files[file] = reason;
                    if (reason == NewName) unlinks++;
                }
                else journalIssue = (reason & link) != 0 ? "temporary link" : "temporary journal";
            }
            // An unrelated link can precede the first event in tmp.
            // Keep one extra ID to detect overflow, even on a busy volume.
            else if ((reason & link) != 0 && links is not { Count: > Limit })
                (links ??= []).Add(file);
            return;
        }
        if (file == 0 || file == identity.Id || attributes != FileAttributes.Archive ||
            source != 0)
        {
            journalIssue = "temporary journal";
            return;
        }
        if ((reason & link) != 0 || links?.Contains(file) == true)
        {
            journalIssue = "temporary link";
            return;
        }
        if (reason == Create && files.Count == Limit)
        {
            journalIssue = "temporary file limit";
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
            journalIssue = "temporary journal";
            return;
        }
        files[file] = reason;
        if (reason == Deleted) deleted++;
    }

    private bool SameStorage() => FileIdentity.At(Path.GetDirectoryName(directory)!) == storage;

    internal bool IsUnlinkSource(UInt128 source, UInt128 target) =>
        source == identity.Id && unlinks > 0 && target == destination &&
        journalIssue == null && FileIdentity.At(directory) == identity && SameStorage();

    internal void ConfirmUnlinks(UInt128 target)
    {
        if (target != destination) return;
        deleted += unlinks;
        unlinks = 0;
    }

    internal string? Check()
    {
        if (journalIssue != null) return journalIssue;
        if (storageChild || storageTimestamp && !SameStorage())
            return "storage change";
        if (unlinks != 0) return "temporary journal";
        if (checking != 0) return "unfinished check";
        if (names.Count != removed || files.Count != deleted || removed != deleted)
            return "incomplete temporary file";
        if (removed != 0)
        {
            if (links is { Count: > Limit }) return "link evidence limit";
            if (links?.Contains(0) == true) return "temporary link";
        }
        // ReFS can report a final directory timestamp after the last
        // child was already verified. The journal must show no change
        // to the directory itself, and its physical identity must match.
        if (timestamps > 2 * Math.Max(1, removed) ||
            FileIdentity.At(directory) != identity)
            return "temporary directory";
        return null;
    }
}
