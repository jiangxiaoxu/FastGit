# FastGit for Windows

This independent Windows x64 build by jiangxiaoxu includes Git for
Windows, the FastGit accelerator and Git LFS.
It needs neither a separate Git installation nor a .NET runtime.

## Install FastGit

The [GitHub release](https://github.com/jiangxiaoxu/FastGit/releases/latest)
provides one installer for both new installations and hot updates.
Run `FastGit-<version>-Git-2.56.1.2-64-bit.exe`.

- **[Full setup](#full-setup)**. Use this for a new installation or a
  change of Git for Windows base.
  The FastGit wizard keeps Git's upgrade identity, Git Bash and Git CMD.
  With a previous installation, **Only show new options** starts checked.
  Clear it to review all settings. On a first install the wizard shows
  the full set of choices. Opening release notes at the end is opt-in.
  Setup adds only `cmd` to PATH by default. Choose Git Bash only to
  skip this step. Old `CmdTools` settings map to `Cmd` on upgrade or
  unattended installation. Setup can upgrade a registered Git
  installation. It omits Explorer context menu commands and does not
  schedule the upstream updater.
- **[Hot update](#hot-update)**. Choose this when offered to upgrade a
  registered FastGit installation on the same Git for Windows base.

In PowerShell, from the installation directory, check the version
and run a read-only query in a local working tree. Skip `lfs version` if
you deselected Git LFS during setup.

```powershell
.\cmd\git.exe --version
.\cmd\git.exe lfs version
.\cmd\git.exe -C D:\Repos\Example --no-optional-locks status -sb
.\cmd\git.exe -C D:\Repos\Example fastgit stats
```

The first command reports `git version 2.56.1.windows.2 (FastGit <version>)`.
Use `git version --build-options` for build details.

The worktree cache uses your existing permissions by default. An
administrator can install an [optional ReFS USN helper](#optional-refs-usn-helper)
for all users. Each user chooses whether to allow requests for elevation.

## Ordinary file copies on ReFS

When Git needs a separate file, FastGit can share data blocks between
the source and a newly created copy on the same ReFS volume. This is
enabled by default for ordinary files of at least 64 KiB. Each copy
has its own file ID. Subsequent edits affect only the edited file.
Both copies still depend on the same storage device.

Local clones keep Git's usual preference for hard links. To request
independent files in the object database, use a local path and
`--no-hardlinks`. For example, if `D:` is a ReFS volume, run
`git clone --no-hardlinks D:\Repos\Source D:\Repos\Copy`.
The file copy step can also benefit local bundle imports, directory
comparisons that copy files, and the private index used when
`git stash apply --index` or `git stash pop --index` replays staged changes.
Git still handles checkout conversions, pack processing and index writes.

If Git cannot exclude concurrent writes to the source, or the files
are on different volumes, it uses the standard copy loop. A partial
block clone can complete by copying the remaining bytes. Set
`FASTGIT_COW=0` to disable ordinary file cloning for a comparison.
The separate `FASTGIT_LFS_COW` setting continues to control Git LFS.

## Git LFS on ReFS

The included Git LFS 3.8.1 identifies this build as `FastGit/<version>`.
Use the standard `git-lfs filter-process` configuration. `git add`,
working-tree diff previews and ordinary checkouts can share data
blocks with the local LFS object on the same ReFS volume. Nonempty
files of any size qualify, though small files may have no blocks to
share. Each file has its own identity. Editing the worktree does not
change the stored bytes.

Git LFS computes the SHA-256 of new content. A diff preview can reuse
the resulting pointer in the same command. For ReFS files of at least
1 MiB, a subsequent `git add` can reuse the digest for up to three
minutes if FastGit can verify that both the worktree file and the
local object on the same volume stayed unchanged. Otherwise Git LFS
hashes the file again. If an existing object fails verification,
`git add` reports the error and leaves that object in place.

In a GUI such as SourceGit, select this distribution's `git.exe`.
The normal Git commands can then use the worktree cache and block
cloning without a project hook. Git can also clone files it creates
when applying patches and preparing inputs for diff and merge tools.
Temporary inputs must be on the same ReFS volume as the LFS object.
An editor controls how it saves a merge result. A client that writes
its own file from the output of `git lfs smudge` controls that copy.
Adding the same content under a second name can reuse an existing
LFS object without making the second file share its blocks.

Local remotes and reference stores can also use block cloning.
Existing objects and worktrees are not rewritten on upgrade.

### Checking out LFS files

With block cloning enabled and the worktree and LFS store on the same
fixed ReFS volume, ordinary Git checkouts, including `git worktree add`,
**ignore `GIT_LFS_SKIP_SMUDGE=1`**. Git LFS downloads missing objects
as usual. Sparse checkout, `lfs.fetchinclude`, `lfs.fetchexclude` and
an explicit `--skip` on the filter still apply.

To keep pointers, set `FASTGIT_LFS_COW=0` along with
`GIT_LFS_SKIP_SMUDGE=1`. This disables FastGit block cloning.
The usual skip behavior also applies across volumes, on other file
systems, with custom filters or LFS extensions, and for temporary diff
and merge inputs.

`git lfs checkout` skips objects missing from the local store.
`git lfs pull` can download them. Both commands leave edited files
and unresolved conflicts alone. To export the other side of a conflict,
use `git lfs checkout --to <output> --theirs <path>`.

On any file system, both LFS commands skip paths that Git marks
`skip-worktree` (`S` in `git ls-files -t`), even with
`FASTGIT_LFS_COW=0`. An explicit checkout path or `git lfs pull --include`
cannot override that flag. A selected path can still require the same
object. Use `git lfs fetch` to download objects without checking them out.

Before expanding a pointer, `git lfs checkout` and `git lfs pull`
verify the object's size and SHA-256. If verification fails, the
pointer stays intact. If you stage a different blob or mode during
a transfer, the index update stops and preserves your staged change.
The bundled Git also checks the selected paths and the identity of
the index's parent directory. Redirecting `.git` to another index or
replacing that directory stops the refresh even when both indexes
contain the same pointer. You can still stage unrelated files.
Scan, write and index errors return a nonzero exit status. Files
already expanded can remain in the worktree.

Ordinary Git checkout can use a local object of the expected size
without hashing it. Use `git lfs fsck` to check for corruption.
If a pointer gives the wrong size for a valid local object, Git LFS
reports the error and keeps the object.

### Batch writes and volume flushes

With local LFS objects on the same ReFS volume, `git checkout`,
`git switch`, `git restore`, `git reset --hard`, `git worktree add` and
the checkout step of `git clone` can write up to eight files at once
with up to six concurrent block clones. Files selected by LFS include
and exclude rules can also use the queue. `git lfs checkout` and
`git lfs pull` use the same limits.

By default, FastGit uses block cloning without flushing the volume
or requesting elevation. Set `FASTGIT_LFS_FLUSH=1` in the environment
to enable synchronous volume flushes for Git and Git LFS. Unset the
variable or set it to `0` to disable them.

With flushing enabled, FastGit waits for a flush after every 4,800
successful batch writes in one checkout. Once the first full batch
completes, it also flushes after a final partial batch. Each flush
affects the **entire volume** and can delay other applications' I/O.

FastGit first tries to flush the fixed local ReFS volume with the
caller's permissions. If access is denied, an interactive session can
show one UAC prompt for a separate `fastgit-daemon.exe` flush helper.
Git and Git LFS keep their original permissions. There is no prompt with
`GIT_TERMINAL_PROMPT=0`, with `CI` or `SSH_CONNECTION` set, or without
a visible desktop. If you decline, the helper is unavailable or a flush
fails, checkout continues without further flushes.

## CPU scheduling

By default FastGit leaves process priority to Windows. This usually
means `Normal`. A caller running at `BelowNormal` or `Idle` can pass that
class to its children. Set `FASTGIT_PRIORITY` to `normal`, `above-normal`
or `high` to request a specific priority for Git and new daemons.
Empty and unknown values leave priority unchanged. The setting also
applies to native Git in bypass mode. The launcher, hooks and unrelated
applications keep their own priorities.

To leave performance cores available for other work, set
`FASTGIT_AFFINITY=efficiency`. Git and new daemons use only CPUs in
the system's lowest Windows `EfficiencyClass` that are also in the
inherited process mask. Children, including filters and hooks, can
inherit that restriction. A single class, multiple processor groups,
an empty intersection or an unsuccessful Windows call leaves the mask
unchanged. The default and unknown values keep the inherited mask.

For example, to use high priority on efficiency cores, restart the
current worktree's daemon from the configured shell. Check the actual
Windows priority and hexadecimal affinity mask in `priorityClass` and
`processorAffinity`. The latter is null if there is no single mask.
`efficiencyCoresOnly` is true if the mask contains only efficiency
cores, false if it includes faster cores and null if Windows does not
provide a usable distinction.

```powershell
$env:FASTGIT_PRIORITY = 'high'
$env:FASTGIT_AFFINITY = 'efficiency'
git fastgit restart
git fastgit stats --json
```

For efficiency cores alone, leave `FASTGIT_PRIORITY` unset. To restore
Windows defaults, clear both settings in the same shell and restart
each worktree's running daemon.

```powershell
$env:FASTGIT_PRIORITY = $null
$env:FASTGIT_AFFINITY = $null
git fastgit restart
```

## Worktree cache

Use Git as usual. The Git process you start reads your options and
configuration, runs filters, compares files and formats the output.
It can ask `fastgit-daemon.exe` for verified data while it works.
If data is missing or cannot be verified, Git does the work in the
same invocation. The daemon never replays your command, caches its
output or writes the index.

On a cold request for tracked files, Git checks the worktree while
the daemon starts. A monitoring gap can also trigger a rebuild.
Only one rebuild can run per worktree. After the triggering command
exits, a low-priority helper from the same installation reads the live
index and checks the remaining files. If no checks could be shared,
this can still cost a full scan.

Concurrent whole-tree queries can join a rebuild before the first
verified file is available. The daemon tracks changes since observation
began for each reader. It rechecks the worktree root, journal, index
and stat settings before lending matches. This requires the same index
on the worktree volume.

Readers checking files by name can share batches of independently
verified single-link files. The first reader scans forward. Later
readers can start from the other end of each range. With FSCache, a
later reader with no initial hits can also reverse ranges where the
directory spellings cannot conflict. It keeps Git's worker count and
borrows matches only for checks it has yet to start. The first reader
and those with initial hits can use spare threads to verify file IDs,
link counts and metadata.

A busy pipe makes Git skip the current probe and continue checking files.
Writers receive no cache hints during a rebuild and Git LFS skips
cached clean results.

If the helper fails, the daemon retires that rebuild's outstanding
file checks. It can retain [verified results](#follow-a-rebuild) after
rechecking monitoring, the root and the index. To carry a tracked
entry over to a replacement index, its stored fields must still match.
With continuous monitoring on the same volume, a background scan can
finish checking unchanged entries if all paths kept their positions.
Git rechecks the changed entries.
A change of root or a gap in monitoring discards the observation.

- **Tracked files.** `status`, worktree comparisons in `diff`,
  `diff-files` and `diff-index`, and `ls-files -m` or `-d` can skip
  repeated metadata checks for ordinary files that still match the
  index. On supported Windows versions, Git can check a file's
  metadata and ID in one lookup relative to the worktree root.
  Git handles uncertain timestamps, conflicts and submodules itself.
  On a partial hit with many unchecked entries under a few parents,
  Git can use FSCache to list those directories during parallel preload.
  This choice uses recent timings and the distribution of missing
  entries. A directory listing alone cannot establish a clean match for
  another command. When repeated listings leave most entries unverified,
  a later query can check the remaining files by name.
  Outside a rebuild, a whole-tree preload with FSCache,
  `core.ignoreCase=true` and at least 16,384 outstanding checks
  can also exchange verified batches. Each update replaces the
  previous one. Git performs any remaining checks itself.
  For `git --literal-pathspecs diff-files -- Source/a.txt Source/b.txt`,
  Git can select the matching index entries once for both preload and
  comparison. All paths must be literal and the full index must remain
  unchanged. This also works when the service supplies no file checks.
  The selection only tells Git which paths to check.
- **Directories.** Git can reuse records from its own directory walks
  for `status` and `ls-files --others --exclude-standard`. Changes to
  ignore rules, pathspecs or traversal options can require a new walk.
  After an edit, Git can reuse unaffected subtrees in a full walk
  or in repeated queries such as `git status -- Source Plugins`.
  Normal and all-file walks can also reuse subtrees with the same
  case-insensitive or exclusion patterns, for example
  `git ls-files --others --exclude-standard -- Source ':(exclude)Source/tmp'`.
  With `status --ignored=matching`, Git can reuse unaffected untracked
  and ignored entries separately across whole-tree queries or repeated
  queries with the same supported pathspec. It still
  decides when to collapse a directory or reopen a previously ignored
  one. Porcelain output, NUL separators and `--no-renames` leave both
  tracked and directory reuse available.
  A whole-worktree `status` that shows untracked files and omits
  ignored files can ask the helper to prepare directory records too.
  With `core.fscache=true`, `core.fsmonitor=false` and parallel index
  preload enabled, the helper can reuse its own FSCache for this walk.
  It can also reuse valid nodes in Git's untracked cache (UNTR) when
  `core.untrackedCache` is enabled. The helper checks its own ignore
  rules and traversal options. Different settings may need a new walk.
  On ReFS, when an automatic `status -uall` rebuild reuses most of
  the eligible UNTR leaves, the helper can share complete listings
  that FSCache actually read during preload. A different query can
  borrow them after rechecking the watch and the index. UNTR alone
  cannot supply the missing names.
  A read-only `git --no-optional-locks status` can also borrow a complete,
  up-to-date view from a writable `status`. Asking for `-uall` can still
  require opening directories that the default view collapsed.
  With FSCache and index preload enabled, a cold `status` or
  `ls-files` listing can prefetch directory entries in parallel.
  With `git --no-optional-locks status --ignored=matching -- Content`,
  a top-level directory can qualify if its name matches exactly on disk
  and it covers more than half of a large index.
  During a rebuild, a broad matching glob or an `ls-files` listing
  can also prefetch. A read-only walk without UNTR can share complete
  listings from this prefetch in batches. A later walk can borrow them
  even if its pathspec or display mode differs. Git can recheck the
  watch and use a complete listing to confirm that `.gitignore` is
  missing on disk. It still checks the index for a rule marked
  `skip-worktree`.
  Narrow queries can skip prefetch. After a change, only independently
  watched, unchanged branches can still supply directory listings.
  Git reads any other directories itself.
  Separate queries on the same worktree can also reuse complete
  listings of names and types from an earlier verified walk. A cold
  `status -uno` can contribute listings from its parallel FSCache
  after monitoring starts. For both prefetch and shared listings,
  FastGit can divide a large branch into smaller watched subtrees
  based on how many directories it expects to read. A write in one
  subtree can leave listings usable in a sibling under the same
  top-level directory. If monitoring cannot distinguish them, Git
  rechecks the wider area. If many shared listings expire during
  prefetch, Git can prefetch those directories once more under a
  fresh watch.
  On ReFS, a deleted name can disappear while another process
  still holds the file open, before the directory watch reports it.
  FastGit can lend a listing of regular files whose names match the
  current index exactly. On a confirmed ReFS volume, Git can skip
  a second index lookup for these files while walking that directory.
  The listing may also have one subdirectory with a tracked file below
  it. FastGit checks that it still exists on the same volume, then
  checks the watch again. If it cannot confirm the volume type, only
  the regular files qualify. Wide or mixed directories may require a
  second enumeration.
  If comparable queries repeatedly use very few prefetched directories
  and the current command still excludes the predicted top-level
  directories, Git can prefetch a rotating subset. It watches the full set of
  candidates and reads omitted directories as needed. The initial pass
  and the retry use separate estimates.
  A new query still evaluates its own ignore
  rules, pathspecs and directory folding decisions. Two first readers
  that see no published listings can both fetch the same directory.
- **Index entries.** An index listing such as `ls-files --stage` can
  load the index into the service. A later `git show :README.md`,
  `git cat-file -s :README.md` or `git rev-parse :README.md` can look up
  the entry in that index. A single `:stage:path` works too. These
  lookups only consult a running daemon. Git reads any objects it needs.

The first eligible request starts the service on demand. Processes
using the same Windows account, installation and worktree share it.
Linked worktrees have independent daemons. A linked worktree can reuse
tracked file checks even when its index is on another volume. FastGit
watches the index directory separately and checks the index before
reusing data. Explicit `GIT_DIR`, `GIT_WORK_TREE`, `GIT_COMMON_DIR`
or `GIT_INDEX_FILE` settings disable these read requests. Split and
sparse indexes can also limit reuse.

Concurrent readers on the same volume share a soft worker budget.
When two other foreground scans overlap, a reader joining a rebuild
with direct file checks or running a reduced speculative prefetch can
use fewer threads. Other foreground file checks and full directory
passes keep their usual parallelism. No reader waits for another
command to finish.
Background workers have a separate budget and still yield to foreground
reads. Timing hints expire after five minutes and confer no permission
to reuse data.

The daemon collects Windows directory notifications and checks the
volume's USN change journal where available. Reusing tracked file
metadata requires journal coverage and file IDs. Without the journal,
FastGit also skips directory reuse on ReFS. A monitoring gap discards
the cache. Git may need to scan again on the next request.

FastGit only reuses a tracked file's clean status across commands after
confirming it has a single link. After a write through another hard link,
Git's FSCache can see stale directory metadata even after the writer
closes. If a tracked request discovers a monitoring gap and the same
journal read withdraws verified file IDs, the daemon can ask that Git
process to recheck the corresponding files by name. This requires the
same index on the worktree volume. A cold start or a reader skipping
the daemon has no such information. To check a suspected discrepancy
without either cache, use
`git -c core.fscache=false -c core.untrackedCache=false -c core.fsmonitor=false --no-optional-locks status`
with `FASTGIT_BYPASS=1` set for that command.

On ReFS a group of directory moves, replacements and deletions can
span several subtrees. The daemon checks notifications against the
journal by file ID, including both ends of each move and intermediate
parents. If the parent at either end is new, the daemon checks its
creation and close before first use, all uses and any later deletion.
When the changes can be traced to stable enclosing directories, it
invalidates those subtrees for cached results and pending transfers.
For a top-level rename it also checks both notifications in order,
confirms the old name is gone and reopens the destination.
An independent hard link change in a stable directory can share a
batch with a deletion. The daemon checks the file's history and
remaining names and invalidates the affected parent directories.
A move out and back by an ancestor, an unexplained hard link or
incomplete records can require a full scan.

The same checks cover a file moved through a temporary directory
that disappears with its contents. The daemon verifies the file
and directory histories and any later changes. For activity outside
the worktree it checks that the parents also stayed outside the
worktree's inputs.

Replacing an index can produce a delayed ReFS deletion with no parent
ID. Services on the same volume can advertise the physical IDs of their
indexes and parent directories. Each recipient verifies the file itself.
Continuous journal coverage from a verified single-link observation can
account for a delayed close even after the creation record has expired.
For groups of delayed deletions, each daemon can reuse its own verified
history across batches or look farther back in the retained journal.
The history must cover the whole group. Missing evidence or an
intervening alias change can still force a scan.

Notifications about `index` or `index.lock` can also prompt the daemon
to open the actual index. It records the file and parent identities
and the journal positions before and after the check. A linked worktree
can also sample the main index on the same ReFS volume. The notification
alone proves nothing about which file was removed. If a complete history
still lacks the name of a single possible old index, FastGit can check a
short span of journal records with names. Both checks require a verified
replacement and continuous coverage of worktree changes. See the
[optional ReFS USN helper](#optional-refs-usn-helper) for access options.

An unrelated temporary file can be rewritten several times, lose its
name and close after its parent directories disappear. For these
delayed ReFS events the service follows file and directory identities
back to surviving parents outside the worktree. A missing part of the
history or a possible move across the boundary requires a fresh check.
When delayed closes coincide with an independent directory move,
the daemon checks each unlink against the file's history, physical
parent and the two ends of the move.

When a batch includes both local edits and hard links elsewhere on the
volume, FastGit checks the affected file identities, directory boundaries
and surviving names before keeping unrelated tracked entries. Directory
views are discarded when recovering these mixed changes.

After a large checkout, FastGit can match deleted directories and newly
created siblings in the same batch. When a list of changed paths grows
too large to send, the service can send parent directories instead.
Git then checks a wider area while retaining unaffected records.
Unconfirmed deletions, memory pressure and timeouts can still require
a full scan.

### Manage the service

Run management commands at the worktree root or use
`git -C <root> fastgit ...`. For example, compare the reports before
and after a read-only status query.

```powershell
git fastgit stats
git --no-optional-locks status --short -uall
git fastgit stats --wait --full --json
```

`git fastgit stats` and its alias `git fastgit status` show versions,
PID, memory use, CPU settings, monitoring and cache activity. Neither
starts or restarts the daemon. Add `--full` for detailed counters and
`--json` to either view for JSON. With no daemon, JSON reports
`"running": false`, `clientVersion` and `"daemonVersion": null`.
After a [hot update](#hot-update), a stopped daemon is normal until
the next query that starts the cache.

Both `stats` and `status` accept `--wait` to report after the current
background rebuild ends. Omit it for a snapshot. A completed rebuild
can leave only index data or no clean files. During a rebuild,
`cleanEntries` and `directoryViews` report zero even when a preload
can borrow verified entries. Use [foreground samples](#follow-a-rebuild)
to see how many it reused.

Large parallel foreground scans and directory prefetches can ask
background helpers on the same volume to reduce concurrent I/O.
The helper checks again between batches. A faster foreground response
can come at the cost of a longer rebuild.

- `git fastgit start` starts the service without scanning.
- `git fastgit cache invalidate` cancels the current rebuild and clears
  cached data and watches.
- `git fastgit cache rebuild` clears the cache the same way and queues
  a background scan directly. It returns as soon as the daemon accepts
  the request. The helper uses the repository's stat settings and
  `status.showUntrackedFiles`. Use `git fastgit stats --wait --full`
  to check the result.
- `git fastgit restart` starts a fresh daemon. `git fastgit stop`
  releases the process. Like `stats`, `stop` uses the current directory
  or explicit `-C` root and never follows `GIT_DIR` to another worktree.

The helper keeps its Windows current directory outside the worktree.
Where supported, the daemon tries to stop the scan on advance notice of
a rename or deletion of the worktree root. If the worktree is still in
use, run `git fastgit stop` at the root and retry.
Moving, deleting or replacing the worktree retires the old daemon.

The private executable lives under `%LOCALAPPDATA%\FastGit\runtime`.
The daemon normally keeps its in-memory cache and watches while idle.
The next read still checks the index and intervening changes.

An on-demand daemon can exit after five idle minutes if the worktree
lies below a directory named by `TMP`, `TEMP` or `TMPDIR` and FastGit
can verify an index of at most 64 entries. The temporary directory must
have an absolute path. A volume root, the user profile and its
ancestors do not qualify. A busy rebuild or transfer postpones the
check. Loading a larger index disables idle exit for that daemon, as
does running `git fastgit start`, `git fastgit restart` or
`git fastgit cache rebuild`. An automatic exit leaves the worktree
intact. The next eligible query can start a fresh daemon.

Setting `FASTGIT_IDLE_TIMEOUT_MS` before startup disables this automatic
exit, even with a value of `0`. A positive number of milliseconds
releases just the cache and watches after inactivity. The daemon keeps
running with its counters. An unset, zero or invalid value disables
this cache release. Neither `stats` nor file notifications reset either
idle timer.

### Read the counters

Compare two `git fastgit stats --full --json` reports with the same
`pid`. Counts accumulate over the daemon's lifetime. One Git command
can make several cache requests, or none. A hit means the service
supplied data. Git may still need to check files or walk directories.
Use [Trace2](#trace-a-git-command) to see what Git actually reused.

| Field | Meaning |
| --- | --- |
| `hits`, `misses` | Totals across tracked, directory and index requests. |
| `trackedHits`, `trackedMisses` | Requests for verified tracked file metadata. |
| `directoryHits`, `directoryMisses` | Requests for directory records. |
| `directoryRefreshes` | Directory hits that included paths to recheck. |
| `indexHits`, `indexMisses` | Index reuse and loads, including hits for single entries. |
| `trackedPublishes`, `directoryPublishes` | Final publications accepted from Git. Intermediate batches have separate counters. |
| `rejectedPublishes` | Updates the daemon could not accept, for example after an index change. |
| `indexEntries`, `cleanEntries` | Current entry count and number of tracked entries verified clean. |
| `directoryViews`, `directoryBytes` | Query views retained and bytes used by both views and shared listings. |
| `rebuilding`, `rebuildPid` | Whether a rebuild is queued or running, and the helper's PID once started. |
| `rebuildsStarted`, `rebuildsCompleted`, `rebuildsFailed` | Rebuilds queued, validated or failed. Failures include cancellations. |
| `lastRebuildMs` | Time from queuing to completion or failure, including the wait for the triggering command to exit. |
| `rebuildBypasses` | Bypasses handled by the daemon, including an initial request received at startup. Other clients can bypass it locally. |
| `watching`, `journal` | Whether the directory watch and USN journal are active. |
| `recoveredDeletes`, `recoveredDeletesFromMemory` | Delayed deletions verified from journal history, and the subset resolved from saved history. |
| `matchedWriteParents` | Parent lookups avoided when an exact notification and the journal agree on a previously verified file ID. |
| `overflows`, `lastGap`, `lastGapPhase`, `lastGapDetail` | Monitoring gaps and the most recent reason, operation and detail. |
| `lastBoundaryDetail` | The directory boundary check that failed during the most recent gap, when recorded. |
| `deferredProbes` | Short writer or index lookup requests declined until a full journal check can run. These are separate from monitoring gaps. |
| `lastInvalidation` | Most recent cache reset or index update. |
| `idleEvictions`, `idleTimeoutMs` | Cache releases and the configured timeout in milliseconds. Zero disables cache release. A temporary daemon can still exit when the variable is unset. |

The daemon retains up to 32 directory views per worktree. These
views and shared listings have a combined limit of 256 MiB. Shared
listings can use up to 64 MiB of that budget. A fixed local worktree
normally uses a 16 MiB notification buffer and a 32 MiB queue budget.
The watch can retry with 1 MiB if allocation or startup fails.
Network and unconfirmed volumes use 64 KiB. `watchBufferBytes`
shows the active buffer size.
`peakBatchBytes` and `peakQueueBytes` show the largest observed batch
and queue. A journal gap can occur even with a small batch.

## Index locks

Supported writers wait for a busy index lock in the calling Git
process. This works with the daemon stopped. On a local fixed drive,
FastGit backs up a confirmed abandoned lock as `index.fastgit-stale-*.bak`
before Git retries. Git handles optional locks for `status` itself.

This build identifies active transactions by the directory containing
the actual index. A commit waiting in a hook still protects its own
index. Another worktree using this build can recover a stale lock
independently. A Git process launched after the same lock was first
observed cannot own it. An earlier Git process without ownership
information, such as an older build, may delay recovery until it exits.

Use `git fastgit lock status` to inspect the lock. An unclaimed handle
alone does not prove that the transaction has ended. Use
`git fastgit lock wait` to wait for release or preserve an abandoned
lock. Set `FASTGIT_LOCK_TIMEOUT_MS` to a positive millisecond count
to bound the wait. A timeout returns 75 without changing the index.
A value of `0` restores Git's original lock behavior for ordinary
commands.

Ordinary `add`, `stage`, `rm`, `mv` and index-updating `checkout-index`
join a first-in, first-out (FIFO) queue at the first lock attempt for
the same default index in a Windows session. Only the head tries to
acquire the lock. On a local fixed drive, directory notifications wake
it to check again. The next writer gets a turn as soon as its
predecessor takes the lock or leaves the queue. Waiters skip clients
that exit. Queue time and lock retries share the same limit. Linked
worktrees with separate indexes can proceed independently.

Registration order can differ from process start or completion order.
Git parses `--pathspec-from-file` before deciding whether to wait.
For example, `git add --pathspec-from-file -n` reads a file named `-n`
and gets the same writer checks as `git add --pathspec-from-file=-n`.
With `git commit -am --dry-run`, Git uses `--dry-run` as the commit
message and makes a real commit. Use `git commit --dry-run -a` to preview.
Interactive add, other Git builds and commands using alternate indexes
do not participate. If coordination is unavailable, Git's exclusive
lock still applies. Commands that already read the index can still
report a late conflict. FastGit never replays a write to resolve one.

## Index changes

Git owns the index lock, runs hooks and filters, resolves conflicts
and writes the index. `git --no-optional-locks status` skips the
optional refresh write. Ordinary `status` can refresh stat data, and
`git diff` follows `diff.autoRefreshIndex`. An explicit
`git update-index --refresh` is a write operation. It can reuse
verified tracked file metadata after Git locks and reads the index.

Writers such as `add`, `commit` and `checkout` can ask an existing
daemon which paths need another FSMonitor check. The hints can add
checks to Git's own list. They cannot mark a file clean for a writer.
If coverage is incomplete, Git may need to recheck all tracked files.
This probe does not start a daemon.

After a write, the daemon can read the new index in the background.
It checks the actual index again on the next request, including changes
made by other Git installations. Unchanged entries and unaffected
directory records can survive an index update. In the full statistics,
`writerChecks` counts probes handled with a loaded index,
`indexPrefetches` counts background loads of a new index and
`indexTransitions` counts changes between loaded index versions.

## File and directory replacements

If a tracked file becomes a directory, Git reports the missing
tracked file and applies its normal ignore rules to the new children.
The reverse change reports the missing tracked children. These checks
also apply when Git reuses records for unchanged directories.

For replacements of paths in HEAD or the index, `git stash push` saves
the untracked replacement in the third parent even without `-u`.
Unrelated untracked files stay in place. Inspect the replacement with
`git stash show -u`. Use `git stash pop --index` to restore staged and
unstaged versions, including immediately after `git stash push -k`.
An ignored replacement requires `--all`, which also saves other ignored
files in scope. An embedded repository or a replacement excluded by
the pathspec stops the operation.

If the saved replacement changes before cleanup, the command can stop
after creating the stash. Check the worktree and `git stash list` before
retrying. A conflicting pop keeps the stash. The native stash fixes
also apply with `FASTGIT_BYPASS` set.

When `git merge -s resolve` hands a directory replacement to the
per-file helper, it first checks for untracked children. This check
also protects ignored files, even with the default `--overwrite-ignore`.
Move those files to a safe location before retrying. The helper also
refuses to force an incoming file over a path created during the merge.

If `git merge --abort` stops to protect a local edit, move the edit
somewhere safe before retrying. An unsuccessful reset leaves
`MERGE_AUTOSTASH` available for the next abort. A successful abort
reapplies it. An explicit `git reset --merge` saves it in the stash list.

## Update

Run `git update-git-for-windows` or `git update` to print this package's
FastGit version, manual update instructions and the
[latest release](https://github.com/jiangxiaoxu/FastGit/releases/latest) URL.
Both commands work offline. They do not check for releases, download
files or launch an installer. Use `-h` for the same guide. Unsupported
arguments, including `--yes` and `--quiet --gui`, exit with code 129.

Verify your new FastGit package against its published SHA-256 checksum.

### Hot update

The installer can hot update registered copies starting with FastGit
0.5.6 on Git for Windows `2.56.1.windows.2`. Choose **Hot update** when
offered. It keeps your settings, selected components and uninstaller. If you
deselected Git LFS during setup, it stays uninstalled.

Running commands can finish with their loaded code. Files switch one at
a time, so wait for success before starting new commands. Then check
`git --version`.

Once the update commits, the installer asks older FastGit daemons for
this installation to exit normally. Git commands and Git's built-in
FSMonitor keep running. The new daemon starts on demand in each
worktree. No manual restart is needed. A warning about a remaining
daemon does not roll back the update.

For a direct hot update, pass `/HOTUPDATE` to the installer. Use
`/DIR="C:\Program Files\Git"` to select the registered copy. Silent
setup defaults to full setup without `/HOTUPDATE`. Use an elevated
terminal for silent updates of all-users installations. Hot updates
reject downgrades and same-version builds with different files.

If a replacement fails, the updater tries to roll back. If interrupted,
leave `.fastgit-update` intact, resolve any reported file lock or
permission error and retry the hot update. The installer restores the
previous version before retrying an interrupted update.

#### Optional ReFS USN helper

By default, FastGit reads the ReFS change journal without file names
or elevation prompts. To check the name of a deleted index, both the
machine installation and the user setting below are required. FastGit
first tries the current account's permissions. If access is denied,
it can ask Windows to elevate a separate read-only helper. Git, hooks
and the cache daemon keep their original permissions. This feature is
independent of [Git LFS volume flushes](#batch-writes-and-volume-flushes).

**Install for the machine.** Use a registered all-users FastGit
installation. For a new installation, finish full setup first. In an
administrator PowerShell window, select the original installer for the
target release. Adjust the version and compare the checksum with the
one on that release before continuing.

```powershell
$setup = (Resolve-Path '.\FastGit-0.5.41-Git-2.56.1.2-64-bit.exe').Path
Get-FileHash -LiteralPath $setup -Algorithm SHA256
```

Replace the Git directory below with the registered installation path.
This can upgrade Git or add the helper to an identical build.

```powershell
Start-Process -FilePath $setup -Wait -ArgumentList '/HOTUPDATE /FASTGITUSN /DIR="C:\Program Files\Git"'
```

The updater installs `fastgit-usn.exe` under `FastGit\USN\<SHA256>`
in the system's 64-bit Program Files directory. The directory name is
the helper's digest. Later hot updates of this installation also update
the registered helper. An explicit request can fail after the Git
update has committed. Check the installer message and run `git --version`
in a normal terminal. Fix the reported problem and retry the same
installer command.

**Enable for your account.** In your normal desktop session, use the
account that runs Git. Installing the helper leaves this setting alone.

```powershell
reg.exe add HKCU\Software\FastGit /v PrivilegedUsn /t REG_DWORD /d 1 /f
```

Only an ordinary tracked-file request from `status`, `ls-files`, `diff`,
`diff-index` or `diff-files` can trigger a prompt. This requires an
unlocked desktop and an account that can approve its own elevation
through UAC. Credentials for another administrator will not work.
Short probes, rebuilds and `update-index --refresh` cannot request
elevation. For unattended scripts set `GIT_TERMINAL_PROMPT=0`. FastGit
also skips the prompt when `CI`, `SSH_CONNECTION`, `SSH_CLIENT` or
`SSH_TTY` is set.

The triggering Git command continues its normal checks without waiting
for UAC. Approval can help only with later requests. The helper serves
one daemon and journal, returning just the result of each check. It
exits after 75 minutes idle, four hours total or 64 requests, whichever
comes first. A pending request expires after 60 seconds even if Windows
still shows the prompt. FastGit suppresses further prompts for that
user for 12 hours from the request, or five minutes from a successful
connection. See [USN events](#inspect-cache-events) to check the outcome.

**Disable and remove.** First turn off requests in each account that
enabled them.

```powershell
reg.exe add HKCU\Software\FastGit /v PrivilegedUsn /t REG_DWORD /d 0 /f
```

Before uninstalling Git, use the verified installer again in the
administrator window. Run this command separately, without `/HOTUPDATE`
or `/DIR`. It removes the machine registration and cleans up verified
helper files. Retry after any busy helper has exited.

```powershell
Start-Process -FilePath $setup -Wait -ArgumentList '/REMOVEFASTGITUSN'
```

Hot updates keep the original uninstaller, which may predate the helper.
The removal command also works after Git is gone and leaves each user's
setting untouched.

#### Old files

An old process can keep a `.old` backup mapped after a successful update.
The next update retries cleanup. For immediate cleanup, query the backup
handle with `NtQueryInformationFile(FileProcessIdsUsingFileInformation)`.
The process may still report the original `git.exe` path. If the owner is
Git's built-in file monitor, run `git -C <worktree> fsmonitor--daemon stop`
for that worktree. Let other commands finish.

For manual cleanup, first confirm that no update is active and
`.fastgit-update` has no `lock`, `preparing` or `pending` file. Delete only
an unused `<id>.<n>.old` whose SHA-256 matches `Plan.Files[n].OldHash` in
`<id>.journal`. Remove the receipt only when it is the last file for that ID.
Keep all recovery files if an update was interrupted.

Before reinstalling or uninstalling, finish any update or recovery and
clear remaining backups.
The 0.5.6 uninstaller cannot detect a hot update or clean up its backups.

### Full setup

Use the full installer to switch from stock Git, change the Git base
or installation options, or repair an incompatible installation. Close
active Git commands first. On the in-use files page, **Stop daemons** asks
the cache and built-in FSMonitor services of that installation to exit.
**End all Git and daemons...** asks once for the entire list. It requests
shutdown of both services and ends remaining listed Git commands from
this installation. Busy cache services can finish their current request.
Interrupting a Git command can leave a lock or unfinished work. Silent
setup does not force an active Git command to exit.

## Activity logs

FastGit records worktree activity locally in JSONL by default. At the
worktree root, `git fastgit logs` shows the last 20 events in recording
order and `git fastgit report` summarizes the last 1,000. Both work with
the daemon stopped and accept `--limit` from 1 to 1,000.

```powershell
git fastgit report --json
git fastgit logs --jsonl --limit 50
git fastgit logs --path
```

`logs --jsonl` prints one JSON object per line and nothing if the log
is empty. `logs --json` returns the same events as an array.

### Follow a rebuild

Start with `git fastgit report`. For the same version, command and trigger,
compare sample counts, median and P95 in the foreground table. Use
the background table to check the outcome and duration of rebuilds.
Keep these times separate. Git can finish while the helper runs.
If `report --json` shows `mixedVersions=true`, check `versions` before
using totals such as `cacheMs` that span the selected window.

To inspect the most recent monitoring gap linked to a rebuild, read
the existing log once in PowerShell. Events can arrive out of order.
Match `version`, daemon `pid` and `rebuildId` within the worktree.

```powershell
$rows = git fastgit logs --json --limit 1000 | ConvertFrom-Json
$gap = $rows | Where-Object { $_.kind -eq 'gap' -and $_.rebuildId } |
    Sort-Object timeUtc | Select-Object -Last 1
if ($gap) {
    $rows | Where-Object {
        $_.version -eq $gap.version -and $_.pid -eq $gap.pid -and
            $_.rebuildId -eq $gap.rebuildId
    } |
        Sort-Object timeUtc |
        Format-Table kind, command, reason, elapsedMs, trackedHits,
            trackedChecked, firstVerifiedMs
}
```

- `foreground` samples Git processes that requested cache data.
  `rebuild trigger` identifies the initiating reader. A reader marked
  `rebuild in progress` may have borrowed verified entries. Check
  `trackedHits` for entries reused and `trackedChecked` for those
  checked locally. Missing fields mean unknown.
  `rebuild during command` means Git already had a ticket when it
  encountered a rebuild on a later request or publication. It may
  already have reused data. Compare `preloadLstat`, `refreshLstat`
  and `directoriesVisited` to see which checks Git performed.
  `preloadMs` measures elapsed time across the preload workers. It
  excludes the initial lookup and final publication. A lookup during
  preload counts toward `cacheBeginMs` and sending an early batch
  counts toward `cachePublishMs`. Both can overlap `preloadMs`.
  Do not add these times.
  When measured, `trackedLateHits` is the subset of `trackedHits`
  that Git reused from lookups during preload. Zero means that
  probing saved no checks. A missing field gives no measurement.
  `preloadRoute` records direct checks (`direct`) or enumeration
  (`fscache`) for adaptive partial reads and readers contributing to
  a rebuild. `mixed` means the command used both. `limitedScans` counts
  parallel scans that received fewer workers because another scan was
  using the same volume.
- `rebuild` records `queued`, `started` and a final `completed`,
  `failed` or `cancelled` event. Check `trigger` and `rebuildDetail`.
  `triggerKind` distinguishes a tracked request, index seed or manual
  rebuild. `triggerPlan` describes the work requested. A monitoring gap
  can reuse an earlier plan. For a tracked request or index seed,
  `triggerCommand` identifies the reader that found the gap, even when
  there is no final foreground sample. Other causes can leave it absent.
  `ownerExitCode` and `workerExitCode` refer to the initiating process
  and helper respectively, when observed.
  `handoffEntries` counts gains from the trigger's final transfer.
  On the final row, `foregroundOffers` includes intermediate batches
  from the trigger or other readers and offers for those readers'
  final transfers. `foregroundBatches` counts accepted batches and
  `foregroundRejected` counts the rest. `foregroundRejectReason`
  gives the last rejection. For example, `no records` can occur when
  an FSCache reader with no initial hits only borrowed matches and
  returned an empty frame. `foregroundVerified` and `workerVerified` count
  cumulative gains from those foreground batches and the helper
  respectively. Later changes can revoke entries.
  On the helper's `cache` row, `trackedHits` counts entries reused
  from the initial snapshot and `trackedChecked` counts actual checks.
  The helper can receive up to two updates with its progress replies.
  Contributions before the first reply are combined. A second update
  requires a substantial new batch of verified matches and reflects
  any intervening invalidations. For direct checks without a directory walk,
  `trackedSkipped` counts lookups the helper omitted. With FSCache,
  `trackedVerifySkipped` counts only extra verifications saved. Git
  still warms the parent listing and its `lstat` calls still count
  toward `trackedChecked`. Neither kind of skip adds a cache entry.
  A later edit can still invalidate the reader's match.
  `index unavailable` means the original index could no longer be
  verified. `ticket invalidated` means the helper lost permission to
  publish its remaining work. `worker timeout` reports a failed scan
  at the 180-second limit. Subsequent batches on a cancelled ticket
  cannot contribute. Results already verified can survive a failed
  scan if the daemon can still validate the worktree and index.
  A completed rebuild can leave `index only`, `directory only` or
  `empty` results. When available, `cleanEntries` and `directoryViews`
  on the final row show how much data survived.
  A `workerPid` on a `cache` or `reject` row identifies helper work.
  For a cold index-only `ls-files`, the daemon can prepare the index
  itself. This job has no helper PID and no worktree scan.
- After a rebuild, the daemon requests an `after rebuild` sample
  on the first eligible hit for retained tracked data or a directory
  view. An index-only result has no such sample.
  For partial directory reuse, check
  [`directoriesReused`](#inspect-directory-queries).

Foreground `elapsedMs` measures **time inside Git** from the Windows
entry point to Git's exit callback. It excludes the launcher, system
loading before entry and final cleanup. `cacheBeginMs` and
`cachePublishMs` are included. On a final rebuild row, `elapsedMs`
runs from queuing to the outcome. Check `queueMs`, `workerMs` and
`validationMs` for the split. `startupMs` covers the earlier handoff.
`firstVerifiedMs` runs from queuing until tracked entries first became
available to borrow. This can happen before the trigger exits or at
final publication with zero intermediate `progressBatches`. Availability
can change after that first batch. Check the reader's `trackedHits`
and `trackedChecked` for actual reuse and work.

In `report --json`, `foreground` groups samples by version, reason,
command and trigger. `timed` counts durations used for `medianMs`, `p95Ms` and
`maxMs`. `slow` and `over10s` count samples of at least 500 ms and
10 seconds respectively. Read `reused` against `reuseSamples`, which
counts samples with a tracked hit count or a directory hit flag.
`trackedReused` counts samples with positive hits among `trackedSamples`
with a recorded hit count. `trackedHits` and `trackedChecked` sum entries.
The nested `cacheBegin` and `cachePublish` distributions cover time
inside the client calls. Their P95 values can come from different
commands and should not be added together.
Other commands that queried the cache are sampled as `slow command`
only at 500 ms or more. These samples cannot give an overall hit rate.

In each foreground group, `preload` summarizes measured preload times.
`directRoutes`, `fsCacheRoutes` and `mixedRoutes` count samples with
the corresponding decision. For commands taking at least 10 seconds,
`longDirectory` counts samples where prefetch and traversal accounted
for at least half the duration. `longPreload` counts samples where
preload stat calls reached at least half the index size. Calls can
repeat. Check `preloadMs` before attributing time to those calls.
`longBoth` counts the overlap, already included in both totals.

To investigate a slow command, check the individual `foreground` row
in `logs --jsonl`. Samples arrive only as Git exits.

- At 500 ms or more, `mainThreadCpuMs` can show how much CPU time
  the main thread used since it started. It excludes worker threads.
  Low CPU time alone cannot identify what the thread was waiting for.
- `directoryOpenWarnings` counts warnings about opening directories.
  `directoryWarningMs` measures time spent issuing them, including
  synchronous writes to stderr. If it is high, check that the caller
  drains both output streams. The warning time sums these calls within
  the command and can overlap the directory walk. It is absent for
  zero warnings.
- For `diff-files`, `pathspecItems` and `pathspecKind` describe Git's
  parsed selection without storing the arguments. They do not imply
  that Git walked directories.

In `report --json`, each `foreground` group counts samples with a
recorded mid-scan lookup in `trackedLateSamples` and sums their
`trackedLateHits`. `directoryWarningSamples` counts samples with at least
one warning and `directoryOpenWarnings` totals the warnings. Check
`timed` under `mainThreadCpu` and `directoryWarning` for the number of
recorded durations. Older samples can lack all these measurements.

`rebuilds.outcomes` counts each task once in the selected window.
`supplementTasks` counts tasks with the foreground contribution counters,
including those with zero offers.
The `startup`, `queue`, `worker`, `validation` and `firstVerified`
distributions use only recorded durations. A missing phase has
`timed=0`. `workerFills` and `workerFillMs` identify the subset of
cache events and time spent on background fills. The report totals
`trackedSkipped` and `trackedVerifySkipped` separately across those fills.
The report separates `cancelled` from `failed`. The daemon's cumulative
`rebuildsFailed` counter includes cancellations, even manual ones.
Check `missingQueue`, `missingStart`, `missingEnd` and `conflictingEnds`
under `rebuilds`. `queuedOnly` counts tasks with a queue event but no
start or outcome. A rebuild may still be running, or a stage may fall
outside the window. `unlinkedEvents` counts unusable rebuild rows.
Foreground `unlinked` counts rebuild samples without a matching task.
Manual rebuilds and writer probes alone produce no foreground sample.

### Inspect cache events

Check `kind`, `command` and `reason` together.

- For repeated cold starts, match `service` events by version and
  `serviceId` within the worktree. Older logs have only the daemon
  `pid` and time. `serviceDetail` distinguishes `cold start` from
  `start`. A `stopped` event reports the lifetime in `elapsedMs` and
  a reason such as `stop` (stop request), `detached` (worktree changed),
  `retire` (build changed) or `error`. A `temporary idle` stop includes
  the verified `indexEntries` count. In the `service` report,
  `indexSamples` and `indexEntriesMax` give its sample count and maximum.
  `withRebuildId` counts starts with an ID and `unlinked` counts those
  without a matching rebuild in the window. `earlierStartsWithoutStop`
  counts starts with an ID and a later start of that version but no
  matching stop in the window. The latest process may still be running.
  `systemUptimeMs` records system uptime at startup. `jobObject` can
  show membership in a Windows job, including a job configured to
  terminate its processes on close. `killOnClose` counts these starts.
  Neither a missing stop nor job membership proves why a process exited.
- `invalidate` summarizes the effect of a batch of worktree changes
  (`watch`), an index update (`index`) or a cache reset. A monitoring
  gap is recorded separately as `gap`.
- `usn` with `command=watch` records [helper](#optional-refs-usn-helper)
  activity. `requesting` marks a request for approval. `denied` or
  `failed` means the helper was unavailable. `ready` means the daemon
  connected to the approved helper. `proven` marks its first affirmative
  reply. Only `invalidate` with `deleteStage=index named` confirms that
  the daemon accepted the named history for a complete batch. The daemon
  can also read that history with its own permissions. `index sampled`
  identifies a successful check using the daemon's own index observation.
  Match the worktree, version and daemon PID, then check for an increase
  in `recoveredDeletes` and any `gap` in the same interval.
- `reject` means the daemon declined a cache fill, for example because
  the data was stale. Git can still use its own result.
- `bypass` identifies a reason Git may need to check data itself, such
  as an unavailable journal. A persistent limitation can be logged once
  across many requests. Ordinary lookup misses are omitted.
  For a rejected preload, `preloadDetail` explains why the directory
  walk could no longer use the tracked ticket.
- For `cache`, `command` identifies the data requested (`tracked`,
  `directory` or `index`). `clientPid` identifies the Git process.
  For a background fill this is the helper's PID.
  `reason` distinguishes a cold fill, a partial fill or a slow
  request. Partial fills are logged for tracked rebuilds and slow
  requests. A fill runs from ticket issue to the service accepting
  the result. The initial request has its own timer.
- For `gap`, `command=watch` indicates a loss of monitoring
  coverage. Check `gap` and `gapDetail` for the cause and `gapPhase` for
  the check that detected it. `boundaryDetail` can narrow a failed
  directory check to a step such as `ancestry`, `attributes` or `suffix`.
  When available, `mixedParents` counts mixed deletion parents.
  For unmatched ReFS notifications, `late link`
  details identify a failed history, parent, file identity or creation
  notification check. A `late write` detail can also indicate an
  incomplete capture, failed final checks or a time limit.
  For a journal check, `usnStart` is the starting cursor, `usnFirst`
  the oldest retained position and `usnEnd` the exclusive end of the
  query or check. With `journal overrun`, the cursor fell behind the
  retained journal. A `journal changed` event can make positions
  incomparable. `usnCursorAgeMs` measures time since initialization
  or the last successful full check. Journal prefetch and deferred probes
  do not reset this clock. `queuedWorktreePaths` and, for a separate index
  watch, `queuedIndexPaths` count notifications already collected by
  FastGit at the start of the check. They exclude the kernel queue.
  `usnReadMs` includes `usnResolveMs` spent resolving parents.
  Compare `usnBudgetMs` and `usnTimeoutStage` (`pages`, `parents`,
  `history` or `boundaries`) with `usnPages`, `usnRecords`, `usnParents`, physical
  `usnLookups` and cached `usnOutsideHits`. These counts can include
  activity elsewhere on the volume. For a `boundaries` timeout,
  `usnReadMs` includes elapsed time through the final scope checks.
  `clientPid` identifies the requesting process, which may differ from
  the process that changed the files.
- For `lock`, `command` identifies the writer. `elapsedMs` covers
  the lock wait, including `queueMs` spent waiting for a turn.

On ReFS `gap` and `invalidate` rows, `deleteStage` shows how far FastGit
got in verifying delayed deletions or unlinks. For example, `memory`
means it reused history, `window` means the lookup budget ran out and
`missing` means the retained history lacked the start. `deleteFiles`
counts targets, `deletePending` counts pending histories and `deleteReused`
counts targets resolved from memory. Compare `deleteAttempts`, the
available journal span (`deleteRetainedBytes`), the farthest lookback
before the starting cursor (`deleteLookbackBytes`) and the journal
data read across attempts (`deleteReadBytes`).

In `report --json`, `monitoring` groups these diagnostics by version,
event kind and recorded details. `largeGaps` counts gaps revoking at
least 500,000 verified entries. For `journal overrun` rows with
`0 <= usnStart < usnFirst <= usnEnd`, `usnMissingBytesMax` is the
largest difference between `usnFirst` and `usnStart`. Check `usnCursorAgeMsMax`,
`queuedWorktreePathsMax` and `queuedIndexPathsMax` separately. The
maxima can come from different events. Use the individual log rows
to check what happened together.

Where present, `generation` identifies the cache generation within one
daemon process. `changedPaths` counts path change records in a watch
batch or changed paths in an index update. `invalidatedEntries` counts
verified tracked entries revoked. `dirtyViews` counts directory views
that became dirty and `droppedViews` counts views discarded.
`scopedParents` counts parent subtrees Git must revisit when the
service could verify the affected directories but not individual
names. A missing count means it was not recorded.

On fill and rejection rows, `pathspecItems` counts pathspecs without
recording their text. `coldInFlight` counts other pending cold tickets
of the same kind and key when this ticket was issued.
For tracked fills, `trackedMode` identifies the scan
(`serial`, `direct` or `fscache`). Here `trackedHits` and `trackedChecked`
count individual entries.

### Inspect directory queries

In `report --json`, `foregroundDirectories` groups classified foreground
samples by version, command and directory query. Compare the same
`directoryQuery` (`status` or `ls-files`), `directoryDisplay` and
`pathspecKind`. `directoryPrefix` marks a nonempty walk prefix,
`directoryWritable` a held status lock and `directoryUntracked` a UNTR
cache present at lookup. `pathspecKind` gives one category even for
mixed patterns. The log omits pattern text.

Check `directoryRestore` and `directoryFallback` to see why Git walked
directories. For example, `scope` with `pathspec` or `display flags`
means the query prevented partial reuse. `rebuild` means Git handled
the walk during a rebuild. An unscoped read-only status can still
prefetch directory listings with `rebuild` or `unavailable` when
neither UNTR nor Git's own preload supplies the directories.
On a foreground row, `directoryHit=true` marks a complete restore.
Compare `directoriesVisited` with `directoriesReused` for a partial
walk. `checksReused` counts the subset needing only a decision
about directory contents. `preloaded` marks a preload handoff and
`prefetched` counts successful prefetches. `untrackedCandidates`,
`untrackedHits` and `untrackedNodes` show Git's use of UNTR.

On a new query, `listingsAvailable` counts distinct directory listings
left after filtering dirty paths. `listingsReused` counts directory
opens served from those listings. A check followed by a full walk can
open the same directory twice. These opens still count as visits.
They do not constitute a full directory hit or a skipped subtree.
If the worktree watch stopped protecting the shared listings,
`listingsDetail` distinguishes a change (`changed`), continued use
under independent watches (`scoped reuse`), an additional parallel
prefetch (`retry`) or both (`scoped reuse and retry`). This field is
independent of `prefetchDetail`, which describes the current walk's
own predictions. Missing fields in older logs are inconclusive.

To locate the first prefetch invalidation, check `prefetchStage`.
The counts include any retry. Compare `prefetchCandidates` with
`prefetchPlanned` first to see whether Git selected a smaller sample.

| Stage | What to check |
| --- | --- |
| `read` | Git skipped planned reads after a change. Compare `prefetchSkipped` with `prefetchAttempted`. |
| `accept` | Monitoring ruled out completed listings. Compare `prefetched` with `prefetchAccepted`. |
| `borrow` | A listing or ignore-file check lost protection during the walk. `prefetchExpired` counts refused directory opens. |

Compare `prefetchInvalidated` with `prefetchScopes` to see how many
watched branches changed or lost protection. A changed ReFS branch
can still supply unaffected pages when detailed notifications cover
the whole interval. Check `prefetchExpired` for actual refusals.
`prefetchCovered` counts planned
directories covered by a watch below the top level. For shared listings,
use `listingsInvalidated`, `listingsScopes`, `listingsCovered` and
`listingsExpired` the same way. Repeated opens can expire more than
once for a single directory. The report gives separate sample counts
in `prefetchSamples` and `listingsSamples`.

`prefetchRechecked` and `listingsRechecked` count attempts to use a
listing that failed the checks for tracked names or a single subdirectory
on ReFS or an unconfirmed volume. Git reads the directory again.
Repeated visits can count the same directory more than once. Trace2
counts attempted subdirectory lookups, including failed ones, in
`directory/prefetch_child_probes` and `directory/listings_child_probes`.

If few directories were visited but the command was slow, compare
these times on a foreground, directory fill or rejection row.

| Field | Work measured |
| --- | --- |
| `directoryPrepareMs` | View restoration and prefetch after lookup, including `untrackedVerifyMs` for UNTR node checks and `directoryPrefetchMs` for parallel enumeration. |
| `directoryWalkMs` | Git's traversal and sorting outside the measured FastGit hooks. |
| `directoryHooksMs` | FastGit work during the walk, including subtree reuse and extra UNTR checks. |
| `directoryEncodeMs` | Preparing records for publication, including `untrackedEncodeMs` for UNTR nodes. |

`untrackedVerified` and `untrackedEncoded` count nodes processed.
`untrackedCopied` counts encoded nodes whose verified records were
reused. Subtract `prefetchUnused` from `prefetched` to see how many
prefetched listings Git consumed. The report calls this `prefetchUsed`.
`prefetchDetail` distinguishes a worktree change (`changed`), a change
with independent branch watches (`scoped change`) and a failed watch
(`watch error`). A change can leave all predictions usable or invalidate
them all. Check the counts even when a detail is present. A missing
detail on older versions says nothing about the cause of unused pages.
For multiple walks, the foreground row counts visits across the command
and describes the longest query by client time. The report's top-level
median and P95 in each directory group measure the whole command.
Each stage, such as `directoryPrepare`, has its own `timed` count.
The report sums recorded node counts. Missing times differ from zero.
Do not add nested UNTR or prefetch times to their parent stages.

### Reading fill times

For a recorded cold or partial fill, `gitMs` and `fastGitMs` add up
to `elapsedMs`. These times describe one operation inside the current
Git process and its service. They do not predict a stock Git runtime.

| Field | What the interval covers |
| --- | --- |
| `gitMs` | Git's traversal or preload, excluding the timed FastGit phases. |
| `fastGitClientMs` | In-process work such as direct verification, extra file checks, prefetch, view restoration and encoding. |
| `fastGitTransferMs` | Remaining time between ticket issue and validation, including pipe transfers, queuing and scheduling. |
| `fastGitPublishMs` | Service checks and cache update after receiving the result. |

The three FastGit fields add up to `fastGitMs`. On a parallel preload,
the extra file checks are timed on the worker that finishes last.
Direct FastGit verification can replace a whole Git traversal and
leave `gitMs` at zero. A slow initial request is timed separately as
service work. A rejected publication can have a split if the ticket
was still valid when publication began.

`git fastgit report --json` sums the five fields for `timedFills`
successful fills with a complete split. Older rows, slow initial
requests and helper fills all contribute to `cacheMs`. A command may
use multiple tickets and `ls-files -mo` can nest a directory fill
inside a tracked one. These totals can overlap.

### Log delivery

Git posts foreground samples to shared memory without waiting for the
daemon to write them. `timeUtc` on those rows is the client's sample
time. `clientPid` identifies that Git process and `pid` the receiving
daemon. `triggerPid`, when present, identifies the initiating process.

`sampleDrops` reports lost or invalid foreground samples.
`queueDrops` reports lost activity events, including failed writes.
The daemon carries known losses forward to a later successful write.
The report sums losses recorded in the selected window. An unavailable
channel, abrupt exit or a final failed write can leave no record.
The daemon can wait up to one second for the shared log lock without
blocking the foreground Git process. Git itself waits at most 5 ms
for that lock when writing a lock diagnostic before exit.

In `report --json`, `invalidationEvents`, `rejectedEvents` and
`bypassEvents` count event rows. Foreground rebuild samples count toward
`foregroundEvents` and are separate from `bypassEvents`. `rebuildEvents`
counts stage rows. `eventReasons` groups cache, monitoring, USN helper
and lock events by kind, source and reason. Cold fills, gaps, invalidations,
rejections, bypasses, lock timeouts, stale lock recovery and rebuild
events can be logged below the 500 ms threshold. Ordinary fast hits
are omitted. Use the [worktree counters](#read-the-counters) for cache
activity and [Trace2](#trace-a-git-command) for individual Git commands.

`git fastgit logs --path` prints the current file path, even before
the first event. Under `%LOCALAPPDATA%\FastGit\Logs`, each worktree
has a `fastgit-<hash>.jsonl` file and at most one previous segment
ending in `.1.jsonl`. FastGit skips logging if this directory is inside
the worktree itself. The hash identifies the worktree. The daemon keeps
the original identity for queued events if the worktree moves or is
removed. Events omit paths, file IDs, arguments, environment values,
Git output and exception text.

On append, the log rotates at 4 MiB or seven days. Reads and writes
prune segments created or last written at least 14 days ago. A shared
128 MiB limit across worktrees can remove older segments sooner.
`git fastgit logs --clear` removes both segments for this worktree only.

## Diagnostics

### Check a worktree

Run `git fastgit doctor` at the worktree root to check repository
discovery and service availability. It can start the daemon. Use
`git fastgit stats` for a passive check.

- `git fastgit check -- path/to/file` compares the index entry,
  direct Windows file access, directory listing and Git status with
  and without caches. Use it to investigate a missing change.
- `git fastgit verify` compares index entries with `git ls-files --stage`
  and compares Git status with a disk check. `git fastgit verify --full`
  includes all untracked files and adds a third comparison with
  FastGit disabled and Git's own cache settings unchanged. This can be
  expensive on large trees.
- `git fastgit index inspect --json` shows the index format, entry
  count, checksum status and extensions. `git fastgit index plan`
  shows `git diff-files` candidates without writing the index.

### Trace a Git command

To see which checks Git reused in one invocation, enable Git's Trace2
performance output for that command. In PowerShell, save and restore
the previous setting.

```powershell
$previous = $env:GIT_TRACE2_PERF
try {
    $env:GIT_TRACE2_PERF = '1'
    git --no-optional-locks status --short -uall 2>&1 |
        Select-String '\|\s*fastgit\s*\|'
} finally {
    $env:GIT_TRACE2_PERF = $previous
}
```

`rebuild_bypass=1` means the normal cache request was bypassed while
a rebuild was queued or running. This includes local bypasses missing
from `rebuildBypasses`. `rebuild_partial=1` marks a reader joining a
tracked rebuild, even if no bitmap was available when it started.
Check `tracked/hits` for actual reuse.
`tracked/recheck_paths` counts names marked for extra checks after a gap.
When there are marked names, `tracked/recheck_lstat` counts successful
refreshes by name, including repeat lookups. Neither counts cache hits.
`tracked/supplement` counts checks staged in this reader's final transfer.
Check the [final rebuild event](#follow-a-rebuild) to see what the
daemon accepted across all readers.
`rebuild_transition=1` marks a command that already had a cache ticket
when it encountered a rebuild. The helper never writes to the caller's trace.

`tracked/hits` counts checks Git skipped, including `tracked/late_hits`
from lookups during preload. Each `tracked/refresh` reports whether
the probe returned a bitmap. A bitmap may arrive too late to save
any checks. `tracked/armed=1` means the reader saw an active
observation window at the end of preload. The daemon still has to
validate the reader's final transfer.
`tracked/checkpoint_entries` counts matches offered in one early batch
and `tracked/checkpoint_ready=1` means the daemon confirmed a gain.
One preload can try up to eight refreshes. A later FSCache reader
still waiting to join can skip opening the pipe if the daemon has
yet to signal progress. This still counts as an attempt.
The number of batches offered can exceed eight. The final transfer
can include matches already offered in those batches. Do not add
their counts.

`tracked/checked` counts entries checked. `tracked/by_name` counts
worktree-relative lookups, including extra verifications with FSCache.
`tracked/workers` reports the number of preload threads, limited by
the amount of work and the number of physical CPU cores.
`tracked/fscache` counts `lstat` calls in Git's native FSCache preload.

For `diff-files` with multiple literal paths, `pathspec/literals` counts
arguments used to select index positions. `pathspec/preload_literals`
records their use by Git's native preload threads when there is no
tracked ticket. `pathspec/diff_literals` records their use in the diff,
including after direct or serial checks. These are argument counts.
They do not count matched files or cache hits.

At publication, `tracked/git_us` and `directory/git_us` record Git
work in microseconds. `tracked/fastgit_client_us` and
`directory/fastgit_client_us` record the remaining in-process work.
Use the [fill times](#reading-fill-times) for transfer and service
costs. The trace also covers attempts that the service rejects.
Under `directory/`, `prepare_us`, `hooks_us` and `encode_us` identify
the [client stages](#inspect-directory-queries). `untracked_verify_us`
and `untracked_encode_us` time the UNTR work within preparation and
encoding. `untracked_verified` and `untracked_encoded` count nodes.

`directory/preload_fscache` marks a directory request the daemon
accepted for preload reuse. `directory/preload_local` means only the
current Git process can use it. `directory/untracked_nodes` counts
UNTR nodes Git reused directly. `directory/untracked_candidates` and
`directory/untracked_cache` count candidate and reused leaves.

`directory/listings_ticket=1` marks a walk with permission to share
prefetched listings. Each `directory/listings_checkpoint` counts
complete listings the service acknowledged for one batch.
`directory/listings_available` counts eligible listings and
`directory/listings_reused` counts opens served from them.
`directory/hit` indicates a complete view was reused.
`directory/borrowed` marks a view borrowed from a writable query.
`directory/tracked_lookups_reused` counts repeat index lookups avoided
for regular files in verified ReFS listings. It appears only when
positive and does not reduce the directory visit count.
For a partial walk, `directory/reused` counts subtrees Git could skip.
The subset in `directory/checks` needed only a decision about a
directory's contents.
`directory/prefetch_stage` uses 1 for `read`, 2 for `accept` and 3 for
`borrow`. Zero means no invalidation was observed during those stages.
`directory/prefetch_subscopes` and `directory/listings_subscopes`
count watched branches below the top level.
Fields appear only when the corresponding code runs. Unlike the
activity log, a Git trace can include paths and command arguments.

### Git LFS version startup

For `git-lfs version`, `git-lfs --version` and `git-lfs -v`, a run taking
at least 500 ms from LFS process creation through cleanup can replace
`%LOCALAPPDATA%\FastGit\Logs\lfs-version.json`. This single per-user
record is independent of worktree logs. Fast runs leave it unchanged.
Check `timeUtc` and `pid` before attributing it to a particular run.
`beforeMainMs` combines the Windows loader, scheduling, Go runtime and
package initialization. `setupMs`, `versionMs` and `cleanupMs` measure
setup, version output and cleanup. Git and its launcher are outside
these intervals.

To measure the whole command, run this from the source root with
PowerShell 7.2 or later. The sources are also in `usr/share/fastgit/source.zip`.

```powershell
pwsh -NoProfile -File .\contrib\fastgit\scripts\Measure-LfsVersion.ps1 `
    -Git 'C:\Program Files\Git\cmd\git.exe' -ThresholdMs 0
```

The script runs `git lfs version` once and keeps Trace2 in memory.
It prints timings on failure or when the whole call reaches the
threshold (default 500 ms). Zero always shows the breakdown and leaves
the LFS logging threshold unchanged. Trace2 itself adds overhead.

The values in `parts` add up to `elapsedMs`. `outsideTraceMs` includes
the launcher and time outside Git's Trace2 clock. `gitSetupMs` runs
until Git's start event. `gitOtherMs` covers the rest of Git outside
the LFS child. With a matching slow event, the script splits
`lfsChildMs` into the four LFS intervals above and `lfsLaunchAndExitMs`,
which combines process launch, logging and exit handling. Incomplete
traces can leave the entire call as `unattributedMs`.

### Native Git comparison

Set `FASTGIT_BYPASS=1` to use the same Git executable without the
FastGit data cache, management commands, lock waiting, stale lock
recovery or extra block cloning. The special value `client` keeps
ordinary file and LFS block cloning available. Other processes can still identify this
Git's active index transactions. The first query below keeps Git's
own cache settings. The second disables FSMonitor, the untracked
cache and FSCache for a disk comparison.

```powershell
$previous = $env:FASTGIT_BYPASS
try {
    $env:FASTGIT_BYPASS = '1'
    git --no-optional-locks status --porcelain=v2 -uall
    git --no-optional-locks -c core.fsmonitor=false `
        -c core.untrackedCache=false -c core.fscache=false `
        status --porcelain=v2 -uall
} finally {
    $env:FASTGIT_BYPASS = $previous
}
```

The installation includes the corresponding Git and
accelerator sources, build scripts and notices under `usr/share/fastgit`.
See `source.zip`, `COPYING`, the Git LFS source and license in `lfs`,
the .NET notices in `dotnet` and Git's included licenses.
