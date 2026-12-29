using System.Buffers;

namespace FastGit;

internal sealed partial class Repository
{
    // Keep observing worktree changes across an index read failure.
    // Probes must wait for a full reread and old fills cannot publish.
    private bool RejectIndex(IndexVersion? actual = null)
    {
        // A late reader may still be using a previous index. Decline
        // just that reader if the file still matches our generation.
        if (index != null && (actual == version.Metadata || actual == version))
            return false;
        BypassOnce(Bypass.Index, "index", "index unavailable");
        checkIndex = true;
        rebuild?.ObservationLost("index unavailable");
        fills.Clear();
        RevokePreloads("index");
        return false;
    }

    private static FileStream? OpenIndex(RepositoryLayout target, out IndexVersion actual)
    {
        FileStream? file = null;
        try
        {
            file = new(target.IndexPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 1, FileOptions.SequentialScan);
            actual = FileIdentity.IndexVersionOf(file, target.HashLength);
            return file;
        }
        catch (Exception e) when (Unavailable(e))
        {
            file?.Dispose();
            actual = default;
            return null;
        }
    }

    private bool CurrentIndex(RepositoryLayout target)
    {
        if (index == null || checkIndex) return false;
        using var file = OpenIndex(target, out var actual);
        if (file != null && actual != version.Metadata && rebuild is { ScanningTracked: true } job)
        {
            DeferWorkerIndex(job);
            return false;
        }
        if (file == null || actual != version.Metadata ||
            version.Id.Volume != watch!.RootIdentity.Volume &&
            !MatchesExternalIndex(file, target.IndexPath, version, index.Data))
            return RejectIndex();
        return true;
    }

    private void DeferWorkerIndex(Service.Rebuild job)
    {
        checkIndex = true;
        job.WithdrawProgress();
    }

    // The worktree journal cannot see writes on another volume. Probes
    // and publications lack a fresh digest from Git. Compare the bytes
    // under the same read handle, then rule out a concurrent replacement.
    internal static bool MatchesExternalIndex(FileStream file, string path,
        IndexVersion version, ReadOnlySpan<byte> remaining)
    {
        if (remaining.Length != version.Length) return false;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(remaining.Length, 256 * 1024));
        try
        {
            while (!remaining.IsEmpty)
            {
                var block = buffer.AsSpan(0, Math.Min(buffer.Length, remaining.Length));
                file.ReadExactly(block);
                if (!block.SequenceEqual(remaining[..block.Length])) return false;
                remaining = remaining[block.Length..];
            }
            return FileIdentity.IndexVersionOf(file, version.HashLength) == version.Metadata &&
                FileIdentity.At(path) == version.Id;
        }
        catch (Exception e) when (Unavailable(e)) { return false; }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    // Only a private helper may keep producing after an index update.
    // The ticket retains its original observation window and borrowed
    // mask. Never issue hints from this generation to an older helper.
    private Guid ContinuingWorker(GitIndex next, HashSet<string> changed, IndexVersion loaded)
    {
        if (rebuild is not { ScanningTracked: true, Pid: int pid } job) return default;
        job.WorkerIndexChanged = true;
        // A final publication has already consumed its own ticket.
        if (fills.Pending(pid, job.TrackedToken) is not { Kind: CacheKind.Tracked } worker) return default;
        if (watch is { HasJournal: true } && version.Id.Volume == watch.RootIdentity.Volume &&
            loaded.Id.Volume == version.Id.Volume && worker.Key == statKey &&
            index!.ChangedSlots(next, changed) is { } mask && worker.Lend(mask) != null)
            return job.TrackedToken;
        job.RevokeTracked(this, "index unavailable");
        return default;
    }

    private readonly record struct TrackedBatch(CacheFills.Ticket Ticket, CacheFills.Publication Changes,
        byte[] Data, byte[] Revoked, bool Positive);

    // The reader and the publisher each check identity on a real handle.
    // Even an unchanged version is reread after an observed index write.
    private bool ReadIndex(RepositoryLayout target, IndexVersion? request, out bool existing,
        TrackedBatch? batch = null)
    {
        existing = false;
        using var file = OpenIndex(target, out var actual);
        if (file == null) return RejectIndex();
        if (request is { } expected && expected.Metadata != actual)
            return RejectIndex(actual);

        if (index != null && !checkIndex && version.Metadata == actual &&
            (request == null || request == version))
        {
            existing = true;
            return true;
        }

        GitIndex next;
        IndexVersion loaded;
        HashSet<string>? changed;
        try
        {
            var retired = spare;
            spare = null;
            next = GitIndex.Read(file, target.HashLength, index, retired, out changed);
            loaded = actual.WithData(next);
            if (FileIdentity.IndexVersionOf(file, target.HashLength) != actual ||
                FileIdentity.At(target.IndexPath) != actual.Id)
                return RejectIndex();
            if (request != null && request != loaded)
            {
                spare = next;
                return RejectIndex(loaded);
            }
        }
        catch (Exception e) when (Unavailable(e))
        {
            return RejectIndex();
        }

        // A Git writer may have published only stat, TREE, FSMN or UNTR.
        // Carry forward clean positions only across equal persisted fields.
        if (index != null)
        {
            if (loaded != version)
            {
                // This is still the exact table checked by Git at Begin.
                // Validate the replacement first, then apply records,
                // revocations and the entire change window in OLD positions.
                // Only Transition is allowed to transfer any clean bits.
                if (batch is { } incoming && !MergeTracked(incoming.Ticket, incoming.Changes,
                        incoming.Data, incoming.Revoked, incoming.Positive))
                    return false;
                int clean = tracked?.Count ?? 0, views = directories.Count, dirty = 0;
                indexTransitions++;
                generation++;
                emptyBaseline = false;
                lastRejection = default;
                lastInvalidation = "index update";
                rebuild?.ObservationLost("index unavailable");
                fills.KeepOnly(ContinuingWorker(next, changed!, loaded));
                RevokePreloads("generation");
                tracked?.Transition(next, changed!);
                if (directories.Count != 0 && changed!.Count != 0)
                {
                    // An added path changes directory folding and the
                    // treatment of its ancestors. Git can still reuse the
                    // unaffected subtrees of an unrestricted listing.
                    if (index.DirectoryChanges(next, changed) is { } paths)
                        dirty = directories.Invalidate(paths);
                    else
                        DropDirectories();
                }
                Invalidation("index", lastInvalidation, clean - (tracked?.Count ?? 0),
                    views - directories.Count, changed!.Count, dirty);
            }
            else
            {
                existing = true;
                spare = next;
                checkIndex = false;
                bypassed &= ~Bypass.Index;
                return true;
            }
        }
        spare = index;
        index = next;
        version = loaded;
        checkIndex = false;
        bypassed &= ~Bypass.Index;
        watch!.SetIndex(version.Id);
        return true;
    }
}
