using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using static FastGit.ForegroundSamples;

namespace FastGit;

public sealed class ForegroundSamplesTests
{
    private const long Job = 1_780_000_000_000_000;

    [Fact]
    public void NativeActivityLayoutPreservesTimingsAndMeasuredZerosOnRecovery()
    {
        if (!OperatingSystem.IsWindows()) return;
        // struct fastgit_command_activity in compat/win32/fastgit.c
        Assert.Equal(256, Marshal.SizeOf<CommandActivity>());
        Span<byte> bytes = stackalloc byte[256];
        ReadOnlySpan<ulong> times = [12_345_678_900, 5_000_123_000, 123_000];
        ReadOnlySpan<int> counts = [7, 0, 3, 4, 5, 1];
        MemoryMarshal.AsBytes(times).CopyTo(bytes);
        MemoryMarshal.AsBytes(counts).CopyTo(bytes[24..]);
        new FillTiming(1_000_000, 700_000, FillMode.Partial,
            FillFlags.Prepare | FillFlags.Walk | FillFlags.Hooks | FillFlags.Prefetch,
            PathspecItems: 1, Checked: 99, Reused: 18, ReusedChecks: 12, Prefetched: 3,
            Query: FillQuery.Present | FillQuery.Listing | FillQuery.Glob,
            Fallback: FillFallback.Pathspec, PrepareNs: 100_000,
            PrefetchCandidates: 8, PrefetchPlanned: 6, PrefetchAttempted: 4,
            PrefetchAccepted: 3, PrefetchSkipped: 2, PrefetchCovered: 5,
            PrefetchScopes: 3, PrefetchInvalidated: 1, PrefetchStage: 1).Write(bytes[48..]);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[240..], 1_234_567);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[248..], 3);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[252..], 2);

        var entries = new List<ActivityEntry>();
        using var inbox = Open(Guid.NewGuid().ToString("N"), create: true, log: entries.Add)!;
        inbox.SetJob(Tag.Job(Job, Environment.ProcessId, "cold cache"));
        inbox.Post(inbox.Current() with { Phase = Phase.Recovery }, "status", 7,
            MemoryMarshal.Read<CommandActivity>(bytes));
        inbox.Drain();
        var row = Assert.Single(entries);
        Assert.Equal("foreground", row.Kind);
        Assert.Equal("after rebuild", row.Reason);
        Assert.Equal(Job, row.RebuildId);
        Assert.Equal(12_345.679, row.ElapsedMs);
        Assert.Equal(5_000.123, row.CacheBeginMs);
        Assert.Equal(0.123, row.CachePublishMs);
        Assert.Equal(7, row.IndexEntries);
        Assert.Equal(7, row.TrackedHits);
        Assert.Equal(0, row.TrackedChecked);
        Assert.Equal(3, row.PreloadLstat);
        Assert.Equal(1.235, row.PreloadMs);
        Assert.Equal("mixed", row.PreloadRoute);
        Assert.Equal(2, row.LimitedScans);
        Assert.Equal(4, row.RefreshLstat);
        Assert.Equal(5, row.DirectoriesVisited);
        Assert.True(row.DirectoryHit);
        Assert.Equal("status", row.Command);
        Assert.Equal("ls-files", row.DirectoryQuery);
        Assert.Equal("all", row.DirectoryDisplay);
        Assert.Equal("pathspec", row.DirectoryFallback);
        Assert.Equal("glob", row.PathspecKind);
        Assert.False(row.DirectoryWritable);
        Assert.Equal(18, row.DirectoriesReused);
        Assert.Equal(12, row.ChecksReused);
        Assert.Equal(0.1, row.DirectoryPrepareMs);
        Assert.Equal(0, row.DirectoryPrefetchMs);
        Assert.Equal(3, row.Prefetched);
        Assert.Equal(0, row.PrefetchUnused);
        Assert.Equal(8, row.PrefetchCandidates);
        Assert.Equal(4, row.PrefetchAttempted);
        Assert.Equal(2, row.PrefetchSkipped);
        Assert.Equal(0, row.PrefetchExpired);
        Assert.Equal(0, row.PrefetchRechecked);
        Assert.Equal("read", row.PrefetchStage);
        Assert.Equal(0.7, row.DirectoryWalkMs);
        Assert.Equal(0, row.DirectoryHooksMs);
        Assert.Null(row.DirectoryEncodeMs);
        Assert.Null(row.GitMs);
        Assert.Null(row.FastGitMs);
        string line = JsonSerializer.Serialize(row, ActivityJson.Default.ActivityEntry);
        Assert.Equal(line + "\n", LogCommand.Format([line], LogFormat.JsonLines).Utf8);
    }

    [Fact]
    public void BypassedQueryClassifiesTheFallbackWithoutZeroFillingTheWalk()
    {
        if (!OperatingSystem.IsWindows()) return;
        var entries = new List<ActivityEntry>();
        using var inbox = Open(Guid.NewGuid().ToString("N"), create: true, log: entries.Add)!;
        var data = new CommandActivity
        {
            ElapsedNs = 501_000_000, DirectoriesVisited = 17, DirectoryHit = -1,
            Directory = new(0, 0, Query: FillQuery.Present | FillQuery.Ignored | FillQuery.Matching,
                Fallback: FillFallback.Rebuild)
        };
        inbox.Post(Tag.Job(Job, 42, "cold cache"), "status", 11, data);
        inbox.Drain();
        var row = Assert.Single(entries);
        Assert.Equal("rebuild in progress", row.Reason);
        Assert.Equal("status", row.DirectoryQuery);
        Assert.Equal("matching", row.DirectoryDisplay);
        Assert.Equal("rebuild", row.DirectoryFallback);
        Assert.Equal("none", row.PathspecKind);
        Assert.Equal(0, row.PathspecItems);
        Assert.Equal(17, row.DirectoriesVisited);
        Assert.Null(row.DirectoryRestore);
        Assert.Null(row.DirectoriesReused);
        Assert.Null(row.Preloaded);
        Assert.Null(row.DirectoryPrepareMs);
        Assert.Null(row.DirectoryWalkMs);
        Assert.Null(row.DirectoryHit);
    }

    [Fact]
    public void StartupAndShutdownDrainTheJobCapturedByEachClient()
    {
        if (!OperatingSystem.IsWindows()) return;
        string name = Guid.NewGuid().ToString("N");
        var entries = new List<ActivityEntry>();
        using var client = Open(name, create: true)!;
        int pid = Environment.ProcessId;
        client.SetJob(Tag.Job(IdAt(DateTime.UnixEpoch.AddTicks(Job * 10 + 9)), pid, "cold start"));
        var before = DateTime.UtcNow;
        client.Post(client.Current() with { Phase = Phase.Trigger }, "status", 10, default);
        var after = DateTime.UtcNow;
        using (var listener = Open(name, log: entries.Add)!)
        {
            listener.SetJob(Tag.Job(Job + 1, pid + 1, "monitoring gap"));
            listener.Drain();
            var trigger = Assert.Single(entries);
            Assert.Equal("rebuild trigger", trigger.Reason);
            Assert.Equal(pid, trigger.ClientPid);
            Assert.Equal(pid, trigger.TriggerPid);
            Assert.Equal(Job, trigger.RebuildId);
            Assert.Equal("cold start", trigger.Trigger);
            Assert.InRange(trigger.TimeUtc, before, after);
            entries.Clear();

            var pending = client.Current();
            listener.SetJob(Tag.Job(Job + 2, 0, "manual"));
            client.Post(pending, "diff", 11, default);
            Assert.True(listener.Signal!.WaitOne(0));
        }
        var during = Assert.Single(entries);
        Assert.Equal("rebuild in progress", during.Reason);
        Assert.Equal("diff", during.Command);
        Assert.Equal(pid + 1, during.TriggerPid);
        Assert.Equal(Job + 1, during.RebuildId);
        Assert.Equal("monitoring gap", during.Trigger);
    }

    [Fact]
    public void MissingObservationsAndUnrecognizedTextStayOutOfTheLog()
    {
        if (!OperatingSystem.IsWindows()) return;
        var entries = new List<ActivityEntry>();
        using var inbox = Open(Guid.NewGuid().ToString("N"), create: true, log: entries.Add)!;
        var data = new CommandActivity
        {
            ElapsedNs = 500_000_000, TrackedHits = -1, TrackedChecked = -1, PreloadLstat = -1,
            RefreshLstat = -1, DirectoriesVisited = -1, DirectoryHit = -1
        };
        inbox.Post(default, "show", -1, data);
        inbox.SetJob(Tag.Job(Job, Environment.ProcessId, "private trigger"));
        inbox.Post(inbox.Current() with { Phase = Phase.Trigger }, "show private-path", -1, data);
        inbox.Drain();

        var slow = Assert.Single(entries, e => e.Reason == "slow command");
        Assert.Equal("show", slow.Command);
        Assert.Null(slow.RebuildId);
        Assert.Null(slow.TriggerPid);
        var trigger = Assert.Single(entries, e => e.Reason == "rebuild trigger");
        Assert.Equal("other", trigger.Command);
        var json = JsonSerializer.SerializeToElement(trigger, ActivityJson.Default.ActivityEntry);
        Assert.DoesNotContain("private", json.GetRawText());
        foreach (string name in new[] { "trigger", "indexEntries", "trackedHits", "trackedChecked",
            "preloadLstat", "preloadMs", "preloadRoute", "limitedScans", "refreshLstat",
            "directoriesVisited", "directoryHit", "directoryQuery",
            "directoryDisplay", "directoryPrefix", "pathspecItems", "directoryWalkMs", "directoryPrepareMs" })
            Assert.False(json.TryGetProperty(name, out _), name);
    }

    [Fact]
    public void ConcurrentWritersKeepEverySlotAndReportOverflowOnlyOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        const int capacity = 256;
        string name = Guid.NewGuid().ToString("N");
        var entries = new List<ActivityEntry>();
        using var listener = Open(name, create: true, log: entries.Add)!;
        using var client = Open(name)!;
        Parallel.For(0, capacity, new() { MaxDegreeOfParallelism = 4 },
            i => client.Post(default, "status", i, new() { TrackedChecked = i }));
        client.Post(default, "diff", capacity, default);
        client.Post(default, "diff", capacity + 1, default);
        listener.Drain();
        Assert.Equal(Enumerable.Range(0, capacity), entries.Select(e => e.IndexEntries!.Value).Order());
        Assert.All(entries, e => Assert.Equal(e.IndexEntries, e.TrackedChecked));
        Assert.Equal(2L, Assert.Single(entries, e => e.SampleDrops != null).SampleDrops);

        entries.Clear();
        client.Post(default, "diff", 1, default);
        listener.Drain();
        Assert.Null(Assert.Single(entries).SampleDrops);
    }

    [Fact]
    public void AReplyRetainsItsJobAcrossTheNextRebuildAndAReusedPidIsNotATrigger()
    {
        if (!OperatingSystem.IsWindows()) return;
        var entries = new List<ActivityEntry>();
        using var inbox = Open(Guid.NewGuid().ToString("N"), create: true, log: entries.Add)!;
        var old = Tag.Job(Job, 123, "cold cache") with { Phase = Phase.Recovery };
        Span<byte> wire = stackalloc byte[Tag.Size];
        old.Write(wire);
        var newer = Tag.Job(Job + 1, Environment.ProcessId, "monitoring gap");
        inbox.SetJob(newer);
        Assert.Equal(old, Tag.Read(wire));
        inbox.Post(Tag.Read(wire), "status", 3, new() { TrackedHits = 3 });
        inbox.Post(inbox.Current(), "diff", 3, default);
        inbox.Post(newer with { Phase = Phase.Transition }, "status", 3, new() { TrackedHits = 2 });
        inbox.Drain();
        Assert.Equal(Job, Assert.Single(entries, e => e.Reason == "after rebuild").RebuildId);
        Assert.Equal(Job + 1, Assert.Single(entries, e => e.Reason == "rebuild in progress").RebuildId);
        var switched = Assert.Single(entries, e => e.Reason == "rebuild during command");
        Assert.Equal(Job + 1, switched.RebuildId);
        Assert.Equal(2, switched.TrackedHits);
    }
}
