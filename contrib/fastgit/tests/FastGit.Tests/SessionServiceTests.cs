using System.IO.Pipes;

namespace FastGit;

[Collection("Volume journal")]
public sealed class SessionServiceTests
{
    [Fact]
    public void CoordinationSignalsAreUserBoundAndVisibleInTheGlobalNamespace()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(Service.UserScope.CurrentUserOnly);
        Assert.False(Service.UserScope.CurrentSessionOnly);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Assert.Equal(process.SessionId, Service.SessionId);
        string name = $"fastgit-test-{Guid.NewGuid():N}";
        using var ready = Service.Rebuild.Reserve(name, out bool created);
        Assert.True(created);
        using var peer = EventWaitHandle.OpenExisting(@"Global\" + name + ".ready");
        Assert.True(Service.Rebuild.Busy(name));
        peer.Set();
        Assert.False(Service.Rebuild.Busy(name));
    }

    [Fact]
    public void OnlyAnOfferedRebuildingReaderAcceptsAnExactRemoteDescriptor()
    {
        var request = new CacheRequest("", "", "", "", default, CacheKind.Tracked, [])
            { Handoff = Guid.NewGuid() };
        var header = new CacheHeader(CacheHeader.Rebuilding, Extra: SessionTransfer.Size);
        Assert.True(header.ValidReply(request));
        Assert.False(header.ValidReply(request, progress: true));
        Assert.False(header.ValidReply(request with { Handoff = default }));
        Assert.False((header with { Token = request.Handoff }).ValidReply(request));
        Assert.False((header with { Hit = true }).ValidReply(request));
        Assert.False((header with { Extra = SessionTransfer.Size + 1 }).ValidReply(request));
        var offer = new SessionTransfer(Guid.NewGuid(), new(1, (UInt128)7 << 100));
        Assert.Equal(offer, SessionTransfer.Read(offer.Encode()));
        Assert.Null(SessionTransfer.Read([]));
        Assert.Equal(default(SessionTransfer), SessionTransfer.Read(new byte[SessionTransfer.Size]));
        Assert.Throws<InvalidDataException>(() => SessionTransfer.Read(offer.Encode()[1..]));
        Assert.Throws<InvalidDataException>(() => SessionTransfer.Read((offer with { Nonce = default }).Encode()));
        Assert.Throws<InvalidDataException>(() => SessionTransfer.Read((offer with { Identity = default }).Encode()));
        var sample = new CacheHeader((int)ServiceCommand.Sample, ForegroundSamples.SampleSize);
        Assert.True(sample.ValidRequest());
        Assert.False((sample with { Length = sample.Length - 1 }).ValidRequest());
        Assert.False((sample with { Extra = 1 }).ValidRequest());
        Assert.False((sample with { Token = request.Handoff }).ValidRequest());
    }

    [Fact]
    public async Task MissingLocalInboxCanJoinAnExistingJobAndPostAValidatedSample()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("fastgit-session-");
        string? previous = Git.InstallRoot;
        try
        {
            Git.InstallRoot = root.FullName;
            Directory.CreateDirectory(Path.GetDirectoryName(Git.ServiceExecutable)!);
            File.WriteAllBytes(Git.ServiceExecutable, []);
            File.WriteAllText(Git.BuildFile, "session");
            var id = FileIdentity.At(root.FullName)!.Value;
            string name = Service.Id(root.FullName, id);
            string git = Path.Combine(root.FullName, ".git");
            var reader = new CacheRequest(root.FullName, git, git, Path.Combine(git, "index"),
                new(id, 1, 2, 512, 9, 20), CacheKind.Tracked, new byte[CacheProtocol.KeySize])
                { Command = 1, Handoff = Guid.NewGuid() };
            using var pending = Service.Rebuild.Reserve(name, out _);
            Assert.Null(ForegroundSamples.Open(name));
            using var active = new Mutex(false, name, Service.UserScope);
            var job = ForegroundSamples.Tag.Job(77, Environment.ProcessId + 1, "cold cache");
            var transfer = new SessionTransfer(Guid.NewGuid(), id);
            // No listener can grant a transfer or make this reader wait
            // for a new service. The global busy signal still wins.
            var bypassed = Service.Begin(reader, out _);
            Assert.Equal(CacheHeader.Rebuilding, bypassed?.Code);
            Assert.Equal(0, bypassed!.Job.Id);
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, 4096, 128 * 1024);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            const int offset = CacheHeader.Size + CacheHeader.BuildSize;
            var encoded = CacheProtocol.Encode(reader);
            byte[] input = new byte[offset + encoded.Length];
            var response = new byte[CacheHeader.Size + ForegroundSamples.Tag.Size + SessionTransfer.Size];
            new CacheHeader(CacheHeader.Rebuilding, Extra: SessionTransfer.Size).Write(response);
            job.Write(response.AsSpan(CacheHeader.Size));
            transfer.Encode().CopyTo(response.AsSpan(CacheHeader.Size + ForegroundSamples.Tag.Size));
            var listening = pipe.WaitForConnectionAsync(limit.Token);
            var join = Task.Run(() => Service.Begin(reader, out _));
            await listening;
            await pipe.ReadExactlyAsync(input, limit.Token);
            await pipe.WriteAsync(response, limit.Token);
            var reply = await join.WaitAsync(limit.Token);
            Assert.Equal(new CacheHeader((int)ServiceCommand.RebuildStatus, encoded.Length), CacheHeader.Read(input));
            Assert.Equal(encoded, input[offset..]);
            Assert.Equal(job, reply?.Job);
            Assert.Equal(transfer, reply?.Transfer);
            Assert.False(reply!.Hit);
            Assert.Equal(Guid.Empty, reply.Token);
            pipe.Disconnect();

            input = new byte[offset + ForegroundSamples.SampleSize];
            listening = pipe.WaitForConnectionAsync(limit.Token);
            Service.Sample(name, job, "status", 9, default);
            await listening;
            await pipe.ReadExactlyAsync(input, limit.Token);
            Assert.Equal(new CacheHeader((int)ServiceCommand.Sample, ForegroundSamples.SampleSize), CacheHeader.Read(input));
            var sample = ForegroundSamples.Decode(input.AsSpan(offset), Environment.ProcessId, 0);
            Assert.Equal(job.Id, sample?.RebuildId);
            Assert.Equal(0, sample!.ClientSessionId);
            Assert.Equal("status", sample.Command);
        }
        finally
        {
            Git.InstallRoot = previous;
            root.Delete(true);
        }
    }
}
