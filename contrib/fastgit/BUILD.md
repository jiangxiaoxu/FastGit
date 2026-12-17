# Building Git for Windows with FastGit

This fork starts at the
[Git for Windows v2.56.1.windows.2 tag](https://github.com/git-for-windows/git/tree/v2.56.1.windows.2),
commit `730154c22e58a84361cf27e1c3a7fdfaee756f69`. Git LFS is rebuilt
from the matching 3.8.1 source with the patches in `lfs/`. See
[PORTABLE.md](PORTABLE.md) for installation, updates and diagnostics.

## Build

Use Windows x64, PowerShell 7.2+, [just](https://just.systems/) 1.59,
a .NET 10 SDK and the Visual Studio C++ desktop toolchain with a Windows SDK for
NativeAOT. Run these commands at the Git fork root.

```powershell
just package
just test-portable
just test-setup
just test-hot-update
```

`just package` builds the portable ZIP, full installer and standalone
[hot updater](#hot-update-packaging). It runs
`just prepare`, `just native`, `just accelerator`, `just lfs`, the ZIP
assembler and `just setup`. Use `just portable` for the ZIP alone.
`just setup` reads the verified ZIP, prepares the installer tree and
builds both executables from the same binaries, notices and source.

### Workspace Git SDK

FastGit uses a workspace-scoped UCRT64 toolchain. Run
`contrib/fastgit/scripts/Prepare-Portable.ps1` before the first native build.
The script verifies pinned SHA-256 values and reuses these paths when they are
already present.

- `artifacts/sdk/git-sdk-x86_64-minimal` contains `bash`, `make`, `gcc` and
  `strip`.
- `artifacts/portable-base/PortableGit-2.56.1.2-64-bit` contains the matching
  reference Git runtime.

The preparation script does not install tools globally or modify the system
`PATH`. For a direct native build, use the prepared trees explicitly.

```powershell
& ./contrib/fastgit/scripts/Prepare-Portable.ps1
& ./contrib/fastgit/scripts/Build-NativeGit.ps1 `
    -SdkRoot ./artifacts/sdk/git-sdk-x86_64-minimal `
    -PortableRoot ./artifacts/portable-base/PortableGit-2.56.1.2-64-bit
```

The native script invokes a non-login SDK shell with `MSYSTEM=UCRT64`,
`FASTGIT=1` and `NO_RUST=1`. Use `-NoStrip` when inspecting the unstripped
build product.

Build a release from a clean commit. Each package carries its source at
`usr/share/fastgit/source.zip`. The same archive is available under
`artifacts/source`. To rebuild unmodified extracted source, pass the
original source ZIP path to `just package`. When changing the sources,
commit them in a Git repository before creating a new release.

The FastGit prefix comes from `VERSION`. For example, a 0.5.15 build
produces these files under `artifacts/dist`:

- `FastGit-0.5.15-Git-2.56.1.2-64-bit.exe`
- `FastGit-0.5.15-Update-Git-2.56.1.2-64-bit.exe`
- `FastGit-0.5.15-PortableGit-2.56.1.2-64-bit.zip`
- `FastGit-0.5.15-SHA256SUMS` with all three hashes

The matching archive in `artifacts/source` is named
`FastGit-0.5.15-Git-2.56.1.2-64-bit-source.zip`. Package filenames do
not change the installed Git identity. The local build is unsigned.

## GitHub release

Tag the commit used for the tested build as `v<version>` and title the
release `FastGit <version> for Windows x64`. From the repository root,
identify the standard installer and compute its SHA-256 digest.

```powershell
$names = & ./contrib/fastgit/scripts/Get-PackageNames.ps1
$tag = "v$($names.Tag)"
Get-FileHash -Algorithm SHA256 -LiteralPath "artifacts/dist/$($names.Installer)" |
    Format-List Path, Hash
```

Attach only `$names.Installer`. It also handles hot updates. Include the
download link, digest, supported upgrade paths and changes since the
previous release in the notes.

Write each paragraph on one source line, including paragraphs in list
items. GitHub renders line breaks inside release paragraphs as `<br>`.
The 76-column limit applies to commit messages. Keep blank lines between
paragraphs and preserve line breaks in code blocks.

After publishing, check the rendered notes for unintended breaks and
verify that the download link and digest match the published installer.

```powershell
gh api -H 'Accept: application/vnd.github.full+json' `
    "repos/jiangxiaoxu/FastGit/releases/tags/$tag" `
    --jq '.body_html, (.assets[] | .browser_download_url, .digest)'
```

## Manual Windows builds

`.github/workflows/main.yml` runs one `windows-2025` x64 job only on
`workflow_dispatch`. Use **Run workflow** in the Actions tab to start it.
Pushes, tags and pull requests do not start builds. There is no schedule.
The job puts the pinned reference Git first on PATH. Native builds use
`DEVELOPER=1`. The NativeAOT publish commands run under this directory's
`global.json` to select the .NET 10 SDK.

The job logs the test volume type. If both ReFS and NTFS are available,
the LFS checkout checks run on both. Only ReFS exercises physical
block sharing. The job keeps the verified installer, updater, ZIP and
SHA-256 list as a workflow artifact for three days. It also verifies
the SHA-256 of the first compatible FastGit release ZIP and uses it
to exercise a live upgrade in a temporary installation.

## Build inputs

The preparation scripts verify pinned downloads before extraction.
Keep these inputs in the corresponding directories for offline builds.

- `artifacts/sdk/git-sdk-x86_64-minimal.tar.gz`, the [UCRT64 SDK][sdk].
- `artifacts/portable-base/PortableGit-2.56.1.2-64-bit.7z.exe`, from
  the matching [Windows release][release].
- `artifacts/lfs`, populated by `scripts/Build-Lfs.ps1`. It verifies
  `go1.27.3.windows-amd64.zip`, `goversioninfo-v1.7.0.zip`,
  `rsrc-v0.10.2.zip` and `git-lfs-vendor-v3.8.1.tar.gz`. The last archive
  and its license ship in `usr/share/fastgit/lfs`. The build applies the
  patches in file name order, then uses local Go tools with the module
  proxy disabled. Use `-Offline` to reject missing inputs.
- `artifacts/gfw-installer`, populated by `scripts/Prepare-Setup.ps1`.
  The [build-extra archive][extra] supplies the Git installer sources,
  resources and Inno Setup 7 compiler. Other inputs include 7zr,
  WinToast, Markdown and the release package list. The setup test also
  caches a pinned copy of innounp here.

[sdk]: https://github.com/git-for-windows/git-sdk-64/releases/tag/ci-artifacts
[release]: https://github.com/git-for-windows/git/releases/tag/v2.56.1.windows.2
[extra]: https://github.com/git-for-windows/build-extra/tree/a648f79df5

The SDK release is rolling. If it changes, review its provenance and update
the archive and compiler hashes together in `scripts/Prepare-Portable.ps1`.
The script does not install tools globally. The native build uses a
non-login SDK shell, UCRT64, `NO_RUST=1` and `FASTGIT=1`. This selects the
C SHA1_DC implementation instead of the optional Rust variant. It checks
the stripped executable's imported DLLs against the stock portable tree.
The root `git.exe` is an unstripped build product. Test the assembled
`cmd/git.exe` to include the normal launcher and portable environment.

## Hot update packaging

`scripts/Build-Update.ps1` checks PE versions and packages the 16 release
files and `ReleaseNotes.html` in a ZIP. It publishes `src/FastGit.Update`
as a NativeAOT executable with the ZIP and its SHA-256 digest embedded,
then runs `--verify`. Inno Setup includes this EXE as a temporary helper.
`setup/HotUpdate.iss` offers it for compatible upgrades and handles
`/HOTUPDATE`. A failed hot update exits without starting full setup.

`Installation.cs` matches the registered FastGit root and Git base.
`UpdatePackage.cs` checks the fixed file list, versions, build fingerprint
and link layout. The installer has a separate `git-core/git.exe` copy,
three hard links to `ucrt64/bin/git.exe` and one to `fastgit-client.dll`.
An installation that explicitly excluded Git LFS keeps that choice.
Matching builds need no replacements. Downgrades and different files
under the same FastGit version are rejected.

`UpdateTransaction.cs` stages changes and keeps hard links to both
generations under `.fastgit-update`. It records `pending` before the
first rename, replaces files individually, publishes `fastgit-daemon.build`
last and updates the registered FastGit version. After verification the
journal becomes a cleanup receipt. Interrupted updates can restore the
previous files and version. Old processes may hold backups until they exit.
See [Hot update](PORTABLE.md#hot-update) for recovery and cleanup.

## Git LFS data paths

`lfs/version.patch` runs the original version command for a single
`version`, `--version` or `-v` argument. Registering the other commands
would probe Git's version. The fallback endpoint finder is initialized
on demand so loading the package does not query the repository or its
remotes. Extra arguments still use the normal command parser.

For those three forms, `GetProcessTimes` supplies the Windows creation
time. The first sample in `main` precedes signal and locale setup.
Monotonic intervals cover setup, `versionCommand` and cleanup. Only a
slow query writes a local event. `TestFastGitVersionTiming` uses synthetic
times to check the threshold, a reversed clock and a busy log file.
`scripts/Measure-LfsVersion.ps1` correlates the event with Trace2 by
child PID and time. See [Diagnostics](PORTABLE.md#diagnostics).

`convert.c` offers `fastgit-file-v1` only to the standard
`git-lfs filter-process` command. Both ends must agree. A clean request
can describe an open ReFS file by its Windows volume serial, 128-bit ID
and length. Git LFS reopens the matching worktree file without writers
and accepts or declines before Git sends any data. It hashes the private
snapshot after cloning. A failed clone rewinds the source and truncates
the temporary file before copying.

For smudge, only a regular checkout in `entry.c` can take a file.
After applying skip, download and extension policies, Git LFS can offer
an object ID and file identity. `compat/win32/fastgit-lfs.c` resolves
the store from Git's own configuration. A mismatch requests the original
stream. An accepted source stays open until the exclusive checkout file
is ready. Git clones aligned ranges of at most 1 GiB and copies the
remainder. Neither direction replays the filter.

`lfs/local-transfer.patch` covers local remotes and reference stores.
For eligible ReFS objects a busy source or failed clone uses a bounded
copy checked against the expected SHA-256 before publication.

## Integration points

- `compat/win32/fastgit.c` calls `SetPriorityClass` at `cmd_main` only
  for a recognized `FASTGIT_PRIORITY` value. `DaemonProcess.cs` uses the
  same mapping for `CreateProcessW` and omits the priority class flag
  by default. With `FASTGIT_AFFINITY=efficiency`, Git
  intersects its current process mask with the lowest efficiency class
  on a single-group heterogeneous system. The daemon inherits that
  mask at process creation. For the standalone CLI, `CpuAffinity.cs`
  applies the same policy before launching child processes.
  `PortablePriority.ps1` checks both real Git binaries during a batch
  request and compares the service report to Windows CPU sets and
  process properties. The small upstream launchers stay unchanged.
- `git.c` calls `compat/win32/fastgit.c` after global options and before
  repository setup. Direct `git-<command>.exe` invocations and builtins
  reached through ordinary Git aliases use the same client. Only
  normalize an alias's exec directory when it belongs to this Git.
  Load the DLL from the running Git distribution. A missing client,
  an unsupported invocation or a nonempty `FASTGIT_BYPASS` leaves Git on
  its original path.
- `builtin/commit.c` sends the final format, untracked mode and header
  options for whole-tree porcelain and short status after option and
  pathspec validation. Other status forms keep the original arguments.
  The private `--internal-status-headers` reader prints a NUL-delimited
  HEAD and Git's porcelain v2 headers. An unborn HEAD or replacement
  refs prevent reuse across ref changes. Publish a combined reply only
  after the final watch check. `builtin/checkout-index.c` decides whether
  to join the writer queue after resolving its index, prefix and
  temporary-file options. The management entry is `git fastgit`.
- `builtin/diff.c` skips the final optional index refresh for the
  packaged service reader. Stock Git can refresh even with
  `--no-optional-locks`, so the standalone backend runs worktree diffs
  against a private index with the original bytes and modification time.
  Both paths keep diffcore's filtering of stat-only changes. For a
  verified worktree-only comparison, `builtin/diff.c` and
  `builtin/diff-files.c` use the same literal stdin list as status.
  Set `use_ce_matched` on the preload pathspec and the separate
  `run_diff_files` pathspec. Never split a diff into several batches.
- `src/FastGit/NativeClient.cs` exports the NativeAOT entry points for
  preparation, execution, writer rechecks and exit notification.
  `fastgit_prepare_v2` distinguishes readers from native writers.
  `fastgit_execute_v5` receives the optional normalized status arguments
  and checks Git's worktree root and default index after setup,
  including linked worktrees and subdirectory writers.
  `Commands/Route.cs` parses the status, diff and untracked listing
  requests on both ends of the pipe. Keep global options and the
  arguments sent to Git in the exact key. A literal status flag belongs
  to the request, never to the daemon environment. `Commands/DiffRequest.cs`
  separates revisions from pathspecs. A worktree diff with a revision
  verifies the commit on a miss. Changes to objects and references
  invalidate exact replies. The separate writer allowlist leaves
  configuration and editors in the foreground process.
- `object-name.c` tries `fastgit_lookup_index_v1` after resolving a single
  index path and stage. `IndexLookup.cs` returns the mode and object ID
  from a current index. A declined probe preserves pending changes and
  leaves the builtin's normal lookup and diagnostics intact. Batch and
  range expressions keep one native index snapshot.
- `Service.cs` manages the per-user, per-distribution worktree service.
  It compares release fingerprints and loaded assembly versions before
  a new active request can execute. This detects an old daemon image
  that first reads the installed fingerprint after a hot update.
  Passive `stats` and `status` requests use the existing `stats --json`
  protocol. The client formats the summary or `--full` report locally.
  For 0.5.6 and 0.5.7 daemons, it uses the named pipe's server PID
  to read `FileVersion` from the running daemon's private executable.
  The service image lives in a content-addressed user cache, leaving the
  portable directory replaceable. `DaemonProcess.cs` launches the service
  without inheriting caller handles. The server checks volume and file
  identities at idle intervals and before handling requests. Native child
  queries bypass the IPC client to prevent re-entry. Packaged readers
  use `FASTGIT_BYPASS=client` so LFS clean can still clone a private
  snapshot when status or an index refresh checks file contents.
  Linked worktrees share the default LFS store. The bundled filter
  uses the same decimal temporary names as stock Git LFS. For renewal,
  `Monitoring/LfsSnapshots.cs` tracks each name in directory notifications
  and each file ID in the USN journal independently. A batch must have
  the same number of complete lifecycles in both streams under the
  original temporary directory. A move to the NTFS deletion area
  requires independent confirmation by file ID. Other moves,
  interrupted checks and object publication still prevent renewal.
  At startup, look back 64 KiB plus page alignment for up to 16
  pending moves out of the verified temporary directory on NTFS.
  Replay the file histories separately and require a live handle
  confirming each move. Match already completed moves by their exact
  records only before the watch starts. Keep only the pending closes,
  leaving the journal cursor and the reusable destination unchanged.
  The first NTFS lookup of `lfs/tmp` can deliver a delayed timestamp
  for `lfs`. Accept one such notification per batch only with the
  original directory IDs and no journal change at the storage root.
  `Commands/StatusDisplay.cs` encodes a small set of display presets.
  The cache key includes the display preset and bounded column width.
  Scoped text can survive an untracked edit when its complete list of
  names still matches. Ordinary tracked changes invalidate this text.
  Configuration paths, the selected Git executable and inputs to
  external commands still have to match. No arbitrary environment
  value is sent over the pipe.
  `Commands/Route.cs` distinguishes settings that block acceleration
  from settings immaterial to a local read at a known worktree root.
  `Service.cs` still includes the latter in the full caller digest.
  Custom clean filters, including LFS extensions, require an exact
  match. A private `-c` or `--literal-pathspecs` can change their output.
  Use the original Git for a refresh that needs a custom filter.
  Read-only status can omit the extra settings when there is no
  configured FSMonitor and no UNTR or FSMN extension.
  `GitlinkStatus.cs` lets a compatible read-only caller use an
  existing status result when all gitlinks are still empty directories.
  Check the identities of the directories and their ancestors, the
  watch and the snapshot age. Only the original environment can build
  this view. An initialized submodule or partial clone still requires it.
- `WorktreeEvents.cs` consumes watch completions, prepares path lookups
  and checks ordinary file metadata in small batches. File content,
  Git commands and index writes stay on the request path. Before using
  a preview, `Index/WorktreeFiles.cs` verifies the current type and
  stamp and batches attributes only for files needing a content check.
  During large baseline reads, `ScanWithNotifications` waits for both
  the worker and Windows completions. The owner rearms the watches
  and joins the worker before interpreting events or reusing buffers.
  Long status scans check for invalidation once a second through a
  separate USN reader. Only the regular drain advances the real cursor.
  A confirmed loss can cancel `TreeScan` before any optional index write.
  A hard capacity limit can stop the scan immediately. A short probe's
  history or time budget can still be retried on the foreground read.
  During content checks, cancellation stops further file reads and
  filters after any synchronous call already in progress has returned.
  After watch activity, `Monitoring/JournalCache.cs` reads one page per
  idle turn, up to four 64 KiB pages. It checks a 2 ms budget before
  issuing each synchronous read. The next drain checks the cursor and
  journal, rereads a final page if more records arrived, and uses the
  normal parser and observers. History checks always read the volume.
  Each fixed local worktree gets the same notification budget,
  including before the first index exists. See the
  [worktree cache](PORTABLE.md#worktree-cache) for fallback sizes.
- `QueryActivity.cs` records per-request counter changes in the daemon.
  `WorktreeEvents.cs` also reports background watch failures.
  `NativeClient.cs` times status in the client and on the native path.
  `ActivityEntry.cs` limits command names and reasons to known values.
  Keep arguments, paths, output and exception text out of these records.
  `ActivityLog.cs` serializes access across processes and bounds storage.
  `Commands/LogCommand.cs` reads the [activity log](PORTABLE.md#activity-logs)
  locally through either management entry point. `Commands/Report.cs`
  aggregates daemon status scans by request, including interrupted ones.
- `WriterHints.cs` reports observed paths to writers. Most writers ask
  before locking. The early-lock builtins below defer that request.
  `fsmonitor.c` uses them only to invalidate native cache entries.
  `unpack-trees.c` rechecks monitored files at risk of replacement.
  Writers check for an existing daemon without starting one. Waiting
  for a busy pipe and exchanging the request share a 50 ms budget.
  A timeout, absent service or missing worktree snapshot requests a
  native FSMonitor recheck. A Git snapshot built with FSCache can miss
  earlier edits through another hard link. Request a recheck unless a
  complete refresh plan provides the dirty paths. `builtin/add.c` limits
  the extra checks to Git's parsed pathspec. Explicit FSMonitor flag
  edits bypass hints.
  `sequencer.c` rechecks after an external command or a todo editor.
  Exit notifications cover success and conflicts.
  Background prefetch checks the published file and never
  runs a Git command, hook or filter.
- `builtin/stash.c` preloads the working tree in parallel for
  `stash create` when the staged check is clean and FSMonitor is off.
  This includes the rollback snapshot for a two-parent merge. With
  FSMonitor active, autostash checks the disk before its hard reset.
  A merge also requests that check for rollback when the parent saw
  invalidations. The child cannot rely on in-memory flag changes.
  Stash also rechecks partially staged paths in its temporary index.
  A push without writer hints invalidates the monitor bitmap before
  collecting changes. A file and directory replacement can require a
  third parent even without `-u`. The protected reset in `reset.c`
  verifies saved contents before treating them as tracked in memory.
  `stash apply --index` computes its staged result on a private copy.
  Temporary indexes do not rotate the repository's split index base.
- `unpack-trees.c` checks for leftover files before an aggressive
  three-way worktree update hands a directory replacement to
  `git-merge-one-file`. The helper also protects incoming paths that
  appeared during the merge. All three packages ship the generated helper
  from this checkout alongside the built Git executable.
- `merge --abort` lets `builtin/reset.c` check incoming-only conflicts
  before discarding their stages. `builtin/merge.c` retains the autostash
  ref until the reset succeeds. Ordinary reset keeps its own cleanup.
- `IndexChanges.cs` reconciles a published index against the last
  observed snapshot. `Index/GitIndex.cs` verifies the complete encoding
  and rotates retired buffers. In the fork, a private read-only v2
  status request limits the worktree comparison to candidate paths.
  `wt-status.c` still compares the entire index to HEAD. The standalone
  backend uses a separate cached diff when refs change. Git interprets
  ordinary file conflicts across stages 1, 2 and 3.
- For a stat refresh in all mode without FSMonitor, `Index/IndexWriter.cs`
  checks the old index mtime on the same handles used to compare its
  bytes. `Index/UntrackedCache.cs` walks the directory records and three
  EWAH bitmaps from `dir.c`. It keeps UNTR intact only when advancing the
  index time cannot mask a racy directory or ignore file. `Refresh.ps1`
  checks both reuse and a same-second addition against native Git.
- `Monitoring/PathProbe.cs` checks the directory entry and path type
  before accepting a deletion caused by a file and directory swap.
  `StatusRecords.cs` records replacement directories so a move can
  invalidate the cached children even without per-file events.
  A stage-zero symlink can participate in scoped status. Git checks
  its target text. The daemon only refreshes stat data for regular
  files. Gitlinks still need a full submodule check.
- `Monitoring/GitMetadata.cs` classifies Git inputs for invalidation
  and renewal. `Monitoring/Observation.cs` maps duplicate notifications
  from the common directory back to the linked worktree's private
  directory. Configured paths such as `diff.orderFile` take priority
  over the standard Git names. `RepositoryLayout.cs` matches these
  inputs through other drive letters and checks ancestor replacements.
  At the `.git` root, a scratch file can explain a journal batch only
  if the notified names account for all the affected child IDs.
- `Monitoring/JournalFence.cs` follows deletion chains to surviving
  parents. `Monitoring/Observation.cs` matches directory notifications
  for each parent, including short-lived entries created and removed
  in the same batch. Unprivileged records omit names, so a foreground
  read must relist the entire affected untracked scope. A tracked or
  unresolved parent can require a new baseline. Writer hints stay
  conservative.
  A ReFS unlink can report only a file link change until the last
  reader closes. A file written through a vanished alias can still
  have a tracked name in another directory. Discard worktree views
  on file link changes inside the tree even when the watch reports
  a sibling edit. Without USN, retain only index listings across
  ReFS requests.
  `Monitoring/OutsideDirectories.cs` remembers parent IDs outside
  the worktree across continuous reads. Process directory moves
  before parent lookups, even for writes earlier in the batch.
  Keep child ID and hard link checks on every read.
- `Monitoring/IgnoredDirectories.cs` remembers directories excluded
  by Git before any leaf pruning. Ordinary status can discount a
  confirmed data write when the root, rules and index still match.
  `Monitoring/ImportedDirectories.cs` requires verified child IDs and
  a matching directory addition before allowing a scoped relist.
  Real watch overflow or incomplete journal coverage still invalidates
  the snapshot.
- `Index/TreeScan.cs` reads batches of `FILE_ID_EXTD_DIR_INFO` and
  checks individual tracked files through `Index/StatScan.cs`.
  Directory metadata alone can be stale after hard-link edits.
  For a tracked-only scan, verify the volume and 128-bit root ID before
  using [GetFileInformationByName](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-getfileinformationbyname)
  to collect IDs and stat in one lookup. Use the original attribute
  check if the information class is unavailable. Worktree diff needs
  file ID tracking to cache a reply or limit the comparison to the
  verified plan. Include pending stat-only changes in that plan.
  Check index eligibility before the walk and stop either scan when
  the candidate count exceeds `max(512, ceil(index entries / 100))`
  or the baseline becomes invalid. Ordinary incremental edits use the
  same limit. On ReFS, use up to four workers for stat and directory
  scans. With more than 4096 entries, skip a second scan solely for
  optional stat updates. Group content checks by at most 512 paths and
  64 MiB of worktree data. Larger files run alone. Standalone clients
  also split to fit the Windows command line. Read the worktree column
  of porcelain v2 with renames disabled. The bundled Git reads the paths
  from stdin and uses `--internal-worktree-only` to skip the global
  staged comparison for these batches.
  `Monitoring/TrackedFileIds.cs` uses journal child IDs to add checks
  even when a write was reported through another name or parent.
  For up to 4096 entries, Git computes status and a separate pass
  collects only tracked IDs from directory records. It does not stat
  file contents or descend into untracked trees. After 1024 directory
  pages or an enumeration error, look up the tracked names directly.
  Neither index listings nor independent untracked listings need this
  pass. On each drain, account for in-tree writes and old rename IDs
  against the opened files before coalescing the notifications.
  If a notification preceded a journal write, a lone, unambiguous
  data write can still enter normal reconciliation. Require a single
  tracked name and verify both file and parent IDs on disk.
  `Monitoring/WorktreeLinks.cs` verifies the full list of hard links
  and their identities before ordinary status rechecks the affected
  names. A link outside the worktree still requires a new baseline.
  Unknown IDs cannot prove that a path is clean.
- `Index/UntrackedDirectories.cs` enumerates candidate subtrees under
  a byte budget. Git checks the ignore rules in bounded batches. A
  partial enumeration never proves a subtree empty. Uncertain roots
  go to Git. `Commands/UntrackedPaths.cs` folds an all-files listing
  only at verified index boundaries. Directory replacements and
  submodules can require separate views.
- `Repository.cs` waits for a quiet final check before caching new
  formatted output. If notifications arrive during a read, it can
  retain the watch and reconcile ordinary paths or compare against
  HEAD again on a bounded retry. Object changes alone can require longer
  abbreviations in raw diffs and status output. Invalidate those replies
  separately from the tracked worktree records. Losing a loose object
  or a pack also invalidates the records. Recheck the staged comparison
  on a possible in-place rewrite. When the repository
  has `objects/info/alternates`, the service cannot watch all object
  stores and does not cache exact replies.
  For a bundled index transition, `--internal-worktree-paths=<bytes>`
  reads NUL-terminated literal UTF-8 paths on stdin. Resolve each name
  and its directory prefix separately in the sorted index. Use the
  in-memory `CE_MATCHED` flags only for the worktree comparison.
  The service keeps up to 131,072 pending paths between requests.
  Large USN batches index up to 65,536 parent IDs and retain up to
  262,144 write records. Missing evidence still invalidates the view.
  An index replacement can change the untracked set even if the old
  bytes are restored. Index changes during the query, monitoring gaps
  and ambiguous filter inputs can require a new baseline. A second
  change during the retry normally sends the query to Git. For an
  untracked removal, status can recheck a bounded listing against a
  known view. Newly formatted Git output cannot use this shortcut.
- `read-cache.c` can reserve a whole v2 or v3 entry in the hash buffer.
  `sha1dc_git.c` prefers the accelerated collision-detecting SHA-1
  backend for eligible builtins. Explicit backend selection still wins.
  Neither change turns off checksums.
- `VERSION` supplies the internal version to Make and MSBuild.
  `help.c` appends it to the Git version shown to users.
- `scripts/Build-Setup.ps1` generates the release file list and defaults.
  `scripts/Customize-Setup.ps1` checks and edits a temporary copy of
  the upstream template. `setup/Product.iss` supplies the wizard titles,
  publisher and executable metadata while retaining the Git upgrade ID.
  `setup/ProcessPage.iss` connects its installer
  and uninstaller controls to `setup/Processes.iss`. The daemon's stop
  event is scoped to the installation and PID. The native FSMonitor
  client checks the server process before sending a quit packet.
- `Repository.cs` owns snapshots. Read-only Git status uses
  `Git.StatusOptions` to disable FSMonitor and the untracked cache.
  A different `core.fscache` override cannot use a Git baseline to
  narrow a pathspec. Keep `Git.DiskOptions` for content checks, index
  writes and independent verification. The file watcher and optional
  USN journal invalidate stale data.
  After a gap, only pure index listings can cross a watch reset. Check
  the worktree, repository layout, configuration, rule signatures and
  complete index bytes, even for `index.skipHash`. Never carry a worktree
  view or refresh plan across the gap. A listing can also defer ordinary
  tracked edits until the next content query. A late edit during an
  index-only listing can also wait for that query. A gap or change
  to the index or layout still requires a retry.
  For a name-only query, match a pure data write to one ordinary
  single-link file by ID and path. Keep the edit pending for status,
  diff and writers. A delayed notification for that path must pass
  the same identity checks with no new worktree record. Never use
  this proof for rules, nested Git metadata or a changed set of names.
  Record standard configuration paths before reading the options.
  If Git discovers another source, confirm the parsed values after
  recording its version. Match writes to these IDs even under an
  unrelated journal parent.
  `Commands/WorktreeListing.cs` can run just `ls-files --others` on a miss.
  Keep Git's ordering and duplicate records for mixed listings.
  `--modified` must consume deferred edits before checking the cache.
  `Commands/PathQuery.cs` accepts command-line paths for `check-ignore`
  and `check-attr --cached`. Leave streaming stdin with the builtin.
  For both status and listings, the bundled Git reports the identity,
  change time and path of each exclude file from its open handle.
  Include SHA-256 of the original file bytes before Git appends a
  newline, including the digest of an empty file.
  Each reader gets a private 128 KiB mapping. An incomplete or oversized
  reply cannot certify a view. Merge every `check-ignore` reader too.
  If all candidates are ignored, no later traversal reads those rules.
  The standalone backend checks a bounded set of directories before
  running stock Git. `Monitoring/IgnoreInputs.cs` matches file IDs before
  filtering journal parents, including links created after a cache hit.
  A write through an external alias may name the original parent in
  USN. Keep the index watch only if a single known rule explains the
  entire unmatched batch and both file and parent IDs still match.
  Outside journal coverage, check both identity and contents on disk.
  ReFS can give successive writes the same change time. Limit each
  additional rule survey to 4 MiB.
  A linked ignore file or an external gitdir can change without a
  notification. Check even invalid gitfiles and empty listings.
  Discard an unverified view before retrying a concurrent edit or
  serving another request. Retain results only if the final drain
  confirms that their inputs stayed unchanged.
  `Monitoring/Observation.cs` bounds watcher-only snapshots to 30 seconds.
  `Monitoring/JournalFence.cs` keeps 128 parent IDs inline. More parents,
  more than four journal pages or a retry after ReFS error 87 share a
  12 ms budget from the start of the drain. A retry must find a
  directory deletion for the missing ID in a continuous suffix.
  Before retrying, `Monitoring/TransientDirectory.cs` can verify up to
  64 ReFS directories ending in `HARD_LINK_CHANGE | CLOSE` together.
  A missing creation record permits one lookback of 512 KiB plus page
  alignment. Check surviving parents and the nearest existing parent
  of each input, including missing config includes. A newly created
  replacement must not conceal a change to a configured path.
  `Monitoring/NtfsDeletes.cs` checks a denied rename destination
  against the child file's normalized path, identity, link count,
  delete disposition and last USN on one handle. A long scan can
  remember the result for that exact move. Only the regular drain
  consumes the final close. A successful drain can retain one verified
  destination per watch. An already closed file needs an adjacent rename
  pair, its final delete and an external source. Replay up to four more
  pages from the verified move and check for identity conflicts through
  the lookup suffix. Neither an inference nor a scan probe can establish
  a new destination. No replay advances the live cursor or calls observers.
  `Monitoring/DeferredDeletes.cs` can verify 128 ReFS closes under at most
  64 distinct parents. It checks new unlink records against the entire
  prefix of up to four pages, then checks subsequent pages for conflicts.
  Before the first layout query, `Monitoring/InitialUnlinks.cs` obtains
  candidate Git directory IDs on ReFS. Limit the subsequent history
  check to 128 KiB plus page alignment, four pages, 12 ms and up to
  16 pending unlinks directly under those directories.
  Require zero links, delete pending, matching file and parent IDs and
  an exact USN on one handle. The final close still needs a full replay
  and the directory identity confirmed by Git.
  With a continuous journal it checks for renewal after five minutes.
  Ordinary edits can renew with the same index identity, rule digests
  and HEAD. FSMonitor cookies under Git metadata are ignored.
  `Monitoring/PrefetchBatch.cs` recognizes prefetch notifications within
  one drain. They can keep the snapshot eligible for renewal.
  A prefetch ref update still requests a new comparison against HEAD.
  Unexplained USN parents can still prevent renewal.
  `RepositoryLayout` also checks the file ID and `FILE_BASIC_INFO.ChangeTime`
  of existing configuration and rule files. A write through a hard link
  can report only the alias, even for inputs in a watched Git directory.
  A renewal reads up to 4 MiB of rule files in total. Unknown filters,
  larger inputs or an unconfirmed HEAD require a new baseline.
  Uncertain or unsupported operations fall back to Git. A request that
  might have published an index write is never replayed after a lost reply.
- `tempfile.c` registers the lifetime of a new `index.lock` with
  `compat/win32/fastgit.c`. Two non-inherited Windows events identify
  participating Git processes and active index directories by volume and
  file ID. A bypassed Git also advertises ownership without loading the
  client. The directory marker survives a closed descriptor or a hook
  replacing the lock file, until publication, rollback or process exit.
  A hook editing `index.lock` holds its own marker for `index.lock.lock`.
  No new marker files or persistent directory handles are needed.
- `Index/IndexLock.cs` records possible owners at the first observation
  of a stable candidate. CIM distinguishes participating clients and
  their launchers from older Git processes. A direct `cat-file --batch`
  reader is harmless. Unclassified processes already running can block
  recovery. The query returns process metadata without command lines.
  Recheck the exact candidate through an exclusive handle before
  renaming it to a backup.
  A nonrecursive watch on the index directory wakes the client after
  changes. The client still checks the file on a timer and continues
  polling if the watch is lost.
- `Index/IndexQueue.cs` orders ordinary `add`, `stage`, `rm`, `mv` and
  index-updating `checkout-index` in the client, even on a cold worktree.
  The index directory's volume
  and file ID identify a session-local queue. A short mutex protects
  two shared counters. Each live ticket holds its own event. Waiters
  recheck the head after a signal or a timeout to skip exited clients.
  No queue state is stored in the worktree.
  `fastgit_lock_index_v1` calls Git's exclusive create synchronously.
  Only the head waits for the lock or retries an early `EEXIST`. Both
  waits share the queue timeout. Release the ticket on acquisition.
  Then call `fastgit_recheck()` just before the index read, after any
  pathspec input. `add` reads that input while holding the lock and
  `rm` reads it before joining the queue. Never retry a write after
  Git has read its index. Interactive add keeps the preflight check
  without a ticket.
- `Index/IndexWriter.cs` writes verified stat changes without changing
  staged object IDs. `Monitoring/IndexPublication.cs` matches the lock
  and rename sequence across the validation and publication drains.
  Only a verified self-write can replace the expected index identity
  for renewal. It leaves the existing deadline and blockers intact.

## Validation

Use the matching stock Git first on the test process's PATH. After
`just prepare`, run these commands from the checkout root.

```powershell
$stock = "$PWD\artifacts\portable-base\PortableGit-2.56.1.2-64-bit"
$env:Path = "$stock\cmd;$env:Path"
just test
just test-publish
just test-lfs
just test-portable
just test-setup
just test-hot-update
just benchmark D:\Repos\Example 30
just benchmark-writes 20000 3
```

The first two tests exercise the development and published backends in
isolated repositories. The packaged suite checks the Git entry point
against the official build, including binary streams, lock contention,
metadata refreshes and aliases. `ClientReuse.ps1` rotates the first
client among shells, IDEs and Codex, including Chinese UTF-8 locales.
The `SubmoduleReuse.ps1` cases cover empty and initialized submodules.
`StatusOptions.ps1` compares public options, combinations, reference
changes and a batched stat refresh. `PortableIndex.ps1` separates the
global staged comparison from worktree-only filter checks.
`PortableIndexLookup.ps1` checks single-object lookups against Git.
`PathQueries.ps1` covers rule changes and per-path diagnostics.
`CommitDiff.ps1` covers SHA-1 and SHA-256 comparisons, object loss and
replacement, pathspecs and stat-only refreshes.
`WorktreeDiff.ps1` checks the narrowed comparison with Trace2 and
edits made through a hard link outside the worktree.
`Listings.ps1` checks independent untracked reads. Its optional
`-Overflow` run stresses the metadata watch in a linked worktree.
The packaged run also alternates launchers and checks a change to
`HOME\bin`. `WarmStatus.ps1` checks mode changes, staged files, renames,
racy timestamps, large edit batches, deleted directories, hard links and
interrupted scans. `IndexRenewal.ps1` checks publication evidence in main
and linked worktrees.

`DeferredNtfsDeletes.ps1` covers pending and closed unlinks, LFS files
held across startup, worktree changes and a same-timestamp external
exclude replacement. `DeferredDeletes.ps1` checks ReFS late closes across
multiple pages and the file limit. It also holds an enumeration open
during removal of several sibling directories. Run the portable tests
with a temporary directory on each file system.

`PortableLogs.ps1` checks event selection, fallback correlation, lock
timeouts and redaction. It verifies that logs remain readable after
shutdown and that clearing one worktree leaves linked worktrees intact.
`PortableLockScope.ps1` checks recovery while a different repository
has a commit waiting in a hook. It also checks alternate indexes,
hook replacements, a long-lived stock reader, an interrupted commit
and FIFO order across timeouts and forced exits.
`PortableIndexQueue.ps1` exercises nested writes in a post-index hook,
delayed pathspec input, linked worktrees and readers during contention.
`PortableWriter.ps1` covers edits while `add` and `rm` wait for stdin.

The suite exercises LFS through a local bare remote. `PortableUpgrade.ps1`
checks daemon turnover after file replacement in a disposable ZIP
extraction. Lifecycle tests cover lazy initialization, linked
worktrees, nonstandard inherited handles, directory replacement,
deletion and automatic shutdown. Index tests check complete bytes
against the bypass path, staged and unstaged changes,
external index replacement and writer behavior with a frozen FSMonitor.
Writer route and sequencer tests cover subdirectories, temporary
configuration, alternate indexes, interactive and apply-based rebase,
local pull, am, partial staging, autostash, conflict recovery,
cherry-pick and revert.

`just test-lfs` runs Go protocol, snapshot and local transfer tests.
`PortableLfs.ps1` and `PortableLfsCow.ps1` also verify the packaged
command. Set the test process's `TEMP` and `TMP` to a ReFS directory
for physical checks. `LfsCowBlocks.cs` flushes dense fixtures and uses
retrieval pointers to compare allocated clusters and distinct file IDs.
NTFS exercises the normal stream and content checks. Run Git's
`t0021-conversion.sh` when changing the packet protocol.

Run the Git test harness against the packaged command for native stash
changes. Set `GIT_TEST_INSTALLED` to the extracted `cmd` directory and
use a short, isolated `TEST_OUTPUT_DIRECTORY` in the SDK shell. Cover
`t2500-untracked-overwriting.sh`, `t3420-rebase-autostash.sh`,
`t3903-stash.sh`, `t3904-stash-patch.sh` and
`t3905-stash-include-untracked.sh`. These exercise both replacement
directions, concurrent edits during a clean filter, path selections,
unrelated staged changes and index extensions.

For directory replacements in the resolve strategy, run
`t1004-read-tree-m-u-wf.sh`, `t1012-read-tree-df.sh`, `t6060-merge-index.sh`,
`t6415-merge-dir-to-symlink.sh`, `t7605-merge-resolve.sh` and
`t7611-merge-abort.sh`. Check that the installed exec path resolves the
packaged helper. The portable tests also call `git merge-one-file` directly.

`just test-setup` verifies all three checksums and extracts the real
installer with innounp. It compares the embedded and standalone updaters,
other executable files, DLLs, notices and sources, checks the compiled
script for Explorer commands and runs the extracted Git. Unregistered
Inno test programs exercise the process controls and hot update routing,
including cancellation, elevation and failure handling. The release
installer itself uses Git's registered application identity. A custom
`/DIR` alone cannot isolate an upgrade from an existing installation.
Use a disposable Windows VM for a full install and uninstall walkthrough.

`just test-hot-update` checks the updater's embedded payload against
`artifacts/managed/update/payload.zip`. A NativeAOT test executable runs
the update code with simulated registration in a temporary installation.
It checks unregistered directories, same-version retries, altered files
and broken links. For a live upgrade, pass the absolute path to a verified
older FastGit portable ZIP on the same Git base. The test reconstructs
the installed layout, keeps Git commands running and checks rollback,
interruption, recovery, daemon replacement and cleanup. Check all nine
supported upgrade paths for 0.5.15.

```powershell
just test-hot-update D:\Releases\FastGit-0.5.6-PortableGit-2.56.1.2-64-bit.zip
just test-hot-update D:\Releases\FastGit-0.5.7-PortableGit-2.56.1.2-64-bit.zip
just test-hot-update D:\Releases\FastGit-0.5.8-PortableGit-2.56.1.2-64-bit.zip
just test-hot-update D:\Releases\FastGit-0.5.9-PortableGit-2.56.1.2-64-bit.zip
just test-hot-update D:\Releases\FastGit-0.5.10-PortableGit-2.56.1.2-64-bit.zip
just test-hot-update D:\Releases\FastGit-0.5.11-PortableGit-2.56.1.2-64-bit.zip
just test-hot-update D:\Releases\FastGit-0.5.12-PortableGit-2.56.1.2-64-bit.zip
just test-hot-update D:\Releases\FastGit-0.5.13-PortableGit-2.56.1.2-64-bit.zip
just test-hot-update D:\Releases\FastGit-0.5.14-PortableGit-2.56.1.2-64-bit.zip
```

The benchmark compares the portable and stock Git launchers. It reads
the index before and after, separates cold and warm queries, records
stdout, stderr and exit codes, and compares status to a second reference
with Git's filesystem caches disabled. Stop that worktree's service when
finished if you no longer need it.

For a longer comparison on a working repository, reserve the build's
portable copy for the run. From the fork root, for example, run
`just observe D:\Repos\LargeWorktree 10 60 5`. This samples read-only
`status` ten times, waits 60 seconds between rounds and compares every
fifth round and the last round with uncached stock Git. A full check
can run LFS filters and take as long as a disk scan. Both clients
disable optional index writes.

`benchmarks/Observe.ps1` brackets the stock result with two FastGit
queries. It records exit codes and output digests, flags native fallbacks
and changing results as inconclusive and rechecks a stable difference
before reporting a mismatch. The run fails on an error, a confirmed
mismatch or no comparable samples. It refuses to reuse a daemon for
this portable and worktree, and stops its own daemon on exit. The JSON
report goes under `contrib/fastgit/artifacts` by default. Use the
script's `-Output` option to select a new path outside the measured
worktree.

`just benchmark-writes` creates a temporary repository for `add`, `commit`,
`checkout`, a fast-forward and a two-parent merge. It times each write
and the next two read-only status requests separately, checking outputs
and the final commit. The native group sets `FASTGIT_BYPASS=1`. The warm
group can use the daemon. For zero-checksum indexes pass `-SkipHash`
to `benchmarks/Writers.ps1` with `-Root <portable directory>`.

## Updating the fork

For each compatible FastGit release, bump `VERSION` and rebuild with
`just package`. Test the update from the previous release before shipping.
Keep the file list in `Build-Setup.ps1`, the count in `Build-Update.ps1`,
the entries and aliases in `UpdatePackage.cs` and the fingerprint order
in `Package-Portable.ps1` in sync. Check that changes to Git LFS or the
client and daemon protocol remain compatible with running processes.
Require full setup for a new Git base or incompatible layout. Update
the base and minimum FastGit versions in `Installation.cs` and
`setup/HotUpdate.iss` together. Repin the upgrade fixture in
`.github/workflows/main.yml` when the oldest supported build changes.

Fetch the next Git for Windows release tag from `upstream`. Merge it on
a development branch, resolve changes around the entry points above,
and refresh the matching PortableGit URL, digests, build version and
archive names. Review changes to the installer template, process APIs
and file list before repinning their digests. Verify all three packages and
the original Git test scripts before distributing. Preserve the stock
launchers and LFS protocol tests when updating those components.
