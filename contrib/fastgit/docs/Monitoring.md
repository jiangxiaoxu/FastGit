# Worktree monitoring

[WorktreeEvents.cs](../src/FastGit/WorktreeEvents.cs) drains Windows
directory notifications and the volume's USN change journal. See the
[cache protocol](Cache.md#cache-protocol) for ticket lifetimes. The
checks below live in [Monitoring](../src/FastGit/Monitoring/).

- [Handle a watch gap or a slow probe](#drains-and-deadlines)
- [Match delayed writes and hard links](#writes-and-links)
- [Limit a rescan after a move or deletion](#directory-boundaries)
- [Replay a delayed unlink](#deletion-history)
- [Verify successive index swaps](#refs-index-replacements)
- [Replay event orders](Testing.md#replaying-event-orders) and
  [check real file system events](Testing.md#file-system-checks)

## Drains and deadlines

Tracked reuse requires journal coverage on the worktree volume. Directory
reuse also requires it on ReFS or when the volume format is unknown.
Where notifications alone suffice, snapshots expire after 30 seconds.

[`Observation.cs`](../src/FastGit/Monitoring/Observation.cs) watches the
index directory separately whenever the index is outside the worktree.
If the index is on **another volume**, the worktree journal cannot cover
it. Check Git's full index version on reads. For writer or object probes
and fills without a fresh digest, [compare the index bytes](../src/FastGit/IndexChanges.cs)
and recheck the open handle and path identities.

The service thread consumes one `DrainResult` per read. Only diagnostics
convert reasons to text. A known watch failure overrides a timeout.

| Outcome | Service action |
| --- | --- |
| `Complete` | Apply changes to cached entries and pending fills together. |
| `Deferred` | Decline the probe and keep the interval for the next full read. |
| `Lost` | Discard cached data and outstanding tickets. Establish a fresh baseline. |

A journal gap, overflow, lost watch or incomplete full drain means `Lost`.

### Short probes

Writer and single-object probes have a 50 ms IPC deadline. If only the
12 ms USN budget expires, preserve the cursor and unlink evidence and
keep collecting notifications. Roll back tentative exterior locations
and index observations. Defer further probes until a full read.

Defer before consuming either source for folded trees needing boundary
checks, large imports or delayed closes with too many distinct local
lookups for the remaining time, even after a rename.

For a top-level move or deletion, retain an old name for **one** full
boundary check. Replay the same interval and match the record USN, parent
ID and full child ID. A name alone cannot justify matching counts or
importing a directory.

### Busy full reads

- **Notifications.** [`DirectoryWatch.cs`](../src/FastGit/Monitoring/DirectoryWatch.cs)
  starts with a 16 MiB buffer on fixed local worktrees. Two consecutive
  completions of at most 64 KiB let a full drain request 1 MiB next.
  After 32 batches the limit is 12 ms. Allow 24 ms only for a full
  read with the 16 MiB buffer and at most 64 KiB of new notifications.
- **Journal.** A fifth page or 129th distinct parent can activate the
  busy-read budget. A directory deletion race alone gets 12 ms.
  [ReadBudget](../src/FastGit/Monitoring/JournalFence.cs) adds the
  **largest** of three estimates to 40 ms. Allow 1 ms per eight queued
  worktree notifications beyond 128 (excluding `.git`),
  per 64 KiB of initial backlog or per four expected parent lookups.
  Cap each of the last two at 1 ms per 128 verified tracked entries.
  Count lookups once in the first complete parent table, skipping known
  exterior parents and matched writes. Invalidate stale locations at
  once. Delay exterior cache insertions and promotions until completion
  so they cannot evict hits included in the estimate.
- **Imports.** One move notification can cover a whole tree. Up to 256
  children retain untimed identity checks. For larger matched imports,
  allow up to 40 ms plus 1 ms per distinct local child. All journal
  allowances share the original start and one-second ceiling. Later
  pages, retries and activity elsewhere on the volume cannot renew it.

## Writes and links

With more than 128 notifications in the worktree queue, an exact edit
notification plus a verified single-link file ID can account for USN
writes without reopening the parent. Once the cache accepts IDs without
link counts, [even an index transition](../tests/FastGit.Tests/TrackedCacheTests.cs)
cannot restore this shortcut. Always clear the child's clean bit.
Check parents for mixed or ambiguous edits.
On ReFS, keep parent evidence for an unmatched initial close from a
previous write if the parent was recently located in the worktree. A
remembered location can only demand more checks. Within a USN page,
reuse an adjacent record's parent slot only after checking table bounds,
full ID and format again. Moves and removals can change slots. Never
carry over a handle, physical lookup or eligibility decision.

### Delayed ReFS writes

Notifications can arrive one read before the corresponding USN records.

- `LateWrites.cs` checks the entire batch for each unmatched parent.
  Resolve children by ID and verify exact paths, physical parents and
  single links for files. After a complete match, revoke remaining IDs
  and append recovered paths for live entries and pending fills. Verify
  concurrent exterior link changes separately and drop directory views.
- `LateReplacements.cs` requires a verified non-root parent, continuous
  journal and explicit final deletion for both a short-lived temporary
  file and a same-directory replacement. For replacement require both
  rename records and a surviving single-link file. Recheck the parent
  including ignore rules. Trace a concurrent deleted exterior tree by
  directory ID to a surviving exterior ancestor.

### Hard links

For a temporary file with link changes after create, write and close,
`LateLinks.cs` verifies the parent by ID. Accept one remaining name there
or an explicit deletion with a confirmed missing ID. For 2–64 live names,
[reopen every name](../src/FastGit/Monitoring/WorktreeLinks.cs) and verify
the ID, volume, link count and same physical parent. Reject larger sets.
Each name needs a creation notification still in effect in the original
batch. A path recovered from USN cannot substitute, and record counts
cannot establish link counts.

Keep local link parents separate from a disappearing tree. Check each
file against the original notifications and full link history. Both
checks must agree on link parents, with disjoint file IDs across the two
operations. `ExteriorLinks.cs` follows IDs through directory creation and
removal, verifies each surviving alias and parent, and rejects crossings
into the worktree or its inputs. Even with a folded local deletion tree,
prove exterior links independently. Recheck the combined IDs against
input anchors and the journal suffix before revoking affected IDs,
parents and subtrees, including pending fills. Drop all directory views.
See the [ReFS deletion and hard-link case](validation/0.5.41.md#目录删除与另一处硬链接变更)
for the counterexample involving a write through an exterior alias.

## Directory boundaries

Use [DirectoryBoundaries.cs](../src/FastGit/Monitoring/DirectoryBoundaries.cs)
to build one `BoundaryPlan` for mixed ReFS moves and deletions.
Unresolved moves, missing records and conflicting identities invalidate
the entire observation.

1. Keep notification paths and group journal records by physical ID.
   Match direct and nested counts separately. A surviving sibling marked
   modified needs physical parent evidence and a direct child's notification.
2. Check every rename pair, endpoint and intermediate parent. Trace new
   parents backwards to stable ancestors below the root. Then verify each
   creation and close before first use and any deletion after last use.
   Independent branches can interleave. Reopen survivors, check single
   links and confirm explicit deletions and absent retired IDs.
3. Combine the enclosing stable non-root subtrees. Check the journal suffix
   without advancing the active cursor. Invalidate cached entries and
   pending fills together and recheck rules and index. If dirty paths
   outgrow a frame, send covering parent paths for Git to revisit.

### Cases that need separate evidence

- **Root changes.** Moves involving ancestors, metadata or hard links
  need independent checks. For a single top-level directory rename,
  bind the old name to its ID, confirm absence and reopen the
  destination. Require exact old and new
  notifications in order and invalidate both names. If no prior journal
  read located the old directory, a single same-parent rename can use
  the first index entry in the old directory's range. Require an already
  verified direct child, unambiguous spelling, no other directory operation
  or link change, and no record or notification touching that child. Reopen its
  full ID under the new parent with the same leaf name. On this handle
  check the single link and a V3 USN that predates the watch, with
  matching parent and child IDs. Include the file in the final suffix
  check. A missing first slot ends this attempt without a search.
  A parentless final close can coexist with this proof only when the
  same batch verified its entire history, the unlink predates the
  current read and no local deletion scope is needed. Exclude every
  such file and its physical parent from the choice of child.
  For a root link probe, `TransientRootProbe.cs` checks complete creation and removal of
  the temporary directory, empty child and directory link without
  following it. Preserve notifications for in-flight scans. An overlapping
  move and probe must each stand on their own.
- **Reused names.** `FileRotation.cs` checks live IDs, explicit deletions
  and ordered writes and closes. A delayed close cannot replace a missing
  removal notification. For a new file visiting one disappearing
  directory, require its whole lifetime in the batch. Verify creation,
  close and deletion of that directory and every file using it.
  A file created there can survive one complete rename to the
  directory's own stable parent. Require its creation, write and close,
  both rename records and the matching close. Confirm the directory
  is gone, reopen the single-link file and invalidate that parent.
- **Open writes.** Check accumulated writes, reopen the exact single-link
  file and invalidate its parent. With a concurrent directory move, require
  creation in this batch and a parent outside every moved branch. A new
  file leaving in one rename needs its complete write and rename sequence,
  reopening under the verified exterior parent and both ends checked in
  the suffix.
- **Writes during verification.** A large ReFS move can take long enough
  to reopen that a sibling tree has already changed again.
  [BoundaryContinuation.cs](../src/FastGit/Monitoring/BoundaryContinuation.cs)
  can verify one additional interval under the original deadline. Require
  a complete move in the first interval, no directory deletion, link or
  root change, and a verified parent already marked for invalidation
  outside the moved branch. Check every use of each affected ID across
  both intervals. New directories must close before their first child.
  Files must start with creation, keep one parent and complete any rename.
  A missing file needs both an explicit final deletion and a failed
  lookup confirming physical absence. Reopen survivors, check input
  anchors again and reject further conflicts during those checks.
  Invalidate all affected file IDs and parent subtrees, including pending
  fills. Leave the additional interval for the next normal journal read.
- **Attributes.** Delete on close must repeat accumulated creation and
  write reasons. Confirm physical absence. Follow security and rename
  flags through same-parent replacement and close. A new directory's
  permission change invalidates its entire verified parent.
  Only the creating handle may report transient sparse attributes,
  with ordinary attributes at close. Accept `Normal` only for a complete
  non-root same-parent cleanup with basic attribute change, close and
  final deletion.
- **Repeated bare close in the suffix.** Only a deletion check can accept
  another bare `CLOSE` for a verified single-link file whose last record
  was itself a bare `CLOSE`. Require the same file ID, parent and `Archive`
  attributes. Exclude directory moves, root changes, independent terminal
  records and link checks.

## Deletion history

A ReFS link change alone cannot prove final unlink. When a rewritten
file disappears with its top-level directory, matching notifications
and journal history can preserve unrelated tracked files. Revoke the ID
and subtree and drop directory views if the last deletion appears as a
link change.

### Reconstruct the observation window

- `DeleteReplay.cs` uses one lookback for all final closes. Saved histories
  must cover the earliest creation and the prefix a fresh replay checks
  for conflicting IDs. Preserve the original retention bound across
  journal rollover or partial closes. Only continuous reads of that
  journal by this service extend it. Discard unverified link changes
  that roll out while pending.
- `LinkHistory.cs` replays all affected IDs together over 512 KiB, then
  4 MiB, then the budgeted window. Verify creation, direct write, close
  and any same-parent rename. Reopen the unlinked ID and confirm zero
  links, exact parent and record USN. Check live names, input identities
  and suffix. A filtered startup search in `InitialUnlinks.cs` still
  requires unfiltered replay and identity and deletion checks.
- Active reads and lookback share a deadline. Only lookback consumes
  the history window. A probe missing the start can defer if the same
  journal retains earlier records. After 512 KiB, 4 MiB and 16 MiB,
  a full ReFS read still missing a creation can try one earlier prefix.
  Estimate the cost of replaying the retained history through the last
  record using the measured bytes and elapsed time. Reserve the initial
  drain cost for parent and suffix checks. The new estimate can raise
  the deadline to at most 40 ms plus 1 ms per 128 verified entries,
  capped at one second from the original start. Never renew an expired
  read or extend a 12 ms probe. Recheck all IDs together. A conflict,
  lost coverage or incomplete history still forces a reset.

### Combine independent lifetimes

`DeferredDeletes.cs` traces direct write, optional same-parent rename,
unlink and final close to a stable non-root local parent. Invalidate
its subtree and all directory views and check every other notification.
Bind each last link change to its physical parent and parentless close.
For in-batch unlinks require matching records and complete local parent
coverage. For unrelated final deletions alongside a local directory move,
prove every unlink predates the active interval.

Check moves across the entire interval, even before creation. A file
history alone misses earlier moves. `DirectoryAncestry.cs` checks surviving
parents and ancestors against independently verified moves. Reject moved
ancestors, unexplained aliases and uncertain boundaries. `RemovedParents.cs`
traces every removed exterior child to a verified parent. Recheck all IDs
in the suffix before combining revocations.

An open file can be renamed before its first close. ReFS then carries
the creation and data extension flags through both rename records and
the close. Accept that sequence only when every target has this history
in one parent, loses its link and closes without a parent. Each direct
parent must itself have a complete deletion history leading to a
verified exterior ancestor. This proof cannot cover a surviving parent,
an index replacement or a saved prefix.

A sibling in the same removed parent can have the same rename sequence
and an ordinary deletion with a parent. Collect possible sibling IDs on
the first pass. On the existing second pass verify every use from the
start of the lookback, including uses before the target appeared. Require
the whole sequence in that parent and a single ordinary deletion. Reject
overlapping identities, uses as a parent and any later reuse in the
suffix. If the candidate table cannot grow, decline this proof without
changing the checks for ordinary deletions.

`RefsWrites` tracks completed rewrites by ID. A security change on the
creating handle followed by a separate reset to normal attributes needs
complete exterior history. Exterior rewrites cannot establish index
replacement or worktree placement.

An empty file can gain a named stream before the first ordinary data
write. `DeferredDeletes.cs` accepts this sequence only on fresh replay
through the actual final deletion. Require an empty creation and close,
stream change, named extension and close, ordinary extension and close,
then unlink and the parentless deletion. The named stream cannot prove
ordinary data. Require a stable exterior parent for every file in the
batch. Reject directory moves and removals, saved prefixes, worktree
placement and index replacement shortcuts for that batch.

For a temporary directory ending in `LINK | CLOSE`, `TransientDirectory.cs`
replays each lifetime, including explicit nested directory deletion.
An incoming new file needs both rename records and a complete write.
It may return to its source for reset to `Normal` and deletion. Verify
vanished IDs, stable parents and suffix. Keep both parents outside the
worktree and inputs or both inside. Locally, `TransientScope.cs` checks
both boundaries, retains notifications and invalidates both subtrees.
For a new enclosing directory renamed outside, check its parent and all
rename parents against worktree and input ancestors.

When opening a directory by ID returns error 87, `gapDetail` distinguishes
a missing `LINK | CLOSE` from a link change, directory move or other
unsafe edit. A later failure can identify incomplete capture or a failed
boundary check. On the first retry only, a V3.0 directory `LINK | CLOSE`
for that exact ID can request a replay under the original 12 ms deadline.
Keep the ID in the parent table and require a second error 87 without
using cached locations. The sole missing directory needs a complete
lifetime outside the worktree and its inputs, with no transfer, nested
deletion or directory move. Reject any later use of the ID as parent
or child. Keep link invalidations and both watches. Only an explicit
directory deletion can still lead to a second retry.

On NTFS, `LfsSnapshots.cs` identifies shared `lfs/tmp` files by USN history.
`NtfsDeletes.cs` verifies the unlink destination independently. See
[worktree cache coverage](../PORTABLE.md#worktree-cache).

## ReFS index replacements

Two swaps between reads can leave a parentless final close for the old
index. Ordinary USN reads expose IDs without names.

### Observe a single-link index

`IndexUnlinks.cs` records verified IDs. `IndexHints.cs` advertises ID pairs
in one session-local memory page per volume and journal. Recipients must
reopen and verify ID, parent and link count before taking a watermark.
`IndexObservations.cs` follows the ID through continuous reads. Require
unambiguous link loss, parentless final close and a different live index
in the same physical directory. Verify exterior directories are outside
the worktree and inputs. A hint alone proves none of this.

### Recover a missing name

Without a verified observation, reconstruct creation, placement and
unlink for a single parentless close. Require a different single-link
index in the same physical Git directory or linked worktree's common
directory. It must be on the worktree volume, outside the worktree or
at its root as `.git`. A gitfile pointing elsewhere inside the worktree
can put the index on a tracked path. Both checks below require a stable
journal end.

- **Sample by handle.** Notifications for `index` or `index.lock` can
  trigger [sampling](../src/FastGit/Monitoring/IndexSamples.cs)
  of the default `index`. A separate nonrecursive common
  directory watch only adds sampling opportunities. Require the old ID,
  one link and both watermarks after placement and no later than unlink.
  Leave the cursor and ordinary queues untouched.
- **Replay named V3 records.** If a fresh complete replay leaves the name
  uncertain, `IndexHistoryProof.cs` checks two successive `index.lock` to
  `index` renames. Allow one full-read attempt within the original deadline,
  reserving 2 ms for final checks. Limit it to 12 ms, a 1 MiB interval and
  18 pages of 64 KiB. Recheck parent and live index. A short probe can
  defer but never reads names or requests elevation.

Missing history, conflicting IDs or an inconclusive check leave a gap.
Process worktree changes and revalidate index and writes independently.

### Named journal access

Require [machine registration](../BUILD.md#hot-update-packaging) and the
[user setting](../PORTABLE.md#optional-refs-usn-helper) `PrivilegedUsn`
set to DWORD 1 under `HKCU\Software\FastGit`. Use existing daemon access
or an authorized helper. After access denial, only an
ordinary tracked Begin for `status`, `ls-files`, `diff`, `diff-index` or
`diff-files` may prompt in the same active, unlocked user session. CI,
SSH and `GIT_TERMINAL_PROMPT=0` suppress prompts. Windows consent for
the protected image is asynchronous. Git, hooks and daemon retain their
privileges. The triggering read falls back. Approval covers new requests.

`Program.cs` limits `fastgit-usn.exe` to this read-only check.
[UsnPipe.cs](../src/FastGit/UsnPipe.cs) uses a private local pipe for one
volume and journal. The daemon checks the launched helper's PID, image
and session. Before the handshake the helper [checks the daemon's identity](../src/FastGit/UsnIdentity.cs)
against its linked token, matching the user, session and logon.
A 160-byte request identifies interval, parent and two files. A 45-byte
reply binds yes/no to sequence and request digest. Names, pages and
device handles stay with the reader.

Reject late replies and retire the helper on disconnect, update or lost
permission. Stop at 64 requests, 75 idle minutes or four hours total,
whichever comes first. After normal exit or exhaustion of 64 requests,
the daemon may verify directly before sending a new request on the same
volume and journal within the original deadline. Never retry failed
exchanges or abnormal exits. Direct matches cannot emit the helper's
`proven` event.

When relaxing a check, [pair complete and incomplete observations](Testing.md#choosing-cache-regression-cases)
and select the [managed tests for that check](Testing.md#managed-test-filters).
