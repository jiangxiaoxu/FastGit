using System.Collections.Concurrent;

namespace FastGit;

public sealed class NamedUsnTests
{
    private static readonly NamedUsn.Binding Target =
        new(new Guid("a51ce1ec-942c-4b40-8d45-fb101c7cf335"), 0xfedcba9876543210, 0x123456789abcdef0);
    private static readonly NamedUsn.Ticket Ticket =
        new(Target, 123, 0x01dc37898fe0cc42, "01ab23456789cdef01ab23456789cdef");

    private static CacheRequest Query(int command = 1)
    {
        string root = Path.GetFullPath("linked"), git = Path.Combine(root, ".git");
        return new(root, git, git, Path.Combine(git, "index"),
            new(new(Target.Serial, 9), 1, 2, 600, 3, 20), CacheKind.Tracked, new byte[32])
        { Command = command, Handoff = Guid.NewGuid() };
    }

    [Fact]
    public void DedicatedImageOnlyRecognizesItsCanonicalRequest()
    {
        string[] args = Ticket.Arguments.Split(' ');
        Assert.Equal(Ticket, NamedUsn.Ticket.Parse(args));
        Assert.Null(NamedUsn.Ticket.Parse([.. args, "extra"]));
        Assert.Null(NamedUsn.Ticket.Parse(args[..^1]));
        foreach (var (index, value) in new (int, string)[]
        {
            (0, "--flush-volume"), (0, "self"), (0, "__serve"), (0, "status"),
            (1, @"\\?\Volume{a51ce1ec-942c-4b40-8d45-fb101c7cf335}"),
            (1, "00000000-0000-0000-0000-000000000000"), (1, "G:"),
            (2, "0000000000000000"), (2, "76543210"), (2, "fedcba9876543210"),
            (3, "0000000000000000"), (3, "123456789ABCDEFX"),
            (4, "0"), (4, "-1"), (4, "00123"), (4, "2147483648"),
            (5, "0000000000000000"), (5, "FFFFFFFFFFFFFFFF"),
            (6, Ticket.Nonce.ToUpperInvariant()), (6, Ticket.Nonce[..31]), (6, @"..\..\Git")
        })
        {
            string[] invalid = [.. args];
            invalid[index] = value;
            Assert.Null(NamedUsn.Ticket.Parse(invalid));
            Assert.Equal(1, NamedUsn.Run(invalid));
        }
        Assert.Equal(1, NamedUsn.Run(["self", "__serve", @"C:\repo", @"C:\Git"]));
        Assert.Equal(1, NamedUsn.Run(["--flush-volume", args[1], args[4], args[6]]));
        Assert.Equal(1, NamedUsn.Run([]));
    }

    [Fact]
    public void OneAuthorizationBindsTheFullVolumeSerialAndJournal()
    {
        var request = new ReFSIndexHistoryRequest(Target.Volume, Target.Serial, Target.Journal,
            8, 72, 3, 4, 5, 16, 24, 32, 48, 12);
        Assert.True(request.Valid);
        Assert.True(Target.Matches(request));
        Assert.False(Target.Matches(request with { VolumeGuid = Guid.NewGuid() }));
        Assert.False(Target.Matches(request with { VolumeSerial = (uint)Target.Serial }));
        Assert.False(Target.Matches(request with { Journal = Target.Journal + 1 }));
        Assert.False(NamedUsn.MayTry);
        Assert.False(NamedUsn.TryProve(request)); // No live service on this thread.
    }

    [Fact]
    public void OnlyNormalCompletionCanRenewBeforeSendingAnotherProof()
    {
        var request = new ReFSIndexHistoryRequest(Target.Volume, Target.Serial, Target.Journal,
            8, 72, 3, 4, 5, 16, 24, 32, 48, 12);
        Assert.False(Target.CanRenew(request, 63, false));
        Assert.True(Target.CanRenew(request, 63, true));
        Assert.True(Target.CanRenew(request, 64, false));
        Assert.False(Target.CanRenew(request, 65, true));
        Assert.False(Target.CanRenew(request, -1, true));
        Assert.False(Target.CanRenew(request with { Journal = Target.Journal + 1 }, 64, true));
        Assert.False(Target.CanRenew(request with { VolumeGuid = Guid.NewGuid() }, 64, false));
        Assert.False(Target.CanRenew(request with { VolumeSerial = (uint)Target.Serial }, 0, true));
    }

