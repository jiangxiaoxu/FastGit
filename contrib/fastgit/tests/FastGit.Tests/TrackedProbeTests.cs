using System.IO.Pipes;

namespace FastGit;

[Collection("Volume journal")]
public sealed class TrackedProbeTests
{
    [Fact]
    public void OnlyCheckpointsCarryRecordsAndAllProbesRequireTheOriginalTicket()
    {
        var batch = new CacheHeader((int)ServiceCommand.TrackedCheckpoint, 20, Token: Guid.NewGuid());
        var refresh = new CacheHeader((int)ServiceCommand.TrackedRefresh, Token: batch.Token);
        foreach (var frame in new[] { batch, refresh })
        {
            Assert.True(frame.ValidRequest());
            Assert.False((frame with { Token = default }).ValidRequest());
            Assert.False((frame with { Extra = 1 }).ValidRequest());
            Assert.False((frame with { Hit = true }).ValidRequest());
            Assert.False((frame with { Refs = true }).ValidRequest());
            Assert.False((frame with { Sample = true }).ValidRequest());
        }
        Assert.False((refresh with { Length = 20 }).ValidRequest());
        const int limit = 131072 * 20;
        Assert.True((batch with { Length = limit }).ValidRequest());
        foreach (int length in new[] { -20, 0, 19, 21, limit + 20 })
            Assert.False((batch with { Length = length }).ValidRequest());
    }

    [Fact]
    public void InterruptedOrRejectedCheckpointsLeaveTheOriginalPublisherIntact() =>
        RepositoryFixture.WithIndex((repo, view) =>
        {
            var ticket = repo.Begin(1, view);
            if (ticket == null) return;
            var batch = new CacheHeader((int)ServiceCommand.TrackedCheckpoint, 20, Token: ticket.Token);
            using var partial = new MemoryStream(new byte[19]);
            Assert.Throws<EndOfStreamException>(() => Service.ReceiveBatchProbe(repo, 1, partial, batch, default));
            using var complete = new MemoryStream(new byte[20]);
            Assert.ThrowsAny<OperationCanceledException>(() =>
                Service.ReceiveBatchProbe(repo, 1, complete, batch, new CancellationToken(true)));
            // A complete frame still cannot use a directory ticket.
            Assert.NotEqual(0, Service.ReceiveBatchProbe(repo, 1, complete, batch, default).Header.Code);
            Assert.True(repo.Publish(1, ticket.Token, [7], []));
            Assert.Equal(new byte[] { 7 }, repo.Begin(2, view)!.Data);
        });

