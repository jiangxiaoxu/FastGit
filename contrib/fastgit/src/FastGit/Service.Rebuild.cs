using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

internal static partial class Service
{
    // The service thread owns the job and all repository access. Only
    // native stat comparisons and directory walks run in the helper.
    internal sealed partial class Rebuild : IDisposable
    {
        private readonly EventWaitHandle ready;
        private readonly string progressName;
        private EventWaitHandle? progress;
        private readonly Action<ActivityEntry>? log;
        private readonly ForegroundSamples? samples;
        private string? root;
        private CacheRequest? request;
        private Process? worker;
        private bool prepareWatch, offerPending;
        private Repository? ownerRepository;
        private TrackedHandoff? handoff;
        private Guid ownerToken;
        private int? handoffEntries;
        private ReadLease? rootLease;
        private (FileIdentity Id, long ChangeTime) rootVersion;
        private long initialReadAt;
        private long started, deadline, workerAt, validationAt;
        private double? startupMs;
        private double? firstVerifiedMs;
        private int? ownerExitCode;
        private int progressBatches;
        private string? revoked;
        private string? triggerKind, triggerPlan, triggerCommand;
        private int triggerPid, moving;
        private bool sampleTracked;
        internal string? SampleDirectory { get; set; }
        internal ForegroundSamples.Tag Job { get; private set; }
        private string trigger = "";

        internal Rebuild(string name, long initialReadAt = 0, Action<ActivityEntry>? log = null,
            ForegroundSamples? samples = null)
        {
            endpoint = name;
            this.initialReadAt = initialReadAt;
            this.log = log;
            this.samples = samples;
            progressName = ProgressName(name);
            ready = new(initialReadAt == 0, EventResetMode.ManualReset, ReadyName(name), UserScope);
            if (initialReadAt == 0) ready.Set();
        }

        internal WaitHandle? Signal { get; private set; }
        internal WaitHandle? HandoffSignal => handoff?.Staged;
        internal bool Active => root != null;
        internal int? Pid => worker?.Id;
        internal long Started { get; private set; }
        internal long Completed { get; private set; }
        internal long Failed { get; private set; }
        internal long Bypasses { get; private set; }
        internal double? LastMs { get; private set; }
        internal bool Published { get; set; }
        internal bool WorkerIndexChanged { get; set; }
        internal bool IndexOnly { get; set; }
        internal Guid TrackedToken { get; set; }
        internal bool Readable => progress != null;
        internal bool ScanningTracked => worker != null && TrackedToken != default &&
            revoked == null && !IndexOnly && !Published;
        internal bool Expired => Active && Environment.TickCount64 >= deadline;
        internal long? ActiveId => Active ? Id : null;
        private long Id { get; set; }

        // Ask just one reader for the counts Git actually used. A bitmap
        // offered by the service alone does not prove any work was saved.
        internal ForegroundSamples.Tag TakeSample(CacheKind kind, string key)
        {
            if (Active || !(kind == CacheKind.Tracked && sampleTracked ||
                kind == CacheKind.Directory && key == SampleDirectory)) return default;
            ClearSample();
            return Job with { Phase = ForegroundSamples.Phase.Recovery };
        }

        internal void ClearSample()
        {
            sampleTracked = false;
            SampleDirectory = null;
        }

        private static string ReadyName(string name) => name + ".ready";
        private static string ProgressName(string name) => name + ".tracked";

        internal static EventWaitHandle Reserve(string name, out bool created) =>
            new(false, EventResetMode.ManualReset, ReadyName(name), UserScope, out created);

        // A caller can skip IPC even while the service is accepting a
        // large publication. The server checks again after connecting.
        internal static bool Busy(string name)
        {
            if (!EventWaitHandle.TryOpenExisting(ReadyName(name), UserScope, out var signal)) return false;
            using (signal) return !signal.WaitOne(0);
        }

        // This event is only a hint to try a non-blocking read. The
        // service verifies the worker, root, journal and index again.
        internal static bool HasProgress(string name)
        {
            if (!EventWaitHandle.TryOpenExisting(ProgressName(name), UserScope, out var signal)) return false;
            using (signal) return signal.WaitOne(0);
        }

        internal bool StableRoot() => root != null && Volatile.Read(ref moving) == 0 &&
            FileIdentity.VersionAt(root, directory: true) == rootVersion;

        internal bool HasRootVersion => rootVersion != default;
        internal bool RootChanged => Active && HasRootVersion && !StableRoot();

