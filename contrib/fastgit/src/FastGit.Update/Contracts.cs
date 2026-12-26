namespace FastGit.Update;

// Paths and package entry names are fixed, slash-separated paths relative
// to the installation and ZIP root respectively. A link follows its source.
internal sealed record UpdateFile(string Path, string Entry, string OldHash,
    string NewHash, string? LinkTo = null);

internal sealed record UpdatePlan(string PreviousVersion, string NewVersion,
    UpdateFile[] Files);

internal sealed record UpdateResult(bool Changed, int PendingCleanup, string? DaemonWarning = null,
    string? UsnMessage = null, bool UsnRequiredFailed = false);
