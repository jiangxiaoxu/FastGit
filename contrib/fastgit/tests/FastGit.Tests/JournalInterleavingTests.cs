using Xunit.Abstractions;
using static FastGit.JournalFenceTests;

namespace FastGit;

public sealed class JournalInterleavingTests(ITestOutputHelper output)
{
    // Cut at every boundary before either a directory move starts or the
    // last handle closes. This keeps one complete move in the last drain.
    private static IEnumerable<string> Cuts(string order)
    {
        for (int i = 0; i <= order.Length; i++)
        {
            yield return order.Insert(i, "|");
            if (i < order.Length && order[i] is 'D' or 'O') yield break;
        }
    }

    private static bool Legal(string order, Disturbance fault)
    {
        string steps = order.Replace("|", "");
        return steps.Length == order.Length - 1 && steps.Distinct().Count() == steps.Length &&
            steps.All(c => "CWFUDONREL".Contains(c)) &&
            steps.Where(c => "CWFUD".Contains(c)).SequenceEqual(steps.Contains('C') ? "CWFUD" : "UD") &&
            steps.Where(c => c is 'O' or 'N' or 'R').SequenceEqual("ONR") &&
            (!steps.Contains('C') || order[0] == '|') &&
            (fault != Disturbance.PathOverlap || order.IndexOf('U') > order.IndexOf('|')) &&
            (fault != Disturbance.ConflictingLink || steps.Contains('L')) &&
            Cuts(steps).Contains(order);
    }

