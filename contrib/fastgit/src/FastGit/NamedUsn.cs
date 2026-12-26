using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

// One ordinary service owns the authorization, even when a lost watch
// disposes the journal that first asked for it. Never retain a proof.
internal sealed partial class NamedUsn : IDisposable
{
    internal const int MaxRequests = 64;
    private const int ApprovalSeconds = 60;
    private readonly string install;
    private readonly Func<string> release;
    private readonly object gate = new();
    private Action<ActivityEntry>? log;
    private volatile bool stopped, mayTry;
    private int caller, preparing, proving;
    private Connection? connection;

    // The synchronous repository loop owns this thread. Background jobs
    // and elevated helpers must not inherit its request or its authority.
    [ThreadStatic] private static NamedUsn? current;

    internal NamedUsn(string install, Func<string> release, Action<ActivityEntry> log)
    {
        this.install = install;
        this.release = release;
        this.log = log;
        current = this;
        mayTry = Registered() != null && UsnRegistration.CanPrompt();
    }

    internal static bool MayTry => current?.mayTry == true;

    internal readonly struct ReaderScope(NamedUsn owner) : IDisposable
    {
        public void Dispose() => owner.caller = 0;
    }

    internal ReaderScope Reader(int pid)
    {
        caller = pid;
        return new(this);
    }

    internal static bool TryGetVolumeGuid(SafeFileHandle root, out Guid volumeGuid) =>
        UsnDevice.TryGetVolumeGuid(root, out volumeGuid);

    private string? Registered()
    {
        try
        {
            string? digest = UsnRegistration.Current(install);
            return digest != null && string.Equals(release(), digest, StringComparison.OrdinalIgnoreCase)
                ? digest : null;
        }
        catch (Exception) { return null; }
    }

