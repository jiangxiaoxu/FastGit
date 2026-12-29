#if FASTGIT_CLIENT
using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal static unsafe partial class NativeClient
{
    private static string CacheRoot(byte* root) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Argument(root)));

    private static volatile bool lfsUnavailable;

    [UnmanagedCallersOnly(EntryPoint = "fastgit_lfs_clean_v2")]
    public static int LfsClean(char* dllPath, char* worktree, char* relativePath, byte* record,
        int allowFill, char* mediaPath)
    {
        try
        {
            if (lfsUnavailable || (uint)allowFill > 1 || dllPath == null || worktree == null ||
                relativePath == null || record == null ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FASTGIT_BYPASS")) ||
                Environment.ProcessPath is not { } image ||
                !image.EndsWith(@"\ucrt64\bin\git-lfs.exe", StringComparison.OrdinalIgnoreCase) ||
                Git.BundleRoot(image) is not { } install ||
                !Path.Combine(install, @"ucrt64\bin\fastgit-client.dll")
                    .Equals(new string(dllPath), StringComparison.OrdinalIgnoreCase) ||
                File.Exists(Path.Combine(install, ".fastgit-update", "pending"))) return 0;

            string root = new(worktree);
            string path = new string(relativePath).Replace('\\', '/');
            var bytes = new Span<byte>(record, LfsCleanCache.RecordSize);
            if (!Path.IsPathFullyQualified(root) || root[1] != ':' ||
                !LfsCleanCache.ValidPath(path) || ReadInt64LittleEndian(bytes[24..]) < 1024 * 1024)
                return 0;
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (JournalFence.GetVolumeFormat(root) != "ReFS") return 0;
            string? media = mediaPath == null ? null : new string(mediaPath).Replace('/', '\\');
            if (media != null && !LfsCleanCache.ValidMedia(media, bytes[48..],
                ReadUInt64LittleEndian(bytes))) return 0;
            Git.InstallRoot = install;
            return Service.LfsClean(root, path, bytes, allowFill == 1, media);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException or
            IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // A busy or unavailable daemon should cost at most one probe
            // for the entire filter process.
            lfsUnavailable = true;
            return 0;
        }
        catch (Exception) { return 0; }
    }

    // Hash Git's existing mapping once, without copying the index over
    // the pipe. On Windows this uses the system SHA-256 implementation.
    [UnmanagedCallersOnly(EntryPoint = "fastgit_index_digest_v1")]
    public static int IndexDigest(byte* data, int length, byte* digest)
    {
        try
        {
            if (data == null || digest == null || length <= 0) return 0;
            SHA256.HashData(new ReadOnlySpan<byte>(data, length),
                new Span<byte>(digest, SHA256.HashSizeInBytes));
            return 1;
        }
        catch (Exception) { return 0; }
    }

    // Git owns the publication buffers until this synchronous call
    // returns. The pipe completes or cancels its writes before then.
    private sealed class BorrowedBuffer(byte* data, int length) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => new(data, length);
        public override MemoryHandle Pin(int elementIndex = 0)
        {
            if ((uint)elementIndex > length) throw new ArgumentOutOfRangeException(nameof(elementIndex));
            return new MemoryHandle(data + elementIndex);
        }
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    // The private stat helper is a separate process and only publishes
    // tickets returned to this PID. No foreground Git acquires its role.
    private static bool rebuildWorker;
    private static string? activityName;
    private static int activityEntries = -1;
    private static bool receivedTicket;
    private static ForegroundSamples.Tag activityTag;
    private static TrackedHandoff? handoff;
    private static PendingReader? pendingJoin;

    // A cold FSCache peer only consumes results. If its first idle open
    // raced service startup, the owner may still have no peer to notify.
    // Native probes are paced by the reader's own scan (at most eight).
    // Retry registration around 1/4 and 1/2 even without a progress hint.
    private sealed class PendingReader(CacheRequest request, string endpoint, ForegroundSamples.Tag job, bool fsCache)
    {
        private int probes;

        internal byte[]? Borrow(string root, Guid token, int entries)
        {
            if (request.Handoff != token || request.Root != root || request.Version.Entries != entries ||
                fsCache && ++probes is not (1 or 3 or 5) && !Service.Rebuild.HasProgress(endpoint)) return null;
            return Service.BorrowTracked(request, endpoint, job)?.Data;
        }
    }

    // Called once at Git's normal exit, only for sampled or slow commands.
    // The local inbox requires no pipe. A different session can only post
    // one bounded sample to an idle listener at the original endpoint.
    [UnmanagedCallersOnly(EntryPoint = "fastgit_command_activity_v5")]
    public static void CommandFinished(byte* command, CommandActivity* data)
    {
        if (activityName == null || command == null || data == null || rebuildWorker) return;
        try
        {
            using var inbox = ForegroundSamples.Open(activityName);
            if (inbox != null) inbox.Post(activityTag, Argument(command), activityEntries, *data);
            else Service.Sample(activityName, activityTag, Argument(command), activityEntries, *data);
        }
        catch (Exception) { } // Diagnostics never change Git's exit.
        finally { activityName = null; }
    }

    // The gate is borrowed until the final publication. Its address never
    // aliases a bitmap or the separate, caller-owned recheck allocation.
    private static int Attach(TrackedHandoff transfer, Span<byte> output, ulong volume)
    {
        handoff = transfer;
        transfer.Id.TryWriteBytes(output);
        WriteUInt64LittleEndian(output[40..], volume);
        WriteUInt64LittleEndian(output[56..], (ulong)transfer.Gate);
        return transfer.IsSupplement ? 4 : 3;
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_cache_begin_v7")]
    public static int CacheBegin(byte* worktree, byte* gitDir, byte* commonDir,
        byte* index, byte* version, int kind, byte* key, int keyLength, byte* reply)
    {
        if (reply == null) return 0;
        var output = new Span<byte>(reply, 64);
        output.Clear();
        byte* block = null;
        try
        {
            if (worktree == null || gitDir == null || commonDir == null ||
                index == null || version == null || (uint)keyLength > CacheProtocol.RequestLimit ||
                key == null && keyLength != 0) return 0;
            string root = CacheRoot(worktree);
            string DirectoryPath(byte* path) => Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Argument(path), root));
            // FASTGIT_LOCAL_FSCACHE describes the current preload, not
            // the helper's eventual plan or any shared stat key.
            const int localFsCache = 0x800;
            bool offer = (kind & (0xffff ^ localFsCache)) == (0x600 | (int)CacheKind.Tracked) &&
                !receivedTicket && handoff == null;
            var request = new CacheRequest(root, DirectoryPath(gitDir),
                DirectoryPath(commonDir), Path.GetFullPath(Argument(index), root),
                CacheProtocol.ReadVersion(new(version, CacheProtocol.VersionSize)),
                (CacheKind)(kind & 0xf0ff), new ReadOnlySpan<byte>(key, keyLength).ToArray())
                { Command = kind >> 16, Handoff = offer ? Guid.NewGuid() : default };
            rebuildWorker = (kind & 0x100) != 0;
            (string Name, ulong Volume) endpoint = default;
            CacheReply? cache;
            try
            {
                cache = Service.Begin(request, out endpoint, worker: rebuildWorker,
                    allowProgress: (kind & 0x200) != 0);
            }
            finally
            {
                // A timeout after endpoint resolution may be the slowest
                // command in the whole log. Retain its original endpoint.
                if (!rebuildWorker && endpoint.Name != null)
                {
                    activityName ??= endpoint.Name;
                    if (request.Version.Entries >= 0) activityEntries = request.Version.Entries;
                }
            }
            if (cache?.Code == CacheHeader.Rebuilding)
            {
                // This separate allocation can only request more Git work.
                // It belongs to the caller even on a bypass. The gate below
                // still belongs to the handoff, never to CacheFree.
                if (!rebuildWorker && cache.Data.Length != 0 &&
                    CacheProtocol.ValidRecheck(request, cache.Data, cache.Job, Environment.ProcessId, endpoint.Volume))
                {
                    block = (byte*)NativeMemory.Alloc((nuint)cache.Data.Length);
                    cache.Data.CopyTo(new Span<byte>(block, cache.Data.Length));
                    WriteUInt64LittleEndian(output[48..], (ulong)block);
                }
                activityTag = receivedTicket ? cache.Job with { Phase = ForegroundSamples.Phase.Transition } : cache.Job;
                if (offer && request.Version.Id.Volume == endpoint.Volume)
                {
                    int pid = Environment.ProcessId;
                    if (activityTag.Phase == ForegroundSamples.Phase.Trigger && activityTag.Owner == pid &&
                        (cache.Transfer is { } source
                            ? TrackedHandoff.Accept(endpoint.Name, request, activityTag, pid, source)
                            : TrackedHandoff.Open(request, activityTag)) is { } owner)
                        return Attach(owner, output, endpoint.Volume);
                    // A peer may arrive before the daemon can accept a
                    // connection. Its workers start normally. Only work
                    // after a later successful Arm can be contributed.
                    if (activityTag.Phase == ForegroundSamples.Phase.Bypass && activityTag.Owner != pid &&
                        TrackedHandoff.CanSupplement(request) &&
                        (cache.Transfer is { } pending
                            ? TrackedHandoff.Accept(endpoint.Name, request, activityTag, pid, pending)
                            : TrackedHandoff.PrepareSupplement(endpoint.Name, request, activityTag.Id, pid)) is { } reader)
                    {
                        pendingJoin = new(request, endpoint.Name, activityTag, (kind & localFsCache) != 0);
                        return Attach(reader, output, endpoint.Volume);
                    }
                }
                return receivedTicket ? -3 : -1;
            }
            if (cache?.Code == CacheHeader.IndexOnly) return -2;
            if (cache == null) return 0;

            // Give Git one allocation with no managed pointers. Git can
            // keep it through the native read and release it on any path.
            int size = checked(cache.Data.Length + cache.Dirty.Length);
            if (size != 0)
            {
                block = (byte*)NativeMemory.Alloc((nuint)size);
                var bytes = new Span<byte>(block, size);
                cache.Data.CopyTo(bytes);
                cache.Dirty.CopyTo(bytes[cache.Data.Length..]);
            }
            cache.Token.TryWriteBytes(output);
            WriteUInt64LittleEndian(output[16..], (ulong)block);
            WriteInt32LittleEndian(output[24..], cache.Data.Length);
            WriteInt32LittleEndian(output[28..], cache.Dirty.Length);
            WriteInt32LittleEndian(output[32..], cache.Hit ? 1 : 0);
            WriteInt32LittleEndian(output[36..], cache.Refs ? 1 : 0);
            WriteUInt64LittleEndian(output[40..], endpoint.Volume);
            if (request.Kind != CacheKind.Listings) receivedTicket = true;
            if (cache.Sample) activityTag = cache.Job;
            // A later reader gets the ordinary read-only preview. Only
            // a mapping already armed for this exact request allows Git
            // to return independent positive checks of the missing bits.
            if (offer && cache.Hit && cache.Token == default && cache.Job.Phase == ForegroundSamples.Phase.Bypass &&
                request.Version.Id.Volume == endpoint.Volume && TrackedHandoff.CanSupplement(request))
            {
                var contribution = cache.Transfer is { } offered
                    ? TrackedHandoff.Accept(endpoint.Name, request, cache.Job, Environment.ProcessId, offered)
                    : TrackedHandoff.Supplement(endpoint.Name, request.Handoff, cache.Job.Id,
                        Environment.ProcessId, request.Version.Entries, client: true);
                if (contribution is { Observing: true }) return Attach(contribution, output, endpoint.Volume);
                contribution?.Dispose();
            }
            return cache.Sample ? 2 : 1;
        }
        catch (Exception)
        {
            NativeMemory.Free(block);
            output.Clear();
            return 0;
        }
    }

    // An MMF nonce resolves only to this pipe client's observation.
    // Ordinary fills retain their original publication ticket.
    [UnmanagedCallersOnly(EntryPoint = "fastgit_cache_checkpoint_v1")]
    public static int CacheCheckpoint(byte* worktree, byte* token, byte* data, int length)
    {
        try
        {
            if (rebuildWorker || worktree == null || token == null ||
                data == null || length is <= 0 or > CacheProtocol.CheckpointLimit || length % 20 != 0) return 0;
            Guid ticket = new(new ReadOnlySpan<byte>(token, 16));
            if (ticket == default || (handoff is { } frame ?
                ticket != frame.Id || !frame.Observing : !receivedTicket)) return 0;
            using var body = new BorrowedBuffer(data, length);
            return Service.Checkpoint(CacheRoot(worktree), ticket, body.Memory) ? 1 : 0;
        }
        catch (Exception) { return 0; }
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_listing_checkpoint_v1")]
    public static int ListingCheckpoint(byte* worktree, byte* token, byte* data, int length)
    {
        try
        {
            if (rebuildWorker || worktree == null || token == null || data == null ||
                length is <= sizeof(int) or > CacheProtocol.ListingCheckpointLimit) return 0;
            Guid ticket = new(new ReadOnlySpan<byte>(token, 16));
            if (ticket == default) return 0;
            using var body = new BorrowedBuffer(data, length);
            return Service.ListingCheckpoint(CacheRoot(worktree), ticket, body.Memory) ? 1 : 0;
        }
        catch (Exception) { return 0; }
    }

    // A late join can open a still-pending gate only once. All subsequent
    // probes refresh that exact observation, never start another window.
    [UnmanagedCallersOnly(EntryPoint = "fastgit_cache_refresh_v3")]
    public static int CacheRefresh(byte* worktree, byte* token, int entries, byte** bitmap)
    {
        if (bitmap == null) return 0;
        *bitmap = null;
        byte* block = null;
        try
        {
            if (rebuildWorker || worktree == null || token == null || CacheProtocol.HintBitmapSize(entries) == 0)
                return 0;
            Guid ticket = new(new ReadOnlySpan<byte>(token, 16));
            var frame = handoff;
            if (ticket == default || (frame != null ? ticket != frame.Id : !receivedTicket)) return 0;
            string root = CacheRoot(worktree);
            byte[]? reply;
            if (frame is { Waiting: true })
                reply = pendingJoin?.Borrow(root, ticket, entries);
            else
            {
                if (frame is { Observing: false }) return 0;
                reply = Service.RefreshTracked(root, ticket, entries);
            }
            if (frame is { Observing: false } || reply is not { Length: > 0 }) return 0;
            block = (byte*)NativeMemory.Alloc((nuint)reply.Length);
            reply.CopyTo(new Span<byte>(block, reply.Length));
            *bitmap = block;
            return 1;
        }
        catch (Exception)
        {
            NativeMemory.Free(block);
            return 0;
        }
    }

    // Only the private helper receives worker scheduling hints.
    [UnmanagedCallersOnly(EntryPoint = "fastgit_cache_progress_v1")]
    public static int CacheProgress(byte* worktree, byte* token, byte* data, int length,
        int entries, byte** hints)
    {
        if (hints == null) return 0;
        *hints = null;
        byte* block = null;
        try
        {
            if (!rebuildWorker || !receivedTicket || worktree == null || token == null || data == null ||
                length is <= 0 or > CacheProtocol.ProgressLimit || entries <= 0) return 0;
            Guid ticket = new(new ReadOnlySpan<byte>(token, 16));
            using var body = new BorrowedBuffer(data, length);
            var reply = Service.Progress(CacheRoot(worktree), ticket, body.Memory, entries);
            if (reply == null) return 0;
            if (reply.Length == 0) return 1;
            block = (byte*)NativeMemory.Alloc((nuint)reply.Length);
            reply.CopyTo(new Span<byte>(block, reply.Length));
            *hints = block;
            return 1;
        }
        catch (Exception)
        {
            NativeMemory.Free(block);
            return 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_cache_publish_v5")]
    public static int CachePublish(byte* worktree, byte* token, byte* data,
        int length, byte* extra, int extraLength, byte* timing)
    {
        try
        {
            if (worktree == null || token == null || (uint)length > CacheProtocol.DataLimit ||
                data == null && length != 0)
                return 0;
            Guid ticket = new(new ReadOnlySpan<byte>(token, 16));
            if (ticket == default) return 0;
            if (handoff is { } transfer && ticket == transfer.Id)
            {
                handoff = null;
                pendingJoin = null;
                // Only this mapping can carry raw directory pages here.
                // Ordinary publications still use the smaller rule limit.
                var pages = extra == null || (uint)extraLength > CacheProtocol.DataLimit
                    ? default : new ReadOnlySpan<byte>(extra, extraLength);
                using (transfer)
                    return (!transfer.IsSupplement || extraLength == 0) && transfer.Stage(new(data, length), pages) ? 1 : 0;
            }
            // An older helper used a missing timing prefix for progress.
            // Never consume the final publication ticket on such a call.
            if (rebuildWorker && timing == null || (uint)extraLength > CacheProtocol.ExtraLimit ||
                extra == null && extraLength != 0) return 0;
            using var body = new BorrowedBuffer(data, length);
            using var rules = new BorrowedBuffer(extra, extraLength);
            if (Service.Publish(CacheRoot(worktree), ticket, body.Memory, rules.Memory,
                timing == null ? default : FillTiming.Read(new(timing, FillTiming.Size)), rebuildWorker,
                out var job)) return 1;
            if (job == default) return 0;
            activityTag = job with { Phase = ForegroundSamples.Phase.Transition };
            return -1;
        }
        catch (Exception) { return 0; }
    }

    [UnmanagedCallersOnly(EntryPoint = "fastgit_cache_free_v1")]
    public static void CacheFree(void* block) => NativeMemory.Free(block);
}
#endif