        internal void WorkerApplied(int before, int clean, bool final, bool preview)
        {
            workerVerified += Math.Max(0, clean - before);
            if (final)
            {
                Published = true;
                UpdatePeers();
            }
            if (preview) Verified(clean, final);
            if (preview && clean > before) NotifyReaders(TrackedToken);
        }

        internal void Verified(int clean, bool final)
        {
            if (!final) progressBatches++;
            if (clean == 0 || !StableRoot())
            {
                WithdrawProgress();
                return;
            }
            if (progress != null) return;
            progress = new(false, EventResetMode.ManualReset, progressName, UserScope);
            firstVerifiedMs ??= Elapsed(Stopwatch.GetTimestamp());
            progress.Set();
        }

        internal void WithdrawProgress()
        {
            progress?.Reset();
            progress?.Dispose();
            progress = null;
        }

        // Workers that have not reached a slot must stop using their
        // last refresh even when this drain produced no new positives.
        internal void EvidenceChanged(int remaining)
        {
            if (!Active) return;
            NotifyReaders(default);
            if (remaining == 0) WithdrawProgress();
        }

        internal void ObservationLost(string reason = "stale ticket")
        {
            WithdrawProgress();
            if (handoff != null) CloseHandoff();
            DropSupplements(reason);
        }

        // The helper lost its index between Git's read and Begin. It has
        // no ticket to revoke. Let it exit on the declined reply before
        // revalidating any stats already accepted from its owner.
        internal void DeclineWorkerIndex()
        {
            if (worker != null && TrackedToken == default)
                revoked = "index unavailable";
        }

        // Only an irrevocably lost original tracked fill warrants killing
        // the helper. A declined preview or broken pipe is not such proof.
        // Leave accepted data and other producers under the live watch.
        // The index reread stays off the reader's pipe.
        internal void RevokeTracked(Repository repository, string detail)
        {
            if (worker == null || TrackedToken == default || Published || revoked != null) return;
            revoked = detail;
            repository.CancelFill(worker.Id, TrackedToken);
            StopWorker(worker, 0);
        }

        internal static bool InProgress(byte[] stats)
        {
            using var document = JsonDocument.Parse(stats);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("rebuilding", out var active) && active.ValueKind == JsonValueKind.True;
        }

        // Only an explicit management request waits. Never retain a pipe
        // while the worker needs it to publish the result.
        internal static bool Wait(string name, int pid)
        {
            if (!EventWaitHandle.TryOpenExisting(ReadyName(name), UserScope, out var signal)) return false;
            using (signal)
            using (var process = new ProcessExit(pid))
            {
                if (process.SafeWaitHandle.IsInvalid) return false;
                int limit = 2 * CacheFills.LifetimeMs + 2 * HealthIntervalMs;
                return WaitHandle.WaitAny([process, signal], limit) switch
                {
                    0 => false,
                    1 => true,
                    _ => throw new TimeoutException("timed out waiting for the background rebuild.")
                };
            }
        }

        internal CacheReply Bypass(byte[]? recheck = null)
        {
            Bypasses++;
            return recheck == null ? CacheReply.Rebuilding : CacheReply.Rebuilding with { Data = recheck };
        }

        internal void Queue(int pid, CacheRequest query, string cause = "cold cache") =>
            Queue(query.Root, pid, query, cause, query);

        internal void QueueGap(int pid, CacheRequest plan, CacheRequest? reader) =>
            Queue(plan.Root, pid, plan, "monitoring gap", reader);

        internal void Queue(string worktree) => Queue(worktree, 0, null, "manual", null);

