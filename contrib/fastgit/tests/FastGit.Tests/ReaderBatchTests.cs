using System.IO.Pipes;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

[Collection("Volume journal")]
public sealed class ReaderBatchTests
{
    private static CacheRequest Reader(string root, FileIdentity id = default)
    {
        string git = Path.Combine(root, ".git");
        return new(root, git, git, Path.Combine(git, "index"), new(id, 1, 2, 512, 9, 20),
            CacheKind.Tracked, new byte[CacheProtocol.KeySize]) { Command = 1, Handoff = Guid.NewGuid() };
    }

    [Fact]
    public void LateObservationUsesTheOriginalGateAndHintsCannotArmOrReviveIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        string name = Guid.NewGuid().ToString("N");
        var request = Reader(Path.GetFullPath("reader"));
        int pid = Environment.ProcessId;
        const long job = 7, next = job + (1L << 32);
        using var reader = TrackedHandoff.PrepareSupplement(name, request, job, pid)!;
        nint gate = reader.Gate;
        using var daemon = TrackedHandoff.Supplement(name, request.Handoff, job, pid,
            request.Version.Entries, client: false)!;
        using var other = TrackedHandoff.PrepareSupplement(name, request, next, pid)!;
        daemon.Notify();
        daemon.SetPeers(true);
        // Check the actual three words read by native preload workers.
        Assert.Equal(0, Marshal.ReadInt32(gate));
        Assert.Equal(1, Marshal.ReadInt32(gate, 4));
        Assert.Equal(1, Marshal.ReadInt32(gate, 8));
        Assert.False(reader.Stage([]));
        Assert.Null(TrackedHandoff.Supplement(name, request.Handoff, job, pid,
            request.Version.Entries, client: true));
        Assert.True(daemon.Arm());
        daemon.SetPeers(false);
        daemon.Notify();
        Assert.Equal(1, Marshal.ReadInt32(gate));
        Assert.Equal(2, Marshal.ReadInt32(gate, 4));
        Assert.Equal(0, Marshal.ReadInt32(gate, 8));
        Assert.True(reader.Observing);
        daemon.Revoke();
        daemon.Notify();
        daemon.SetPeers(true);
        Assert.False(reader.Observing);
        Assert.False(daemon.Arm());
        Assert.False(reader.Stage(new byte[20]));
        Assert.Null(TrackedHandoff.PrepareSupplement(name, request, job, pid));

