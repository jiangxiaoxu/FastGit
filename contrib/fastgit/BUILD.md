# Building Git for Windows with FastGit

[Build](#build) · [Validation](#validation) · [Package layout](#hot-update-packaging) · [GitHub release](#github-release) · [Architecture](docs/Architecture.md)

Run the commands below at the root of the Git fork unless otherwise
specified. For day-to-day use, see the [Windows guide](PORTABLE.md)
or the [Chinese quick start](README.md).

## Build

For a full package, use Windows x64, PowerShell 7.2+,
[just](https://just.systems/) 1.59, a stable [.NET 10 SDK](global.json)
and the Visual Studio C++ desktop toolchain with a Windows SDK for
NativeAOT. For development, build only the component you changed.

| Goal | Command | Result |
| --- | --- | --- |
| Prepare dependencies | `just prepare` | Verify or reuse the [workspace Git SDK](#workspace-git-sdk) and matching Git for Windows. |
| Compile Git | `just native` | Check the executable's runtime dependencies. |
| Rebuild the accelerator | `just accelerator` | Publish the NativeAOT client and daemon. |
| Rebuild Git LFS | `just lfs` | Apply the pinned patches and compile the Go executable. |
| Build a complete distribution | `just package` | Assemble the runtime and create one unsigned installer for both new installations and [hot updates](#hot-update-packaging). |

The build reads [VERSION](VERSION) and prints the installer's SHA-256
digest. [Build-Runtime.ps1](scripts/Build-Runtime.ps1) assembles the
runtime that [Build-Setup.ps1](scripts/Build-Setup.ps1) packages.

- Publish `artifacts/dist/<version>/FastGit-<version>-Git-2.56.1.2-64-bit.exe`
- Run tests and benchmarks against `artifacts/runtime/FastGit-<version>-PortableGit-2.56.1.2-64-bit`

### Matching the source to the package

For releases, run `just package` from a clean checkout. The runtime
builder rejects changes reported by `git status --porcelain` and archives
`HEAD` as `usr/share/fastgit/source.zip`.

To rebuild the **unmodified** source shipped in an installation, extract
that ZIP, open PowerShell in its top-level `Git-2.56.1.2-64-bit` directory
and pass the original ZIP as the only argument.

```powershell
just package 'C:\Program Files\Git\usr\share\fastgit\source.zip'
```

With this argument the builder copies the ZIP unchanged. It checks the
[directory prefix](scripts/Get-PackageNames.ps1) and FastGit version
without comparing the files you compiled. A GitHub source download uses
a different prefix. If you edit the source, commit your changes and
build from that checkout without the ZIP argument.

### Workspace Git SDK

The native and package recipes prepare the workspace UCRT64 toolchain
automatically. The preparation script verifies pinned SHA-256 values
and reuses existing inputs.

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

## Validation

Use the [test selection table](docs/Testing.md) for managed code, CLI,
packaged Git and LFS. Reuse results for the same build and scope.
Documentation edits and version bumps alone need no product tests.

After repackaging, check the source commit, versions and installer
SHA-256 digest against the release inputs and build output. After an
actual upgrade, run `.\cmd\git.exe --version` from the installation
directory to confirm the version without opening the UI.

### Checking documentation

Run [`just check-docs`](scripts/Check-Docs.ps1) from the checkout root
to check local links offline. It reads the working copies of the root
`README.md` and `AGENTS.md`, the Markdown guides in `contrib/fastgit`
and the topics and archives under `docs/`. New files visible to Git
are included. No SDK or FastGit build is needed.

The check uses PowerShell's bundled Markdown parser. It matches paths
case-sensitively, checks headings in these pages and flags links from
[the installed guide](PORTABLE.md) to other local files. It skips raw
HTML and external URLs. Include new files in the commit along with the
links that point to them.

### Choosing cache regression cases

Use the [paired examples](docs/Testing.md#choosing-cache-regression-cases)
to check both successful reuse and rejection when evidence is missing.
Choose [what to measure](docs/Testing.md#measuring-the-affected-operation)
before running [benchmarks](docs/Testing.md#benchmarks). The
[validation archive](docs/validation/README.md) records past tradeoffs.

### Inspecting cache reuse

Start with existing logs. Use `just audit-activity <file>` for service
events or `just audit-trace <file>` for Git Trace2 EVENT data.
The [diagnostics guide](docs/Diagnostics.md#inspecting-cache-reuse)
explains the counters and what each audit can establish.

## Build inputs

This fork starts at the
[Git for Windows v2.56.1.windows.2 tag](https://github.com/git-for-windows/git/tree/v2.56.1.windows.2),
commit `730154c22e58a84361cf27e1c3a7fdfaee756f69`. Git LFS is rebuilt
from the matching 3.8.1 source with the [local patches](lfs/).
See [LFS data paths](docs/LFS.md) for checkout and copy behavior.

`just prepare` covers the SDK and PortableGit. Before building offline,
also cache the installer and LFS inputs below and the NuGet packages
needed to publish the client, daemon and updater for `win-x64`.
The [runtime builder](scripts/Build-Runtime.ps1) reads NativeAOT notices
from the restored package directory.

- `artifacts/sdk/git-sdk-x86_64-minimal.tar.gz`, the [UCRT64 SDK][sdk].
- `artifacts/portable-base/PortableGit-2.56.1.2-64-bit.7z.exe`, from
  the matching [Windows release][release]. Keep the archive even after
  extraction. Installer staging extracts a fresh copy.
- `artifacts/lfs`, populated by [Build-Lfs.ps1](scripts/Build-Lfs.ps1). It verifies
  `go1.27.3.windows-amd64.zip`, `goversioninfo-v1.7.0.zip`,
  `rsrc-v0.10.2.zip` and `git-lfs-vendor-v3.8.1.tar.gz`. The last archive
  and its license ship in `usr/share/fastgit/lfs`. The build applies the
  patches in file name order, then uses local Go tools with the module
  proxy disabled. Only the LFS script accepts `-Offline` to reject
  missing downloads. Neither `just lfs` nor `just package` passes it.
- `artifacts/gfw-installer`, populated by [Prepare-Setup.ps1](scripts/Prepare-Setup.ps1).
  The [build-extra archive][extra] supplies the Git installer sources,
  resources and Inno Setup 7 compiler. Other inputs include 7zr,
  WinToast, Markdown and the release package list.

[sdk]: https://github.com/git-for-windows/git-sdk-64/releases/tag/ci-artifacts
[release]: https://github.com/git-for-windows/git/releases/tag/v2.56.1.windows.2
[extra]: https://github.com/git-for-windows/build-extra/tree/a648f79df5

The SDK release is rolling. If it changes, review its provenance and update
the archive and compiler hashes together in `scripts/Prepare-Portable.ps1`.
The native build uses the C SHA1_DC implementation of SHA-1 and
checks the stripped executable's DLL imports against the stock portable
tree. The root `git.exe` is unstripped. Use the assembled `cmd/git.exe`
for the normal launcher and portable environment.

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

For an optional [ReFS journal reader](docs/Monitoring.md#refs-index-replacements), use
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

### Installer integration

- [Build-Runtime.ps1](scripts/Build-Runtime.ps1) copies
  [PORTABLE.md](PORTABLE.md) to `README.portable`. The installer ships
  that single file as `usr/share/fastgit/README.md`. Keep local links
  within the page. The developer guides are available in `source.zip`.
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

## GitHub release

Before tagging a release, check the assembled Git and compute the
installer digest from the repository root.

```powershell
$names = & ./contrib/fastgit/scripts/Get-PackageNames.ps1
$tag = "v$($names.Tag)"
$installer = "artifacts/dist/$($names.Tag)/$($names.Installer)"
& "./artifacts/runtime/$($names.Runtime)/cmd/git.exe" version --build-options
Get-FileHash -Algorithm SHA256 -LiteralPath $installer |
    Format-List Path, Hash
```

Check both versions, `feature: worktree-accelerator` and the commit
against the intended release build. Tag that commit as `v<version>` and
title the release `FastGit <version> for Windows x64`. Attach only
`$names.Installer`. It also handles hot updates. Include the download
link, digest, supported upgrade paths and changes since the previous
release in the notes.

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

[The Windows workflow](../../.github/workflows/main.yml) runs one
`windows-2025` x64 job only on
`workflow_dispatch`. Use **Run workflow** in the Actions tab to start it.
Pushes, tags and pull requests do not start builds. There is no schedule.
The job puts the pinned reference Git first on PATH. Native builds use
`DEVELOPER=1`. The NativeAOT publish commands run under this directory's
`global.json` to select the .NET 10 SDK.

The job runs packaged tests under `TEMP`. If `GITHUB_WORKSPACE` or
`LOCALAPPDATA` uses a different supported file system (ReFS or NTFS),
it repeats `PortableLfsCow` there. Only ReFS exercises physical block
sharing. The job keeps the installer as a workflow artifact for three days.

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
a development branch, resolve changes at the
[integration points](docs/Architecture.md#integration-points) and
refresh the matching PortableGit URL, digests, build version and
archive names. Review changes to the installer template, process APIs
and file list before repinning their digests. Verify the installer and
the original Git test scripts before distributing. Preserve the stock
launchers and LFS protocol tests when updating those components.
