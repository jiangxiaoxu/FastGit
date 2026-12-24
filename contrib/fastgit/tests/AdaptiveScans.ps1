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
	# Vary the exact key. Use the same broad pathspec for all four
	# feedback samples and no pathspec for the two explicit-rule cases.
	$open = $Step -eq 'recovered'
	$negated = $Step -eq 'negated'
	$command = '--no-optional-locks', 'ls-files', '-oz', '--exclude-standard', '-x', "/$Step/", '-x', '/a/'
	if (!$open) { $command += '-x', '/b/' }
	if ($negated) { $command += '-x', '!/a/' }
	elseif ($Step -ne 'excluded') { $command += '--', '*' }
	$trace = "$sandbox/$Step.jsonl".Replace('\', '/')
	$actual = Invoke-Program $client $command -Environment @{
		GIT_TEST_FSCACHE = '1'
		GIT_TRACE2_EVENT = $trace
	} -ExpectedExit -1
	Assert-Index "FastGit $Step"
	$expected = Invoke-Program $Git $command -Environment @{ GIT_TEST_FSCACHE = '1' }
	Assert-Index "Git $Step"
	Assert-ProgramEqual $actual $expected "directory prefetch $Step"
	$visible = if ($open) { "b/1/1/visible`0" } elseif ($negated) { "a/1/1/visible`0" } else { '' }
	if ($utf8.GetString($expected.Stdout) -cne $visible) { throw "Unexpected Git output for $Step" }

	$excluded = Get-FastGitTraceValue $trace 'directory/prefetch_excluded'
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
	if ($Step -eq 'excluded') {
		if ($excluded -ne 2 * $pagesPerBranch -or $null -ne $request -or $null -ne $workers -or
			$null -ne $candidates -or $null -ne $planned -or $null -ne $attempted) {
			throw "Expected both excluded branches to skip prefetch without starting workers"
		}
		return
	}
	if ($null -ne $excluded -or $request -lt 2 -or $grant -lt 1 -or $grant -gt $request -or
		$contention -ne [int]($grant -lt $request) -or $workers -ne $grant) {
		throw "$Step invalid worker budget. Requested $request, granted $grant, contention $contention, ran $workers"
	}
	$detail = "$Step candidates=$candidates previous=$previous planned=$planned tried=$attempted ready=$ready unused=$unused"
	# The last two scoped reads both see stable zero use. Only the command
	# still excluding every predicted branch may reduce its budget.
	$history = if ($Step -in 'reduced', 'recovered') { 0 } else { $null }
	# The recovered query may have published b/ as shared listings.
	$shared = if ($negated) { Get-FastGitTraceValue $trace 'directory/listings_available' }
	$branches = if ($shared -eq $pagesPerBranch) { 1 } else { 2 }
	$plan = if ($Step -eq 'reduced') { 512 } else { $branches * $pagesPerBranch }
	$used = if ($open -or $negated) { $pagesPerBranch } else { 0 }
	$scopes = Get-FastGitTraceValue $trace 'directory/prefetch_scopes'
	if ($previous -ne $history -or $candidates -ne $branches * $pagesPerBranch -or
		$planned -ne $plan -or $attempted -ne $planned -or $ready -ne $attempted -or
		$unused -ne $ready - $used -or $scopes -ne $branches) {
		$changed = Get-FastGitTraceValue $trace 'directory/prefetch_changed'
		$failure = Get-FastGitTraceValue $trace 'directory/prefetch_watch_error'
		$bypass = Get-FastGitTraceValue $trace 'rebuild_bypass'
		throw "Expected $plan predictions, $used used and $branches watched. $detail scopes=$scopes workers=$workers changed=$changed watchError=$failure bypass=$bypass"
	}
}