        private void Queue(string worktree, int pid, CacheRequest? query, string cause, CacheRequest? reader)
        {
            if (Active) return;
            var now = DateTime.UtcNow;
            var issued = initialReadAt == 0 ? now : DateTime.FromFileTimeUtc(initialReadAt);
            trigger = initialReadAt == 0 ? cause : "cold start";
            startupMs = initialReadAt == 0 ? null : Math.Max(0, Math.Round((now - issued).TotalMilliseconds, 2));
            Id = Math.Max(Id + 1, ForegroundSamples.IdAt(issued));
            triggerPid = pid;
            triggerKind = query == null ? "manual" : query.Kind == CacheKind.Seed ? "seed" : "tracked";
            triggerPlan = query == null ? "configured" : query.Kind == CacheKind.Seed ? "index only" :
                query.Key[10] switch { 0 => "tracked only", 1 => "normal", 2 => "all", _ => null };
            // Record the caller before waiting for its exit. A gap can
            // reuse a different reader's plan, even when the caller dies
            // without sending a final foreground sample.
            triggerCommand = reader?.Kind switch
            {
                CacheKind.Tracked => ForegroundSamples.CommandName(reader.Command),
                CacheKind.Seed => "ls-files",
                _ => null
            };
            firstVerifiedMs = null;
            ownerExitCode = null;
            handoffEntries = null;
            progressBatches = 0;
            foregroundOffers = foregroundBatches = foregroundRejected = 0;
            foregroundVerified = workerVerified = 0;
            foregroundRejectReason = null;
            progressHintsSent = 0;
            ClearSample();
            moving = 0;
            rootVersion = default;
            workerAt = validationAt = 0;
            // Never race the owner's traversal with another scanner.
            // Its observed subset can be collected while we await exit.
            var owner = pid > 0 ? new ProcessExit(pid, initialReadAt) : null;
            initialReadAt = 0;
            if (owner == null || !owner.Matches)
            {
                owner?.Dispose();
                Signal = new ManualResetEvent(true);
            }
            else Signal = owner;
            // A gap can use a plan remembered from another command. Its
            // nonce must never arm a transfer for the current reader.
            prepareWatch = query is { Kind: CacheKind.Tracked } && Signal is ProcessExit;
            offerPending = prepareWatch && query!.Handoff != default && ReferenceEquals(reader, query);
            remoteOwner = false;
            root = worktree;
            request = query;
            started = Stopwatch.GetTimestamp();
            deadline = Environment.TickCount64 + CacheFills.LifetimeMs;
            Published = IndexOnly = WorkerIndexChanged = false;
            Started++;
            Job = ForegroundSamples.Tag.Job(Id, triggerPid, trigger);
            samples?.SetJob(Job);
            ready.Reset();
            Record("queued", 0, null);
        }

        // Run only in the service loop, after releasing any triggering
        // pipe. Git never waits for startup, index parsing or the watch.
        internal void WatchTrigger(Repository repository, FileIdentity attached)
        {
            if (!prepareWatch) return;
            prepareWatch = false;
            if (offerPending) handoffEntries = 0;
            if (request == null || root == null || Signal is not ProcessExit owner ||
                Expired || owner.WaitOne(0) ||
                FileIdentity.VersionAt(root, directory: true) is not { } identity ||
                identity.Id != attached)
            {
                CloseHandoff();
                return;
            }
            rootVersion = identity;
            ownerToken = repository.BeginHandoff(triggerPid,
                offerPending ? request : request with { Handoff = default }, attached);
            if (ownerToken == default)
            {
                CloseHandoff();
                return;
            }
            ownerRepository = repository;
            // A remote reader already has the descriptor for this exact
            // frame. Never replace it with a new local observation.
            if (!remoteOwner) handoff = TrackedHandoff.Open(request, Job);
            if (handoff != null && !Expired && !owner.WaitOne(0) && StableRoot() && handoff.Arm()) return;
            CloseHandoff();
        }

        private void CloseHandoff()
        {
            ownerRepository?.CancelFill(triggerPid, ownerToken);
            ownerRepository = null;
            handoff?.Revoke();
            handoff?.Dispose();
            handoff = null;
            ownerToken = default;
        }

        private void ImportHandoff(Repository repository)
        {
            // Detach before draining. A gap can close every other gate,
            // but the page span still refers to this frame's mapping.
            using var frame = handoff!;
            handoff = null;
            if (StableRoot() && frame.Read(out var pages) is { } data)
                handoffEntries = repository.ImportHandoff(triggerPid, ownerToken, request!, data, pages);
            else frame.Revoke();
            CloseHandoff();
            UpdatePeers();
            if (handoffEntries is > 0)
            {
                Verified(handoffEntries.Value, final: true);
                NotifyReaders(default);
            }
        }

