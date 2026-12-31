# FastGit diagnostics

## Inspecting cache reuse

Start with existing logs. Run `just` from the fork root. Run
`git fastgit` at the affected worktree root or use
`git -C <root> fastgit ...`.

| Question | Evidence |
| --- | --- |
| Which checks did one command skip? | [Audit Trace2 EVENT](#trace-a-git-command) with `just audit-trace D:\Temp\fastgit.jsonl`. |
| What took time inside Git? | Compare [foreground samples](#investigate-a-slow-command), [directory queries](#inspect-directory-queries) and [fill times](#reading-fill-times) in `git fastgit report --json`. |
| When could readers reuse the rebuild? | [Follow a rebuild](#follow-a-rebuild) from the gap through the first verified entries and final validation. |
| Why did the cache go cold again? | [Inspect cache events](#inspect-cache-events) and [monitoring gaps](#check-monitoring-gaps) in activity JSONL. |
| Did the daemon serve requests? | Compare [worktree counters](../PORTABLE.md#read-the-counters) from `git fastgit stats --full --json` with matching `pid` and `startedAt`. |

Read `trackedHits` in context. In `stats` it counts requests that supplied
tracked data. In a `foreground` event it counts file checks Git skipped.
One command can hit several caches and still check files. Single-entry
index hits appear in `stats` but lack a Trace2 marker. Missing fields
mean unknown throughout this guide.

For a passive snapshot during a rebuild, omit `--wait`. Both `cleanEntries`
and `directoryViews` read zero even when readers can borrow results.
With `--wait`, the client closes the pipe and requests stats again after
the current rebuild ends.

For performance, [measure the affected operation](Testing.md#measuring-the-affected-operation)
from launch through exit against matching stock Git. Fewer checks alone
cannot establish a speedup. For suspected incorrect results, compare
output, exit status and the actual index, using the same inputs. Never
replay a recorded write to gather evidence.

### Editor queries

Compare the editor's Git path with the terminal's `git --version`.
For VS Code Server, use the Git output on the machine hosting the
extension. Estimate the start of each command by subtracting its
duration from the logged finish time. Repository discovery can overlap
the first `status`. Two nearby `status` rows can also come from different
clients. See the [recorded comparison](validation/0.5.42.md#先区分客户端).

Check [session IDs](../PORTABLE.md#manage-the-service) and the service
lifetime before matching a Git process to a `foreground` row. Session 0
is valid. An absent ID in an older log is unknown. If the editor omits
PIDs and the time intervals disagree, keep the two observations separate.
For a single command use [Trace2](#trace-a-git-command). The editor's
`GIT_OPTIONAL_LOCKS=0` still permits cache reads.

## Trace a Git command

`just audit-trace` reads an existing Git Trace2 EVENT JSONL file offline.
It needs neither a FastGit build nor a Git invocation. [Performance output](../PORTABLE.md#trace-a-git-command)
and activity logs lack the required session data. If evidence is missing,
[capture the next planned operation](../README.md#怎样确认缓存命中) with the packaged
`cmd/git.exe`. Set `GIT_TRACE2_EVENT` to a new absolute path outside the
worktree and `GIT_TRACE2_EVENT_NESTING` to `8`. Restore both settings
afterward. Keep traces private because they can include paths and arguments.

The [audit](../tests/FastGit.Tests/TraceAudit.cs) matches `start` and `exit`
by session and separates threads and repositories. It checks paired tracked
counts, requires `directory/checks <= directory/reused` and rejects any
directory or path visits in the same `read_directory` region as a complete
hit. Exit `0` means the observed evidence passed, `1` means a contradiction
and `2` means insufficient evidence or malformed input. `Nonzero` counts
Git's own nonzero exits separately. A pass cannot prove semantic equivalence.

`Covered` counts complete commands once if they have a copy pair, a
tracked or directory batch, a rebuild marker or confirmed literal bitmap
use by `diff-files`. Check `TrackedBatches` and `DirectoryBatches` before
interpreting a zero. A shallow trace can omit an entire category.

### Tracked files and preload

Trace keys below belong to `fastgit` unless another category is named.

| Trace2 key | Interpretation and audit fields |
| --- | --- |
| `tracked/hits`, `tracked/checked` | `TrackedHits` counts skipped checks, `TrackedChecked` actual checks. `tracked/late_hits` (`TrackedLateHits`) is the subset of hits saved by a mid-preload probe. A bitmap can arrive too late to help. |
| `tracked/by_name`, `tracked/by_parent` | Worktree-relative lookups including extra FSCache verifications, and successful lookups relative to the worker's most recent enumeration handle. |
| `tracked/workers`, `tracked/fscache` | Preload threads limited by work and physical cores, and native FSCache preload `lstat` calls. |
| `tracked/recheck_paths`, `tracked/recheck_lstat` | `TrackedRecheckPaths` counts distinct names selected after a gap. Only a nonempty set produces `TrackedRecheckLstat`, successful regular-file refreshes including repeat lookups. Both are separate from hits. |
| `tracked/route_pending`, `tracked/route_parents` | Remaining entries and parent runs. Compare estimates `tracked/route_direct_us` and `tracked/route_fscache_us`. Of `PreloadRoutes`, `FsCacheRoutes` selected enumeration (`tracked/route_fscache=1`). |
| `tracked/route_stalled` | Recent queue size prompting a direct pass after repeated deferral. `StalledRoutes` counts such passes. |
| `scan/requested_workers`, `scan/granted_workers`, `scan/contention` | `ScanBudgets` counts parallel requests. `LimitedScans` counts those reduced by volume contention. |
| `tracked/published`, `tracked/revoked_bytes` | Accepted positions including revocations, and size of the separate revocation bitmap. |

### Rebuild readers

| Trace2 key | What it proves |
| --- | --- |
| `rebuild_bypass=1` | `RebuildBypasses` includes commands that skipped the pipe locally and are absent from the daemon's `rebuildBypasses`. A bypass alone adds no batch. |
| `rebuild_transition=1` | `RebuildTransitions` counts commands that encountered a rebuild after an [earlier cache reply](Cache.md#begin-and-release) or during publication. The earlier reply need not include a ticket. |
| `rebuild_partial=1` | `RebuildPartials` includes readers with no initial bitmap. Check hits for actual reuse. |
| `tracked/checkpoint_entries`, `tracked/checkpoint_ready` | `CheckpointEntries` totals matches offered early. `CheckpointsReady` counts confirmed gains. The final transfer can repeat earlier offers. |
| `tracked/refresh`, `tracked/armed` | `TrackedRefreshAttempts` includes failures and probes skipped before opening the pipe. `TrackedRefreshes` counts bitmap replies. `TrackedArmed` counts preloads whose observation window remained open at the end. Publication still requires validation. |
| `tracked/reverse_workers` | `TrackedReverseWorkers` counts worker ranges scanned backwards by FSCache readers joining a rebuild. Compare with `tracked/workers` in the same preload. Zero means all ranges stayed in forward order, for example to warm a walk after initial hits or to avoid a case collision. A missing counter does not establish the direction. |
| `tracked/supplement` | `SupplementBatches` includes zeroes. `SupplementEntries` totals positive records staged before validation. The audit checks against the same partial read's checks and frame size. |
| `tracked/handoff`, `tracked/handoff_listings`, `tracked/handoff_listing_bytes` | `StagedEntries`, `StagedListings` and `StagedListingBytes` describe the trigger's transfer before validation. Use the [final rebuild row](#follow-a-rebuild) for accepted gains. |

One preload can try up to eight refreshes and offer more than eight
batches. A later FSCache reader can defer opening the pipe until progress
is signaled. The helper disables Trace2. Find its PID in the activity log.

### Literal paths, index writes and file copies

- `pathspec/literals` counts arguments used to build a bitmap.
  `LiteralDiffFiles` requires a matching `pathspec/diff_literals` on the
  same thread and repository when `run_diff_files` uses the bitmap,
  including after direct or serial checks.
  `LiteralPreloads` also requires `pathspec/preload_literals` from native
  preload workers without a ticket. The direct queue omits that key.
  Argument counts say nothing about matched files or hits.
- `IndexWrites` counts `index` events named `write/cache_nr` during
  serialization, before the final rename. `extension/untracked/fsmonitor-gap`
  reports `empty` or `walked` when writing UNTR after losing monitor coverage.
- `FileCopies` counts pairs of `cow/bytes` and `cow/cloned`. `CopyBytes`
  sums source sizes. `ClonedBytes` counts logical bytes, possibly including
  an incomplete final cluster. Verify physical sharing separately with
  retrieval pointers.

## Investigate a slow command

Choose the input that covers the command. Keep log files in append
order for the offline audit. Sort by `timeUtc` only when displaying
[related events](../PORTABLE.md#follow-a-rebuild).

| Scope | What to read | What to check first |
| --- | --- | --- |
| Up to 1,000 recent events across both segments | [`git fastgit report --json`](../PORTABLE.md#activity-logs) | `atLimit` flags a full window. Check `versions` when `mixedVersions=true` before interpreting totals such as `cacheMs`. |
| One existing activity JSONL file | `just audit-activity <file>` | Inspect `skippedLines` and `groups` by worktree and version. Invalid lines can break the link from a gap to later fills. |
| One invocation | `git fastgit logs --jsonl --limit 1000` | Match the `foreground` row and fills by daemon `pid`, `clientPid` and time. Check `workerPid` separately for background work. |

`git fastgit logs --path` identifies only the current segment. If combining
segments for an audit, put the previous `.1.jsonl` first. For multiple
worktrees, give every row a `file` value of 8 to 64 hexadecimal digits,
distinct per worktree. Without `file`, the audit assumes one worktree.

Compare `foreground` groups for the same version, command, reason, trigger
and workload. Outside rebuild sampling, `slow command` captures cache
clients taking at least 500 ms. Fast hits usually leave no record. A
stalled process may never reach the exit callback. Check [losses](#log-delivery)
before interpreting the samples. They cannot give an overall hit rate.

| Individual row | How to compare samples |
| --- | --- |
| `elapsedMs` | Windows entry to Git's exit callback, excluding launcher, earlier loading and final cleanup. `timed` is the denominator for `medianMs`, `p95Ms` and `maxMs`. `slow` and `over10s` start at 500 ms and 10 seconds respectively. |
| `cacheBeginMs`, `cachePublishMs`, `preloadMs` | Client calls and elapsed preload across workers. Preload excludes initial lookup and final publication but overlaps probes and early batches. Never sum these intervals or their separate P95s. |
| `trackedHits`, `trackedChecked`, `trackedLateHits` | Compare skipped and actual checks. `trackedReused` counts samples with positive hits, `trackedSamples` all samples reporting hits. `trackedLateSamples` includes zeroes. Late hits are part of `trackedHits`. |
| `trackedHits`, `directoryHit` | `reuseSamples` counts rows reporting either field, including zero or false. `reused` requires positive tracked hits or a complete directory restore. Partial subtree or listing reuse alone does not qualify. |
| `preloadRoute`, `limitedScans` | Compare `directRoutes`, `fsCacheRoutes`, `mixedRoutes` and scans limited by contention on the same volume. Check `preloadLstat`, `refreshLstat` and `directoriesVisited` for actual work. |
| `mainThreadCpuMs` | Cumulative user and kernel CPU on the main thread for commands taking at least 500 ms. Low CPU alone cannot identify the wait. Workers are excluded. |
| `directoryOpenWarnings`, `directoryWarningMs` | Compare `directoryWarningSamples` with total warnings. Warning time includes synchronous stderr writes, can overlap traversal and is absent without warnings. Check that the caller drains both streams. |
| `pathspecItems`, `pathspecKind` | Parsed selection for `diff-files`. A selection alone does not imply a directory walk. |

For commands taking at least 10 seconds, `longDirectory` means prefetch
and traversal took at least half the time. `longPreload` means preload
stat calls reached half the index size. Calls can repeat, so check
`preloadMs`. Both totals already include `longBoth`.

## Follow a rebuild

[Select related rows](../PORTABLE.md#follow-a-rebuild) by worktree,
version, daemon `pid` and `rebuildId`. Match `clientPid` and the time
window to the command. Events can arrive out of order.

| Event or field | Interpretation |
| --- | --- |
| `foreground` | `rebuild trigger` initiated work. `rebuild in progress` could borrow matches. `rebuild during command` means the command had already received a cache reply and may have reused data. |
| `rebuild` | Follow `queued`, `started`, then `completed`, `failed` or `cancelled`. Check `trigger`, `rebuildDetail`, `triggerKind` (tracked, seed or manual) and `triggerPlan`. A gap can reuse an earlier plan. `triggerCommand` can identify the reader even without an exit sample. |
| `triggerPid`, `workerPid` | Initiator and helper. Compare `ownerExitCode` and `workerExitCode` when observed. A cold index-only `ls-files` can run inside the daemon without a helper or worktree scan. |
| `elapsedMs` on outcome | Queue to outcome including `queueMs`, `workerMs` and `validationMs`. `startupMs` covers the earlier handoff. `firstVerifiedMs` runs from queuing to first availability, possibly before trigger exit or only at final publication with zero `progressBatches`. |
| `foregroundOffers` | Trigger and other readers' intermediate batches plus other readers' final offers. Compare `foregroundBatches` accepted with `foregroundRejected`. `foregroundRejectReason` gives the last rejection. An FSCache reader borrowing all matches can send an empty frame (`no records`). |
| `handoffEntries`, `foregroundVerified`, `workerVerified` | Gains from the trigger's separate final transfer, foreground batches and helper. Later changes can revoke gains. Check final `cleanEntries` and `directoryViews`. Even completion can mean `index only`, `directory only` or `empty`. |
| `after rebuild` | First eligible hit for retained tracked data or a directory view. Index-only results have no such sample. |

On helper `cache` rows, `trackedHits` measures initial reuse. The helper
can receive up to two updates with progress replies. The first combines
earlier contributions. A second needs substantial new matches and reflects
intervening invalidations. `trackedSkipped` counts omitted direct checks.
With FSCache, `trackedVerifySkipped` counts only extra verifications saved.
Git still warms the parent listing and runs `lstat`, so this count cannot
exceed `trackedChecked`. Neither skip counts as a hit.

`index unavailable` means the original index could no longer be verified.
`ticket invalidated` blocks remaining publications. `worker timeout`
marks the 180-second limit. A cancelled ticket cannot contribute again.
Already verified data can survive a failed scan if worktree and index
validation still succeed.

Both reports group rebuild events by worktree, version and `rebuildId`.
Check `missingQueue`, `missingStart`, `missingEnd`, `conflictingEnds`,
`queuedOnly` and `unlinkedEvents`. A task may still be running or straddle
the window. Foreground `unlinked` counts rebuild samples without a matching
task. Manual rebuilds and writer probes alone produce no foreground sample.

Each task contributes once to `rebuilds.outcomes`. Each of `startup`,
`queue`, `worker`, `validation` and `firstVerified` has its own `timed`
count. Zero means no recorded duration. `supplementTasks` includes tasks
reporting zero offers. Both reports separate cancellations from failures.
The daemon includes cancellations in `rebuildsFailed`.

## Inspect cache events

Read `kind`, `command` and `reason` together. For repeated misses,
compare `generation`, `indexTransitions`, `rejectedPublishes`, `journal`,
`overflows` and `lastGap` within the same daemon run.

| Kind | What to look for |
| --- | --- |
| `service` | Match version and `serviceId` within a worktree, or PID and time in older logs. `serviceDetail` distinguishes `cold start` from `start`. On `stopped`, `elapsedMs` gives lifetime. Reasons include `stop`, `detached` (worktree changed), `retire` (build changed) and `error`. For `temporary idle`, compare verified `indexEntries` with `indexSamples` and `indexEntriesMax`. |
| `cache` | `tracked`, `directory` or `index` requests. Distinguish cold fills, partial fills and slow requests. Partial fills appear for tracked rebuilds and slow requests. `clientPid` can identify a helper. |
| `reject` | The daemon declined the fill. Repeated rejections with the same source and reason can produce just one row. Compare `rejectedPublishes` in `stats --full --json` for the count. |
| `bypass` | For `reason=preload rejected`, check `preloadDetail` to see why the directory walk lost its tracked ticket. Persistent limitations such as an unavailable journal can appear once across many requests. Ordinary lookup misses are omitted. |
| `invalidate` | Worktree change batch (`watch`), index update (`index`) or reset. Loss of coverage produces a separate [gap](#check-monitoring-gaps). |
| `lock` | `command` identifies the writer. Lock wait `elapsedMs` includes `queueMs` spent waiting for a turn. |

In `service`, compare `withRebuildId` with `unlinked` starts lacking a
matching rebuild. `earlierStartsWithoutStop` requires a start with an ID,
a later start of that version and no matching stop in the window. The
latest daemon may still be running. Check `systemUptimeMs` and `jobObject`
at startup. `killOnClose` counts starts in jobs configured to terminate
members on close. Neither membership nor a missing stop proves the cause.

On fills and rejections, compare `pathspecItems` and `coldInFlight`
(other pending cold tickets of the same kind and key at issue).
`trackedMode` distinguishes `serial`, `direct` and `fscache` scans.

## Check monitoring gaps

`monitoring` groups diagnostics by version, event kind, `gapDetail`,
`boundaryDetail` and `deleteStage`. On individual `gap` rows with
`command=watch`, read `gap` and `gapDetail` for the cause and `gapPhase`
for the check that detected it. The requesting `clientPid` may differ
from the writer. See [monitoring](Monitoring.md) for validation rules.

| Fields | Interpretation |
| --- | --- |
| `changedPaths`, `invalidatedEntries` | Watch change records or changed index paths, and verified tracked positions revoked. |
| `dirtyViews`, `droppedViews`, `scopedParents` | Views dirtied, views discarded and parent subtrees to revisit when only the affected directories could be verified. |
| `boundaryDetail`, `mixedParents` | Failed boundary step such as `ancestry`, `attributes` or `suffix`, and mixed deletion parents. ReFS `late link` details distinguish history, parent, file identity and creation checks. `late write` can also indicate incomplete capture, failed final checks or timeout. |
| `usnStart`, `usnFirst`, `usnEnd` | Starting cursor, retention floor and exclusive end. Distinguish missing cursor, failed query, journal change, overrun and cursor mismatch. A changed journal can make positions incomparable. Only `journal overrun` with `0 <= usnStart < usnFirst <= usnEnd` contributes `usnFirst - usnStart` to `usnMissingBytesMax`. |
| `usnCursorAgeMs` | Time since initialization or last completed observation. Deferred probes and read-ahead cannot reset it. |
| `queuedWorktreePaths`, `queuedIndexPaths` | Notifications collected before the check, excluding the kernel queue. The latter requires a separate index watch. `usnCursorAgeMsMax`, `queuedWorktreePathsMax` and `queuedIndexPathsMax` can describe different events. |
| `usnBudgetMs`, `usnTimeoutStage` | Compare `pages`, `parents`, `history` or `boundaries` with `usnPages`, `usnRecords`, `usnParents`, physical `usnLookups` and cached `usnOutsideHits`. Volume-wide activity can contribute. `usnReadMs` includes `usnResolveMs` for parents and extends through final scope checks on boundary timeout. |

For delayed ReFS deletes on `gap` or `invalidate` rows, compare
`deleteFiles` targets, `deletePending` histories and `deleteReused`
targets resolved from memory. `deleteStage` distinguishes `memory`,
`window` (budget exhausted) and `missing` (history lacks the start).
Compare `deleteAttempts`, retained span `deleteRetainedBytes`, farthest
lookback before the cursor `deleteLookbackBytes` and total `deleteReadBytes`.
Retries can count the same bytes repeatedly.

For index closes, check the [ReFS helper events](../PORTABLE.md#inspect-cache-events)
in the original log. The offline audit skips valid `usn` rows when linking
gaps to fills. A named or sampled index observation on a `gap` row cannot
prove batch acceptance. Look for the corresponding `invalidate` row and
compare `recoveredDeletes` in `stats --full --json` on the same daemon.

`largeGaps` counts gaps revoking at least 500,000 verified tracked
entries. In the offline audit, `nextSlowFills` counts cold or partial
fills lasting at least 10 seconds in the immediately following generation
of the same daemon run. `nextSlowGenerations` counts each such generation
once. Adjust `-LargeEntries` and `-SlowMs` in
[Measure-ActivityImpact.ps1](../scripts/Measure-ActivityImpact.ps1).
One gap can precede zero or several fills. These counts cannot establish
causality, a hit rate or a full-scan count.

## Inspect directory queries

Match `foregroundDirectories` by version, command, `directoryQuery`
(`status` or `ls-files`), `directoryDisplay` and `pathspecKind`. Mixed
patterns still get one category. `directoryPrefix` marks a nonempty walk
prefix, `directoryWritable` a held status lock and `directoryUntracked`
an untracked cache (UNTR) present at lookup. For multiple walks, the
foreground row totals visits but details only the longest query by client
time. Group median and P95 measure the whole command.

Read `directoryRestore` with `directoryFallback`. For example, `scope`
with `pathspec` or `display flags` prevents partial reuse. An unscoped
read-only status can still prefetch under `rebuild` or `unavailable`
when neither UNTR nor preload supplies listings.

| Activity fields | Corresponding Trace2 evidence |
| --- | --- |
| `directoryHit` | `directory/hit` marks complete restoration. `directory/borrowed` marks a view borrowed from a writable query. |
| `directoriesVisited`, `directoriesReused`, `checksReused` | Compare visits with skipped subtrees (`directory/reused`). The subset `directory/checks` needed only a decision about contents. |
| `preloaded`, `untrackedCandidates`, `untrackedHits`, `untrackedNodes` | `directory/preload_fscache` marks accepted preload reuse, `directory/preload_local` process-local reuse. `directory/untracked_candidates`, `directory/untracked_cache` and `directory/untracked_nodes` count candidate leaves, reused leaves and directly reused nodes. |
| `listingsAvailable`, `listingsReused` | `directory/listings_available` counts distinct eligible pages after dirty filtering (`ListingsAvailable`). `directory/listings_reused` counts opens (`ListingsReused`). A check followed by a walk can open one page twice. Both count as visits and neither adds to `DirectoryHits` or `DirectoryReused`. |

### Shared listings and prefetch

`directory/listings_ticket=1` grants sharing permission. `ListingTickets`
counts such walks. `CheckpointListings` sums `directory/listings_checkpoint`
acknowledgements across batches, possibly repeating a directory.
`directory/listings_clean_descendants` counts records using a clean prefix
before deduplication. `directory/listings_watch_us` includes watch setup
before lookup even on an exact hit.

`listingsDetail` distinguishes `changed`, `scoped reuse`, `retry` and
`scoped reuse and retry` after the worktree watch loses coverage.
Compare `directory/listings_scopes`, `directory/listings_changed`,
`directory/listings_scoped_used` and `directory/listings_prefetch_retry`
with `ListingScopes`, `ListingWatchChanges`, `ScopedListingOpens` and
`ListingRetryCandidates`. These measure guarded prefixes including nested
ones, watch changes, subsequent guarded opens and directories selected
for another prefetch pass.

For the walk's own predictions, compare `prefetchCandidates` with
`prefetchPlanned`. Trace2 reports `directory/prefetch_candidates` and
`directory/prefetch_planned` per pass. `PrefetchPlans` counts plans and
`PrefetchOmitted` counts predictions left for on-demand reads. Zero in
`directory/prefetch_previous_permille` includes estimates below 1/1000.
Final totals include retries. `prefetchUsed` equals `prefetched` minus
`prefetchUnused` (`directory/prefetched` minus `directory/prefetch_unused`).

On a walk that begins before prefetch finishes, `directory/prefetch_initial`
counts completed reads at the start of the walk, including pages that can
still fail validation. `directory/prefetch_overlap_us` measures the time
that workers and the walk overlapped. `directory/prefetch_tail_us` measures
remaining enumeration time at the final join, excluding checkpoint and
pool cleanup. Both values can be zero. Later handoffs and any wait at
the end count toward directory hooks.
The audit totals these counters as `PrefetchInitial`, `PrefetchOverlapUs`
and `PrefetchTailUs`. They are absent on synchronous walks. Do not add
overlap to the traversal time.

When stages overlap, report the earliest affected stage in the order
below, even if a later stage observed the change first.

| First loss in `prefetchStage` | `directory/prefetch_stage` | Evidence across both passes |
| --- | --- | --- |
| No observed loss | 0 | Check counts even if a watch changed. |
| `read` | 1 | `PrefetchReadFirst` counts walks skipping reads. Compare `prefetchSkipped` (`directory/prefetch_skipped`) with `prefetchAttempted` (`directory/prefetch_attempted`). |
| `accept` | 2 | `PrefetchAcceptFirst` counts walks losing completed pages. Compare `prefetched` with `prefetchAccepted` (`directory/prefetch_accepted`). |
| `borrow` | 3 | `PrefetchBorrowFirst` counts later failures. An ignore-file check alone can fail with zero refused opens in `prefetchExpired`. |

`prefetchDetail` distinguishes `changed`, `scoped change` and `watch error`.
`directory/prefetch_changed` reports unused pages, possibly zero.
`directory/prefetch_scoped_used` counts pages used under independent
protection after a change. Check `directory/prefetch_scope_failures`,
`directory/prefetch_scope_error` and `directory/prefetch_watch_error`.
Detailed ReFS notifications can preserve unaffected pages on a changed
branch. Missing detail in older logs is inconclusive.

Compare `prefetchSamples` with `listingsSamples`. In the audit,
`PrefetchWalks` and `ListingWalks` count walks reporting the corresponding
scopes. For both `directory/prefetch_*` and `directory/listings_*` the
following distinctions matter.

| Activity fields | Trace2 suffix and meaning |
| --- | --- |
| `prefetchScopes`, `listingsScopes` | `directory/prefetch_scopes` and `directory/listings_scopes` count guarded prefixes. `directory/prefetch_subscopes` and `directory/listings_subscopes` count nested ones. |
| `prefetchCovered`, `listingsCovered` | `covered` counts planned reads or distinct pages guarded below the top level. The audit checks coverage and requires consumed prefetch results to have passed acceptance. |
| `prefetchInvalidated`, `listingsInvalidated` | `invalidated` counts observed scope losses. |
| `prefetchExpired`, `listingsExpired` | `expired` counts refused opens, including repeats. |
| `prefetchRechecked`, `listingsRechecked` | `rechecked` counts fresh reads forced by tracked-name or single-subdirectory checks on ReFS or unconfirmed volumes. Audit totals `PrefetchRechecked` and `ListingsRechecked` can include repeated opens without a watch firing. |

Trace2 alone records `directory/prefetch_child_probes` and
`directory/listings_child_probes` after the corresponding recheck counts.
`PrefetchChildProbes` and `ListingsChildProbes` include failures. Each open
attempts at most one such lookup, even if it needs a full read.

### Directory work and timing

On foreground, fill and rejection rows, compare each stage's own `timed`
count. Nested times already contribute to their parents.

| Activity field | Trace2 key | Work measured |
| --- | --- | --- |
| `directoryPrepareMs` | `directory/prepare_us` | Restoration and prefetch after lookup, including `directoryPrefetchMs` (`directory/prefetch_us`) and `untrackedVerifyMs` (`directory/untracked_verify_us`). |
| `directoryWalkMs` | | Git traversal and sorting outside measured hooks. |
| `directoryHooksMs` | `directory/hooks_us` | FastGit work during traversal, including subtree reuse and extra UNTR checks. |
| `directoryEncodeMs` | `directory/encode_us` | Preparing records, including `untrackedEncodeMs` (`directory/untracked_encode_us`). |

`untrackedVerified`, `untrackedEncoded` and `untrackedCopied` correspond to
`directory/untracked_verified`, `directory/untracked_encoded` and
`directory/untracked_copied`. Copied nodes reuse verified records.
`directory/published` reports acceptance.

- In category `dir`, `file-lookups-skipped` counts avoided file lookups
  for directories and `untracked-lookups-reused` children from UNTR.
  `directory/reused_directory_lookups` and `directory/inline_leaves`
  count reused classifications and inline empty-leaf visits.
  `directory/tracked_lookups_reused` (`TrackedLookupsReused`) counts
  second index lookups avoided for regular files on verified ReFS pages.
  It appears once per walk when positive and saves no directory visits.
- `directory/reopen_*` separates root, ordinary walk, uncertain times
  and remaining name checks. `directory/reopen_rules_us` can populate
  FSCache before `directory/reopen_open_us`. `directory/reopen_local`
  counts fresh local enumerations that supplied the cursor during
  that same rule check. They remain part of `directory/listings_rechecked`.
  Git's `read_directory/opendir`
  includes these checks.
- `directory/broad_literal_min` and `directory/broad_glob_min` give a
  lower bound on the union of index ranges used for scheduling. They
  report a strict majority threshold. Actual matches and visited
  directories depend on the subsequent walk. An exact hit may skip it.
- `directory/prefetch_missing_exclude`
  counts uses establishing a missing `.gitignore`. `directory/prefetch_excluded`
  counts predictions omitted when every root was excluded.

## Reading fill times

For a cold or partial fill, `elapsedMs = gitMs + fastGitMs` from ticket
issue to acceptance. The last three rows below sum to `fastGitMs`.
The initial request has its own timer. A rejection can have a split
if the ticket was still valid when publication began.

| Field | Interval |
| --- | --- |
| `gitMs` | Git traversal or preload outside timed FastGit phases. Direct verification can replace traversal and leave zero here. |
| `fastGitClientMs` | In-process verification, extra checks, prefetch, restoration and encoding. Parallel preload times extra checks on the last worker to finish. |
| `fastGitTransferMs` | Remaining time before validation, including transfers, queuing and scheduling. |
| `fastGitPublishMs` | Service validation and update after receiving the result. |

Trace2 reports `tracked/git_us`, `directory/git_us`, `tracked/fastgit_client_us`
and `directory/fastgit_client_us` in microseconds, even for rejected attempts.
The report sums complete splits for successful `timedFills`. `cacheMs`
also includes older rows, slow initial requests and helper fills after
foreground exit. In the offline report, `workerFills` and `slowWorkerFills`
are subsets of `fills` and `slowFills`. `workerFillMs` totals worker fill
times. One helper can publish both kinds of data. `ls-files -mo` can nest
a directory fill inside a tracked fill. These overlapping totals cannot
predict stock Git runtime.

## Log delivery

Git posts a [foreground sample](../PORTABLE.md#log-delivery) through
session-local shared memory or an idle pipe. An unavailable pipe can
leave no row or drop count. The daemon can wait one second
for the log lock. Git waits at most 5 ms when writing a lock diagnostic
before exit. See [retention and rotation](../PORTABLE.md#log-delivery).

`sampleDrops` counts lost or invalid foreground samples. `queueDrops`
includes failed activity writes. Known losses carry forward to a later
successful write. An unavailable channel, abrupt exit or final failed
write may leave no record.

`invalidationEvents`, `rejectedEvents` and `bypassEvents` count rows.
Foreground rebuild samples contribute to `foregroundEvents` separately
from bypasses. `rebuildEvents` counts stages. `eventReasons` groups cache,
monitoring, USN helper and lock events by kind, source and reason.
Cold fills, gaps, invalidations, rejections, bypasses, lock timeouts,
stale lock recovery and rebuild events can appear below 500 ms.