    private static string? Failure(string order, Disturbance fault, out ReplayResult result)
    {
        result = default;
        try
        {
            result = ReplayJournal(order, fault, 16);
            if (ReplayJournal(order, fault, 1) != result) return "page split changed the result";
            // The expected bitmap follows from the original events, never
            // from the scopes chosen by the monitor. Even a fallback must
            // have observed the old ID and the unrelated write or alias.
            const int alias = 1, old = 2, keep = 8, descendant = 16, edit = 64;
            int byId = 0xff & ~old;
            if (order.Contains('E')) byId &= ~edit;
            if (order.Contains('L') && fault != Disturbance.ConflictingLink) byId &= ~alias;
            if (fault == Disturbance.ReturnedAncestor) byId &= ~descendant;
            if (result.ById != byId) return "file ID invalidation";
            if (result.Decision == "scoped")
            {
                if (fault != Disturbance.None) return "incomplete evidence accepted";
                if (order.IndexOf('L') > order.IndexOf('|')) return "unverified link accepted";
                // Retire both ends, the removed file's parent and the
                // modified file. Only keep, untouched alias/edit can remain.
                if (result.Live != (byId & (keep | alias | edit))) return "live invalidation";
            }
            if (result.Live != result.Published) return "late publication";
            // A known complete, independent move is a positive control.
            // Check where each conflicting version lost its evidence too.
            if (order.Contains('C') && !order.Contains('L'))
            {
                if (fault == Disturbance.None && result.Decision != "scoped")
                    return "complete independent move rejected";
                if (fault is Disturbance.Ancestor or Disturbance.ReturnedAncestor &&
                    result.Decision != "identity") return "ancestor identity not rejected";
                if (fault == Disturbance.PathOverlap && result.Decision != "boundaries")
                    return "overlapping scope not rejected";
            }
            return null;
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name} {e.Message}";
        }
    }

    private static ReplayResult Check(string order, Disturbance fault)
    {
        string? problem = Failure(order, fault, out var result);
        if (problem == null) return result;
        string minimal = EventOrders.Smallest(order, candidate =>
            candidate.Contains('C') == order.Contains('C') &&
            Legal(candidate, fault) && Failure(candidate, fault, out _) == problem);
        Assert.Fail($"{problem} in {fault}:{order} ({result}). Replay with FASTGIT_TEST_INTERLEAVING={fault}:{minimal}");
        return result;
    }

    [Fact]
    public void JournalInterleavingSafetyAndQueryCuts()
    {
        int orders = 0, runs = 0, scoped = 0, joint = 0, candidates = 0;
        Dictionary<string, string> examples = [];
        foreach (string extra in new[] { "", "L" })
        foreach (string order in EventOrders.Merge("UD", "ONR", "E", extra))
        {
            orders++;
            string? retained = null, rejected = null;
            foreach (var cut in Cuts(order))
            {
                foreach (var fault in Enum.GetValues<Disturbance>())
                {
                    if (fault == Disturbance.ConflictingLink && extra.Length == 0) continue;
                    if (fault is Disturbance.ReturnedAncestor or Disturbance.PathOverlap) continue;
                    var result = Check(cut, fault);
                    runs++;
                    if (fault != Disturbance.None) continue;
                    if (result.Decision == "scoped")
                    {
                        if (cut.IndexOf('U') > cut.IndexOf('|')) joint++;
                        retained ??= cut;
                        scoped++;
                    }
                    else rejected ??= cut;
                }
            }
            // A query cut can legitimately change available evidence.
            // Report extra work separately from a stale read or lost page.
            if (retained == null || rejected == null) continue;
            candidates++;
            string reason = ReplayJournal(rejected, Disturbance.None, 16).Decision;
            if (examples.ContainsKey(reason)) continue;
            string shortest = EventOrders.Smallest(order, steps =>
                Difference(steps, reason) != null);
            examples.Add(reason, Difference(shortest, reason)!);
        }
        Assert.Equal(480, orders); // 6! / (2! 3!) plus 7! / (2! 3!)
        Assert.InRange(joint, 1, scoped - 1);
        output.WriteLine($"{orders} orders, {runs} cases, two page layouts each, {scoped} scoped ({joint} joint), {candidates} cut differences.");
        foreach (var (reason, pair) in examples)
            output.WriteLine($"Investigate {reason}, scoped vs fallback: {pair}");
    }

    [Fact]
    public void JournalInterleavingMovesBeforeAndDuringCreation()
    {
        // Unlike a query cut these orders give the proof the exact same
        // complete records. Even every move before CREATE is in the drain.
        int scoped = 0;
        foreach (string order in EventOrders.Merge("CWFUD", "ONR"))
        {
            string trace = "|" + order + "E";
            foreach (var fault in Enum.GetValues<Disturbance>())
            {
                if (fault == Disturbance.ConflictingLink) continue;
                var result = Check(trace, fault);
                if (result.Decision == "scoped") scoped++;
            }
        }
        Assert.Equal(56, scoped); // 8! / (5! 3!)
        output.WriteLine($"{scoped} complete lifetime orders, including moves before creation.");
    }

    private static string? Difference(string steps, string reason)
    {
        if (!Legal("|" + steps, Disturbance.None)) return null;
        string? retained = null, rejected = null;
        foreach (var cut in Cuts(steps))
        {
            var result = ReplayJournal(cut, Disturbance.None, 16);
            if (result.Decision == "scoped") retained ??= cut;
            if (result.Decision == reason) rejected ??= cut;
        }
        return retained != null && rejected != null ? $"{retained} vs {rejected}" : null;
    }

    [Fact]
    public void JournalInterleavingShrinksTheSameFailedSuffixProof()
    {
        // Exercise the reducer against the real final identity check.
        // L and E are separated, neither changes the failed suffix.
        static bool FailsOnlyAtSuffix(string order) =>
            Legal(order, Disturbance.Suffix) &&
            ReplayJournal(order, Disturbance.None, 1).Decision == "scoped" &&
            ReplayJournal(order, Disturbance.Suffix, 1).Decision == "boundaries";
        const string original = "LU|OENDR";
        Assert.True(FailsOnlyAtSuffix(original));
        string minimal = EventOrders.Smallest(original, FailsOnlyAtSuffix);
        Assert.Equal("U|ONDR", minimal);
        Assert.True(FailsOnlyAtSuffix(minimal));
    }

    [Fact]
    public void JournalInterleavingReplay()
    {
        var text = Environment.GetEnvironmentVariable("FASTGIT_TEST_INTERLEAVING") ?? "None:|UONEDR";
        string[] parts = text.Split(':');
        Assert.Equal(2, parts.Length);
        var fault = Enum.Parse<Disturbance>(parts[0]);
        Assert.True(Legal(parts[1], fault), text);
        var result = Check(parts[1], fault);
        output.WriteLine($"{text} {result}");
    }
}
