using System.IO.Pipes;

namespace FastGit;

[Collection("Volume journal")]
public sealed class SeedWaitTests
{
    [Fact]
    public async Task ListingCanLeaveAnUnansweredSeedAndSkipABusyService()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("fastgit-seed-");
        string? previous = Git.InstallRoot;
        try
        {
            // Only the local build fingerprint and the worktree ID are
            // needed to exercise the client against an isolated pipe.
            Git.InstallRoot = root.FullName;
            Directory.CreateDirectory(Path.GetDirectoryName(Git.ServiceExecutable)!);
            File.WriteAllBytes(Git.ServiceExecutable, []);
            File.WriteAllText(Git.BuildFile, "seed");
            string git = Path.Combine(root.FullName, ".git");
            var id = FileIdentity.At(root.FullName)!.Value;
            var seed = new CacheRequest(root.FullName, git, git, Path.Combine(git, "index"),
                new(id, 1, 2, 512, 3, 20), CacheKind.Seed, []);
            string name = Service.Id(root.FullName, id);
            using var running = new Mutex(false, name, Service.UserScope);
            using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var listening = pipe.WaitForConnectionAsync(limit.Token);
            var first = Task.Run(() => Service.Begin(seed, out _));
            await listening;
            int offset = CacheHeader.Size + CacheHeader.BuildSize;
            byte[] frame = new byte[offset + CacheProtocol.Encode(seed).Length];
            await pipe.ReadExactlyAsync(frame, limit.Token);
            Assert.Equal(CacheKind.Seed, CacheProtocol.Decode(frame[offset..]).Kind);

            // Hold the only instance even after the first client leaves.
            // A second listing cannot connect until we recycle the pipe.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => first.WaitAsync(TimeSpan.FromSeconds(2)));
            await Assert.ThrowsAsync<TimeoutException>(() =>
                Task.Run(() => Service.Begin(seed, out _)).WaitAsync(limit.Token));

            pipe.Disconnect();
            listening = pipe.WaitForConnectionAsync(limit.Token);
            var next = Task.Run(() => Service.Begin(seed, out _));
            await listening;
            await pipe.ReadExactlyAsync(frame, limit.Token);
            var reply = new byte[CacheHeader.Size];
            new CacheHeader(0, Hit: true).Write(reply);
            await pipe.WriteAsync(reply, limit.Token);
            Assert.True((await next.WaitAsync(limit.Token))?.Hit);
        }
        finally
        {
            Git.InstallRoot = previous;
            root.Delete(true);
        }
    }
}