    [Fact]
    public void OnlyTheCurrentForegroundTrackedReaderCanAsk()
    {
        var request = Query();
        foreach (var command in Enum.GetValues<ServiceCommand>())
        {
            for (int id = 0; id <= 9; id++)
            {
                bool expected = command == ServiceCommand.Begin && id is >= 1 and <= 5;
                Assert.Equal(expected, CacheProtocol.CanPrompt(command, request with { Command = id }, _ => null));
                var bytes = CacheProtocol.Encode(request with { Command = id });
                bytes[^2] = 1;
                if (expected)
                    Assert.True(CacheProtocol.TakePrompt(command, bytes));
                else
                    Assert.Throws<InvalidDataException>(() => CacheProtocol.TakePrompt(command, bytes));
            }
        }
        foreach (var kind in new[] { CacheKind.Seed, CacheKind.Directory, CacheKind.Lookup })
            Assert.False(CacheProtocol.CanPrompt(ServiceCommand.Begin, request with { Kind = kind }, _ => null));
        Assert.False(CacheProtocol.CanPrompt(ServiceCommand.Begin, null, _ => null));
        foreach (string marker in new[] { "CI", "SSH_CONNECTION", "SSH_CLIENT", "SSH_TTY" })
            Assert.False(CacheProtocol.CanPrompt(ServiceCommand.Begin, request, key => key == marker ? "" : null));
        foreach (string value in new[] { "", "0", "false", "no", "off", "unknown" })
            Assert.False(CacheProtocol.CanPrompt(ServiceCommand.Begin, request,
                key => key == "GIT_TERMINAL_PROMPT" ? value : null));
        foreach (string value in new[] { "1", "TRUE", "yes", "On" })
            Assert.True(CacheProtocol.CanPrompt(ServiceCommand.Begin, request,
                key => key == "GIT_TERMINAL_PROMPT" ? value : null));
    }

    [Fact]
    public void PromptNeverEntersTheStatKeyColdStartOrRetry()
    {
        var query = Query();
        var payload = CacheProtocol.Encode(query);
        const string name = "usn-reader";
        byte[] build = new byte[CacheHeader.BuildSize];
        byte[] frame = [.. new byte[CacheHeader.Size], .. build, .. payload];
        new CacheHeader((int)ServiceCommand.Begin, payload.Length).Write(frame);
        CacheRequest? DecodeInitial() => Service.DecodeInitial(
            Service.EncodeInitial(name, Environment.ProcessId, frame, out _), name, build, out _);
        Assert.NotNull(DecodeInitial());
        frame[^2] = 1;
        Assert.Null(DecodeInitial());

        var body = frame.AsSpan(CacheHeader.Size + CacheHeader.BuildSize);
        Assert.True(CacheProtocol.TakePrompt(ServiceCommand.Begin, body));
        Assert.False(CacheProtocol.TakePrompt(ServiceCommand.Begin, body));
        var parsed = CacheProtocol.Decode(body);
        Assert.Equal(query.Key, parsed.Key);
        Assert.Equal(query with { Key = parsed.Key }, parsed);
        Assert.Equal(payload, body.ToArray());
        Assert.NotNull(DecodeInitial());
        payload[^2] = 2;
        Assert.Throws<InvalidDataException>(() => CacheProtocol.TakePrompt(ServiceCommand.Begin, payload));
        query.Key[^2] = 1;
        Assert.Throws<InvalidDataException>(() => CacheProtocol.Encode(query));
    }

    [Fact]
    public async Task ServiceAndAuthorizationShareOneNonBlockingActivitySink()
    {
        var saved = new ConcurrentQueue<ActivityEntry>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writer = new ActivityWriter(entry =>
        {
            saved.Enqueue(entry);
            if (entry.Reason == "stopped") done.TrySetResult();
        });
        var requests = new ActivityEntry("usn", "watch", 0, "requesting");
        var approved = new ActivityEntry("usn", "watch", 10, "ready");
        var accepted = new ActivityEntry("usn", "watch", 1, "proven");
        var foreground = new ActivityEntry("invalidate", "watch", 1, "worktree change");
        await Task.WhenAll(Task.Run(() =>
        {
            writer.Enqueue(requests);
            writer.Enqueue(approved);
        }), Task.Run(() => writer.Enqueue(foreground)));
        writer.Enqueue(accepted);
        var stop = new ActivityEntry("service", "watch", 0, "stopped");
        writer.Enqueue(stop);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([requests, approved, accepted], saved.Where(row => row.Kind == "usn"));
        Assert.Contains(foreground, saved);
        Assert.Same(stop, saved.Last());
        Assert.All(saved, item => Assert.Null(item.QueueDrops));
    }
}
