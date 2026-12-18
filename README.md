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
[Build and test](contrib/fastgit/BUILD.md) |
[Accelerator source](contrib/fastgit/src/FastGit)

## Try it in one repository

To try FastGit alongside an existing installation, extract the entire
portable ZIP into its own directory. Open PowerShell in that directory
and substitute the path of a local worktree.

```powershell
$git = (Resolve-Path .\cmd\git.exe).Path
$repo = 'D:\Repos\Example'
& $git --version
& $git -C $repo --no-optional-locks status --short -uall
& $git -C $repo fastgit stats --json
& $git -C $repo --no-optional-locks status --porcelain=v2 -uall
& $git -C $repo fastgit stats --full --json
```

The version string includes `(FastGit <version>)`. The first eligible
query starts a daemon and builds a baseline. In a quiet worktree,
`hits` should increase even though the second command changes the
output format. A cold query may take several seconds on a large checkout.

For a new installation or a change of Git for Windows base, use the
full installer. Close active Git operations first. To upgrade a
registered FastGit installation on the same base, choose
**[Hot update](contrib/fastgit/PORTABLE.md#hot-update)** in the installer
or run the smaller Update EXE. Active commands can finish. For a
portable upgrade, extract the new ZIP into a separate directory.

Run `git update` to see the installed FastGit version, the
[latest release][releases] URL and manual upgrade instructions. It works
offline. The installer does not schedule automatic updates.

## What the cache does

- **Git reuses data across commands.** For example, `git diff` can
  reuse clean file checks from `git status`. A compatible
  `git ls-files --others --exclude-standard` can reuse Git's directory
  records. The cache never stores command output or exit codes.
- **Each worktree has its own daemon.** It watches for changes and
  invalidates affected records. Git checks the remaining paths, applies
  ignore rules, attributes and content filters, and fills the cache
  during the same invocation.
- **Git owns staging.** Ordinary `status` can refresh verified file
  metadata. Use `--no-optional-locks` for read-only status.
- **Concurrent writers can queue.** Ordinary `add`, `stage`, `rm` and
  `mv` take turns acquiring the [index lock][locks]. Linked worktrees
  with different indexes can write independently.
- **Reuse requires a valid baseline.** A monitoring gap or an
  incompatible index can require a fresh scan. Git continues locally
  if the cache is unavailable. The standalone `fastgit.exe` forwards
  ordinary commands to the Git on PATH. With stock Git it runs without
  a FastGit cache.

Run these commands at a worktree root with FastGit on your PATH.

| Command | When to use it |
| --- | --- |
| `git fastgit stats` | Compare client and daemon versions without starting or restarting the daemon. |
| `git fastgit stats --json` | Check hits, misses and the last monitoring gap. |
| `git fastgit stats --full --json` | Inspect tracked, directory and index cache counters. |
| `git fastgit logs` | See recent cache fills, slow requests and lock waits. |
| `git fastgit report` | Summarize cache activity, monitoring gaps and lock waits. |
| `git ls-files --others --exclude-standard` | List untracked files. |
| `git fastgit verify --full` | Compare the index and status with Git. |
| `git fastgit restart` | Reopen the service with the current environment. |
| `git fastgit stop` | Release the worktree's cached data. |

For a slow `status`, start with the [activity log][logs]. It survives
daemon restarts. To measure cache reuse across repeated queries, compare
the [counters](contrib/fastgit/PORTABLE.md#worktree-cache) in the same
daemon process.
If a file is missing, try `git check-ignore -v -- <path>` first. A full
verification can take as long as a fresh disk scan.

## Build a package

The [build guide](contrib/fastgit/BUILD.md) lists the Windows SDK,
.NET and compiler prerequisites. Run this command at the root of a
clean checkout.

```powershell
just package
```

The installer, Update EXE and portable ZIP are under `artifacts/dist`.
Their names include the [FastGit version](contrib/fastgit/VERSION) and Git
for Windows release. Verify downloads against the matching
`FastGit-<version>-SHA256SUMS` file. Local builds are unsigned.

During development, [test the affected area](contrib/fastgit/BUILD.md#validation).
Use `just audit-trace <file>` to check cache activity in an existing
[Trace2 event log](contrib/fastgit/BUILD.md#inspecting-cache-reuse) offline.
`just test` runs managed tests except those marked `Category=Slow`.
Use `just test unit` for all managed tests. For a built package,
`just test-portable` runs a smoke test and `just test-portable list`
shows the available groups and scripts.

## Origin and license

This fork is based on [Git for Windows][upstream]. For Git usage see
the [tutorial](Documentation/gittutorial.adoc) and
[everyday Git](Documentation/giteveryday.adoc). For changes to upstream
Git see [CodingGuidelines](Documentation/CodingGuidelines) and
[SubmittingPatches](Documentation/SubmittingPatches).

Git is distributed under the GNU General Public License version 2.
See [COPYING](COPYING) and the notices supplied with each component.
The Windows packages include matching source and runtime notices under
`usr/share/fastgit`.

[upstream]: https://github.com/git-for-windows/git
[releases]: https://github.com/jiangxiaoxu/FastGit/releases/latest
[locks]: contrib/fastgit/PORTABLE.md#index-locks
[logs]: contrib/fastgit/PORTABLE.md#activity-logs
