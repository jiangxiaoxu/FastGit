# Building Git for Windows with FastGit

This fork starts at the
[Git for Windows v2.56.1.windows.2 tag](https://github.com/git-for-windows/git/tree/v2.56.1.windows.2),
commit `730154c22e58a84361cf27e1c3a7fdfaee756f69`. Git LFS is rebuilt
from the matching 3.8.1 source with the patches in `lfs/`. See
[PORTABLE.md](PORTABLE.md) for installation, updates and diagnostics.

## Build

Use Windows x64, PowerShell 7.2+, [just](https://just.systems/) 1.59,
a .NET 10 SDK and the Visual Studio C++ desktop toolchain with a Windows SDK for
NativeAOT. Run this command at the Git fork root.

```powershell
just package
```

`just package` builds one installer for full setup and
[hot updates](#hot-update-packaging). It prepares the SDK, builds Git,
the accelerator and Git LFS, then runs `scripts/Build-Setup.ps1`.
The installer is `artifacts/dist/<version>/FastGit-<version>-Git-2.56.1.2-64-bit.exe`.
The build reads the FastGit version from `VERSION` and prints the
installer's SHA-256 digest. Local builds are unsigned.

`scripts/Build-Runtime.ps1` assembles the files directly. Tests and
benchmarks reuse the local tree at
`artifacts/runtime/FastGit-<version>-PortableGit-2.56.1.2-64-bit`.
Choose [validation checks](#validation) for the code you changed.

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

Build a release from a clean commit. The installer includes the source at
`usr/share/fastgit/source.zip`. To rebuild unmodified extracted source, pass the
original source ZIP path to `just package`. When changing the sources,
commit them in a Git repository before creating a new release.

## GitHub release

Tag the commit used for the release build as `v<version>` and title the
release `FastGit <version> for Windows x64`. From the repository root,
identify the standard installer and compute its SHA-256 digest.

```powershell
$names = & ./contrib/fastgit/scripts/Get-PackageNames.ps1
$tag = "v$($names.Tag)"
$installer = "artifacts/dist/$($names.Tag)/$($names.Installer)"
Get-FileHash -Algorithm SHA256 -LiteralPath $installer |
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
block sharing. The job keeps the verified installer as a workflow
artifact for three days.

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
  WinToast, Markdown and the release package list.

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
After committing a replacement, the updater signals only older FastGit
daemons for this installation. It waits once for the group and warns
if any remain. This step cannot roll back the update.
See [Hot update](PORTABLE.md#hot-update) for recovery and cleanup.

For an optional [ReFS journal reader](#refs-index-replacements), use
`/HOTUPDATE /FASTGITUSN` with a registered machine installation.
After the Git transaction succeeds, even on a matching build, the
updater copies the verified daemon payload from the embedded ZIP to
`FastGit\USN\<SHA256>\fastgit-usn.exe` under the system's 64-bit
Program Files folder. `UsnImage.cs` checks the owners, access rules
and image digest before the updater publishes `FastGitUsnSHA256` in
the machine's Git uninstall key. Subsequent machine hot updates
maintain a registered reader. Failure here leaves Git updated and
returns an error for an explicit request or a warning for maintenance.
Run the installer as administrator with `/REMOVEFASTGITUSN` alone to
withdraw registration before cleaning up verified images. Neither
operation changes the [user setting](PORTABLE.md#optional-refs-usn-helper).

## ReFS whole-file copies

`copy_file_fd` accepts a regular source and a freshly created exclusive
destination at offset zero. `copy_file` uses it for normal file copies,
including the object files that a local clone needs to copy. The
existing hard-link checks, handling of alternates, permissions and
timestamps remain in Git. The private index in `builtin/stash.c` uses
the same entry point before applying the staged patch. Open-ended
streams, pipes and arbitrary offsets still use `copy_fd`.

On Windows, `compat/win32/fastgit-copy.c` checks for a source of at
least 64 KiB on ReFS. It reopens the same source object while denying
writes and checks its size again. Both files must be on one volume
with matching integrity settings. The shared extent copier handles
sparse sources and attempts ranges of up to 64 MiB. After a partial
clone the ordinary copy path trims the preallocated suffix, positions
both descriptors after the verified prefix and copies the remainder
while the source is still pinned. Other platforms keep the stream copy.

`FASTGIT_COW=0` disables this optimization for ordinary files.
`FASTGIT_LFS_COW` controls LFS independently. See the
[Windows guide](PORTABLE.md#ordinary-file-copies-on-refs).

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

`lfs/discovered-worktree.patch` uses the working directory returned by
`git rev-parse --show-toplevel` during checkout, pull and filter startup.
Successful discovery rules out a bare repository, saving two extra Git
processes. A change in the current directory or repository environment
restores the usual check when Git LFS reads `.lfsconfig`. Bare
repositories, failed discovery and supplied roots retain the probes.

`convert.c` offers `fastgit-file-v1` only to the standard
`git-lfs filter-process` command. Both ends must agree. A clean request
can describe any nonempty ReFS file by its Windows volume serial,
128-bit ID and length. Git LFS reopens the matching worktree file
without writers and accepts or declines before Git sends any data.
It checks small inputs for existing pointers and preserves their bytes.
For new content it hashes the private snapshot after cloning. A failed
clone rewinds the source and truncates the temporary file before copying.

`lfs/verified-snapshot.patch` can keep the hashed snapshot open across
publication. Its digest applies only if the published file ID matches.
An existing object needs its own SHA-256 check before clean emits a
new pointer, unless the service confirms a prior verification.

For a whole-file mapping in `diff_populate_filespec`, Git offers the
open descriptor to the required LFS filter. The offer must match the
mapped length. If the filter declines, Git sends the original mapping.
For plain LFS attributes and a confirmed default store,
`diff_fill_oid_info` can hash the resulting pointer for the patch
header and avoid a second clean. Reuse requires the same file ID,
an unbroken read-handle oplock and a local object of the expected
length. Ambiguous inputs such as an existing pointer go back to the
filter. `GIT_TRACE` reports `fastgit-lfs: diff reused` on a hit.

`lfs/verified-clean.patch` lets a later clean reuse a SHA-256 through
the worktree service. For ReFS files of at least 1 MiB, `diff` and
`status` can send `fastgit-preview=1` to register the source before
taking a snapshot. A cold preview shares a 250 ms wait budget across
service startup, connection and reply. A direct `add` only queries a
running service. The service observes up to 4,096 source paths per
worktree for up to three minutes. Each diff can independently observe
up to 4,096 files, including smaller ones.

`fastgit_lfs_clean_v2` exchanges a 104-byte record containing both
file IDs, the length, a ticket and the SHA-256. Cross-command reuse
requires continuous read-handle oplocks on the source and the stored
object on the same volume. Several sources can share one object
observation. Git LFS opens the object without write sharing and checks
the result again with the service. A break, replacement or failed
check forces a normal clean. `GIT_TRACE` reports `fastgit-lfs: clean cached`
on publication and `fastgit-lfs: clean reused` with
`fastgit-lfs: media reused` when both checks pass.

For smudge, a caller creating an exclusive regular file can take an
open source. This covers ordinary checkout, `checkout-index --temp`
for merge tools, patch application in `apply.c` and temporary blobs for
external diffs in `diff.c`. The latter two use `write_worktree_file`
in `entry.c`. Each caller still creates and closes its destination.

For a regular worktree checkout without a temporary file or path
prefix, Git adds `fastgit-checkout=1` to `fastgit-destination=1`.
Only these requests can override `GIT_LFS_SKIP_SMUDGE`. Git LFS checks
that the worktree and effective store share a fixed ReFS volume, using
the nearest existing parent for a new store. An explicit `--skip` or
LFS extensions preserve the usual behavior. Both immediate and delayed
smudge still apply fetch filters and download missing objects.

After applying skip, download and extension policies, Git LFS can
offer an object ID and file identity. `compat/win32/fastgit-lfs.c`
resolves the store from Git's own configuration. A mismatch requests
the original stream. Git clones ranges of at most 64 MiB, tries to
include the final partial cluster and copies any remaining bytes.
Neither direction replays the filter.

`lfs/media-size.patch` requires a zero size exactly when the OID
identifies the empty object. On a size mismatch, Git LFS checks the
local object's SHA-256 before replacing it. A valid object stays in
the store and the bad pointer triggers an error. A download can still
replace a truncated object.

`lfs/local-transfer.patch` covers local remotes and reference stores.
For eligible ReFS objects a busy source or failed clone uses a bounded
copy checked against the expected SHA-256 before publication.

### Git checkout batches

`checkout`, `switch`, `restore`, `reset --hard` (including `worktree add`)
and the checkout in `clone` share the queue in
`compat/win32/fastgit-checkout.c`. It requires `core.protectNTFS` and
an existing LFS object directory on the worktree's ReFS volume.

`convert.c` offers `fastgit-local-v1` alongside `fastgit-file-v1` and
`delay`, even if a clean starts the filter before a branch switch.
Git LFS checks that its store matches Git's default under the common
directory. An explicit `GIT_COMMON_DIR`, an ambiguous `commondir` or
a different store disables direct reads. So do an explicit `--skip`,
fetch include or exclude rules, custom storage, extensions, remote
autodetection, large file warnings and a nonempty `GIT_LFS_PROGRESS`.

On the first smudge attempt Git can resolve a canonical three-line
pointer to a nonempty local object. It checks the size and reads from
the same handle without write sharing. Other pointers, missing or busy
objects, size mismatches and delayed retries go through Git LFS.
After applying its filters, Git LFS can still offer an object for the
same queue. Git verifies the file identity before queuing the handle.

Git checks directories and opens local sources in index order, even
on the first checkout. A failed lookup goes to Git LFS before Git
advances to the next destination. Up to eight workers create files
exclusively and write them with at most six simultaneous block clones.
Git drains pending writes before handling a case alias, a parent or
child of a pending path, a different filter or a non-regular entry.
Git updates the index in queue order using metadata collected after
close. In `GIT_TRACE`, `fastgit-lfs: worktree` separates direct reads
(`local`) from accepted filter offers (`offered`). Both count toward
the flush interval.
Use a physical extent check to measure actual sharing at EOF.

### Git LFS checkout and pull

`lfs/sparse-checkout.patch` asks Git to resolve a relative
`GIT_INDEX_FILE` before changing directories. Only the internal
`ls-files` scan overrides `GIT_LITERAL_PATHSPECS` for its attribute
pathspec. It omits `skip-worktree` entries and nonzero stages before
pointer lookup or download, with either a full or a sparse index.
Explicit conflict exports use a separate stage lookup. Public
`ls-files` output and `git lfs fetch` are unchanged.

`lfs/parallel-checkout.patch` keeps Git LFS's path selection and
download queue. `git lfs checkout` uses local objects only. For
`git lfs pull`, both the scanner and the download watcher can queue
files. Eight workers share six block clone slots. The coordinator
handles fallback, progress and index refresh in submission order.
Scan, write and index errors propagate to the command's exit status.
A skipped checkout for missing local content remains nonfatal.
`GIT_TRACE` reports local writes, fallbacks and successful flushes in
`fastgit-lfs: checkout`.

`lfs/pointer-base.patch` gives the private checkout and pull scanner
one slot across the primary packs. It retains the previous blob only
if it is under 1,024 bytes, starts with the LFS v1 header and matches
its Git object ID. Only an `OFS_DELTA` referencing that exact offset in
the same open pack can reuse it. Git LFS still parses the pointer.
Strict FIPS mode skips this optimization for SHA-1 packs.

Before expanding a pointer, both the serial and parallel paths verify
the size and SHA-256 on the same open object they read, excluding
writers throughout. For objects of at least 1 MiB, parallel readers
can share a check in progress if the volume and file ID, OID and size
all match. The result expires before the first handle closes.
`lfs/media-verify.patch` reports `fastgit-lfs: media verified` and the
byte count after a full check here or during clean. Readers sharing
that check report `fastgit-lfs: media reused`. Ordinary Git checkout
still relies on size for local hits.

`lfs/fast-checkout-file.patch` opens a writable, single-link pointer
without sharing writes or deletes. It checks the pointer's object ID
and size before writing in place. Ineligible paths return to Git LFS
before any write. If a copy fails after cloning, the worker attempts
to restore the pointer and reports the error without replaying checkout.

Git LFS requests the private `ls-files` scan with `FASTGIT_LFS_SPARSE=1`
and `FASTGIT_LFS_INDEX=2`. The first NUL-terminated record is
`fastgit-lfs-index-v2 <target>`. The 64-digit SHA-256 digest covers
the absolute worktree, Git directory, common directory and index
paths, plus the index parent directory's volume and file ID.
Git records this target before reading the index and checks it again
before emitting the header. A hook can change the directory during
the read.
Only a filesystem that lacks `FileIdInfo` can use a separately tagged
legacy ID. Lock ownership still requires the full ID.
Git LFS passes the target once per batch to
`git update-index --fastgit-lfs-index-v2=<target>`. A Git that cannot
read these records rejects the option before consuming stdin. A stock
scan without a header keeps the ordinary newline-separated path protocol.
Incompatible private headers and legacy private writes fail explicitly.

Under the index lock, Git verifies the target before reading the first
record. Each NUL-terminated record contains the original mode, Git blob
ID and path in `--cacheinfo` format. Git rejects a missing, unmerged
or skipped entry and any change to the selected mode or blob. Staging
an unrelated file can replace the index without invalidating the batch.

With the standard filter, same-volume storage and no `GIT_LFS_PROGRESS`
log, `lfs/index-proof.patch` can hold each file and publish
its file identity, size and LFS OID in a shared ring keyed by record
number. For payloads below 1 KiB, Git LFS checks the source for a nested
pointer first. Nested pointers, noncanonical pointers and files of at
least 4 GiB with `lfs.largefilewarning` enabled keep the normal clean
filter.

`compat/win32/fastgit-lfs-index.c` checks the live Git LFS process,
record sequence, file identity, size, attributes and indexed pointer.
A match lets Git reuse the pointer blob ID without rereading and
hashing the expanded file. Missing, expired or mismatched records
use the normal refresh.
Trace2 reports `lfs/index_lines`, `lfs/index_verified` and `lfs/index_bytes`.

For this exact command at the worktree root, Git can defer the full
refresh until it has read all of stdin. This avoids scanning pointers
while Git LFS is replacing them. It requires a locked index, a valid
handoff from the running `git-lfs.exe` and `core.ignoreStat=false`.

### ReFS volume flushes

Git and Git LFS skip volume flushes by default. Both require an explicit
true value for `FASTGIT_LFS_FLUSH` (for example, `1`) before opening a
volume handle or requesting elevation. The queue still drains at each
4,800-file boundary.

When enabled, `fastgit-flush.c` or `lfs/volume-flush.patch` tries to open
the fixed ReFS volume for `FlushFileBuffers` after 4,800 successful batch
writes. On access denial it can request elevation once for the
`fastgit-daemon.exe --flush-volume` helper.
`VolumeFlush.cs` checks the volume GUID and type, handles flush requests
and exits on stop, parent exit or idle timeout. See
[Batch writes and volume flushes](PORTABLE.md#batch-writes-and-volume-flushes)
for the flush schedule and controls.

Both Git and Git LFS wait for each flush before starting the next batch.
After 30 seconds without a reply, the caller retracts an unclaimed
request and disables further flushes. If the helper already took the
request, the caller waits for completion or helper exit.
The [scheduling tests](docs/Validation.md#2026-12-19-refs-卷刷新保留同步方案)
explain why flushes are synchronous. The
[volume tests](docs/Validation.md#2026-12-21-refs-整卷刷新改为显式开启)
show how flushing affects other applications on the same volume.

## Integration points

### Process startup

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
- `git.c` calls `fastgit_prepare` after parsing global options. Direct
  `git-<command>.exe` invocations reach the same preparation code.
  `compat/win32/fastgit.c` loads `ucrt64/bin/fastgit-client.dll` from
  the running Git distribution. A missing client, a pending update or
  a nonempty `FASTGIT_BYPASS` leaves the data cache disabled.
- `src/FastGit/NativeClient.cs` exports `fastgit_prepare_v3`. Only
  `git fastgit` management and candidate writers pass arguments to
  this entry point. Readers initialize it with an empty argument list.
  Git parses the command, resolves revisions and pathspecs, runs filters,
  formats output and performs any index writes in the usual builtin.
  On a cache miss the same process continues the operation.
- The standalone `fastgit.exe` recognizes `self` management syntax.
  `Git.Forward` passes ordinary arguments directly to the selected
  `git.exe` with the caller's working directory and streams. A stock
  Git has no native cache hooks. Use the assembled distribution to
  exercise the integration.

### Cache protocol

`Service.cs` scopes the `fastgit-v3-` named pipe to the Windows user,
installation and worktree path and identity. It compares the installed
build fingerprint and loaded assembly version before serving cache data.
An older pipe family can coexist during an update. The new client uses
the installer's stop event to retire the previous service.
`DaemonProcess.cs` launches a private copy without inheriting handles.
The service owns the watches and data for one worktree. It can start
a restricted [rebuild helper](#background-rebuilds) in the bundled
Git. It receives no user command line and stores no formatted output.

`read-cache.c` binds the index version to the file descriptor Git mapped.
`fastgit_index_digest_v1` hashes the complete mapping with SHA-256, even
for `index.skipHash`. `IndexChanges.cs` matches the file identity, times,
size, entry count, object ID width and digest against the service's
index. On replacement it carries forward clean bits only for unchanged
entries. A temporary index read failure blocks reuse and cancels pending
fills. The service keeps watching the worktree and rereads the index
before serving data again. Split and sparse indexes bypass this cache.

Keep the x64 layouts in `compat/win32/fastgit.c`, `NativeCache.cs` and
`CacheProtocol.cs` in sync. The index version occupies 88 bytes and the
DLL reply occupies 64 bytes. Pipe requests start with a 32-byte header
and a 32-byte build digest. `RebuildRead` adds the expected 64-bit job
ID after the digest. Reject a mismatched build before reading this
prefix. Tracked probes bind it to the original rebuild. A listing
probe sends zero and requests its own ticket.

The service sets up the trigger's observation before listening for
the next request. For `RebuildRead`, `TrackedRefresh`, `TrackedCheckpoint`
and `ListingCheckpoint`, `OpenIdlePipe` makes one `CreateFileW` call.
It checks the pipe owner's SID against the caller's token owner.
A busy pipe ends the attempt. Once connected, use the 50 ms probe
budget. A valid listing reply larger than 128 KiB gets the ordinary
transfer timeout for the payload.

1. `fastgit_cache_begin_v7` requests data by repository layout, index
   version, kind and key. The high 16 bits of `kind` carry a command ID
   for diagnostics, progress transfers and prompt eligibility. Bit `0x100`
   identifies the helper at the DLL boundary.
   Bit `0x200` permits a parallel preload to try a read-only progress
   query. Bit `0x400` offers observations from an unscoped parallel
   preload. With this offer, bit `0x800` (`FASTGIT_LOCAL_FSCACHE`)
   tells the DLL that this reader uses FSCache. The DLL strips the
   flag before encoding the request. The helper plan and shared stat
   key remain unchanged. On the pipe, tracked requests carry the
   transfer nonce in reserved bytes 12 through 27 and the command ID
   in byte 31.
   Byte 30 can be 1 only on a live foreground tracked Begin for command
   IDs 1 through 5. It allows the service to check whether this caller
   can request [USN access](#refs-index-replacements). Initial frames
   and probes keep it zero. Strip all three fields before using the key.
   The reply includes the worktree volume serial from the identity
   used to select the pipe. Git checks tracked file
   IDs against that volume. A hit can include dirty paths. Even a miss
   can return a ticket for publishing new evidence. The DLL returns
   1 for a usable reply, 2 for a hit requesting a foreground sample,
   3 for a rebuild trigger, 4 for a reader joining the rebuild, 0 for an
   unavailable cache, -1 for a rebuild bypass, -2 for a helper's
   index-only reply and -3 for a rebuild encountered after an earlier
   ticket. Results 3 and 4 provide an observation gate. Of these two,
   only 4 can also carry an initial bitmap. A gate alone grants no hit.
   Only tracked and directory hits can set the reply's `Sample`
   flag (mask 4).
2. Git does the remaining work locally. `fastgit_cache_publish_v5`
   borrows Git's buffers for one synchronous call. A final pipe
   publication sends a 192-byte little-endian record after the header
   and build digest. Keep `struct fastgit_fill` in `fastgit.h` aligned
   with `FillTiming` in `CacheProtocol.cs`. The first 56 bytes hold two
   64-bit durations and ten 32-bit fields for mode, flags and counts.
   Four more 32-bit fields describe the directory query, fallback and
   UNTR node counts. Five 64-bit durations cover preparation, UNTR
   verification, walk hooks, encoding and UNTR encoding. Bytes 112–127
   hold two 32-bit counters for unused predictions and copied UNTR nodes,
   plus a 64-bit prefetch duration. Fourteen 32-bit fields starting at
   offset 128 describe prefetch and shared listing coverage, losses
   and the first stage at which a watch prevented work or reuse. The
   final 32-bit counters at offsets 184 and 188 record forced rereads
   of prefetched and shared pages respectively. Send `UINT32_MAX` for
   a reread count above `INT_MAX` to omit it from the activity log.
   All durations use nanoseconds. `Service.BuildDigest` includes the
   record size and `progress-v2+recheck-v1+refresh-v3+checkpoint-v1+listings-v1+usn-v1`.
   The service reads the record only after matching the build.
   Tracked workers use `ReusedChecks` at offset 36 for omitted direct
   checks or extra FSCache verifications, depending on the mode.
   A positive count prevents an empty result from being treated as
   a complete cold scan. No counter can certify an entry.
   `CacheFills.cs` binds each ticket to the calling
   PID and records intervening file IDs and paths, including changes
   drained by another request.
   `Repository.cs` checks the watch and index again before accepting
   data. A rejected fill leaves the builtin's result intact. A return
   of -1 from Publish also marks a rebuild during the command.
   The trigger and contributing readers can stage their final stat
   records locally with their own nonces. Intermediate batches use
   `TrackedCheckpoint`. Only a separate `Listings` ticket (kind 5, empty
   key) can submit `ListingCheckpoint` during a rebuild.
3. Release every successful Begin with `fastgit_cache_release`, which
   calls `fastgit_cache_free_v1` for the block at offset 16. The pointer
   at offset 48 can refer to a separate recheck bitmap. Git frees it
   with the same export even on a bypass. The gate pointer at offset
   56 belongs to the DLL. Its first three 32-bit words hold the state,
   progress counter and peer indicator.

If a tracked Begin discovers a monitoring gap, `WorktreeEvents.cs` can
return the positions it revoked by verified file ID during that journal
read. Require the original root and layout, the same complete version
of the default index on the worktree volume and the triggering PID. The
`Rebuilding` pipe reply keeps its job tag and carries no ticket or hit.
The optional bitmap has one bit per physical entry, zero padding and a
4 MiB limit. It grants no reuse, publication or write permission.

When Begin returns -1, -3 or 3, a reader bound to that index can copy the
marked names before freeing the bitmap. A write through another hard
link can leave the first directory listing stale even after close.
For a listed regular file with the exact parent and leaf spelling,
`fscache.c` uses the result of `mingw_lstat` only if it also finds a
regular file. A failed lookup leaves Git's original result intact.

The [foreground timer](PORTABLE.md#follow-a-rebuild) starts in `wmain`
just after `trace2_initialize_clock` and stops in `common_exit` before
Trace2's exit event. Compare `elapsedMs` with `1000 * t_abs` on the
same Git process's Trace2 exit event. Only foreground processes that
called Begin install the hook. Writer probes alone do not install it.
To link a sample to the rebuild current when the reply was issued,
`ForegroundSamples.Tag` packs a 64-bit rebuild ID, a 32-bit trigger
PID and two 16-bit codes for the trigger and phase into 16 bytes.
Only sampled hits and rebuild refusals carry this tag immediately
after the reply header. A reader skipping the pipe checks the job
in shared memory against the readiness signal instead.

`fastgit_command_activity_v5` takes a command label and a 288-byte
record. The first 48 bytes hold three 64-bit nanosecond durations and
six 32-bit command counters. A negative count means unobserved. The
192-byte `fastgit_fill` describes the longest directory query by client
time. Bytes 240–255 hold elapsed preload nanoseconds, a 32-bit mask
of preload routes (1 for direct checks, 2 for FSCache) and
the number of scans given fewer threads. Preload timing is present
when the preload stat count is present, including a measured zero.

Bytes 256–271 hold 64-bit main thread CPU time and elapsed time in
Git's synchronous directory open warnings, both in nanoseconds.
`UINT64_MAX` means unavailable. The final four 32-bit fields hold the
warning count, tracked hits from refresh probes and the parsed
`diff-files` pathspec count and flags. Without a directory query,
`diff-files` can still report `pathspecItems` and `pathspecKind`.
These fields identify neither individual paths nor the matcher used.
The client posts a sample to one of 256 slots in `.samples-v5`
without waiting for the daemon or writing a file.
`ForegroundSamples.cs` validates the records and hands them to
the 128-event activity queue. Neither the samples nor the rebuild IDs
can authorize reuse.

The [activity log](PORTABLE.md#activity-logs) splits one ticket at
a time. The server's monotonic clock measures the time from ticket
issue to completion, including validation after receiving both buffers.
The native client uses local differences from `getnanotime()` between
the return from Begin and entry to Publish. The difference between the
two intervals before validation includes transport and scheduling.
The service rounds cumulative boundaries to hundredths of a millisecond
before subtracting them. Invalid measurements leave the split absent.
[Directory stages](PORTABLE.md#inspect-directory-queries) use separate
presence flags and round to thousandths of a millisecond. The walk uses
`git_ns`. UNTR verification falls inside preparation and UNTR encoding
inside encoding.

For FSCache preload, charge the extra identity checks on the last
worker to finish to FastGit. Adding every worker would count parallel
time more than once. Direct verification replaces the entire preload.
For serial refresh and listings, the client times individual miss
checks. For directories, it excludes prefetch, restoration, rule
capture, subtree reuse, extra UNTR reads and record encoding from
Git's walk. A nested directory lookup also charges its accelerator
work to the outer listing. These are elapsed phases in this build.
They cannot measure how long another executable would have taken.

Tracked fills use 20-byte records with an index position and file ID.
A zero ID revokes a clean bit. If the revocations take less space as a
bitmap or the records exceed 64 MiB, Git can send all revocations in
the extra field and reserve the records for positive checks. The bitmap
uses the same positions as the reply. It fits in 4 MiB because each
supported index entry needs at least 64 bytes in a file under 2 GiB.
The service checks both fields together before changing any clean bit.

Directory fills use up to 64 MiB for the walk and 4 MiB for rule
evidence. Optional subtree checks use the space left after required
records. If the combined rules would exceed 16 MiB, the service first
reclaims rules used only by evicted views. It retires dependent tickets
before dropping their evidence. If space still runs out, it declines
the new fill. Conflicting versions invalidate all directory views.

### Background rebuilds

On a cold start the first reader can pass a tracked or index seed
`Begin` frame of up to 16 KiB in the child process's `FASTGIT_INITIAL_READ` environment
variable. The service checks the endpoint, build and worktree before
queuing a rebuild. The frame supplies no cache data. If the private
image is missing, the bundled daemon's `__prepare` entry creates and
verifies it. Otherwise the client checks the existing private image
against the build manifest. The private copy runs `__serve` and checks
the installed executable against the manifest. Duplicated handles
keep the local `.ready` event and sample mapping alive across startup
even if Git exits before the pipe opens.

The `.ready` event stays unsignaled during startup and the single
pending or active rebuild for this worktree. Clients can skip the pipe.
Parallel preload can ask for tracked matches. Eligible directory walks
can request raw listings. Neither request grants a normal publication
ticket. The service rejects unrelated publications, writer hints and
LFS clean and lookup requests. Index lock coordination stays in effect.

For an automatic rebuild the service waits for the triggering process
to exit before starting the helper. At startup it checks the process
creation time against the request time to avoid waiting on a reused PID.
For an index-only listing the daemon reads and validates the index
itself, without a helper or worktree scan. For tracked data it sends the 32-byte
key to `git.exe --fastgit-rebuild` on stdin. A monitoring gap
can reuse the last tracked key. An explicit `cache rebuild` cancels
earlier work, clears the cache and queues the helper directly.
A single zero byte tells Git to derive the stat key
from repository settings and parse `status.showUntrackedFiles`. The
helper runs at background priority with at most four preload threads.
It skips command dispatch, optional locks, lazy fetches and index
writes. The trigger and helper each have three minutes to exit.

The service owns the verified data. For each producer it tracks
changes since issuing that producer's ticket. It checks the root,
watches, journal, layout, index and stat key, and filters affected
paths and file IDs. A later frame cannot replace unrelated matches or
revive a revoked ticket. The service remembers the union of positions
lent to each producer only to exclude them from its positive records.
A zero ID can still revoke a match.

`TrackedHandoff.cs` provides one pagefile-backed mapping per foreground
producer. The trigger uses `FastGit.preload-v3` with a fresh nonce,
rebuild ID and owner PID. A contributing reader uses `supplement-v2`
with the endpoint, rebuild ID, client PID and request nonce. Only the
service can arm a gate, after establishing monitoring and issuing a
ticket for the same-volume index. Git starts work without waiting.
A worker must observe the armed state before collecting matches.
Discard prior path checks. FSCache listings supply candidate IDs only.
Before sharing a match, verify the same file ID, a single link and
Git's stat comparison from the observed root.

After joining its workers, Git can stage one final frame. Allow 20
bytes per index entry for stat matches, capped at 64 MiB. A trigger
that checks only tracked files can include complete FSCache listings
for the original index. In that case allow 128 bytes per index entry
under the same cap, giving stat matches priority. The service can
claim a stat frame on notification. It waits for trigger exit to
import a frame eligible for listings. [Directory prefetch](#native-cache-users)
uses a separate ticket.

Trace2 `tracked/handoff`, `tracked/handoff_listings` and
`tracked/handoff_listing_bytes` describe what the trigger staged.
`tracked/supplement` describes another reader's final transfer.
Compare with [rebuild events](PORTABLE.md#follow-a-rebuild) for
service-side validation.

Foreground parallel preload and directory prefetch use a session-local
event named by the worktree volume. When the helper detects a reader,
its direct and FSCache preload threads share one I/O slot per helper.
They size the next batch from their processing rate and release the
slot before reporting progress. Absence of a reader restores parallel
operation. The event is advisory. Its lifetime ends when the last handle
closes. Trace2 `scan/rebuild_yield=1` means a helper acknowledged the
shared interval. Several concurrent readers can see one acknowledgment.

For overlapping foreground scans or overlapping helpers,
`compat/win32/fastgit-volume.c` shares a 16 KiB page-file mapping per
session, account and worktree volume. Each scan claims extra worker
slots without waiting. When two other foreground scans are active,
the budget can reduce the worker count for a direct reader joining a
tracked rebuild or for an already reduced speculative prefetch.
FSCache preload retains Git's usual worker count. Other foreground
file checks and full directory passes keep their requested parallelism.
The same rule applies to helpers competing with other helpers. Keep at
least two workers and half the requested parallelism for a parallel
scan. The budget is advisory and set at the start of each scan.
Foreground and helper slots are separate so a yielding helper does not also
reduce that reader's budget. A scan's event disappears on exit, even
after an interruption. Reclaim stale slots by comparing the full
ticket. No cache data or permission to reuse it travels this way.
The service just keeps the mapping open between Git processes.

The same mapping holds recent cost samples. Each metric has its own
table. Worktree and workload tags distinguish directory passes and
preload densities. An estimate needs two samples within a factor of
two. Average with ties rounded toward the new sample, restart on an
outlier and discard estimates after five minutes. A collision or an
unavailable mapping can lose a hint. Preload timing excludes observed
contention. A single worker can observe other reservations but does
not take extra slots.

The service reads `FASTGIT_IDLE_TIMEOUT_MS` once at startup. A positive
32-bit integer sets the cache eviction deadline. Any explicit value
disables automatic process retirement. With the variable unset,
`TemporaryService.cs` can retire an automatically started service after
five idle minutes for a worktree strictly below a configured `TMP`,
`TEMP` or `TMPDIR` directory. Exclude volume roots, the user's home and
its ancestors as temporary directories. An explicit start or rebuild,
or an observed index larger than 64 entries, keeps the process resident.

Stats requests do not extend this retirement deadline. Check for an
active rebuild, pending transfers and arriving clients before exit.
Recheck the index identity and count. If the cached version no longer
matches, only reparse a local `.git/index` up to 64 KiB. An inconclusive
check defers retirement. A connection that wins the accept cancellation
race gets served. A retiring process keeps a `.retiring` event through
log shutdown and release of the service mutex. Slow connections to
an existing service recheck liveness within the original timeout.

The helper resolves relative paths against `FASTGIT_REBUILD_ROOT`
while its Windows current directory stays in the system directory.
Before sending input, the service tries to acquire a read-handle (RH)
oplock on the root. On an RH-to-read break requiring acknowledgment,
`ReadLease.cs` requests worker termination before closing the handle,
independently of the pipe loop. Edits that break the oplock to None
do not cancel the scan. The service checks the root ID and change time
at completion, even if the oplock was unavailable.

`RebuildBegin` requires a matching helper PID, repository layout and
hash width. A tracked request also needs matching stat settings. Only
the ticket owner can publish. A successful cold scan can report zero
clean entries. When tracked reuse is unavailable, an explicit index-only
reply can still allow a separate directory request on NTFS. The helper
derives directory keys from its own walk settings and ignore inputs.

During a cold preload each helper thread can send completed ranges at
intervals of 16K to 128K entries. With at least 16K entries and no
initial bitmap, threads can compete to send one additional nonempty
frame after checking their first 1,024 positions. Regular checkpoints
stay aligned. When another thread is sending a batch, the next
attempt can include the previous range up to the same 128K limit.
Starting the helper leaves verified entries available to readers.
The helper uses its own ticket and sends positive matches to
`fastgit_cache_progress_v1` in `RebuildProgress` frames of up to 4 MiB.
The service rechecks the helper PID, ticket, monitoring and index.
Batches neither authorize a directory handoff nor increment
`trackedPublishes`.

A ticket's first checkpoint starts a cursor over the change history.
It accumulates file IDs and a bitmap of revoked index positions.
Two offsets cover independent additions to the last file and path lists.
Later batches and the final publication remain subject to the full
observation window. No probe extends it. `CacheFills.cs` budgets
256 MiB across borrowed masks and per-ticket change summaries.
It can discard a summary and reconstruct the changes from the
shared history at publication. Losing required history retires the
ticket. An index change retires foreground tickets after the service
has processed any eligible tracked batch already being published.

After a foreground reader adds verified entries, an FSCache worker or
a direct worker without a directory walk can receive the current bitmap
with its next successful nonempty checkpoint. Contributions before
that checkpoint share one reply. A second bitmap requires a later
contribution whose net gain, at 20 bytes per new match, covers the
bitmap size. The service checks the live job, PID, ticket and index
each time. An ordinary acknowledgement has no body.

Each bitmap has one bit per index entry and zero padding. Allow at most
two per job and 4 MiB in total. The worker atomically replaces the hint
without combining snapshots and keeps both separate from the initial
bitmap until all threads join. No extra foreground request is needed.
For an unstarted check, use the physical index position even in
a compact queue. Retain checks for initial hits that need revocation,
ambiguous spellings, racy timestamps and explicit notifications.
Direct workers can skip an outstanding lookup. FSCache workers still
run Git's `lstat` and warm the parent listing. After Git matches the
entry they can omit only the extra by-name verification of the file ID,
link count and stat data. The hint itself publishes no record and sets
no Git or FSMonitor bit. Later changes can withdraw the reader's proof.

A parallel reader can try `RebuildRead` on an idle pipe. An unscoped
`status`, `diff`, `diff-index` or `diff-files` can offer to contribute
before the first verified match. The service accepts up to eight
concurrent transfers in addition to the trigger. A reader can retry
a missed offer at a preload batch boundary for the same endpoint, job
and nonce. The trigger keeps its own gate. A scoped reader can
borrow a bitmap without an offer. A borrowed bitmap has no ordinary
publication ticket. Keep Git's pathspec, timestamp and FSMonitor checks
and the first metadata lookup per parent when a status walk needs
FSCache. Git performs all unverified work locally.

For a tracked publication on the monitored volume, read and validate
the replacement index before accepting the batch. Apply the batch and
its revocations at their original positions, then let
`TrackedCache.Transition` carry over only entries with identical
persisted fields. Never apply an old bitmap directly to a new index.

A private helper can finish checking untouched positions across a
same-volume replacement if the journal is continuous, its ticket is
still valid and the index delta proves that no paths moved between
slots. Add every changed slot to the helper's exclusion mask, including
changes that a later update reverses. Preserve its full change history.
Disable further hints, directory publication and empty-baseline reuse
from that worker. A change in path layout retires the scan.
At job completion, retire the helper's tickets and
the job's mappings. After failure or cancellation validate surviving
data against the current worktree and index.
A monitoring gap, root change or explicit invalidation revokes the
observation, including outstanding transfers. A failed probe alone
does not cancel the full publication.

### Native cache users

- `compat/win32/fastgit-preload.c` shares verified stat matches across
  `status`, worktree comparisons in `diff`, `diff-files` and `diff-index`,
  `ls-files -m`, `ls-files -d` and eligible `update-index --refresh` calls.
  `Index/TrackedCache.cs` stores a bitmap by index position and Git's
  stat settings. A clean bit requires a regular file with one link,
  a file ID and a successful Git stat comparison. Supported Windows
  versions can return stat data, link count and the full file ID
  in one worktree-relative lookup. Racy timestamps, explicit FSMonitor
  notifications and possible 8.3 directory aliases require fresh checks.
  `update-index --really-refresh` keeps Git's native preload because
  the set of entries marked up to date affects `CE_VALID` handling.
- After a partial hit, an unscoped foreground read with parallel
  preload, FSCache enabled and Git FSMonitor disabled can compare
  direct verification of the remaining files with enumeration of
  their parents. Require a twofold estimated advantage for enumeration.
  The cold estimates charge 8 microseconds per file or 128 per parent
  run, with a floor of 64 nanoseconds per physical index entry for
  enumeration. These estimates never decide whether an entry is clean.
  Git can use the listings locally. Verify the first candidate per
  parent and recheck any prior bits that may require revocation.
  Spare workers check more candidates until the last worker finishes.
  Only independently verified matches can be published. If two
  comparable enumerations leave more than half the candidates awaiting
  verification and the next queue differs from their estimate by at
  most 1/16 of its size, try one direct pass to complete the checks.
- Whole-tree readers can exchange verified data during parallel
  preload with `core.ignoreCase=true`. Outside a rebuild this requires
  FSCache, worktree-relative lookups and at least 16,384 pending checks.
  A shared counter signals progress. On a direct scan, the second
  reader can traverse each worker's range in reverse. During a rebuild
  each participating reader uses its own gate. The trigger scans forward
  and later direct readers start from the other end of their ranges.
  An FSCache reader with no initial hits can also start at the far
  end of each range. First check for directory prefixes that could
  collide in FSCache's case-insensitive lookup. Keep Git's forward
  order for an ambiguous range.
- A later FSCache reader joining a rebuild with no usable initial
  hits can still borrow matches during preload. It collects no file IDs
  for the service and does no extra by-name verification. If the service
  arms its gate, an empty final frame releases the slot. The trigger
  and readers with initial hits can use spare workers to verify candidates.
  With a peer present, a spare thread on the trigger can verify a
  prefix already scanned by another thread. Only one verifier can
  claim a range at a time. The last scanning thread ends this work.
- Each preload coordinator can try up to eight refreshes while joining
  workers. Space attempts by one eighth of the scan, rounded up to
  at least 64 positions. Count the direct queue or the full index for
  FSCache. An FSCache reader joining without initial hits can first
  retry after this interval or 4,096 positions, whichever comes first.
  If its gate is still pending, attempts 1, 3 and 5 can try an idle
  pipe even before the first progress signal. Other attempts check
  `.tracked` first. An attempt can count even if no pipe opens.
  Once that reader joins, space further probes by one eighth of the
  remaining work, with a minimum of 64 positions. Each probe still
  requires a new progress notification and counts toward the same cap.
- With a peer present, offer the first batch after a quarter of the
  refresh interval, capped at 1,024 positions. Count only positions
  whose results the worker can no longer change. For subsequent offers
  cap the interval at 131,072 positions. Measure both intervals from
  the work completed when the previous call returned. For spare FSCache
  verification, defer batches with fewer than
  `min(256, stride / 4)` matches to the final transfer, where `stride`
  is the refresh interval.
  `fastgit_cache_checkpoint_v1` sends at most 131,072 independent
  matches per `TrackedCheckpoint`. A large scan can send more than
  eight batches. Check each against changes since ticket issue.
- A notification alone grants no hit.
  `fastgit_cache_refresh_v3` requests a current bitmap through
  `TrackedRefresh` or retries `RebuildRead` for a pending gate.
  Retire the previous bitmap on a newer notification or gate revocation.
  Each reply replaces the last, even when all bits are zero. Keep the
  initial snapshot separate for revocations and keep all buffers alive
  until the workers join. A worker can skip only an eligible check it
  has yet to start. A missed probe leaves the work with Git.
  `cacheBeginMs` includes refresh probes and `cachePublishMs` includes
  checkpoints. Both can overlap preload.
- An unscoped `status` that shows untracked files and omits ignored
  files can request a directory walk after the tracked rebuild. With
  FSCache and threaded preload enabled and Git FSMonitor disabled,
  the helper can use Git's worker loop in `preload-index.c`.
  FSCache asks for `FileIdExtdDirectoryInformation` to obtain file IDs
  with each listing. Git merges the workers' caches for the rest of
  the command. Directory listings lack link counts. Before publishing
  a match, a worker checks the volume, file ID and single link with a
  separate lookup and repeats Git's stat comparison. Only foreground
  threads keep the last parent handle between lookups. The first byte
  of the tracked key is 2. The ninth identifies preload requests.
  With `core.ignoreCase=false`, the tenth keeps exact FSCache results
  separate from case-insensitive Win32 lookups. If FSCache is enabled
  without an exact-name preload in this mode, Git checks files locally.
  The eleventh byte selects no directory walk, normal or all. The
  twelfth marks direct Win32 lookups with `core.ignoreCase=true` and
  FSCache disabled. Windows can open a non-ASCII case variant or a
  short alias that Git does not find in the directory listing.
  `TrackedCache` marks those matches in a separate bitmap on demand.
  The next FSCache request revokes only those positions, including
  paths outside the current pathspec. They never narrow writer checks.
  The service clears bytes nine, eleven and twelve to form the shared
  stat key. Each outstanding ticket keeps its own source information.
- For multiple literal pathspecs, eligible `diff-files` and
  `ls-files -v --stage -z` queries search the sorted index for exact
  names and directory ranges. A bitmap preserves the index order and
  stages when ranges overlap. Require at least two nonempty patterns,
  each with only `literal` magic. Mixed pathspecs and modes requiring
  per-pattern match information use Git's normal matcher.
- `diff-files` builds this read-only bitmap before Begin on a bound,
  unchanged full index. The direct queue uses it to select entries.
  Git's native preload workers can also use it when a monitoring gap
  prevents tracked reuse or the reader borrows verified entries.
  `run_diff_files` can reuse it for the same query, index, entry array
  and count. The bitmap selects names only. Every selected entry still
  needs Git's usual checks or an independent clean match. Sparse
  checkout and `--full-diff` keep the normal matcher.
- `dir.c` and `compat/win32/fastgit-dir.c` store Git's sorted untracked
  and ignored names, nested repository decisions and directory checks
  for `status` and `ls-files`. Git keys the walk by its flags, prefix,
  parsed pathspec and exclude inputs, including the global rules and
  `-X` files it reads on each invocation. For `.gitignore` files read
  during traversal, `Monitoring/IgnoreInputs.cs` tracks identity,
  change time and a digest of the original bytes. Whole-tree walks and
  scoped normal or all-file walks can reuse unaffected subtrees.
  The latter allow plain, literal and glob patterns with `top`, `icase`
  or `exclude` magic. The ordered patterns must match the view key.
  Git must select the same subtree spelling and have evidence of the
  previous traversal even for an empty subtree. Only a query without
  `icase` or `exclude` can skip a whole clean common prefix after
  changes elsewhere. Git checks the record format and rechecks
  nested repositories before reuse.
- Whole-tree and scoped `status --ignored=matching` can restore a clean
  subtree from both sorted name arrays. A previously ignored directory can
  open up after an index change. Revisit it, and require an ordinary
  descendant or an explicit walk record before reusing other
  subtrees. Inside a recursive call whose return value determines
  whether Git folds a directory, keep the whole traversal native.
  Do not record an empty result from that part of the walk.
- With an active UNTR extension, only a `status` holding the optional
  index lock with Git's write policy enabled can consume changes from
  the forced-update view. Git saves path-bound UNTR node digests in
  depth-first order and compares them in the same order. A misplaced
  child triggers a lookup table for matching shifted nodes by full
  digest. Uncertain timestamps and unverified children still require
  a fresh check. After a root-only walk, Git can copy the verified
  child digests when every recursive child was reused in the same
  order and no ignore-rule or monitor invalidation intervened.
  It always recomputes the root record.
  A new UNTR root must be filled even on a directory hit. An unscoped
  read-only status may send a second 32-byte key to borrow a clean
  writable view. A borrowed reply has no publication ticket. In
  `-uall` mode Git expands any folders collapsed by a normal walk.
- After a full or partial FSCache preload, the helper appends its 16-byte ticket
  to the directory keys. `Preloads.cs` keeps up to 128 independent
  handoffs for three minutes from ticket issue. Only the same process
  can use its ticket once, after successful publication in the same
  index generation. A worktree change, rule or stat setting change,
  unavailable index or monitoring reset revokes pending handoffs.
  With a valid handoff, the helper fills the directory view from its
  own FSCache and valid UNTR nodes. Without a directory ticket the
  helper skips the walk. With a native preload, Git checks UNTR against
  the parent listing and reopens the root and directories with uncertain
  timestamps. Foreground fallback keeps these checks inside its own
  walk and skips stale FSMonitor data. The helper also checks the local
  case setting before using UNTR leaves.
- On ReFS an automatic rebuild with a valid preload handoff can keep
  complete listings from its own FSCache enumeration. For a cold,
  unscoped, read-only `status -uall` walk, require at least 512 native
  UNTR leaf hits and more hits than half the directory visits. Replace
  the walk's optional page stream only if preload supplies at least
  512 pages and more than twice as many as the walk. Allow 128 bytes
  per index entry within the 64 MiB frame and 256 MiB expanded limit.
  Preserve the exact result. Never construct missing pages from UNTR.
  Later readers still check each `RAW1` page against their own index
  and watches.
- In Git's directory loop, use the UNTR child the iterator has already
  selected. A physical listing still looks up or creates the child.
  With the name hash initialized and the index expanded, a directory
  needs a file lookup only when collecting killed paths. These two
  shortcuts also apply when the FastGit service is bypassed.
- For an eligible empty UNTR leaf, complete the visit in the parent
  loop. Reuse the index classification only when Git just identified
  this physical entry as a tracked directory. An instruction to recurse
  alone is insufficient. Keep the same spelling, time, rule and
  observation checks and record the visit for index writeback.
- On NTFS a cold, read-only `status -uall` can prefetch intermediate
  directories while leaving the empty leaves to Git. The root must
  pass Git's own stat and ignore checks first. This route requires an
  expanded index, no FSMonitor, no pathspec, no preload, and no
  exact or shared listing reply. Use valid UNTR groups with at least
  two empty children to predict work. Get the actual paths from clean
  index entries and use the existing monitored FSCache pool for at
  least 512 predictions. Even the smallest group covers multiple
  leaves, so a qualifying batch requests four workers, subject to the
  shared volume budget. A later rule can still prune a prediction.
  Record preparation separately from the walk, including when
  scheduling follows the root rule check.
- Broad walks opt in to raw listings with the high bit of the directory
  key. Exact views and compatible clean alternates take precedence.
  In a publication a `RAW1` envelope carries the exact record length
  and the raw payload length. A listing-only reply is a miss for the
  exact walk. A single stream can use the separate dirty field. For
  multiple streams the middle header word gives the length of the
  invalidations following that stream. Limit these to 16 MiB in total.
  Each stream starts with a full directory path. Prefix-compressed
  paths identify complete arrays of child names and types. A page
  never supplies stat data or UNTR validity.
  Git excludes local ignore files and metadata, validates every page,
  removes dirty ancestors and descendants, and checks a worktree watch
  armed before Begin. Sample every 32nd index entry to plan watches.
  A complete, slash-terminated page path proved disjoint from all dirty
  names also covers subsequent pages sharing that entire byte prefix.
  Recheck the full path if the prefix shrinks or the suffix contains
  non-ASCII bytes. Only the dirty-path test can be shared. Each page
  still needs its own format, watch and loan checks.
  Match each clean page to its longest protected directory prefix by
  exact spelling. These checks cover directory opens and evidence of
  a missing ignore file.
  Git still applies its own patterns, rules and output ordering.
  The first parallel prefetch excludes directories already covered
  by verified listings. If those listings expire during prefetch,
  at least 512 affected predictions can trigger one additional pass
  with fresh watches. Later invalidations fall back to ordinary reads.
  `DirectoryCache.cs` combines batches on the same ticket into one
  stream with a single change history. It can evict batches separately.
  Retain up to 512 batches, with 64 MiB for encoded listings and
  256 MiB for expanded page keys and descriptors. Return only whole
  streams that fit the reply.
  The `Listings` flag designates
  the otherwise unused subtree counters as available pages and opens
  served on a listing-only reply. See [directory diagnostics](PORTABLE.md#inspect-directory-queries).
- With FSCache and index preload enabled, a full `status` can prefetch
  directories from the sorted index when Git needs a new walk. This
  includes an empty UNTR root after switching untracked modes while
  holding the optional index lock. Broad scoped reads and `ls-files`
  listings can also prefetch. This includes matching globs that did
  not select any files during preload. A common directory prefix or
  a list of narrow patterns disables speculation. A single wildcard
  uses Git's own early pruning. Full status, ReFS and rebuild bypasses
  use at most four workers. Other eligible walks use at most 16 workers,
  limited by CPU and candidate count. During a rebuild, a matching glob
  or listing can prefetch even without a ticket. A read-only, unscoped
  `status` with normal or all untracked output can also prefetch on a
  rebuild or an unavailable directory view if neither UNTR nor a native
  preload has warmed the walk. Keep these fallback pages local unless
  a separate listings ticket covers them. The pages omit stat
  data and the `.` and `..` entries that Git would discard. After
  borrowing one for `opendir`, the same walk can recheck its watch to
  establish that `.gitignore` is absent on disk. Preserve path
  conversion and length errors and Git's check for a `skip-worktree`
  rule in the index.
- For a read-only rebuild walk without UNTR, arm the page watches
  before sending `RebuildRead` for `Listings`. The service can lend
  complete `RAW1` pages and issue a ticket for additional listings.
  `fastgit_listing_checkpoint_v1` submits batches of up to 4 MiB.
  Use only complete, independently prefetched directories observed
  after ticket issue. Exclude borrowed pages and earlier FSCache
  results. `Repository.Listings.cs` drains the watch before retrieving
  changes since ticket issue. The ticket can outlive a helper, but
  dropping directory data revokes it. Filter dirty paths and repeat
  the usual spelling, watch and ReFS name checks before use. A listing
  ticket cannot restore or publish an exact view, establish a clean
  file or authorize a write.
- For `git --no-optional-locks status --ignored=matching` at the root,
  one or two plain top-level names can qualify for shared listings and
  prefetch. Require at least 1,000 index entries and a single directory
  containing more than half of them. Check the middle entry and the
  bounds of its slash-delimited prefix. Confirm the exact directory
  spelling on disk before planning. Git still applies the pathspec.
- For a plain `ls-files` listing without a pathspec, skip a speculative
  pass if Git's command-line exclusions cover every predicted root.
  Check at most 64 groups and 8,192 group-pattern pairs. Git still
  decides which paths to visit and can read any directory on demand.
  With a pathspec, keep the adaptive sample described below.
- Account for initial prefetch and retry separately. A completed
  parallel pass with at least 512 attempts and at least 1 ms of work
  measures pages consumed per thousand attempts. A stable estimate
  below 125 can reduce an ordinary `ls-files` batch only when Git's
  parsed command-line exclusions cover all predicted top-level
  directories within the same matching budget.
  Keep the full plan if the evidence or matching budget is insufficient.
  When reducing, prefetch a quarter of the predictions, with a floor
  of 512. Arm the watches before selecting the subset. Take one path
  per consecutive interval and rotate its offset across passes so the same
  paths cannot be skipped indefinitely. Git reads the rest on demand.
- Git skips predictions for parents of tracked `.gitignore` files.
  It accepts only complete, exact-name listings that fit in one buffer
  and contain no `.gitignore`. The worktree watch covers every page.
  A worktree change disables all speculative stat data. A listing
  can still use a page under continuous protection of its branch and
  the nonrecursive root watch. Git chooses where to descend, reads
  the ignore rules and builds UNTR in its usual order.
- `compat/win32/fscache.c` plans up to 255 scopes per watch, largest
  first, down to four components. A branch needs 64 predicted
  directories to qualify and 1,024 to consider its children. For
  sampled `RAW1` requests these thresholds are 2 and 32 samples.
  Arm the nonrecursive root watch before the recursive top-level
  watches. Use a 512 KiB recursive `ReadDirectoryChangesW` stream on
  each of up to 16 top-level branches to distinguish changes below
  them. Holding handles on deeper directories can block an ancestor
  rename on NTFS. If setup fails, keep the nearest protected prefix.
- When a top-level watch fires, drain its relative names before
  accepting or lending a page in a child scope. Revoke affected
  prefixes in both directions, including case variants. On NTFS,
  keep ambiguous short names under a coarser guard. An overflow,
  incomplete rename or missing detail invalidates the branch.
  A root replacement signal prevents reuse across all branches.
- Within an affected ReFS group, keep a sorted set of changed relative
  paths for each complete stream. Drop descendants already covered by
  a changed ancestor. Only independent listing pages can still qualify.
  The page must be disjoint from every changed path in both directions.
  Recheck the stream at each loan, including checks for an absent
  ignore file. A rule or repository metadata change, ambiguous ordering,
  conversion failure or exhausted detail budget restores group-level
  invalidation. The path filter never authorizes stat data.
- On ReFS the name of an open file or directory can disappear before
  either watch fires. Unless the worktree is confirmed to be on NTFS,
  check speculative and `RAW1` pages against the reader's expanded
  index. Each file must exactly match a stage-zero regular file.
  Git skips such names in `treat_path` whether present or absent.
  Keep speculative metadata out of the normal stat cache.
- On a verified ReFS page, `treat_path` can reuse that exact match
  for a `DT_REG` entry in the same expanded index with its name hash
  initialized. Limit this to the current read-only directory stream.
  Exclude the root, UNTR and reopened directories. Drop the shortcut
  before descending into a child. Directory visits and stat checks
  remain unchanged.
- A confirmed ReFS volume can also lend a page with one subdirectory.
  Require a valid path, no conflicting index entry and an exact
  slash-delimited prefix leading to a stage-zero regular file.
  Before lending the listing, use `GetFileInformationByName` to confirm
  a physical directory on the worktree volume and recheck the watches.
  Checking for a missing ignore file requires index and watch evidence
  but no additional child lookup. A page with multiple subdirectories
  or insufficient evidence goes to `dirent_opendir` for a fresh read,
  bypassing even a warm local listing.
- An index-only `ls-files` can seed the service's index. When there
  is no watch, Git hands off the request and returns its own listing.
  The daemon checks the requested version before serving the index.
  If a running service is busy, the client allows 50 ms to connect. Once connected,
  it allows 50 ms to send the seed and receive a reply. Git already
  has the index and can finish without a reply. Service startup and
  replacement keep their separate timeouts. For selected
  `rev-parse`, `cat-file` and `show` invocations with a single `:<path>`
  or `:<stage>:<path>`, `object-name.c` can query an existing service
  for the mode and object ID. A miss leaves lookup and diagnostics to
  Git. Batch and range expressions keep Git's own index snapshot.

`WorktreeEvents.cs` drains Windows directory notifications and the
USN journal. Tracked reuse requires journal coverage on the worktree
volume. For an index on another volume, the service separately watches
its directory. It checks Git's full index version on reads. Before
answering a writer or object lookup probe or accepting a fill without
a fresh digest, it compares the external index bytes and rechecks the
identity of the open handle and the path.

ReFS also requires a journal for directory reuse. With
notifications alone, eligible snapshots expire after 30 seconds. A
monitoring gap discards outstanding tickets and cached data. For a batch
of tracked edits, an exact directory notification and a previously
verified single-link file ID can account for a child's USN writes without
opening its parent. The file itself still loses its clean bit. Mixed
edits and ambiguous names keep the normal parent checks.

Within one USN page, adjacent records can reuse the previous parent
slot after checking the current table bounds, full ID and ID format.
A move or removal can change that slot. No file handle, physical
lookup or decision about the child's eligibility is cached here.

On ReFS, a batch can also begin a parent's history with an unmatched
file close from an earlier write. If the service recently located that
parent in the worktree, it skips the shortcut for this batch. This keeps
the parent evidence needed to check the delayed close. A remembered
location can request more checks, never authorize reuse.

The service thread consumes one `DrainResult` per read. `Complete`
allows it to apply the changes. `Deferred` leaves a short probe's
interval for the next full read. `Lost` resets the observation and
revokes outstanding tickets. A known watch failure takes precedence
over a probe timeout. Only diagnostics translate reasons into text.

On ReFS, directory notifications can arrive a read before the USN
records for the same file. `Monitoring/LateWrites.cs` checks the full
batch for each unmatched parent. It resolves ordinary children by ID,
checks their exact paths and physical parents and requires a single
link for files. Only a complete match yields a plan. Applying it
revokes any remaining IDs and appends the recovered paths for both
live entries and pending fills. A simultaneous exterior link change needs
independent evidence and invalidates all directory views. A short
probe can defer a large group of file closes to the next full read
without advancing the journal.

`Monitoring/LateLinks.cs` handles a local temporary file whose create,
write and close precede link changes while another directory still has
delayed writes. Verify the parent by ID. Accept a single remaining name
under that parent or an explicit deletion with a confirmed missing ID.
For multiple live names, enumerate the complete set and reopen each
name. Require the same file ID, volume, link count and physical parent
and a matching creation notification for every ordinary name in the
original batch. A name recovered from the journal cannot supply this
notification. Recheck the journal suffix and input identities before
using the plan. Revoke the affected file IDs and parent scopes,
including pending fills, and retire directory views. Link counts
cannot be inferred from the number of change records.

For a deletion batch with independent local link changes, keep the
link parents separate from the disappearing tree. Check each file in
those parents against the original notifications and the full link
history. Require both proofs to agree on the set of link parents, with
disjoint file identities. Check the combined journal suffix before
invalidating the enclosing subtrees and link parents together.

`Monitoring/ExteriorLinks.cs` separates exterior links from local
changes in a mixed batch. Follow the affected IDs through directory
creation and removal, verify every surviving alias and its parent, and
reject any crossing into the worktree or its inputs. For a folded local
deletion tree, `DirectoryBoundaries.cs` requires independently proven
exterior links. Confirm the combined ID set against the input anchors
and journal suffix before applying either plan. A short probe can defer
this work without consuming the watch.

`Monitoring/LateReplacements.cs` handles a same-directory file
replacement or a temporary file created, written, closed and removed
before the next journal read. Both need an explicit final deletion,
a verified non-root parent and an uninterrupted journal. A replacement
also needs both rename records and a surviving single-link file under
that parent. Git rechecks the whole parent, including ignore rules.
If the batch also contains a deleted exterior tree, the service
verifies its directory IDs back to a surviving exterior ancestor.

`Monitoring/DirectoryWatch.cs` keeps the initial 16 MiB buffer on fixed
local worktrees. During a full read, two consecutive completions of
at most 64 KiB let it request 1 MiB on the next read. After 32 batches,
the time limit is 24 ms while the new notifications total at most
64 KiB, otherwise 12 ms. Short probes keep the original deadline.
An overflow or an incomplete drain still requires a fresh baseline.

On ReFS a single batch can remove a directory and create siblings.
The journal counts direct and nested changes separately. The service
matches them against the watch before narrowing the rescan. A surviving
sibling reported as modified needs its own physical parent evidence
and a notification for a direct child. Git revisits affected subtrees.
If a dirty path list outgrows its frame, the service can send parent
paths that cover the original changes.

For mixed ReFS directory moves and deletions,
`Monitoring/DirectoryBoundaries.cs` builds one `BoundaryPlan`. Keep
the notification paths and group journal records by physical ID.
Check each rename pair, both endpoints and every intermediate parent.
Follow newly created parents at either end back to a stable ancestor
below the worktree root. Discover that chain backwards, then verify
the creation and close of each parent before its first use in forward
order. If it disappears, require a deletion after the last use.
Verify surviving names, single-link files, explicit deletions and the
absence of retired IDs. Unrelated branches can change in any order.

An ordinary file can carry its creation and write flags through a
delete on close. Require the accumulated reasons and confirm physical
absence. For a replacement that preserves security information, check
the accumulated flags through the rename and close. Changes to a new
directory's permissions invalidate its entire verified parent. Only
the creating handle can report a transient sparse attribute and the
file must have ordinary attributes at close.

Take the union of the enclosing stable, non-root subtrees. Recheck
the journal suffix before applying the plan to cached data and
pending fills together. Recheck the rules and index. Root changes,
moves involving ancestors or metadata, and hard links need separate
evidence. For a single top-level directory rename, bind the previous
name to its physical ID, confirm its absence and reopen the destination.
Require exact old and new notifications in order, even if both names
are at the root. Invalidate both names. Unresolved moves, missing
records and conflicting identities invalidate the whole observation.

`Monitoring/FileRotation.cs` separately checks file renames and
recreation of vacated names against live identities, explicit
deletions and ordered writes and closes. Delayed closes cannot
supply missing removal notifications.

With complete observations, an independent file write can still be
open. Verify the accumulated write history, reopen the exact
single-link file and invalidate its parent. If another directory
moved, require the file's creation within this batch and verify that
its parent stayed outside every moved branch.
A newly written file can also leave the worktree in a single rename.
Check its complete write and rename sequence and reopen the file under
the verified exterior parent. Include both ends in the suffix check.

In a deletion batch, check every intermediate parent of a file that
moves more than once. A new file can visit one disappearing directory
if its entire life ends in this batch. Verify the temporary directory's
creation, close and deletion, including every file that used it.
Check accumulated security and rename reasons through close for a
same-parent replacement. Accept `Normal` attributes only for a non-root
file's complete same-parent cleanup sequence of basic attribute change,
its close and final deletion. A repeated bare close in the journal
suffix can match an already closed, physically verified single-link
file with the same ID, parent and `Archive` attributes. This exception
excludes directory moves, root changes and link checks. Suffix checks
leave the active cursor in place.

When a delayed ReFS deletion spans an independent move, bind each
file's last link change to its physical parent and parentless close.
If the unlink is in this batch, require a matching record for each
such file and complete coverage of the affected local parents.
Check moves throughout the interval, including before a file's
creation. A saved file history alone cannot prove that interval.
External deleted trees also need verified ownership of every removed
child. Recheck all affected IDs in the suffix before combining the
revocations. Keep the full fallback for a moved ancestor, an
unexplained additional alias or an unverified boundary.

For a directory link probe at the worktree root,
`Monitoring/TransientRootProbe.cs` requires a complete create/remove
sequence for the temporary directory, its empty child and a directory
link. The service never follows the link and keeps the notifications for
in-flight scans. Incomplete or conflicting evidence still requires a new
baseline.

When a root link probe overlaps a directory move, verify its
notifications independently and retain all other changes in the
invalidation batch. Neither proof can supply missing evidence for
the other.

For a file rewritten and removed with its top-level directory, a
matching notification sequence and journal history can preserve other
tracked files. ReFS can report a link change instead of the final file
deletion. In that case the daemon withdraws the file ID and the removed
subtree, then drops the directory views. It never infers a final unlink
from a link change alone.

The single-object lookup and writer probes have a 50 ms IPC deadline.
If only the 12 ms USN probe budget expires, the caller gets no reusable
answer. The service preserves the cursor and unlink evidence, discards
tentative exterior parent locations, keeps collecting notifications
and defers more probes until a full read.
For a top-level directory deletion or move, a deferred read can retain the
old name for a single full boundary check. It must replay the same
journal interval, record USN, parent ID and full child ID. A name
alone cannot authorize a count-only match or a directory import.
Before consuming either source, defer folded trees needing a boundary
check and batches of delayed closes whose estimated number of distinct
local lookups exceeds the remaining probe budget. This also covers
closes arriving after a rename. The full read must validate the
entire interval. A gap, a lost watch or a
failed full read invalidates the cached data.

For a busy full read, add the largest of three estimates to 40 ms.
Allow 1 ms per eight worktree notifications beyond the first 128,
per 64 KiB of initial journal backlog or per four expected parent
lookups. Cap each of the last two estimates at 1 ms per 128 verified
tracked entries. Estimate lookups once from the first complete parent
table, skipping known exterior parents and matched writes. Invalidate
stale locations immediately. Commit exterior cache insertions and
promotions only when the batch completes, so they cannot evict entries
counted as hits during estimation.
A move into the worktree can generate one notification for an entire
tree. Up to 256 children retain the existing untimed identity checks.
For larger imports, a matched move can allow 1 ms per distinct local
child above the 40 ms base. All allowances run from the same start and
share the one-second ceiling. Later pages and changes elsewhere on the volume
cannot renew the deadline. A short probe can leave a large import for
a full read before consuming the notifications.

`Monitoring/IndexUnlinks.cs` records verified single-link index files on
ReFS. `IndexHints.cs` advertises ID pairs in one session-local memory
page per volume and journal. A recipient reopens the file, verifies its
identity, parent and link count, then takes a journal watermark.
`IndexObservations.cs` follows the ID across continuous reads. An
unambiguous link loss followed by the parentless final close requires
a different live index in the same physical directory. An exterior
directory must also be outside this worktree and its inputs. Untrusted
or missing hints cannot establish any of these facts. A short probe
that defers its read also rolls back the provisional observations.

Without a verified observation the original creation history is still
required. A full read can extend its last history lookup using the
measured read rate, the remaining time and the retained journal range.
It reserves time for parent and suffix verification without renewing
the original deadline. A known gap still invalidates the baseline.
`Monitoring/DeferredDeletes.cs` checks delayed ReFS deletions. A
security change on the creating handle followed by a separate reset
to normal attributes needs a complete history outside the worktree.
It cannot stand in for an index replacement. Inside the worktree a
direct write, optional same-parent rename, unlink and final close can
be traced to a stable, non-root parent. The service invalidates its
whole subtree and all directory views. It checks every other notification.
During a complete replay, a separate directory rename can coexist
with a delayed deletion. `Monitoring/DirectoryAncestry.cs` checks each
surviving parent and its ancestors against the moved directory IDs.
The active journal interval and the extra lookback share a deadline,
but only the lookback counts against the history window. If a short
probe lacks the beginning of a file history, it can defer to a full
read when the same journal still holds an earlier range. A local
directory move can share a batch with unrelated final deletions
only after each unlink is proved to predate the active interval and
the directory moves pass their own boundary checks.

`Monitoring/DeleteReplay.cs` selects a common lookback for the whole
group of final closes. Each remembered history must cover the earliest
creation and the prefix a fresh replay would check for conflicting IDs.
Keep the original retention bound when the journal rolls or a subset
closes. Only continuous reads of the same journal by this service
extend the proof. Drop an unverified link change that rolls out of
retention while its file is still pending.

When a local file's placement spans reads, `Monitoring/LinkHistory.cs`
replays all affected IDs together, starting with 512 KiB, then 4 MiB
and finally the budgeted window. Require the creation, direct write,
close and any same-parent rename. For an unlink, reopen by ID and
verify the zero-link state and exact parent and record USN. Check live
names, input identities and the journal suffix before retaining the
unlink. Missing or conflicting evidence still forces fallback.

`Monitoring/RemovedParents.cs` handles batches with both surviving and
deleted parents. It follows each file and directory lifetime back to
a verified exterior parent and checks for concurrent changes without
advancing the active cursor. `RefsWrites` tracks successive completed
write sequences by file ID. A verified exterior rewrite cannot serve as
an index or worktree proof. For directory removals inside the worktree,
the service matches the watch and journal by physical identity, confirms
the deleted names and removes affected subtrees. Unresolved moves,
ambiguous aliases and incomplete histories still force a fresh baseline.
`Monitoring/TransientDirectory.cs` also checks files removed with a
temporary directory whose final ReFS record is `LINK | CLOSE`. Replay
each lifetime, including a nested directory with an explicit deletion.
A deletion on the creating handle must repeat the accumulated writes.
For a new file moved in from another parent, require both rename records
and a complete write. It may return to its source for a reset to
`Normal` and final deletion. Verify the vanished IDs, stable parents
and journal suffix. Keep the two parents either both outside the
worktree and its inputs or both inside the worktree. For a local move,
`Monitoring/TransientScope.cs` forces a boundary check of both parents,
keeps the original notifications and invalidates both subtrees.
When the enclosing directory was newly created and later renamed
outside the worktree, the service verifies its parent and the other
rename parents against the worktree and input ancestors.
`Monitoring/InitialUnlinks.cs` can use a filtered journal read at
startup to locate an earlier unlink. It must replay the unfiltered
range and verify the file identity and deletion state before reuse.
`Monitoring/LfsSnapshots.cs` recognizes temporary files in the shared
`lfs/tmp` directory by their USN history on NTFS.
`Monitoring/NtfsDeletes.cs` independently verifies the unlink
destination. See the [worktree cache](PORTABLE.md#worktree-cache)
for coverage and limits.

### ReFS index replacements

Two index replacements can occur between journal reads. ReFS can
then report the old index's final close without a parent ID. The
ordinary journal reader sees IDs without names. For a single such
close, require a complete history of creation, placement and unlink
and a different single-link index in the same physical directory.
The directory must be the Git directory or a linked worktree's common
directory, on the worktree volume and either outside the worktree
or at its root as `.git`.

Notifications for `index` or `index.lock` can wake the service to
sample the default `index` by handle. A linked worktree can use a
separate nonrecursive watch on the common directory for this purpose.
Losing that watch only loses sampling opportunities. The sample must
show a single link and the old file ID, with both journal watermarks
after placement and no later than unlink. Sampling leaves the journal
cursor and the ordinary notification queues intact.

When the name is still in doubt after a fresh, complete replay,
`Monitoring/IndexHistoryProof.cs` can check named V3 records for two
successive `index.lock` to `index` renames. A full read can try once
within the original deadline, reserving 2 ms for final checks. Limit
the attempt to 12 ms, a 1 MiB journal interval and 18 pages of 64 KiB.
A short probe can defer the decision to a full read. It never reads
named records or requests elevation. Both proofs require a stable
journal end. Recheck the parent and live index after a named replay.
Missing history, conflicting identities or an inconclusive result
leave the monitoring gap in place. Process worktree changes and
revalidate the index and writes independently.

Named reads require the [machine registration](#hot-update-packaging)
and `PrivilegedUsn` set to DWORD 1 under `HKCU\Software\FastGit`.
Use the daemon's existing access or an authorized helper. After access
is denied, only an ordinary tracked Begin for `status`, `ls-files`,
`diff`, `diff-index` or `diff-files` can prompt. Require a caller in
the same active, unlocked user session. CI and SSH environment markers
and `GIT_TERMINAL_PROMPT=0` suppress prompts. The service requests
Windows consent asynchronously for the protected image. Git, hooks
and the daemon keep their original privileges. The triggering read
falls back. Approval applies only to new requests.

`Program.cs` restricts `fastgit-usn.exe` to the read-only check.
The service and helper verify peer processes, user and session on a
private local pipe bound to one volume and journal. Each 160-byte
request identifies the interval, parent and two files. The 45-byte
reply binds a yes/no result to the sequence and request digest. Names,
pages and device handles stay with the reader. Reject late replies
and stop using the helper on disconnect, update or loss of permission.
Limit each helper to 64 requests, 75 idle minutes or four hours of
total runtime, whichever comes first. Before sending a new request,
the daemon can return to direct verification on the same volume and
journal if the helper exited normally or used all 64 requests. Keep
the original deadline. A failed exchange or abnormal exit gets no
retry. A direct match cannot produce a helper's `proven` event.

### Index writers

- Clients such as SourceGit set `credential.helper`, editor options,
  comment markers and todo abbreviations on individual Git commands.
  These options leave the repository, worktree and index unchanged.
  They remain on Git's command line and allow normal writer checks.
- `fastgit_before_write_v1` checks the worktree and default index after
  repository setup. For `add`, `stage`, `rm`, `mv`, `commit`, `checkout`
  and `restore`, the client receives the command name and global options.
  Git parses the remaining arguments before requesting coordination.
  A pathspec file named `-h` or a commit message of `--dry-run` cannot
  disable it. An explicit `commit --dry-run` keeps Git's lock behavior.
  An implicit preview such as `commit --porcelain` still gets writer
  hints. After waiting for a prior writer, `commit` reads the branch,
  operation state and HEAD before validating options such as `--amend`.
  `checkout-index`, `am` and `rebase` also resolve their options first.
  `apply` waits only when a parsed patch needs the
  default index lock. `WriterHints.cs` supplies extra
  paths for `fsmonitor.c` to invalidate. The hint probe contacts only
  an existing service. Its request includes the absolute index path
  the writer resolved before waiting for a lock or reading stdin,
  encoded in UTF-8. If the service is watching a different index, Git
  rechecks the worktree. The reply uses exact paths while the NUL-delimited
  UTF-8 list fits in 4 MiB. Larger lists use parent directories, then
  top-level directories if needed. A trailing slash tells Git to recheck
  the entire subtree. Root files keep their names. If complete coverage
  still cannot fit, the writer requests a full recheck.
  For a scoped `add`, Git limits these extra directory checks to the
  pathspec. Even an empty tracked hint list requires Git to check
  directory timestamps before reusing UNTR. An eligible `add` without
  FSCache can skip its second preload of the same pathspec. Attribute
  pathspecs retain both passes for diagnostics. Only file metadata
  reads can run in parallel. The main thread applies the results.
  Explicit FSMonitor flag edits bypass hints.
- When FSMonitor loses history, Git must not pair the new token with
  unchecked UNTR records. Mark the gap on the cache itself, including
  when an expanded index inherits a cache from a different monitor
  position. Distinguish this from a writer that applied the complete
  delta and also requested timestamp checks. When writing both
  extensions, a gap without a root visit emits an empty directory tree.
  After a walk, prune unchecked descendants and invalidate any collapsed
  ancestor that depended on them. This step uses only in-memory records
  and adds no filesystem probes under the index lock.
  The walk itself can cost more after a gap. Reclassify untracked
  children whose nested repository state could have changed. On
  Windows require matching directory times from the same exact parent
  entry, since a writer can restore LastWriteTime. Without that
  evidence Git reads the directory again.
- Keep FSMonitor paths separate from known index paths. A directory
  event covers its cached descendants, including when Windows omits
  the trailing slash. An explicit directory with no exact index cone
  can also replace a tracked file. Preserve the directory and sparse
  lookups before checking the name without its slash. For nested
  `.git` events only the validated worktree parent is invalidated.
- For an observed name, prefer an exact UNTR component. On a miss
  under `core.ignoreCase`, compare the whole component even if no
  tracked entry can supply its spelling. Above 16 siblings, the
  first such lookup builds a case-insensitive table after the sorted
  child pointers. Insertion discards that table. Iteration and writing
  still use only the original sorted range. An unresolved spelling
  does not create a directory in the cache.
- When a per-directory ignore file changes, detach child records until
  Git evaluates the rules again. A tracked file can change while keeping
  the size and times Git compares. Use the bytes already read for the
  rule ID, retaining Git's distinction between an unconverted index
  blob and its normal file-buffer format. No second open is needed.
- `sequencer.c` rechecks after an external command or a todo editor.
  `fastgit_published_v1` can wake the service on exit, including after
  conflicts. Prefetch reads the actual index. Git alone acquires its
  lock and writes the index. This includes optional status refreshes
  and the native `diff.autoRefreshIndex` behavior. A worktree diff
  can refresh the index even with `--no-optional-locks`.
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
  Then call `fastgit_recheck()` (`fastgit_recheck_v1` in the DLL)
  just before the index read, after any pathspec input.
  `add` reads that input while holding the lock.
  `rm` binds the index before reading the input and joins the queue
  after consuming it. Never retry a write after
  Git has read its index. Interactive add keeps the preflight check
  without a ticket.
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
  appeared during the merge. The installer ships the generated helper
  from this checkout alongside the built Git executable.
- `merge --abort` lets `builtin/reset.c` check incoming-only conflicts
  before discarding their stages. `builtin/merge.c` retains the autostash
  ref until the reset succeeds. Ordinary reset keeps its own cleanup.

### Other native and setup changes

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

## Validation

Run only the checks affected by a change. Reuse results for the same
build and scope. Documentation edits and version bumps alone need no
test run. After repackaging, check the source commit,
versions and installer SHA-256 digest against the release inputs and
build output. After an actual upgrade, run `cmd\git.exe --version` from the
installation directory to confirm the version without opening the UI.

For cache changes, [audit existing traces](#inspecting-cache-reuse)
from the same build first. Group evidence by data type (tracked files,
directories or index entries) and by reuse, invalidation and publication.
Commands sharing a cache path can share this evidence. Keep small
comparisons with matching stock Git at changed boundaries for output,
diagnostics, exit codes and the resulting index. Never replay writes.
Use the [cache regression cases](#choosing-cache-regression-cases)
below to choose a small comparison for the boundary that changed.

For tracked files, the key question is whether an old read can certify
a file after it changed. [CacheFills](src/FastGit/CacheFills.cs) records
changes since each read began. [Publication](src/FastGit/Repository.cs)
checks the ticket and index version again. A monitoring gap discards
outstanding tickets. [TrackedCacheTests](tests/FastGit.Tests/TrackedCacheTests.cs)
checks the bitmap and file identity after each step in all 1,260 legal
orders of two read/publish pairs, an edit, a replacement and a gap.
This bounded model assumes the notifications were delivered. Test actual
delivery separately when changing the watcher.

For delayed closes, `just test 'FullyQualifiedName~ReplayLateWrites'`
replays synthetic USN pages with controlled identity lookups, including
a missing identity and a fill started before the changes. The
[short probe test](tests/FastGit.Tests/ObservationTests.cs) checks
the watch queues and journal cursor across repeated probes.

Use `just test 'FullyQualifiedName~JournalInterleaving'` to interleave
independent changes while preserving each file's event order.
[The model](tests/FastGit.Tests/JournalInterleavingReplay.cs) varies
page boundaries, the query cut, missing evidence and conflicting
identities. A stale match or a late fill restoring an invalidated
entry fails the test. A query cut can change the available evidence.
The detailed test output lists such cost differences separately.
On failure the reducer reports a shortest legal subsequence with the
same failure. To replay one case in PowerShell, use the printed value.

```powershell
$env:FASTGIT_TEST_INTERLEAVING = 'None:|UONEDR'
try { just test 'FullyQualifiedName=FastGit.JournalInterleavingTests.JournalInterleavingReplay' }
finally { $env:FASTGIT_TEST_INTERLEAVING = $null }
```

`|` marks the start of the final drain. `UD` removes an open file's
name and closes it. `ONR` moves a directory and closes it. `E` edits
a tracked file and `L` changes another link. `CWF` interleaves the
file's creation, write and first close with the move.

The [ReFS cases](tests/FastGit.Tests/JournalInterleavingReFSTests.cs)
interleave temporary trees, replacements and delayed deletions seen
from different worktrees. Copy the reduced `FASTGIT_TEST_REFS` value
from a failure and run `just test 'FullyQualifiedName~JournalInterleavingReplayReFS'`.
The `DirectoryBoundary`, `LinkHistory` and `DeleteHistoryWindow`
filters cover incomplete operations, competing IDs and journal rollover.
Use `DeferredDeletesTests` and `IndexHistoryProofTests` for delayed
closes and named index history. `UsnDeviceTests`, `UsnIdentityTests`
and `UsnPipeTests` cover the reader, peer checks and message framing.
`UpdateOptionsTests` and `UsnProvisionTests` check installer options,
image protection and failures after the Git update. `NamedUsnTests`
and `UsnRegistrationTests` cover request scope, machine registration
and prompt eligibility.

Use `TrackedProbeTests` for idle and occupied pipes,
`ReaderBatchTests` for late joins and protocol checks,
`RebuildMergeTests` for the first match from another reader and
`TrackedCheckpointTests` for repeated batches on one ticket.
`RebuildProgressTests` covers revocation and what the next reader
can reuse after a timeout. Use `ListingCheckpointTests` for overlapping
directory fills, invalid frames and eviction. `TemporaryServiceTests`
covers the idle deadline and accept race.

For diagnostic changes, `FillTimingTests` and `ForegroundSamplesTests`
check binary layouts. Use `LogCommandTests`, `DirectoryReportTests`
and `RebuildReportTests` for built-in summaries. Compare with the
[offline activity tests](tests/ActivityImpact.ps1) and use
`TraceAuditTests` for missing, contradictory or repeated counters.

`just test 'FullyQualifiedName~CacheInterleaving'` applies the same
event ordering and failure reduction to a tracked read, a directory
read, an index replacement, an ignore-file change through another
name and a worktree edit. It checks all 1,260 orders with a cold and
a warm directory cache, including publication after a change.

For comparisons with stock Git, run `just prepare` once and put the
matching Git first on the test process's PATH.

```powershell
$stock = "$PWD\artifacts\portable-base\PortableGit-2.56.1.2-64-bit"
$env:Path = "$stock\cmd;$env:Path"
```

| Command | Default scope | Example selection |
| --- | --- | --- |
| `just test` | Managed unit tests except `Category=Slow` | `just test 'FullyQualifiedName~IndexQueueTests'` |
| `just test-cli` | Development launcher, `smoke` | `just test-cli Formats,Listings` |
| `just test-publish` | Standalone NativeAOT executable, `smoke` | `just test-publish PathQueries` |
| `just test-portable` | Packaged Git smoke test | `just test-portable WarmStatus` |

`just test unit` runs all managed tests without CLI comparisons. An
explicit .NET filter replaces the default exclusion. Use
`just test 'Category=Slow'` for the rename burst that overflows the
directory watcher.

Use `just test-cli` during development. `just test-publish` publishes
the NativeAOT executable first. Both default to `smoke`, which
samples command forwarding and `self` commands. Select `Integration`
for broader comparisons with stock Git. Other suites are `Formats`,
`PathQueries`, `CommitDiff`, `StatusOptions`, `WorktreeDiff`, `Listings`
and `Refresh`. Selecting multiple CLI suites builds once and runs up to
two suites at a time in separate `pwsh` processes.

Use `just test-portable list` to see groups and script names. Combine
them with commas, as in `just test-portable diff,WarmStatus`. Overlapping
selections run each script once. The default `smoke` checks versions,
`status` before and after edits, staging and daemon shutdown in a
disposable worktree. Use a current `just package` build.

For full coverage, `just test all` runs all managed tests and all eight
development CLI comparisons. `just test-cli all` runs those comparisons
alone. Use `just test-publish all` and `just test-portable all` for the
full NativeAOT and packaged Git suites. The manual Windows CI job keeps
full coverage.

Use disposable repositories for all writes, including
`update-index --refresh`. Set `TEMP` and `TMP` to a directory on the
target volume for file system checks. Cover both NTFS and ReFS when
changing behavior that differs between them.

Use `just test-portable PortableTrackedLinks` for writes through a
hard link outside the worktree while the writer remains open and for
long paths where only the parent directory can be enumerated.
On ReFS it also checks the first read after an alias write and removal,
before a direct Git lookup can refresh the listing. Check the trace to
see whether that read encountered a monitoring gap.
Use `just test-portable RebuildSharing` for a held trigger, scoped and
unscoped readers, later changes and an index switch. Use
`just test-portable DirectoryFallback` to compare unscoped status
during a rebuild with Git for Windows. On NTFS, select
`ScopedDirectoryWatch` for writes and renames within a large branch.
On ReFS, `HeldDirectoryListings` removes an open file's name and
also tests removing its parent while both handles remain open.
Compare stderr as well as visible names. A stale parent can cause an
extra warning. Do not probe the directory before Git opens it. Both
directory tests need at least two processors. `AdaptiveScans` checks
prefetch reduction and recovery when a previously excluded branch
becomes visible.

`just test-lfs` covers the Go protocol, snapshots, local transfers,
checkout, index handoff, volume flushes and `gitobj` pack delta reuse.
Use `just test 'FullyQualifiedName~LfsCleanCacheTests'` for the managed
digest cache and select `CacheProtocolTests` for the request format.

`just test-portable PortableFileCopy` compares local clones and
`stash apply --index` with stock Git. Use ReFS for shared extents,
write isolation and a conflicting writer, and NTFS for byte-copy
fallback. `just test-portable lfs` runs the packaged LFS group. Select
`PortableLfsSparse` for conflicts, scan errors, concurrent staging and
index redirection during download, `PortableLfsStore`
for store selection and integrity, `PortableLfsDiff` for changes during
a diff and `PortableLfsCow` for checkout order and block sharing.
Use a ReFS directory for `TEMP` and `TMP` when running
`PortableLfsReuse` or physical checks. `LfsCowBlocks.cs` flushes dense
fixtures and uses retrieval pointers to compare allocated clusters
and distinct file IDs.
NTFS exercises the normal stream and content checks. Run Git's
`t0021-conversion.sh` when changing the packet protocol.

Run the Git test harness against the packaged command for native stash
changes. Set `GIT_TEST_INSTALLED` to the runtime tree's `cmd` directory and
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

### Choosing cache regression cases

Start with the affected row and reuse existing coverage. When extending
reuse, pair a case that can safely reuse data with one that removes a
necessary piece of evidence. Check both the next read and any fill
that started before the change. A late fill must not restore a revoked
match.

| Change and starting point | Small comparison | What to check |
| --- | --- | --- |
| Parallel preload · [RebuildSharing](tests/RebuildSharing.ps1) | Start two readers together, then start the second just before or after the first verified batch. For FSCache, compare `-uno` and `-uall` with one or several files per directory. | Count checks skipped while work remained. A bitmap can arrive after the reader checked those files. Git may still need the first lookup in each parent for a later walk. |
| Index replacement · [TrackedTransitionTests](tests/FastGit.Tests/TrackedTransitionTests.cs) | Replace the index during a read with an identical copy, then repeat with one changed staged object. Insert an entry to shift positions when testing a [continuing helper](tests/FastGit.Tests/RebuildProgressTests.cs). | Unchanged entries can survive. The changed entry needs a fresh check. An old slot must never certify a different path, and a helper using the old layout must lose permission to publish. |
| Directory sharing · [DirectoryFallback](tests/DirectoryFallback.ps1) | After borrowing listings, change an ignore rule and add files under one parent. Leave a sibling unchanged. Compare with a native preload or Git's untracked cache (UNTR) already available. | Compare visible and ignored names, warnings and the index with stock Git. Check that the affected directory is read again and whether Git unnecessarily prefetched directories it had already read. |
| ReFS deletions and hard links · [DirectoryBoundaryLinkTests](tests/FastGit.Tests/DirectoryBoundaryLinkTests.cs) | Combine a directory deletion with an independent link change. Remove a required notification or write through an unaccounted alias. | Limit invalidation to verified scopes only while the journal is continuous and all aliases are accounted for. Check that an unresolved edit cannot leave a clean bit in the live cache or a pending publication. |

To test cancellation, stop a producer after a verified batch. Check which
results remain usable under continuous observation, then introduce a
monitoring gap and verify that neither those results nor a late batch
can be reused. For journal replays, record which identities, parent
locations, notifications and subsequent records were simulated.

### Measuring the affected operation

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
the operation whose elapsed time improved. The
[validation records](docs/Validation.md) include cases where these
measures moved in opposite directions.

### Inspecting cache reuse

To investigate invalidation, rejected fills or fallback, start with
`git fastgit report --json` in the worktree.
[Follow a rebuild](PORTABLE.md#follow-a-rebuild) by `rebuildId`.
Compare foreground samples for the same command, trigger and
workload. The activity log omits paths, command lines
and ordinary fast hits. For end-to-end comparisons, measure process
launch through exit separately for FastGit and matching stock Git.

Run `just audit-activity <file>` from the fork root on one existing
activity JSONL file in append order. Use `git fastgit logs --path` in
the worktree to locate it. The report separates versions. For an
aggregate input, each row must also identify its worktree with a
hexadecimal `file` digest. Keep each worktree's original event order.

In both reports, compare `foreground` for command and client times,
[`foregroundDirectories`](PORTABLE.md#inspect-directory-queries) for
walk and UNTR costs, and `service` for repeated starts and stops.
Under `rebuilds.outcomes`, compare `startup`, `queue`, `worker` and
`validation`. `firstVerified` starts at queuing and can overlap the
worker. Each distribution uses only recorded durations.
Use `foregroundOffers`, `foregroundBatches` and `foregroundRejected`
to distinguish offered, merged and rejected transfers. These include
the trigger's intermediate batches. `handoffEntries` reports its final
transfer separately. Check `foregroundRejectReason` for an empty frame,
a stale ticket or another failure. `foregroundVerified` and
`workerVerified` accumulate increases in clean positions at each merge.
Later changes can revoke them.
Compare `service` stops for `temporary idle` with their index counts.

In `foreground`, `trackedLateSamples` counts commands with measured
refresh hits, including zero. `trackedLateHits` is part of `trackedHits`.
`directoryWarningSamples` counts rows with one or more directory
open warnings. Compare their total `directoryOpenWarnings` and
`directoryWarning` times with whole commands, since a sample describes
only the longest directory query in detail. `mainThreadCpu` measures
cumulative user and kernel time for the main thread on commands taking
at least 500 ms. It excludes worker CPU time. Missing observations
remain unknown. A stalled command may never reach the exit hook.

For directory queries, compare `prefetchRechecked` and
`listingsRechecked` with the separate watch losses. These optional
counters require the corresponding prefetch or listing measurements.
They count opens forced back to Git by the page eligibility check.
A repeated open can count again without any watch firing.

In `monitoring`, group gaps by `gapDetail` and `boundaryDetail`.
The latter identifies the failed step in the ReFS boundary check.
For gaps and invalidations with `deleteStage`, compare pending and
reused histories, replay attempts, retained bytes, lookback and bytes
read. Retried reads can cover the same bytes more than once.

For ReFS index closes, look for an `invalidate` event with
`deleteStage` set to `index sampled` or `index named` and an increase
in `recoveredDeletes` for the same daemon. On a `usn` event, `ready`
records an authenticated connection and `proven` its first positive reply.
Only the subsequent batch checks establish whether the daemon used it.

On a journal gap, distinguish an unavailable cursor, failed query,
changed journal, overrun and cursor mismatch. Only a `journal overrun`
row with `0 <= usnStart < usnFirst <= usnEnd` contributes
`usnFirst - usnStart` to `usnMissingBytesMax`. These positions are the
starting cursor, retention floor and end of the queried interval.
`usnCursorAgeMs` measures time since initialization or the last
completed observation. A deferred probe or read-ahead cannot refresh
it. `queuedWorktreePaths` and `queuedIndexPaths` count notifications
already collected before the check. The latter requires a separate
index watch. These counts exclude the kernel queue. Each maximum can
come from a different event.

In the offline audit, `workerFills` and
`slowWorkerFills` are subsets of `fills` and `slowFills`.
`workerFillMs` totals the recorded worker fill times.
Both reports separate `trackedSkipped` (direct checks omitted) from
`trackedVerifySkipped` (extra FSCache verifications omitted). The latter
cannot exceed `trackedChecked` on the same worker row because Git still
ran `lstat`. Neither counter measures hits.
A single helper can publish both tracked
and directory data. Its fills count toward cache time even when the
foreground process has exited.

`largeGaps` counts gaps that revoked at least 500,000 tracked entries.
`nextSlowFills` counts cold or partial fills of at least 10 seconds
in the generation immediately following a gap in the same daemon run.
`nextSlowGenerations` counts those generations once, even with
overlapping fills. Override the thresholds with `-LargeEntries` and
`-SlowMs` on `scripts/Measure-ActivityImpact.ps1`. Check skipped
lines, `queueDrops`, `sampleDrops` and missing stages before comparing
reports. A gap can have no subsequent fill or several. These counts
cannot establish a cause, a hit rate or the number of full scans.

To audit cache reuse, run this command from the fork root on an existing
Git Trace2 EVENT JSONL file. The audit requires Trace2 session data that
the activity log omits. It needs no FastGit build and runs no Git commands.

```powershell
just audit-trace D:\Temp\fastgit.jsonl
```

The audit matches `start` and `exit` by session and separates threads
and repositories. It checks that tracked hit and check counts occur in
pairs, that `directory/checks` never exceeds `directory/reused` and
that a complete directory hit visits no directories or paths in the
same `read_directory` region.

`Covered` counts each complete command once if it has a copy pair,
a tracked or directory batch, a rebuild marker or a confirmed literal
bitmap use by `diff-files`. `LiteralDiffFiles` counts commands with
matching `pathspec/literals` and `pathspec/diff_literals` on the same
thread and repository.
`LiteralPreloads` counts the subset that also used it during preload.

`CheckpointEntries` totals tracked matches offered early.
`CheckpointsReady` counts confirmed gains. `TrackedRefreshAttempts`
counts probes including failures. `TrackedRefreshes` counts successful
bitmap replies. `TrackedArmed` counts preloads with an armed gate at
the end. `ListingTickets` counts walks with a listing
ticket and `CheckpointListings` totals accepted pages across batches.
`TrackedLookupsReused` totals second index lookups avoided within
recorded walks. A missing measurement stays null. A measured zero
stays zero. None adds coverage on its own.

`FileCopies` counts reported pairs of `cow/bytes` and `cow/cloned`.
`CopyBytes` sums source sizes and `ClonedBytes` sums logical bytes
cloned. The latter can include an incomplete final cluster. Verify
physical sharing separately with retrieval pointers.
`RebuildBypasses` counts each bypassed command
once, even when it skipped the pipe.
A bypass alone contributes no tracked or directory batch.
`RebuildTransitions` counts commands that switched after a ticket.
Earlier batches still count toward the work observed in that command.
`RebuildPartials` counts readers that tried to borrow tracked progress,
including readers without an initial bitmap. Use `TrackedHits` to
check how many entries Git actually skipped.
`TrackedLateHits` is the subset reused after a foreground refresh.
`TrackedRecheckPaths` counts names selected for extra checks after a
gap and `TrackedRecheckLstat` counts successful lookups of those names.
Both are separate from hits. A single name can have several lookups.
`SupplementBatches` counts `tracked/supplement` reports, including
zeroes. `SupplementEntries` counts the positive records staged by
those readers before validation. The audit checks them against the
same partial read's checks and frame size.
`StagedEntries`, `StagedListings` and `StagedListingBytes` describe
the trigger's transfer before service validation. `ListingsAvailable`
counts distinct pages per walk and `ListingsReused` counts opens,
including repeated visits. Neither contributes to `DirectoryHits` or
`DirectoryReused`. `ListingScopes` counts guarded prefixes reported
with shared listings, including nested scopes. `ListingWatchChanges`
counts worktree watches that stopped protecting those listings.
`ScopedListingOpens` counts opens protected by branch watches after that
point. `ListingRetryCandidates` counts directories selected for an
additional prefetch pass.
`PreloadRoutes` counts cost-based decisions and `FsCacheRoutes`
the ones that chose enumeration. `StalledRoutes` counts direct passes
after repeated deferral. `ScanBudgets` counts parallel worker
requests and `LimitedScans` the subset that received fewer workers.
`PrefetchPlans` counts passes that reported a plan. `PrefetchOmitted`
counts predictions left for Git to read on demand.
`PrefetchWalks` and `ListingWalks` count walks with the corresponding
scope reports. `PrefetchReadFirst`, `PrefetchAcceptFirst` and
`PrefetchBorrowFirst` count walks by their first observed loss.
The audit checks coverage against planned reads or available pages
and verifies that consumed prefetch results passed acceptance.
`PrefetchRechecked` and `ListingsRechecked` total forced rereads.
`PrefetchChildProbes` and `ListingsChildProbes` total individual
child lookups. A missing counter stays null.
Check `TrackedBatches` and `DirectoryBatches` before interpreting a
zero. A missing category has no measured hit rate. In particular, a
shallow trace can omit directory data. `IndexWrites` counts Git's
`write/cache_nr` events. These describe index serialization before
the final rename. Trace2 does not report single-entry index cache hits.

Exit `0` means complete FastGit evidence showed no rule violation.
Exit `1` indicates a contradiction and `2` indicates insufficient
evidence or malformed input. Git's own nonzero exits are counted
separately. A clean audit cannot establish output or index equivalence.

If evidence is missing, [trace the next planned operation](README.md#怎样确认缓存命中).
Use the packaged `cmd/git.exe` explicitly if stock Git is first on PATH.
Set `GIT_TRACE2_EVENT` to the absolute path of a new file outside the
worktree and `GIT_TRACE2_EVENT_NESTING` to `8` just for that operation.
Restore both settings afterward. Keep raw traces private as they can
include paths and arguments.

- `git fastgit stats --full --json` reads counters without starting the
  service. Add `--wait` to read them after the current rebuild. The
  client closes the pipe before waiting and requests stats once more.
  Compare changes in `trackedHits`, `directoryHits` and `indexHits`
  for the same daemon PID. One Git command can hit several caches and
  still need local checks. `directoryRefreshes` counts
  directory hits that carried dirty paths. `cleanEntries` counts
  verified positions retained outside a rebuild. During a rebuild
  `cleanEntries` and `directoryViews` both read zero.
- Check `journal`, `generation`, `indexTransitions`, `rejectedPublishes`,
  `overflows` and `lastGap` when investigating repeated misses.
- In Trace2 category `fastgit`, `rebuild_bypass=1` identifies a native
  fallback. `rebuild_transition=1` marks a later switch after Git
  received a ticket. `rebuild_partial=1` marks a reader joining
  a tracked rebuild, even if no checks were available at entry.
  The helper disables Trace2. Use its PID in the activity log to
  separate background fills from foreground checks.
  Compare `tracked/hits` with `tracked/checked` to see how many
  positions Git reused or checked.
  `tracked/checkpoint_entries` counts matches offered in one batch.
  `tracked/checkpoint_ready=1` indicates a confirmed gain.
  `tracked/refresh=1` marks a successful bitmap probe. A preload
  can report several of each. `tracked/armed=1` means the gate
  remained armed at the end of preload. `tracked/late_hits` counts
  checks skipped after a probe, already included in `tracked/hits`.
  A zero means Git probed but skipped no checks.
  On a gap, `tracked/recheck_paths` counts distinct names marked for
  extra checks. Only a nonempty set produces `tracked/recheck_lstat`,
  which counts successful regular-file refreshes by name.
  `tracked/by_parent` counts successful lookups relative to the
  directory handle from the worker's most recent enumeration.
  `directory/hit` marks a complete restore. `directory/reused` and
  `directory/checks` report reused subtrees and check-only decisions.
  `tracked/published` counts accepted positions, including revocations.
  `tracked/revoked_bytes` reports the size of a separate revocation bitmap.
  `pathspec/literals` counts arguments used to build a literal bitmap.
  For `diff-files`, `pathspec/preload_literals` reports that count when
  native preload workers use the bitmap without a publication ticket.
  The direct queue omits this counter. `pathspec/diff_literals` reports
  the argument count when `run_diff_files` consumes the bitmap, including
  after direct or serial reads and reads without a ticket.
  `tracked/route_pending` and `tracked/route_parents` give the remaining
  entries and parent runs. `tracked/route_direct_us` and
  `tracked/route_fscache_us` are estimates. `tracked/route_fscache=1`
  selects enumeration. `tracked/route_stalled` reports a recent queue
  size that prompted a direct pass. `scan/requested_workers`,
  `scan/granted_workers` and `scan/contention` describe a worker request
  and whether the volume budget reduced it.
  `extension/untracked/fsmonitor-gap` in the `index` category reports
  `empty` or `walked` when writing UNTR after lost monitor coverage.
  In the `dir` category, `file-lookups-skipped` counts file
  lookups avoided for directories and `untracked-lookups-reused` counts
  children taken directly from Git's UNTR iterator. The FastGit keys
  `directory/reused_directory_lookups` and `directory/inline_leaves`
  count reused directory classifications and inline empty-leaf visits.
  `directory/tracked_lookups_reused` counts second index lookups
  avoided for regular files on verified ReFS pages. Git reports it
  once per `read_directory` when nonzero.
  The `directory/reopen_` counters separate
  the root, ordinary walk, uncertain times and remaining name checks.
  `directory/reopen_rules_us` includes preparing ignore rules, which can
  populate FSCache before the corresponding `directory/reopen_open_us`
  interval. Git's `read_directory/opendir` includes these evidence checks.
  `directory/broad_literal_min` gives the lower bound on index entries
  under a qualifying top-level directory. `directory/prefetch_missing_exclude`
  counts uses of prefetched listings to establish a missing `.gitignore`.
  `directory/prefetch_excluded` counts predictions omitted when every
  root was excluded. `directory/prefetch_attempted` counts speculative
  enumerations.
  `directory/listings_ticket=1` marks a dedicated listing ticket.
  `directory/listings_checkpoint` reports the number of listings
  acknowledged for each batch. The same directory can recur in
  multiple batches. Use `directory/listings_reused` for actual opens.
  `directory/listings_clean_descendants` counts decoded page records
  that used a clean prefix before deduplication.
  `directory/listings_watch_us` measures watch setup before lookup,
  including on an exact hit. `directory/listings_scopes`,
  `directory/listings_changed`, `directory/listings_scoped_used` and
  `directory/listings_prefetch_retry` describe protection and recovery
  for shared directory listings. The final prefetch totals include both
  passes, while `directory/prefetch_candidates` is per pass.
  `directory/prefetch_planned` is the selected subset size.
  `directory/prefetch_previous_permille` gives the previous stable
  estimate when available. A reported zero includes ratios below 1/1000.
  Subtract `directory/prefetch_unused` from `directory/prefetched` for
  the number of listings Git consumed. `directory/prefetch_changed`
  marks an observed change and reports the unused total, possibly zero.
  `directory/prefetch_scopes` counts guarded prefixes and
  `directory/prefetch_scoped_used` counts pages used under their
  protection after a change. For both `directory/prefetch_*` and
  `directory/listings_*`, `subscopes` counts nested prefixes, `covered`
  counts planned reads or distinct pages under them, `invalidated`
  counts observed scope losses and `expired` counts refused opens.
  Count `rechecked` separately for pages requiring a fresh read under
  the non-NTFS rule. One page can be requested repeatedly.
  `directory/prefetch_child_probes` and `directory/listings_child_probes`
  follow the corresponding `*_rechecked` counter. These Trace2-only
  counters measure attempted child lookups, successful or failed.
  Prefetch includes the retry. Each open attempts at most one such
  lookup, even when the page ultimately needs a full read.
  `directory/prefetch_stage` reports the first loss across the
  initial pass and retry. A value of 1 means reads were skipped
  (`prefetch_skipped`), 2 means fewer pages were accepted
  (`prefetch_accepted`) than completed, and 3
  means a later loan failed. A failed ignore-file check alone can
  produce stage 3 with no expired open. Zero means no observed loss.
  Check `directory/prefetch_scope_failures`
  and `directory/prefetch_scope_error` for unavailable branch guards,
  and `directory/prefetch_watch_error` for a failed watch.
  `directory/prepare_us` includes `directory/prefetch_us` and
  `directory/untracked_verify_us`. `directory/encode_us` includes
  `directory/untracked_encode_us`. `directory/hooks_us` measures
  FastGit work inside Git's own traversal. `directory/untracked_copied`
  counts verified nodes copied into the new view.
  `directory/published` reports whether Git's fill was accepted.

### Benchmarks

Run the root recipes against the assembled distribution. Use a small
test worktree for the read comparisons. The edit, refresh and writer
benchmarks create their own temporary repositories.

```powershell
just benchmark D:\Repos\Example 30
just benchmark-edit 30 2000
just benchmark-refresh 30 20000
just benchmark-writes 20000 3
```

`benchmarks/Measure.ps1` compares stock and packaged `status` and
`ls-files --stage` with optional writes disabled. It checks the index
before and after, compares stream digests and exit codes, and runs
extra stock status checks with FSMonitor, the untracked cache and
FSCache disabled. The first sample for each mode retains any existing
service and OS caches. Warmups are separate from timed samples. The
script's `-Trace` option records Trace2 in separate runs after timing.

`just benchmark-edit` compares successive edits and restores with
stock Git. `just benchmark-refresh` runs native `update-index --refresh`
on separate indexes and compares staged entries and stat fields.
`just benchmark-writes` times `add`, `commit`, `checkout`, a fast-forward
and a two-parent merge, plus the next two read-only status requests.
It compares the same Git with `FASTGIT_BYPASS=1` and with the client
enabled. Pass `-SkipHash` to `benchmarks/Writers.ps1` with
`-Root <runtime directory>` to exercise zero-checksum indexes.

For intermittent changes, reserve the local runtime tree and run
`just observe D:\Repos\Example 10 60 5`. This samples read-only status
ten times at 60-second intervals. Every fifth round and the final
round bracket a stock disk check with packaged queries. A full disk
check can run LFS filters. Changing results and matches without tracked
or directory hits are inconclusive. The script rechecks a stable
difference and fails on errors, confirmed mismatches or no comparable
samples. It refuses to reuse an existing service for this installation
and worktree and stops its own service on exit. Reports default to
`contrib/fastgit/artifacts`. Use `benchmarks/Observe.ps1 -Output` to
select a new report path outside the measured worktree.

## Updating the fork

For each compatible FastGit release, bump `VERSION` and rebuild with
`just package`. Select [checks](#validation) for the affected components.
Keep the file list in `Build-Setup.ps1`, the count in `Build-Update.ps1`,
the entries and aliases in `UpdatePackage.cs` and the fingerprint order
in `Build-Runtime.ps1` in sync. Check that changes to Git LFS or the
client and daemon protocol remain compatible with running processes.
Require full setup for a new Git base or incompatible layout. Update
the base and minimum FastGit versions in `Installation.cs` and
`setup/HotUpdate.iss` together.

Fetch the next Git for Windows release tag from `upstream`. Merge it on
a development branch, resolve changes around the entry points above,
and refresh the matching PortableGit URL, digests, build version and
archive names. Review changes to the installer template, process APIs
and file list before repinning their digests. Verify the installer and
the original Git test scripts before distributing. Preserve the stock
launchers and LFS protocol tests when updating those components.
