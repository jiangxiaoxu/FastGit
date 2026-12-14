using System.Globalization;

namespace FastGit;

// A filter can take a temporary snapshot even on a read-only status.
// Only match our own successful per-path checks in this drain. A new
// LFS object, an unmatched name or a rename still blocks renewal.
internal sealed class LfsSnapshots(string directory, FileIdentity identity)
{
    private const string Prefix = "lfs/tmp/fastgit-";
    private const uint Create = 0x100, Extend = Create | 0x2,
        Overwrite = Extend | 0x1, Close = 0x80000000, Deleted = Close | 0x200;
    private readonly List<string> expected = [];
    private readonly HashSet<UInt128> files = [];
    private string? current;
    private int removed, writes, timestamps;
    private UInt128 child;
    private uint last;
    private bool invalid;

    internal string? NextToken() =>
        expected.Count < 64 ? Guid.NewGuid().ToString("N") : null;

    internal void Completed(string token) => expected.Add(token);

    // Status runs the filters serially. Require the exact random prefix
    // supplied to each process and Go's decimal CreateTemp suffix.
    internal bool Accept(string path, ChangeKind kind)
    {
        if (path == "lfs/tmp")
            return kind == ChangeKind.Modified &&
                (current != null || removed != 0) &&
                ++timestamps <= 2 * expected.Count;
        if (kind == ChangeKind.Added)
        {
            if (current != null || removed >= expected.Count) return false;
            string prefix = Prefix + expected[removed] + "-";
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
            var suffix = path.AsSpan(prefix.Length);
            if (suffix is ['0', _, ..] || suffix.ContainsAnyExceptInRange('0', '9') ||
                !uint.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out _))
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
            (0, Create) => files.Count < expected.Count && files.Add(file),
            (Create, Extend) or (Extend, Overwrite) => true,
            (Extend or Overwrite, _) when reason == (last | Close) => true,
            (_, Deleted) => last == (Extend | Close) || last == (Overwrite | Close),
            _ => false
        })) invalid = true;
        last = reason == Deleted ? 0 : reason;
    }

    internal bool Confirmed() =>
        !invalid && last == 0 && current == null && expected.Count != 0 &&
        removed == expected.Count && files.Count == expected.Count &&
        FileIdentity.At(directory) == identity;
}
