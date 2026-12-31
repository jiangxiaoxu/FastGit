using System.Text.Json;

namespace FastGit;

public sealed class ActivityEntryTests
{
    [Fact]
    public void ForegroundEntriesDistinguishTheLoggingProcessFromTheClient()
    {
        var entry = new ActivityEntry("foreground", "status", 500, "slow command")
        {
            ClientPid = 42, ClientSessionId = 0
        };
        var json = JsonSerializer.SerializeToElement(entry, ActivityJson.Default.ActivityEntry);
        Assert.Equal(Environment.ProcessId, json.GetProperty("pid").GetInt32());
        if (Service.SessionId is { } session)
            Assert.Equal(session, json.GetProperty("sessionId").GetInt32());
        else
            Assert.False(json.TryGetProperty("sessionId", out _));
        Assert.Equal(0, json.GetProperty("clientSessionId").GetInt32());
    }

    [Theory]
    [InlineData("cache", "tracked", "cold fill")]
    [InlineData("cache", "directory", "partial fill")]
    [InlineData("cache", "index", "stale fill")]
    [InlineData("cache", "tracked", "slow request")]
    [InlineData("invalidate", "index", "index update")]
    [InlineData("reject", "publish", "stale fill")]
    [InlineData("bypass", "watch", "journal unavailable")]
    [InlineData("gap", "watch", "USN missing parent")]
    [InlineData("lock", "add", "index lock timeout")]
    [InlineData("lock", "lock", "stale lock preserved")]
    public void EventsIdentifyDataRequestsAndWriters(string kind, string command, string reason)
    {
        var entry = new ActivityEntry(kind, command, 12.25, reason)
        {
            ClientPid = 42, Journal = true, IndexEntries = 100
        };
        var json = JsonSerializer.SerializeToElement(entry, ActivityJson.Default.ActivityEntry);
        Assert.Equal(kind, json.GetProperty("kind").GetString());
        Assert.Equal(command, json.GetProperty("command").GetString());
        Assert.Equal(reason, json.GetProperty("reason").GetString());
        Assert.Equal(42, json.GetProperty("clientPid").GetInt32());
        Assert.Equal(100, json.GetProperty("indexEntries").GetInt32());
        Assert.Equal(12.25, json.GetProperty("elapsedMs").GetDouble());
        Assert.True(json.GetProperty("journal").GetBoolean());
        Assert.False(json.TryGetProperty("gap", out _));
        Assert.False(json.TryGetProperty("context", out _));
        Assert.False(json.TryGetProperty("generation", out _));
        Assert.False(json.TryGetProperty("queueDrops", out _));
    }

    [Fact]
    public void InvalidationRecordsBatchCountsAndKnownZeros()
    {
        var entry = new ActivityEntry("invalidate", "watch", 0, "worktree change")
        {
            Generation = 4294967296, ChangedPaths = 5, InvalidatedEntries = 3,
            DirtyViews = 2, DroppedViews = 0, QueueDrops = 4294967297
        };
        var json = JsonSerializer.SerializeToElement(entry, ActivityJson.Default.ActivityEntry);
        Assert.Equal(4294967296, json.GetProperty("generation").GetInt64());
        Assert.Equal(5, json.GetProperty("changedPaths").GetInt32());
        Assert.Equal(3, json.GetProperty("invalidatedEntries").GetInt32());
        Assert.Equal(2, json.GetProperty("dirtyViews").GetInt32());
        Assert.Equal(0, json.GetProperty("droppedViews").GetInt32());
        Assert.Equal(4294967297, json.GetProperty("queueDrops").GetInt64());
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("gap")]
    [InlineData("lock")]
    [InlineData("invalidate")]
    [InlineData("reject")]
    [InlineData("bypass")]
    [InlineData("rebuild")]
    [InlineData("service")]
    [InlineData("private-kind")]
    public void UntrustedNamesAndDetailsNeverReachTheLog(string kind)
    {
        var entry = new ActivityEntry(kind, "private-path", 1, "cold fill: private")
        {
            Gap = "USN parent open failed: 87 private",
            GapDetail = "delete parent in scope: private",
            TriggerKind = "tracked private", TriggerPlan = "private", TriggerCommand = "diff private",
            ServiceDetail = "stop private", ForegroundRejectReason = "capacity private",
            BoundaryDetail = "gone private", DeleteStage = "link verified private"
        };
        string json = JsonSerializer.Serialize(entry, ActivityJson.Default.ActivityEntry);
        Assert.DoesNotContain("private", json);
        Assert.Equal("other", entry.Command);
        Assert.Equal("other", entry.Reason);
        Assert.Equal("other", entry.Gap);
        Assert.Null(entry.GapDetail);
        Assert.Null(entry.ForegroundRejectReason);
        Assert.Null(entry.BoundaryDetail);
        Assert.Null(entry.DeleteStage);
        Assert.Null(ActivityEntry.SafePrefetchStage("borrow private"));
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
    [InlineData("cold fill")]
    [InlineData("partial fill")]
    [InlineData("stale fill")]
    [InlineData("slow request")]
    [InlineData("worktree change")]
    [InlineData("index update")]
    [InlineData("journal unavailable")]
    [InlineData("preload rejected")]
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
    [InlineData("delete history directory rename")]
    [InlineData("delete history parent changed")]
    [InlineData("delete history empty unlink")]
    [InlineData("delete history changed")]
    [InlineData("delete parent in scope")]
    [InlineData("delete parent unavailable")]
    [InlineData("NTFS unlink unavailable")]
    [InlineData("transient unsupported ID")]
    [InlineData("transient mixed edits")]
    [InlineData("transient missing link close")]
    [InlineData("transient link change")]
    [InlineData("transient directory move")]
    [InlineData("transient unsafe directory")]
    [InlineData("transient capture")]
    [InlineData("transient boundary")]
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
