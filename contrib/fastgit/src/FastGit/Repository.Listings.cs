namespace FastGit;

internal sealed partial class Repository
{
    // RAW1 contains only physical names and types. It carries no clean
    // bits, ignore decisions or index positions. A borrower's Git checks
    // its own index (including the ReFS child proof) before using a page.
    private bool ObserveListings(int pid)
    {
        if (watch is not { CanRetainWorktree: true } || !Drain(WatchRead.Lookup, pid)) return false;
        if (rebuild is not { Active: true } job) return true;
        // Before WatchTrigger has sampled the root we can only decline.
        // Once a sampled identity changes no ticket can span the move.
        if (!job.HasRootVersion) return false;
        if (job.StableRoot()) return !job.Expired;
        RevokeObservation();
        return false;
    }

    internal CacheReply? BorrowListings(int pid, CacheRequest request)
    {
        if (pid <= 0 || request.Kind != CacheKind.Listings || request.Key.Length != 0 ||
            request.Root != root || layout == null || request.GitDir != layout.GitDir ||
            request.CommonDir != layout.CommonDir || request.IndexPath != layout.IndexPath)
            return null;
        try
        {
            if (!ObserveListings(pid)) return null;
            var pages = directories.GetListings(out var dirty);
            // Optional contributions have no final publication. Let these
            // tickets expire before evicting a cold foreground fill.
            Guid token = fills.Begin(pid, CacheKind.Listings, "", hit: true);
            return new(token, pages != null, watch!.VolumeFormat == "ReFS", pages ?? [], dirty);
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache read unavailable");
            return null;
        }
    }

    internal bool TryListingCheckpoint(int pid, Guid token, byte[] data)
    {
        if (data.Length is 0 or > CacheProtocol.ListingCheckpointLimit ||
            fills.Pending(pid, token) is not { Kind: CacheKind.Listings } ticket)
            return false;
        try
        {
            // A drain can revoke the ticket. Replay the original window
            // only on first use or eviction. Every later change applies
            // directly to the stream, including between publications.
            if (!ObserveListings(pid) || !fills.Owns(pid, token)) return false;
            List<PathChange>? changes = directories.HasListings(token) ? [] : fills.ListingChanges(pid, token);
            return changes != null && directories.PutListings(data, changes, ticket.Start, token);
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache fill unavailable");
            return false;
        }
    }
}
