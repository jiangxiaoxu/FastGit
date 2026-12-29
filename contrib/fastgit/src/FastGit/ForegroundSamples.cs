using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// Native Git passes only timings and counts. A missing observation is
// distinct from a measured zero, including for a fully native fallback.
[StructLayout(LayoutKind.Sequential)]
internal struct CommandActivity
{
    internal ulong ElapsedNs, BeginNs, PublishNs;
    internal int TrackedHits, TrackedChecked, PreloadLstat, RefreshLstat, DirectoriesVisited, DirectoryHit;
    internal FillTiming Directory;
    internal ulong PreloadNs;
    internal int PreloadRoutes, LimitedScans;
    internal ulong MainThreadCpuNs, DirectoryWarningNs;
    internal int DirectoryOpenWarnings, TrackedLateHits, DiffPathspecItems;
    internal FillQuery DiffPathspecFlags;
}

// The front end can leave before the daemon has even opened its pipe.
// Share a bounded, page-file-backed inbox, never a file in the worktree.
// This data is diagnostic only. It cannot issue or validate a cache ticket.
internal sealed unsafe class ForegroundSamples : IDisposable
{
    private const int Capacity = 256;
    private const int HeaderBytes = 64;
    private static readonly string[] Commands = ["other", "status", "ls-files", "diff",
        "diff-index", "diff-files", "update-index", "show", "rev-parse", "cat-file"];
    private static readonly string[] Triggers = ["", "cold start", "cold cache", "monitoring gap",
        "stat settings changed", "no clean entries", "manual", "idle timeout", "cache cleared",
        "snapshot expired"];

    internal static string CommandName(int id) => (uint)id < Commands.Length ? Commands[id] : "other";
    internal static bool IsCommand(string? name) => Commands.Contains(name);

    internal enum Phase : short { Slow, Bypass, Trigger, Recovery, Transition }

    // A sampled reply carries the job at the time it was issued. By the
    // end of a large transfer the live worktree may be rebuilding again.
    internal readonly record struct Tag(long Id, int Owner, short Trigger, Phase Phase = Phase.Bypass)
    {
        internal const int Size = 16;
        internal static Tag Job(long id, int pid, string cause) =>
            new(id, pid, (short)Array.IndexOf(Triggers, cause));

        internal void Write(Span<byte> bytes)
        {
            WriteInt64LittleEndian(bytes, Id);
            WriteInt32LittleEndian(bytes[8..], Owner);
            WriteInt16LittleEndian(bytes[12..], Trigger);
            WriteInt16LittleEndian(bytes[14..], (short)Phase);
        }

        internal static Tag Read(ReadOnlySpan<byte> bytes) =>
            new(ReadInt64LittleEndian(bytes), ReadInt32LittleEndian(bytes[8..]),
                ReadInt16LittleEndian(bytes[12..]), (Phase)ReadInt16LittleEndian(bytes[14..]));
    }

    private struct Header
    {
        internal long Id, Drops;
        internal int Owner, Trigger, Next;
    }

    private struct Row
    {
        internal int State; // free, writing, ready
        internal int Pid;
        internal Sample Sample;
    }

    // The pipe carries only the payload of a v5 inbox row. Its peer
    // supplies the PID and session, independent of the sampled job owner.
    private readonly struct Sample(Tag tag, string command, int entries, CommandActivity data)
    {
        internal readonly int Command = Array.IndexOf(Commands, command), Entries = entries;
        internal readonly long Finished = DateTime.UtcNow.Ticks;
        internal readonly Tag Tag = tag;
        internal readonly CommandActivity Activity = data;
    }

    internal static int SampleSize => sizeof(Sample);

    internal static byte[] Encode(Tag tag, string command, int entries, CommandActivity data)
    {
        var bytes = new byte[SampleSize];
        var sample = new Sample(tag, command, entries, data);
        MemoryMarshal.Write(bytes, in sample);
        return bytes;
    }

    internal static ActivityEntry? Decode(ReadOnlySpan<byte> bytes, int pid, int? clientSession) =>
        bytes.Length == SampleSize ? Decode(MemoryMarshal.Read<Sample>(bytes), pid, clientSession) : null;

