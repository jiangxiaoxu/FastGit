using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

internal sealed partial class NamedUsn
{
    internal const string Image = UsnImage.FileName, Mode = "--verify-index-usn";
    private const int IdleMinutes = 75, LifetimeHours = 4;

    internal readonly record struct Binding(Guid Volume, ulong Serial, ulong Journal)
    {
        internal bool Matches(ReFSIndexHistoryRequest request) =>
            Volume == request.VolumeGuid && Serial == request.VolumeSerial && Journal == request.Journal;

        internal bool CanRenew(ReFSIndexHistoryRequest request, int used, bool normalExit) =>
            Matches(request) && used is >= 0 and <= MaxRequests && (used == MaxRequests || normalExit);
    }

    internal readonly record struct Ticket(Binding Target, int Parent, long Created, string Nonce)
    {
        internal string Arguments => FormattableString.Invariant(
            $"{Mode} {Target.Volume:D} {Target.Serial:X16} {Target.Journal:X16} {Parent} {Created:X16} {Nonce}");

        internal static Ticket? Parse(string[] args)
        {
            const NumberStyles hex = NumberStyles.AllowHexSpecifier;
            var invariant = CultureInfo.InvariantCulture;
            if (args is not [Mode, var volume, var serial, var journal, var parent, var created, var nonce] ||
                !Guid.TryParseExact(volume, "D", out var guid) || guid == default ||
                !ulong.TryParse(serial, hex, invariant, out var id) || id == 0 ||
                !ulong.TryParse(journal, hex, invariant, out var log) || log == 0 ||
                !int.TryParse(parent, NumberStyles.None, invariant, out int pid) || pid <= 0 ||
                !long.TryParse(created, hex, invariant, out long time) || time <= 0 ||
                nonce.Length != 32 || nonce.AsSpan().ContainsAnyExcept("0123456789abcdef"))
                return null;
            var ticket = new Ticket(new(guid, id, log), pid, time, nonce);
            return ticket.Arguments == string.Join(' ', args) ? ticket : null;
        }
    }

    // Dedicated elevated entry. Never interpret a repository path, load
    // the installation or the private daemon image, or dispatch a command.
    internal static int Run(string[] args)
    {
        try
        {
            if (Ticket.Parse(args) is not { } ticket || UsnRegistration.Current() is not { } digest ||
                !UsnImage.PathFor(digest).Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
                !UsnImage.IsTrusted(digest)) return 1;
            using var parent = UsnIdentity.OpenParent(ticket.Parent, ticket.Created, digest);
            return parent == null ? 1 : Serve(ticket, digest, parent);
        }
        catch (Exception) { return 1; }
    }

    private static int Serve(Ticket ticket, string digest, SafeProcessHandle parent)
    {
        long started = Stopwatch.GetTimestamp(), last = started, active = 0;
        bool Attached() => UsnIdentity.Alive(parent) && UsnRegistration.Current() == digest;
        bool Expired() => Stopwatch.GetElapsedTime(started).TotalHours >= LifetimeHours ||
            Stopwatch.GetElapsedTime(Volatile.Read(ref last)).TotalMinutes >= IdleMinutes;
        bool Allowed() => Attached() && !Expired();

        bool Verify(ReFSIndexHistoryRequest request)
        {
            long now = Stopwatch.GetTimestamp();
            Volatile.Write(ref active, now);
            try
            {
                if (!request.Valid || !ticket.Target.Matches(request) || !Allowed())
                    throw new InvalidDataException();
                Volatile.Write(ref last, now);
                long deadline = Deadline(now, request.BudgetMs);
                return UsnDevice.Verify(request, deadline, out _) && Allowed() &&
                    Stopwatch.GetTimestamp() < deadline;
            }
            finally { Volatile.Write(ref active, 0); }
        }

        // Synchronous filesystem I/O need not finish promptly even with
        // BytesToWaitFor=0. Keep the process lifetime off the I/O thread.
        var worker = Task.Run(async () =>
        {
            using var pipe = UsnPipe.Connect(ticket.Nonce, ticket.Parent);
            using var handshake = new CancellationTokenSource(3000);
            if (!Allowed()) return 1;
            await UsnPipe.HandshakeAsync(pipe, ticket.Nonce, handshake.Token);
            for (int sequence = 1; sequence <= MaxRequests; sequence++)
                await UsnPipe.ServeAsync(pipe, sequence, Verify, CancellationToken.None);
            return 0;
        });
        while (!worker.Wait(1000))
        {
            long busy = Volatile.Read(ref active);
            if (!Attached() || busy != 0 && Stopwatch.GetElapsedTime(busy).TotalSeconds >= 1)
                return 1;
            if (Expired()) return busy == 0 ? 0 : 1;
        }
        return worker.Result;
    }
}
