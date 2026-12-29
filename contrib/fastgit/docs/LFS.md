# ReFS block cloning and Git LFS

See the [Windows guide](../PORTABLE.md#git-lfs-on-refs) for settings and
[Testing](Testing.md#lfs-and-block-cloning) for regression cases.
Source locations include [Git's Windows helpers](../../../compat/win32)
and [patches to the bundled Git LFS](../lfs).

| Operation | What the fast path checks |
| --- | --- |
| [Ordinary copy](#refs-whole-file-copies) | File and volume eligibility |
| [Clean or diff](#git-lfs-data-paths) | Snapshot digest and published object identity |
| [Git checkout](#git-checkout-batches) | Local object size on direct hits |
| [Git LFS checkout or pull](#git-lfs-checkout-and-pull) | Size and SHA-256, then index target and selected entries |

## ReFS whole-file copies

`copy_file_fd` takes a regular source and a new exclusive destination
at offset zero. Callers include `copy_file` for local clones and
`builtin/stash.c` for the private index before replaying staged changes.
Git retains hard-link checks, alternates, permissions and timestamps.
Pipes, streams, arbitrary offsets and non-Windows builds use `copy_fd`.

`fastgit-copy.c` reopens the same ReFS source (at least 64 KiB) without
write sharing, rechecks length and requires matching volume and integrity
settings. The copier handles sparse files and tries up to 64 MiB per
range, including the last partial cluster. After a partial clone it
trims preallocation to the verified prefix, seeks both descriptors and
copies the rest with the source pinned. This prevents a short read from
leaving a zero-filled tail.

Compare Trace2 `cow/bytes` and `cow/cloned`. `FASTGIT_COW=0` disables
[ordinary file cloning](../PORTABLE.md#ordinary-file-copies-on-refs)
independently of `FASTGIT_LFS_COW`.

## Git LFS data paths

### Follow a clean request

Only standard `git-lfs filter-process` can negotiate `fastgit-file-v1`.
Both clean and smudge can decline before streaming without replaying
the filter.

1. [`fastgit-lfs.c`](../../../compat/win32/fastgit-lfs.c) offers a nonempty
   ReFS file at offset zero by volume serial, 128-bit file ID and length.
   Standard input and named streams stay on the streaming path.
   Git LFS reopens the matching worktree file without writers and
   answers before Git sends data. For a whole
   mapping, `diff_populate_filespec` offers a descriptor matching the
   mapped length to the required filter and sends the mapping on refusal.
2. `filter-process.patch` preserves existing pointer bytes in small inputs
   and hashes private snapshots of new content. Failed clones rewind
   the source and truncate the temporary file before copying.
3. `verified-snapshot.patch` can hold the snapshot open through publication.
   Its digest applies only to the same file ID. Before emitting a new
   pointer for an existing object, verify its SHA-256 or confirm a prior
   verification with the service.

### Diagnose digest reuse

**Within one diff**, `diff_fill_oid_info` can hash the pointer for the
patch header, saving a second clean. It needs plain LFS attributes,
a confirmed default store, the same source ID, an unbroken read-handle
oplock and a local object of the expected length. Ambiguous inputs such
as existing pointers return to the filter. Each diff can watch 4,096
files, including small ones.

**Across commands**, `verified-clean.patch` lets diff or status register
sources of at least 1 MiB before snapshotting (`fastgit-preview=1`).
A cold preview allows 250 ms total for service startup, connection and
reply. A direct add only queries a running service. A [busy rebuild](Cache.md#background-rebuilds)
blocks both lookups and publication. Each worktree can track 4,096
sources for three minutes and share object observations.

`fastgit_lfs_clean_v2` exchanges 104 bytes containing both file IDs,
length, ticket and SHA-256. Reuse requires uninterrupted read-handle
oplocks on both files on the same volume. Git LFS opens the object
without write sharing and rechecks with the service. A break, replacement
or failed check forces normal clean even if length and mtime match.

Look for `fastgit-lfs:` in `GIT_TRACE`. A diff hit logs `diff reused`.
Publication logs `clean cached`. A later hit logs both `clean reused`
and `media reused`.

### Follow a smudge request

Checkout and `checkout-index --temp` for merge tools create and close
their own exclusive regular files. [Patch application](../../../apply.c)
and [external diffs](../../../diff.c) do the same through
[`write_worktree_file`](../../../entry.c). These destinations set
`fastgit-destination=1`. Only regular worktree checkout without a
temporary file or path prefix adds `fastgit-checkout=1` and can override
`GIT_LFS_SKIP_SMUDGE`. The worktree and effective store (nearest existing
parent for a new store) must share a fixed ReFS volume. Explicit
`--skip` and extensions retain normal behavior.

Immediate and delayed smudge apply fetch filters and download missing
objects as usual. Git LFS can then offer an OID and file identity.
[`fastgit-lfs.c`](../../../compat/win32/fastgit-lfs.c) resolves the store
from Git's configuration and requests the stream on mismatch. Otherwise
Git clones ranges of up to 64 MiB, tries to include the final partial
cluster and copies any remaining bytes.

- `media-size.patch` requires zero length exactly for the empty object's OID.
  On a size mismatch, check the local SHA-256 before replacement.
  Report a bad pointer and keep a valid object. A download can replace
  a truncated object.
- `local-transfer.patch` handles local remotes and reference stores.
  For eligible ReFS objects, a busy source or failed clone triggers
  a bounded copy with SHA-256 verification before publication.

## Git checkout batches

`fastgit-checkout.c` serves `checkout`, `switch`, `restore`, `reset --hard`
(including `worktree add`) and clone's checkout. It requires
`core.protectNTFS` and an existing LFS object directory on the worktree's
ReFS volume. Trace `fastgit-lfs: worktree` to distinguish two routes.

- **Direct read (`local`).** Offer `fastgit-local-v1` alongside
  `fastgit-file-v1` and `delay` even if clean starts the filter first.
  The first smudge attempt can resolve a canonical three-line pointer
  to a nonempty local object. Git checks size only and reads through
  the same handle without write sharing.
- **Filter offer (`offered`).** Other pointers, missing or busy objects,
  size mismatches and delayed retries go through Git LFS. After path
  selection, Git LFS can still offer an object. Git verifies its
  identity before queuing the handle.

Direct reads require the default store under the common directory.
An explicit `GIT_COMMON_DIR`, ambiguous `commondir`, custom storage,
explicit `--skip`, fetch include or exclude rules, extensions, remote
autodetection, large file warnings or nonempty `GIT_LFS_PROGRESS`
disable them.

Git checks directories and opens sources in index order, resolving
misses before advancing even on first checkout. Up to eight workers
create files exclusively with six clone slots. Git drains writes before
case aliases, parents or children of pending paths, filter changes and
non-regular entries. It updates the index in queue order with post-close
metadata. Both routes count toward the [flush interval](#refs-volume-flushes).
Inspect physical extents to confirm sharing at EOF.

## Git LFS checkout and pull

`git lfs checkout` uses local objects only. Missing content is a
nonfatal skip. For `git lfs pull`, the scanner and download watcher
can both submit writes. [`parallel-checkout.patch`](../lfs/parallel-checkout.patch)
uses eight workers and six clone slots when LFS block cloning is enabled,
no extensions are configured and the worktree and object store share a
fixed ReFS volume. Otherwise checkout stays serial.
The coordinator handles fallback, progress and
index refresh in submission order. Scan, write and index errors
propagate to the exit status. Trace `fastgit-lfs: checkout` for local
writes, fallbacks and flushes.

### Select and expand pointers

1. `sparse-checkout.patch` asks Git to resolve relative `GIT_INDEX_FILE`
   before changing directories. Only the private `ls-files` scan overrides
   `GIT_LITERAL_PATHSPECS` for its attribute pathspec. With full or sparse
   indexes, omit `skip-worktree` entries and nonzero stages before lookup or
   download. Explicit conflict exports use a separate stage lookup.
   Public `ls-files` and `git lfs fetch` stay unchanged.
2. `pointer-base.patch` keeps one previous blob across primary packs
   only if under 1,024 bytes, prefixed with the LFS v1 header and
   verified against its Git object ID. Only an `OFS_DELTA` referencing
   that exact offset in the same open pack can reuse it. Git LFS
   still parses the pointer. Strict FIPS skips this for SHA-1 packs.
3. Serial and parallel readers exclude writers and verify size and
   SHA-256 on the handle used for expansion. At 1 MiB or more, parallel
   readers with matching volume, file ID, OID and size may share an
   in-flight check. It expires before the first handle closes.
   `media-verify.patch` logs `media verified` and bytes for a full check
   here or during clean. Sharing logs `media reused`.
4. `fast-checkout-file.patch` opens a writable single-link pointer
   without write or delete sharing and checks OID and size before
   writing in place. Ineligible paths fall back before writing. On a
   copy failure after cloning, attempt to restore the pointer and
   report the error without replaying checkout.

### Protect the index during a transfer

**Bind the scan to its target.** With `FASTGIT_LFS_SPARSE=1` and
`FASTGIT_LFS_INDEX=2`, the first NUL-terminated record is
`fastgit-lfs-index-v2 <target>`. The 64-digit SHA-256 covers absolute
worktree, Git directory, common directory and index paths plus the
index parent's volume and file ID. Capture it before reading the index
and recheck before emitting the header. A hook can change the directory
during the read. Only filesystems lacking `FileIdInfo` allow a separately
tagged legacy ID. Lock ownership still requires the full ID.

**Validate the selected entries.** For a v2 scan, Git LFS starts
`git update-index --fastgit-lfs-index-v2=<target>` on the first index
record and streams later records to that same process, even across flushes.
Under lock, verify the target before consuming NUL-terminated
`--cacheinfo` records of original mode, Git blob ID and path.
Reject missing, unmerged or `skip-worktree` entries and changed modes
or blobs. Staging an unrelated file may replace the index safely.
Git without v2 support rejects the option before reading stdin. A stock scan without
a header retains newline-separated paths. Incompatible private headers
and legacy private writes fail explicitly.

**Avoid redundant clean calls.** With the standard filter, same-volume
storage and no `GIT_LFS_PROGRESS` log, `index-proof.patch` holds files open
and publishes identity, size and LFS OID in a shared ring by record
number. Check payloads below 1 KiB for nested pointers. Nested or
noncanonical pointers and files of at least 4 GiB with
`lfs.largefilewarning` enabled use normal clean.

`fastgit-lfs-index.c` checks the live Git LFS process, sequence,
identity, size, attributes and indexed pointer before reusing the
blob ID. Missing, expired or mismatched proofs use normal refresh.
With a valid handoff, Trace2 records the number of proof checks
(`lfs/index_lines`), accepted proofs (`lfs/index_verified`) and bytes
covered by those proofs (`lfs/index_bytes`).
Only the exact v2 `update-index` invocation above can defer full refresh
until EOF to avoid scanning pointers mid-write. It requires the worktree
root, a locked index, a valid handoff from the running `git-lfs.exe`
and `core.ignoreStat=false`.

## ReFS volume flushes

Both queues drain every 4,800 successful queued writes. Skips and
serial fallbacks do not count. Only an explicit true value for
[`FASTGIT_LFS_FLUSH`](../PORTABLE.md#batch-writes-and-volume-flushes)
enables volume handles and elevation. At that boundary,
`fastgit-flush.c` or `volume-flush.patch` calls `FlushFileBuffers` on
the fixed ReFS volume. Both callers wait for the flush after each full
batch and after any final partial batch following a full one.

On access denial, the caller can request elevation once for
`fastgit-daemon.exe --flush-volume`. `VolumeFlush.cs` verifies volume
GUID and type and exits on stop, parent exit or idle timeout. After
30 seconds without a reply, retract an unclaimed request and disable
further flushes. For a claimed request wait for completion or helper exit.

The [scheduling experiment](validation/2026-12-19.md#2026-12-19-refs-卷刷新保留同步方案)
found that shorter waits with asynchronous flushing did not establish
a consistent whole-repository gain. The [volume experiment](validation/2026-12-21.md#2026-12-21-refs-整卷刷新改为显式开启)
found lower peak dirty metadata but more stalls in unrelated writes on
the same volume. Flushes are synchronous and off by default.

## Trace Git LFS startup

`version.patch` runs the original command directly for a lone
`version`, `--version` or `-v`. Extra arguments use normal parsing.
Skipping other command registration avoids probing Git's version.
Lazy endpoint discovery avoids repository and remote queries.

For [slow version queries](../PORTABLE.md#git-lfs-version-startup),
[Measure-LfsVersion.ps1](../scripts/Measure-LfsVersion.ps1) matches local
events to Trace2 by child PID and time. Windows creation time comes from
`GetProcessTimes`. Monotonic intervals cover signal and locale setup,
`versionCommand` and cleanup from entry to `main`. Only slow queries
log events. `TestFastGitVersionTiming` simulates the threshold, reversed
clock and busy log.

For checkout, pull and filter startup, `discovered-worktree.patch`
reuses successful `git rev-parse --show-toplevel` discovery to rule
out bare repositories and skip two probes. Changing directories or the
repository environment restores checks when reading `.lfsconfig`.
Bare repositories, failed discovery and supplied roots retain probes.
