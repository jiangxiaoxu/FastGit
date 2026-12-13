# Maintaining FastGit for Windows

This fork starts at the
[Git for Windows v2.56.1.windows.2 tag](https://github.com/git-for-windows/git/tree/v2.56.1.windows.2),
commit `730154c22e58a84361cf27e1c3a7fdfaee756f69`. Git LFS stays at the
version shipped by the matching x64 PortableGit release. See
[PORTABLE.md](PORTABLE.md) for use, updates, bypass and rollback.

## Build

Use Windows x64, PowerShell 7.2+, [just](https://just.systems/), a .NET 10
SDK and the Visual Studio C++ desktop toolchain with a Windows SDK for
NativeAOT. Run these commands at the Git fork root.

```powershell
just prepare
just native
just accelerator
just package
just test-portable
```

`just package` includes the first three steps. Build a release from a clean
commit so each ZIP includes the source that produced it. When rebuilding
an unmodified extracted source archive, pass that ZIP as the argument to
`just package`. The source archive is under `usr/share/fastgit/source.zip`
in both distributions. For a locally changed source archive, first create a
Git repository and commit the sources.

The results go to `artifacts/dist`. The portable ZIP contains the complete
environment. The overlay is for a matching Git for Windows x64 tree. Each
contains the modified Git binaries, client DLL, service, source, notices
and a release fingerprint. `SHA256SUMS` lists archive hashes.

The preparation script checks the official
[PortableGit archive](https://github.com/git-for-windows/git/releases/tag/v2.56.1.windows.2)
and [minimal UCRT64 SDK](https://github.com/git-for-windows/git-sdk-64/releases/tag/ci-artifacts)
before extraction. Preserve the two downloads for offline rebuilds.

- `artifacts/sdk/git-sdk-x86_64-minimal.tar.gz`
- `artifacts/portable-base/PortableGit-2.56.1.2-64-bit.7z.exe`

The SDK release is rolling. If it changes, review its provenance and update
the archive and compiler hashes together in `scripts/Prepare-Portable.ps1`.
The script does not install tools globally. The native build uses a
non-login SDK shell, UCRT64, `NO_RUST=1` and `FASTGIT=1`. This selects the
C SHA1_DC implementation instead of the optional Rust variant. It checks
the stripped executable's imported DLLs against the stock portable tree.
The root `git.exe` is an unstripped build product. Test the assembled
`cmd/git.exe` to include the normal launcher and portable environment.

## Integration points

- `git.c` calls `compat/win32/fastgit.c` after global options and before
  Git changes the process environment. The DLL comes from the same
  distribution as the running program. A missing client, an unsupported
  invocation or a nonempty `FASTGIT_BYPASS` leaves Git on its original path.
- `builtin/commit.c` tries the prepared status query after option and
  pathspec validation. Other eligible builtins use the hook in
  `run_builtin()`. The management entry is `git fastgit`.
- `src/FastGit/NativeClient.cs` exports the two NativeAOT functions.
  `Commands/Route.cs` defines the supported invocations. Read-only status
  accepts a small set of explicit configuration overrides. Other overrides
  stay in Git. Exact snapshots are keyed by arguments and overrides.
- `Service.cs` manages the per-user, per-distribution worktree service.
  It compares release fingerprints before a new request can execute.
  The service image lives in a content-addressed user cache, leaving the
  portable directory replaceable. Native child queries have
  `FASTGIT_BYPASS=1` to prevent re-entry.
- `Repository.cs` owns snapshots. Baselines disable Git's filesystem
  caches. The file watcher and optional USN journal invalidate stale data.
  Uncertain or unsupported operations fall back to Git. A request that
  might have published an index write is never replayed after a lost reply.
- `Index/IndexLock.cs` distinguishes callers waiting on a lock from active
  writers. `Index/IndexWriter.cs` writes verified stat changes without
  changing staged object IDs.

## Validation

```powershell
just test
just test-publish
just test-portable
just benchmark D:\Repos\Example 30
```

The first two commands exercise the development and published backends in
isolated repositories. The packaged suite checks the Git entry point
against the official build, including binary streams, lock contention,
metadata refreshes and aliases. It exercises LFS through a local bare
remote and verifies both ZIP layouts with an isolated PATH.

The benchmark compares the portable and stock Git launchers. It reads
the index before and after, separates cold and warm queries, records
stdout, stderr and exit codes, and compares status to a second reference
with Git's filesystem caches disabled. Stop that worktree's service when
finished if you no longer need it.

## Updating the fork

Fetch the next Git for Windows release tag from `upstream`. Merge it on
a development branch, resolve changes around the entry points above,
and refresh the matching PortableGit URL, digests, build version and
archive names. Verify both layouts and the original Git test scripts
before distributing. Preserve the stock command launchers and the
LFS protocol tests when updating those components.
