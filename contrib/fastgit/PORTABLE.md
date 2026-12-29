# FastGit for Windows

This independent Windows x64 build by jiangxiaoxu includes Git for
Windows, the FastGit accelerator and Git LFS.
It needs neither a separate Git installation nor a .NET runtime.

- [Install FastGit](#install-fastgit) or [update an existing copy](#update).
- [Manage the worktree cache](#manage-the-service) and [set CPU preferences](#cpu-scheduling).
- [Wait for an index lock](#index-locks) or [handle file and directory replacements](#file-and-directory-replacements).
- Use ReFS block cloning for [ordinary files](#ordinary-file-copies-on-refs) and [Git LFS](#git-lfs-on-refs).
- [Investigate a missing change](#check-a-worktree), [read activity logs](#activity-logs) or [trace a command](#trace-a-git-command).

## Install FastGit

The [GitHub release](https://github.com/jiangxiaoxu/FastGit/releases/latest)
provides one installer for both new installations and hot updates.
Verify the published SHA-256 checksum before running
`FastGit-<version>-Git-2.56.1.2-64-bit.exe`.

- Use [Full setup](#full-setup) for a new installation, a switch from
  stock Git or a change of Git for Windows base.
- Choose [Hot update](#hot-update) when offered to upgrade a registered
  FastGit installation on the same Git for Windows base.

The setup wizard keeps Git's upgrade identity, Git Bash and Git CMD.
On first install it shows all options. On upgrade, clear **Only show
new options** to review them. Release notes are opt-in. Setup adds only
`cmd` to PATH by default. Choose Git Bash only to skip this step.
On upgrade or unattended installation, old `CmdTools` settings map to
`Cmd`. Setup omits Explorer context menu commands and the upstream
update schedule.

Open a new PowerShell window in the installation directory. Replace
`D:\Repos\Example` with a local worktree. Skip `lfs version` if you
deselected Git LFS.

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

## Update

Run `git update-git-for-windows` or `git update` to print this package's
FastGit version, manual update instructions and the
[latest release](https://github.com/jiangxiaoxu/FastGit/releases/latest) URL.
Both commands work offline. They do not check for releases, download
files or launch an installer. Use `-h` for the same guide. Unsupported
arguments, including `--yes` and `--quiet --gui`, exit with code 129.

Check the new package's SHA-256 against the release before updating.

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

### Optional ReFS USN helper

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

## Worktree cache

Use Git as usual. The Git process you start reads your options and
configuration, runs filters, compares files and formats the output.
It can ask `fastgit-daemon.exe` for verified data while it works.
If data is missing or cannot be verified, Git does the work in the
same invocation. The daemon never replays your command, caches its
output or writes the index.

The first eligible request starts the service on demand. Processes
using the same Windows account, installation and worktree share it.
Linked worktrees have independent daemons. A linked worktree can reuse
tracked file checks even when its index is on another volume. FastGit
watches the index directory separately and checks the index before
reusing data. Explicit `GIT_DIR`, `GIT_WORK_TREE`, `GIT_COMMON_DIR`
or `GIT_INDEX_FILE` settings disable these read requests. Split and
sparse indexes can also limit reuse.

| What Git can reuse | Examples | When Git checks again |
| --- | --- | --- |
| Verified metadata for clean, single-link files | `status`, worktree `diff`, `diff-files`, `diff-index`, `ls-files -m` or `-d` | Uncertain timestamps, conflicts, submodules or missing journal coverage |
| Results of Git's own directory walks | `status`, `ls-files --others --exclude-standard` | Changed ignore rules, pathspecs or display options can require a new walk. Git may reuse unaffected subtrees or individual listings. |
| Index entries | `ls-files --stage` can load the index for later `git show :README.md`, `git cat-file -s :README.md`, `git rev-parse :README.md` or a single `:stage:path` lookup. | Lookups need a running daemon. Git still reads the objects. |

Changing the query can change the work Git needs to do.

- `git --no-optional-locks status` can use a current view from a writable
  `status`. Adding `-uall` may open directories the default view collapsed.
  Even a cold `status -uno` can share complete listings from parallel
  FSCache preload after monitoring starts.
- `git status -- Source Plugins`, `git status --ignored=matching` and
  `git ls-files --others --exclude-standard -- Source ':(exclude)Source/tmp'`
  can reuse unaffected subtrees on a repeat visit. Git still checks its
  own ignore rules. Porcelain output, NUL separators and `--no-renames`
  allow reuse.
- With FSCache and parallel index preload enabled,
  `git --no-optional-locks status --ignored=matching -- Content` can
  prefetch listings when that top-level name matches the on-disk spelling
  and covers more than half of a large index. Narrow queries can skip
  prefetch. [Directory events](#inspect-directory-queries) show what Git used.
- `git --literal-pathspecs diff-files -- Source/a.txt Source/b.txt` can
  select index positions once for preload and comparison even without a
  cache hit. This requires an unchanged full index and all literal paths.
  Git still checks the selected files as needed.

A cold tracked request or a monitoring gap can trigger a
[rebuild](#follow-a-rebuild). Git keeps checking files as the daemon
starts. Other whole-tree readers can join and exchange verified results
for the same index on the worktree volume. If the pipe is busy, Git
skips the probe and keeps working.
Writers get no cache hints during a rebuild and Git LFS skips cached
clean results.

Only one rebuild runs per worktree. After the triggering command exits,
a low-priority helper checks the remaining files against the live index.
It can also prepare directory records for a whole-tree `status` that
shows untracked files and omits ignored files. With no usable handoff,
the helper may need a full scan. It can yield I/O capacity to foreground
readers on the same volume. If it fails, verified results can survive
a fresh check of monitoring, the root and the index.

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

Moving, deleting or replacing the worktree retires the old daemon.
If a background scan keeps the root in use, run `git fastgit stop`
there and retry. The daemon runs from `%LOCALAPPDATA%\FastGit\runtime`.
It normally keeps the cache and watches while idle, then checks the
index and intervening changes on the next read.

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
and queue.

### When Git scans again

FastGit checks Windows directory notifications and the volume's USN
journal. Tracked reuse needs continuous journal coverage and file IDs.
Without a journal, eligible NTFS directory records last at most 30 seconds
and ReFS skips directory reuse. A gap discards the observation. Even a
small batch can require a new scan.

- **Changes through a hard link.** Git's FSCache can see stale directory
  metadata after the writer closes. When a journal gap revokes known
  file IDs, a tracked reader using the same index on the worktree volume
  can get names to recheck. A cold or bypassed reader lacks this history.
  For a [disk comparison](#native-git-comparison), disable Git's caches too.
- **Delayed deletes on ReFS.** A name can disappear before a process
  closes the file and the directory watch reports it. A notification
  about `index.lock` alone cannot establish which file was removed.
  FastGit verifies the replacement and the file's history. The
  [optional USN helper](#optional-refs-usn-helper) can help check a
  missing index name. Coverage must hold for the whole batch.
- **Moves and large checkouts.** Git can recheck parent directories
  when too many names changed to send individually. An ancestor moving
  out and back, an unexplained link or an incomplete history can require
  a full scan. Memory pressure and timeouts can also force a scan.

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

## Index locks

Supported writers wait for a busy index lock in the calling Git
process. This works with the daemon stopped. On a local fixed drive,
FastGit backs up a confirmed abandoned lock as `index.fastgit-stale-*.bak`
before Git retries. This backup may contain unpublished changes. Do
not install it as the index. Git handles optional locks for `status` itself.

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

Read the events in order and check the final outcome.

1. Match `foreground` rows to Git commands by `clientPid` and time.
   `rebuild trigger` identifies the initiating reader. A reader marked
   `rebuild in progress` can still borrow results. `rebuild during command`
   means it already held a ticket. Compare `trackedHits` with
   `trackedChecked` on each row. `trackedLateHits` is part of `trackedHits`.
2. Find `rebuild` rows for `queued`, `started` and the outcome. Check
   `triggerCommand` and `rebuildDetail`. `firstVerifiedMs` measures time
   from queuing until the first matches became available. On the final
   row, `handoffEntries` counts gains from the trigger's final transfer,
   `foregroundVerified` gains from early batches and other readers, and
   `workerVerified` gains from the helper. Later edits can revoke matches.
3. Use `workerPid` on `cache` rows to find background work.
   `trackedSkipped` counts direct lookups avoided. `trackedVerifySkipped`
   counts only extra verifications avoided with FSCache. Git's `lstat`
   still counts toward `trackedChecked`.
4. Check `cleanEntries` and `directoryViews` on the final row. Even a
   `completed` rebuild can leave only index data or nothing. A failed
   scan can leave verified data. Look for `after rebuild` on the first
   eligible hit for tracked data or a directory view.

Foreground `elapsedMs` measures time inside Git from Windows entry to the
exit callback. It includes `cacheBeginMs` and `cachePublishMs`, which can
overlap `preloadMs`. Rebuild `elapsedMs` runs from queuing to the outcome.
Avoid adding overlapping times or percentiles from different commands.
Measure launch through exit separately for an end-to-end comparison.

For a slow command, compare `mainThreadCpuMs` (main thread only),
`preloadMs` and the [directory stages](#inspect-directory-queries).
If `directoryWarningMs` is high, check that the caller drains stdout
and stderr. A command that has yet to exit may have no sample.
Missing counts and times are unknown. Ordinary fast hits usually leave
no activity record, so the log cannot give an overall hit rate.

### Inspect cache events

Read `kind` together with `command` and `reason` in `logs --jsonl`.

| Symptom | What to check |
| --- | --- |
| Repeated cold starts | Match `service` events by version and `serviceId`. A `temporary idle` stop includes the verified index size. A missing stop alone cannot explain an exit. |
| Repeated scans | `invalidate` records changes or a reset. On a `gap` row, check `gapPhase` for the step that detected lost coverage. Compare `gapDetail`, `boundaryDetail` and `deleteStage` in the report's `monitoring` section. |
| Work lost on publication | `reject` means the daemon declined a fill. Git can still use its own result. `bypass` can describe a persistent limitation once across many requests. |
| A slow fill or lock | `cache` identifies tracked, directory or index work. Match the `clientPid` and time. For `lock` events, `elapsedMs` includes `queueMs` spent waiting for a turn. |

For a `journal overrun`, the missing span is `usnFirst - usnStart`
only if `0 <= usnStart < usnFirst <= usnEnd`. Use one event.
Report maxima can come from different rows. `usnCursorAgeMs` measures
time since initialization or the last successful full check.

For the [ReFS helper](#optional-refs-usn-helper), look for `usn` with
`command=watch`. A request (`requesting`) may be `denied` or `failed`.
`ready` means the daemon connected and `proven` marks the first positive
reply. Only `invalidate` with `deleteStage=index named` confirms acceptance
of named history for a whole batch. The daemon can also read names on its
own. `index sampled` means it used its own index observation. Check for a
rise in `recoveredDeletes` and any `gap` on the same daemon in that window.

### Inspect directory queries

Compare samples for the same version, command, `directoryDisplay` and
`pathspecKind` in `report --json` under `foregroundDirectories`.
`directoryRestore` and `directoryFallback` explain why Git walked
directories. Read the matching foreground event for details.

- `directoryHit=true` marks a complete restore. For partial reuse,
  compare `directoriesVisited` with `directoriesReused`. The latter
  includes `checksReused`.
- `listingsAvailable` counts distinct listings and `listingsReused`
  counts opens served by them. One directory can open twice. These
  opens still count as visits. `listingsDetail` identifies reuse under
  independent watches or a retry after a change.
- `prefetchStage` identifies the first loss while reading (`read`),
  accepting (`accept`) or using a listing (`borrow`). Compare
  `prefetchInvalidated` with `prefetchScopes`. A changed branch on ReFS
  may still supply unaffected pages. Use `prefetchExpired` and
  `listingsExpired` to count actual refusals.

If few directories were visited but the command was slow, compare
these times on a foreground, directory fill or rejection row.

| Field | Work measured |
| --- | --- |
| `directoryPrepareMs` | View restoration and prefetch after lookup, including `untrackedVerifyMs` for UNTR node checks and `directoryPrefetchMs` for parallel enumeration. |
| `directoryWalkMs` | Git's traversal and sorting outside the measured FastGit hooks. |
| `directoryHooksMs` | FastGit work during the walk, including subtree reuse and extra UNTR checks. |
| `directoryEncodeMs` | Preparing records for publication, including `untrackedEncodeMs` for UNTR nodes. |

Nested times already count toward their parent stages. For multiple
walks, visits cover the command and details describe the longest query.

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

The three FastGit fields sum to `fastGitMs`. Direct checks can leave
`gitMs` at zero. The report's `cacheMs` also includes initial requests
and helper fills. With `ls-files -mo` a directory fill can run inside a
tracked fill, so totals can overlap.

### Log delivery

Git posts foreground samples to shared memory without waiting for the
daemon to write them. `timeUtc` on those rows is the client's sample
time. `clientPid` identifies that Git process and `pid` the receiving
daemon. `triggerPid`, when present, identifies the initiating process.

Check `sampleDrops` for lost foreground samples and `queueDrops` for
lost events. An abrupt exit or a failed last write can go unrecorded.
Use [counters](#read-the-counters) for overall cache activity and
[Trace2](#trace-a-git-command) to inspect one command.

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

| Trace2 field | How to read it |
| --- | --- |
| `tracked/hits`, `tracked/checked` | Entries skipped and entries checked. `tracked/late_hits` is a subset of hits. A successful `tracked/refresh` can arrive too late to save any work. |
| `tracked/workers`, `tracked/fscache` | Preload threads, limited by work and physical cores, and `lstat` calls in Git's FSCache preload. |
| `rebuild_bypass`, `rebuild_partial`, `rebuild_transition` | Git bypassed the normal request, joined a tracked rebuild or encountered a rebuild after getting a ticket. Check `tracked/hits` for actual reuse. |
| `directory/hit`, `directory/reused`, `directory/checks` | Complete restore, skipped subtrees and the subset needing only a decision about contents. |
| `directory/listings_reused` | Opens served by shared listings. They still count as visits. |
| `directory/preload_fscache`, `directory/preload_local` | Preload reuse accepted by the daemon or available only to this Git process. `directory/untracked_nodes` counts directly reused nodes in Git's untracked cache (UNTR). |

Fields appear only when the corresponding code runs. The helper never
writes to the caller's trace. Keep raw traces private because they can
contain paths and arguments. See `contrib/fastgit/docs/Diagnostics.md`
in the source tree or the installed `usr/share/fastgit/source.zip` for
the full field guide and offline audit commands.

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

## Sources and licenses

The installation includes the corresponding Git and
accelerator sources, build scripts and notices under `usr/share/fastgit`.
See `source.zip`, `COPYING`, the Git LFS source and license in `lfs`,
the .NET notices in `dotnet` and Git's included licenses.
