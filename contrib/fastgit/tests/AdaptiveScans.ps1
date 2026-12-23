#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$client = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = (Get-Item -LiteralPath "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe").FullName
$Git = (Get-Item -LiteralPath $Git).FullName
if ($Git -eq $client) { throw 'Use official Git as the reference' }
$format = [DriveInfo]::new([Path]::GetPathRoot([Path]::GetTempPath())).DriveFormat
if ($format -ne 'NTFS' -or [Environment]::ProcessorCount -lt 2) {
	Write-Output 'Skipping adaptive directory scans. The test requires NTFS and at least two processors.'
	return
}

function Assert-Index([string]$Step) {
	if ([File]::Exists("$index.lock") -or [File]::GetLastWriteTimeUtc($index) -ne $stamp -or
		![Linq.Enumerable]::SequenceEqual($initial, [File]::ReadAllBytes($index))) {
		throw "$Step changed or locked the index"
	}
}

function Test-Plan([string]$Step) {
	# Each query must miss the exact directory key, but use the same
	# worktree and query flags for prefetch feedback.
	$open = $Step -eq 'recovered'
	$command = '--no-optional-locks', 'ls-files', '-oz', '--exclude-standard', '-x', "/$Step/", '-x', '/a/'
	if (!$open) { $command += '-x', '/b/' }
	$trace = "$sandbox/$Step.jsonl".Replace('\', '/')
	$actual = Invoke-Program $client $command -Environment @{
		GIT_TEST_FSCACHE = '1'
		GIT_TRACE2_EVENT = $trace
	} -ExpectedExit -1
	Assert-Index "FastGit $Step"
	$expected = Invoke-Program $Git $command -Environment @{ GIT_TEST_FSCACHE = '1' }
	Assert-Index "Git $Step"
	Assert-ProgramEqual $actual $expected "directory prefetch $Step"
	$visible = if ($open) { "b/1/1/visible`0" } else { '' }
	if ($utf8.GetString($expected.Stdout) -cne $visible) { throw "Unexpected Git output for $Step" }

	$candidates = Get-FastGitTraceValue $trace 'directory/prefetch_candidates'
	$previous = Get-FastGitTraceValue $trace 'directory/prefetch_previous_permille'
	$planned = Get-FastGitTraceValue $trace 'directory/prefetch_planned'
	$attempted = Get-FastGitTraceValue $trace 'directory/prefetch_attempted'
	$ready = Get-FastGitTraceValue $trace 'directory/prefetched'
	$unused = Get-FastGitTraceValue $trace 'directory/prefetch_unused'
	$request = Get-FastGitTraceValue $trace 'scan/requested_workers'
	$grant = Get-FastGitTraceValue $trace 'scan/granted_workers'
	$contention = Get-FastGitTraceValue $trace 'scan/contention'
	$workers = Get-FastGitTraceValue $trace 'directory/prefetch_workers'
	if ($request -lt 2 -or $grant -lt 1 -or $grant -gt $request -or
		$contention -ne [int]($grant -lt $request) -or $workers -ne $grant) {
		throw "$Step invalid worker budget. Requested $request, granted $grant, contention $contention, ran $workers"
	}
	$detail = "$Step candidates=$candidates previous=$previous planned=$planned tried=$attempted ready=$ready unused=$unused"
	# The last two reads both see stable zero use. Only the command
	# still excluding every predicted branch may reduce its budget.
	$history = if ($Step -in 'reduced', 'recovered') { 0 } else { $null }
	$plan = if ($Step -eq 'reduced') { 512 } else { 2 * $pagesPerBranch }
	$used = if ($open) { $pagesPerBranch } else { 0 }
	$scopes = Get-FastGitTraceValue $trace 'directory/prefetch_scopes'
	if ($previous -ne $history -or $candidates -ne 2 * $pagesPerBranch -or
		$planned -ne $plan -or $attempted -ne $planned -or $ready -ne $attempted -or
		$unused -ne $ready - $used -or $scopes -ne 2) {
		$changed = Get-FastGitTraceValue $trace 'directory/prefetch_changed'
		$failure = Get-FastGitTraceValue $trace 'directory/prefetch_watch_error'
		$bypass = Get-FastGitTraceValue $trace 'rebuild_bypass'
		throw "Expected $plan predictions, $used used and both branches watched. $detail scopes=$scopes workers=$workers changed=$changed watchError=$failure bypass=$bypass"
	}
}

$sandbox = New-TestSandbox
$repo = "$sandbox/tree"
$index = "$repo/.git/index"
$utf8 = [Text.Encoding]::UTF8
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '--template=', '-b', 'main')
	[File]::AppendAllLines("$repo/.git/config", [string[]]@(
		'[core]', 'fscache = true', 'ignoreCase = true', 'preloadIndex = true', 'fsmonitor = false',
		'untrackedCache = false', 'autocrlf = false', '[gc]', 'auto = 0', '[maintenance]', 'auto = false'
	))
	# Keep each directory small enough for one FSCache read.
	$groups = 16
	$leaves = 32
	$pagesPerBranch = 1 + $groups * (1 + $leaves)
	foreach ($branch in 'a', 'b') {
		foreach ($group in 1..$groups) {
			foreach ($leaf in 1..$leaves) {
				$path = "$branch/$group/$leaf"
				[void][Directory]::CreateDirectory("$repo/$path")
				[File]::WriteAllText("$repo/$path/tracked", "base`n")
			}
		}
	}
	$null = Invoke-Program $Git @('add', '--', 'a', 'b')
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')
	foreach ($branch in 'a', 'b') { [File]::WriteAllText("$repo/$branch/1/1/visible", 'new') }
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	# Finish the tracked-only rebuild on the real files before starting
	# any speculative directory read. Leave directory listings cold.
	$warm = '--no-optional-locks', '-c', 'core.fscache=false', 'status', '--porcelain=v1', '-z', '-uno'
	$actual = Invoke-Program $client $warm -ExpectedExit -1
	Assert-Index 'FastGit tracked warmup'
	$expected = Invoke-Program $Git $warm
	Assert-ProgramEqual $actual $expected 'tracked warmup'
	$seed = Get-Stats -Wait
	Assert-Index 'Tracked rebuild'
	if ($expected.Stdout.Length -or !$seed.running -or !$seed.watching -or $seed.rebuilding -or
		$seed.indexEntries -ne 2 * $groups * $leaves -or $seed.directoryMisses -or $seed.rebuildsFailed) {
		throw "Expected a clean tracked tree and cold directories. $($seed | ConvertTo-Json -Compress)"
	}

	foreach ($step in 'first', 'second', 'reduced', 'recovered') { Test-Plan $step }
	Write-Host 'Directory prefetch reduction and recovery passed.'
} finally {
	Remove-TestSandbox @($repo)
}
