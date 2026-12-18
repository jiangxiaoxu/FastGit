#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$names = & "$PSScriptRoot/../scripts/Get-PackageNames.ps1"
$Git = (Get-Item -LiteralPath $Git).FullName
$Exe = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName

function Assert-Version([string]$Program, [string]$Expected) {
	$result = Invoke-Program $Program @('--version')
	$line = [Text.Encoding]::UTF8.GetString($result.Stdout).TrimEnd()
	if ($result.Stderr.Length -or $line -cne $Expected) {
		throw "Expected $Expected from $Program, got $line"
	}
}

$sandbox = New-TestSandbox
$repo = "$sandbox/work tree"
$status = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
try {
	[void][Directory]::CreateDirectory($repo)
	$version = "git version $($names.GitVersion)"
	Assert-Version $Git $version
	Assert-Version $Exe "$version (FastGit $($names.Tag))"

	$null = Invoke-Program $Git @('init', '-q', '-b', 'main')
	[File]::WriteAllText("$repo/tracked", 'base')
	[File]::SetLastWriteTimeUtc("$repo/tracked", [DateTime]::UtcNow.AddHours(-1))
	$null = Invoke-Program $Git @('add', '--', 'tracked')
	$null = Invoke-Program $Git @('-c', 'user.name=Test',
		'-c', 'user.email=a@test.invalid', 'commit', '-qm', 'base')

	# Start both writers from the same index without masking a missed edit.
	$copy = @{ GIT_INDEX_FILE = "$sandbox/reference.index" }
	$index = "$repo/.git/index"
	[File]::Copy($index, $copy.GIT_INDEX_FILE)
	$clean = Invoke-Program $Git $status -Environment $copy
	if ($clean.Stdout.Length) { throw 'Expected a clean fixture' }
	$sample = {
		Assert-ProgramEqual (Invoke-Program $Exe $status) $clean 'clean status'
		$stats = Get-Stats
		if (!$stats.running -or !$stats.watching -or $stats.git -ne $Exe -or
			$stats.clientVersion -cne $names.Tag -or $stats.daemonVersion -cne $names.Tag) {
			throw "Unexpected daemon. $($stats | ConvertTo-Json -Compress)"
		}
		$stats
	}
	$refs = [DriveInfo]::new([Path]::GetPathRoot($sandbox)).DriveFormat -eq 'ReFS'
	if ($refs) { $first = & $sample }
	if ($refs -and !$first.journal) {
		# ReFS without USN may reuse the index, but must rescan the worktree.
		$second = & $sample
		if ($second.pid -ne $first.pid -or $second.journal -or $second.overflows -or
			$second.cleanEntries -or $second.directoryViews -or $second.trackedHits -or
			$second.directoryHits -or $second.directoryMisses -le $first.directoryMisses) {
			throw "Expected a fresh ReFS status without USN. $second"
		}
	} else {
		$hot = Get-HotReadStats $sample
		if (!$hot.directoryHits -or ($hot.journal -and !$hot.trackedHits)) {
			throw "Missing worktree reuse on clean status. $hot"
		}
	}

	[File]::WriteAllText("$repo/tracked", 'edited')
	[File]::WriteAllText("$repo/new file", 'new')
	$dirty = Invoke-Program $Exe $status
	Assert-ProgramEqual $dirty (Invoke-Program $Git $status -Environment $copy) 'edited status'
	if (!$dirty.Stdout.Length) { throw 'Expected changes after editing the worktree' }
	$digest = (Get-FileHash -LiteralPath $copy.GIT_INDEX_FILE).Hash
	if ((Get-FileHash -LiteralPath $index).Hash -ne $digest) {
		throw 'Read-only status changed the index'
	}

	$add = 'add', '--', 'tracked', 'new file'
	$actual = Invoke-Program $Exe $add
	Assert-ProgramEqual $actual (Invoke-Program $Git $add -Environment $copy) 'add'
	if ([File]::Exists("$index.lock")) { throw 'add left index.lock' }
	# Read both on-disk indexes with stock Git, bypassing any cached listing.
	$stage = 'ls-files', '--stage', '-z'
	$entries = Invoke-Program $Git $stage
	Assert-ProgramEqual $entries (Invoke-Program $Git $stage -Environment $copy) 'staged entries'
	$staged = Invoke-Program $Exe $status
	Assert-ProgramEqual $staged (Invoke-Program $Git $status -Environment $copy) 'staged status'

	$null = Invoke-Program $Exe @('fastgit', 'stop')
	if ((Get-Stats).running) { throw "Daemon still active in $repo" }
} finally {
	Remove-TestSandbox @($repo)
}
Write-Host "Portable smoke passed. $version (FastGit $($names.Tag))."
