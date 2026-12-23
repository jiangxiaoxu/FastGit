#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace FastGit;

// Also loaded by PowerShell. Keep only counters, never argv, paths or output.
public sealed class TraceAudit
{
    public int Commands { get; private set; }
    public int Covered { get; private set; }
    public int RebuildBypasses { get; private set; }
    public int RebuildTransitions { get; private set; }
    public int RebuildPartials { get; private set; }
    public int Nonzero { get; private set; }
    public int Incomplete { get; private set; }
    public int Malformed { get; private set; }
    public int Violations { get; private set; }
    public string? FirstProblem { get; private set; }
    public int TrackedBatches { get; private set; }
    public int DirectoryBatches { get; private set; }
    public long TrackedHits { get; private set; }
    public long TrackedChecked { get; private set; }
    public long StagedEntries { get; private set; }
    public long StagedListings { get; private set; }
    public long StagedListingBytes { get; private set; }
    public long DirectoryHits { get; private set; }
    public long DirectoryReused { get; private set; }
    public long ListingsAvailable { get; private set; }
    public long ListingsReused { get; private set; }
    public long ListingScopes { get; private set; }
    public long ListingWatchChanges { get; private set; }
    public long ScopedListingOpens { get; private set; }
    public long ListingRetryCandidates { get; private set; }
    public int FileCopies { get; private set; }
    public long CopyBytes { get; private set; }
    public long ClonedBytes { get; private set; }
    public long IndexWrites { get; private set; }
    public int StatusCommands { get; private set; }
    public int StatusPrintedOnce { get; private set; }
    public int StatusWrites { get; private set; }
    public int AddCommands { get; private set; }
    public int AddWrites { get; private set; }
    public int ExitCode => Violations != 0 ? 1 :
        Covered == 0 || Incomplete != 0 || Malformed != 0 ? 2 : 0;

    // Each pair is emitted by adjacent calls on the same thread. Other
    // threads and even child commands may interleave their own records.
    private sealed record Pending(int Repo, int Depth, string Next, long Value,
        string? Source = null, long? Preload = null);

    private sealed class Walk
    {
        public int Repo;
        public bool Full, Scanned, Directories, Paths, HasListings;
        public long Opens, ScopedOpens, Scopes;
    }

    private sealed class Sample
    {
        public readonly Dictionary<string, Pending> Pairs = new();
        public readonly Dictionary<(string, int), Walk> Walks = new();
        public int Start, TrackedBatches, DirectoryBatches;
        public bool Partial, RebuildBypass, RebuildTransition, RebuildPartial;
        public long Hits, Checked, Full, Reused;
        public long StagedEntries, StagedListings, StagedListingBytes;
        public long ListingsAvailable, ListingsReused;
        public long ListingScopes, ListingWatchChanges, ScopedListingOpens, ListingRetryCandidates;
        public int Copies;
        public long CopyBytes, ClonedBytes;
        public int Writes, Prints;
        public string Command = "";
    }

    private readonly Dictionary<string, Sample> active = new();
    private int line;

    public static TraceAudit Read(IEnumerable<string> lines)
    {
        var audit = new TraceAudit();
        foreach (string text in lines)
        {
            audit.line++;
            if (string.IsNullOrWhiteSpace(text)) continue;
            try
            {
                using var json = JsonDocument.Parse(text);
                audit.Accept(json.RootElement);
            }
            catch (JsonException) { audit.Invalid(); }
        }
        foreach (var sample in audit.active.Values)
        {
            audit.Incomplete++;
            audit.FirstProblem ??= $"Line {sample.Start}: missing command exit";
        }
        audit.active.Clear();
        if (audit.Covered == 0)
            audit.FirstProblem ??= "No complete FastGit counters or rebuild markers";
        return audit;
    }

    private void Invalid()
    {
        Malformed++;
        FirstProblem ??= $"Line {line}: invalid Trace2 event";
        foreach (var sample in active.Values)
            sample.Pairs.Clear();
    }

    private void Check(bool valid, string rule)
    {
        if (valid) return;
        if (Violations++ == 0) FirstProblem = $"Line {line}: {rule}";
    }

