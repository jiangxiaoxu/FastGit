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
        int? repo = 1) =>
        JsonSerializer.Serialize(new { @event, sid = "a", thread = "main", repo,
            nesting = 1, category, label }, Options);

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
