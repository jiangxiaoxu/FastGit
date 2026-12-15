using System.Globalization;

namespace FastGit;

// Both stock Git and our per-path checks can create disposable LFS
// snapshots. Match one complete batch, never mixing the two kinds of
// names. Object publication or a partial deletion still blocks renewal.
internal sealed class LfsSnapshots(string directory, FileIdentity identity)
{
    private const int Limit = 64;
    private const string Prefix = "lfs/tmp/";
    private const uint Create = 0x100, Extend = Create | 0x2,
        Overwrite = Extend | 0x1, Close = 0x80000000, Deleted = Close | 0x200;
    private readonly List<string> expected = [];
    private readonly HashSet<UInt128> files = [];
    private HashSet<UInt128>? links;
    private HashSet<uint>? names;
    private string? current;
    private int requested, removed, writes, timestamps;
    private UInt128 child;
    private uint last;
    private bool invalid;

    private int FileLimit => requested == 0 ? Limit : expected.Count;
    internal bool Active => requested != 0 || files.Count != 0 ||
        current != null || removed != 0 || invalid;

    internal LfsSnapshots NextBatch()
    {
        if (Active) return new(directory, identity);
        links?.Clear();
        return this;
    }

    internal string? NextToken()
    {
        if (requested == Limit) return null;
        requested++;
        return Guid.NewGuid().ToString("N");
    }

    internal void Completed(string token) => expected.Add(token);

    // Status runs the filters serially. Stock Git LFS uses Go's decimal
    // CreateTemp name. Never treat an unfinished marked check as stock.
    internal bool Accept(string path, ChangeKind kind)
    {
        if (path == "lfs/tmp")
            return kind == ChangeKind.Modified &&
                ++timestamps <= 2 * (removed + (current == null ? 0 : 1));
        if (kind == ChangeKind.Added)
        {
            if (current != null || removed >= FileLimit) return false;
            string prefix = requested == 0 ? Prefix :
                Prefix + "fastgit-" + expected[removed] + "-";
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
            var suffix = path.AsSpan(prefix.Length);
            if (suffix is ['0', _, ..] || suffix.ContainsAnyExceptInRange('0', '9') ||
                !uint.TryParse(suffix, NumberStyles.None,
                    CultureInfo.InvariantCulture, out uint name) ||
                requested == 0 && !(names ??= []).Add(name))
                return false;
            current = path;
            writes = 0;
            return true;
        }
        if (current != path) return false;
        if (kind == ChangeKind.Modified) return ++writes <= 2;
        if (kind != ChangeKind.Removed || writes == 0) return false;
        removed++;
        current = null;
        return true;
    }

    // USN omits names. Each new file must close, then disappear by its
    // original ID. ReFS can log an overwrite after extending the clone.
    internal void Observe(UInt128 parent, UInt128 file, uint reason, FileAttributes attributes)
    {
        if (invalid) return;
        if (parent != identity.Id)
        {
            if (file == identity.Id || files.Contains(file)) invalid = true;
            // A link change elsewhere on the volume can precede the
            // first record in tmp. Keep one extra ID to detect overflow.
            else if ((reason & 0x10000) != 0 && links is not { Count: > Limit })
                (links ??= []).Add(file);
            return;
        }
        if (file == 0 || file == identity.Id || attributes != FileAttributes.Archive)
        {
            invalid = true;
            return;
        }
        if (last == 0) child = file;
        if (file != child || !((last, reason) switch
        {
            (0, Create) => files.Count < FileLimit && files.Add(file),
            (Create, Extend) or (Extend, Overwrite) => true,
            (Extend or Overwrite, _) when reason == (last | Close) => true,
            (_, Deleted) => last == (Extend | Close) || last == (Overwrite | Close),
            _ => false
        })) invalid = true;
        last = reason == Deleted ? 0 : reason;
    }

    internal bool Confirmed() =>
        !invalid && last == 0 && current == null && removed != 0 &&
        files.Count == removed && requested == expected.Count &&
        (requested == 0 || removed == requested) &&
        (links == null || links.Count <= Limit && !links.Contains(0) &&
            !links.Overlaps(files)) &&
        FileIdentity.At(directory) == identity;
}