    private void Report(string reason, long start)
    {
        // No activity is enqueued after the service's lifetime record.
        lock (gate)
            log?.Invoke(new ActivityEntry("usn", "watch",
                Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 2), reason));
    }

    private sealed class Connection(Binding binding, Process child, NamedPipeServerStream pipe) : IDisposable
    {
        internal readonly Binding Target = binding;
        internal readonly NamedPipeServerStream Pipe = pipe;
        internal int Sequence;
        internal bool Proven;
        internal bool Alive => UsnIdentity.Alive(child.SafeHandle);
        internal bool Finished => UsnIdentity.ExitedNormally(child.SafeHandle);

        public void Dispose()
        {
            Pipe.Dispose();
            child.Dispose();
        }
    }

    private void Drop(Connection? previous)
    {
        if (previous == null || Interlocked.CompareExchange(ref connection, null, previous) != previous)
            return;
        mayTry = false;
        // Cancellation of an outstanding I/O can itself take time.
        _ = Task.Run(previous.Dispose);
    }

    public void Dispose()
    {
        current = null;
        lock (gate)
        {
            stopped = true;
            log = null;
        }
        Drop(Volatile.Read(ref connection));
    }

    private enum Verdict { No, Yes, Denied }

    private async Task<Verdict> Check(ReFSIndexHistoryRequest request, Connection? ready, long deadline)
    {
        try
        {
            string? digest = Registered();
            if (stopped || digest == null || Stopwatch.GetTimestamp() >= deadline)
            {
                mayTry = false;
                Drop(ready);
                return Verdict.No;
            }
            if (ready != null &&
                (!ready.Target.Matches(request) || ready.Sequence >= MaxRequests || !ready.Alive))
            {
                // Only a completed lease can fall through to a fresh direct
                // check. No byte of this request has gone over the pipe.
                bool renew = ready.Target.CanRenew(request, ready.Sequence, ready.Finished);
                Drop(ready);
                if (!renew) return Verdict.No;
                ready = null;
            }
            if (ready == null)
            {
                bool match = UsnDevice.Verify(request, deadline, out bool denied);
                mayTry = !denied || UsnRegistration.CanPrompt();
                if (denied) return Verdict.Denied;
                return match && Registered() == digest ? Verdict.Yes : Verdict.No;
            }

            using var timeout = new CancellationTokenSource(request.BudgetMs);
            bool result = await UsnPipe.ProveAsync(ready.Pipe, request, ++ready.Sequence, timeout.Token)
                .ConfigureAwait(false);
            if (stopped || Stopwatch.GetTimestamp() >= deadline || Registered() != digest ||
                Volatile.Read(ref connection) != ready)
            {
                Drop(ready);
                return Verdict.No;
            }
            return result ? Verdict.Yes : Verdict.No;
        }
        catch (Exception)
        {
            Drop(ready);
            return Verdict.No;
        }
        finally { Volatile.Write(ref proving, 0); }
    }

    private static long Deadline(long start, int ms) => start + Stopwatch.Frequency * ms / 1000;

    internal static bool TryProve(ReFSIndexHistoryRequest request)
    {
        if (current is not { } owner || !request.Valid ||
            Volatile.Read(ref owner.preparing) != 0 || Interlocked.Exchange(ref owner.proving, 1) != 0)
            return false;
        long start = Stopwatch.GetTimestamp(), deadline = Deadline(start, request.BudgetMs);
        var ready = Volatile.Read(ref owner.connection);
        try
        {
            // The deadline includes scheduling, the device and the pipe.
            // Never join a late worker or an outstanding UAC operation.
            var task = Task.Run(() => owner.Check(request, ready, deadline));
            long left = deadline - Stopwatch.GetTimestamp();
            if (left <= 0 || !task.Wait((int)(left * 1000 / Stopwatch.Frequency)) ||
                Stopwatch.GetTimestamp() >= deadline)
            {
                owner.Drop(ready);
                return false;
            }
            if (task.Result == Verdict.Denied && owner.caller > 0 && owner.mayTry &&
                UsnIdentity.IsCaller(owner.caller))
                owner.Prepare(new(request.VolumeGuid, request.VolumeSerial, request.Journal));
            if (task.Result != Verdict.Yes) return false;
            if (ready is { Proven: false } && ready == Volatile.Read(ref owner.connection))
            {
                ready.Proven = true;
                owner.Report("proven", start);
            }
            return Stopwatch.GetTimestamp() < deadline;
        }
        catch (Exception)
        {
            owner.Drop(ready);
            return false;
        }
    }

    private void Prepare(Binding target)
    {
        if (Interlocked.Exchange(ref preparing, 1) != 0) return;
        try
        {
            var thread = new Thread(() => Authorize(target)) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch (Exception) { Volatile.Write(ref preparing, 0); }
    }

    private void Authorize(Binding target)
    {
        NamedPipeServerStream? pipe = null;
        Process? child = null;
        long started = Stopwatch.GetTimestamp();
        bool requested = false;
        mayTry = false;
        try
        {
            string? digest = Registered();
            if (stopped || digest == null || !UsnIdentity.Interactive() ||
                !UsnRegistration.RuntimeMatches(digest)) return;
            using var reservation = UsnRegistration.ReservePrompt();
            if (reservation == null || !UsnRegistration.CanPrompt()) return;
            using var image = UsnImage.OpenTrusted(digest);
            using var parent = Process.GetCurrentProcess();
            long created = UsnIdentity.Created(parent.SafeHandle);
            if (created <= 0) return;
            string nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var ticket = new Ticket(target, parent.Id, created, nonce);
            pipe = UsnPipe.Create(nonce);
            if (stopped || !UsnIdentity.Interactive() || Registered() != digest ||
                !UsnRegistration.SetCooldown(approved: false)) return;

            started = Stopwatch.GetTimestamp();
            requested = true;
            Report("requesting", started);
            // The Windows shell performs the normal runas consent flow on
            // this STA. Keep the protected image open throughout consent.
            child = Process.Start(new ProcessStartInfo(image.Name, ticket.Arguments)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Environment.SystemDirectory, ErrorDialog = false
            });
            bool Expired() => stopped || Stopwatch.GetElapsedTime(started).TotalSeconds >= ApprovalSeconds;
            if (child == null || Expired() || Registered() != digest) return;
            using var timeout = new CancellationTokenSource(3000);
            pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
            if (!UsnIdentity.IsHelper(child.SafeHandle, UsnPipe.ClientPid(pipe), image.Name)) return;
            UsnPipe.HandshakeAsync(pipe, nonce, timeout.Token).GetAwaiter().GetResult();
            if (Expired() || Registered() != digest || !UsnIdentity.Alive(child.SafeHandle) ||
                !UsnRegistration.SetCooldown(approved: true)) return;
            lock (gate)
            {
                if (Expired()) return;
                Volatile.Write(ref connection, new(target, child, pipe));
                child = null;
                pipe = null;
                mayTry = true;
                requested = false;
                Report("ready", started);
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            requested = false;
            Report("denied", started);
        }
        catch (Exception) { }
        finally
        {
            if (requested) Report("failed", started);
            pipe?.Dispose();
            child?.Dispose();
            Volatile.Write(ref preparing, 0);
        }
    }
}
