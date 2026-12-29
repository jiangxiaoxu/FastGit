namespace FastGit;

internal static partial class Service
{
    internal sealed partial class Rebuild
    {
        // A reader owns one observation and one final frame. The same
        // nonce also identifies all its earlier checkpoints on the pipe.
        private const int MaxSupplements = 8;
        private readonly string endpoint;
        private readonly List<Supplement> supplements = [];
        private int foregroundOffers, foregroundBatches, foregroundRejected;
        private long foregroundVerified, workerVerified;
        private string? foregroundRejectReason;
        private (Guid Ticket, IndexVersion Version) progressHint;
        private int progressHintsSent;
        internal EventWaitHandle? SupplementSignal => supplements.Count == 0 ? null : supplements[0].Frame.Staged;

        private sealed record Supplement(ProcessExit Client, TrackedHandoff Frame, int Pid,
            CacheFills Fills, Guid Ticket, IndexVersion Version) : IDisposable
        {
            public void Dispose()
            {
                Fills.Cancel(Pid, Ticket);
                Client.Dispose();
                Frame.Revoke();
                Frame.Dispose();
            }
        }

        internal bool TryResolve(int pid, Guid nonce, out Guid token)
        {
            token = default;
            if (nonce == default) return false;
            if (pid == triggerPid && handoff is { Observing: true } owner && nonce == owner.Id)
                token = ownerToken;
            else
                foreach (var item in supplements)
                    if (item.Pid == pid && nonce == item.Frame.Id && item.Frame.Observing)
                    {
                        token = item.Ticket;
                        break;
                    }
            return token != default;
        }

        // Hints are private to the currently observing frames. A lone
        // foreground reader need never send an intermediate batch.
        private void UpdatePeers()
        {
            bool other = worker != null && !Published;
            handoff?.SetPeers(supplements.Count != 0);
            bool peers = other || handoff != null || supplements.Count > 1;
            foreach (var item in supplements) item.Frame.SetPeers(peers);
        }

        private void NotifyReaders(Guid source)
        {
            if (ownerToken != source) handoff?.Notify();
            foreach (var item in supplements)
                if (item.Ticket != source) item.Frame.Notify();
        }

        internal bool OfferSupplement(CacheFills fills, int pid, CacheRequest query,
            string key, byte[] borrowed, int missing)
        {
            if (!TrackedHandoff.CanSupplement(query)) return true;
            if (pid == triggerPid && request?.Handoff == query.Handoff) return false;
            for (int i = supplements.Count - 1; i >= 0; i--)
            {
                var old = supplements[i];
                if (old.Pid == pid && old.Frame.Id == query.Handoff)
                {
                    // A delayed reply may race a retry. Never reopen the
                    // same gate with a later start time.
                    return old.Frame.Observing && old.Version == query.Version &&
                        fills.Pending(pid, old.Ticket)?.Lend(borrowed) != null;
                }
                bool exited = old.Client.WaitOne(0);
                if (old.Frame.Ready)
                {
                    // The sender can exit between committing the frame
                    // and signalling it. Recover off this reader's pipe.
                    old.Frame.Staged!.Set();
                    continue;
                }
                if (!exited && fills.Owns(old.Pid, old.Ticket)) continue;
                supplements.RemoveAt(i);
                old.Dispose();
                RejectSupplement(exited ? "no records" : "stale ticket");
                UpdatePeers();
            }
            if (missing <= 0 || Expired || pid == Pid) return true;
            foregroundOffers++;
            if (supplements.Count == MaxSupplements)
            {
                RejectSupplement("capacity");
                return true;
            }

            ProcessExit client;
            TrackedHandoff? frame;
            if (query.OtherSession)
            {
                if (TakeOffer(pid, query) is not { } offered)
                {
                    RejectSupplement("transfer unavailable");
                    return true;
                }
                client = offered.Client;
                frame = offered.Frame;
            }
            else
            {
                // A confirmed reader takes precedence over an unarmed
                // remote offer. Keep both kinds within the same budget.
                if (supplements.Count + offers.Count == MaxSupplements)
                {
                    offers[0].Dispose();
                    offers.RemoveAt(0);
                }
                client = new ProcessExit(pid);
                frame = client.Matches && !client.WaitOne(0) ?
                    TrackedHandoff.Supplement(endpoint, query.Handoff, Id, pid, query.Version.Entries, client: false) : null;
                if (frame == null)
                {
                    client.Dispose();
                    RejectSupplement("transfer unavailable");
                    return true;
                }
            }
            var token = fills.Begin(pid, CacheKind.Tracked, key, hit: true,
                win32Names: query.Key[11] == 1, refresh: borrowed, frame: true);
            var pending = new Supplement(client, frame, pid, fills, token, query.Version);
            if (fills.Owns(pid, token) && frame.Arm())
            {
                supplements.Add(pending);
                UpdatePeers();
            }
            else
            {
                pending.Dispose();
                RejectSupplement("transfer unavailable");
            }
            return true;
        }

