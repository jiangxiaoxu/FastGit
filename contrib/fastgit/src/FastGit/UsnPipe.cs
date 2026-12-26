using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// The ordinary daemon owns the only server instance. The elevated reader
// connects anonymously, so the daemon cannot impersonate it.
internal static partial class UsnPipe
{
    private const int RequestSize = 160, ReplySize = 45;

    private static void CheckNonce(string nonce)
    {
        if (nonce.Length != 32 || nonce.AsSpan().ContainsAnyExcept("0123456789abcdef"))
            throw new InvalidDataException();
    }

    internal static unsafe NamedPipeServerStream Create(string nonce)
    {
        CheckNonce(nonce);
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(identity.User ?? throw new IOException(),
            PipeAccessRights.FullControl, AccessControlType.Allow));

        const int duplex = 3, firstInstance = 0x80000, overlapped = 0x40000000;
        const int message = 4, readMessage = 2, rejectRemoteClients = 8;
        SafePipeHandle handle;
        fixed (byte* descriptor = security.GetSecurityDescriptorBinaryForm())
        {
            var attributes = new SecurityAttributes { Length = sizeof(SecurityAttributes),
                Descriptor = (nint)descriptor, Inherit = 0 };
            handle = CreateNamedPipeW($@"\\.\pipe\FastGit.USN.{nonce}",
                duplex | firstInstance | overlapped, message | readMessage | rejectRemoteClients,
                1, RequestSize, ReplySize, 0, in attributes);
        }
        try
        {
            if (handle.IsInvalid)
                throw new IOException("Cannot create USN pipe.", new Win32Exception(Marshal.GetLastPInvokeError()));
            return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static NamedPipeClientStream Connect(string nonce, int pid)
    {
        CheckNonce(nonce);
        var pipe = new NamedPipeClientStream(".", $"FastGit.USN.{nonce}", PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try
        {
            pipe.Connect(2000);
            if (pid <= 0 || GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int actual) == 0 ||
                actual != pid) throw new IOException("Unexpected USN pipe server.");
            pipe.ReadMode = PipeTransmissionMode.Message;
            return pipe;
        }
        catch (Exception ex)
        {
            pipe.Dispose();
            if (ex is TimeoutException or UnauthorizedAccessException)
                throw new IOException("Cannot connect to USN pipe.", ex);
            throw;
        }
    }

    internal static int ClientPid(NamedPipeServerStream pipe) =>
        GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid) != 0 && pid > 0
            ? pid : throw new IOException("Unknown USN pipe client.");

    // Sequence zero is reserved for a nonce challenge. The random request
    // ID also makes two identical proofs on different connections distinct.
    internal static async Task HandshakeAsync(PipeStream pipe, string nonce, CancellationToken token)
    {
        CheckNonce(nonce);
        byte[] challenge = Convert.FromHexString(nonce);
        if (pipe is NamedPipeServerStream)
        {
            // Set the managed read mode after connecting the native handle.
            pipe.ReadMode = PipeTransmissionMode.Message;
            var frame = Request(0);
            challenge.CopyTo(frame, 28);
            if (!await ExchangeAsync(pipe, frame, token)) throw new InvalidDataException();
        }
        else
        {
            var frame = await ReadRequestAsync(pipe, 0, token);
            if (!frame.AsSpan(28, 16).SequenceEqual(challenge) || frame.AsSpan(44).ContainsAnyExcept((byte)0))
                throw new InvalidDataException();
            await pipe.WriteAsync(Reply(frame, true), token);
        }
    }

    internal static Task<bool> ProveAsync(PipeStream pipe, ReFSIndexHistoryRequest request,
        int sequence, CancellationToken token)
    {
        if (sequence is < 1 or > NamedUsn.MaxRequests || !request.Valid) throw new InvalidDataException();
        byte[] frame = Request(sequence);
        var data = frame.AsSpan(28);
        request.VolumeGuid.TryWriteBytes(data);
        WriteUInt64LittleEndian(data[16..], request.VolumeSerial);
        WriteUInt64LittleEndian(data[24..], request.Journal);
        WriteInt64LittleEndian(data[32..], request.First);
        WriteInt64LittleEndian(data[40..], request.End);
        WriteUInt128LittleEndian(data[48..], request.Parent);
        WriteUInt128LittleEndian(data[64..], request.OldIndex);
        WriteUInt128LittleEndian(data[80..], request.NewIndex);
        WriteInt64LittleEndian(data[96..], request.Born);
        WriteInt64LittleEndian(data[104..], request.Placed);
        WriteInt64LittleEndian(data[112..], request.Unlink);
        WriteInt64LittleEndian(data[120..], request.Terminal);
        WriteInt32LittleEndian(data[128..], request.BudgetMs);
        return ExchangeAsync(pipe, frame, token);
    }

