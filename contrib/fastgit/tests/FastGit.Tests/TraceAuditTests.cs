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

    private static string Data(string key, long value, int nesting = 1, string category = "fastgit",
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
        foreach (string field in new[] { "listings_reused", "listings_scoped_used" })
        {
            var duplicate = TraceAudit.Read([.. enter, Data("directory/listings_scoped_used", 1, 2, repo: null),
                Data("directory/" + field, 0, 2, repo: null), Region("region_leave"), Exit()]);
            Assert.Equal(2, duplicate.ExitCode);
            Assert.Equal(0, duplicate.ListingsReused);
        }
        Assert.Equal(1, TraceAudit.Read([.. enter, Data("directory/listings_scoped_used", 6, 2, repo: null),
            Region("region_leave"), Exit()]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. enter, Region("region_leave"), Region("region_enter"),
            Data("directory/listings_scoped_used", 1, 2, repo: null), Region("region_leave"), Exit()]).ExitCode);
        var missingTail = TraceAudit.Read([.. enter[..^1], Data("directory/listings_scoped_used", 1, 2, repo: null),
            Region("region_leave"), Exit()]);
        Assert.Equal(2, missingTail.ExitCode);
        Assert.Equal(0, missingTail.Violations);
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
    public void SupplementsCountStagedEntriesSeparatelyFromBorrowedHits()
    {
        var result = TraceAudit.Read([
            .. Start(), Data("rebuild_partial", 1), Region("region_enter", "index", "preload", null),
            Data("tracked/fscache", 10, 2), Data("tracked/hits", 9, 2), Data("tracked/checked", 10, 2),
            Region("region_enter", "fastgit", "tracked-publish", null, 2),
            .. Start("b"), Data("rebuild_partial", 1, sid: "b"), Data("tracked/hits", 4, sid: "b"),
            Data("tracked/checked", 0, sid: "b"), Data("tracked/supplement", 0, sid: "b"), Exit("b"),
            Region("region_leave", "fastgit", "tracked-publish", null, 2),
            Data("tracked/git_us", 2, 2, repo: null), Data("tracked/fastgit_client_us", 1, 2, repo: null),
            Data("tracked/supplement", 6, 2), Region("region_leave", "index", "preload", null), Exit(),
            .. Start(), Data("rebuild_partial", 1), Data("tracked/hits", 1), Data("tracked/checked", 2), Exit()
        ]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(3, result.RebuildPartials);
        Assert.Equal(2, result.SupplementBatches);
        Assert.Equal(6, result.SupplementEntries);
        Assert.Equal(0, result.StagedEntries);
        Assert.Equal(14, result.TrackedHits);
        Assert.Equal(12, result.TrackedChecked);
    }

    [Fact]
    public void SupplementsRequireTheirOwnPartialChecksAndFitOneMapping()
    {
        const int max = 64 * 1024 * 1024 / 20;
        string[] marker = [.. Start(), Data("tracked/hits", 0), Data("tracked/checked", max),
            Data("rebuild_partial", 1)];
        string[] batch = [Data("tracked/hits", 1), Data("tracked/checked", 2)];
        string entry = Data("tracked/supplement", 2);
        Assert.Equal(0, TraceAudit.Read([.. marker, Data("tracked/hits", 1), Data("tracked/checked", max),
            Data("tracked/supplement", max), Exit()]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. marker, Data("tracked/hits", 1), Data("tracked/checked", max + 1),
            Data("tracked/supplement", max + 1), Exit()]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. marker, .. batch, Data("tracked/supplement", 3), Exit()]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. marker, .. batch, entry,
            Data("tracked/revoked_bytes", 8), Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. marker, entry, Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. Start(), .. batch, entry, Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. marker, .. batch, entry, entry, Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. marker, .. batch, .. batch, entry, Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. marker, .. batch, Data("tracked/supplement", 2, repo: 2), Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. marker, .. batch, Data("tracked/supplement", 2, thread: "worker"), Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. marker, .. batch, Data("tracked/supplement", 2, 2), Exit()]).ExitCode);
        var missing = TraceAudit.Read([.. marker, Region("region_enter", "index", "preload", null),
            Data("tracked/hits", 1, 2), Data("tracked/checked", 2, 2),
            Region("region_leave", "index", "preload", null), Region("region_enter", "index", "preload", null),
            Data("tracked/supplement", 2, 2), Region("region_leave", "index", "preload", null), Exit()]);
        Assert.Equal(2, missing.ExitCode);
        Assert.Equal(0, missing.SupplementBatches);
        Assert.Equal(0, missing.Covered);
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
    public void WithdrawnNamesOnlyCountAsAdditionalLookups()
    {
        var paths = Data("tracked/recheck_paths", 1, 2);
        var bypass = Data("rebuild_bypass", 1, 2);
        var lookups = Data("tracked/recheck_lstat", 3, repo: null);
        var audit = TraceAudit.Read([.. Start(), paths, bypass, lookups, Exit()]);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(1, audit.TrackedRecheckPaths);
        Assert.Equal(3, audit.TrackedRecheckLstat);
        Assert.Equal(0, audit.TrackedHits + audit.TrackedChecked + audit.TrackedBatches);
        Assert.Null(audit.TrackedLateHits);
        Assert.Equal(2, TraceAudit.Read([.. Start(), paths, bypass, Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. Start(), paths, lookups, Exit()]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. Start(), Data("tracked/recheck_paths", 0), bypass, lookups, Exit()]).ExitCode);
        Assert.Equal(0, TraceAudit.Read([.. Start(), paths, Data("rebuild_transition", 1, 2),
            Data("tracked/recheck_lstat", 0, repo: null), Exit()]).ExitCode);
    }

    [Fact]
    public void LateHitsConsumeOnlyPendingDirectChecks()
    {
        TraceAudit Read(int route, int hits, int checks, int late) => TraceAudit.Read([
            .. Start(), .. Route(route), Region("region_enter", "index", "preload", null),
            Data("tracked/late_hits", late, 2), Data("tracked/by_name", checks, 2),
            Data("tracked/hits", hits, 2), Data("tracked/checked", checks, 2),
            Region("region_leave", "index", "preload", null), Exit()
        ]);
        var audit = Read(0, 49, 2000, 48);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(49, audit.TrackedHits);
        Assert.Equal(48, audit.TrackedLateHits);
        Assert.Equal(2000, audit.TrackedChecked);
        Assert.Equal(0, Read(0, 1, 2048, 0).TrackedLateHits);
        Assert.Equal(1, Read(0, 48, 2000, 48).ExitCode);
        Assert.Equal(1, Read(0, 49, 2048, 48).ExitCode);
        Assert.Equal(1, Read(1, 49, 2000, 48).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. Start(), Data("tracked/late_hits", 1), Exit()]).ExitCode);
    }

    [Fact]
    public void LiteralCoverageRequiresTheDiffFilesConsumer()
    {
        string built = Data("pathspec/literals", 2), used = Data("pathspec/diff_literals", 2);
        string preload = Data("pathspec/preload_literals", 2, 2);
        string enter = Region("region_enter", "index", "preload", null);
        string leave = Region("region_leave", "index", "preload", null);
        var start = Start(name: "diff-files");
        var audit = TraceAudit.Read([
            .. start, built, enter, preload, Data("preload/sum_lstat", 42, 2, "index", repo: null), leave, used, Exit(),
            .. start, built, used, Exit(code: 1),
            .. start, built, enter, leave, used, Exit(),
            .. start, built, Exit(), .. Start(name: "ls-files"), built, Exit()
        ]);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(5, audit.Commands);
        Assert.Equal(1, audit.Nonzero);
        Assert.Equal(3, audit.Covered);
        Assert.Equal(3, audit.LiteralDiffFiles);
        Assert.Equal(1, audit.LiteralPreloads);
        Assert.Equal(0, audit.TrackedBatches + audit.DirectoryBatches);
        Assert.Equal(2, TraceAudit.Read([.. start, built, Exit()]).ExitCode);
        Assert.Equal(0, TraceAudit.Read([.. start, built, Data("tracked/hits", 2),
            Data("tracked/checked", 0), Exit()]).ExitCode);

        TraceAudit Read(params string[] data) => TraceAudit.Read([.. start, .. data, Exit()]);
        Assert.Equal(1, Read(built, Data("pathspec/diff_literals", 3)).ExitCode);
        Assert.Equal(1, Read(Data("pathspec/literals", 1), Data("pathspec/diff_literals", 1)).ExitCode);
        Assert.Equal(1, Read(built, enter, Data("pathspec/preload_literals", 3, 2), leave, used).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. Start(name: "ls-files"), built, used, Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. start, built, .. Start("b", "diff-files"),
            Data("pathspec/diff_literals", 2, sid: "b"), Exit("b"), Exit()]).ExitCode);
        foreach (string[] invalid in new string[][]
        {
            [used], [built, used, used], [built, built, used], [built, used, start[1]], [built, BrokenLine, used],
            [built, Data("pathspec/diff_literals", 2, repo: 2)],
            [built, Data("pathspec/diff_literals", 2, thread: "worker")],
            [built, Data("pathspec/diff_literals", 2, 2)],
            [built, preload, used], [built, enter, preload, used, leave], [built, enter, preload, leave],
            [built, enter, preload, preload, leave, used], [built, enter, leave, preload, used]
        })
        {
            var incomplete = Read(invalid);
            Assert.Equal(2, incomplete.ExitCode);
            Assert.Equal(0, incomplete.Covered);
            Assert.Equal(1, incomplete.Incomplete);
        }
    }

    [Fact]
    public void MultipleCheckpointsAndRefreshesBelongToOnePendingQueue()
    {
        string entries = Data("tracked/checkpoint_entries", 1008, 2);
        string ready = Data("tracked/checkpoint_ready", 1, 2);
        string refresh = Data("tracked/refresh", 1, 2);
        string miss = Data("tracked/refresh", 0, 2);
        TraceAudit Read(int? late, params string[] events)
        {
            int checks = 2048 - (late ?? 0);
            string[] result = late == null ? [] : [Data("tracked/late_hits", late.Value, 2)];
            return TraceAudit.Read([.. Start(), .. Route(0), Region("region_enter", "index", "preload", null),
                Data("tracked/workers", 2, 2), .. events, .. result,
                Data("tracked/by_name", checks, 2), Data("tracked/hits", 2049 - checks, 2),
                Data("tracked/checked", checks, 2), Region("region_leave", "index", "preload", null), Exit()]);
        }
        var audit = Read(32, refresh, entries, ready, refresh, entries, ready, miss);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(2016, audit.CheckpointEntries);
        Assert.Equal(2, audit.CheckpointsReady);
        Assert.Equal(3, audit.TrackedRefreshAttempts);
        Assert.Equal(2, audit.TrackedRefreshes);
        Assert.Null(audit.TrackedArmed);
        Assert.Equal(32, audit.TrackedLateHits);
        Assert.Equal(33, audit.TrackedHits);
        Assert.Equal(2016, audit.TrackedChecked);
        Assert.Equal(0, Read(0, entries, ready, refresh).ExitCode);
        Assert.Equal(0, Read(0, miss).TrackedRefreshes);
        var legacy = Read(1, Data("tracked/early_refresh", 1, 2), entries, ready,
            Data("tracked/final_refresh", 0, 2));
        Assert.Equal(0, legacy.ExitCode);
        Assert.Equal(2, legacy.TrackedRefreshAttempts);
        Assert.Equal(1, legacy.TrackedRefreshes);
        var offered = Read(null, entries, Data("tracked/checkpoint_ready", 0, 2));
        Assert.Equal(0, offered.ExitCode);
        Assert.Equal(0, offered.CheckpointsReady);
        Assert.Null(offered.TrackedLateHits);
        Assert.Null(offered.TrackedRefreshAttempts);
        Assert.Null(offered.TrackedRefreshes);
        Assert.Equal(1, Read(1, miss).ExitCode);
        Assert.Equal(1, Read(33, entries, ready, entries, ready, refresh).ExitCode);
        Assert.Equal(1, Read(null, Data("tracked/checkpoint_entries", 0, 2), ready).ExitCode);
        Assert.Equal(1, Read(null, Data("tracked/checkpoint_entries", 131073, 2), ready).ExitCode);
        Assert.Equal(1, Read(null, entries, Data("tracked/checkpoint_ready", 2, 2)).ExitCode);
        Assert.Equal(1, Read(0, Data("tracked/refresh", 2, 2)).ExitCode);
        Assert.Equal(2, Read(null, refresh).ExitCode);
        Assert.Equal(2, Read(0, entries, ready).ExitCode);
        Assert.Equal(2, Read(null, Data("tracked/workers", 2, 2)).ExitCode);
        Assert.Equal(2, Read(null, entries, Data("other", 1, 2), ready).ExitCode);
        Assert.Equal(2, Read(null, entries, Data("tracked/checkpoint_ready", 1, 2, repo: 2)).ExitCode);
    }

    [Fact]
    public void FsCacheProgressUsesOnlyPendingSlotsEvenWithExtraPhysicalChecks()
    {
        TraceAudit Read(int late) => TraceAudit.Read([
            .. Start(), .. Route(1), Region("region_enter", "index", "preload", null),
            Data("tracked/workers", 2, 2), Data("tracked/checkpoint_entries", 2000, 2),
            Data("tracked/checkpoint_ready", 1, 2), Data("tracked/refresh", 1, 2),
            Data("tracked/fscache", 2048, 2), Data("tracked/late_hits", late, 2),
            Data("tracked/hits", 50, 2), Data("tracked/checked", 2048, 2),
            Region("region_leave", "index", "preload", null), Exit()
        ]);
        Assert.Equal(0, Read(48).ExitCode);
        Assert.Equal(1, Read(49).ExitCode);
    }

    [Fact]
    public void SmallDirectRemaindersCanFinishInlineUnderTheirOwnGate()
    {
        string armed = Data("tracked/armed", 1);
        TraceAudit Read(params string[] data) => TraceAudit.Read([
            .. Start(), Data("rebuild_partial", 1), .. data, Data("tracked/hits", 1022),
            Data("tracked/checked", 2), Data("tracked/supplement", 1), Exit()
        ]);
        Assert.Equal(1, Read(armed).TrackedArmed);
        Assert.Equal(0, Read(armed, Data("tracked/by_name", 2)).ExitCode);
        Assert.Equal(2, Read(armed, armed).ExitCode);
        Assert.Equal(2, Read(Data("tracked/armed", 1, repo: 2)).ExitCode);
        Assert.Equal(2, Read(Data("tracked/armed", 1, thread: "other")).ExitCode);
        string[] owner = [.. Start(), Region("region_enter", "fastgit", "tracked-begin"),
            Region("region_leave", "fastgit", "tracked-begin"), armed,
            Data("tracked/hits", 0), Data("tracked/checked", 2)];
        string handoff = Data("tracked/handoff", 2);
        Assert.Equal(0, TraceAudit.Read([.. owner, handoff, Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. owner, Exit()]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. owner, handoff, Data("other", 1, 2), Exit()]).ExitCode);
    }

    [Fact]
    public void RebuildingPreloadsCanUseProgressWithoutADynamicRoute()
    {
        string workers = Data("tracked/workers", 2, 2);
        string armed = Data("tracked/armed", 1, 2);
        string refresh = Data("tracked/refresh", 1, 2);
        string late = Data("tracked/late_hits", 3, 2);
        string fs = Data("tracked/fscache", 7, 2);
        string byName = Data("tracked/by_name", 5, 2);
        TraceAudit Read(params string[] data) => TraceAudit.Read([
            .. Start(), Data("rebuild_partial", 1), Region("region_enter", "index", "preload", null),
            .. data, Data("tracked/hits", 3, 2), Data("tracked/checked", 7, 2),
            Data("tracked/supplement", 4, 2), Region("region_leave", "index", "preload", null), Exit()
        ]);
        var audit = Read(workers, Data("tracked/checkpoint_entries", 4, 2), Data("tracked/checkpoint_ready", 1, 2),
            refresh, armed, fs, late, byName);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(1, audit.TrackedArmed);
        Assert.Equal(1, audit.TrackedRefreshes);
        Assert.Equal(0, audit.PreloadRoutes);
        Assert.Equal(3, audit.TrackedLateHits);
        Assert.Equal(3, audit.TrackedHits);
        Assert.Equal(7, audit.TrackedChecked);
        Assert.Equal(4, audit.CheckpointEntries);
        Assert.Equal(4, audit.SupplementEntries);
        Assert.Null(audit.TrackedReverseWorkers);
        string reverse = Data("tracked/reverse_workers", 1, 2);
        var mixed = Read(workers, refresh, armed, reverse, fs, late);
        Assert.Equal(0, mixed.ExitCode);
        Assert.Equal(1, mixed.TrackedReverseWorkers);
        Assert.Equal(0, Read(workers, armed, Data("tracked/reverse_workers", 0, 2), fs).TrackedReverseWorkers);
        Assert.Equal(1, Read(workers, armed, Data("tracked/reverse_workers", 3, 2), fs).ExitCode);
        Assert.Equal(2, Read(workers, reverse, fs).ExitCode);
        Assert.Equal(2, Read(workers, armed, reverse, reverse, fs).ExitCode);
        Assert.Equal(2, Read(workers, armed, reverse, byName).ExitCode);
        Assert.Equal(0, Read(workers, refresh, armed, late, byName).ExitCode);
        Assert.Equal(0, Read(workers, refresh, armed, fs, late).ExitCode);
        Assert.Equal(0, Read(workers, armed, fs, byName).ExitCode);
        Assert.Equal(0, Read([.. Budget(2, 1), workers, armed, fs]).ExitCode);
        Assert.Equal(1, Read([.. Budget(1, 1), workers, armed, fs]).ExitCode);
        Assert.Equal(0, Read(workers, Data("tracked/armed", 0, 2), fs).TrackedArmed);
        Assert.Equal(1, Read(workers, Data("tracked/armed", 2, 2), fs).ExitCode);
        Assert.Equal(1, Read(workers, armed, fs, Data("tracked/by_name", 8, 2)).ExitCode);
        Assert.Equal(2, Read(workers, armed, fs, late).ExitCode);
        Assert.Equal(2, Read(workers, refresh, armed, fs).ExitCode);
        Assert.Equal(2, Read(workers, armed, refresh, fs, late).ExitCode);
        Assert.Equal(2, Read(workers, armed, armed, fs).ExitCode);
        Assert.Equal(2, Read(refresh, armed, fs, late).ExitCode);
        Assert.Equal(2, Read(workers, Data("tracked/refresh", 1, 2, repo: 2), armed, fs, late).ExitCode);
        Assert.Equal(2, Read(workers, Data("tracked/refresh", 1, 2, thread: "other"), armed, fs, late).ExitCode);
    }

    [Fact]
    public void ReusedTrackedLookupsRequireUniqueVisitedPathsInTheSameWalk()
    {
        string paths = Data("paths-visited", 5, 2, "read_directory");
        string reused = Data("directory/tracked_lookups_reused", 5, 2);
        TraceAudit Read(params string[] data) => TraceAudit.Read([
            .. Start(), Data("rebuild_bypass", 1), Region("region_enter"),
            Data("directories-visited", 1, 2, "read_directory"), .. data, Region("region_leave"), Exit()
        ]);
        var audit = Read(paths, reused);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(5, audit.TrackedLookupsReused);
        Assert.Equal(0, audit.TrackedBatches + audit.DirectoryBatches);
        Assert.Null(Read(paths).TrackedLookupsReused);
        Assert.Equal(1, Read(paths, Data("directory/tracked_lookups_reused", 0, 2)).ExitCode);
        Assert.Equal(1, Read(Data("paths-visited", 4, 2, "read_directory"), reused).ExitCode);
        Assert.Equal(2, Read(reused, paths).ExitCode);
        Assert.Equal(2, Read(paths, reused, reused).ExitCode);
        Assert.Equal(2, Read(paths, reused, paths).ExitCode);
        Assert.Equal(2, Read(Data("paths-visited", 4, 2, "read_directory"), paths, reused).ExitCode);
        Assert.Equal(2, Read(paths, Data("directory/tracked_lookups_reused", 1, 2, repo: 2)).ExitCode);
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
    public void PrefetchMayDeliverListingsDuringTheWalkUntilTheFinalBatch()
    {
        string initial = Data("directory/prefetch_initial", 128, 2);
        string checkpoint = Data("directory/listings_checkpoint", 100, 2, repo: null);
        string overlap = Data("directory/prefetch_overlap_us", 4200, 2);
        string tail = Data("directory/prefetch_tail_us", 0, 2);
        string[] start = [
            .. Start(), Data("rebuild_bypass", 1), Region("region_enter"),
            Data("directory/listings_ticket", 1, 2, repo: null)
        ];
        string[] end = [
            Data("directory/reused", 0, 2, repo: null), Data("directory/checks", 0, 2, repo: null),
            Data("directory/listings_reused", 0, 2, repo: null), Region("region_leave"), Exit()
        ];
        string[] pass = Prefetch(4096);
        string attempted = Data("directory/prefetch_attempted", 300, 2);
        string done = Data("directory/prefetched", 200, 2);
        TraceAudit Read(params string[] events) => TraceAudit.Read([
            .. start, .. pass, .. events, attempted, done, .. end
        ]);
        var audit = Read(initial, checkpoint, checkpoint, overlap, tail);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(128, audit.PrefetchInitial);
        Assert.Equal(4200, audit.PrefetchOverlapUs);
        Assert.Equal(0, audit.PrefetchTailUs);
        Assert.Equal(200, audit.CheckpointListings);
        Assert.Null(Read().PrefetchOverlapUs);
        Assert.Equal(1, Read(Data("directory/prefetch_initial", 0, 2), overlap, tail).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. start, .. pass[..^2],
            Data("directory/listings_checkpoint", 129, 3, repo: null), .. pass[^2..],
            initial, overlap, tail, attempted, done, .. end]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. start, .. pass,
            initial, done, checkpoint, overlap, tail, attempted, .. end]).ExitCode);
        Assert.Equal(1, Read(Data("directory/prefetch_initial", 201, 2), overlap, tail).ExitCode);
        Assert.Equal(1, Read(initial, checkpoint, checkpoint, checkpoint, overlap, tail).ExitCode);
        Assert.Equal(2, Read(initial, tail).ExitCode);
        Assert.Equal(2, Read(overlap, tail).ExitCode);
        Assert.Equal(2, Read(initial, overlap).ExitCode);
        Assert.Equal(2, Read(initial, overlap, tail, checkpoint).ExitCode);
        Assert.Equal(2, Read(initial, initial, overlap, tail).ExitCode);
        Assert.Equal(2, Read(initial, Data("directory/prefetch_overlap_us", 1, 2, repo: 2), tail).ExitCode);
    }

    [Fact]
    public void ListingCheckpointsUseTheirOwnPrefetchAndNeverRestoreASubtree()
    {
        string ticket = Data("directory/listings_ticket", 1, 2, repo: null);
        string checkpoint = Data("directory/listings_checkpoint", 100, 3, repo: null);
        string[] pass = Prefetch(4096);
        TraceAudit Read(string marker, int reused, params string[] batches) => TraceAudit.Read([
            .. Start(), Data("rebuild_bypass", 1), Region("region_enter"), marker,
            .. pass[..^2], .. batches, .. pass[^2..], Data("directory/prefetch_attempted", 300, 2),
            Data("directory/prefetched", 200, 2),
            Data("directory/reused", reused, 2, repo: null), Data("directory/checks", 0, 2, repo: null),
            Data("directory/listings_reused", 0, 2, repo: null), Region("region_leave"), Exit()
        ]);
        var audit = Read(ticket, 0, checkpoint, checkpoint);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(1, audit.ListingTickets);
        Assert.Equal(200, audit.CheckpointListings);
        Assert.Equal(0, audit.DirectoryReused);
        Assert.Null(Read(ticket, 0).CheckpointListings);
        Assert.Equal(0, Read(ticket, 0, Data("directory/listings_checkpoint", 0, 3, repo: null)).CheckpointListings);
        Assert.Equal(1, Read(ticket, 0, checkpoint, checkpoint, checkpoint).ExitCode);
        Assert.Equal(1, Read(ticket, 1, checkpoint).ExitCode);
        Assert.Equal(1, Read(Data("directory/listings_ticket", 2, 2, repo: null), 0).ExitCode);
        Assert.Equal(2, Read(Data("other", 1), 0, checkpoint).ExitCode);
        Assert.Equal(2, Read(ticket, 0, ticket, checkpoint).ExitCode);
        Assert.Equal(2, Read(ticket, 0, Data("directory/listings_checkpoint", 1, 3)).ExitCode);
        Assert.Equal(2, Read(ticket, 0, Data("directory/listings_checkpoint", 1, 2, repo: null)).ExitCode);
        Assert.Equal(2, Read(ticket, 0, Data("directory/listings_checkpoint", 1, 3, repo: null, thread: "other")).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. Start(), Data("rebuild_bypass", 1), Region("region_enter"),
            ticket, Data("directory/reused", 0, 2, repo: null), Data("directory/checks", 0, 2, repo: null),
            Region("region_leave"), Exit()]).ExitCode);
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

    private static string[] WatchCounters(string? replace = null, int value = 0,
        long? prefetchRechecked = null, long? listingsRechecked = null)
    {
        string Item(string key, int count, int? repo = null) =>
            Data("directory/" + key, replace == key ? value : count, 2, repo: repo);
        string[] Rechecks(string source, long? count) => count is long n
            ? [Data("directory/" + source + "_rechecked", n, 2, repo: null)] : [];
        return [
            Item("prefetch_attempted", 5000, 1), Item("prefetched", 4900, 1),
            Item("prefetch_scopes", 8), Item("prefetch_scoped_used", 40),
            Item("prefetch_covered", 4500), Item("prefetch_skipped", 120), Item("prefetch_accepted", 4600),
            Item("prefetch_expired", 5001), Item("prefetch_invalidated", 4),
            Item("prefetch_stage", 2), Item("prefetch_subscopes", 6), .. Rechecks("prefetch", prefetchRechecked),
            Item("prefetch_unused", 400),
            Item("reused", 0), Item("checks", 0), Item("listings_scoped_used", 1),
            Item("listings_covered", 4000), Item("listings_expired", 5001),
            Item("listings_invalidated", 2), Item("listings_subscopes", 3), .. Rechecks("listings", listingsRechecked),
            Item("listings_reused", 2)
        ];
    }

    private static string[] WatchStart() => [.. Start(), .. WatchWalk()];

    private static string[] WatchWalk() => [
        Region("region_enter"), Data("directory/listings_available", 4096, 2, repo: null),
        Data("directory/listings_scopes", 4, 2, repo: null), .. Prefetch(1024, 0),
        Data("directory/listings_prefetch_retry", 4096, 2, repo: null), .. Prefetch(4096)
    ];

    [Fact]
    public void WatchReportsCoverBothPassesAndKeepRepeatedExpirationsSeparate()
    {
        var audit = TraceAudit.Read([
            .. WatchStart(), .. WatchCounters(), Region("region_leave"), Exit(),
            .. Start(), Data("rebuild_bypass", 1), Region("region_enter"), .. Prefetch(4096),
            Data("directory/prefetch_attempted", 50, 2), Data("directory/prefetched", 42, 2),
            Data("directory/prefetch_scopes", 1, 2, repo: null), Data("directory/prefetch_unused", 4, 2, repo: null),
            Region("region_leave"), Exit()
        ]);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(2, audit.Covered);
        Assert.Equal(3, audit.PrefetchPlans);
        Assert.Equal(1, audit.PrefetchWalks);
        Assert.Equal(5000, audit.PrefetchAttempted);
        Assert.Equal(4900, audit.Prefetched);
        Assert.Equal(400, audit.PrefetchUnused);
        Assert.Equal(4500, audit.PrefetchCovered);
        Assert.Equal(120, audit.PrefetchSkipped);
        Assert.Equal(4600, audit.PrefetchAccepted);
        Assert.Equal(5001, audit.PrefetchExpired);
        Assert.Equal(8, audit.PrefetchScopes);
        Assert.Equal(4, audit.PrefetchInvalidated);
        Assert.Equal(6, audit.PrefetchSubscopes);
        Assert.Equal(1, audit.PrefetchAcceptFirst);
        Assert.Equal(0, audit.PrefetchReadFirst + audit.PrefetchBorrowFirst);
        Assert.Equal(1, audit.ListingWalks);
        Assert.Equal(4000, audit.ListingsCovered);
        Assert.Equal(5001, audit.ListingsExpired);
        Assert.Equal(2, audit.ListingInvalidated);
        Assert.Equal(3, audit.ListingSubscopes);
        Assert.Null(audit.PrefetchRechecked);
        Assert.Null(audit.ListingsRechecked);
        Assert.Equal(0, audit.DirectoryHits + audit.DirectoryReused);
    }

    [Fact]
    public void PolicyRechecksAreOptionalForEachSourceAndCanExceedDistinctPages()
    {
        string end = Region("region_leave");
        var zero = TraceAudit.Read([.. WatchStart(), .. WatchCounters(listingsRechecked: 0), end, Exit()]);
        Assert.Equal(0, zero.ExitCode);
        Assert.Null(zero.PrefetchRechecked);
        Assert.Equal(0L, zero.ListingsRechecked);
        // Trace2 retains the raw count even when it exceeds the activity field.
        const long large = (long)int.MaxValue + 1;
        var audit = TraceAudit.Read([
            .. WatchStart(), .. WatchCounters(prefetchRechecked: large), end,
            .. WatchWalk(), .. WatchCounters(prefetchRechecked: 8, listingsRechecked: 12), end, Exit(),
            .. WatchStart(), .. WatchCounters(listingsRechecked: 9000), end, Exit()
        ]);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(large + 8, audit.PrefetchRechecked);
        Assert.Equal(9012L, audit.ListingsRechecked);
        Assert.Equal(3 * 5001, audit.ListingsExpired);
        Assert.Equal(3 * 5001, audit.PrefetchExpired);
        Assert.Equal(3, audit.PrefetchAcceptFirst);
    }

    [Theory]
    [InlineData("prefetch", 11)]
    [InlineData("listings", 19)]
    public void RechecksBelongImmediatelyAfterTheirOwnWatchReport(string source, int next)
    {
        string[] counts = WatchCounters();
        string[] head = [.. WatchStart(), .. counts[..next]];
        string[] tail = [.. counts[next..], Region("region_leave"), Exit()];
        string key = "directory/" + source + "_rechecked";
        string count = Data(key, 1, 2, repo: null);
        string probe = Data("directory/" + source + "_child_probes", 24, 2, repo: null);
        var measured = TraceAudit.Read([.. head, count, probe, .. tail]);
        Assert.Equal(0, measured.ExitCode);
        Assert.Equal(24L, source == "prefetch" ? measured.PrefetchChildProbes : measured.ListingsChildProbes);
        Assert.Null(source == "prefetch" ? measured.ListingsChildProbes : measured.PrefetchChildProbes);
        Assert.Equal(2, TraceAudit.Read([.. head, probe, .. tail]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. head, count, probe, probe, .. tail]).ExitCode);
        Assert.Equal(0, TraceAudit.Read([.. head, Data("tracked/hits", 0, thread: "worker"), count,
            Data("tracked/checked", 1, thread: "worker"), .. tail]).ExitCode);
        Assert.Equal(1, TraceAudit.Read([.. head, Data(key, -1, 2, repo: null), .. tail]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. head, Data(key, 1, 2), .. tail]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. head, count, count, .. tail]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. head, Data("other", 0, 2), count, .. tail]).ExitCode);
        var split = TraceAudit.Read([.. WatchStart(), .. counts, Region("region_leave"),
            Region("region_enter"), count, Region("region_leave"), Exit()]);
        Assert.Equal(2, split.ExitCode);
        Assert.Null(split.PrefetchRechecked);
        Assert.Null(split.ListingsRechecked);
    }

    [Theory]
    [InlineData("prefetch_covered", 5121)]
    [InlineData("prefetch_skipped", 121)]
    [InlineData("prefetched", 5001)]
    [InlineData("prefetch_accepted", 4901)]
    [InlineData("prefetch_accepted", 4499)]
    [InlineData("prefetch_unused", 4901)]
    [InlineData("prefetch_scoped_used", 4501)]
    [InlineData("prefetch_invalidated", 9)]
    [InlineData("prefetch_subscopes", 9)]
    [InlineData("prefetch_subscopes", 0)]
    [InlineData("prefetch_stage", 0)]
    [InlineData("prefetch_stage", 3)]
    [InlineData("prefetch_stage", 4)]
    [InlineData("listings_covered", 4097)]
    [InlineData("listings_invalidated", 5)]
    [InlineData("listings_subscopes", 5)]
    [InlineData("listings_subscopes", 0)]
    [InlineData("listings_expired", -1)]
    public void ImpossibleWatchTotalsAreContradictions(string field, int n)
    {
        var audit = TraceAudit.Read([.. WatchStart(), .. WatchCounters(field, n), Region("region_leave"), Exit()]);
        Assert.Equal(1, audit.ExitCode);
        Assert.Equal(0, audit.Incomplete);
    }

    [Theory]
    [InlineData(0, 1, 0)]
    [InlineData(1, 0, 200)]
    [InlineData(3, 1, 0)]
    public void ShallowTreeRejectionsNeedNoBranchWatchesOrExpiredOpens(int stage, int done, int skipped)
    {
        string Counter(string key, int n = 0) => Data("directory/prefetch_" + key, n, 2, repo: null);
        var audit = TraceAudit.Read([
            .. Start(), Data("rebuild_partial", 1), Region("region_enter"),
            Region("region_enter", "fastgit", "directory-prefetch", nesting: 2),
            Region("region_leave", "fastgit", "directory-prefetch", nesting: 2),
            Data("directory/prefetch_attempted", done, 2), Data("directory/prefetched", done, 2),
            Counter("scopes"), Counter("scoped_used"), Counter("covered"), Counter("skipped", skipped),
            Counter("accepted", done), Counter("expired"), Counter("invalidated"), Counter("stage", stage),
            Counter("subscopes"), Counter("rechecked", done * 5), Counter("unused", done),
            Region("region_leave"), Exit()
        ]);
        Assert.Equal(0, audit.ExitCode);
        Assert.Equal(0, audit.PrefetchPlans);
        Assert.Equal(1, audit.PrefetchWalks);
        Assert.Equal(skipped, audit.PrefetchSkipped);
        Assert.Equal(stage == 1 ? 1 : 0, audit.PrefetchReadFirst);
        Assert.Equal(stage == 3 ? 1 : 0, audit.PrefetchBorrowFirst);
        Assert.Equal(0, audit.PrefetchInvalidated);
        Assert.Equal((long)done * 5, audit.PrefetchRechecked);
    }

    [Fact]
    public void WatchReportsCannotBeSplitOrCompletedByAnotherWalk()
    {
        string[] counts = WatchCounters();
        string[] end = [Region("region_leave"), Exit()];
        for (int i = 0; i < counts.Length; i++)
        {
            // Each new group is optional as a whole, never piecemeal.
            var audit = TraceAudit.Read([.. WatchStart(), .. counts[..i], .. counts[(i + 1)..], .. end]);
            Assert.Equal(2, audit.ExitCode);
            Assert.Equal(0, audit.PrefetchWalks + audit.ListingWalks);
        }
        Assert.Equal(2, TraceAudit.Read([.. WatchStart(), .. counts[..7],
            Data("directory/prefetch_expired", 0, 2), .. counts[8..], .. end]).ExitCode);
        Assert.Equal(2, TraceAudit.Read([.. WatchStart(), .. counts[..15], Region("region_leave"),
            Region("region_enter"), .. counts[15..], .. end]).ExitCode);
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
    public void DuplicateCountersAndInvalidSurrogatesDoNotMaskLaterEvidence()
    {
        const string duplicate = """
            {"event":"data","sid":"a","thread":"main","nesting":2,"category":"fastgit","key":"directory/prefetch_stage","value":"99","\u0076alue":"0"}
            """;
        const string invalid = """{"event":"\ud800","sid":"private"}""";
        var result = TraceAudit.Read([
            .. Start(), Data("rebuild_partial", 1), duplicate, Exit(), invalid,
            .. Start("b"), Data("tracked/hits", 1, sid: "b"), Data("tracked/checked", 2, sid: "b"), Exit("b")
        ]);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal(2, result.Malformed);
        Assert.Equal(1, result.TrackedHits);
        Assert.Equal(2, result.TrackedChecked);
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