    private static string Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()! : "";

    private static int Number(JsonElement item, string key) =>
        item.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number
            && field.TryGetInt32(out int n) ? n : -1;

    private void Accept(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) { Invalid(); return; }
        string kind = Text(item, "event"), sid = Text(item, "sid");
        if (sid.Length == 0 || kind.Length == 0) { Invalid(); return; }
        if (kind == "start")
        {
            if (active.ContainsKey(sid))
            {
                Incomplete++;
                FirstProblem ??= $"Line {line}: repeated command start";
            }
            active[sid] = new Sample { Start = line };
            return;
        }
        if (!active.TryGetValue(sid, out var sample))
        {
            if (kind is not ("exit" or "data" or "cmd_name" or "region_enter" or "region_leave"))
                return;
            Incomplete++;
            FirstProblem ??= $"Line {line}: missing command start";
            return;
        }
        if (kind == "exit")
        {
            active.Remove(sid);
            Finish(sample, Number(item, "code"));
            return;
        }
        string thread = Text(item, "thread"), category = Text(item, "category");
        string field = Text(item, "key");
        int depth = Number(item, "nesting"), repo = Number(item, "repo");
        if (sample.Pairs.Remove(thread, out var prior) &&
            (kind != "data" || category != "fastgit" || prior.Next != field ||
             prior.Repo != repo || prior.Depth != depth))
        {
            sample.Partial = true;
            prior = null;
        }
        if (kind == "cmd_name")
        {
            string name = Text(item, "name");
            sample.Command = name is "status" or "add" ? name : "";
            return;
        }

