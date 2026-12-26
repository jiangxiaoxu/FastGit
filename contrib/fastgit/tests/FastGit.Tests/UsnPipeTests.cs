using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

public sealed class UsnPipeTests
{
    private static readonly ReFSIndexHistoryRequest Request = new(
        Guid.Parse("15263748-596a-7b8c-9dae-bfc0d1e2f304"), 0xfedcba9876543210, 0xabcdef1234567890,
        0x100000000, 0x100002000, UInt128.MaxValue, (UInt128)1 << 117, (UInt128)1 << 100 | 2,
        0x100000008, 0x100000200, 0x100000800, 0x100001000, 12);

    private static async Task Connected(
        Func<NamedPipeServerStream, NamedPipeClientStream, string, CancellationToken, Task> run,
        bool handshake = true)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        string nonce = Guid.NewGuid().ToString("N");
        using var server = UsnPipe.Create(nonce);
        var listening = server.WaitForConnectionAsync(token);
        using var client = UsnPipe.Connect(nonce, Environment.ProcessId);
        await listening;
        if (handshake)
            await Task.WhenAll(UsnPipe.HandshakeAsync(server, nonce, token),
                UsnPipe.HandshakeAsync(client, nonce, token));
        await run(server, client, nonce, token);
    }

    [Fact]
    public Task SingleLocalInstanceBelongsToTheCurrentSid() => Connected(async (server, client, nonce, token) =>
    {
        Assert.Equal(Environment.ProcessId, UsnPipe.ClientPid(server));
        Assert.Throws<IOException>(() => UsnPipe.Create(nonce));
        Assert.Equal(PipeTransmissionMode.Message, server.ReadMode);
        Assert.Equal(PipeTransmissionMode.Message, client.ReadMode);
        Assert.True(server.IsAsync && client.IsAsync);
        using var identity = WindowsIdentity.GetCurrent();
        var rules = server.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
        var rule = Assert.Single(rules.Cast<PipeAccessRule>());
        Assert.Equal(identity.User, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);

        for (int sequence = 1; sequence <= 2; sequence++)
        {
            bool hit = sequence == 1;
            var served = UsnPipe.ServeAsync(client, sequence, r => r == Request && hit, token);
            Assert.Equal(hit, await UsnPipe.ProveAsync(server, Request, sequence, token));
            Assert.Equal(Request, await served);
        }
    });

    [Theory]
    [InlineData("ab")]
    [InlineData("0123456789abcdef0123456789abcdeF")]
    [InlineData(@"0123456789abcdef0123456789abcde\")]
    public void RejectsInvalidPipeNames(string nonce)
    {
        Assert.Throws<InvalidDataException>(() => UsnPipe.Create(nonce));
        Assert.Throws<InvalidDataException>(() => UsnPipe.Connect(nonce, Environment.ProcessId));
    }

    [Fact]
    public async Task ReaderRejectsUnrelatedServerProcess()
    {
        string nonce = Guid.NewGuid().ToString("N");
        using var server = UsnPipe.Create(nonce);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listening = server.WaitForConnectionAsync(timeout.Token);
        Assert.Throws<IOException>(() => UsnPipe.Connect(nonce, Environment.ProcessId + 1));
        await listening;
    }

    [Fact]
    public Task WrongHandshakeNonceClosesWithoutAcknowledging() => Connected(async (server, client, nonce, token) =>
    {
        var pending = UsnPipe.HandshakeAsync(server, nonce, token);
        string wrong = (nonce[0] == '0' ? '1' : '0') + nonce[1..];
        await Assert.ThrowsAsync<InvalidDataException>(() => UsnPipe.HandshakeAsync(client, wrong, token));
        client.Dispose();
        await Assert.ThrowsAnyAsync<IOException>(() => pending);
    }, handshake: false);

    [Fact]
    public Task InvalidProofsCannotUseTheHandshakeOrOverrunTheSession() => Connected(async (server, client, _, token) =>
    {
        foreach (int sequence in new[] { 0, NamedUsn.MaxRequests + 1 })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                UsnPipe.ProveAsync(server, Request, sequence, token));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                UsnPipe.ServeAsync(client, sequence, _ => true, token));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UsnPipe.ProveAsync(server, Request with { OldIndex = Request.Parent }, 1, token));
    });

    private static async Task<byte[]> Receive(PipeStream client, CancellationToken token)
    {
        var frame = new byte[160];
        Assert.Equal(160, await client.ReadAsync(frame, token));
        Assert.True(client.IsMessageComplete);
        Assert.True(frame.AsSpan(0, 4).SequenceEqual("FGU\x01"u8));
        return frame;
    }

    private static byte[] Positive(byte[] frame)
    {
        var reply = new byte[45];
        "FGR\x01"u8.CopyTo(reply);
        frame.AsSpan(4, 8).CopyTo(reply.AsSpan(4));
        SHA256.HashData(frame, reply.AsSpan(12, 32));
        reply[44] = 1;
        return reply;
    }

    [Theory]
    [InlineData("split")]
    [InlineData("extra")]
    [InlineData("version")]
    [InlineData("sequence")]
    [InlineData("empty-id")]
    [InlineData("budget")]
    public Task RejectsMalformedRequestBeforeVerification(string error) => Connected(async (server, client, _, token) =>
    {
        var first = UsnPipe.ProveAsync(server, Request, 1, token);
        var frame = await Receive(client, token);
        await client.WriteAsync(Positive(frame), token);
        Assert.True(await first);
        if (error != "sequence") WriteInt64LittleEndian(frame.AsSpan(4), 2);
        if (error == "version") frame[3]++;
        if (error == "empty-id") frame.AsSpan(12, 16).Clear();
        if (error == "budget") frame.AsSpan(156).Clear();
        if (error == "extra") Array.Resize(ref frame, 161);
        var pending = UsnPipe.ServeAsync(client, 2, _ => throw new InvalidOperationException(), token);
        if (error == "split")
        {
            await server.WriteAsync(frame.AsMemory(0, 80), token);
            await server.WriteAsync(frame.AsMemory(80), token);
        }
        else await server.WriteAsync(frame, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => pending);
    });

    [Theory]
    [InlineData("short")]
    [InlineData("extra")]
    [InlineData("version")]
    [InlineData("sequence")]
    [InlineData("different-request")]
    [InlineData("hit")]
    public Task MalformedResultIsNeverAMissOrAHit(string error) => Connected(async (server, client, _, token) =>
    {
        var proof = UsnPipe.ProveAsync(server, Request, 1, token);
        var frame = await Receive(client, token);
        if (error == "different-request") frame[44] ^= 1;
        var reply = Positive(frame);
        if (error == "short") Array.Resize(ref reply, 44);
        if (error == "extra") Array.Resize(ref reply, 46);
        if (error == "version") reply[3]++;
        if (error == "sequence") reply[11]++;
        if (error == "hit") reply[44] = 2;
        await client.WriteAsync(reply, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => proof);
    });

    [Fact]
    public Task MatchingSequenceAndFieldsCannotReuseAnEarlierId() => Connected(async (server, client, _, token) =>
    {
        var proof = UsnPipe.ProveAsync(server, Request, 1, token);
        var old = await Receive(client, token);
        await client.WriteAsync(Positive(old), token);
        Assert.True(await proof);
        var next = UsnPipe.ProveAsync(server, Request, 2, token);
        var frame = await Receive(client, token);
        Assert.False(old.AsSpan(12, 16).SequenceEqual(frame.AsSpan(12, 16)));
        WriteInt64LittleEndian(old.AsSpan(4), 2);
        await client.WriteAsync(Positive(old), token);
        await Assert.ThrowsAsync<InvalidDataException>(() => next);
    });

    [Fact]
    public Task CancellingAnOutstandingProofAbortsTheRead() => Connected(async (server, client, _, token) =>
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var proof = UsnPipe.ProveAsync(server, Request, 1, deadline.Token);
        await Receive(client, token);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => proof);
    });
}
