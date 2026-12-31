# Testing FastGit

Run the `just` commands from the **Git source root**. Find the
[code that owns the behavior](Architecture.md#integration-points) or
see [when to test](../BUILD.md#validation) for packaging and upgrades.

[Cache regressions](#choosing-cache-regression-cases) · [Event replay](#replaying-event-orders) · [Native tests](#native-git-tests) · [Measurement](#measuring-the-affected-operation) · [Benchmarks](#benchmarks)

| Change | Example | Default without a selector |
| --- | --- | --- |
| [Managed code](#managed-test-filters) | `just test 'FullyQualifiedName~IndexQueueTests'` | Excludes `Category=Slow` |
| Development launcher | `just test-cli Formats,Listings` | Forwarding and `self` smoke test |
| Standalone NativeAOT | `just test-publish PathQueries` | Publish, then run the same smoke test |
| [Packaged Git](#file-system-checks) | `just test-portable diff,WarmStatus` | Versions, status before and after edits, staging and service shutdown |
| [Git LFS and block cloning](#lfs-and-block-cloning) | `just test-lfs` | Patched Go tests |

Use a disposable repository for writes, including `update-index --refresh`.
Set `TEMP` and `TMP` on the target volume. Check both NTFS and ReFS if
their behavior differs. Check the runner's `Skipping` messages before
counting a file system case as covered.

- A .NET filter replaces the default exclusion. Select `Category=Slow`
  for the rename burst that overflows the directory watcher.
- Run [`just prepare`](../BUILD.md#workspace-git-sdk) once for comparisons
  with the matching Git for Windows. The [CLI runner](../tests/Run-Cli.ps1)
  prefers that copy and falls back to the first `git.exe` on `PATH` if
  it is missing. Select suites with commas to build once and run up to
  two PowerShell processes at a time. `Integration` covers
  broad comparisons. Narrower suites include `Formats`, `PathQueries`,
  `CommitDiff`, `StatusOptions`, `WorktreeDiff`, `Listings` and `Refresh`.
- [Packaged tests](../tests/Run-Portable.ps1) use the prepared Git and
  need a current [runtime](../BUILD.md#build). Use
  `just test-portable list` to find groups and scripts. Overlapping
  selectors run each script once.
- For full runs, `just test unit` includes slow managed tests and
  `just test all` adds all eight development CLI comparisons.
  `just test-cli all`, `just test-publish all` and `just test-portable all`
  select each suite's full run. Smoke tests are separate. See the
  [manual Windows CI workflow](../../../.github/workflows/main.yml) for
  the combinations it runs and the extra LFS check when a second file
  system is available.

## Choosing cache regression cases

[Audit existing traces](Diagnostics.md#inspecting-cache-reuse) from the
same build first. Commands using the same cache path can share evidence
of reuse, invalidation and publication. For changed behavior, give stock
Git and FastGit the same arguments and stdin in a small fixture. Compare
stdout, stderr, exit code and index. Never replay writes from a trace.

Start with the affected row and reuse existing coverage. When extending
reuse, pair a case that can safely reuse data with one that removes a
necessary piece of evidence. Check both the next read and any fill
that started before the change. A late fill must not restore a revoked
match.

| Change and starting point | Small comparison | What to check |
| --- | --- | --- |
| Parallel preload · [RebuildSharing](../tests/RebuildSharing.ps1) | Start two readers together, then start the second just before or after the first verified batch. For FSCache, compare `-uno` and `-uall` with one or several files per directory. | Count checks skipped while work remained. A bitmap can arrive after the reader checked those files. Git may still need the first lookup in each parent for a later walk. |
| Windows sessions · [SessionServiceTests](../tests/FastGit.Tests/SessionServiceTests.cs) | Compare [service and client session IDs](../PORTABLE.md#manage-the-service) for two callers in the same worktree. Test a missing local inbox and a failed handoff. | Check the daemon PID and start time, the next read and cancellation. A busy listener can drop a diagnostic sample. Record whether the test used separate Windows logins or [simulated sessions](validation/0.5.42.md#两个会话访问同一工作树). |
| Index replacement · [TrackedTransitionTests](../tests/FastGit.Tests/TrackedTransitionTests.cs) | Replace the index during a read with an identical copy, then repeat with one changed staged object. Insert an entry to shift positions when testing a [continuing helper](../tests/FastGit.Tests/RebuildProgressTests.cs). | Unchanged entries can survive. The changed entry needs a fresh check. An old slot must never certify a different path, and a helper using the old layout must lose permission to publish. |
| Directory sharing · [DirectoryFallback](../tests/DirectoryFallback.ps1) | After borrowing listings, change an ignore rule and add files under one parent. Leave a sibling unchanged. Compare with a native preload or Git's untracked cache (UNTR) already available. | Compare visible and ignored names, warnings and the index with stock Git. Check that the affected directory is read again and whether Git unnecessarily prefetched directories it had already read. |
| ReFS deletions and hard links · [DirectoryBoundaryLinkTests](../tests/FastGit.Tests/DirectoryBoundaryLinkTests.cs) | Combine a directory deletion with an independent link change. Remove a required notification or write through an unaccounted alias. | Limit invalidation to verified scopes only while the journal is continuous and all aliases are accounted for. Check that an unresolved edit cannot leave a clean bit in the live cache or a pending publication. |
| ReFS moves · [TrackedRootMoveTests](../tests/FastGit.Tests/TrackedRootMoveTests.cs) | Rename a top-level directory and edit a sibling of its first tracked file. Repeat with an edit to that first file instead. | When the old directory ID is unknown, only an untouched, verified direct child can support the [narrower invalidation](validation/0.5.42.md#实际移动与重查范围). |

To test cancellation, stop a producer after a verified batch. Check which
results remain usable under continuous observation, then introduce a
monitoring gap and verify that neither those results nor a late batch
can be reused. For journal replays, record which identities, parent
locations, notifications and subsequent records were simulated.

## Replaying event orders

Run `just test 'FullyQualifiedName~CacheInterleaving'` or substitute a
filter below. For watcher changes, check [actual notification delivery](#file-system-checks)
separately.

- [TrackedCacheTests](../tests/FastGit.Tests/TrackedCacheTests.cs) checks
  the bitmap and file identity at every step of 1,260 orders of two read
  and publish pairs, an edit, a replacement and a gap.
  [CacheFills](../src/FastGit/CacheFills.cs) records changes since a read
  began. [Publication](../src/FastGit/Repository.cs) rechecks the ticket
  and index version. A gap revokes all outstanding tickets.
- [CacheInterleaving](../tests/FastGit.Tests/CacheInterleavingTests.cs)
  checks 1,260 orders with cold and warm listings, reducing failures to
  minimal sequences. It interleaves tracked and directory reads, an index
  replacement, an ignore-file edit through another name and a worktree edit.
- [ReplayLateWrites](../tests/FastGit.Tests/LateWriteReplayTests.cs)
  feeds synthetic USN pages with controlled identity
  lookups, including a missing identity and a fill begun before an edit.
  [ObservationTests](../tests/FastGit.Tests/ObservationTests.cs) checks
  the watch queues and journal cursor across repeated short probes.
- [JournalInterleaving](../tests/FastGit.Tests/JournalInterleavingTests.cs)
  preserves each file's event order while varying page boundaries, query
  cuts, missing evidence and conflicting IDs. Stale matches and late fills
  that restore them fail the test. A different cut may change the evidence
  available. Detailed output reports these cost differences separately.

To replay the shortest legal sequence that reproduces a journal failure,
substitute the value printed by the reducer.

```powershell
$previous = $env:FASTGIT_TEST_INTERLEAVING
$env:FASTGIT_TEST_INTERLEAVING = 'None:|UONEDR'
try { just test 'FullyQualifiedName=FastGit.JournalInterleavingTests.JournalInterleavingReplay' }
finally { $env:FASTGIT_TEST_INTERLEAVING = $previous }
```

`|` starts the final drain. `UD` removes an open file's name and closes
it. `ONR` moves a directory and closes it. `E` edits a tracked file and
`L` changes another link. `CWF` interleaves creation, write and first
close with the move.

[ReFS replays](../tests/FastGit.Tests/JournalInterleavingReFSTests.cs)
cover temporary trees, replacements and delayed deletions observed from
different worktrees. Set `$env:FASTGIT_TEST_REFS` to the reduced value
and run `just test 'FullyQualifiedName~JournalInterleavingReplayReFS'`.

## Managed test filters

Pass these names after `FullyQualifiedName~` in the .NET filter.

| Behavior to check | Filter names |
| --- | --- |
| [Request headers, keys and reply shapes](Cache.md#cache-protocol) | `CacheProtocolTests` |
| [Index changes outside the worktree](Monitoring.md#drains-and-deadlines) | `CrossVolumeTests` |
| Incomplete directory operations, competing IDs, journal rollover | `DirectoryBoundary`, `LinkHistory`, `DeleteHistoryWindow` |
| Delayed closes and named index history | `DeferredDeletesTests`, `IndexHistoryProofTests` |
| USN reader, peer identity and message framing | `UsnDeviceTests`, `UsnIdentityTests`, `UsnPipeTests` |
| Request scope, machine registration and prompts | `NamedUsnTests`, `UsnRegistrationTests` |
| Installer options, image protection and failures after Git updates | `UpdateOptionsTests`, `UsnProvisionTests` |
| Idle or busy pipes, late joins and protocol checks | `TrackedProbeTests`, `ReaderBatchTests` |
| Global signals, service retirement and cross-session transfers | `SessionServiceTests`, `PreviousServiceTests`, `SessionMapTests`, `TrackedHandoffTests` |
| First borrowed match, repeated batches on a ticket, revocation and reuse after timeout | `RebuildMergeTests`, `TrackedCheckpointTests`, `RebuildProgressTests` |
| Overlapping directory fills, invalid frames and eviction | `ListingCheckpointTests` |
| Idle deadline and accept race | `TemporaryServiceTests` |
| Binary timing records and foreground samples | `FillTimingTests`, `ForegroundSamplesTests` |
| Built-in summaries | `LogCommandTests`, `DirectoryReportTests`, `RebuildReportTests` |
| Missing, contradictory or repeated counters | `TraceAuditTests` |

For the [offline activity report](Diagnostics.md#inspecting-cache-reuse),
run [`./contrib/fastgit/tests/ActivityImpact.ps1`](../tests/ActivityImpact.ps1)
directly. It generates its own sample logs.

## File system checks

Use `just test-portable <name>`. A stale parent can produce the right names
with an extra warning. Compare stderr and avoid probing the directory
before Git opens it. [Writing through another hard link](validation/0.5.38.md#通过另一个硬链接写入)
can also leave a stale file size in the listing.

| Script | Scenario |
| --- | --- |
| [`CheckIgnore`](../tests/CheckIgnore.ps1) | Compare NUL-delimited `check-ignore --stdin` output, including a directory prefix, every conflict stage and the last reply before a submodule error. [Index lookup measurements](validation/0.5.42.md#批量查询忽略规则) include process startup. |
| `PortableTrackedLinks` | Keep a writer open on an external hard link. Cover long paths where only the parent can be enumerated. On ReFS trace the first read after writing and removing an alias, before a direct lookup refreshes the listing. Check for a monitoring gap. |
| `RebuildSharing` | With a live USN journal on NTFS or ReFS, hold the trigger and mix scoped and unscoped readers. Check that a worker keeps forward order for conflicting directory spellings, then introduce changes and replace the index. |
| `DirectoryFallback` | With a live USN journal on NTFS or ReFS and at least two processors, compare unscoped status during a rebuild with stock Git. |
| [`DirectoryPathspec`](../tests/DirectoryPathspec.ps1) | Compare writable multi-root status with stock Git at exactly half the index and one entry above it. Check globs, overlapping ranges, case-only moves and the fallback without a ticket. |
| [`DirectoryPipeline`](../tests/DirectoryPipeline.ps1) | On ReFS with at least two processors, compare empty and populated leaves. Hold a rule read after the first handoff. Change alternating branches and check both invalidated pages and the remaining loans. Compare the visible paths and index with stock Git. |
| `ScopedDirectoryWatch` | On NTFS with at least two processors, write and rename within a large branch. |
| `HeldDirectoryListings` | On ReFS with at least two processors, remove an open file's name, then its parent with both handles still open. Check a fresh ignore-rule lookup and a concurrent rule change when Git cannot use a shared listing. |
| `AdaptiveScans` | On NTFS with at least two processors, check prefetch reduction and recovery when an excluded branch becomes visible. |
| [`ScanSessions`](../tests/ScanSessions.ps1) | On NTFS with a live journal and at least two processors, check global scan signals against local controls. Keep required foreground workers. Run separately from other scan tests on that volume. |

## LFS and block cloning

For [LFS data paths](LFS.md), `just test-lfs` covers the protocol,
snapshots, local transfers, checkout, index handoff, volume flushes
and `gitobj` pack delta reuse. Use `just test 'FullyQualifiedName~LfsCleanCacheTests'`
for the [managed digest cache and LFS request formats](../tests/FastGit.Tests/LfsCleanCacheTests.cs).
Run Git's [`t0021-conversion.sh`](../../../t/t0021-conversion.sh) for packet changes.

Select `just test-portable lfs` or an individual script. Use
`just test-portable PortableFileCopy` for ordinary copies in the separate
`write` group.

| Script | Check |
| --- | --- |
| `PortableFileCopy` | Compare local clones and `stash apply --index` with stock Git. Check shared extents, write isolation and conflicting writers on ReFS, byte copies on NTFS. |
| `PortableLfs` | Version startup, local push and pull, sparse selection and status across linked worktrees |
| `PortableLfsSparse` | Conflicts, scan errors, concurrent staging and index redirection during download |
| `PortableLfsStore` | Store selection and object integrity |
| `PortableLfsDiff` | Changes during a diff |
| `PortableLfsCow` | Checkout order and block sharing |
| `PortableLfsReuse` | Reuse and invalidation between diff and add on ReFS |

Point `TEMP` and `TMP` to ReFS for `PortableLfsReuse` and physical checks.
[LfsCowBlocks.cs](../tests/LfsCowBlocks.cs) flushes dense fixtures and
uses retrieval pointers to compare allocated clusters and distinct file IDs.
NTFS covers streaming and content checks. To check `GIT_LFS_SKIP_SMUDGE`
with a store on a different volume, keep the worktree on ReFS and run
[`PortableLfsCow.ps1`](../tests/PortableLfsCow.ps1) directly with
`-Root <runtime directory> -OtherTemp <directory on the other volume>`.

## Native Git tests

Run [Git's test harness](../../../t/README) from `t/` in the
[workspace SDK shell](../BUILD.md#workspace-git-sdk). Even when testing
the packaged command, [test-lib.sh](../../../t/test-lib.sh) requires
`GIT-BUILD-OPTIONS`, `templates/blt` and `t/helper/test-tool.exe` from
the source build. [`just native`](../scripts/Build-NativeGit.ps1) targets
only `git.exe` and `git-merge-one-file`.

Set `GIT_TEST_INSTALLED` to the runtime's absolute `cmd` path and
`TEST_OUTPUT_DIRECTORY` to a short, isolated absolute path. Check
`"$GIT_TEST_INSTALLED/git" --exec-path` before testing a packaged helper.

- For stash, run `t2500-untracked-overwriting.sh`, `t3420-rebase-autostash.sh`,
  `t3903-stash.sh`, `t3904-stash-patch.sh` and `t3905-stash-include-untracked.sh`.
  Cover both replacement directions, concurrent edits during clean,
  selected paths, unrelated staged changes and index extensions.
- For directory replacement with the resolve strategy, run `t1004-read-tree-m-u-wf.sh`,
  `t1012-read-tree-df.sh`, `t6060-merge-index.sh`, `t6415-merge-dir-to-symlink.sh`,
  `t7605-merge-resolve.sh` and `t7611-merge-abort.sh`. Portable tests also
  call `git merge-one-file` directly.

## Measuring the affected operation

Look for both long individual waits and repeated work across short
commands. Group rebuilds by worktree, service process and `rebuildId`.
Match a foreground sample to its cache requests by client PID and
time window. Do not count an overlapping request twice or interpret
an absent counter as zero.

- For concurrent readers, measure from the first launch to the first
  and last exits. Report foreground and helper checks separately, along
  with time from queuing to readiness when background work changes.
- For an index handoff, measure the publishing command, the next
  reader and the elapsed time across both. Moving work into publication
  can increase the first command's latency.

Report fewer checks as a reduction in work. Claim a speedup only for
the operation whose elapsed time improved. In one
[ReFS comparison](validation/0.5.41.md#目录删除与另一处硬链接变更),
checks fell from 8,192 to 10 while the two reads took 147 ms instead
of 144 ms. See [more counterexamples](validation/README.md#从反例查起).

## Benchmarks

Use the assembled distribution. The first command takes a small test
worktree. The others create disposable repositories.

```powershell
just benchmark D:\Repos\Example 30
just benchmark-edit 30 2000
just benchmark-refresh 30 20000
just benchmark-writes 20000 3
```

- [Measure.ps1](../benchmarks/Measure.ps1) compares stock and packaged
  `status` and `ls-files --stage` with optional writes disabled. Check
  index digests before and after, stdout and stderr digests and exit
  codes. Extra stock status checks disable FSMonitor, the untracked cache
  and FSCache. First samples retain service and OS caches. Warmups are
  separate. `-Trace` records Trace2 PERF after timing. The
  [offline trace audit](Diagnostics.md#inspecting-cache-reuse) takes EVENT data.
- `benchmark-edit` compares successive edits and restores with stock Git.
  `benchmark-refresh` runs `update-index --refresh` on separate indexes and
  compares staged entries and stat fields.
- `benchmark-writes` compares the same Git with `FASTGIT_BYPASS=1` and the
  client enabled. It times `add`, `commit`, `checkout`, a fast-forward and
  a two-parent merge plus the next two read-only status requests. Call
  [Writers.ps1](../benchmarks/Writers.ps1) with `-Root <runtime directory>`
  and `-SkipHash` for zero-checksum indexes.

### Intermittent changes

Reserve the local runtime for `just observe D:\Repos\Example 10 60 5`.
This runs ten rounds of read-only status, waiting 60 seconds between rounds.
Every fifth round and the final round run a stock disk check between
two packaged queries.
A full disk check can run LFS filters. Changing results and matches without
tracked or directory hits are inconclusive. The script rechecks stable
differences and fails on errors, confirmed mismatches or no comparable samples.

[Observe.ps1](../benchmarks/Observe.ps1) refuses an existing service for
this installation and worktree and stops its own on exit. Reports default
to `contrib/fastgit/artifacts`. Use `-Output` for a new local report path
outside the measured worktree and its Git directories.
