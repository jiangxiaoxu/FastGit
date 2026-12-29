# FastGit for Windows

FastGit is an independent Windows x64 build of [Git for Windows][upstream]
by **jiangxiaoxu**. Its in-memory cache helps Git skip repeated file
checks and directory walks in large repositories. Git parses each
command, generates its output and handles every index write.

Use the usual `git` commands. An editor or build tool can use the same
cache by pointing at the same installation's `cmd\git.exe`. Git Bash,
Git CMD and Git LFS are included.

On ReFS, the bundled Git LFS can share blocks between large working
files and local objects during ordinary `git add` and checkout. See
[Git LFS on ReFS](contrib/fastgit/PORTABLE.md#git-lfs-on-refs) for
requirements and fallback behavior.

[Download FastGit for Windows x64][releases] |
[Install and update](contrib/fastgit/PORTABLE.md) |
[中文指南](contrib/fastgit/README.md) |
[Build](contrib/fastgit/BUILD.md) |
[Developer guide](contrib/fastgit/docs/Architecture.md)

## Try it in one repository

Download the [Windows x64 installer][releases]. Close active Git commands
before [full setup](contrib/fastgit/PORTABLE.md#full-setup), including
when switching from stock Git. To upgrade a registered FastGit installation
on the same Git for Windows base, choose
**[Hot update](contrib/fastgit/PORTABLE.md#hot-update)** when offered.
Running commands can finish. Wait for the update to finish before
starting new commands.

Open PowerShell in the installation directory. Using the executable
directly lets you try it even if another Git comes first on `PATH`.
Replace `D:\Repos\Example` with the root of a local worktree.

```powershell
$git = (Resolve-Path .\cmd\git.exe).Path
$repo = 'D:\Repos\Example'
& $git --version
& $git -C $repo --no-optional-locks status -sb -unormal
& $git -C $repo fastgit stats --wait --full --json |
    ConvertFrom-Json | Format-Table running, pid, startedAt, trackedHits, directoryHits
```

Look for `(FastGit <version>)` in the version string. If plain
`git --version` shows a different build, point your editor at the path
in `$git` or put this installation's `cmd` directory first on `PATH`.
The offline guide is in `usr\share\fastgit\README.md` under the installation.

The first `status` can check files while the daemon starts. The daemon
can rebuild the cache after `status` exits. Only `stats --wait` waits
for that work. Run the stats command again after your next Git query.
Compare rows with `running` true and matching `pid` and `startedAt`.
Increases in the two hit counters show how many requests the daemon
served from each cache. A request can cover many files.
See [Read the counters](contrib/fastgit/PORTABLE.md#read-the-counters).

Run `& $git update` to see the installed FastGit version, the
[latest release][releases] URL and manual upgrade instructions. It works
offline. The installer does not schedule automatic updates.

## What the cache does

- **Git reuses data across commands.** For example, `git diff` can
  reuse clean file checks from `git status`. A compatible
  `git ls-files --others --exclude-standard` can reuse Git's directory
  records. The cache never stores command output or exit codes.
- **Each worktree has its own daemon.** It watches for changes and
  invalidates affected records. During a rebuild, Git can reuse file
  checks from the read-only helper and other readers. It checks the
  remaining files itself. The daemon normally stays running. In a
  [small temporary worktree](contrib/fastgit/PORTABLE.md#manage-the-service)
  it can exit after five idle minutes.
- **Git owns staging.** Ordinary `status` can refresh verified file
  metadata. Use `--no-optional-locks` for read-only status.
- **Concurrent writers can queue.** Commands such as `git add` and
  `git mv` take turns acquiring the [index lock][locks]. Linked
  worktrees with different indexes can write independently.
- **Reuse requires a valid baseline.** A monitoring gap or an
  incompatible index can require a fresh scan. Git continues locally
  if the cache is unavailable. The standalone `fastgit.exe` forwards
  ordinary commands to the Git on PATH. With stock Git it runs without
  a FastGit cache.

Run these commands at a worktree root with FastGit first on your PATH.
From the PowerShell example above, replace `git` with `& $git -C $repo`.

| Command | When to use it |
| --- | --- |
| `git fastgit stats` | Compare client and daemon versions without starting or restarting the daemon. |
| `git fastgit stats --json` | Check hits, misses and the last monitoring gap. |
| `git fastgit stats --full --json` | Inspect tracked, directory and index cache counters. |
| `git fastgit cache rebuild` | Clear the cache and queue a background scan using the repository's settings. |
| `git fastgit stats --wait --full` | Wait for a current background rebuild and inspect its result. |
| `git fastgit logs` | Inspect recent command samples, cache fills and lock waits. |
| `git fastgit report` | Compare foreground timings and see why background rebuilds ran and how they ended. |
| `git ls-files --others --exclude-standard` | List untracked files. |
| `git fastgit verify --full` | Compare the index and status with Git. |
| `git fastgit restart` | Reopen the service with the current environment. |
| `git fastgit stop` | Release the worktree's cached data. |

For a slow `status`, run `git fastgit report` at the worktree root.
Compare samples during a rebuild with the first reader offered data
afterward. [Follow a rebuild][logs] by its ID to check what Git reused.
The log survives daemon restarts. Ordinary fast hits are omitted, so
use the [counters](contrib/fastgit/PORTABLE.md#read-the-counters) for
overall activity in the same daemon process.
If a new file is missing from `status`, try `git check-ignore -v -- <path>`.
For an unexpected result on a tracked file, start with
[`git fastgit check -- <path>`](contrib/fastgit/PORTABLE.md#check-a-worktree).
A full verification can take as long as a fresh disk scan.

## Build a package

The [build guide](contrib/fastgit/BUILD.md) lists the Windows SDK,
.NET and compiler prerequisites. Run this command at the root of a
clean checkout.

```powershell
just package
```

The build writes one installer to `artifacts/dist/<version>/` and
prints its SHA-256 digest. The file name includes the
[FastGit version](contrib/fastgit/VERSION) and Git for Windows release.
Local builds are unsigned.

For development, start with the [integration points](contrib/fastgit/docs/Architecture.md#integration-points)
and [accelerator source](contrib/fastgit/src/FastGit). Choose
[tests for the affected area](contrib/fastgit/docs/Testing.md).
To investigate a slow command, [inspect existing logs](contrib/fastgit/docs/Diagnostics.md#inspecting-cache-reuse)
and check the [recorded experiments](contrib/fastgit/docs/validation/README.md)
for similar workloads.

## Origin and license

This fork is based on [Git for Windows][upstream]. For Git usage see
the [tutorial](Documentation/gittutorial.adoc) and
[everyday Git](Documentation/giteveryday.adoc). For changes to upstream
Git see [CodingGuidelines](Documentation/CodingGuidelines) and
[SubmittingPatches](Documentation/SubmittingPatches).

Git is distributed under the GNU General Public License version 2.
See [COPYING](COPYING) and the notices supplied with each component.
The installer includes matching source and runtime notices under
`usr/share/fastgit`.

[upstream]: https://github.com/git-for-windows/git
[releases]: https://github.com/jiangxiaoxu/FastGit/releases/latest
[locks]: contrib/fastgit/PORTABLE.md#index-locks
[logs]: contrib/fastgit/PORTABLE.md#follow-a-rebuild
