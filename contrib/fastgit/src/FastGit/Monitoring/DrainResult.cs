namespace FastGit;

internal enum DrainOutcome : byte { Complete, Deferred, Lost }

internal enum GapReason : byte
{
    JournalDiscontinuity, ReadFailed, ParentLimit, MissingParent, InvalidPage,
    TimeLimit, ParentOpenFailed, ParentPathUnavailable, DeletedDirectory,
    DirectoryIdentityChanged, UnmatchedNotifications,
    WatcherOverflow, InvalidNotification, WatcherByteLimit, WatcherBatchLimit
}

// Only a short probe may leave an unconsumed interval for a full read.
// A timeout alongside contradictory evidence is still a monitoring gap.
internal readonly struct DrainResult
{
    internal DrainOutcome Outcome { get; }
    internal GapReason? Gap { get; }
    internal GapDetailCode? Detail { get; }
    internal int Error { get; }

    private DrainResult(DrainOutcome outcome, GapReason? gap = null,
        GapDetailCode? detail = null, int error = 0) =>
        (Outcome, Gap, Detail, Error) = (outcome, gap, detail, error);

    internal static DrainResult Complete => default;
    internal static DrainResult Deferred => new(DrainOutcome.Deferred);
    internal static DrainResult Lost(GapReason gap, GapDetailCode? detail = null, int error = 0) =>
        new(DrainOutcome.Lost, gap, detail, error);

    internal DrainResult ForProbe() => (Gap, Detail, Error) switch
    {
        (GapReason.TimeLimit, null, _) or
        (GapReason.MissingParent, GapDetailCode.DeleteHistoryTimeLimit, _) or
        (GapReason.ParentOpenFailed, GapDetailCode.TransientTimeLimit, 87) => Deferred,
        _ => this
    };

    internal bool RetryLater => Gap is GapReason.TimeLimit or GapReason.ParentLimit ||
        Gap == GapReason.ParentOpenFailed && Error == 5;
}

internal static class GapReasons
{
    internal static string Text(this GapReason reason, int error = 0) => reason switch
    {
        GapReason.JournalDiscontinuity => "USN journal discontinuity",
        GapReason.ReadFailed => "USN read failed",
        GapReason.ParentLimit => "USN parent limit",
        GapReason.MissingParent => "USN missing parent",
        GapReason.InvalidPage => "USN invalid page",
        GapReason.TimeLimit => "USN time limit",
        GapReason.ParentOpenFailed => $"USN parent open failed: {error}",
        GapReason.ParentPathUnavailable => "USN parent path unavailable",
        GapReason.DeletedDirectory => JournalFence.DeletedDirectory,
        GapReason.DirectoryIdentityChanged => "directory identity changed",
        GapReason.UnmatchedNotifications => "USN directory without matching notifications",
        GapReason.WatcherOverflow => "watcher overflow",
        GapReason.InvalidNotification => "invalid notification",
        GapReason.WatcherByteLimit => "watcher byte limit",
        GapReason.WatcherBatchLimit => "watcher batch limit",
        _ => "other"
    };
}
