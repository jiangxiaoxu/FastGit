using System.Diagnostics;
using System.Text.Json;

namespace FastGit;

public sealed class ActivityEntryTests
{
    [Fact]
    public void DifferencesAndRefreshReportsAreNotFailures()
    {
        Assert.False(ActivityEntry.IsError(Operation.Diff, 1));
        Assert.False(ActivityEntry.IsError(Operation.PathQuery, 1));
        Assert.False(ActivityEntry.IsError(Operation.Refresh, 1));
        Assert.False(ActivityEntry.IsError(Operation.Refresh,
            Service.WaitForIndex));
        Assert.False(ActivityEntry.IsError(Operation.Status, 0));
        Assert.True(ActivityEntry.IsError(Operation.Status, 1));
        Assert.True(ActivityEntry.IsError(Operation.Diff, 128));
        Assert.True(ActivityEntry.IsError(Operation.PathQuery, 128));
        Assert.True(ActivityEntry.IsError(Operation.Refresh, 128));
    }

    [Fact]
    public void ClientFailuresNeverPersistExceptionDetails()
    {
        const string secret = "private-path";
        Check(new EndOfStreamException(secret), "incomplete response");
        Check(new InvalidDataException(secret), "invalid response");
        Check(new IOException(secret), "client I/O failure");
        Check(new UnauthorizedAccessException(secret), "client access denied");
        Check(new TimeoutException(secret), "client timeout");
        Check(new Exception(secret), "client failure");

        static void Check(Exception error, string reason)
        {
            var entry = ActivityEntry.StatusFailure(
                Stopwatch.GetTimestamp(), error);
            Assert.Equal("error", entry.Kind);
            Assert.Equal("status", entry.Command);
            Assert.Equal(reason, entry.Reason);
            string json = JsonSerializer.Serialize(entry,
                ActivityJson.Default.ActivityEntry);
            Assert.DoesNotContain(secret, json);
        }
    }

    [Theory]
    [InlineData("untracked status changed")]
    [InlineData("legacy FSMonitor setting")]
    [InlineData("object store changed")]
    [InlineData("Too many stat candidates for an incremental refresh.")]
    [InlineData("clean filter requires the original Git invocation")]
    [InlineData("clean filter requires original Git cache settings")]
    [InlineData("idle timeout")]
    [InlineData("USN missing parent")]
    [InlineData("background notification read failed")]
    [InlineData("unresolved worktree link")]
    [InlineData("worktree links changed")]
    [InlineData("worktree changed during query")]
    public void OnlyAcceptsExactReasons(string reason)
    {
        Assert.Equal(reason, ActivityEntry.SafeReason(reason));
        Assert.Equal("other", ActivityEntry.SafeReason(reason + ": private"));
    }

    [Theory]
    [InlineData("Git metadata: private", "Git metadata changed")]
    [InlineData("working tree changed during query: private",
        "worktree changed during query")]
    [InlineData("working tree changed during query: multiple worktree links",
        "multiple worktree links")]
    [InlineData("working tree changed during query: index update",
        "index changed during query")]
    [InlineData("working tree changed during query: 2 worktree events (Modified private)",
        "worktree changed during query")]
    [InlineData("USN parent open failed: 87", "USN parent open failed: 87")]
    [InlineData("USN parent open failed: 87 private", "other")]
    public void RemovesUntrustedDetails(string raw, string expected) =>
        Assert.Equal(expected, ActivityEntry.SafeReason(raw));

    [Theory]
    [InlineData("unmatched deletion")]
    [InlineData("root deletion")]
    [InlineData("mixed deletion")]
    [InlineData("parentless directory")]
    [InlineData("parentless data change")]
    [InlineData("parentless link change")]
    [InlineData("unclassified parentless record")]
    [InlineData("delete in Git metadata")]
    [InlineData("delete history limit")]
    [InlineData("delete history incomplete")]
    [InlineData("delete history window exhausted")]
    [InlineData("delete history mismatch")]
    [InlineData("delete history changed")]
    [InlineData("delete parent in scope")]
    [InlineData("delete parent unavailable")]
    [InlineData("NTFS unlink unavailable")]
    [InlineData("transient unsupported ID")]
    [InlineData("transient mixed edits")]
    [InlineData("transient directory limit")]
    [InlineData("transient deletion unconfirmed")]
    [InlineData("transient input unavailable")]
    [InlineData("transient history mismatch")]
    [InlineData("transient history window")]
    [InlineData("transient time limit")]
    [InlineData("transient suffix changed")]
    public void OnlyFixedDeletionDetailsCanBeReported(string reason)
    {
        Assert.Equal(reason, ActivityEntry.SafeGapDetail(reason));
        Assert.Null(ActivityEntry.SafeGapDetail(reason + ": private"));
    }
}
