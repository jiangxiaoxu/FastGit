set windows-shell := ["pwsh", "-NoLogo", "-NoProfile", "-Command"]

backend := "contrib/fastgit"
tag := trim(read(backend / "VERSION"))
stock := "PortableGit-2.56.1.2-64-bit"
portable := "artifacts/dist/FastGit-" + tag + "-" + stock
base := "artifacts/portable-base/" + stock
managed := "artifacts/managed"

default:
    @just --list

# Fetch or validate the pinned UCRT64 SDK and stock portable distribution.
prepare:
    pwsh -NoProfile -File {{backend}}/scripts/Prepare-Portable.ps1; exit $LASTEXITCODE

# Compile Git itself and check its runtime dependencies.
native: prepare
    pwsh -NoProfile -File {{backend}}/scripts/Build-NativeGit.ps1; exit $LASTEXITCODE

# Compile the pinned Git LFS with ReFS file transfers.
lfs: prepare
    pwsh -NoProfile -File {{backend}}/scripts/Build-Lfs.ps1; exit $LASTEXITCODE

# Run Git LFS protocol and snapshot tests without replacing the binary.
test-lfs: prepare
    pwsh -NoProfile -File {{backend}}/scripts/Build-Lfs.ps1 -Test; \
        exit $LASTEXITCODE

# Build the Windows x64 service and the in-process NativeAOT client.
[working-directory: 'contrib/fastgit']
accelerator:
    dotnet publish src/FastGit/FastGit.csproj -c Release \
        -r win-x64 -p:PublishAot=true -p:FastGitDaemon=true \
        -o ../../{{managed}}/host --nologo; exit $LASTEXITCODE
    dotnet publish src/FastGit/FastGit.csproj -c Release \
        -r win-x64 -p:PublishAot=true -p:FastGitClient=true \
        -o ../../{{managed}}/client --nologo; exit $LASTEXITCODE

# Build the Windows installer, hot update and portable ZIP.
package source="": (portable source) setup

# Create the portable distribution with matching source.
portable $source="": native accelerator lfs
    pwsh -NoProfile -File {{backend}}/scripts/Package-Portable.ps1 \
        -GitExe artifacts/native/git.exe \
        -ClientDll {{managed}}/client/fastgit-client.dll \
        -FastGitExe {{managed}}/host/fastgit-daemon.exe \
        -LfsDirectory artifacts/lfs \
        -SourceArchive ([string]$env:source); exit $LASTEXITCODE

# Compile the installer from the verified portable ZIP.
setup:
    pwsh -NoProfile -File {{backend}}/scripts/Build-Setup.ps1; \
        exit $LASTEXITCODE

# Inspect the real EXE offline and exercise setup's process controls.
test-setup:
    pwsh -NoProfile -File {{backend}}/tests/Setup.ps1 \
        -Dist artifacts/dist; exit $LASTEXITCODE
    pwsh -NoProfile -File {{backend}}/tests/SetupProcesses.ps1 \
        -Root {{portable}}; exit $LASTEXITCODE

# Run the packaged smoke test, named groups or scripts, list, or all.
test-portable $suite="smoke":
    pwsh -NoProfile -File {{backend}}/tests/Run-Portable.ps1 \
        -Root {{portable}} -Git {{base}}/cmd/git.exe -Suite $env:suite; exit $LASTEXITCODE

# Check existing Trace2 events offline. Never replay the recorded commands.
audit-trace $trace_file:
    @$ErrorActionPreference = 'Stop'; \
    & ./{{backend}}/tests/Audit-Trace.ps1 -Path $env:trace_file; exit $LASTEXITCODE

# Test one or more previous ZIPs with one NativeAOT probe build.
[extension(".ps1")]
[positional-arguments]
[script("pwsh", "-NoProfile", "-File")]
test-hot-update *previous:
    $ErrorActionPreference = 'Stop'
    & "{{backend}}/tests/HotUpdate.ps1" -Dist artifacts/dist -PreviousZip $args

# Run fast managed tests or a filter. Use unit for all managed tests, all to include CLI.
test $filter="":
    if ($env:filter) { just --justfile {{backend}}/justfile test $env:filter } \
    else { just --justfile {{backend}}/justfile test }; exit $LASTEXITCODE

# Smoke-test the development CLI, or select comparisons by name.
test-cli $selector="smoke":
    just --justfile {{backend}}/justfile test-cli $env:selector; exit $LASTEXITCODE

# Smoke-test the standalone NativeAOT build, or select comparisons by name.
test-publish $selector="smoke":
    just --justfile {{backend}}/justfile test-publish $env:selector; exit $LASTEXITCODE

# Measure successive edits and native stat refreshes in temporary worktrees.
benchmark-edit $iterations="30" $files="2000":
    pwsh -NoProfile -File {{backend}}/benchmarks/Edit.ps1 \
        -Exe {{portable}}/cmd/git.exe -ReferenceGit {{base}}/cmd/git.exe \
        -Iterations $env:iterations -Files $env:files; exit $LASTEXITCODE

benchmark-refresh $iterations="30" $files="20000":
    pwsh -NoProfile -File {{backend}}/benchmarks/Refresh.ps1 \
        -Exe {{portable}}/cmd/git.exe -ReferenceGit {{base}}/cmd/git.exe \
        -Iterations $env:iterations -Files $env:files; exit $LASTEXITCODE

# Compare native writers and post-write reads in a temporary worktree.
benchmark-writes $files="20000" $iterations="3":
    pwsh -NoProfile -File {{backend}}/benchmarks/Writers.ps1 \
        -Root {{portable}} -Files $env:files \
        -Iterations $env:iterations; exit $LASTEXITCODE

# Compare the real Git entry points without writing the target index.
benchmark $repository iterations="30":
    pwsh -NoProfile -File {{backend}}/benchmarks/Measure.ps1 -Repository $env:repository -Exe {{portable}}/cmd/git.exe -ReferenceGit {{base}}/cmd/git.exe -Iterations {{iterations}} -DiskReference; exit $LASTEXITCODE

# Sample a working repository with a dedicated portable and periodic disk checks.
observe $repository $iterations="10" $interval="60" $check_every="5":
    pwsh -NoProfile -File {{backend}}/benchmarks/Observe.ps1 \
        -Repository $env:repository -Exe {{portable}}/cmd/git.exe \
        -ReferenceGit {{base}}/cmd/git.exe -Iterations $env:iterations \
        -IntervalSeconds $env:interval -CheckEvery $env:check_every; exit $LASTEXITCODE
