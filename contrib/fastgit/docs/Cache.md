# Cache protocol and rebuilds

Follow a command through [process startup](Architecture.md#process-startup)
or jump to the part of the service you need to change.

- [Change the DLL or pipe](#cache-protocol) and [check record layouts](#timing-records).
- [Accept or reject a fill](#publishing-evidence), [handle index replacement](#index-transitions)
  and [test a late publication](Testing.md#choosing-cache-regression-cases).
- [Start a rebuild](#background-rebuilds), [share foreground work](#foreground-transfers)
  or [skip work in the helper](#helper-checkpoints).
- [Tune overlapping scans](#volume-budgets) or [retire temporary services](#service-retirement).

## Cache protocol

`Service.cs` scopes the `fastgit-v4-` pipe to the Windows user SID,
token owner, installation, worktree path and identity. Matching clients
share one service across Windows sessions, including session zero.
The service mutex, startup and progress events, publication signal,
handoff notifications and retirement marker use `NamedWaitHandleOptions`
with `CurrentUserOnly` enabled and `CurrentSessionOnly` disabled.
The pipe keeps its own `CurrentUserOnly` check. Sharing the service
does not grant a different session permission to request a USN prompt.

Compare the installed build fingerprint and loaded assembly version
before serving data. `Service.Previous.cs` derives the original v3 and
v2 account-name hashes independently. Open each available old pipe
only to obtain its PID. Check the installation and current build before
setting the installer's stop event. A health check skips busy listeners.
An explicit stop can wait for older instances within one shared deadline.
`DaemonProcess.cs` starts a private copy without inheriting handles.
It receives no user command line and stores no formatted output.

Keep the x64 layouts in [fastgit.c](../../../compat/win32/fastgit.c),
[fastgit.h](../../../compat/win32/fastgit.h),
[NativeCache.cs](../src/FastGit/NativeCache.cs) and
[CacheProtocol.cs](../src/FastGit/CacheProtocol.cs) in sync. The index
version takes 88 bytes and the DLL reply 64. Pipe requests start with a
32-byte header and a 32-byte build digest. `Service.BuildDigest` includes
the fill record size and
`progress-v2+recheck-v1+refresh-v3+checkpoint-v1+listings-v1+usn-v1+sessions-v1`.
Reject mismatched builds before reading a fill or the 64-bit job ID
following the digest in `RebuildRead`. Tracked probes specify the
original job. Listing probes send zero and request their own ticket.

Set up the trigger's observation before listening again. For
`RebuildRead`, `RebuildStatus`, `TrackedRefresh`, `TrackedCheckpoint`,
`ListingCheckpoint` and `Sample`, `OpenIdlePipe` makes one `CreateFileW` attempt
and checks the pipe owner's SID against the caller's token owner.
Give up on a busy pipe. Allow 50 ms once connected, with the normal
payload timeout for valid listing replies over 128 KiB.

### Begin and release

`fastgit_cache_begin_v7` takes the layout, index version, kind and key.
The high 16 bits of `kind` identify the command for diagnostics,
progress transfers and prompt eligibility.

| DLL flag | Meaning |
| --- | --- |
| `0x100` | Rebuild helper |
| `0x200` | Parallel preload can query read-only progress |
| `0x400` | Unscoped parallel preload offers observations |
| `0x800` | `FASTGIT_LOCAL_FSCACHE` describes the offering reader only. Strip it without changing the helper plan or shared stat key. |

On the pipe, tracked requests use reserved bytes of the
[32-byte key](Native.md#tracked-checks). Offsets start at zero.
The nonce occupies 12–27 and the command ID is at 31.
Only a live foreground tracked Begin for IDs 1–5 can set byte 30
to 1 to allow a [USN access check](Monitoring.md#refs-index-replacements).
Initial frames and probes leave it zero. Strip all three fields before
using the key. Git checks tracked IDs against the returned volume
serial from the worktree identity used to select the pipe.

| DLL result | Caller action |
| --- | --- |
| 1 | Inspect the reply. A hit can include dirty paths and a miss can still issue a ticket. |
| 2 | Sample a hit. Only tracked and directory hits can set `Sample` (mask 4). |
| 3, 4 | Trigger (3) or join (4) a rebuild. The gate grants no hit. Only 4 can also carry an initial hit bitmap. |
| 0 | Continue locally. The cache is unavailable. |
| -1, -3 | Bypass for a rebuild. After an earlier successful non-`Listings` Begin, return -3 even if that call issued no ticket. |
| -2 | The helper received an index-only reply. |

Release each successful Begin with `fastgit_cache_release`. It calls
`fastgit_cache_free_v1` for the block at offset 16. Free any separate
recheck bitmap at 48 with the same export even on bypass. The DLL owns
the gate at 56. Its first three 32-bit words give the state, progress
counter and peer indicator.

### Rechecking after a gap

On a tracked Begin, `WorktreeEvents.cs` can report positions revoked by
verified file ID in the journal read that exposed a gap. Require the
original root and layout, identical full version of the same-volume
default index and triggering PID. The `Rebuilding` reply retains its
job tag without a hit or ticket. Its optional bitmap (one bit per
physical entry, zero padding, at most 4 MiB) grants no reuse,
publication or write permission.

For -1, -3 or 3, a reader bound to that index can copy marked names
before freeing the bitmap. A [write through another hard link](validation/0.5.38.md#通过另一个硬链接写入)
can leave the first directory listing stale even after close. For a listed
regular file with exact parent and leaf spelling, `fscache.c` uses
`mingw_lstat` only if it confirms a regular file. On failure keep
Git's original result.

### Publishing evidence

Git finishes all unverified work locally. `fastgit_cache_publish_v5`
borrows its buffers for one synchronous call. `CacheFills.cs` binds
the ticket to the calling PID and tracks intervening file IDs and
paths even when another request drains the changes. `Repository.cs`
rechecks the watch and index. Rejection leaves the builtin's result
intact. A return of -1 also signals a rebuild during the command.

- **Tracked.** Each 20-byte record gives an index position and file
  ID. Zero revokes a clean bit. For a hit with an ordinary publication
  ticket, if a bitmap is smaller or records exceed 64 MiB, put all
  revocations in the extra field and reserve records for positive
  checks. Use reply positions. The bitmap fits in 4 MiB because each
  supported entry needs at least 64 bytes in a file under 2 GiB.
  Validate both fields before changing any bit.
- **Directories.** Allow 64 MiB for the walk and 4 MiB for rules.
  Optional subtree checks take only leftover space. If the union would
  exceed 16 MiB or need more than [64 owners](../src/FastGit/Monitoring/IgnoreInputs.cs),
  reclaim rules used only by evicted views, retiring
  dependent tickets before dropping evidence. Decline the new fill
  if still over budget. Conflicting versions invalidate all views.

### Timing records

Final publications send a little-endian, 192-byte `struct fastgit_fill`
(`FillTiming`) after the header and digest. Durations use nanoseconds.

| Bytes | Fields |
| --- | --- |
| 0–55 | Two 64-bit durations, ten 32-bit mode, flag and count fields |
| 56–71 | Four 32-bit directory query, fallback and UNTR node fields |
| 72–111 | Five 64-bit durations for preparation, UNTR verification, walk hooks, encoding and UNTR encoding |
| 112–127 | Two 32-bit counts for unused predictions and copied UNTR nodes, 64-bit prefetch duration |
| 128–183 | Fourteen 32-bit fields for prefetch and shared listing coverage, losses and first watch interruption |
| 184–191 | Forced rereads at offsets 184 (prefetched) and 188 (shared). Send `UINT32_MAX` above `INT_MAX` to omit a 32-bit count. |

Tracked workers use `ReusedChecks` at 36 for omitted direct checks or
extra FSCache verifications, depending on mode. A positive count
prevents treating an empty result as a complete cold scan. No counter
certifies an entry.

`fastgit_command_activity_v5` takes a label and a 288-byte record.

| Bytes | Fields |
| --- | --- |
| 0–47 | Three 64-bit durations and six 32-bit command counters. Negative counts mean unobserved. |
| 48–239 | Fill for the longest directory query by client time |
| 240–255 | Elapsed preload time, 32-bit route mask (direct 1, FSCache 2) and count of scans with fewer threads. Include time whenever the preload stat count is present, even for a measured zero. |
| 256–271 | 64-bit main thread CPU and synchronous directory open warning times. `UINT64_MAX` means unavailable. |
| 272–287 | Four 32-bit fields for warnings, tracked refresh probe hits, parsed `diff-files` pathspec count and flags |

`pathspecItems` and `pathspecKind` can appear without a directory
query. They identify neither paths nor the matcher. Within the daemon's
session the client posts without waiting or file I/O to one of 256
`.samples-v5` slots. If the local inbox is unavailable, post a single
320-byte `Sample` body to the original endpoint. Never wait for a
reply or start a service for diagnostics. A busy listener can miss a
sample. Take the client PID and session from the pipe. `sessionId`
identifies the logging process and `clientSessionId` the foreground Git.
`ForegroundSamples.cs` validates both forms for the 128-event activity
queue. Samples and job IDs cannot authorize reuse.

### Interpreting timings

Only foreground Begin installs the [timer](Diagnostics.md#follow-a-rebuild).
Writer probes alone do not. Timing starts just after
`trace2_initialize_clock` in `wmain` and ends in `common_exit` before
the exit event. Compare `elapsedMs` with `1000 * t_abs` on that
process's Trace2 exit. Sampled hits
and rebuild refusals alone append `ForegroundSamples.Tag` to the reply
header (64-bit job ID, 32-bit trigger PID, 16-bit trigger and phase
codes). Readers skipping the pipe check the shared job against readiness.

For each recorded cold or partial fill, the
[activity log](Diagnostics.md#reading-fill-times) splits the ticket lifetime.
Server monotonic time runs from issue through validation after both
buffers arrive. Native `getnanotime()` covers Begin return to Publish
entry. The pre-validation difference includes transport and scheduling.
Round cumulative boundaries to 0.01 ms before subtracting. Omit invalid
splits. [Directory stages](Diagnostics.md#inspect-directory-queries)
have separate presence flags and 0.001 ms precision. The walk uses
`git_ns`. Preparation includes UNTR verification and encoding includes
UNTR encoding.

- Charge extra FSCache identity checks on the last worker to finish.
  Summing workers double counts overlap. Direct verification replaces
  the entire preload. Serial refresh and listings time individual misses.
- Exclude prefetch, restoration, rule capture, subtree reuse, extra
  UNTR reads and encoding from Git's walk. Charge nested directory
  acceleration to the outer listing too. These phases measure this
  executable only. [Measure the affected operation](Testing.md#measuring-the-affected-operation)
  to compare builds.

## Background rebuilds

### Startup and helper lifetime

One pending or active rebuild per worktree keeps `.ready` unsignaled,
as does startup. Clients with the local inbox can skip the pipe.
Otherwise `RebuildStatus` can identify the current job on an idle
connection. An unavailable listener still means bypass. Parallel preload can ask
for tracked matches and eligible walks for raw listings. Neither grants
a normal publication ticket. Reject unrelated publications, writer
hints and LFS clean and lookup requests. Keep index lock coordination.

1. The first reader can pass a tracked or index seed Begin (up to 16 KiB)
   via `FASTGIT_INITIAL_READ` in the child's environment. Check endpoint,
   build and worktree before queuing. The frame contains no cache data.
   The bundled daemon's `__prepare` creates and verifies a missing
   private image. Otherwise the client checks it against the manifest.
   The private `__serve` checks the installed executable too. Duplicated
   handles preserve readiness and the local sample object if Git exits early.
2. For automatic rebuilds wait for the trigger to exit. At startup
   compare process creation and request times to avoid a reused PID.
   An index-only listing needs only the daemon's own index validation.
   For tracked data send the 32-byte key to `git.exe --fastgit-rebuild`
   on stdin. A gap can reuse the last key. Explicit `cache rebuild`
   cancels prior work, clears data and queues the helper directly.
   A single zero byte asks Git to derive stat settings and parse
   `status.showUntrackedFiles`.
3. Allow trigger and helper three minutes each. The background-priority
   helper uses at most four preload threads, skips dispatch, optional
   locks and lazy fetches, and never writes the index. Resolve paths
   against `FASTGIT_REBUILD_ROOT` while keeping the Windows current
   directory in the system directory. Before sending input, try a
   read-handle (RH) oplock on the root. On an RH-to-read break
   requiring acknowledgment, `ReadLease.cs` requests termination
   outside the pipe loop before closing the handle.
   Breaks to None from edits do not cancel. Always check root ID and
   change time at completion, even without an oplock.
4. `RebuildBegin` checks helper PID, layout, hash width and, for tracked
   data, stat settings. Only the ticket owner can publish. A complete
   cold scan may find zero clean entries. An explicit index-only reply
   can still permit a separate NTFS directory request using the helper's
   own walk settings and ignore inputs.

### Foreground transfers

A parallel reader can try `RebuildRead` on an idle pipe. Unscoped
`status`, `diff`, `diff-index` and `diff-files` can offer work before
the first verified match. Allow eight concurrent transfers besides the
trigger. Retry missed offers at preload batch boundaries with the same
endpoint, job and nonce. Scoped readers can borrow without offering.
Preserve pathspec, timestamp and FSMonitor checks and the first lookup
per parent when status needs FSCache.

Within one session `TrackedHandoff.cs` gives each producer a
pagefile-backed mapping.
The trigger uses `FastGit.preload-v3` with fresh nonce, job ID and
owner PID. Joining readers use `supplement-v2` with endpoint, job ID,
client PID and request nonce. Git starts immediately. Only the service
can arm a gate after monitoring starts and it issues a same-volume
index ticket. Discard checks preceding the worker's observation of
that state. FSCache listings suggest IDs only. Verify the same ID,
single link and Git stat match from the observed root.

For a tracked offer from another session, the service can append a
40-byte descriptor to the `Rebuilding` reply's extra field. It contains
a fresh GUID and the volume serial and 128-bit file ID. An all-zero
descriptor declines the transfer. Keep any unarmed peer frame until
the matching probe, reader exit or job cancellation. Check the PID,
request nonce, layout, stat key and full index version before arming.
Ordinary hits, tickets and publications use the same pipe in every
session and require no temporary file.

`SessionMap.cs` uses a temporary file in
`%LOCALAPPDATA%\FastGit\Session` only on a fixed drive outside the
worktree. The service creates a new random name with a protected
current-user ACL and delete-on-close. Each side derives its own path
and checks file identity, token owner, access rules, temporary attribute
and exact size. Map and lock just the first system page in both
processes before accessing the binding and native gate. Read and write
the payload with bounded file I/O starting at the next page. Write
the records first, then any optional directory pages in 1 MiB batches.
Publish the completion state only after the entire write. A failed mapping,
lock or transfer grants no positive evidence. Git can still use a
separately verified read-only preview and finish locally.

Send intermediate batches via `TrackedCheckpoint`. After workers join,
stage one final frame per producer using its nonce. Allow 20 bytes per
entry up to 64 MiB. A tracked-only trigger can include complete FSCache
listings for the original index at 128 bytes per entry under the same
cap, prioritizing stat matches. Claim stat frames on notification but
wait for trigger exit before importing a frame eligible for listings.
[Directory prefetch](Native.md#planning-prefetch)
requires a separate `Listings` ticket (kind 5, empty key) for
`ListingCheckpoint` during a rebuild.

Compare Trace2 `tracked/handoff`, `tracked/handoff_listings`,
`tracked/handoff_listing_bytes` and a peer's `tracked/supplement` with
[service validation](Diagnostics.md#follow-a-rebuild). More borrowed
matches can still mean a [slower last reader](validation/0.5.41.md#两个读者共享核验).

### Helper checkpoints

Starting the helper preserves verified matches. Each thread reports
completed queue ranges every 16K–128K positions. With at least 16K
positions and no initial bitmap, threads can race to send one early
nonempty frame after their first 1,024 positions.

While yielding to a foreground reader, a parallel helper can also try
one extra checkpoint per worker. Release the I/O gate first. Require
at least one eighth of a regular interval both since the last report
and before the next boundary, and at least 32 current I/O batches of
accumulated work. A busy sender costs the attempt but leaves the
unsent range for the next regular checkpoint. Keep those boundaries
aligned. Report original index positions even for a compacted queue.
Send positive matches via `fastgit_cache_progress_v1` in
`RebuildProgress` frames up to 4 MiB. Recheck helper PID, ticket,
monitoring and index. Batches neither authorize directory handoff nor
increment `trackedPublishes`.

After foreground gains, return a bitmap on the next successful nonempty
checkpoint from an FSCache worker or a direct worker without a walk.
The reply includes all intervening contributions. A second bitmap
requires [one later batch](../src/FastGit/Service.Supplements.cs) to add
enough matches to cover its size at 20 bytes each. Check live job, PID,
ticket and index each time. Ordinary acknowledgments have no body.

- Allow two replies per job, 4 MiB total, one bit per entry with zero
  padding. Replace hints atomically without merging. Retain both and
  the separate initial bitmap until workers join. No foreground round
  trip is needed.
- Use physical positions even in compact queues. Keep checks for
  revocable initial hits, ambiguous spelling, racy timestamps and
  explicit notifications. A direct worker can skip an unstarted lookup.
  FSCache must still run Git's `lstat` and warm the parent. Only after
  a match may it skip extra by-name ID, link and stat verification.
  Hints publish nothing and set no Git or FSMonitor bits. Later changes
  can withdraw proof.

### Index transitions

`read-cache.c` binds the version to Git's mapped descriptor.
`fastgit_index_digest_v1` hashes the whole mapping with SHA-256 even
for `index.skipHash`. `IndexChanges.cs` compares identity, times, size,
entry count, object ID width and digest. Split and sparse indexes
bypass reuse. Temporary read failures cancel fills and block reuse.
Keep watching and reread before serving.

For each producer, validate root, watches, journal, layout, index and
stat key over the full ticket window. Filter changed paths and IDs.
The union of positions ever lent excludes positive records only.
Zero IDs can still revoke. No frame replaces unrelated matches,
revives a ticket or extends its window.

- At first checkpoint start a change cursor with file IDs, a revoked
  position bitmap and separate offsets for additions to the last file
  and path lists. `CacheFills.cs` budgets 256 MiB for borrowed masks
  and summaries. Reconstruct discarded summaries from shared history
  at publication. Retire tickets if required history is lost.
- On a monitored-volume replacement, read and validate the new index
  first. Apply an eligible in-flight tracked batch and revocations at
  **original positions** before retiring foreground tickets. Only
  `TrackedCache.Transition` migrates matches with identical persisted
  fields. Never apply the old bitmap directly to the new index.
- A private helper may finish untouched positions across same-volume
  replacement only with continuous journal, valid ticket and a delta
  proving no path moved slots. Keep the entire history and exclude
  every changed slot even after reversal. Disable further hints,
  directory publication and empty-baseline reuse. Retire on layout
  changes. Check [index writers](Native.md#index-writers) and compare
  [both reads across replacement](validation/0.5.41.md#读文件期间替换索引).
- Retire helper tickets and job mappings at completion. After failure
  or cancellation validate surviving data against worktree and index.
  A [monitoring gap](Monitoring.md), root change or invalidation
  revokes outstanding observations and transfers. A failed probe
  alone leaves the full publication possible.

### Volume budgets

Foreground parallel preload and directory prefetch hold a global event
per worktree volume, user SID and token owner (user or Administrators).
Only the user gets access. Check the user SID of an existing event's
owner before using it. If global signaling fails, try the session-local
reader event. Missing signals only affect scheduling.

While a reader is present, each helper's direct and FSCache threads
share one I/O slot, size batches by observed rate and release the slot
before reporting progress. Resume parallel work when readers leave.
Several readers may share one Trace2 `scan/rebuild_yield=1` acknowledgment.

`compat/win32/fastgit-volume.c` shares a 16 KiB pagefile mapping per
session, account and worktree volume. The service keeps it open between
processes. It carries advisory budgets and timing hints only.

- Claim extra slots once per scan without waiting. With two other
  foreground scans, reduce only direct readers joining tracked rebuilds
  or already reduced speculative prefetch. Keep Git's worker count for
  FSCache, other foreground checks and full directory passes. Apply
  the same rule independently among helpers so yielding never reduces
  the reader's budget too. Keep at least two workers and half the
  requested parallelism. Compare full tickets before reclaiming stale
  local slots.
- Across sessions, hold one of three global events per class. Further
  scans share the third event. Observing an overlap disqualifies a
  preload timing sample even when the later scan exits first. Two
  occupied events in the same class can reduce an eligible scan by
  one worker if the local table hasn't already counted two peers.
  These events disappear with the last handle, including on process
  exit. A suspended holder can outlive the local five-minute timeout.
- Separate tables by metric and tag worktree and workload for directory
  passes and preload densities. Average two samples within a factor
  of two, rounding ties toward the new one. Restart on outliers and
  expire after five minutes. Collisions or unavailable mappings can
  lose hints. Exclude observed preload contention. A single worker
  can observe reservations without taking extra slots.

### Service retirement

Read `FASTGIT_IDLE_TIMEOUT_MS` once at startup. A positive 32-bit
integer sets cache eviction. Any explicit value disables automatic
process retirement. Otherwise `TemporaryService.cs` may retire an
automatic service after five idle minutes strictly below `TMP`, `TEMP`
or `TMPDIR`. Exclude volume roots, home and its ancestors as temporary
directories. Explicit starts or rebuilds and indexes observed above
64 entries keep the process resident.

Stats requests do not extend retirement. Check rebuilds, transfers,
arrivals and index identity and count. On mismatch reparse only a
local `.git/index` up to 64 KiB. Defer if inconclusive. Serve a client
that wins the accept cancellation race. Keep `.retiring` through log
shutdown and service mutex release. Slow connections recheck liveness
within the original timeout.
