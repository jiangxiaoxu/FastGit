using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastGit;

public sealed class TraceAuditTests
{
    private const string BrokenLine = """{"argv":["D:/private/file"]""";

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static string[] Start(string sid = "a", string name = "status", string option = "--short") =>
    [
        JsonSerializer.Serialize(new { @event = "start", sid, thread = "main",
            argv = new[] { "git", name, option, "--", "D:/private/file" } }),
        JsonSerializer.Serialize(new { @event = "cmd_name", sid, thread = "main", name })
    ];

    private static string Exit(string sid = "a", int code = 0) =>
        JsonSerializer.Serialize(new { @event = "exit", sid, thread = "main", code });

    private static string Region(string @event, string category = "dir", string label = "read_directory",
        int? repo = 1, int nesting = 1) =>
        JsonSerializer.Serialize(new { @event, sid = "a", thread = "main", repo,
            nesting, category, label }, Options);

    private static string Data(string key, int value, int nesting = 1, string category = "fastgit",
        string sid = "a", int? repo = 1, string thread = "main") =>
        JsonSerializer.Serialize(new { @event = "data", sid, thread, repo, nesting,
            category, key, value = value.ToString() }, Options);

    [Fact]
    public void OrdinaryCopyCountsSeparateClonedPrefixesAndFallbacks()
    {
        var result = TraceAudit.Read([
            .. Start(name: "clone"), Data("cow/bytes", 65539, repo: null),
            Data("cow/bytes", 100000, repo: null, thread: "worker"),
            Data("cow/cloned", 65536, repo: null),
            Data("cow/cloned", 0, repo: null, thread: "worker"), Exit()
        ]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, result.Covered);
        Assert.Equal(2, result.FileCopies);
        Assert.Equal(165539, result.CopyBytes);
        Assert.Equal(65536, result.ClonedBytes);
        Assert.Equal(0, result.DirectoryBatches + result.TrackedBatches);
        Assert.Equal(1, TraceAudit.Read([.. Start(), Data("cow/bytes", 65536, repo: null),
            Data("cow/cloned", 65537, repo: null), Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. Start(), Data("cow/bytes", 65536, repo: null),
            Data("cow/cloned", 0, repo: null, thread: "worker"), Exit()]).ExitCode);
    }

    [Fact]
    public void InterleavedCommandsCanHaveMultipleTrackedBatches()
    {
        var result = TraceAudit.Read([
            .. Start(), Data("tracked/hits", 2), .. Start("b"), Data("tracked/hits", 3, sid: "b"),
            Data("tracked/checked", 4), Data("tracked/checked", 1, sid: "b"), Exit("b"),
            Data("tracked/hits", 6), Data("tracked/hits", 0, thread: "worker"),
            Data("tracked/checked", 2), Data("tracked/checked", 0, thread: "worker"), Exit()
        ]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, result.Commands);
        Assert.Equal(2, result.Covered);
        Assert.Equal(11, result.TrackedHits);
        Assert.Equal(7, result.TrackedChecked);
    }

    [Fact]
    public void FullChecksAndNonzeroGitExitAreValidEvidence()
    {
        var result = TraceAudit.Read([
            .. Start(name: "diff", option: "--quiet"), Data("tracked/fscache", 7),
            Data("tracked/hits", 0), Data("tracked/checked", 7), Exit(code: 1)
        ]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, result.Nonzero);
        Assert.Equal(0, result.TrackedHits);
        Assert.Equal(7, result.TrackedChecked);
    }