        Assert.True(other.Waiting);
        Assert.Equal(0, Marshal.ReadInt32(other.Gate, 4));
        Assert.Equal(0, Marshal.ReadInt32(other.Gate, 8));
        Assert.True(other.Arm());
        Assert.True(other.Stage([]));
        Assert.True(other.Staged!.WaitOne(0));
        Assert.False(daemon.Staged!.WaitOne(0));
    }

    [Fact]
    public void OnlyListingProbesGrantListingTicketsAndCheckpointsAreByteBounded()
    {
        var listing = Reader(Path.GetFullPath("reader")) with
            { Kind = CacheKind.Listings, Key = [], Handoff = default, Command = 0 };
        Assert.Equal(CacheKind.Listings, CacheProtocol.Decode(CacheProtocol.Encode(listing)).Kind);
        Assert.Throws<InvalidDataException>(() =>
            CacheProtocol.Encode(listing with { Key = new byte[CacheProtocol.KeySize] }));
        var miss = new CacheHeader(0, Token: Guid.NewGuid(), Refs: true);
        var hit = miss with { Hit = true, Length = CacheProtocol.DataLimit, Extra = CacheProtocol.DirtyLimit };
        foreach (var reply in new[] { miss, hit })
        {
            Assert.True(reply.ValidReply(listing, progress: true));
            Assert.False(reply.ValidReply(listing));
            Assert.False((reply with { Token = default }).ValidReply(listing, progress: true));
            Assert.False((reply with { Sample = true }).ValidReply(listing, progress: true));
            Assert.False((reply with { Code = CacheHeader.Rebuilding }).ValidReply(listing, progress: true));
        }
        Assert.False((miss with { Length = 1 }).ValidReply(listing, progress: true));
        Assert.False((miss with { Extra = 1 }).ValidReply(listing, progress: true));
        Assert.False((miss with { Hit = true }).ValidReply(listing, progress: true));
        Assert.False((hit with { Length = hit.Length + 1 }).ValidReply(listing, progress: true));
        Assert.False((hit with { Extra = hit.Extra + 1 }).ValidReply(listing, progress: true));

        const int limit = 4 * 1024 * 1024;
        var batch = new CacheHeader((int)ServiceCommand.ListingCheckpoint, limit, Token: miss.Token);
        Assert.True(batch.ValidRequest());
        Assert.True((batch with { Length = sizeof(int) + 1 }).ValidRequest());
        foreach (int length in new[] { -1, 0, sizeof(int), limit + 1 })
            Assert.False((batch with { Length = length }).ValidRequest());
        Assert.False((batch with { Token = default }).ValidRequest());
        Assert.False((batch with { Extra = 1 }).ValidRequest());
        Assert.False((batch with { Hit = true }).ValidRequest());
        Assert.False((batch with { Refs = true }).ValidRequest());
        Assert.False((batch with { Sample = true }).ValidRequest());
    }

    [Fact]
    public async Task OnlyOtherReadersOfTheSameRebuildCanBorrowAndListingsSendNoJob()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("fastgit-reader-");
        string? previous = Git.InstallRoot;
        try
        {
            Git.InstallRoot = root.FullName;
            Directory.CreateDirectory(Path.GetDirectoryName(Git.ServiceExecutable)!);
            File.WriteAllBytes(Git.ServiceExecutable, []);
            File.WriteAllText(Git.BuildFile, "reader");
            var id = FileIdentity.At(root.FullName)!.Value;
            string name = Service.Id(root.FullName, id);
            using var running = new Mutex(false, name, Service.UserScope);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            var reader = Reader(root.FullName, id);
            var listing = reader with { Kind = CacheKind.Listings, Key = [], Handoff = default, Command = 0 };
            var job = ForegroundSamples.Tag.Job(0x100000007, Environment.ProcessId + 1, "cold start");
            // These rejected probes must leave the only listener free.
            Task? first = pipe.WaitForConnectionAsync(limit.Token);
            Assert.Null(Service.BorrowTracked(reader, name, job with { Phase = ForegroundSamples.Phase.Trigger }));
            Assert.Null(Service.BorrowTracked(reader, name, job with { Owner = Environment.ProcessId }));
            Assert.Null(Service.BorrowTracked(reader, name + ".other", job));
            Assert.Null(Service.Begin(listing, out _, worker: true));
            Assert.False(first.IsCompleted);

            var hit = new CacheHeader(0, 2, Hit: true, Sample: true);
            Task<CacheReply?> Borrow(ForegroundSamples.Tag reply) => Exchange(
                () => Service.BorrowTracked(reader, name, job), CacheProtocol.Encode(reader),
                new(hit, [1, 1], [], reply), job.Id);
            Assert.Null(await Borrow(job with { Id = 7 }));
            Assert.Null(await Borrow(job with { Owner = job.Owner + 1 }));
            Assert.Null(await Borrow(job with { Phase = ForegroundSamples.Phase.Trigger }));
            var borrowed = await Borrow(job);
            Assert.NotNull(borrowed);
            Assert.Equal(job, borrowed.Job);
            Assert.Equal(new byte[] { 1, 1 }, borrowed.Data);
            Assert.Equal(Guid.Empty, borrowed.Token);

            var ticket = Guid.NewGuid();
            var walk = await Exchange(() => Service.Begin(listing, out _), CacheProtocol.Encode(listing),
                new(new(0, Token: ticket), [], []), 0);
            Assert.NotNull(walk);
            Assert.False(walk.Hit);
            Assert.Equal(ticket, walk.Token);
            byte[] page = [1, 0, 0, 0, 0, 0, .. "a/"u8, 0, 0];
            Assert.True(await Exchange(() => Service.ListingCheckpoint(root.FullName, ticket, page),
                page, Service.Packet.Empty(0), null, ticket));

            async Task<T> Exchange<T>(Func<T> client, byte[] data, Service.Packet reply, long? expectedJob,
                Guid token = default)
            {
                const int offset = CacheHeader.Size + CacheHeader.BuildSize;
                int prefix = expectedJob.HasValue ? sizeof(long) : 0;
                var command = expectedJob.HasValue ? ServiceCommand.RebuildRead : ServiceCommand.ListingCheckpoint;
                byte[] frame = new byte[offset + prefix + data.Length];
                int size = CacheHeader.Size + (reply.Header.Tagged ? ForegroundSamples.Tag.Size : 0);
                byte[] response = [.. new byte[size], .. reply.Data, .. reply.Extra];
                reply.Header.Write(response);
                if (reply.Header.Tagged) reply.Job.Write(response.AsSpan(CacheHeader.Size));
                var listening = first ?? pipe.WaitForConnectionAsync(limit.Token);
                first = null;
                var pending = Task.Run(client);
                await listening;
                await pipe.ReadExactlyAsync(frame, limit.Token);
                await pipe.WriteAsync(response, limit.Token);
                var result = await pending.WaitAsync(limit.Token);
                Assert.Equal(new CacheHeader((int)command, data.Length, Token: token), CacheHeader.Read(frame));
                if (expectedJob is long expected)
                    Assert.Equal(expected, ReadInt64LittleEndian(frame.AsSpan(offset)));
                Assert.Equal(data, frame[(offset + prefix)..]);
                pipe.Disconnect();
                return result;
            }
        }
        finally
        {
            Git.InstallRoot = previous;
            root.Delete(true);
        }
    }
}
