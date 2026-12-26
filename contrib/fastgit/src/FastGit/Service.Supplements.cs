namespace FastGit;

internal static partial class Service
{
    internal sealed partial class Rebuild
    {
        // A stats-only frame cannot advance a job or authorize a directory
        // handoff. Keep at most two frames so a reader warming its FSCache
        // need not exclude a direct reader. Others still get the bitmap.
        private const int MaxSupplements = 2;
        private readonly string endpoint;
        private readonly List<Supplement> supplements = [];
        private int foregroundOffers, foregroundBatches, foregroundRejected;
        private long foregroundVerified, workerVerified;
        private string? foregroundRejectReason;
        private (Guid Ticket, IndexVersion Version) progressHint;
        private int progressHintsSent;
        private EventWaitHandle? SupplementSignal => supplements.Count == 0 ? null : supplements[0].Frame.Staged;

        private sealed record Supplement(ProcessExit Client, TrackedHandoff Frame, int Pid,
            CacheFills Fills, Guid Ticket, IndexVersion Version, byte[] Borrowed) : IDisposable
        {
            public void Dispose()
            {
                Fills.Cancel(Pid, Ticket);
                Client.Dispose();
                Frame.Revoke();
                Frame.Dispose();
            }
        }

        internal void OfferSupplement(CacheFills fills, int pid, CacheRequest request,
            string key, byte[] borrowed, int missing)
        {
            if (!TrackedHandoff.CanSupplement(request) || missing <= 0 || Published ||
                Expired || pid == Pid) return;
            foregroundOffers++;
            // A short probe may time out before Git sees the reply. Never
            // wait for that process or let it block all subsequent offers.
            for (int i = supplements.Count - 1; i >= 0; i--)
            {
                var old = supplements[i];
                bool exited = old.Client.WaitOne(0);
                if (old.Frame.Ready)
                {
                    // The sender can exit between committing the frame
                    // and signalling it. Recover off this reader's pipe.
                    old.Frame.Staged!.Set();
                    continue;
                }
                if (!exited) continue;
                supplements.RemoveAt(i);
                old.Dispose();
                RejectSupplement("no records");
            }
            if (supplements.Count == MaxSupplements)
            {
                RejectSupplement("capacity");
                return;
            }

            var client = new ProcessExit(pid);
            var frame = client.Matches && !client.WaitOne(0) ?
                TrackedHandoff.Supplement(endpoint, request.Handoff, Id, pid, missing, client: false) : null;
            if (frame == null)
            {
                client.Dispose();
                RejectSupplement("transfer unavailable");
                return;
            }
            var token = fills.Begin(pid, CacheKind.Tracked, key, hit: true, win32Names: request.Key[11] == 1);
            var pending = new Supplement(client, frame, pid, fills, token, request.Version, borrowed);
            if (frame.Arm()) supplements.Add(pending);
            else
            {
                pending.Dispose();
                RejectSupplement("transfer unavailable");
            }
        }

        private void ImportSupplements(Repository repository)
        {
            // Reset first, then inspect all frames. A concurrent Stage
            // either becomes visible here or leaves the event signalled.
            SupplementSignal!.Reset();
            while (true)
            {
                int i = supplements.FindIndex(item => item.Frame.Ready);
                if (i < 0) return;
                using var item = supplements[i];
                // Drain can revoke every other frame on a monitoring gap.
                supplements.RemoveAt(i);
                if (item.Frame.Read(out _) is not { } data) RejectSupplement("invalid records");
                else if (data.Length == 0) RejectSupplement("no records");
                else if (repository.ImportSupplement(item.Pid, item.Ticket, item.Version, item.Borrowed,
                    data, out int added) is { } reason) RejectSupplement(reason);
                else
                {
                    foregroundBatches++;
                    foregroundVerified += added;
                    // The owner can contribute before the helper reads its
                    // index. Those bits already travel in Begin. Later,
                    // coalesce accepted contributions until the next checkpoint.
                    // FSCache still runs Git's lstat for the walk. It can
                    // omit the extra file ID and link-count verification.
                    if (TrackedToken != default &&
                        request is { Kind: CacheKind.Tracked } &&
                        (request.Key[8] == 1 || request.Key[8] == 0 && request.Key[10] == 0) &&
                        CanSendProgressHint(progressHintsSent, item.Version.Entries, added))
                        progressHint = (TrackedToken, item.Version);
                }
            }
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
            foreach (var item in supplements)
            {
                item.Dispose();
                RejectSupplement(reason);
            }
            supplements.Clear();
        }
    }
}