    [Fact]
    public void RebuildBypassCountsCommandsWithoutInventingCacheBatches()
    {
        var result = TraceAudit.Read([
            .. Start(), Data("rebuild_bypass", 1), Data("rebuild_bypass", 1, thread: "worker"),
            Region("region_enter", "status", "print"), Region("region_leave", "status", "print"), Exit(),
            .. Start("b", "add"), Data("rebuild_bypass", 1, sid: "b"),
            Data("write/cache_nr", 7, 2, "index", sid: "b"), Exit("b")
        ]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, result.Covered);
        Assert.Equal(2, result.RebuildBypasses);
        Assert.Equal(0, result.RebuildTransitions);
        Assert.Equal(0, result.TrackedBatches);
        Assert.Equal(0, result.DirectoryBatches);
        Assert.Equal(0, result.TrackedHits);
        Assert.Equal(0, result.TrackedChecked);
        Assert.Equal(0, result.DirectoryHits);
        Assert.Equal(0, result.DirectoryReused);
        Assert.Equal(1, result.StatusPrintedOnce);
        Assert.Equal(0, result.StatusWrites);
        Assert.Equal(1, result.AddWrites);
        Assert.Equal(1, result.IndexWrites);
    }

    [Fact]
    public void StagingAndOpeningListingsDoNotCountAsExactHits()
    {
        var result = TraceAudit.Read([
            .. Start(), Data("rebuild_bypass", 1), Data("tracked/hits", 0), Data("tracked/checked", 14),
            Data("tracked/handoff_listings", 5), Data("tracked/handoff_listing_bytes", 98),
            Data("tracked/handoff", 9), Exit(),
            .. Start(), Region("region_enter"), Data("directory/listings_available", 4, 2, repo: null),
            Data("directory/reused", 0, 2, repo: null), Data("directory/checks", 0, 2, repo: null),
            Data("directory/listings_reused", 6, 2, repo: null), Region("region_leave"), Exit()
        ]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(9, result.StagedEntries);
        Assert.Equal(5, result.StagedListings);
        Assert.Equal(98, result.StagedListingBytes);
        Assert.Equal(4, result.ListingsAvailable);
        Assert.Equal(6, result.ListingsReused);
        Assert.Equal(0, result.TrackedHits + result.DirectoryHits + result.DirectoryReused);
    }

    [Fact]
    public void ListingScopesProtectOpensOnlyWithinTheirOwnWalk()
    {
        string[] enter = [.. Start(), Region("region_enter"),
            Data("directory/listings_available", 8, 2, repo: null),
            Data("directory/listings_scopes", 2, 2, repo: null),
            Data("directory/listings_changed", 1, 3, repo: null),
            Data("directory/listings_prefetch_retry", 3, 2, repo: null),
            Data("directory/reused", 0, 2, repo: null), Data("directory/checks", 0, 2, repo: null),
            Data("directory/listings_reused", 5, 2, repo: null)];
        var audit = TraceAudit.Read([.. enter, Data("directory/listings_scoped_used", 4, 2, repo: null),
            Region("region_leave"), Exit()]);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(2, audit.ListingScopes);
        Assert.Equal(1, audit.ListingWatchChanges);
        Assert.Equal(4, audit.ScopedListingOpens);
        Assert.Equal(3, audit.ListingRetryCandidates);
        Assert.Equal(5, audit.ListingsReused);
        Assert.Equal(1, TraceAudit.Read([.. enter, Data("directory/listings_scoped_used", 6, 2, repo: null),
            Region("region_leave"), Exit()]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. enter, Region("region_leave"), Region("region_enter"),
            Data("directory/listings_scoped_used", 1, 2, repo: null), Region("region_leave"), Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. enter, Data("directory/listings_scopes", 2, 2),
            Region("region_leave"), Exit()]).ExitCode);
    }

