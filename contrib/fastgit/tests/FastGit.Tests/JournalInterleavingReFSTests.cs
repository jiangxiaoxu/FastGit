using Xunit.Abstractions;
using static FastGit.JournalFenceTests;

namespace FastGit;

public sealed class JournalInterleavingReFSTests(ITestOutputHelper output)
{
    private static readonly RefsFault[] ReplacementFaults = [
        RefsFault.None, RefsFault.MissingClose, RefsFault.MissingBasic, RefsFault.WrongTarget,
        RefsFault.Reappeared, RefsFault.NoBirth, RefsFault.Parent, RefsFault.Suffix
    ];
    private static readonly RefsFault[] DelayedFaults = [
        RefsFault.None, RefsFault.NoBirth, RefsFault.AsParent, RefsFault.JournalReset,
        RefsFault.LostPage, RefsFault.LostLink, RefsFault.Parent, RefsFault.Suffix,
        RefsFault.NoTerminalProof, RefsFault.WrongTarget, RefsFault.LateSuffix
    ];

    private static bool Legal(RefsView view, RefsFault fault, string order)
    {
        string Stream(string alphabet) => new(order.Where(alphabet.Contains).ToArray());
        if (view == RefsView.Replace)
            return ReplacementFaults.Contains(fault) &&
                order.All("BTXDSORAE".Contains) && order.Distinct().Count() == order.Length &&
                Stream("BTXD") is "BTD" or "BTXD" && Stream("ORA") == "ORA" &&
                (fault != RefsFault.NoBirth || order.Contains('X'));
        string[] groups = order.Split('|');
        bool late = order.Contains('C');
        return Enum.IsDefined(view) && DelayedFaults.Contains(fault) && groups.Length is 2 or 3 &&
            (fault != RefsFault.LostLink || groups.Length == 3) &&
            (fault is not (RefsFault.NoTerminalProof or RefsFault.WrongTarget or RefsFault.LateSuffix) || late) &&
            groups[0].All("ARUaru".Contains) && Stream("ARU") is "ARU" or "AU" &&
            Stream("aru") is "aru" or "au" &&
            groups.Skip(1).All(group => group.All("DdECc".Contains) && group.Any("Dd".Contains) &&
                group.Contains('C') == group.Contains('c')) &&
            Stream("Dd") is "Dd" or "dD" && Stream("CcE") is "" or "E" or "Cc";
    }