function Test-LeafParents([switch]$Blocked) {
	# Drop the daemon's views and RAW1 without changing the exclude OID
	# stored in Git's UNTR. Use the same index and service for both reads.
	[File]::SetLastWriteTimeUtc($exclude, $old.AddMinutes(1 + [int]$Blocked.IsPresent))
	if ($Blocked) {
		[File]::WriteAllText("$repo/.gitignore", "/*`n")
		[File]::SetLastWriteTimeUtc("$repo/.gitignore", $old.AddMinutes(3))
	}
	if ([Directory]::GetLastWriteTimeUtc($repo) -ne $rootTime) { throw 'Root timestamp changed' }
	$step = if ($Blocked) { 'blocked' } else { 'parents' }
	$trace = "$sandbox/$step.jsonl".Replace('\', '/')
	$names = @(Invoke-CheckedListing (@('--no-optional-locks') + $status) $step)
	$metrics = @{}
	$sid = $null
	foreach ($line in [File]::ReadLines($trace)) {
		$event = $line | ConvertFrom-Json -AsHashtable
		$sid ??= $event.sid
		if ($event.sid -ceq $sid -and $event.event -ceq 'data' -and
			$event.category -in 'fastgit', 'read_directory' -and $event.value -match '^\d+$') {
			$metrics[$event.key] = [long]$event.value
		}
	}
	$detail = "$step hits=$($metrics['tracked/hits']) root=$($metrics['directory/reopen_root']) " +
		"rules=$($metrics['gitignore-invalidation']) planned=$($metrics['directory/prefetch_planned']) " +
		"requested=$($metrics['scan/requested_workers']) granted=$($metrics['scan/granted_workers']) " +
		"ran=$($metrics['directory/prefetch_workers'])"
	if ($metrics['tracked/hits'] -ne 2 * $groups * $leaves -or $metrics['directory/hit'] -or
		$metrics['directory/listings_available'] -or $metrics['directory/preload_fscache'] -or
		!$metrics.ContainsKey('directory/untracked_candidates')) {
		throw "Expected a cold UNTR walk with warm tracked entries. $detail"
	}
	if ($Blocked) {
		if ($names.Count -or $metrics['directories-visited'] -ne 1 -or
			$metrics['gitignore-invalidation'] -lt 1 -or $metrics['directory/reopen_root'] -or
			$metrics.ContainsKey('directory/prefetch_candidates') -or $metrics.ContainsKey('directory/prefetch_attempted')) {
			throw "Expected the changed root rule to cancel parent reads. $detail"
		}
	} elseif (($names -join '|') -cne '?? a/1/1/visible|?? b/1/1/visible' -or
		$metrics['directory/reopen_root'] -ne 1 -or $metrics['directory/prefetch_candidates'] -ne 512 -or
		$metrics['scan/requested_workers'] -ne 4 -or $metrics['scan/granted_workers'] -notin 1..4 -or
		$metrics['directory/prefetch_workers'] -ne $metrics['scan/granted_workers'] -or
		$metrics['directory/prefetch_planned'] -ne 512 -or $metrics['directory/prefetched'] -ne 512 -or
		$metrics['directory/prefetch_attempted'] -ne 512 -or $metrics['directory/prefetch_accepted'] -ne 512 -or
		$metrics['directory/prefetch_unused'] -ne 0) {
		throw "Expected all 512 parents of clean leaves to be prefetched and used. $detail"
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
	# Two indexed leaves per parent. One visible file per branch leaves
	# exactly 512 eligible parents, the minimum for a parent batch.
	$groups = 257
	$leaves = 2
	$old = [DateTime]::UtcNow.AddMinutes(-10)
	$pagesPerBranch = 1 + $groups * (1 + $leaves)
	foreach ($branch in 'a', 'b') {
		foreach ($group in 1..$groups) {
			foreach ($leaf in 1..$leaves) {
				$path = "$branch/$group/$leaf"
				[void][Directory]::CreateDirectory("$repo/$path")
				[File]::WriteAllText("$repo/$path/tracked", "base`n")
				[File]::SetLastWriteTimeUtc("$repo/$path/tracked", $old)
			}
		}
	}
	$null = Invoke-Program $Git @('add', '--', 'a', 'b')
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')
	foreach ($branch in 'a', 'b') { [File]::WriteAllText("$repo/$branch/1/1/visible", 'new') }
	# Seed Git's own UNTR once. Keep the root's time fixed and change
	# only the contents of its three-byte rule in the second status read.
	$exclude = "$repo/.git/info/exclude"
	[void][Directory]::CreateDirectory("$repo/.git/info")
	[File]::WriteAllText($exclude, "/.gitignore`n")
	[File]::WriteAllText("$repo/.gitignore", "/x`n")
	[File]::SetLastWriteTimeUtc("$repo/.gitignore", $old)
	[File]::SetLastWriteTimeUtc("$repo/.git/config", $old)
	[Directory]::SetLastWriteTimeUtc($repo, $old)
	$rootTime = [Directory]::GetLastWriteTimeUtc($repo)
	$status = '-c', 'core.untrackedCache=true', '-c', 'status.showUntrackedFiles=all', 'status', '--porcelain=v1', '-z', '-uall'
	$written = Invoke-Program $Git $status
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	if (($stamp - $rootTime).TotalSeconds -lt 1 -or
		$utf8.GetString($written.Stdout) -cne "?? a/1/1/visible`0?? b/1/1/visible`0") {
		throw 'Expected an older root with both untracked names in the stock UNTR seed'
	}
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

	foreach ($step in 'excluded', 'first', 'second', 'reduced', 'recovered', 'negated') { Test-Plan $step }
	if ($seed.journal) {
		Test-LeafParents
		Test-LeafParents -Blocked
		Write-Host 'UNTR parent prefetch and root rule invalidation passed.'
	} else {
		Write-Host 'Skipping UNTR parent prefetch without a journal for tracked hits.'
	}
	Write-Host 'Directory prefetch reduction and recovery passed.'
} finally {
	Remove-TestSandbox @($repo)
}