    private readonly MemoryMappedFile map;
    private readonly MemoryMappedViewAccessor view;
    private readonly string eventName;
    private readonly Action<ActivityEntry>? log;
    private readonly Header* header;
    private readonly Row* rows;
    internal EventWaitHandle? Signal { get; }
    internal SafeHandle Handle => map.SafeMemoryMappedFileHandle;

    private ForegroundSamples(string name, MemoryMappedFile map, MemoryMappedViewAccessor view,
        Action<ActivityEntry>? log)
    {
        this.map = map;
        this.view = view;
        this.log = log;
        eventName = name + ".posted";
        if (log != null) Signal = new(false, EventResetMode.AutoReset, eventName);
        byte* address = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
        header = (Header*)address;
        rows = (Row*)(address + HeaderBytes);
    }

    private static string Key(string name) => @"Local\" + name + ".samples-v5";

    internal static ForegroundSamples? Open(string name, bool create = false, Action<ActivityEntry>? log = null)
    {
        const MemoryMappedFileAccess access = MemoryMappedFileAccess.ReadWrite;
        string key = Key(name);
        int size = HeaderBytes + Capacity * sizeof(Row);
        MemoryMappedFile? map = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            map = create ? MemoryMappedFile.CreateOrOpen(key, size, access) :
                MemoryMappedFile.OpenExisting(key, MemoryMappedFileRights.ReadWrite);
            view = map.CreateViewAccessor(0, size, access);
            return new(key, map, view, log);
        }
        catch (Exception)
        {
            view?.Dispose();
            map?.Dispose();
            return null;
        }
    }

    // Unix microseconds give each worktree a sortable correlation number
    // that is also exactly representable by common JSON number readers.
    internal static long IdAt(DateTime utc) => (utc.Ticks - DateTime.UnixEpoch.Ticks) / 10;

    internal void SetJob(Tag job)
    {
        Volatile.Write(ref header->Id, 0);
        header->Owner = job.Owner;
        header->Trigger = job.Trigger;
        Volatile.Write(ref header->Id, job.Id);
    }

    internal Tag Current()
    {
        long id = Volatile.Read(ref header->Id);
        var tag = new Tag(id, header->Owner, (short)header->Trigger);
        return id > 0 && id == Volatile.Read(ref header->Id) ? tag : default;
    }

    internal void Post(Tag tag, string command, int entries, CommandActivity data)
    {
        var row = new Row
        {
            State = 1, Pid = Environment.ProcessId, Sample = new(tag, command, entries, data)
        };
        // Never wait for a consumer or for a writer which may have exited.
        int first = Interlocked.Increment(ref header->Next) - 1;
        for (int i = 0; i < Capacity; i++)
        {
            ref var target = ref rows[(first + i) & (Capacity - 1)];
            if (Interlocked.CompareExchange(ref target.State, 1, 0) != 0) continue;
            target = row;
            Volatile.Write(ref target.State, 2);
            // The service also drains unconditionally on startup and exit.
            if (EventWaitHandle.TryOpenExisting(eventName, out var signal))
                using (signal) signal.Set();
            return;
        }
        Interlocked.Increment(ref header->Drops);
    }

    // Only the service loop consumes rows. Timestamp at the client to
    // retain the original end time through a delayed daemon startup.
    internal void Drain()
    {
        if (log == null) return;
        long dropped = Interlocked.Exchange(ref header->Drops, 0);
        int first = Volatile.Read(ref header->Next);
        for (int i = 0; i < Capacity; i++)
        {
            ref var source = ref rows[(first + i) & (Capacity - 1)];
            if (Volatile.Read(ref source.State) != 2) continue;
            Row row = source;
            Volatile.Write(ref source.State, 0);
            var entry = Decode(row.Sample, row.Pid, Service.SessionId);
            if (entry == null) { dropped++; continue; }
            if (dropped > 0) entry.SampleDrops = dropped;
            dropped = 0;
            log(entry);
        }
        if (dropped > 0)
            log(new ActivityEntry("bypass", "watch", 0, "activity queue full") { SampleDrops = dropped });
    }

    private static ActivityEntry? Decode(in Sample row, int pid, int? clientSession)
    {
        var data = row.Activity;
        var tag = row.Tag;
        if (pid <= 0 || clientSession is < 0 ||
            row.Finished < DateTime.UnixEpoch.Ticks || row.Finished > DateTime.MaxValue.Ticks ||
            data.BeginNs > data.ElapsedNs || data.PublishNs > data.ElapsedNs - data.BeginNs)
            return null;
        string? reason = tag.Phase switch
        {
            Phase.Bypass => "rebuild in progress",
            Phase.Trigger when tag.Owner == pid => "rebuild trigger",
            Phase.Recovery => "after rebuild",
            Phase.Transition => "rebuild during command",
            Phase.Slow => "slow command",
            _ => null
        };
        if (reason == null) return null;
        string? route = data.PreloadRoutes switch { 1 => "direct", 2 => "fscache", 3 => "mixed", _ => null };
        var entry = new ActivityEntry("foreground", CommandName(row.Command), Ms(data.ElapsedNs), reason)
        {
            TimeUtc = new(row.Finished, DateTimeKind.Utc), ClientPid = pid, ClientSessionId = clientSession,
            RebuildId = tag.Id > 0 ? tag.Id : null, TriggerPid = Count(tag.Owner) is > 0 ? tag.Owner : null,
            Trigger = (uint)tag.Trigger < Triggers.Length ? Triggers[tag.Trigger] : null,
            IndexEntries = Count(row.Entries), CacheBeginMs = Ms(data.BeginNs), CachePublishMs = Ms(data.PublishNs),
            // CPU is measured from thread creation. Warning calls can span
            // more than one walk, only the longest of which is retained.
            MainThreadCpuMs = data.ElapsedNs >= ActivityEntry.SlowMs * 1_000_000UL &&
                data.MainThreadCpuNs != ulong.MaxValue ? Ms(data.MainThreadCpuNs) : null,
            DirectoryOpenWarnings = Count(data.DirectoryOpenWarnings),
            DirectoryWarningMs = data.DirectoryOpenWarnings > 0 && data.DirectoryWarningNs != ulong.MaxValue &&
                data.DirectoryWarningNs <= data.ElapsedNs ? Ms(data.DirectoryWarningNs) : null,
            TrackedHits = Count(data.TrackedHits), TrackedChecked = Count(data.TrackedChecked),
            TrackedLateHits = route != null && data.TrackedLateHits <= data.TrackedHits ?
                Count(data.TrackedLateHits) : null,
            PreloadLstat = Count(data.PreloadLstat), RefreshLstat = Count(data.RefreshLstat),
            PreloadMs = data.PreloadLstat >= 0 && data.PreloadNs <= data.ElapsedNs ? Ms(data.PreloadNs) : null,
            PreloadRoute = route,
            LimitedScans = data.LimitedScans > 0 ? data.LimitedScans : null,
            DirectoriesVisited = Count(data.DirectoriesVisited),
            DirectoryHit = data.DirectoryHit is 0 or 1 ? data.DirectoryHit == 1 : null
        };
        entry.DirectoryWork(data.Directory, data.ElapsedNs);
        const FillQuery pathFlags = FillQuery.Exotic | FillQuery.Exclude | FillQuery.ICase |
            FillQuery.Glob | FillQuery.Literal;
        if (entry.Command == "diff-files" && data.Directory.Query == default &&
            (data.DiffPathspecFlags & ~pathFlags) == 0)
            entry.DescribePathspec(data.DiffPathspecItems, data.DiffPathspecFlags);
        return entry;

        static int? Count(int value) => value < 0 ? null : value;
        static double Ms(ulong ns) => Math.Round(ns / 1_000_000d, 3);
    }

    public void Dispose()
    {
        Drain();
        Signal?.Dispose();
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        view.Dispose();
        map.Dispose();
    }
}