    // Derive the expected survivors from the starting worktree and the
    // operations. Do not read back the monitor's chosen scopes as the oracle.
    private static string? Problem(RefsView view, RefsFault fault, string order, out ReplayResult result)
    {
        result = default;
        try
        {
            bool replace = view == RefsView.Replace;
            ReplayResult Run(int width) => replace ? ReplayReplacement(order, fault, width)
                : ReplayDelayed(order, view, fault, width, retained: false);
            result = Run(64);
            ReplayResult split = Run(replace ? 1 : 4);
            if ((result.Decision == "scoped") != (split.Decision == "scoped"))
                return "page split changed acceptance";
            if (!replace && fault is not (RefsFault.JournalReset or RefsFault.LostPage or RefsFault.LostLink))
            {
                var retained = ReplayDelayed(order, view, fault, 1, retained: true);
                if ((retained.Decision == "scoped") != (result.Decision == "scoped"))
                    return "retained vs cached history acceptance";
                if (retained.Decision == "scoped" && retained != result)
                    return "retained vs cached history effects";
            }
            if (fault != RefsFault.None)
            {
                if (result.Decision == "scoped") return "unsafe acceptance";
                if (replace && split != result) return "page split changed rejection";
                if (fault is RefsFault.JournalReset or RefsFault.LostPage && result.Decision != "continuity")
                    return "missing continuity gate";
                if (fault == RefsFault.LostLink && (result.Decision != "publish" || split.Decision != "publish"))
                    return "unverified survivor retained after unlink expired";
                if (fault == RefsFault.NoTerminalProof && result.Decision != "LateWriteCapture" ||
                    fault == RefsFault.LateSuffix && result.Decision != "LateWriteConfirmation")
                    return "late writes rejected at " + result.Decision;
                return null;
            }
            if (result.Decision != "scoped") return "complete proof rejected at " + result.Decision;
            if (result != split) return "page split changed invalidation";
            const byte aliases = 3, edited = 4, one = 48, runs = 64, stage = 128;
            int byId = 0xff & ~(aliases | (order.Contains('E') ? edited : 0));
            int removed = view switch
            {
                RefsView.Replace => one | runs | stage,
                RefsView.SharedParent or RefsView.Neighbor => one,
                RefsView.SeparateParents => one | stage,
                _ => 0
            };
            if (order.Contains('C')) removed |= edited | runs;
            if (result.ById != byId) return "file ID revocation";
            if (result.Live != (byId & ~removed)) return "worktree scope";
            if (result.Live != result.Published) return "late publication";
            return null;
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name} {e.Message}";
        }
    }

    private static ReplayResult Check(RefsView view, RefsFault fault, string order)
    {
        string? problem = Problem(view, fault, order, out var result);
        if (problem == null) return result;
        string minimal = EventOrders.Smallest(order, candidate => Legal(view, fault, candidate) &&
            Problem(view, fault, candidate, out _) == problem);
        Assert.Fail($"{problem} in {view}:{fault}:{order} ({result}). " +
            $"Replay with FASTGIT_TEST_REFS={view}:{fault}:{minimal}");
        return result;
    }

    [Fact]
    public void JournalInterleavingTemporaryTreesAndReplacements()
    {
        int orders = 0, runs = 0;
        foreach (string tree in new[] { "BTD", "BTXD" })
        foreach (string order in EventOrders.Merge(tree, "ORA", "S"))
        {
            string trace = orders++ % 2 == 0 ? order : order.Insert(3, "E");
            foreach (var fault in ReplacementFaults)
            {
                if (fault == RefsFault.NoBirth && !order.Contains('X')) continue;
                Check(RefsView.Replace, fault, trace);
                runs++;
            }
        }
        Assert.Equal(420, orders); // 7! / (3! 3!) + 8! / (4! 3!)
        output.WriteLine($"{orders} orders, {runs} cases, whole and single-record pages.");
    }

    [Fact]
    public void JournalInterleavingDelayedDeletesAcrossWorktrees()
    {
        int orders = 0, runs = 0;
        static IEnumerable<string> Traces()
        {
            foreach (string prefix in EventOrders.Merge("ARU", "aru"))
            foreach (string closes in new[] { "Dd", "dED", "D|Ed", "d|D" })
                yield return prefix + "|" + closes;
            foreach (string prefix in new[] { "AaRrUu", "AaUu" })
            foreach (string closes in EventOrders.Merge("Dd", "Cc").Append("d|CDc"))
                yield return prefix + "|" + closes;
        }
        foreach (string trace in Traces())
        {
            orders++;
            foreach (var view in Enum.GetValues<RefsView>())
            {
                if (view == RefsView.Replace) continue;
                foreach (var fault in DelayedFaults)
                {
                    if (!Legal(view, fault, trace)) continue;
                    Check(view, fault, trace);
                    runs++;
                }
            }
        }
        Assert.Equal(94, orders);
        Assert.Equal(2968, runs);
        output.WriteLine($"{orders} orders, {runs} cases, four worktree views, cached and retained histories.");
    }

    [Fact]
    public void JournalInterleavingReplayReFS()
    {
        string text = Environment.GetEnvironmentVariable("FASTGIT_TEST_REFS") ?? "Replace:None:BTSXDORAE";
        string[] parts = text.Split(':');
        Assert.Equal(3, parts.Length);
        var view = Enum.Parse<RefsView>(parts[0]);
        var fault = Enum.Parse<RefsFault>(parts[1]);
        Assert.True(Legal(view, fault, parts[2]), text);
        output.WriteLine($"{text} {Check(view, fault, parts[2])}");
    }
}
