using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// The service chooses a new file for each offer. An all-zero descriptor
// keeps an unavailable remote handoff distinct from a local one.
internal readonly record struct SessionTransfer(Guid Nonce, FileIdentity Identity)
{
    internal const int Size = 40;

    internal byte[] Encode()
    {
        byte[] bytes = new byte[Size];
        Nonce.TryWriteBytes(bytes);
        WriteUInt64LittleEndian(bytes.AsSpan(16), Identity.Volume);
        WriteUInt128LittleEndian(bytes.AsSpan(24), Identity.Id);
        return bytes;
    }

    internal static SessionTransfer? Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return null;
        if (bytes.Length != Size) throw new InvalidDataException();
        var nonce = new Guid(bytes[..16]);
        var identity = new FileIdentity(ReadUInt64LittleEndian(bytes[16..]), ReadUInt128LittleEndian(bytes[24..]));
        if ((nonce == default) != (identity == default)) throw new InvalidDataException();
        return new(nonce, identity);
    }
}

internal static partial class Service
{
    [LibraryImport("kernel32.dll")]
    private static partial int GetNamedPipeClientSessionId(SafePipeHandle handle, out int session);

    private static int? ClientSession(NamedPipeServerStream pipe) =>
        GetNamedPipeClientSessionId(pipe.SafePipeHandle, out int session) != 0 && session >= 0 ? session : null;

    // A ready signal is global. Only the service's local session can
    // inspect the page-file-backed inbox without a pipe. Never start or
    // wait for a service to identify a job, and never retry a stale tag.
    private static Packet Busy(string root, string name, CacheRequest? query, ReadOnlyMemory<byte> data)
    {
        var busy = Packet.Busy(name, out bool local);
        if (local) return busy;
        try
        {
            return Exchange(root, ServiceCommand.RebuildStatus, query == null ? default : data,
                default, out _, query: query, expectedEndpoint: name) ?? busy;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or
            InvalidDataException or OperationCanceledException or TimeoutException) { return busy; }
    }

    // The original Begin selected this endpoint. A sampled Git can leave
    // as soon as the small write enters the pipe buffer, even while the
    // service is finishing another request. Never wait for a reply.
    internal static void Sample(string endpoint, ForegroundSamples.Tag tag, string command,
        int entries, CommandActivity data)
    {
        using var pipe = OpenIdlePipe(endpoint, out _);
        if (pipe == null) return;
        byte[] bytes = new byte[RequestHeader + ForegroundSamples.SampleSize];
        new CacheHeader((int)ServiceCommand.Sample, ForegroundSamples.SampleSize).Write(bytes);
        Build.Value.CopyTo(bytes, CacheHeader.Size);
        ForegroundSamples.Encode(tag, command, entries, data).CopyTo(bytes, RequestHeader);
        using var deadline = new CancellationTokenSource(ProbeTimeoutMs);
        pipe.WriteAsync(bytes, deadline.Token).AsTask().GetAwaiter().GetResult();
    }

    internal sealed partial class Rebuild
    {
        // Hold the same unarmed frame across a missed first probe. An
        // offer alone never grants a ticket or starts an observation.
        private sealed record Offer(int Pid, CacheRequest Query, ProcessExit Client, TrackedHandoff Frame)
            : IDisposable
        {
            public void Dispose()
            {
                Client.Dispose();
                Frame.Revoke();
                Frame.Dispose();
            }
        }

        private readonly List<Offer> offers = [];
        private bool remoteOwner;

        internal SessionTransfer OfferTransfer(int pid, CacheRequest query, ForegroundSamples.Tag job)
        {
            if (!Active || Expired || query.Root != root || query.Handoff == default ||
                query.Kind != CacheKind.Tracked || job.Id != Id || pid <= 0 || pid == Pid) return default;
            if (pid == triggerPid)
            {
                if (!offerPending || !prepareWatch || !ReferenceEquals(query, request) ||
                    job.Phase != ForegroundSamples.Phase.Trigger || remoteOwner) return default;
                remoteOwner = true;
                handoff = TrackedHandoff.Offer(endpoint, query, Job, pid, out var owner);
                return owner;
            }
            if (!TrackedHandoff.CanSupplement(query) || job != Job) return default;
            for (int i = offers.Count - 1; i >= 0; i--)
            {
                var old = offers[i];
                if (old.Client.WaitOne(0))
                {
                    offers.RemoveAt(i);
                    old.Dispose();
                }
                else if (old.Pid == pid && old.Query.Handoff == query.Handoff) return default;
            }
            if (offers.Count + supplements.Count >= MaxSupplements ||
                supplements.Exists(item => item.Pid == pid && item.Frame.Id == query.Handoff)) return default;
            var client = new ProcessExit(pid);
            if (client.Matches && !client.WaitOne(0) &&
                TrackedHandoff.Offer(endpoint, query, Job, pid, out var transfer) is { } frame)
            {
                offers.Add(new(pid, query, client, frame));
                return transfer;
            }
            client.Dispose();
            return default;
        }

        private Offer? TakeOffer(int pid, CacheRequest query)
        {
            int index = offers.FindIndex(item => item.Pid == pid && item.Query.Handoff == query.Handoff);
            if (index < 0) return null;
            var offer = offers[index];
            offers.RemoveAt(index);
            var original = offer.Query;
            if (!offer.Client.WaitOne(0) && original.Version == query.Version &&
                original.Root == query.Root && original.GitDir == query.GitDir &&
                original.CommonDir == query.CommonDir && original.IndexPath == query.IndexPath &&
                original.Command == query.Command && original.Key.AsSpan().SequenceEqual(query.Key))
                return offer;
            offer.Dispose();
            return null;
        }
    }
}