    internal static async Task<ReFSIndexHistoryRequest> ServeAsync(PipeStream pipe, int sequence,
        Func<ReFSIndexHistoryRequest, bool> verify, CancellationToken token)
    {
        if (sequence is < 1 or > NamedUsn.MaxRequests) throw new InvalidDataException();
        var frame = await ReadRequestAsync(pipe, sequence, token);
        var data = frame.AsSpan(28);
        var request = new ReFSIndexHistoryRequest(new Guid(data[..16]),
            ReadUInt64LittleEndian(data[16..]), ReadUInt64LittleEndian(data[24..]),
            ReadInt64LittleEndian(data[32..]), ReadInt64LittleEndian(data[40..]),
            ReadUInt128LittleEndian(data[48..]), ReadUInt128LittleEndian(data[64..]),
            ReadUInt128LittleEndian(data[80..]), ReadInt64LittleEndian(data[96..]),
            ReadInt64LittleEndian(data[104..]), ReadInt64LittleEndian(data[112..]),
            ReadInt64LittleEndian(data[120..]), ReadInt32LittleEndian(data[128..]));
        if (!request.Valid) throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        await pipe.WriteAsync(Reply(frame, verify(request)), token);
        return request;
    }

    private static byte[] Request(int sequence)
    {
        var frame = new byte[RequestSize];
        "FGU\x01"u8.CopyTo(frame);
        WriteInt64LittleEndian(frame.AsSpan(4), sequence);
        RandomNumberGenerator.Fill(frame.AsSpan(12, 16));
        return frame;
    }

    private static async Task<byte[]> ReadRequestAsync(PipeStream pipe, int sequence, CancellationToken token)
    {
        byte[] frame = await ReadAsync(pipe, RequestSize, token);
        if (!frame.AsSpan(0, 4).SequenceEqual("FGU\x01"u8) ||
            ReadInt64LittleEndian(frame.AsSpan(4)) != sequence ||
            !frame.AsSpan(12, 16).ContainsAnyExcept((byte)0)) throw new InvalidDataException();
        return frame;
    }

    private static byte[] Reply(byte[] frame, bool hit)
    {
        var reply = new byte[ReplySize];
        "FGR\x01"u8.CopyTo(reply);
        frame.AsSpan(4, 8).CopyTo(reply.AsSpan(4));
        SHA256.HashData(frame, reply.AsSpan(12, 32));
        reply[44] = hit ? (byte)1 : (byte)0;
        return reply;
    }

    private static async Task<bool> ExchangeAsync(PipeStream pipe, byte[] frame, CancellationToken token)
    {
        await pipe.WriteAsync(frame, token);
        byte[] reply = await ReadAsync(pipe, ReplySize, token);
        if (reply[44] > 1 || !reply.AsSpan(0, 44).SequenceEqual(Reply(frame, true).AsSpan(0, 44)))
            throw new InvalidDataException();
        return reply[44] == 1;
    }

    // A single write must yield exactly one whole message. Never complete
    // a truncated frame with bytes from the next request.
    private static async Task<byte[]> ReadAsync(PipeStream pipe, int size, CancellationToken token)
    {
        var frame = new byte[size];
        int count = await pipe.ReadAsync(frame, token);
        token.ThrowIfCancellationRequested();
        if (count == 0) throw new EndOfStreamException();
        if (count != size || !pipe.IsMessageComplete) throw new InvalidDataException();
        return frame;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal nint Descriptor;
        internal int Inherit;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafePipeHandle CreateNamedPipeW(string name, int access, int mode,
        int maxInstances, int output, int input, int timeout, in SecurityAttributes attributes);

    [LibraryImport("kernel32.dll")]
    private static partial int GetNamedPipeClientProcessId(SafePipeHandle handle, out int pid);

    [LibraryImport("kernel32.dll")]
    private static partial int GetNamedPipeServerProcessId(SafePipeHandle handle, out int pid);
}