    // Accept exactly the pipe quota before stalling the next write.
    private sealed class PausedReader(int remaining) : MemoryStream
    {
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<(int Length, CancellationToken Deadline)> Writes = [];

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes.Add((buffer.Length, cancellationToken));
            remaining -= buffer.Length;
            return remaining < 0 ? new(Resume.Task.WaitAsync(cancellationToken)) : ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task AFullBitmapPlusHeaderNeverHoldsTheNextRequestBehindAPausedReader()
    {
        const int capacity = 128 * 1024;
        byte[] bitmap = new byte[CacheProtocol.HintBitmapSize(1048576)];
        Assert.Equal(capacity, bitmap.Length);
        List<Task> transfers = [];
        using var ack = new PausedReader(0);
        using var refresh = new PausedReader(capacity);
        using var worker = new PausedReader(capacity);
        var hit = new Service.Packet(new(0, bitmap.Length, Hit: true), bitmap, []);
        Assert.True(Service.SendReply(ack, ServiceCommand.TrackedCheckpoint, Service.Packet.Empty(0), transfers));
        Assert.True(Service.SendReply(refresh, ServiceCommand.TrackedRefresh, hit, transfers));
        Assert.True(Service.SendReply(worker, ServiceCommand.RebuildProgress,
            new(new(0, bitmap.Length), bitmap, []), transfers));
        using var next = new MemoryStream();
        Assert.True(Service.SendReply(next, ServiceCommand.Stats, Service.Packet.Empty(0), transfers));
        Assert.Equal(default, CacheHeader.Read(next.ToArray()));
        Assert.Equal(3, transfers.Count);
        foreach (var reader in new[] { refresh, worker })
        {
            Assert.Equal(CacheHeader.Size, reader.Writes[0].Length);
            Assert.Equal(capacity, reader.Writes[1].Length);
            Assert.Equal(reader.Writes[0].Deadline, reader.Writes[1].Deadline);
        }
        // The read and the ACK have short deadlines. The worker retains
        // its normal publication budget and can still finish afterwards.
        await Task.WhenAll(transfers.Take(2)).WaitAsync(TimeSpan.FromSeconds(2));
        foreach (var reader in new[] { ack, refresh })
            Assert.True(reader.Writes[0].Deadline.IsCancellationRequested);
        Assert.False(worker.Writes[0].Deadline.IsCancellationRequested);
        worker.Resume.SetResult();
        await transfers[2].WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task AnIdlePipeGetsDistinctRequestsAndOnlyExactAcknowledgementsAndBitmapsAreUsed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("fastgit-probes-");
        string? previous = Git.InstallRoot;
        try
        {
            Git.InstallRoot = root.FullName;
            Directory.CreateDirectory(Path.GetDirectoryName(Git.ServiceExecutable)!);
            File.WriteAllBytes(Git.ServiceExecutable, []);
            File.WriteAllText(Git.BuildFile, "tracked probes");
            string name = Service.Id(root.FullName, FileIdentity.At(root.FullName)!.Value);
            using var running = new Mutex(false, name, Service.UserScope);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ticket = Guid.NewGuid();
            byte[] records = new byte[20];
            records[4] = 1;
            bool Checkpoint() => Service.Checkpoint(root.FullName, ticket, records);
            byte[]? Refresh() => Service.RefreshTracked(root.FullName, ticket, 9);
            var hit = new CacheHeader(0, 2, Hit: true);
            using (Service.Rebuild.Reserve(name, out _))
            {
                Assert.True(Service.Rebuild.Busy(name));
                // A busy rebuild can still service probes on an idle pipe.
                // With no listener, neither probe can start a service.
                Assert.False(Checkpoint());
                Assert.Null(Refresh());
                // Occupy the only instance. Missing a probe cannot retire
                // the ticket or disconnect the client using the pipe.
                using (var held = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous))
                using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                    PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous))
                {
                    var listening = held.WaitForConnectionAsync(limit.Token);
                    await client.ConnectAsync(limit.Token);
                    await listening;
                    Assert.False(Checkpoint());
                    Assert.Null(Refresh());
                    Assert.True(held.IsConnected);
                }
                Assert.True(await Exchange(ServiceCommand.TrackedCheckpoint, Checkpoint, default, []));
                Assert.Equal(new byte[] { 1, 1 }, await Exchange(ServiceCommand.TrackedRefresh, Refresh, hit, [1, 1]));
            }
            Assert.False(await Exchange(ServiceCommand.TrackedCheckpoint, Checkpoint, new(0, 1), [1]));
            Assert.True(await Exchange(ServiceCommand.TrackedCheckpoint, Checkpoint, default, []));
            Assert.Null(await Exchange(ServiceCommand.TrackedRefresh, Refresh, hit, [1, 2]));
            Assert.Equal(new byte[] { 2, 0 }, await Exchange(ServiceCommand.TrackedRefresh, Refresh, hit, [2, 0]));
            Assert.Equal(new byte[] { 0, 0 }, await Exchange(ServiceCommand.TrackedRefresh, Refresh, hit, [0, 0]));

            async Task<T> Exchange<T>(ServiceCommand command, Func<T> client, CacheHeader reply, byte[] data)
            {
                // Match the daemon's pipe quotas. The client rejects a bad
                // ACK at the header and intentionally never reads its body.
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous,
                    4096, 128 * 1024);
                byte[] body = command == ServiceCommand.TrackedCheckpoint ? records : [];
                const int offset = CacheHeader.Size + CacheHeader.BuildSize;
                byte[] frame = new byte[offset + body.Length];
                byte[] response = [.. new byte[CacheHeader.Size], .. data];
                reply.Write(response);
                var listening = pipe.WaitForConnectionAsync(limit.Token);
                var result = Task.Run(client);
                await listening;
                await pipe.ReadExactlyAsync(frame, limit.Token);
                await pipe.WriteAsync(response, limit.Token);
                Assert.Equal(new CacheHeader((int)command, body.Length, Token: ticket), CacheHeader.Read(frame));
                Assert.Equal(body, frame[offset..]);
                return await result.WaitAsync(limit.Token);
            }
        }
        finally
        {
            Git.InstallRoot = previous;
            root.Delete(true);
        }
    }
}
