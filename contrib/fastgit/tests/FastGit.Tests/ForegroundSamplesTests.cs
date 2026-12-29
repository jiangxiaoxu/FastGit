using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text.Json;
using static FastGit.ForegroundSamples;

namespace FastGit;

public sealed class ForegroundSamplesTests
{
    private const long Job = 1_780_000_000_000_000;

    private static CommandActivity Unmeasured => new()
    {
        TrackedHits = -1, TrackedChecked = -1, PreloadLstat = -1, RefreshLstat = -1,
        DirectoriesVisited = -1, DirectoryHit = -1, TrackedLateHits = -1, DiffPathspecItems = -1,
        MainThreadCpuNs = ulong.MaxValue, DirectoryWarningNs = ulong.MaxValue, DirectoryOpenWarnings = -1
    };

    [Fact]
    public void PipeSampleUsesPeerIdentityAndPreservesTheV5Payload()
    {
        var job = Tag.Job(Job, 42, "cold cache") with { Phase = Phase.Recovery };
        var bytes = Encode(job, "diff-files", 7, Unmeasured with
        {
            ElapsedNs = 501_000_000, TrackedHits = 0, DiffPathspecItems = 1, DiffPathspecFlags = FillQuery.Literal
        });
        Assert.Equal(328 - 2 * sizeof(int), SampleSize);
        Assert.Equal(SampleSize, bytes.Length);
        Assert.Equal(job, Tag.Read(bytes.AsSpan(16)));
        var row = Assert.IsType<ActivityEntry>(Decode(bytes, 123, 0));
        Assert.Equal(123, row.ClientPid);
        Assert.Equal(0, row.ClientSessionId);
        Assert.Equal(42, row.TriggerPid);
        Assert.Equal(Job, row.RebuildId);
        Assert.Equal("after rebuild", row.Reason);
        Assert.Equal(501, row.ElapsedMs);
        Assert.Equal(7, row.IndexEntries);
        Assert.Equal(0, row.TrackedHits);
        Assert.Null(row.TrackedChecked);
        Assert.Equal("literal", row.PathspecKind);
        Assert.Null(Decode(bytes, 0, 0));
        Assert.Null(Decode(bytes, 123, -1));
    }

    [Fact]
    public void PipeSampleRejectsMalformedRowsAndChecksTheTriggerAgainstThePeer()
    {
        var job = Tag.Job(Job, 42, "private trigger") with { Phase = Phase.Trigger };
        var bytes = Encode(job, "show private-path", -1, Unmeasured);
        var row = Assert.IsType<ActivityEntry>(Decode(bytes, 42, null));
        Assert.Null(row.ClientSessionId);
        Assert.Null(row.Trigger);
        Assert.Equal("other", row.Command);
        Assert.Null(Decode(bytes, 43, 0));
        Assert.Null(Decode(bytes.AsSpan(1), 42, 0));
        Assert.Null(Decode([.. bytes, 0], 42, 0));
        Assert.Null(Decode(new byte[SampleSize], 42, 0));
        var invalid = Unmeasured with { ElapsedNs = 10, BeginNs = 7, PublishNs = 4 };
        Assert.Null(Decode(Encode(default, "status", 0, invalid), 42, 0));
    }