    [Fact]
    public void CheckHandoffBoundsAndRequireTheSameWalkToSupplyListings()
    {
        string[] prefix = [.. Start(), Data("rebuild_bypass", 1),
            Data("tracked/hits", 0), Data("tracked/checked", 3)];
        Assert.Equal(0, TraceAudit.Read([.. prefix, Data("tracked/handoff", 3), Exit()]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. prefix, Data("tracked/handoff", 4), Exit()]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. prefix, Data("tracked/handoff_listings", 1),
            Data("tracked/handoff_listing_bytes", 64 * 1024 * 1024 - 19),
            Data("tracked/handoff", 1), Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. prefix, Data("tracked/handoff_listings", 2),
            Data("tracked/handoff_listing_bytes", 50, repo: 2), Data("tracked/handoff", 1), Exit()]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. Start(), Region("region_enter"),
            Data("directory/listings_available", 1, 2, repo: null), Region("region_leave"),
            Region("region_enter"), Data("directory/reused", 0, 2, repo: null),
            Data("directory/checks", 0, 2, repo: null), Data("directory/listings_reused", 1, 2, repo: null),
            Region("region_leave"), Exit()]).ExitCode);
    }

    [Fact]
    public void RebuildProgressCountsOnlyActualTrackedReuse()
    {
        var result = TraceAudit.Read([
            .. Start(), Data("rebuild_partial", 1), Data("tracked/hits", 9),
            Data("tracked/checked", 7), Exit(),
            .. Start("b"), Data("rebuild_partial", 1, sid: "b"), Exit("b")
        ]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, result.Covered);
        Assert.Equal(2, result.RebuildPartials);
        Assert.Equal(0, result.RebuildBypasses);
        Assert.Equal(1, result.TrackedBatches);
        Assert.Equal(9, result.TrackedHits);
        Assert.Equal(7, result.TrackedChecked);
        Assert.Equal(1, TraceAudit.Read([.. Start(), Data("rebuild_partial", 2), Exit()]).ExitCode);
    }

    [Fact]
    public void RebuildTransitionsCountCommandsAndPreserveEarlierReuse()
    {
        var result = TraceAudit.Read([
            .. Start(), Data("tracked/hits", 3), Data("tracked/checked", 1),
            Region("region_enter"), Data("directory/reused", 2, 2, repo: null),
            Data("directory/checks", 1, 2, repo: null),
            Data("rebuild_transition", 1, 3, repo: null), Region("region_leave"), Exit(),
            .. Start("b"), Data("rebuild_transition", 1, sid: "b"),
            Data("rebuild_transition", 1, sid: "b", thread: "worker"), Exit("b", 1)
        ]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, result.Covered);
        Assert.Equal(2, result.RebuildTransitions);
        Assert.Equal(0, result.RebuildBypasses);
        Assert.Equal(1, result.Nonzero);
        Assert.Equal(1, result.TrackedBatches);
        Assert.Equal(3, result.TrackedHits);
        Assert.Equal(1, result.TrackedChecked);
        Assert.Equal(1, result.DirectoryBatches);
        Assert.Equal(2, result.DirectoryReused);
    }

    [Fact]
    public void RebuildMarkersRequireCompleteCommandsAndCounters()
    {
        var result = TraceAudit.Read([
            .. Start(), Data("tracked/hits", 2), Data("rebuild_bypass", 1), Exit(),
            .. Start("b"), Data("rebuild_bypass", 1, sid: "b"),
            .. Start("c"), Data("rebuild_bypass", 1, sid: "c", repo: null), Exit("c"),
            .. Start("d"), Data("rebuild_transition", 1, sid: "d", repo: 0), Exit("d"),
            .. Start("e"), Data("tracked/hits", 1, sid: "e"),
            Data("rebuild_transition", 1, sid: "e", repo: null), Exit("e")
        ]);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal(5, result.Incomplete);
        Assert.Equal(0, result.Covered);
        Assert.Equal(0, result.RebuildBypasses);
        Assert.Equal(0, result.RebuildTransitions);
    }

    [Theory]
    [InlineData("rebuild_bypass", 0)]
    [InlineData("rebuild_bypass", 2)]
    [InlineData("rebuild_transition", 0)]
    [InlineData("rebuild_transition", 2)]
    public void InvalidRebuildMarkerIsNotEvidence(string key, int value)
    {
        var result = TraceAudit.Read([.. Start(), Data(key, value), Exit()]);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(1, result.Violations);
        Assert.Equal(0, result.Covered);
        Assert.Equal(0, result.RebuildBypasses);
        Assert.Equal(0, result.RebuildTransitions);
    }

    [Fact]
    public void TrackedCountersCannotPairAcrossRepositories()
    {
        var result = TraceAudit.Read([
            .. Start(), Data("tracked/hits", 2), Data("tracked/checked", 1, repo: 2), Exit()
        ]);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal(1, result.Incomplete);
    }

    [Theory]
    [InlineData("directory/reused", "directory/checks", null, 0)]
    [InlineData("directory/reused", "directory/checks", null, 2)]
    [InlineData("tracked/hits", "tracked/checked", 1, 2)]
    public void CountersCannotPairAcrossRegions(string first, string second, int? repo, int count)
    {
        string Boundary(string kind) => repo == null ? Region(kind) : Region(kind, "index", "preload", null);
        var result = TraceAudit.Read([
            .. Start(), Boundary("region_enter"), Data(first, 1, 2, repo: repo), Boundary("region_leave"),
            Boundary("region_enter"), Data(second, count, 2, repo: repo), Boundary("region_leave"), Exit()
        ]);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal(1, result.Incomplete);
    }

    [Fact]
    public void FsCacheCountMustMatchTrackedChecks()
    {
        var result = TraceAudit.Read([
            .. Start(), Data("tracked/fscache", 2), Data("tracked/hits", 0),
            Data("tracked/checked", 3), Exit()
        ]);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(1, result.Violations);
    }

    private static string[] Route(int fscache, int parents = 32) =>
    [
        Data("tracked/route_pending", 2048), Data("tracked/route_parents", parents),
        Data("tracked/route_direct_us", 16384), Data("tracked/route_fscache_us", parents * 128),
        Data("tracked/route_fscache", fscache)
    ];

    [Fact]
    public void RouteDecisionsAreNotTrackedChecks()
    {
        string begin = Region("region_enter", "index", "preload", null);
        string end = Region("region_leave", "index", "preload", null);
        var audit = TraceAudit.Read([
            .. Start(), .. Route(1), begin, Data("tracked/fscache", 2046, 2),
            Data("tracked/hits", 10, 2), Data("tracked/checked", 2046, 2), end,
            .. Route(0, 128), begin, Data("tracked/by_name", 0, 2),
            Data("tracked/hits", 1, 2), Data("tracked/checked", 2048, 2), end,
            begin, Data("tracked/by_name", 1, 2), Data("tracked/hits", 0, 2),
            Data("tracked/checked", 1, 2), end, Exit()
        ]);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(2, audit.PreloadRoutes);
        Assert.Equal(1, audit.FsCacheRoutes);
        Assert.Equal(3, audit.TrackedBatches);
        Assert.Equal(11, audit.TrackedHits);
        Assert.Equal(4095, audit.TrackedChecked);
    }

    [Fact]
    public void ShallowRouteStillNeedsBothPreloadBoundaries()
    {
        string[] start = [.. Start(), Data("tracked/hits", 0), Data("tracked/checked", 1), .. Route(1)];
        string begin = Region("region_enter", "index", "preload", null);
        string end = Region("region_leave", "index", "preload", null);
        var shallow = TraceAudit.Read([.. start, begin, end, Exit()]);
        Assert.Equal(0, shallow.ExitCode);
        Assert.Equal(1, shallow.FsCacheRoutes);
        Assert.Equal(1, shallow.TrackedBatches);
        var missing = TraceAudit.Read([.. start, Exit()]);
        Assert.Equal(2, missing.ExitCode);
        Assert.Equal(0, missing.Covered);
        Assert.Equal(0, missing.PreloadRoutes);
        Assert.Equal(2, TraceAudit.Read([.. start, end, Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. start, begin, Data("tracked/fscache", 2, 2),
            Data("tracked/hits", 1, 2), Data("tracked/checked", 2, 2), Exit()]).ExitCode);
        // A later event proves this command's depth limit allowed the counters.
        Assert.Equal(2, TraceAudit.Read([.. start, begin, end,
            Data("write/cache_nr", 1, 2, "index"), Exit()]).ExitCode);
    }

    [Fact]
    public void StalledHistoryMustImmediatelyPrecedeADirectDecision()
    {
        string[] start = [.. Start(), Data("rebuild_partial", 1), Data("tracked/route_stalled", 2049)];
        string begin = Region("region_enter", "index", "preload", null);
        string end = Region("region_leave", "index", "preload", null);
        var audit = TraceAudit.Read([.. start, .. Route(0), begin, Data("tracked/by_name", 2048, 2),
            Data("tracked/hits", 3, 2), Data("tracked/checked", 2048, 2), end, Exit()]);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(1, audit.StalledRoutes);
        Assert.Equal(0, audit.FsCacheRoutes);
        Assert.Equal(1, TraceAudit.Read([.. start, .. Route(1), begin, end, Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. start, Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. start, Data("tracked/workers", 2),
            .. Route(0), begin, end, Exit()]).ExitCode);
    }

    [Fact]
    public void IncompleteRoutesAndContradictionsAreDistinct()
    {
        string[] route = Route(1);
        string[] batch = [Data("tracked/hits", 1, 2), Data("tracked/checked", 2, 2),
            Region("region_leave", "index", "preload", null), Exit()];
        string begin = Region("region_enter", "index", "preload", null);
        Assert.Equal(1, TraceAudit.Read([.. Start(), .. route, begin,
            Data("tracked/by_name", 2, 2), .. batch]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. Start(), .. route, begin, .. batch]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. Start(), .. Route(0, 128), begin, .. batch]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. Start(), .. Route(0, 128), begin,
            Data("tracked/by_name", 2, 2), .. batch]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. Start(), .. route, begin, Data("tracked/fscache", 2, 2),
            Data("tracked/hits", 0, 2), .. batch[1..]]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. Start(), .. Route(0, 2049), Exit()]).ExitCode);
        var missing = TraceAudit.Read([.. Start(), .. route[..2], .. route[3..],
            Data("rebuild_bypass", 1), Exit()]);
        Assert.Equal(2, missing.ExitCode);
        Assert.Equal(0, missing.PreloadRoutes);
        Assert.Equal(0, missing.Covered);
    }

    private static string[] Budget(int grant, int contention, int depth = 2) =>
    [
        Data("scan/requested_workers", 4, depth, repo: null),
        Data("scan/granted_workers", grant, depth, repo: null),
        Data("scan/contention", contention, depth, repo: null)
    ];

    [Fact]
    public void WorkerGrantsRequireMatchingContentionAndCompleteCounters()
    {
        var audit = TraceAudit.Read([.. Start(), .. Budget(4, 0), .. Budget(2, 1), Exit()]);
        Assert.Equal(2, audit.ExitCode);
        Assert.Equal(2, audit.ScanBudgets);
        Assert.Equal(1, audit.LimitedScans);
        Assert.Equal(0, audit.Covered);
        Assert.Equal(1, TraceAudit.Read([.. Start(), .. Budget(5, 0), Exit()]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. Start(), .. Budget(2, 0), Exit()]).ExitCode);
        var missing = TraceAudit.Read([.. Start(), Data("rebuild_bypass", 1),
            .. Budget(2, 1)[..2], Data("scan/contention", 1, 2), Exit()]);
        Assert.Equal(2, missing.ExitCode);
        Assert.Equal(0, missing.ScanBudgets);
    }

    private static string[] Prefetch(int? planned, int? previous = null, int workers = 2)
    {
        string[] history = previous.HasValue
            ? [Data("directory/prefetch_previous_permille", previous.Value, 3)] : [];
        string[] plan = planned.HasValue
            ? [Data("directory/prefetch_planned", planned.Value, 3), .. Budget(2, 1, 3)] : [];
        return [
            Region("region_enter", "fastgit", "directory-prefetch", nesting: 2),
            Data("directory/prefetch_candidates", 4096, 3), .. history, .. plan,
            Data("directory/prefetch_workers", workers, 3),
            Region("region_leave", "fastgit", "directory-prefetch", nesting: 2)
        ];
    }

    [Fact]
    public void PrefetchPlansDistinguishMissingHistoryFromZeroUseAndCombineRetries()
    {
        var audit = TraceAudit.Read([
            .. Start(), Data("rebuild_bypass", 1), Region("region_enter"),
            .. Prefetch(null), Data("directory/prefetch_attempted", 4096, 2), Region("region_leave"), Exit(),
            .. Start(), Region("region_enter"), Data("directory/listings_available", 4096, 2, repo: null),
            .. Prefetch(1024, 0), Data("directory/listings_prefetch_retry", 4096, 2, repo: null),
            .. Prefetch(4096), Data("directory/prefetch_attempted", 5120, 2),
            Data("directory/reused", 0, 2, repo: null), Data("directory/checks", 0, 2, repo: null),
            Region("region_leave"), Exit()
        ]);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(2, audit.PrefetchPlans);
        Assert.Equal(3072, audit.PrefetchOmitted);
        Assert.Equal(2, audit.LimitedScans);
        Assert.Equal(1, audit.DirectoryBatches);
        Assert.Equal(0, audit.DirectoryHits);
    }

    [Fact]
    public void OnlyLegacySinglePassCanReportAttemptsInsidePrefetch()
    {
        string[] start = [.. Start(), Data("rebuild_bypass", 1), Region("region_enter")];
        string[] end = [Region("region_leave"), Exit()];
        string[] legacy = Prefetch(null), planned = Prefetch(4096);
        string attempts = Data("directory/prefetch_attempted", 128, 3);
        var audit = TraceAudit.Read([.. start, .. legacy[..^1], attempts,
            Data("directory/prefetched", 128, 3), legacy[^1], .. end]);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(0, audit.PrefetchPlans);
        Assert.Equal(2, TraceAudit.Read([.. start, .. planned[..^1], attempts,
            planned[^1], Data("directory/prefetch_attempted", 128, 2), .. end]).ExitCode);
    }

    [Fact]
    public void ShallowPrefetchAndMissingRetryPlanAreDifferent()
    {
        string[] shallow = [
            Region("region_enter", "fastgit", "directory-prefetch", nesting: 2),
            Region("region_leave", "fastgit", "directory-prefetch", nesting: 2)
        ];
        string[] start = [.. Start(), Data("rebuild_bypass", 1), Region("region_enter")];
        string[] end = [Data("directory/prefetch_attempted", 4096, 2), Region("region_leave"), Exit()];
        var audit = TraceAudit.Read([.. start, .. shallow, .. end]);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(0, audit.PrefetchPlans);
        Assert.Equal(2, TraceAudit.Read([.. start, shallow[0], Data("directory/prefetch_candidates", 4096, 3),
            shallow[1], .. end]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. start, shallow[0], Data("directory/prefetch_workers", 2, 3),
            shallow[1], .. end]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. start, .. Prefetch(1024, 0), .. Prefetch(null), .. end]).ExitCode);
    }

    [Theory]
    [InlineData(1024, null, 2, 1024, 2)]
    [InlineData(1024, 0, 2, 1025, 1)]
    [InlineData(1024, 0, 3, 1024, 1)]
    [InlineData(4096, 1001, 2, 4096, 1)]
    [InlineData(4097, null, 2, 4096, 1)]
    public void PrefetchChecksAreBoundToTheCurrentPass(int plan, int? previous, int workers,
        int attempted, int expected)
    {
        var audit = TraceAudit.Read([
            .. Start(), Data("rebuild_bypass", 1), Region("region_enter"),
            .. Prefetch(plan, previous, workers), Data("directory/prefetch_attempted", attempted, 2),
            Region("region_leave"), Exit()
        ]);
        Assert.Equal(expected, audit.ExitCode);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 0, 1)]
    [InlineData(0, 1, 1)]
    public void DirectoryHitAllowsPublicationButNoTraversal(int directories, int paths, int expected)
    {
        var result = TraceAudit.Read([
            .. Start(), Region("region_enter"), Data("directory/hit", 1, 2),
            Data("directory/published", 1, 2),
            Data("directories-visited", directories, 2, "read_directory"),
            Data("paths-visited", paths, 2, "read_directory"), Region("region_leave"), Exit()
        ]);
        Assert.Equal(expected, result.ExitCode);
        Assert.Equal(expected, result.Violations);
        Assert.Equal(1, result.DirectoryHits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LaterZeroOrMissingPathCountCannotHideTraversal(bool repeat)
    {
        string[] rest = repeat ? [Data("directories-visited", 0, 2, "read_directory"),
            Data("paths-visited", 0, 2, "read_directory")] : [];
        var result = TraceAudit.Read([
            BrokenLine, .. Start(), Region("region_enter"), Data("directory/hit", 1, 2),
            Data("directories-visited", 1, 2, "read_directory"), .. rest, Region("region_leave"), Exit()
        ]);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(1, result.Malformed);
        Assert.NotNull(result.FirstProblem);
        Assert.StartsWith("Line 6:", result.FirstProblem);
        Assert.DoesNotContain("private", result.FirstProblem);
    }

    [Fact]
    public void DirectoryHitCannotBorrowVisitCountsFromAnEarlierWalk()
    {
        var result = TraceAudit.Read([
            .. Start(), Region("region_enter"), Data("directories-visited", 0, 2, "read_directory"),
            Data("paths-visited", 0, 2, "read_directory"), Region("region_leave"),
            Region("region_enter"), Data("directory/hit", 1, 2),
            Data("directories-visited", 0, 2, "read_directory"), Region("region_leave"), Exit()
        ]);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal(1, result.Incomplete);
    }

    [Fact]
    public void DirectoryChecksCannotExceedReuse()
    {
        var result = TraceAudit.Read([
            .. Start(), Region("region_enter"), Data("directory/reused", 2, 2, repo: null),
            Data("directory/checks", 3, 2, repo: null),
            Data("directories-visited", 2, 2, "read_directory"),
            Data("paths-visited", 3, 2, "read_directory"), Region("region_leave"), Exit()
        ]);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(1, result.Violations);
        Assert.NotNull(result.FirstProblem);
        Assert.DoesNotContain("private", result.FirstProblem);
    }

    [Fact]
    public void CompleteEvidenceCannotHideATruncatedCommand()
    {
        var result = TraceAudit.Read([
            .. Start(), Data("tracked/hits", 1), Data("tracked/checked", 0), Exit(),
            .. Start("b"), Data("tracked/hits", 1, sid: "b")
        ]);
        Assert.Equal(2, result.ExitCode);
        Assert.True(result.Incomplete > 0);
    }

    [Fact]
    public void MalformedLinesDoNotLeakArguments()
    {
        var result = TraceAudit.Read([
            .. Start(), Data("tracked/hits", 1), Data("tracked/checked", 0), Exit(), BrokenLine
        ]);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal(1, result.Malformed);
        Assert.NotNull(result.FirstProblem);
        Assert.DoesNotContain("private", result.FirstProblem);
    }

    [Fact]
    public void EmptyAndNativeOnlyTracesLackFastGitEvidence()
    {
        Assert.Equal(2, TraceAudit.Read([]).ExitCode);
        var result = TraceAudit.Read([
            .. Start(), Data("rebuild_bypass", 1, category: "index"),
            Region("region_enter", "index", "do_write_index"),
            Data("write/cache_nr", 7, 2, "index"), Region("region_leave", "index", "do_write_index"), Exit()
        ]);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal(0, result.Covered);
        Assert.Equal(0, result.RebuildBypasses);
        Assert.Equal(1, result.IndexWrites);
    }
}