        if (kind == "data" && category == "index" && field == "write/cache_nr")
            sample.Writes++;
        if (kind == "region_enter" && category == "status" && Text(item, "label") == "print")
            sample.Prints++;
        if (category == "dir" && Text(item, "label") == "read_directory")
        {
            // A region's direct data has one more nesting level.
            if (repo <= 0 || depth <= 0 || thread.Length == 0) { sample.Partial = true; return; }
            var scope = (thread, depth + 1);
            if (kind == "region_enter")
            {
                if (sample.Walks.ContainsKey(scope)) sample.Partial = true;
                sample.Walks[scope] = new Walk { Repo = repo };
            }
            else if (kind == "region_leave")
            {
                if (!sample.Walks.Remove(scope, out var finished) || finished.Repo != repo ||
                    (finished.Full && (!finished.Directories || !finished.Paths)))
                    sample.Partial = true;
                else
                    Check(finished.ScopedOpens <= finished.Opens &&
                        (finished.ScopedOpens == 0 || finished.Scopes > 0),
                        "Scoped listing opens exceed protected reuse");
            }
            return;
        }
        if (kind != "data" || category is not ("fastgit" or "read_directory")) return;
        if (category == "read_directory" &&
            field is not ("directories-visited" or "paths-visited")) return;
        if (category == "fastgit" && field is not ("rebuild_bypass" or "rebuild_transition" or "rebuild_partial"
            or "cow/bytes" or "cow/cloned"
            or "tracked/hits" or "tracked/checked"
            or "tracked/handoff" or "tracked/handoff_listings" or "tracked/handoff_listing_bytes"
            or "tracked/by_name" or "tracked/fscache" or "directory/hit"
            or "directory/listings_available" or "directory/listings_reused"
            or "directory/listings_scopes" or "directory/listings_changed"
            or "directory/listings_scoped_used" or "directory/listings_prefetch_retry"
            or "directory/reused" or "directory/checks")) return;
        bool invalidRepo = field switch
        {
            "cow/bytes" or "cow/cloned" or "directory/reused" or "directory/checks" or
                "directory/listings_available" or "directory/listings_reused" or "directory/listings_scopes" or
                "directory/listings_changed" or "directory/listings_scoped_used" or
                "directory/listings_prefetch_retry" => item.TryGetProperty("repo", out _),
            // A later Begin includes the repo, while Publish omits it.
            "rebuild_transition" => repo <= 0 && item.TryGetProperty("repo", out _),
            _ => repo <= 0
        };
        if (depth <= 0 || thread.Length == 0 || invalidRepo)
        {
            sample.Partial = true;
            return;
        }
        if (!item.TryGetProperty("value", out var value) ||
            !long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n))
        {
            Invalid();
            return;
        }
        Counter(sample, thread, repo, depth, field, n, prior);
    }

    private void Counter(Sample sample, string thread, int repo, int depth,
        string field, long n, Pending? prior)
    {
        if (field == "rebuild_bypass")
        {
            // A command-level fallback is observable without a cache batch.
            Check(n == 1, "Invalid rebuild bypass");
            sample.RebuildBypass |= n == 1;
            return;
        }
        if (field == "rebuild_transition")
        {
            Check(n == 1, "Invalid rebuild transition");
            sample.RebuildTransition |= n == 1;
            return;
        }
        if (field == "rebuild_partial")
        {
            // Receiving verified positions does not imply a pathspec matched any.
            Check(n == 1, "Invalid partial rebuild reply");
            sample.RebuildPartial |= n == 1;
            return;
        }
        Check(n >= 0, "Negative counter");
        // Subtree counters omit repo. Attribute them to their enclosing
        // walk, but still require the hit and traversal data to match it.
        sample.Walks.TryGetValue((thread, depth), out var walk);
        switch (field)
        {
            case "cow/bytes":
                sample.Pairs[thread] = new(repo, depth, "cow/cloned", n);
                break;
            case "cow/cloned":
                if (prior == null) { sample.Partial = true; break; }
                Check(n <= prior.Value, "Cloned range exceeds source length");
                sample.CopyBytes += prior.Value;
                sample.ClonedBytes += n;
                sample.Copies++;
                break;
            case "tracked/by_name":
            case "tracked/fscache":
                sample.Pairs[thread] = new(repo, depth, "tracked/hits", 0, field, n);
                break;
            case "tracked/hits":
                sample.Pairs[thread] = new(repo, depth, "tracked/checked", n,
                    prior?.Source, prior?.Preload);
                break;
            case "tracked/checked":
                if (prior == null) { sample.Partial = true; break; }
                if (prior.Source == "tracked/fscache")
                    Check(prior.Preload == n, "Preload count differs from checks");
                if (prior.Source == "tracked/by_name")
                    Check(prior.Preload <= n, "Name checks exceed checks");
                sample.Hits += prior.Value;
                sample.Checked += n;
                sample.TrackedBatches++;
                break;
            case "tracked/handoff_listings":
                sample.Pairs[thread] = new(repo, depth, "tracked/handoff_listing_bytes", n);
                break;
            case "tracked/handoff_listing_bytes":
                if (prior == null) { sample.Partial = true; break; }
                Check((n == 0) == (prior.Value == 0) && prior.Value <= sample.Checked &&
                    prior.Value <= n, "Invalid directory handoff");
                sample.StagedListings += prior.Value;
                sample.StagedListingBytes += n;
                sample.Pairs[thread] = new(repo, depth, "tracked/handoff", n);
                break;
            case "tracked/handoff":
                if (sample.TrackedBatches == 0) { sample.Partial = true; break; }
                // A command may stage only tracked records. A listing payload,
                // when present, shares the same 64 MiB transfer.
                long bytes = prior?.Value ?? 0;
                const int limit = 64 * 1024 * 1024;
                Check(n <= sample.Checked && bytes is >= 0 and <= limit && n <= (limit - bytes) / 20,
                    "Invalid tracked handoff");
                sample.StagedEntries += n;
                break;
            case "directory/listings_available":
                if (walk == null) { sample.Partial = true; break; }
                walk.HasListings = n > 0;
                sample.ListingsAvailable += n;
                break;
            case "directory/listings_reused":
                if (walk == null || !walk.Scanned) { sample.Partial = true; break; }
                // A check-only visit and a later full visit can open the
                // same listing twice. No upper bound follows from its count.
                Check(n == 0 || walk.HasListings, "Directory listing used without an available page");
                walk.Opens += n;
                sample.ListingsReused += n;
                break;
            case "directory/listings_scopes":
                if (walk == null) { sample.Partial = true; break; }
                walk.Scopes += n;
                sample.ListingScopes += n;
                break;
            case "directory/listings_changed":
                // A poll can also occur inside a nested traversal region.
                Check(n == 1, "Invalid directory listing watch change");
                sample.ListingWatchChanges += n;
                break;
            case "directory/listings_scoped_used":
                if (walk == null) { sample.Partial = true; break; }
                walk.ScopedOpens += n;
                sample.ScopedListingOpens += n;
                break;
            case "directory/listings_prefetch_retry":
                if (walk == null) { sample.Partial = true; break; }
                Check(walk.HasListings && n > 0, "Empty directory listing retry");
                sample.ListingRetryCandidates += n;
                break;
            case "directory/reused":
                sample.Pairs[thread] = new(repo, depth, "directory/checks", n);
                break;
            case "directory/checks":
                if (prior == null || walk == null || walk.Directories || walk.Paths)
                {
                    sample.Partial = true;
                    break;
                }
                Check(n <= prior.Value, "Directory checks exceed reused subtrees");
                Check(!walk.Full && !walk.Scanned, "Multiple outcomes for one directory walk");
                walk.Scanned = true;
                sample.Reused += prior.Value;
                sample.DirectoryBatches++;
                break;
            case "directory/hit":
                if (walk == null || walk.Repo != repo) { sample.Partial = true; break; }
                if (walk.Directories || walk.Paths) { sample.Partial = true; break; }
                Check(n == 1 && !walk.Full && !walk.Scanned, "Invalid full directory hit");
                walk.Full = true;
                sample.Full++;
                sample.DirectoryBatches++;
                break;
            case "directories-visited":
            case "paths-visited":
                if (walk == null || walk.Repo != repo) { sample.Partial = true; break; }
                if (walk.Full) Check(n == 0, "Full directory hit traversed the worktree");
                if (field == "directories-visited") walk.Directories = true;
                else walk.Paths = true;
                break;
        }
    }

    private void Finish(Sample sample, int code)
    {
        if (code < 0 || sample.Partial || sample.Pairs.Count != 0 || sample.Walks.Count != 0)
        {
            Incomplete++;
            FirstProblem ??= $"Line {line}: incomplete command or counter pair";
            return;
        }
        Commands++;
        if (code != 0) Nonzero++;
        if (sample.RebuildBypass) RebuildBypasses++;
        if (sample.RebuildTransition) RebuildTransitions++;
        if (sample.RebuildPartial) RebuildPartials++;
        if (sample.Copies != 0 || sample.RebuildBypass || sample.RebuildTransition || sample.RebuildPartial ||
            sample.TrackedBatches != 0 || sample.DirectoryBatches != 0) Covered++;
        FileCopies += sample.Copies;
        CopyBytes += sample.CopyBytes;
        ClonedBytes += sample.ClonedBytes;
        TrackedBatches += sample.TrackedBatches;
        DirectoryBatches += sample.DirectoryBatches;
        TrackedHits += sample.Hits;
        TrackedChecked += sample.Checked;
        StagedEntries += sample.StagedEntries;
        StagedListings += sample.StagedListings;
        StagedListingBytes += sample.StagedListingBytes;
        DirectoryHits += sample.Full;
        DirectoryReused += sample.Reused;
        ListingsAvailable += sample.ListingsAvailable;
        ListingsReused += sample.ListingsReused;
        ListingScopes += sample.ListingScopes;
        ListingWatchChanges += sample.ListingWatchChanges;
        ScopedListingOpens += sample.ScopedListingOpens;
        ListingRetryCandidates += sample.ListingRetryCandidates;
        IndexWrites += sample.Writes;
        if (sample.Command == "status")
        {
            StatusCommands++;
            if (sample.Prints == 1) StatusPrintedOnce++;
            StatusWrites += sample.Writes;
        }
        if (sample.Command == "add")
        {
            AddCommands++;
            AddWrites += sample.Writes;
        }
    }
}