    [Fact]
    public void NativeActivityLayoutPreservesTimingsAndMeasuredZerosOnRecovery()
    {
        if (!OperatingSystem.IsWindows()) return;
        // struct fastgit_command_activity in compat/win32/fastgit.c
        Assert.Equal(288, Marshal.SizeOf<CommandActivity>());
        Span<byte> bytes = stackalloc byte[288];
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
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[256..], 12_350_123_456);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[264..], 1_001_999_900);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[272..], 3);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[276..], 6);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[280..], 4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[284..], 4096);

        var entries = new List<ActivityEntry>();
        using var inbox = Open(Guid.NewGuid().ToString("N"), create: true, log: entries.Add)!;
        inbox.SetJob(Tag.Job(Job, Environment.ProcessId, "cold cache"));
        var data = MemoryMarshal.Read<CommandActivity>(bytes);
        inbox.Post(inbox.Current() with { Phase = Phase.Recovery }, "status", 7, data);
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
        Assert.Equal(6, row.TrackedLateHits);
        Assert.Equal(12_350.123, row.MainThreadCpuMs);
        Assert.Equal(3, row.DirectoryOpenWarnings);
        Assert.Equal(1_002, row.DirectoryWarningMs);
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
        Assert.Equal(1, row.PathspecItems);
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

        entries.Clear();
        inbox.Post(default, "diff-files", 7, data with { Directory = default });
        inbox.Drain();
        var diff = Assert.Single(entries);
        Assert.Equal(4, diff.PathspecItems);
        Assert.Equal("literal", diff.PathspecKind);
        Assert.Null(diff.DirectoryQuery);
        Assert.Null(diff.DirectoryWalkMs);
    }

    [Fact]
    public void OptionalDiagnosticsKeepMeasuredZerosAndRejectOnlyInvalidFields()
    {
        if (!OperatingSystem.IsWindows()) return;
        var entries = new List<ActivityEntry>();
        using var inbox = Open(Guid.NewGuid().ToString("N"), create: true, log: entries.Add)!;
        ActivityEntry Decode(CommandActivity data, string command = "diff-files")
        {
            entries.Clear();
            inbox.Post(default, command, 7, data);
            inbox.Drain();
            return Assert.Single(entries);
        }

        var measured = Unmeasured with
        {
            ElapsedNs = 500_000_000, MainThreadCpuNs = 0,
            PreloadRoutes = 1, TrackedHits = 5, TrackedLateHits = 0,
            DirectoryOpenWarnings = 1, DirectoryWarningNs = 0, DiffPathspecItems = 0
        };
        var zero = Decode(measured);
        Assert.Equal(0, zero.MainThreadCpuMs);
        Assert.Equal(0, zero.TrackedLateHits);
        Assert.Equal(0, zero.DirectoryWarningMs);
        Assert.Equal("none", zero.PathspecKind);
        var invalid = Decode(measured with
        {
            ElapsedNs = 499_999_999, DirectoryWarningNs = 500_000_000, TrackedLateHits = 6,
            DiffPathspecFlags = FillQuery.Literal | FillQuery.Listing
        });
        Assert.Equal(5, invalid.TrackedHits);
        Assert.Equal(1, invalid.DirectoryOpenWarnings);
        Assert.Null(invalid.MainThreadCpuMs);
        Assert.Null(invalid.DirectoryWarningMs);
        Assert.Null(invalid.TrackedLateHits);
        Assert.Null(invalid.PathspecItems);
        Assert.Null(invalid.PathspecKind);
        var none = Decode(measured with { PreloadRoutes = 2, DirectoryOpenWarnings = 0 }, "status");
        Assert.Equal(0, none.DirectoryOpenWarnings);
        Assert.Null(none.DirectoryWarningMs);
        Assert.Equal("fscache", none.PreloadRoute);
        Assert.Equal(0, none.TrackedLateHits);
        Assert.Null(none.PathspecKind);
        Assert.Equal(5, Decode(measured with { PreloadRoutes = 2, TrackedLateHits = 5 }).TrackedLateHits);
        Assert.Null(Decode(measured with { PreloadRoutes = 2, TrackedLateHits = 6 }).TrackedLateHits);
        Assert.Null(Decode(measured with { PreloadRoutes = 0 }).TrackedLateHits);
        Assert.Null(Decode(measured with { PreloadRoutes = 4 }).TrackedLateHits);
        Assert.Null(Decode(measured with { TrackedHits = -1 }).TrackedLateHits);
        Assert.Null(Decode(measured with { TrackedLateHits = -1 }).TrackedLateHits);
        Assert.Null(Decode(measured with { DirectoryWarningNs = ulong.MaxValue }).DirectoryWarningMs);
        var directory = Decode(measured with
        {
            Directory = new(0, 0, PathspecItems: 2, Query: FillQuery.Present | FillQuery.Exclude)
        });
        Assert.Equal("exclude", directory.PathspecKind);
        Assert.Equal(2, directory.PathspecItems);
    }

    [Fact]
    public void NewActivityRowsCannotUseThePreviousMappingOrNotification()
    {
        if (!OperatingSystem.IsWindows()) return;
        string name = Guid.NewGuid().ToString("N");
        string previous = @"Local\" + name + ".samples-v4";
        // Give the old map enough space for all v5 rows. Only its name
        // should prevent attaching with the wrong stride.
        using var map = MemoryMappedFile.CreateNew(previous, 64 + 256 * 328);
        using var old = map.CreateViewAccessor();
        using var posted = new EventWaitHandle(false, EventResetMode.AutoReset, previous + ".posted");
        old.Write(0, Job);
        Assert.Null(Open(name));
        var entries = new List<ActivityEntry>();
        using var listener = Open(name, create: true, log: entries.Add)!;
        using var client = Open(name)!;
        Assert.Equal(default, client.Current());
        listener.SetJob(Tag.Job(Job + 1, 42, "cold cache"));
        client.Post(client.Current(), "status", 7, Unmeasured);
        Assert.True(listener.Signal!.WaitOne(0));
        listener.Drain();
        Assert.Equal(Job + 1, Assert.Single(entries).RebuildId);
        Assert.Equal(Job, old.ReadInt64(0));
        Assert.False(posted.WaitOne(0));
    }

    [Fact]
    public void BypassedQueryClassifiesTheFallbackWithoutZeroFillingTheWalk()
    {
        if (!OperatingSystem.IsWindows()) return;
        var entries = new List<ActivityEntry>();
        using var inbox = Open(Guid.NewGuid().ToString("N"), create: true, log: entries.Add)!;
        var data = Unmeasured with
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
        Assert.Null(row.DirectoryOpenWarnings);
        Assert.Null(row.DirectoryWarningMs);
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
        client.Post(client.Current() with { Phase = Phase.Trigger }, "status", 10, Unmeasured);
        var after = DateTime.UtcNow;
        using (var listener = Open(name, log: entries.Add)!)
        {
            listener.SetJob(Tag.Job(Job + 1, pid + 1, "monitoring gap"));
            listener.Drain();
            var trigger = Assert.Single(entries);
            Assert.Equal("rebuild trigger", trigger.Reason);
            Assert.Equal(pid, trigger.ClientPid);
            Assert.Equal(Service.SessionId, trigger.ClientSessionId);
            Assert.Equal(pid, trigger.TriggerPid);
            Assert.Equal(Job, trigger.RebuildId);
            Assert.Equal("cold start", trigger.Trigger);
            Assert.InRange(trigger.TimeUtc, before, after);
            entries.Clear();

            var pending = client.Current();
            listener.SetJob(Tag.Job(Job + 2, 0, "manual"));
            client.Post(pending, "diff", 11, Unmeasured);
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
        var data = Unmeasured with { ElapsedNs = 500_000_000 };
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
            "directoriesVisited", "directoryHit", "directoryQuery", "trackedLateHits",
            "mainThreadCpuMs", "directoryOpenWarnings", "directoryWarningMs",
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
            i => client.Post(default, "status", i, Unmeasured with { TrackedChecked = i }));
        client.Post(default, "diff", capacity, Unmeasured);
        client.Post(default, "diff", capacity + 1, Unmeasured);
        listener.Drain();
        Assert.Equal(Enumerable.Range(0, capacity), entries.Select(e => e.IndexEntries!.Value).Order());
        Assert.All(entries, e => Assert.Equal(e.IndexEntries, e.TrackedChecked));
        Assert.Equal(2L, Assert.Single(entries, e => e.SampleDrops != null).SampleDrops);

        entries.Clear();
        client.Post(default, "diff", 1, Unmeasured);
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
        inbox.Post(Tag.Read(wire), "status", 3, Unmeasured with { TrackedHits = 3 });
        inbox.Post(inbox.Current(), "diff", 3, Unmeasured);
        inbox.Post(newer with { Phase = Phase.Transition }, "status", 3, Unmeasured with { TrackedHits = 2 });
        inbox.Drain();
        Assert.Equal(Job, Assert.Single(entries, e => e.Reason == "after rebuild").RebuildId);
        Assert.Equal(Job + 1, Assert.Single(entries, e => e.Reason == "rebuild in progress").RebuildId);
        var switched = Assert.Single(entries, e => e.Reason == "rebuild during command");
        Assert.Equal(Job + 1, switched.RebuildId);
        Assert.Equal(2, switched.TrackedHits);
    }
}
