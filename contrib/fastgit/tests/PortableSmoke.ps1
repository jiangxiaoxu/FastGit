#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
Add-Type -Path "$PSScriptRoot/FastGit.Tests/TraceAudit.cs"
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
$trace = @{
	GIT_TRACE2_EVENT = "$sandbox/events.jsonl".Replace('\', '/')
	GIT_TRACE2_EVENT_NESTING = '8'
}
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
	# Keep the real reads and the single write in one trace. Only the
	# diagnostic between the two clean reads waits for the initial fill.
	foreach ($pass in 'cold', 'hot') {
		$result = Invoke-Program $Exe $status -Environment $trace
		Assert-ProgramEqual $result $clean "$pass status"
		if ($pass -eq 'cold') {
			$cold = Get-Stats -Wait
			Assert-InitialRebuild $cold $trace.GIT_TRACE2_EVENT
		}
	}
	$stats = Get-Stats
	$reads = [FastGit.TraceAudit]::Read([File]::ReadLines($trace.GIT_TRACE2_EVENT))
	if (!$stats.running -or !$stats.watching -or $stats.git -ne $Exe -or $stats.pid -ne $cold.pid -or
		$stats.startedAt -ne $cold.startedAt -or $stats.rebuilding -or
		$stats.rebuildsStarted -ne $cold.rebuildsStarted -or $reads.RebuildBypasses -ne $cold.rebuildBypasses -or
		$stats.clientVersion -cne $names.Tag -or $stats.daemonVersion -cne $names.Tag) {
		throw "Unexpected daemon. $($stats | ConvertTo-Json -Compress)"
	}
	$refs = [DriveInfo]::new([Path]::GetPathRoot($sandbox)).DriveFormat -eq 'ReFS'
	$fallback = $refs -and !$stats.journal
	if ($fallback) {
		# ReFS without USN may reuse the index, but must rescan the worktree.
		if ($stats.overflows -or $stats.cleanEntries -or $stats.directoryViews -or
			$stats.trackedHits -or $stats.directoryHits -or $stats.directoryMisses -lt 2) {
			throw "Expected two fresh ReFS reads without USN. $stats"
		}
	} elseif (!$reads.DirectoryHits -or ($stats.journal -and
		($reads.RebuildBypasses -ne 1 -or $reads.TrackedHits -ne 1 -or $reads.TrackedChecked -ne 0))) {
		throw "Missing worktree reuse on clean status. $($reads | ConvertTo-Json -Compress)"
	}

	[File]::WriteAllText("$repo/tracked", 'edited')
	[File]::WriteAllText("$repo/new file", 'new')
	$dirty = Invoke-Program $Exe $status -Environment $trace
	Assert-ProgramEqual $dirty (Invoke-Program $Git $status -Environment $copy) 'edited status'
	if (!$dirty.Stdout.Length) { throw 'Expected changes after editing the worktree' }
	$digest = (Get-FileHash -LiteralPath $copy.GIT_INDEX_FILE).Hash
	if ((Get-FileHash -LiteralPath $index).Hash -ne $digest) {
		throw 'Read-only status changed the index'
	}

	$add = 'add', '--', 'tracked', 'new file'
	$actual = Invoke-Program $Exe $add -Environment $trace
	Assert-ProgramEqual $actual (Invoke-Program $Git $add -Environment $copy) 'add'
	if ([File]::Exists("$index.lock")) { throw 'add left index.lock' }
	# Read both on-disk indexes with stock Git, bypassing any cached listing.
	$stage = 'ls-files', '--stage', '-z'
	$entries = Invoke-Program $Git $stage
	Assert-ProgramEqual $entries (Invoke-Program $Git $stage -Environment $copy) 'staged entries'
	$staged = Invoke-Program $Exe $status -Environment $trace
	Assert-ProgramEqual $staged (Invoke-Program $Git $status -Environment $copy) 'staged status'

	$audit = [FastGit.TraceAudit]::Read([File]::ReadLines($trace.GIT_TRACE2_EVENT))
	if ($audit.Malformed -or $audit.Incomplete -or $audit.Violations -or
		$audit.StatusCommands -ne 4 -or $audit.StatusPrintedOnce -ne 4 -or $audit.StatusWrites -or
		$audit.AddCommands -ne 1 -or $audit.AddWrites -ne 1) {
		throw "Unexpected execution trace. $($audit | ConvertTo-Json -Compress)"
	}
	$null = Invoke-Program $Exe @('fastgit', 'stop')
	if ((Get-Stats).running) { throw "Daemon still active in $repo" }
} finally {
	Remove-TestSandbox @($repo)
}
Write-Host "Portable smoke passed. $version (FastGit $($names.Tag))."
