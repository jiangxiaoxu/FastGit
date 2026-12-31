# Native Git integration

- Change [tracked checks](#tracked-checks),
  [parallel preload](#sharing-work-during-preload) or [index lookups](#index-lookups).
- Change [exact views and UNTR](#directory-views-and-untr),
  [listing loans](#sharing-directory-listings), [prefetch](#planning-prefetch)
  and [watch coverage](#checking-a-page-before-use).
- Check [writer coordination](#index-writers),
  [invalidation](#fsmonitor-and-untr-writeback), [locking](#index-locks-and-queues)
  and [rollback](#protecting-local-changes).

See the [cache protocol](Cache.md#cache-protocol) for ticket lifetimes.
Choose [paired cache cases](Testing.md#choosing-cache-regression-cases)
for reuse changes or [Git's native tests](Testing.md#native-git-tests)
for stash and merge. C paths start at the repository root and C# paths
at [src/FastGit](../src/FastGit).

## Native cache users

### Tracked checks

[fastgit-preload.c](../../../compat/win32/fastgit-preload.c) and
[TrackedCache.cs](../src/FastGit/Index/TrackedCache.cs) share a bitmap by
index position and Git stat settings across `status`, worktree comparisons
in `diff`, `diff-files` and `diff-index`, `ls-files -m`, `ls-files -d` and
eligible `update-index --refresh`. Keep native preload for
`update-index --really-refresh` because the up-to-date set affects `CE_VALID`.

A clean bit requires a regular file, one link, a file ID and a successful
Git stat comparison. Supported Windows versions return all the metadata in
one worktree-relative lookup. Recheck racy timestamps, explicit FSMonitor
notifications and possible 8.3 directory aliases. FSCache requests
`FileIdExtdDirectoryInformation` for file IDs, but listings lack link
counts. Before publishing, verify volume, ID and single link separately
and repeat Git's comparison. Only foreground threads keep the last parent
handle. Git can merge worker caches and use listings locally.

The service clears zero-based offsets 8, 10 and 11 of the tracked key
for the shared stat key and retains the source on each ticket.

| Offset | Meaning |
| --- | --- |
| 0 | Key version 2 |
| 8 | FSCache preload requested for a later directory walk. The actual foreground scan may still use direct lookups. |
| 9 | With `core.ignoreCase=false`, separate exact FSCache names from case-insensitive Win32 lookups. With FSCache but no exact preload, check locally. |
| 10 | Follow-up directory walk (none, normal or all) |
| 11 | Direct Win32 lookup with `core.ignoreCase=true` and FSCache off |

Win32 can open a non-ASCII case variant or short alias absent from Git's
listing. Track these matches in a separate bitmap on demand. The next
FSCache request revokes those positions even outside its pathspec. Never
use them to narrow writer checks.

### Sharing work during preload

After a partial hit, an unscoped parallel foreground preload with FSCache
and no Git FSMonitor can enumerate parents when direct checks would cost
more than twice as much. Cold costs are 8 µs/file versus 128 µs/parent run
with an enumeration floor of 64 ns/physical index entry. Verify the first
candidate per parent and recheck prior bits at risk. Spare workers verify
more until scanning ends. If two comparable enumerations leave over half
unverified, try one direct pass if the estimate differs from the next
queue length by at most 1/16 of that length. Estimates only schedule work.

Whole-tree parallel readers with `core.ignoreCase=true` can exchange
verified matches for up to 33,554,432 physical index entries. Outside
a [rebuild](Cache.md#background-rebuilds) require
FSCache, worktree-relative lookups and at least 16,384 pending checks.
The second direct reader can reverse each worker range. During a rebuild
each reader has its own gate. The trigger scans forward and later direct
readers start at the other end. A later FSCache reader can reverse a
worker range if it has no initial hits or has no directory walk to warm.
With initial hits and a walk, keep Git's forward order. Each parent
still needs a listing. Also keep forward order for any range whose
directory prefixes could collide in FSCache's case-insensitive lookup.

A later FSCache reader joining a rebuild with no initial hits can borrow
matches without collecting IDs for the service or verifying by name.
Release an armed slot with an empty final frame. The trigger and readers
with hits can use spare workers. With a peer, a spare trigger thread can
verify another thread's scanned prefix. A contributing FSCache follower
waits for its own worker to finish scanning and merge the directory cache
before verifying that range in index order. If the follower needs the
directory listings for a later walk, limit its optional name checks
to the first eighth of each range, rounded up to at least one batch.
This keeps fast workers from competing with a long tail of directory
reads. Only a verified prefix can be offered from that range. Each
range has at most one verifier. Stop when the last scanner finishes.

Set `stride` to one eighth of the direct queue or full FSCache index,
rounded up to at least 64 positions.

- **Refresh while joining workers.** Try once per stride, up to eight
  attempts including probes that open no pipe. For FSCache joining without
  hits, first retry after one stride or 4,096 positions, whichever comes
  first. While that FSCache reader's gate is pending, attempts 1, 3 and 5
  may try an idle pipe before progress. Other attempts check `.tracked`
  first. After joining, this reader uses one eighth of remaining work
  (minimum 64), requires new progress and keeps the same attempt cap.
- **Offer stable results to a peer.** Wait a quarter stride (cap 1,024),
  then one stride (cap 131,072). Count only positions workers can no longer
  change, starting from each prior call's return. For spare FSCache work
  defer fewer than `min(256, stride / 4)` matches to the final transfer.
  `fastgit_cache_checkpoint_v1` sends up to 131,072 independent matches per
  `TrackedCheckpoint`. More than eight batches are allowed. Check each for
  changes since ticket issue.
- **Use a fresh bitmap.** A shared counter signals progress.
  `fastgit_cache_refresh_v3` requests `TrackedRefresh` or retries a pending
  `RebuildRead`. Retire the old bitmap on a newer notification or revocation.
  Replace it even with an all-zero reply. Keep the initial snapshot for
  revocations and all buffers until join. Only a current hit can skip an
  eligible check yet to start. Git handles misses.

`cacheBeginMs` includes probes and `cachePublishMs` includes checkpoints.
Both can overlap preload.

### Index lookups

- With at least two nonempty pathspecs using only `literal` magic, eligible
  `diff-files` and `ls-files -v --stage -z` queries search the sorted index for exact
  names and directory ranges. A bitmap preserves order and stages across
  overlaps. Mixed patterns and per-pattern reporting keep Git's matcher.
  `diff-files` builds it before Begin on a bound unchanged full index.
  The direct queue, native preload (even during monitoring gaps or borrowing)
  and `run_diff_files` can share it for the same query, index, entry array
  and count. Each selected name still needs verification. Sparse checkout
  and `--full-diff` keep native matching.
- Index-only `ls-files` can seed a missing watch and return Git's listing.
  The service verifies the requested version before serving. Allow a busy
  service 50 ms to connect and another 50 ms for send and reply. Startup and
  replacement have separate timeouts. Git can finish without a reply.
- For one nonempty path without wildcards, `check-ignore` searches Git's
  expanded index by binary search for ancestors, same-name stages and the
  first entry under the directory prefix. Git's `ce_path_match` decides
  which candidates match. Indexed ancestors, sparse indexes, empty paths,
  wildcards and multiple items keep the full checks. Each `--stdin` path
  retains its own submodule diagnostics. No service request is needed.
- For selected `rev-parse`, `cat-file` and `show` calls with one `:<path>`
  or `:<stage>:<path>`, `object-name.c` can ask an existing service for
  mode and object ID. Git handles misses and diagnostics. Batch and range
  expressions retain Git's index snapshot.

### Directory views and UNTR

[`dir.c`](../../../dir.c) and [fastgit-dir.c](../../../compat/win32/fastgit-dir.c)
store Git's sorted untracked and ignored names, nested repository decisions
and directory checks for `status` and `ls-files`. Key by flags, prefix,
ordered parsed pathspec and exclude inputs. Reread global rules and `-X`
files each invocation. `Monitoring/IgnoreInputs.cs` tracks identity, change
time and original byte digest for traversed `.gitignore` files.

- Validate format and recheck nested repositories. Whole-tree and scoped
  normal/all walks can reuse unaffected subtrees with identical spelling
  and prior traversal evidence, even for empty results. Scoped walks allow
  plain, literal and glob patterns with `top`, `icase` or `exclude`. Only
  without `icase` and `exclude` may a clean common prefix skip a whole walk
  after unrelated changes.
- Whole-tree and scoped `status --ignored=matching` restore both arrays.
  Revisit ignored directories that an index change could expose. Require
  an ordinary descendant or explicit walk record elsewhere. When a recursive
  return value determines directory folding, traverse natively and never
  record that portion as empty.
- With active UNTR, only `status` holding the optional lock with Git's write
  policy enabled can consume forced-update changes. Fill a new root even
  on a hit. Unscoped read-only status can send a second 32-byte key to
  borrow a clean writable view without a publication ticket. For `-uall`
  expand folders collapsed by normal mode.
- Compare path-bound UNTR node digests in depth-first order. On a displaced
  child match shifted nodes by full digest via a lookup table. Recheck
  uncertain times and unverified children. A root-only walk can copy child
  digests only if all recursive children were reused in order without rule
  or monitor invalidation. Always recompute the root.
- Even in bypass mode use the iterator's selected UNTR child. Physical
  listings still find or create children. With an expanded index and name
  hash, only collecting killed paths needs a file lookup for a directory.
  Finish eligible empty leaves in the parent loop. Reuse classification
  only for a physical entry just identified as a tracked directory. A
  recursion instruction alone is insufficient. Preserve spelling, time,
  rule and observation checks and record the visit for writeback.

### Handing off a rebuild walk

Unscoped `status` showing untracked and omitting ignored files can request
a walk after tracked rebuild. With FSCache, threaded preload and no Git
FSMonitor, the helper can use `preload-index.c`. After full or partial
FSCache preload, append its 16-byte ticket to the directory keys.
`Preloads.cs` keeps up to 128 handoffs for three minutes from issue.
Require one use by the issuing process after successful publication in
the same index generation. Revoke on worktree, rule or stat-setting
changes, unavailable index or monitoring reset.

Skip the helper walk without a directory ticket. With a handoff use its
own FSCache and valid UNTR nodes, checking local case settings before
reusing leaves. For native preload check UNTR against parent listings,
reopen the root and uncertain directories. Foreground fallback does
these checks in its walk and skips stale FSMonitor data.

On ReFS an automatic rebuild with this handoff can retain complete preload
listings for cold unscoped read-only `status -uall`. Require at least 512
native UNTR leaf hits covering over half the visits and at least 512 preload
pages exceeding twice the walk's page count. Replace only the optional page
stream, preserving the exact result. Allow 128 bytes/index entry within
64 MiB framed and 256 MiB expanded. Never synthesize pages from UNTR.

### Sharing directory listings

Broad walks request listings with the directory key's high bit. Prefer
exact views and compatible clean alternates. A listing-only reply misses
the exact walk. The `Listings` flag reuses subtree counters for available
pages and opens served (see [diagnostics](Diagnostics.md#inspect-directory-queries)).

- A `RAW1` publication carries exact record and raw payload lengths.
  A single stream can use the separate dirty field. With multiple streams
  the middle header word gives the length of invalidations following
  each stream (16 MiB total limit). Start each with a full directory path,
  then prefix-compress paths to complete arrays of names and types.
  Pages convey neither stat data nor UNTR validity.
- `DirectoryCache.cs` combines same-ticket batches into one stream sharing
  change history. Evict batches individually, return whole streams only.
  Limits are 512 batches, 64 MiB encoded listings and 256 MiB expanded
  page keys and descriptors.
- For read-only rebuild walks without UNTR, arm watches before `RebuildRead`
  for `Listings`. The service can lend pages and issue a listings ticket.
  `fastgit_listing_checkpoint_v1` sends up to 4 MiB per batch of complete
  directories independently prefetched after issue. Exclude borrowed pages
  and prior FSCache results. `Repository.Listings.cs` drains the watch before
  checking changes since issue. Dropping directory data revokes even tickets
  that outlive the helper. These tickets cannot read or publish exact views,
  establish clean files or authorize writes.

### Planning prefetch

With FSCache and index preload enabled, predict directories from the sorted
index for full `status` needing a walk (including an empty UNTR root after
a locked mode switch), broad scoped reads and `ls-files` listings. Matching
globs can qualify even with no files selected by preload. Disable speculation
for a common directory prefix or narrow pattern list. Apply Git's early
pruning to each constrained prediction. Cap full status, ReFS and rebuild bypasses at
four workers, other walks at 16 subject to CPU and candidate count.

- A cold, unscoped read-only `status -uall` on ReFS with a directory
  ticket and no returned pages can request two workers at 384 predictions.
  At that point the second batch of 256 is half full. Keep the normal
  512 minimum for retries, UNTR parent batches, fallback walks and other
  queries. The volume budget still determines the grant.
- Rebuild globs and listings can prefetch without a ticket. Unscoped
  read-only normal/all status can too during rebuild or unavailable views
  if neither UNTR nor native preload warmed the walk. Keep pages local
  without a separate listings ticket.
- On NTFS cold read-only `status -uall` can prefetch intermediate directories
  after root stat and ignore checks. Require expanded index, no FSMonitor,
  pathspec, preload, exact or shared listing reply. Predict from valid
  non-root UNTR groups with at least two children, all leaves. Require
  no local rules or untracked names in the group and verify a clean
  indexed descendant under each of the first two children.
  At 512 predictions request four monitored FSCache workers within
  the shared volume budget. Git handles empty leaves and later rule pruning.
  Time preparation separately even when scheduled after root checks.
- For a root walk without UNTR, `status -uall` and `status --ignored=matching`
  can estimate the combined scope of up to 64 pathspec items, including
  on writable queries. Require at least 1,000 index entries. Binary-search
  the expanded index for literal top-level names followed by a slash,
  or the fixed bytes before the first wildcard. Ignore ranges whose
  fixed prefix already contains a slash. Count nested or duplicate ranges
  once. If their union covers more than half the index, check the exact
  spelling of contributing literal roots on disk before scheduling reads.
  An item with no fixed prefix already passes every early pruning check.
  Case-insensitive or exclusion patterns keep the previous broad-query
  rule. Git still decides which paths match. A writable fallback can
  prefetch locally but cannot publish without a ticket.
- For plain `ls-files` without pathspec, skip a pass if command-line excludes
  cover every predicted root within 64 groups and 8,192 group-pattern pairs.
  With pathspec retain adaptive sampling. Measure initial and retry passes
  separately after at least 512 attempts and 1 ms. A stable consumption
  below 125 pages per thousand attempts can reduce ordinary `ls-files` only
  with full exclusion coverage in the same budget. Otherwise keep the plan.
  Arm watches first, then sample one quarter (minimum 512), rotating the
  offset within consecutive intervals. Git reads the rest on demand.
- Exclude verified listings from the first pass. If they expire during it,
  retry once with fresh watches for at least 512 affected predictions.
  Later invalidations fall back to ordinary reads.

### Overlapping directory reads with traversal

On ReFS, a single pass with at least 8,192 predicted directories per
granted worker can hand off names before all workers finish. Keep partial
listing hits, retries, sampled plans, sparse indexes, UNTR and the
ordinary stat cache on the synchronous path. Keep the same worker
grant and memory budget. Distribute adjacent blocks of 4,096 predictions
among the workers.

Each worker publishes a completed prefix of a fixed array. Only the
coordinator updates the foreground map. For a listings ticket, it first
offers a checkpoint, then checks the same prefix against the watches.
Consider starting the walk once half the predictions have produced
pages, rounded down. Require at least half the initial pages to pass
acceptance and contain entries. With mostly empty pages, Git can catch
up with the workers and enumerate the same directories again. Finish
synchronously if either threshold is missed.
During traversal, check for newly completed pages every 64 opens without
waiting. Recheck coverage at use and let Git open missing or expired pages.
Join all workers before releasing the paths, watches and ticket. Preserve
any pool whose earlier pages were accepted, even if the entire tail expired.

### Checking a page before use

Git retains traversal, ignore evaluation, UNTR construction and ordering.
Skip predictions for parents of tracked `.gitignore` files. Speculative
pages must fit one buffer, be complete and exact and contain no `.gitignore`.
Shared pages omit stat data, `.`, `..`, repository metadata and local
ignore files. Only ordinary local prefetch on confirmed NTFS can supply
stat data while the whole-tree watch stays quiet.
After `opendir`, recheck the watch to prove an ignore file
absent. Preserve conversion and length errors and the index check for
`skip-worktree` rules.

1. **Plan coverage.** [fscache.c](../../../compat/win32/fscache.c) first
   arms a recursive watch over the entire worktree. Without it, decline
   reuse. Before the first speculative read or `RAW1` Begin, plan
   up to 255 scopes per watch, largest first, to depth four. Require 64
   predictions per branch and 1,024 to consider children (2 and 32 samples
   for `RAW1`, sampling every 32nd index entry). For these scopes add a
   nonrecursive root watch, then recursive watches on top-level branches.
   Up to 16 branches can also use 512 KiB `ReadDirectoryChangesW` streams
   for finer detail. Deeper handles can block NTFS ancestor renames.
   On setup failure keep the nearest protected prefix.
2. **Validate each loan.** Match the longest protected prefix exactly.
   Reject dirty ancestors and descendants. A complete slash-terminated
   prefix proved disjoint can share only that dirty-path check with subsequent
   pages under the entire byte prefix. Recheck if it shrinks or the suffix
   contains non-ASCII. Validate format, watch and loan separately per page.
3. **Drain changes.** Once the whole-tree watch fires, check the root
   and branch watches. Root replacement invalidates all branches. For a
   changed branch, drain its stream before accepting or lending a child
   page and revoke overlapping prefixes in both directions including
   case variants. Guard ambiguous NTFS short
   names more broadly. Overflow, incomplete rename or lost detail invalidates
   the branch. Require continuous branch and root coverage.
4. **Filter ReFS groups.** For complete streams sort changed relative paths,
   dropping covered descendants. Only independent pages disjoint in both
   directions qualify. Recheck each loan including missing-ignore probes.
   Rules, repository metadata, ambiguous ordering, conversion failures or
   exhausted detail budgets invalidate the group. Never infer stat validity.

On ReFS [an open file can lose its name](validation/2026-12-24.md#refs-持有读句柄时删除未跟踪文件)
before **either** watch fires. Unless
NTFS is confirmed, check speculative and `RAW1` pages against the reader's
expanded index. Each file must exactly match a stage-zero regular file
that `treat_path` skips even if absent. Keep speculative metadata out of
the stat cache. On verified ReFS pages with the same index and initialized
name hash, reuse this match for `DT_REG` only in the current read-only
stream. Exclude root, UNTR and reopened directories. Drop the shortcut
before descent and preserve directory visits and stat checks.

Confirmed ReFS can lend a page with **one** subdirectory. Require
`core.protectNTFS`, a valid path, no case-insensitive index conflict
and an exact slash-delimited prefix to a stage-zero regular file.
Confirm a physical directory on the worktree
volume with `GetFileInformationByName` and recheck watches. Missing-ignore
probes need index and watch evidence without another child lookup. For
multiple subdirectories or insufficient evidence read the directory again.

During a cold, unscoped `status -uall` walk with UNTR, the check for
`.gitignore` can perform that read. When ReFS rejects a shared page before
the watch or child probe, pass the exact, complete directory just enumerated
by FSCache to the same Git walk. Require a valid reopened node, no local
rule and no Git FSMonitor reuse or gap. Keep Git's index check for the
missing rule and its normal UNTR reconciliation. A warm or speculative
listing, failed read, changed rule or later failed child probe still needs
the ordinary fallback. This local cursor never seeds a shared page.
Trace2 counts these reads in `directory/listings_rechecked` and reports
the subset serving both operations as `directory/reopen_local`.

## Index writers

Git alone locks and writes the index, including optional status refreshes.
A worktree diff with `diff.autoRefreshIndex` can refresh even with
`--no-optional-locks`. Prefetch reads the actual index.

### Coordinating after parsing

`fastgit_before_write_v1` checks the worktree and default index after setup.
For `add`, `stage`, `rm`, `mv`, `commit`, `checkout` and `restore`, pass the command
and global options to the client. Git parses remaining arguments before
coordination. Per-command settings such as SourceGit's `credential.helper`,
editor, comment marker and todo abbreviations stay on Git's command line
and permit normal writer checks.

- A pathspec file named `-h` or commit message `--dry-run` cannot disable
  coordination. Explicit `commit --dry-run` keeps Git's lock behavior.
  Implicit previews such as `commit --porcelain` still get hints. After a
  prior writer finishes, read branch, operation state and HEAD before
  validating options such as `--amend`.
- `checkout-index`, `am` and `rebase` also resolve options first. `apply` waits
  only for a parsed patch requiring the default index lock. `sequencer.c`
  rechecks after external commands or a todo editor. `fastgit_published_v1`
  may wake the service on exit even after conflicts.

### Writer hints

[`WriterHints.cs`](../src/FastGit/WriterHints.cs) supplies extra invalidations
to `fsmonitor.c`. Explicit FSMonitor flag edits bypass hints. Probe only an
existing service using the absolute UTF-8 index path resolved before waiting
for a lock or reading stdin. Recheck the worktree if the watched index differs.

Fit the NUL-delimited UTF-8 reply in 4 MiB. Try exact paths, then parents,
then top-level directories. Keep root filenames and mark entire subtrees
with a trailing slash. If coverage still cannot fit, request a full recheck.
Even empty tracked hints require directory timestamp checks before UNTR reuse.

Scoped `add` limits extra directory checks to its pathspec. Without FSCache,
eligible calls can skip a second preload of the same pathspec. Keep both
passes for attribute diagnostics. Only metadata reads may run in parallel,
with the main thread applying results.

### FSMonitor and UNTR writeback

- Mark [lost FSMonitor history](validation/2026-12-24.md#监控位置和未跟踪目录必须匹配)
  on UNTR itself, including a cache inherited
  at a different monitor position during index expansion. A complete delta
  plus requested timestamp checks is distinct. Never pair a new token with
  unchecked nodes. When writing both extensions after a gap, emit an empty
  tree if the root was never visited. Otherwise prune unchecked descendants
  and invalidate dependent collapsed ancestors in memory under the lock.
- Reclassify untracked children whose nested repository state could change.
  Windows writers can restore `LastWriteTime`. Require matching directory
  times from the same exact parent entry or reread the directory.
- Separate monitor paths from known index paths. Directory events cover
  descendants even without a trailing slash. A directory without an exact
  index cone can replace a tracked file. Try directory and sparse lookups
  before stripping the slash. Nested `.git` events invalidate only the
  validated worktree parent.
- Prefer exact UNTR components. Under `core.ignoreCase` compare the whole
  component on a miss even without tracked spelling. Above 16 siblings build
  a case-insensitive table lazily after sorted child pointers. Discard on
  insertion, iterate and write only the sorted range. Never create a node
  from unresolved spelling.
- A changed per-directory ignore file detaches children until reevaluation.
  Size and times can survive an edit. Derive the rule ID from bytes already
  read, preserving the distinction between unconverted index blobs and
  normal file buffers without reopening.

### Index locks and queues

1. **Queue before acquisition.** [IndexQueue.cs](../src/FastGit/Index/IndexQueue.cs)
   orders ordinary `add`, `stage`, `rm`, `mv` and index-updating `checkout-index`
   even on cold worktrees. The index directory volume and file ID key a
   session-local queue. A short mutex protects two counters. Each ticket
   holds an event. Recheck the head after signals or timeouts to skip exited
   clients. Interactive add gets preflight only.
2. **Acquire once.** `fastgit_lock_index_v1` invokes Git's exclusive create
   synchronously. Among queued writers only the head waits for the lock
   or retries early `EEXIST`. If the queue is unavailable, retain the
   timeout and Git's exclusive create. Release the ticket on acquisition.
   `add` reads pathspec input under lock. `rm` binds the index before input and queues
   after consuming it. Call `fastgit_recheck()` (DLL `fastgit_recheck_v1`)
   just before the index read, after pathspec input. **Never retry a write
   after Git reads the index.**
3. **Track ownership through publication.** `tempfile.c` registers a new
   `index.lock` with [fastgit.c](../../../compat/win32/fastgit.c). Two
   non-inherited Windows events identify participating processes and active
   index directories by volume and file ID. Bypassed Git advertises ownership
   without loading the client. The directory marker survives descriptor
   close or lock replacement by hooks until publication, rollback or exit.
   A hook editing the lock marks `index.lock.lock` independently. This needs
   no worktree files or persistent directory handles.
4. **Recover only a verified candidate.** [IndexLock.cs](../src/FastGit/Index/IndexLock.cs)
   records possible owners at first stable observation. CIM queries filter
   on command lines without returning them. Distinguish participants and
   launchers from older Git. Direct `cat-file --batch` readers are harmless.
   Existing unclassified processes can block recovery. Recheck the exact
   candidate through an exclusive handle before renaming to backup. A
   nonrecursive index directory watch wakes waiters. Keep timer checks
   even if the watch is lost.

### Protecting local changes

- `builtin/stash.c` can preload `stash create` in parallel after a clean
  staged check with FSMonitor off, including two-parent merge rollback.
  With FSMonitor on, autostash checks disk before hard reset. Merge requests
  this rollback check after parent invalidations because the child cannot
  see in-memory flags. Without hints, `stash push` invalidates the monitor
  bitmap before collecting changes unless `--patch` or `--staged` is set.
- Recheck partially staged paths in the temporary index. A file/directory
  replacement can need a third parent even without `-u`. Protected reset
  in `reset.c` verifies saved contents before treating them as tracked in
  memory. `stash apply --index` computes staged results on a private copy.
  Temporary indexes must leave the repository's split index base unchanged.
- Before aggressive three-way updates hand directory replacement to
  `git-merge-one-file`, `unpack-trees.c` checks for leftovers. The helper
  protects incoming paths appearing mid-merge. Ship the generated helper
  from the same checkout as the built Git.
- On `merge --abort`, `builtin/reset.c` checks incoming-only conflicts before
  discarding stages. `builtin/merge.c` keeps the autostash ref until reset
  succeeds. Ordinary reset retains its own cleanup.
