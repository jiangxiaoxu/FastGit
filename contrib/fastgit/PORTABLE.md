# FastGit for Windows

This independent Windows x64 build by jiangxiaoxu includes Git for
Windows, the FastGit accelerator and Git LFS.
Git runs directly from the installed or extracted directory. It needs
neither a separate Git installation nor a .NET runtime.

## Choose a package

The [GitHub release](https://github.com/jiangxiaoxu/FastGit/releases/latest)
provides the standard installer for both new installations and hot
updates. Local builds also produce a standalone updater and a portable ZIP.

- **Installer**. Run `FastGit-<version>-Git-2.56.1.2-64-bit.exe`.
  The FastGit wizard keeps Git's upgrade identity, Git Bash and Git CMD.
  With a previous installation, **Only show new options** starts checked.
  Clear it to review all settings. On a first install the wizard shows
  the full set of choices. Opening release notes at the end is opt-in.
  Setup adds only `cmd` to PATH by default. Choose Git Bash only to
  skip this step. Old `CmdTools` settings map to `Cmd` on upgrade or
  unattended installation. Setup can upgrade a registered Git
  installation. It omits Explorer context menu commands and does not
  schedule the upstream updater.
- **[Hot update](#hot-update)**. For a registered FastGit installation on
  the same Git for Windows base, use the smaller
  `FastGit-<version>-Update-Git-2.56.1.2-64-bit.exe` or choose
  **Hot update** in the installer.
- **Portable ZIP**. Extract
  `FastGit-<version>-PortableGit-2.56.1.2-64-bit.zip` into its own
  directory and keep the layout intact. This does not register an
  application or change PATH. Point clients at `cmd\git.exe`.

In PowerShell, from the installation or extracted root, check the version
and run a read-only query in a local working tree. Skip `lfs version` if
you deselected Git LFS during setup.

```powershell
.\cmd\git.exe --version
.\cmd\git.exe lfs version
.\cmd\git.exe -C D:\Repos\Example --no-optional-locks status -sb
.\cmd\git.exe -C D:\Repos\Example fastgit stats
```

The first command reports `git version 2.56.1.windows.2 (FastGit 0.5.15)`.
Use `git version --build-options` for build details. To use portable Git
by name in just the current shell, run
`$env:Path = (Resolve-Path .\cmd).Path + ';' + $env:Path`.

## Git LFS on ReFS

The included Git LFS 3.8.1 identifies this build as `FastGit/0.5.15`.
Use the standard `git-lfs filter-process` configuration. For LFS files
of 64 KiB or more, `git add` and ordinary checkouts can share data
blocks with the local LFS object on the same ReFS volume. Each file has
its own identity. Editing the worktree does not change the stored bytes.
Git LFS still computes the SHA-256 when adding content.

Local remotes and reference stores can also use block cloning.
Custom filters, skipped downloads and transformed data keep their
usual behavior. Cross-volume copies and NTFS cannot use this ReFS
optimization. Existing objects and worktrees are not rewritten on
upgrade. Use `FASTGIT_LFS_COW=0` to disable the extra FastGit paths
for comparison. Git LFS's own `git lfs checkout` support is unchanged.
Content checks by the daemon can also clone a temporary LFS snapshot.
For the default LFS store, FastGit can verify temporary files created
by stock Git LFS or by another worktree's daemon. The checks can
overlap. A delayed timestamp on the LFS directory requires unchanged
directory identities and no conflicting USN records. Both directory
notifications and the USN journal must confirm each complete create,
write and unlink sequence in one batch. FastGit tracks up to 4,096
temporary files and 4,096 distinct link changes by file ID per batch.
Publishing an object, moving a file, losing journal coverage or
exceeding these limits can still block renewal.
Switching `FASTGIT_LFS_COW` on a running service sends mismatched reads
to Git. Restart the service to adopt the new setting.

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

Run queries at a worktree root or supply `-C <root>`. A supported query
starts `fastgit-daemon.exe` on demand. Processes using the same Windows
user, distribution and worktree share the daemon. Linked worktrees have
independent processes. Merely launching Git or querying service statistics
does not populate the cache.

```powershell
git fastgit stats
git fastgit stats --json
git fastgit stats --full
git fastgit stats --full --json
git fastgit verify --full
git fastgit restart
git fastgit stop
```

`git fastgit stats` and its alias `git fastgit status` show both FastGit
versions, PID, memory use, CPU settings, monitoring and cache activity.
Neither command starts or restarts a daemon. Add `--full` for all
counters and diagnostics. Add `--json` to either view for indented JSON.
Scripts that read fields like `gitCalls`, `indexWrites` or `privateBytes`
should use `--full --json` with FastGit 0.5.8 or later.

`clientVersion` identifies the FastGit client making the request.
`daemonVersion` identifies the process that replied, which can still be
an older build after a [hot update](#hot-update). Older daemons can omit
newer fields. With no daemon, JSON reports `"running": false`, the client
version and `"daemonVersion": null`.

`git fastgit start` starts an empty daemon. The first eligible query
sets up monitoring and builds the requested data.
The daemon keeps large indexes warm for two hours after the last
active request. This applies once the daemon has read an index with
more than 4,096 entries. For smaller indexes the timeout is 30 minutes.
On expiry it releases the snapshot, cached replies, index and directory
watches. It keeps the process and its counters. The next query rebuilds
the data it needs. Polling `stats`
or `status` under `git fastgit` and receiving file notifications do not
extend the timeout. A pending response can delay reclamation.
Set `FASTGIT_IDLE_TIMEOUT_MS` before starting the daemon to change this
interval in milliseconds. Zero disables eviction. Invalid values use
the default. Use `git fastgit restart` to apply a new setting, or
`git fastgit stop` to release the process immediately.

Idle daemons check directory identity every two seconds and before
serving requests.
Moving, deleting or replacing a worktree retires the old process. The
private executable lives under `%LOCALAPPDATA%\FastGit\runtime`. Cached
worktree data stays in process memory.

Switching between a full `ls-files --stage -z` and a short path query
can reuse both replies. Each worktree keeps up to 32 index listings
with a combined output limit of 256 MiB. Formatted status, diff and
path queries share a separate cache of up to 32 entries and 64 MiB, with a
16 MiB limit per reply. These caches grow on demand and evict the least
recently used replies first. Index changes invalidate all listings.
Keeping a reply longer does not extend the snapshot validation interval.

Git resolves the options before requesting whole-tree porcelain or
short status. For example, `--porcelain=2 -zb` and
`--porcelain=v2 --null --branch` can use the same reply. Git computes
the branch and stash headers, including the difference between
`--ahead-behind` and `--no-ahead-behind`. If only the upstream or stash
changes, a verified porcelain v2 view can keep the file records.
From a subdirectory, read-only status without path arguments can reuse
the root view when Git prints root-relative names, as in porcelain v1
or `--porcelain=v2 -z`. Text paths relative to the caller stay with Git.

For whole-tree reads, `git --no-optional-locks status` accepts explicit
`--ignore-submodules` policies and `--ignored=no`. A global
`--literal-pathspecs` can accompany a machine-readable status with no
paths. Git supplies the exact output, including requested branch headers.
Queries that would need to inspect an initialized submodule run in
the foreground so changes in a separate Git directory remain visible.

Repeated `ls-files --others --exclude-standard` calls with relative
paths, `:(glob)` or `:(top,glob)` can reuse Git's response for those
arguments. A path-limited result never populates the whole-tree list.
Index-only listings support `--no-replace-objects ls-files -sz` and
path matching such as `ls-files -z -- ':(icase)*.md'`. Git handles
pattern matching and formats that select index fields. Worktree
listings such as `-dmz`, `--killed` and `-omz` preserve Git's ordering
and duplicate records. `--modified` requires tracked file IDs and
checks any pending content edits before reusing a reply. A repeated
redirected `check-ignore` or `check-attr --cached` with paths on the
command line can reuse the same answer while the rules and index
remain valid. Git handles `--stdin` directly, including interactive use.

A single `:path` or `:stage:path` passed to `show`, `cat-file` or
`rev-parse` can use an already loaded index. Git still reads the object
and prints the result. A cold or busy daemon, a missing entry, an
alternate index or a batch request leaves the lookup with Git.

With a complete status check, a redirected
`git --no-optional-locks diff --name-only` or `git diff-files` can limit
the worktree checks to changed paths and pending stat updates. Even a
list too long for the command line can be sent to Git in one comparison.
Git performs the comparison, rename detection and output filtering.
Staged and commit comparisons keep their original scope.
Relative paths and glob patterns can also limit a redirected
`git --no-optional-locks diff --name-only -z <commit> -- <paths>`.
Use a single full commit ID or `HEAD`. A different ID, path list or
output format has its own cache entry. The first request can still
require a full traversal.

`git fastgit start` starts the service without scanning. If a workflow
needs both status and a complete list of untracked files, ask for
`git --no-optional-locks status --porcelain=v2 -z -uall` first. Its
verified records can also serve `ls-files --others --exclude-standard`
without pathspecs. A standalone listing does not check tracked contents
or prepare a full status snapshot. After an edit it can leave those
checks for the next status request.

The daemon collects Windows notifications between commands. It combines
repeated edits, keeps both names of a rename and checks metadata for
ordinary tracked files. It runs no background content filters. The next
query verifies the file type and timestamps, applies pending changes
and checks the USN journal where available. Queries never rely on a
preliminary file check alone. Gaps, overflow and expired snapshots can
require a new scan. The JSON summary shows `overflows` and includes
`lastGap` and `lastFallback` when present. In the full report,
`lastInvalidation` explains the last snapshot reset, including rule
changes and expiry.

After a gap, FastGit can keep cached `ls-files --cached` and
`ls-files --stage` replies if the new watch confirms the same worktree,
configuration and complete index contents. It discards worktree status
and any pending index write plan. A cold `ls-files --others --exclude-standard`
can ask Git for untracked paths alone, avoiding a scan of tracked contents
and their clean filters. The bundled Git checks for nested repositories
and hard-linked ignore files on the same walk. If an external Git
directory or another name for an ignore file can affect the result,
the daemon discards the unverified worktree view after the request.
If a new hard link appears later, FastGit checks changes to the rule
file by ID even when the new name is outside the worktree. Without
journal coverage, it also compares the rule bytes by SHA-256. A
same-size edit can preserve the change time within a clock tick.
After an ordinary edit to a tracked file, either listing can leave
the content check for the next status or index refresh.
For example, appending to an existing log during `ls-files --others`
need not restart the enumeration. FastGit checks that the journal
and directory notifications refer to the same single-link file and
that the write cannot affect ignore rules or add or remove names.

After a watch notification, an idle daemon can read up to four 64 KiB
journal pages ahead. The next request checks the journal identity and
range before using them. The daemon does not poll for activity on the
rest of the volume.

The worktree watch includes untracked files and new directories. Inside
Git's own directories, FastGit checks changes against the inputs to
cached queries. A tool's scratch file or another worktree's private
index need not prevent renewal. Configured inputs take precedence,
including files named by `include.path`, `core.excludesFile`,
`core.attributesFile` and `diff.orderFile`. Linked worktrees check
these inputs in both their private and common Git directories.
FastGit also checks file identity and Windows change time for existing
configuration and rule files. This catches edits through another hard
link that preserve file size, creation time and last write time.

Each fixed local worktree requests a 16 MiB notification buffer and
has a 32 MiB queue budget, independent of the index size. The watch
can retry with 1 MiB if allocation or startup fails. Network and other
unconfirmed volumes keep 64 KiB. The full report shows the active size
in `watchBufferBytes`. The budget counts notification bytes. Decoded
names, kernel memory and temporary copies need additional space.

Windows signals completed batches. During a large baseline scan the
service thread keeps collecting these events. For a large completion it
rearms the watch before parsing names. If a batch is lost the next
read must establish a fresh baseline. A request that has already spent
a second on a full scan can go back to Git instead of starting over.
During a long status scan, a confirmed monitoring gap or an index
change can stop the directory walk early. The service discards the
incomplete result and lets Git run the command.

Ordinary status can ignore a write to a confirmed single-link file
below a top-level directory that Git excludes as a whole. The directory
must contain no tracked paths or known Git inputs. Changes to the index,
the root or its rules invalidate this decision. Explicit pathspecs and
`--ignored` keep their own checks. Importing a directory can produce a
single notification for a whole tree. With a complete journal and
verified file identities, Git can relist the affected untracked scope.

Edits through a hard link outside the worktree may not produce a
local notification. A native tree scan can match tracked file IDs
against a continuous USN journal. For indexes of up to 4,096 entries,
FastGit also records file IDs when Git reads the tracked worktree.
Independent listings skip this pass. For a stable set of links within
one worktree, status can check all the names, even if the write used
an ignored name. For larger indexes, a tracked-only `-uno` scan can
collect file IDs with stat information on supported Windows versions.
A Git-built baseline, a stat scan without file IDs or a watch without
journal access can miss external writes. Without tracked file IDs,
FastGit keeps the full requested worktree diff scope and skips caching
the reply. If another tool edits such a link, run the
disk check under [Diagnostics](#diagnostics). Clearing the snapshot
alone cannot repair stale file information in a directory listing.

On NTFS, deleting a file with a live handle can move it to a protected
system directory. Opening that parent by ID can return error 5. FastGit
can verify the move through the still-open file and remember up to 128
such files per worktree until their final close. The original directory
must be outside the worktree, Git metadata and configured inputs, or be
the verified default LFS temporary directory.

If a later file has already closed, FastGit can recheck the last
verified destination on the same volume and journal. It requires the
original move to remain within four pages of history, a complete rename
and final delete for the new file, and a source outside all monitored
locations. A closed LFS temporary file cannot use this shortcut. A new
daemon, a journal gap or a conflicting directory change requires fresh
evidence from an open file.

An earlier LFS clean can remove temporary files before FastGit starts.
When the journal still covers these moves and each file can be
verified through a live handle, FastGit can recognize their final
closes without scanning again. This startup check covers up to 16
files in the default LFS temporary directory.

FastGit can recheck up to 1% of the index, rounded up, with a minimum
of 512 tracked paths. A missing file or a timestamp change alone can
count toward this limit. For 517,244 entries the limit is 5,173.
It applies to both kinds of baseline scan and to incremental checks
of ordinary tracked edits. A cold scan can still visit every file.
Above the limit Git can supply the baseline for subsequent reads.

On ReFS, FastGit uses at most four workers per worktree for parallel
directory and stat scans. With more than 4,096 entries, ordinary
status skips a second full scan solely for an optional index refresh.
An existing complete plan can still update stat data. Explicit
`update-index --refresh` keeps its full checks. A cold request or a
monitoring gap can still require a full scan. With continuous journal
coverage and tracked file IDs, a verified status with no stat updates
can return without opening every modified file again.

When conversions are needed, Git checks batches of up to 512 files
and 64 MiB of worktree content. A larger file runs alone. A scan
can stop between batches if its inputs change. A custom clean filter
can observe command-line configuration, so Git handles an explicit
refresh that would rely on such a filter in its original environment.

On ReFS, a file can stay open after its name has been removed. Windows
may report only a link change in the journal. On both NTFS and ReFS
an edit through a removed link can affect another directory. A file
link change inside the worktree invalidates worktree views, even if
the watch reported an edit to a sibling. Without journal access on
ReFS, only index listings can be reused across requests.
`cache rebuild` and `snapshot` report when a snapshot cannot be kept.

When the last handle closes, the USN journal can record the deletion with
a zero parent ID. FastGit can check up to 128 such closes under at most
64 distinct parent directories per batch.
Each regular file needs a continuous journal history showing that it
stayed in one directory from creation through deletion. If the first
four 64 KiB pages contain the complete sequence from creation through
unlink, the daemon can retain that evidence for up to 128 file IDs
per worktree. It checks subsequent records for conflicts and verifies
the directory again on final close. This can cover delays longer than
the journal read window.

If any file lacks that evidence, FastGit checks the whole batch on
disk. It starts with 512 KiB and widens the search only if the creation
record is missing. The final window is 8 MiB, or 16 MiB for a large
foreground read with time remaining.
The directory must normally be outside the worktree and Git metadata
and contain no monitored Git inputs. Git can replace its config or
index before the daemon starts. For a file directly in the Git directory
or the shared Git directory, FastGit can accept a late close only if
an independent handle confirmed zero accessible links and a pending
deletion before Git read the repository layout. The daemon still
checks directory moves and link changes. Unknown changes or incomplete
evidence require a fresh baseline.

If a deleted directory cannot be resolved, the service checks its
surviving parent. A parent outside the worktree or inside its Git
metadata can rule out a working file change. If several subtrees
disappear under untracked directories, the daemon checks each deletion
chain against the journal and directory notifications. Git can then
relist the affected untracked directories, including any surviving
siblings. For an ignored directory it can also verify a closed write
followed by removal of the file and its parent, or match a deleted
top-level directory by its original file ID. Incomplete or ambiguous
evidence requires a fresh baseline.

FastGit reads new USN records for the entire volume. It remembers up
to 8,192 parent directory IDs verified outside the worktree. A hit
saves a directory lookup. FastGit still checks file IDs and hard link
changes. Directory moves and gaps in journal coverage clear this cache.

If a directory vanishes during a lookup, the service can check up to
two more journal ranges within its time budget. Each must confirm
the exact directory deletion. A deleted ID appearing again invalidates
the check. On ReFS an open enumeration can leave a link change and
close as the last directory record. A lookup after the handle closes
can then return error 87. FastGit can check up to 64 such directories
together, including ones created before the current batch. It verifies
each creation outside the monitored paths and the creation, write
and deletion of the directory's sole file.
Unresolved changes still require a fresh baseline.

For indexes with more than 4,096 entries, foreground reads and index
prefetch can use 40 ms to check a large journal batch. Writer probes keep
the shorter budget. During a long scan, two successive checks that
cannot open the same parent due to access denial can end the scan
early and hand the request back to Git. Exceeding a hard limit on file
or parent counts can stop the scan on the first check.
If the journal exceeds its read budget or a denied parent remains
unresolved, the service discards the snapshot and uses directory
notifications for up to 30 seconds. The next baseline retries the journal.

With a continuous journal, the first query after five minutes can
reuse a snapshot across ordinary file edits. The service verifies the
expected index identity, configuration and rule files, and HEAD.
When the daemon refreshes stat data itself, it can adopt the new index
identity after matching the lock, published bytes and notifications.
An external index replacement can still prevent renewal.
Git's FSMonitor synchronization cookies do not count as edits. A
background `git maintenance` prefetch can also keep the worktree
snapshot warm. New packs still invalidate cached command output,
and ref updates trigger a fresh comparison against HEAD.
Ambiguous changes, rule edits or branch changes can prevent renewal.
The service retries a read once if files change during the query.
Use `git fastgit verify --full` to check against a disk scan.

Compatible editor, Codex and terminal queries can share file records.
Human-readable output has separate entries for common Windows, C and
UTF-8 display settings and column widths. Supported presets include
`zh_CN.UTF-8`, `zh_CN.utf8`, `zh_TW.UTF-8` and the `screen-256color`
and `tmux-256color` terminal types. Other locales, `LANGUAGE` and
`LC_MESSAGES` require a matching environment. Git handles long status
directly on a terminal when column layout is configured.
Compatible clients can also run `git fastgit verify --full` against
that shared snapshot. Custom filters, partial clones, submodules and
different configuration paths can require the original environment.
With uninitialized submodules, a compatible `--no-optional-locks status`
can share an existing result if all submodule directories are present,
empty and unchanged. Updates and new output formats still require
the original caller's environment or native Git.
Keep clients on the same installation and worktree root.
The `cmd\git.exe` launcher and `ucrt64\bin\git.exe` can share reads
when the only difference before the bundled tools is a missing
`HOME\bin` directory. A new directory there can change helper lookup,
so the service checks again before using that shortcut.

Ordinary local reads can reuse a snapshot across transport restrictions,
SSH settings, `GIT_LFS_SKIP_SMUDGE` and parent discovery limits.
`GIT_ATTR_NOSYSTEM` must match. Alternate repositories, indexes, object
stores and injected configuration still go through native Git. Use
`git fastgit explain -- status` to identify an unsupported variable.
The explanation names the variable and omits its value.

`git fastgit stats`, `status` and `stop` always address the service
for the current directory or explicit `-C` root. They do not follow
`GIT_DIR` to another worktree or start a new daemon.

Compare two `git fastgit stats --full --json` reports with the same `pid`.
Unless marked as current, counts accumulate for the life of the process.

| Counter | What changed |
| --- | --- |
| `hits` | A request reused a cached view, possibly after checking edits. |
| `sharedReads` | A read used a compatible but different environment. |
| `backgroundBatches` | The daemon collected queued notifications. |
| `journalPagesPrefetched` | The idle daemon prepared a journal page after a notification. |
| `journalPagesReused` | A foreground read used a prepared page. |
| `scanBatches` | Notifications were collected during a baseline scan. |
| `abortedScans` | The daemon stopped a status scan after the baseline became invalid. |
| `ignoredWrites` | Confirmed writes did not affect ordinary status. |
| `journalWrites` | The journal alone identified an ignored write. |
| `cachedOutsideParents` | Current number of cached directory IDs outside the worktree. |
| `outsideParentHits` | FastGit reused a directory ID to skip a parent lookup. |
| `transientDirectories` | FastGit verified a short-lived ReFS directory without a directory deletion record. |
| `ntfsUnlinks` | FastGit verified a file's move into the NTFS deletion area. Its final close is not counted twice. |
| `ntfsUnlinksFromHistory` | The subset verified after the last file handle had closed. |
| `recoveredDeletes` | The daemon verified a late ReFS delete record against the USN journal. |
| `recoveredDeletesFromMemory` | The subset verified with continuous history retained across requests. |
| `importedTrees` | A directory import qualified for a scoped relist. |
| `backgroundStats` | It checked ordinary files before the next query. |
| `coalescedEvents` | Repeated notifications were combined. |
| `baselineStarts` | Monitoring was initialized or reopened. |
| `idleEvictions` | An idle snapshot was released. `idleTimeoutMs` shows the configured interval. |
| `cachedReplies` | Current listings and formatted replies. `cachedReplyBytes` measures their output bytes. |
| `replyEvictions` | The daemon removed a reply to stay within a capacity limit. |
| `incrementalScans` | A set of changes was checked locally. |
| `fullScans` | A baseline or an unrestricted Git query was needed. |
| `nativeScans` | FastGit built a baseline directly. These scans also count toward `fullScans`. |
| `candidateLimit` | Current tracked path limit when an index is loaded. |
| `failedDiscoveries` | FastGit could not build a baseline directly. See `scanFallback` for the reason until the next successful direct scan. |
| `untrackedScans` | Git was asked for an unrestricted untracked list. |
| `statScans` | A complete stat check was requested. |
| `forwarded` | The daemon declined a request. See `lastFallback`. |

`gitElapsedSeconds` measures wall time spent on Git queries, including
`ignoreSeconds` for batched ignore checks. `treeScanSeconds` tracks
FastGit's enumeration of directories containing tracked files. Commands
handled by Git before reaching the daemon do not change its counters.
Compare `peakBatchBytes` and `peakQueueBytes` with `watchBufferBytes`
and the queue budget. Peaks cover the lifetime of this daemon and
include only measured sizes. A lost Windows batch can report zero
bytes. A journal gap can also invalidate a small batch.

`outsideParentHits`, `transientDirectories` and `ntfsUnlinks` increase only after
the entire journal batch passes verification. Check `hits` and
`fullScans` separately. A verified batch can still contain a change
that requires a new scan.

Git can lengthen abbreviated object names as more objects arrive.
Repositories with `objects/info/alternates` can also receive objects
outside the watched directories. In these repositories the daemon
recomputes exact output such as `git diff --cached --raw`. Ordinary
porcelain records and index listings can still be reused.

## Index locks

`git --no-optional-locks status` leaves the index unchanged. Ordinary
`status` can refresh file metadata. Supported index writers wait for a
busy lock. On a local fixed drive the fork backs up an abandoned
lock as `index.fastgit-stale-*.bak` before retrying lock acquisition.

This build identifies active transactions by the directory containing
the actual index. A commit waiting in a hook still protects its own
index. Another worktree using this build can recover a stale lock
independently. A Git process launched after the same lock was first
observed cannot own it. An earlier Git process without ownership
information, such as an older build, may delay recovery until it exits.

Use `git fastgit lock status` to inspect the lock. An unclaimed handle
alone does not prove that the transaction has ended. To bound waiting,
set `FASTGIT_LOCK_TIMEOUT_MS` to a positive millisecond count. A timeout
returns 75 without changing the index. A value of `0` restores Git's
original lock behavior for ordinary commands.

Ordinary `add`, `stage`, `rm`, `mv` and index-updating `checkout-index`
join a first-in, first-out (FIFO) queue at the first lock attempt for
the same default index in a Windows session. Only the head tries to
acquire the lock. On a local fixed drive, directory notifications wake
it to check again. The next writer gets a turn as soon as its
predecessor takes the lock or leaves the queue. Waiters skip clients
that exit. Queue time and lock retries share the same limit. Linked
worktrees with separate indexes can proceed independently, even
without a daemon.

Registration order can differ from process start or completion order.
Interactive add, other Git builds and commands using alternate indexes
do not participate. If coordination is unavailable, Git's exclusive
lock still applies. Commands that already read the index can still
report a late conflict. FastGit never replays a write to resolve one.

## Index changes

Git still owns the lock, filters, object database, hooks, conflict
resolution and publication. Commands including `add`, `stage`, `commit`,
`checkout`, `switch`, `merge`, `rebase`, `pull`, `am`, `cherry-pick`,
`revert`, `write-tree`, `stash create`, `stash push` and changes to
`sparse-checkout` can consult a warm daemon from the root or a
subdirectory. They do not start a daemon or populate an empty one.
Common overrides such as `-c user.name=...`, `-c user.email=...` and
`-c core.hooksPath=...` stay with the command. Explicit alternate indexes
and unsupported overrides stay on the native path.

Queued commands request FSMonitor hints just before reading the index,
after acquiring the lock and finishing any `--pathspec-from-file=-`
input. Reported edits can invalidate stale FSMonitor results. The
daemon cannot mark a file clean for a writer. An empty service or an
index listing alone cannot account for edits made before the watch.
The same precaution applies to a Git snapshot built with FSCache
unless a full refresh has independently checked the tracked files.
In these cases supported writers recheck the working files they need.
This can cost more on a large FSMonitor-enabled tree.

Rebase can request fresh hints after a todo editor or an external
`exec` command. The service can prefetch a published index at command
exit, even after a conflict. It never retries a command that wrote an
index.

The next status checks the actual index, HEAD and notifications,
including changes made by other Git installations. The daemon keeps
the complete index delta across large adds. It sends worktree paths
to the bundled Git on stdin, so the Windows command line does not
limit the batch. Git still compares the entire staging area with HEAD
for rename detection and interprets unmerged stages. Special entries,
lost events or a path list or status over 64 MiB can require a fresh
baseline. A scoped status may skip its
stat write. An explicit `git update-index --refresh` still verifies
eligibility for a complete refresh.

With `status.showUntrackedFiles=all` and FSMonitor off, a stat refresh
can keep Git's untracked cache for the next native Git command. The
daemon checks the cache format and the times of cached directories and
global ignore files. If any of those times fall in the same second as
the old index or later, the daemon clears the directory cache so Git
will check it again. An existing FSMonitor extension also prevents reuse.

Use `git fastgit stats --full --json` to see how much work was shared.

- `writerChecks` counts writer requests handled by a warm daemon.
- `indexPrefetches` counts completed background index reads.
- `indexTransitions` counts index or ref updates reconciled without
  a full worktree scan.
- `indexWrites` counts the daemon's own stat updates. It excludes
  index files published by Git.

For a status baseline or formatted output, the service honors
`core.fscache` and disables `core.fsmonitor` and `core.untrackedCache`.
Read-only porcelain status accepts these options together via `-c`,
including `core.untrackedCache=keep`. For custom filters, a read-only
status can omit private overrides when no FSMonitor or untracked cache
needs to be disabled. Otherwise Git handles the request directly.
Incremental content checks, index refresh checks and the
independent comparison in `git fastgit verify` disable all three caches.

FSCache can speed up cold reads, but a write through another hard link
can leave stale metadata under the tracked name. This can hide an edit
even when the other name was ignored or has since been removed. To
turn off FSCache for one status request, use the command below. If your
tools regularly write through other hard links, consider setting
`core.fscache=false` in that repository.

```powershell
git --no-optional-locks -c core.fscache=false status --porcelain=v2 -uall
```

## File and directory replacements

If a tracked file becomes a directory, status reports the missing
tracked file and applies Git's normal ignore rules to the new children.
The reverse change reports the missing tracked children. A directory
move can invalidate their cached listing in one notification.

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

FastGit 0.5.15 can update registered copies of FastGit 0.5.6 through 0.5.14
on Git for Windows `2.56.1.windows.2`. Choose **Hot update** when the
installer offers it. If you have the standalone Update EXE, double-click
it and confirm the installation path. Both use the same offline updater.
It keeps your settings, selected components and uninstaller. If you
deselected Git LFS during setup, it stays uninstalled.

Running commands can finish with their loaded code. Files switch one at
a time, so wait for success before starting new commands. Then check
`git --version`. The updater leaves running daemons alone. The next
accelerated query from the updated client replaces the old daemon for
that worktree. To see the switch, run these commands at its root.

```powershell
git fastgit stats
git --no-optional-locks status --short -uall
git fastgit stats
```

If the first report shows `FastGit 0.5.15   daemon 0.5.14 (PID 1234)`,
the old daemon is still running. The read-only status query triggers the
switch. The second report should show matching versions and a new PID.
Use `git fastgit restart` to switch immediately without a scan.

Run the standalone updater from PowerShell. Use an elevated terminal
to change an all-users installation. `--check` inspects
the installation without changing it. `--apply` runs without a prompt.

```powershell
$update = '.\FastGit-0.5.15-Update-Git-2.56.1.2-64-bit.exe'
& $update --check
if ($LASTEXITCODE -eq 0) { & $update --apply }
```

If multiple installations are registered, select one by appending
`--dir 'C:\Program Files\Git'` to each action, using its actual path.
`--verify` alone checks the embedded package without opening an
installation. The full installer's `/HOTUPDATE` switch applies the
update directly. Use `/DIR="C:\Program Files\Git"` to select the
registered copy. Silent setup defaults to full setup.

If a replacement fails, the updater tries to roll back. If interrupted,
leave `.fastgit-update` intact, resolve any reported file lock or
permission error and run `& $update --recover` to restore the previous
version. Retrying `--apply` also recovers a pending update first.
Recovery only handles unfinished updates.

If old commands still hold backups, run `& $update --cleanup` after they
exit or let the next update retry cleanup. Before reinstalling or
uninstalling, finish any update or recovery and clear remaining backups.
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

### Portable ZIP

The hot updater requires a registered installation. Extract the portable
ZIP into a new directory and verify its version. Point clients at the
new `cmd\git.exe` or update PATH to use the new `cmd` directory.
Keep local configuration outside the distribution. Let old commands
and shells exit before removing the previous directory. To stop Git's
FSMonitor, run `git fsmonitor--daemon stop` in its worktree using the
old Git.

## Activity logs

At the worktree root, run `git fastgit logs` to see the last 20 events
in recording order. You can also use `git -C <root> fastgit logs`.
These commands work with the daemon stopped and do not start it.

Run `git fastgit report` for a summary of the last 1000 events, or
`git fastgit report --json --limit 100` for a smaller sample. The report
counts daemon status requests with measured directory work (`treeMs`),
including interrupted scans. `forwardedTreeMs` is the part spent on
requests later handed to Git. The report excludes overlapping client
and native timings. Reasons from different fields can overlap.
Fast hits are usually absent, so these events cannot measure an overall
hit rate or latency percentile.

`git fastgit report --json` also shows `loggedRecoveredDeletes`. It sums
the per-request `recoveredDeletes` counts across the selected events,
including requests without a status scan. The sample can span daemon
restarts or omit events. Use `git fastgit stats --full --json` for the
current daemon's total. One request can verify several delete records
and still need a full scan.

To investigate a slow `status`, reproduce it and check recent events
in PowerShell. Match the time of your query to avoid picking up an IDE
request or an older scan.

```powershell
git --no-optional-locks status --short -uall
$events = git fastgit logs --json --limit 50 | ConvertFrom-Json
$events | Where-Object command -eq status | Select-Object -Last 5 |
    Format-List timeUtc,kind,reason,pid,clientPid,context,gap,gapDetail,
        recoveredDeletes,*Ms
```

`--json` returns an array. `--limit` selects the last 1 to 1000 events
before PowerShell filters them. Each row includes the event type
(`kind`), UTC timestamp (`timeUtc`) and duration (`elapsedMs`).

- For a daemon query, check `reason` for a cold start or fallback.
  `context` identifies the original, shared or incompatible environment.
  `invalidation` explains a reset, `gap` a loss of monitoring coverage
  and `scanFallback` a failed FastGit scan. `gapDetail` can identify
  which deletion check failed. For `USN missing parent`, look for
  incomplete history or an unavailable parent. `delete file limit` and
  `delete parent limit` refer to separate counts. The history read has
  separate time and span limits. With error 87, a `transient` detail
  distinguishes mixed edits, missing evidence, a changed suffix and
  limits on the directory count, history window or time.
  `delete history window exhausted` means older records are available
  but the creation record was missing from the bounded search.
  `renewalBlocker` records the first reason a snapshot could not be
  renewed. For `lfs`, `renewalDetail` distinguishes changes to the object
  store from incomplete temporary files, unexpected names and other
  failed checks. Full stats show the current reason and detail, and
  `lastRenewalBlocker` and `lastRenewalDetail` after an expiry.
  A background watch failure appears as `command=watch`.
- `recoveredDeletes` counts late delete records verified during this
  request, even on a fast cache hit. A short request logged only for
  this reason has `kind=recovery`.
- `fullScans`, `incrementalScans`, `gaps` and `gitCalls` are per-request
  counts. `gitMs` measures time in Git subprocesses and `treeMs` covers
  the FastGit tree scan. `cpuMs` measures daemon CPU time. Look for
  `watcher overflow` or a queue limit in `gap` before attributing a
  slow request to insufficient buffer space.
- Match the daemon's `clientPid` to a nearby `client` or `native` event's
  `pid`. A `client` event measures a slow status response. A `native`
  event reports the time Git spent running status as `nativeMs`.
  The `elapsedMs` values can overlap. A short `fallback` followed by a
  large `nativeMs` points to time spent in Git.
- For a `lock` event, `elapsedMs` covers the wait for the index and
  includes `queueMs`, the time spent waiting for a turn.

The slow request and lock wait threshold is 500 ms. Shorter events can
include baseline starts, full scans, monitoring gaps, fallbacks, native
status after client routing, errors, lock timeouts and stale lock
recovery. A normal fast cache hit leaves no entry. Logging is best
effort. Contention or I/O errors can drop events without changing Git's
output or exit code.

`git fastgit logs --path` prints the current file path, even before
the first event. Under `%LOCALAPPDATA%\FastGit\Logs`, each worktree
has a `fastgit-<hash>.jsonl` file and at most one previous segment
ending in `.1.jsonl`. The hash identifies the worktree. Events omit
paths, file IDs, arguments, environment values, Git output and
exception text.

On append, the log rotates at 4 MiB or seven days. Reads and writes
prune segments created or last written at least 14 days ago. A shared
128 MiB limit across worktrees can remove older segments sooner.
`git fastgit logs --clear` removes both segments for this worktree only.

## Diagnostics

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

Set `FASTGIT_BYPASS=1` to run native Git in this
executable without acceleration, lock waiting or stale lock recovery.
The special value `client` keeps the Git LFS block-cloning paths active.
Other processes can still identify this Git's active index transactions.
Remove the variable to enable acceleration and management commands again.
Git's own caches still apply in bypass mode. The second query below
also disables them for comparison.

```powershell
$env:FASTGIT_BYPASS = '1'
try {
    git --no-optional-locks status --porcelain=v2 -uall
    git --no-optional-locks -c core.fsmonitor=false `
        -c core.untrackedCache=false -c core.fscache=false `
        status --porcelain=v2 -uall
} finally {
    Remove-Item Env:FASTGIT_BYPASS
}
```

The installed and portable trees include the corresponding Git and
accelerator sources, build scripts and notices under `usr/share/fastgit`.
See `source.zip`, `COPYING`, the Git LFS source and license in `lfs`,
the .NET notices in `dotnet` and Git's included licenses.
