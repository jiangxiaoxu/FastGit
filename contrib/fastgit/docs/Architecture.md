# FastGit architecture

Git owns each command from argument parsing to output and index writes.
FastGit keeps verified worktree and index data across commands. A cache
miss leaves the work with the Git process already serving the caller.
Neither command output nor exit codes go into the cache.

[Windows user guide](../PORTABLE.md) · [Build and release](../BUILD.md) · [Tests](Testing.md) · [Diagnostics](Diagnostics.md) · [Validation history](validation/README.md)

## Integration points

| Area | Source files | Behavior and fallback |
| --- | --- | --- |
| Which files Git checks, in what order | [Preload workers](../../../preload-index.c) and [Windows preload](../../../compat/win32/fastgit-preload.c) | [Native cache users](Native.md#native-cache-users) |
| Directory traversal and ignore rules | [Git's directory walk](../../../dir.c) and [Windows directory integration](../../../compat/win32/fastgit-dir.c) | [Directory views and UNTR](Native.md#directory-views-and-untr) |
| Client calls and service replies | [Native client](../src/FastGit/NativeCache.cs) and [wire format](../src/FastGit/CacheProtocol.cs) | [Cache protocol](Cache.md#cache-protocol) |
| Overlapping readers and background scans | [Rebuild coordinator](../src/FastGit/Service.Rebuild.cs) and [handoff](../src/FastGit/TrackedHandoff.cs) | [Background rebuilds](Cache.md#background-rebuilds) |
| Removed paths, hard links and monitoring gaps | [Worktree events](../src/FastGit/WorktreeEvents.cs) and [observation](../src/FastGit/Monitoring/Observation.cs) | [Monitoring](Monitoring.md) |
| Replacing or writing the index | [Index transitions](../src/FastGit/IndexChanges.cs) and [Git index I/O](../../../read-cache.c) | [Index writers](Native.md#index-writers) and [delayed ReFS deletions](Monitoring.md#refs-index-replacements) |
| File copies, LFS clean and checkout | [Windows copy path](../../../compat/win32/fastgit-copy.c) and [LFS patches](../lfs/) | [ReFS copies and Git LFS](LFS.md) |
| Runtime layout and upgrades | [Runtime assembly](../scripts/Build-Runtime.ps1) and [updater](../src/FastGit.Update/) | [Hot update packaging](../BUILD.md#hot-update-packaging) |

## Process startup

[git.c](../../../git.c) calls `fastgit_prepare` after parsing global
options. Direct `git-<command>.exe` invocations reach the same code.
[fastgit.c](../../../compat/win32/fastgit.c) loads
`ucrt64/bin/fastgit-client.dll` from the running distribution. A missing
client, a pending update or a nonempty `FASTGIT_BYPASS` disables caching.

[NativeClient.cs](../src/FastGit/NativeClient.cs) exports
`fastgit_prepare_v3`. Only `git fastgit` management and candidate
writers pass arguments to it. Readers initialize it with an empty
argument list. Git resolves revisions and pathspecs, runs filters and
formats results in the usual builtin.

The standalone [CLI](../src/FastGit/Program.cs) recognizes `self`
management commands. [Git.Forward](../src/FastGit/Git.cs) passes
ordinary arguments to the selected Git with the caller's working
directory and streams. Stock Git has no native cache hooks.

### CPU policy

At `cmd_main`, Git calls `SetPriorityClass` only for recognized
`FASTGIT_PRIORITY` values. [DaemonProcess.cs](../src/FastGit/DaemonProcess.cs)
uses the same mapping for `CreateProcessW` and omits the priority class
flag by default. On a single-group heterogeneous CPU,
`FASTGIT_AFFINITY=efficiency` intersects the process mask with the
lowest efficiency class. A new daemon inherits the mask. The standalone
CLI applies the policy in [CpuAffinity.cs](../src/FastGit/CpuAffinity.cs)
before starting children. The upstream launchers stay unchanged.
[PortablePriority.ps1](../tests/PortablePriority.ps1) checks both Git
binaries and compares service reports to Windows CPU sets and process
properties. See [CPU scheduling](../PORTABLE.md#cpu-scheduling).

## Following a worktree read

1. Git reads the index. The service checks the worktree, build, index
   identity and request key before lending data. A bit in a tracked
   bitmap refers to a position in that particular index.
2. Git checks unresolved files and directories. A complete list of
   names and types can save a directory read. Git still applies the
   current pathspec and ignore rules. A listing alone cannot establish
   that a file is unmodified.
3. The service tracks changes since each reader's observation began.
   [CacheFills.cs](../src/FastGit/CacheFills.cs) keeps that history
   even when a different reader drained the notifications.
   [Repository.cs](../src/FastGit/Repository.cs) validates a batch
   against its own ticket and excludes borrowed matches from new proof.
4. On replacement, validate the new index before migrating any
   eligible results. Apply an in-flight batch at its original positions.
   Only entries with matching persisted fields can carry over. A loss
   of monitoring coverage invalidates the observation and its tickets.

The producer's lifetime, permission to publish another batch and
validity of previously accepted results are separate decisions.
For example, a reader can exit before a rebuild finishes. Later
readers may still use its accepted checks if the service can verify
the root, index and intervening changes. A new write can revoke those
checks at any time.

Git also owns the serialized index. `read-cache.c` can reserve a
whole v2 or v3 entry in the hash buffer. `sha1dc_git.c` prefers the
accelerated collision-detecting SHA-1 backend for eligible builtins.
Explicit backend selection takes precedence. Checksums remain enabled.

## Changing a reuse rule

Start with the [existing trace or activity log](Diagnostics.md#inspecting-cache-reuse).
Identify who produced the data and what could invalidate it before
the next use. Pick a [paired regression case](Testing.md#choosing-cache-regression-cases)
and check the operation that follows the change. The
[validation archive](validation/README.md) includes counterexamples
and measurements from earlier builds.
