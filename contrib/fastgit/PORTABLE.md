# FastGit for Windows

Windows x64. Based on Git for Windows 2.56.1.windows.2. The native Git
executable contains the FastGit integration. Git LFS 3.8.1 is included.

## Getting started

Extract the full portable ZIP into a folder of your choice, keeping the
directory structure. In PowerShell, from that folder, run the following.

```powershell
.\cmd\git.exe version --build-options
.\cmd\git.exe -C D:\Repos\Example status -sb
.\cmd\git.exe -C D:\Repos\Example fastgit stats --json
```

The build options include `fastgit: native v1`. The normal Git version string
is unchanged. A client that lets you choose a Git executable can use this
folder's `cmd\git.exe`. The ZIP does not register a service, change PATH,
or require a separate .NET installation.

To use this copy in a single PowerShell session, run the following from
the extracted root. This is optional.

```powershell
$env:Path = (Resolve-Path .\cmd).Path + ';' + $env:Path
git --version
git lfs version
git fastgit --help
```

## Updating an existing copy

Close active Git commands and shells using files in the destination.
Git's own FSMonitor daemon also runs from that directory. If it is using
the files, run `git fsmonitor--daemon stop` from each affected repository
with the old Git before updating. An idle FastGit daemon runs from a private
copy of its executable and can stay running.

For a full update of an unmodified portable deployment, extract the newer
portable ZIP over its root.

The smaller overlay ZIP is for an existing Windows x64 Git for Windows
**2.56.1.windows.2** installation with the same `ucrt64` layout. Back up
the existing directory. Extract into its root, where `cmd`, `bin` and
`ucrt64` already exist, and allow replacement. The overlay keeps the
existing launchers, configuration and LFS installation. It cannot run by
itself. To revert, stop each affected worktree service and restore the
backup. Do not apply this overlay to a different Git version.

## Using the accelerator

Run commands at a worktree root or use Git's `-C` option. The first eligible
request starts a per-user, per-worktree daemon. It stays alive while idle.
The next query checks for filesystem changes and may rebuild an expired
snapshot. Use `git --no-optional-locks status` for a read-only index query.
Ordinary `status` may refresh file metadata. Eligible index writers wait for
a busy lock and back up a stable, abandoned lock before recovering it.
Set `FASTGIT_LOCK_TIMEOUT_MS=0` to use native lock behavior.

```powershell
git fastgit status
git fastgit stats --json
git fastgit verify --full
git fastgit restart
git fastgit stop
```

`git fastgit status` and `git fastgit stats` do not start a daemon. Check
`hits`, `misses`, `gitCalls`, `indexWrites` and `workingSetBytes` in the
JSON report. `cmd\fastgit.exe self` also provides the management commands.
Runtime copies are stored under `%LOCALAPPDATA%\FastGit\runtime`. Worktree
snapshots remain in memory. No repository files store the cache.

## Diagnosing a difference

Set a nonempty `FASTGIT_BYPASS` to run Git's original code without
loading the accelerator, waiting for locks, or starting a FastGit daemon.
Clear the variable to enable acceleration and management commands again.

```powershell
$env:FASTGIT_BYPASS = '1'
try {
    git --no-optional-locks status --porcelain=v2 -uall
} finally {
    Remove-Item Env:FASTGIT_BYPASS
}
```

Git's own FSMonitor and untracked caches still apply in bypass mode.
FastGit verifies worktree baselines with those caches disabled. To compare
the filesystem view directly, also run the following in bypass mode.

```powershell
git --no-optional-locks -c core.fsmonitor=false -c core.untrackedCache=false -c core.fscache=false status --porcelain=v2 -uall
```

Both packages carry the corresponding source in
`usr/share/fastgit/source.zip`. It includes Git, the changes in this fork,
FastGit and the build scripts. See `usr/share/fastgit/COPYING` and the
.NET notices under `usr/share/fastgit/dotnet`. The complete portable
package also includes the original Git for Windows license files.