        internal bool Accepts(int pid, CacheRequest query)
        {
            if (revoked != null || Expired) return false;
            // No IPC caller owns an index-only job. Only the daemon can
            // supply the actual queued request, never a decoded copy.
            if (query.Kind == CacheKind.Seed)
                return pid == Environment.ProcessId && ReferenceEquals(request, query);
            if (Pid != pid || query.Root != root) return false;
            // An explicit rebuild has no foreground stat key. The same
            // private helper derives it from the repository configuration.
            if (request == null && query.Kind == CacheKind.Tracked) request = query;
            return request is { } expected && query.GitDir == expected.GitDir &&
                query.CommonDir == expected.CommonDir && query.IndexPath == expected.IndexPath &&
                query.Version.HashLength == expected.Version.HashLength &&
                (query.Kind == CacheKind.Tracked && TrackedToken == default && !Published && !IndexOnly &&
                    query.Key.AsSpan().SequenceEqual(expected.Key) ||
                 query.Kind == CacheKind.Directory && (Published || IndexOnly) &&
                    !WorkerIndexChanged && expected.Key[10] != 0);
        }

        internal static ProcessStartInfo StartInfo(string root)
        {
            var start = new ProcessStartInfo(Path.Combine(Git.InstallRoot!, "ucrt64", "bin", "git.exe"))
            {
                WorkingDirectory = Environment.SystemDirectory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("--fastgit-rebuild");
            // Do not inherit the first caller's command, repository
            // overrides, trace files, pager, test knobs or hook settings.
            foreach (var key in start.Environment.Keys.ToArray())
                if (key.StartsWith("FASTGIT_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) &&
                    key.ToUpperInvariant() is not ("GIT_CONFIG_GLOBAL" or "GIT_CONFIG_SYSTEM" or "GIT_CONFIG_NOSYSTEM"))
                    start.Environment.Remove(key);
            // A Windows process holds its current directory against
            // rename and deletion. Read from the worktree by name instead.
            start.Environment["FASTGIT_REBUILD_ROOT"] = root;
            start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            start.Environment["GIT_NO_LAZY_FETCH"] = "1";
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            start.Environment["GIT_TRACE2"] = "0";
            start.Environment["GIT_TRACE2_EVENT"] = "0";
            start.Environment["GIT_TRACE2_PERF"] = "0";
            start.Environment["GIT_CONFIG_COUNT"] = "3";
            start.Environment["GIT_CONFIG_KEY_0"] = "core.fsmonitor";
            start.Environment["GIT_CONFIG_VALUE_0"] = "false";
            start.Environment["GIT_CONFIG_KEY_1"] = "core.useBuiltinFSMonitor";
            start.Environment["GIT_CONFIG_VALUE_1"] = "false";
            start.Environment["GIT_CONFIG_KEY_2"] = "index.threads";
            start.Environment["GIT_CONFIG_VALUE_2"] = "1";
            return start;
        }

        // A complete stat frame can precede owner exit by an entire
        // directory walk. Never start the helper on that signal alone.
        internal void Advance(Repository repository)
        {
            if (root == null) return;
            try
            {
                if (revoked != null && (TrackedToken != default || !Expired))
                {
                    // A declined Begin still lets the helper exit normally.
                    if (TrackedToken == default && worker is { HasExited: false }) return;
                    Finish(repository, TrackedToken == default && worker?.ExitCode != 1
                        ? "worker failed" : revoked);
                    return;
                }
                if (Expired)
                {
                    Finish(repository, worker == null ? "owner timeout" : "worker timeout");
                    return;
                }
                if (SupplementSignal?.WaitOne(0) == true)
                {
                    ImportSupplements(repository);
                    // A frame never advances the owner/worker barrier.
                    // A simultaneous process exit is still signalled.
                    return;
                }
                if (worker == null)
                {
                    if (Signal is ProcessExit owner && !owner.WaitOne(0))
                    {
                        if (handoff?.Staged?.WaitOne(0) == true)
                            ImportHandoff(repository);
                        return;
                    }
                    ownerExitCode = (Signal as ProcessExit)?.ExitCode;
                    if (request is { Kind: CacheKind.Seed } seed)
                    {
                        // ls-files --stage does not ask for worktree
                        // data. Serve later :path lookups without ever
                        // spinning up a helper or traversing the tree.
                        workerAt = Stopwatch.GetTimestamp();
                        Record("started", Elapsed(workerAt), null);
                        IndexOnly = repository.Begin(Environment.ProcessId, seed, worker: true) != null;
                        Finish(repository, IndexOnly ? null : "no publication");
                        return;
                    }
                    if (FileIdentity.VersionAt(root, directory: true) is not { } identity)
                    {
                        Finish(repository, "root changed");
                        return;
                    }
                    if (!Build.Value.AsSpan().SequenceEqual(BuildDigest()) ||
                        File.Exists(Path.Combine(Git.InstallRoot!, ".fastgit-update", "pending")))
                    {
                        Finish(repository, "installation changed");
                        return;
                    }
                    // The trigger and its peers may already have provided
                    // results. Never rebase them onto a moved root.
                    if (HasRootVersion && identity != rootVersion)
                    {
                        Finish(repository, "root changed");
                        return;
                    }
                    if (handoff != null) ImportHandoff(repository);
                    rootVersion = identity;
                    workerAt = Stopwatch.GetTimestamp();
                    worker = Process.Start(StartInfo(root));
                    if (worker != null)
                    {
                        Signal!.Dispose();
                        Signal = new ProcessExit(worker);
                        deadline = Environment.TickCount64 + CacheFills.LifetimeMs;
                        UpdatePeers();
                        // A rename can fail while any child is open, even
                        // during a single by-name stat. Watch before letting
                        // this worker read its first path. No IPC on a break.
                        var child = worker;
                        rootLease = ReadLease.TryWatchRoot(root, identity.Id, () =>
                        {
                            Volatile.Write(ref moving, 1);
                            StopWorker(child, 25);
                        });
                        Record("started", Elapsed(workerAt), null);
                        _ = worker.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                        _ = worker.StandardError.BaseStream.CopyToAsync(Stream.Null);
                        using var input = worker.StandardInput.BaseStream;
                        if (request == null) input.WriteByte(0);
                        else input.Write(request.Key);
                        return;
                    }
                    Finish(repository, "launch");
                    return;
                }
                // The recursive watch covers children. Also reject a
                // root moved away and restored while the helper ran.
                Finish(repository, FileIdentity.VersionAt(root, directory: true) != rootVersion ? "root changed" :
                    worker is not { HasExited: true, ExitCode: 0 } ? "worker failed" :
                    !Published && !IndexOnly ? "no publication" : null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
            {
                Finish(repository, worker == null ? "launch" : "error");
            }
        }

        private void Finish(Repository repository, string? failure)
        {
            bool stopped = true;
            if (worker != null)
            {
                repository.RetireWorker(worker.Id);
                stopped = StopWorker(worker, HealthIntervalMs);
            }
            validationAt = Stopwatch.GetTimestamp();
            if (!stopped)
            {
                repository.RevokeObservation();
                failure ??= "worker failed";
            }
            else if (failure == "root changed" || RootChanged)
            {
                repository.RevokeObservation();
                failure = "root changed";
            }
            // Completion can race an exit before Set. Import committed
            // frames once, never wait on an unfinished producer.
            else if (!Expired && supplements.Exists(item => item.Frame.Ready))
                ImportSupplements(repository);
            bool usable = repository.ValidateRebuild();
            if (!usable) failure ??= "validation";
            Release(failure, repository, usable: usable);
        }

        internal void Cancel(string reason = "invalidate")
        {
            ClearSample();
            if (Active) Release(reason);
        }

        private static bool StopWorker(Process child, int waitMs)
        {
            try
            {
                if (child.HasExited) return true;
                child.Kill();
                return child.WaitForExit(waitMs);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or
                NotSupportedException) { return false; }
        }

        private double Elapsed(long timestamp) =>
            Math.Round(Stopwatch.GetElapsedTime(started, timestamp).TotalMilliseconds, 2);

        private void Record(string phase, double elapsed, string? detail, Repository? repository = null)
        {
            if (log == null) return;
            bool done = detail != null;
            double queue = workerAt == 0 ? elapsed : Elapsed(workerAt);
            double before = validationAt == 0 ? elapsed : Elapsed(validationAt);
            var state = repository?.RebuildState;
            log(new ActivityEntry("rebuild", "watch", elapsed, phase)
            {
                RebuildId = Id, Trigger = trigger, TriggerPid = triggerPid > 0 ? triggerPid : null,
                WorkerPid = Pid, RebuildDetail = detail, StartupMs = startupMs,
                TriggerKind = triggerKind, TriggerPlan = triggerPlan, TriggerCommand = triggerCommand,
                OwnerExitCode = ownerExitCode, WorkerExitCode = done ? WorkerExitCode() : null,
                ProgressBatches = done && worker != null ? progressBatches : null,
                WorkerVerified = done ? (int)Math.Min(int.MaxValue, workerVerified) : null,
                ForegroundOffers = done ? foregroundOffers : null,
                ForegroundBatches = done ? foregroundBatches : null,
                ForegroundVerified = done ? (int)Math.Min(int.MaxValue, foregroundVerified) : null,
                ForegroundRejected = done ? foregroundRejected : null,
                ForegroundRejectReason = done ? foregroundRejectReason : null,
                HandoffEntries = handoffEntries,
                FirstVerifiedMs = firstVerifiedMs,
                QueueMs = phase == "queued" ? null : queue,
                WorkerMs = done && workerAt != 0 ? Math.Round(before - queue, 2) : null,
                ValidationMs = validationAt != 0 ? Math.Round(elapsed - before, 2) : null,
                IndexEntries = state?.Entries ?? request?.Version.Entries, Generation = state?.Generation,
                CleanEntries = state?.Clean, DirectoryViews = state?.Views, Journal = state?.Journal
            });
        }

        private int? WorkerExitCode()
        {
            try { return worker is { HasExited: true } ? worker.ExitCode : null; }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            { return null; }
        }

        private void Release(string? failure, Repository? repository = null, bool stopping = false,
            bool usable = false)
        {
            ObservationLost("rebuild ended");
            if (worker == null) ownerExitCode ??= (Signal as ProcessExit)?.ExitCode;
            Signal?.Dispose();
            Signal = null;
            rootLease?.Dispose();
            rootLease = null;
            if (worker != null && repository == null) StopWorker(worker, HealthIntervalMs);
            LastMs = Elapsed(Stopwatch.GetTimestamp());
            // Keep the repository until the lease is closed. A root move
            // during validation must also revoke an unreadable index.
            if (Volatile.Read(ref moving) != 0 || repository != null && RootChanged)
            {
                repository?.RevokeObservation();
                failure = "root changed";
                usable = false;
            }
            if (!usable) repository = null;
            if (failure == null)
            {
                Completed++;
                var state = repository!.RebuildState;
                sampleTracked = Published && state.Clean > 0;
                if (state.Views == 0) SampleDirectory = null;
                Record("completed", LastMs.Value,
                    state.Clean > 0 ? "ready" : state.Views > 0 ? "directory only" :
                    IndexOnly ? "index only" : "empty", repository);
            }
            else
            {
                ClearSample();
                sampleTracked = repository?.RebuildState.Clean > 0;
                Failed++;
                bool cancelled = failure is "stop" or "invalidate" or "superseded" or "root changed"
                    or "index unavailable" or "ticket invalidated";
                Record(cancelled ? "cancelled" : "failed", LastMs.Value, failure, repository);
            }
            worker?.Dispose();
            worker = null;
            root = null;
            request = null;
            TrackedToken = default;
            revoked = null;
            Published = IndexOnly = WorkerIndexChanged = false;
            // On shutdown an explicit waiter observes process exit. A
            // readiness wakeup could otherwise reconnect to a dead pipe.
            if (!stopping) ready.Set();
        }

        public void Dispose()
        {
            if (Active) Release("stop", stopping: true);
            ready.Dispose();
        }
    }

    private sealed class ProcessExit : WaitHandle
    {
        internal bool Matches { get; }
        internal int? ExitCode => Matches && WaitOne(0) &&
            GetExitCodeProcess(SafeWaitHandle, out int code) != 0 ? code : null;
        internal ProcessExit(int pid, long issuedAt = 0)
        {
            const int synchronize = 0x100000, query = 0x1000;
            SafeWaitHandle = OpenForWait(synchronize | query, 0, pid);
            if (SafeWaitHandle.IsInvalid && issuedAt == 0)
                SafeWaitHandle = OpenForWait(synchronize, 0, pid);
            // A cold Git may already have exited while the runtime copy
            // was prepared. Never wait on a process that reused its PID.
            Matches = !SafeWaitHandle.IsInvalid && (issuedAt == 0 ||
                GetProcessTimes(SafeWaitHandle, out long created, out _, out _, out _) != 0 && created <= issuedAt);
        }
        internal ProcessExit(Process process) => SafeWaitHandle = new(process.Handle, ownsHandle: false);
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GetExitCodeProcess(SafeWaitHandle process, out int code);

    [LibraryImport("kernel32.dll")]
    private static partial int GetProcessTimes(SafeWaitHandle process, out long created, out long exited,
        out long kernel, out long user);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess")]
    private static partial SafeWaitHandle OpenForWait(int access, int inherit, int pid);
}