        private void ImportSupplements(Repository repository)
        {
            // Reset first, then inspect all frames. A concurrent Stage
            // either becomes visible here or leaves the event signalled.
            SupplementSignal!.Reset();
            while (true)
            {
                int i = supplements.FindIndex(item => item.Frame.Ready);
                if (i < 0) break;
                using var item = supplements[i];
                // Drain can revoke every other frame on a monitoring gap.
                supplements.RemoveAt(i);
                if (item.Frame.Read(out _) is not { } data) RejectSupplement("invalid records");
                else if (data.Length == 0) RejectSupplement("no records");
                else if (repository.ImportFrame(item.Pid, item.Ticket, item.Version,
                    data, [], out int added) is { } reason) RejectSupplement(reason);
                else Contributed(item.Ticket, item.Version, added);
            }
            UpdatePeers();
        }

        internal void Checkpoint(Guid source, IndexVersion version, int added, string? rejection = null)
        {
            foregroundOffers++;
            if (rejection != null) RejectSupplement(rejection);
            else Contributed(source, version, added);
        }

        private void Contributed(Guid source, IndexVersion version, int added)
        {
            foregroundBatches++;
            foregroundVerified += added;
            if (added == 0) return;
            Verified(added, final: true);
            NotifyReaders(source);
            // A later worker receives these bits in Begin. A running
            // worker takes a fresh copy on its next successful checkpoint.
            if (ScanningTracked && request is { Kind: CacheKind.Tracked } &&
                (request.Key[8] == 1 || request.Key[10] == 0) &&
                CanSendProgressHint(progressHintsSent, version.Entries, added))
                progressHint = (TrackedToken, version);
        }

        // The worker retains both maps until its threads join. Keep their
        // combined size within the original budget and send a second only
        // when this batch added at least a bitmap's worth of 20-byte records.
        internal static bool CanSendProgressHint(int sent, int entries, int added)
        {
            int size = CacheProtocol.HintBitmapSize(entries);
            return added > 0 && size > 0 && (sent == 0 ||
                sent == 1 && size <= CacheProtocol.ExtraLimit / 2 && 20L * added >= size);
        }

        internal bool TakeProgressHint(int pid, Guid ticket, in IndexVersion version)
        {
            if (progressHint.Ticket == default || progressHint.Ticket != ticket || ticket != TrackedToken ||
                progressHint.Version != version || !Active || !Readable || Published || Expired || Pid != pid)
                return false;
            progressHint = default;
            progressHintsSent++;
            return true;
        }

        private void RejectSupplement(string reason)
        {
            foregroundRejected++;
            foregroundRejectReason = reason;
        }

        private void DropSupplements(string reason)
        {
            progressHint = default;
            foreach (var offer in offers) offer.Dispose();
            offers.Clear();
            foreach (var item in supplements)
            {
                item.Dispose();
                RejectSupplement(reason);
            }
            supplements.Clear();
        }
    }
}
