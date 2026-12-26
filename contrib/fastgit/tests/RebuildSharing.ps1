#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$client = (Get-Item -LiteralPath "$Root/ucrt64/bin/git.exe").FullName
$Exe = (Get-Item -LiteralPath "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe").FullName
$Git = (Get-Item -LiteralPath $Git).FullName
if ($Git -eq $client) { throw 'Use official Git as the reference' }
$format = [DriveInfo]::new([Path]::GetPathRoot([Path]::GetTempPath())).DriveFormat
if ($format -notin 'NTFS', 'ReFS') {
	Write-Output "Skipping rebuild sharing on $format. The test requires NTFS or ReFS."
	return
}

function Assert-Index([string]$Step) {
	if ([File]::Exists("$index.lock") -or [File]::GetLastWriteTimeUtc($index) -ne $stamp -or
		![Linq.Enumerable]::SequenceEqual($initial, [File]::ReadAllBytes($index))) {
		throw "$Step changed or locked the index"
	}
}

function Assert-LiteralSubset([string]$Trace) {
	# A path-limited preview cannot use a whole-tree worker budget, issue
	# a handoff or supplement, or claim work for the other 1,022 entries.
	$expected = @{
		'rebuild_partial' = 1
		'pathspec/literals' = 2
		'pathspec/preload_literals' = 2
		'pathspec/diff_literals' = 2
		'preload/sum_lstat' = 2
		'tracked/hits' = 0
		'tracked/checked' = 2
	}
	$sid = $null
	$begins = 0
	$commands = 0
	foreach ($line in [File]::ReadLines($Trace)) {
		if (!$sid) { $sid = ($line | ConvertFrom-Json).sid }
		if (!$line.Contains('"cmd_name"') -and !$line.Contains('"fastgit"') -and
			!$line.Contains('preload/sum_lstat')) { continue }
		$event = $line | ConvertFrom-Json
		if ($event.sid -cne $sid) { continue }
		if ($event.event -ceq 'cmd_name') {
			if ($event.name -cne 'diff-files') { throw "Unexpected scoped builtin. $line" }
			$commands++
			continue
		}
		if ($event.event -ceq 'region_enter' -and $event.category -ceq 'fastgit') {
			if ($event.label -cne 'tracked-begin') { throw "Unexpected scoped request. $line" }
			$begins++
		}
		if ($event.event -cne 'data' -or ($event.category -cne 'fastgit' -and
			!($event.category -ceq 'index' -and $event.key -ceq 'preload/sum_lstat'))) { continue }
		if (!$expected.ContainsKey($event.key) -or [int]$event.value -ne $expected[$event.key]) {
			throw "Unexpected scoped preview data. $line"
		}
		$expected.Remove($event.key)
	}
	if ($commands -ne 1) { throw "Expected one scoped diff-files, got $commands" }
	if ($begins -ne 1 -or $expected.Count) {
		throw "Expected one scoped Begin. Got $begins, missing $($expected.Keys)"
	}
}

function Read-Tree([string]$Step, [string[]]$Command, [switch]$LiteralSubset) {
	$trace = "$sandbox/$Step.jsonl".Replace('\', '/')
	$actual = Invoke-Program $client $Command -Environment @{ GIT_TRACE2_EVENT = $trace } -ExpectedExit -1
	Assert-Index "FastGit $Step"
	$expected = Invoke-Program $Git $Command
	Assert-Index "Git $Step"
	Assert-ProgramEqual $actual $expected $Step
	if ($LiteralSubset) {
		Assert-LiteralSubset $trace
		return
	}
	[pscustomobject]@{
		Partial = Get-FastGitTraceValue $trace 'rebuild_partial'
		Hits = Get-FastGitTraceValue $trace 'tracked/hits'
		Checked = Get-FastGitTraceValue $trace 'tracked/checked'
		Supplement = Get-FastGitTraceValue $trace 'tracked/supplement'
		FSCache = Get-FastGitTraceValue $trace 'tracked/fscache'
		ByName = Get-FastGitTraceValue $trace 'tracked/by_name'
		Output = [Text.Encoding]::UTF8.GetString($actual.Stdout)
	}
}

function Test-Readers {
	$preview = Get-Stats
	if ($preview.pid -ne $seed.pid -or !$preview.rebuilding -or $preview.rebuildPid) {
		throw "Expected the owner to hold the worker barrier. $($preview | ConvertTo-Json -Compress)"
	}
	# Stats hides cleanEntries until completion. Only a reader's actual
	# hits establish that the service imported a partial owner handoff.
	# The owner saw a dirty file. A later reader can certify it only
	# after a fresh lookup under its own observation window.
	[File]::WriteAllText($file, 'original')
	[File]::SetLastWriteTimeUtc($file, $old)
	$scoped = Read-Tree scoped ($diff + 'tree')
	if ($scoped.Partial -ne 1 -or $scoped.Hits -lt 1 -or $scoped.Checked -lt 2 -or
		$scoped.Hits + $scoped.Checked -ne $count -or $null -ne $scoped.Supplement -or $scoped.Output) {
		throw "Unexpected scoped result. $scoped"
	}
	# Only the previously dirty file and the hard link. Neither has a proof.
	Read-Tree subset (@('--literal-pathspecs') + $diff + @('tree/1', 'tree/2')) -LiteralSubset
	$donor = Read-Tree donor $diff
	if ($donor.Partial -ne 1 -or $donor.Hits -ne $scoped.Hits -or $donor.Supplement -lt 1 -or
		$donor.Hits + $donor.Checked -ne $count -or $donor.Supplement -ne $donor.Checked - 1 -or $donor.Output) {
		throw "Expected newly verified entries only. $donor"
	}
	# The sole remaining miss has a second name outside the worktree.
	# A warm directory walk also checks its first hit. Neither may be
	# submitted as fresh evidence, even when both are unchanged.
	$warm = Read-Tree warm @('-c', 'core.fscache=true', '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall')
	if ($warm.Partial -ne 1 -or $warm.FSCache -ne 2 -or $warm.Checked -ne 2 -or
		$warm.Hits -ne $count - 2 -or $warm.Supplement -ne 0) {
		throw "Expected one parent and one hard link. Hits=$($warm.Hits) checked=$($warm.Checked) FSCache=$($warm.FSCache) supplement=$($warm.Supplement)"
	}
	# diff-files enables FSCache in its preload workers only. A supplement
	# must not replace that enumeration with one Win32 query per miss.
	$next = Read-Tree next (@('-c', 'core.fscache=true') + $diff)
	if ($next.Partial -ne 1 -or $next.Hits -ne $count - 1 -or $next.Checked -ne 1 -or
		$next.FSCache -ne 1 -or $null -ne $next.ByName -or $next.Supplement -ne 0 -or $next.Output) {
		throw "Expected only the hard link to need FSCache verification. $next"
	}
	[File]::WriteAllText($file, 'modified after sharing')
	$changed = Read-Tree changed $diff
	if ($changed.Partial -ne 1 -or $changed.Checked -ne 2 -or $changed.Hits -ne $count - 2 -or
		$changed.Supplement -ne 0 -or $changed.Output -cne "tree/1`0") {
		throw "Expected the contributed entry to be revoked. $changed"
	}
	# Removing a different entry shifts the positions in the live index.
	$null = Invoke-Program $Git @('update-index', '--force-remove', '--', 'tree/0')
	$script:initial = [File]::ReadAllBytes($index)
	$script:stamp = [File]::GetLastWriteTimeUtc($index)
	$replaced = Read-Tree replaced $diff
	if ($replaced.Partial -or $null -ne $replaced.Supplement -or $replaced.Output -cne "tree/1`0") {
		throw "An old preview survived an index replacement. $replaced"
	}
	$null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
	$cancelled = Get-Stats
	if ($owner.HasExited -or $cancelled.pid -ne $seed.pid -or $cancelled.rebuilding -or
		$cancelled.cleanEntries -or $cancelled.rebuildsFailed -ne $seed.rebuildsFailed + 1) {
		throw "Expected the owner job to be cancelled. $($cancelled | ConvertTo-Json -Compress)"
	}
	$donor.Supplement
}

$sandbox = New-TestSandbox
$repo = "$sandbox/main"
$index = "$repo/.git/index"
$file = "$repo/tree/1"
$old = [DateTime]::UnixEpoch.AddYears(50)
$count = 1024
$diff = '--no-optional-locks', 'diff-files', '--name-only', '-z', '--'
try {
	[void][Directory]::CreateDirectory("$repo/tree")
	$null = Invoke-Program $Git @('init', '-q', '--template=', '-b', 'main')
	[File]::AppendAllLines("$repo/.git/config", [string[]]@(
		'[core]', 'fscache = false', 'ignoreCase = true', 'preloadIndex = true', 'fsmonitor = false',
		'untrackedCache = false', 'autocrlf = false', '[gc]', 'auto = 0', '[maintenance]', 'auto = false'
	))
	for ($i = 0; $i -lt $count; $i++) {
		[File]::WriteAllText("$repo/tree/$i", 'original')
		[File]::SetLastWriteTimeUtc("$repo/tree/$i", $old)
	}
	$null = Invoke-Program $Git @('add', '--', 'tree')
	$null = New-Item -ItemType HardLink -Path "$sandbox/alias" -Target "$repo/tree/2"
	[File]::WriteAllText($file, 'initially dirty')
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)

	# Prepare the watch and index only. Keep the isolated start settings
	# for the next Git, whose stdout must remain undrained during the test.
	$settings = @{}
	$listing = 'ls-files', '--stage', '-z'
	$actual = Invoke-Program $client $listing -OnStarted { param($p) $settings.Start = $p.StartInfo }
	Assert-ProgramEqual $actual (Invoke-Program $Git $listing) 'index seed'
	$seed = Get-Stats -Wait
	Assert-Index 'Index seed'
	if (!$seed.running -or !$seed.watching -or $seed.indexEntries -ne $count -or $seed.cleanEntries) {
		throw "Expected only an index. $($seed | ConvertTo-Json -Compress)"
	}
	if (!$seed.journal) {
		Write-Output 'Skipping rebuild sharing. A live journal is required.'
		return
	}

	# Every file is staged. Porcelain v2 fills the stdout pipe after
	# the owner has finished the preload but before the helper can start.
	$status = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uno'
	$want = Invoke-Program $Git $status
	Assert-Index 'Git owner'
	if ($want.Stdout.Length -le 64KB) { throw 'Expected enough output to block the owner' }
	$start = $settings.Start
	$start.ArgumentList.Clear()
	foreach ($arg in $status) { $start.ArgumentList.Add($arg) }
	$owner = [Diagnostics.Process]::Start($start)
	$ownerId = $owner.Id
	$bytes = [MemoryStream]::new()
	$err = [MemoryStream]::new()
	try {
		$owner.StandardInput.Close()
		$errorTask = $owner.StandardError.BaseStream.CopyToAsync($err)
		$stream = $owner.StandardOutput.BaseStream
		$first = [byte[]]::new(1)
		$read = $stream.ReadAsync($first, 0, 1)
		if (!$read.Wait(10000) -or $read.Result -ne 1 -or $owner.HasExited) { throw 'Owner did not block' }
		$bytes.WriteByte($first[0])
		Assert-Index 'FastGit owner'
		$added = Test-Readers
		$outputTask = $stream.CopyToAsync($bytes)
		if (!$owner.WaitForExit(10000) -or !$outputTask.Wait(5000) -or !$errorTask.Wait(5000)) {
			throw 'Owner did not finish after draining stdout'
		}
		Assert-ProgramEqual ([pscustomobject]@{
			ExitCode = $owner.ExitCode; Stdout = $bytes.ToArray(); Stderr = $err.ToArray()
		}) $want 'cancelled owner'
	} finally {
		if (!$owner.HasExited) {
			$owner.Kill($true)
			[void]$owner.WaitForExit(5000)
		}
		$owner.Dispose()
		$bytes.Dispose()
		$err.Dispose()
	}
	Assert-Index 'Cancelled owner'
	$recovery = Read-Tree recovery $diff
	$done = Get-Stats -Wait
	Assert-Index 'Recovery'
	if ($done.pid -ne $seed.pid -or $done.rebuildsCompleted -ne $seed.rebuildsCompleted + 1 -or
		$done.indexEntries -ne $count - 1 -or $done.cleanEntries -ne $count - 3 -or
		$recovery.Partial -or $recovery.Output -cne "tree/1`0") {
		throw "Unexpected recovery after cancellation. $($done | ConvertTo-Json -Compress)"
	}
	$null = Invoke-Program $Exe @('self', 'stop')
	$logs = Invoke-Program $Exe @('self', 'logs', '--limit', '100', '--json')
	$events = [Text.Encoding]::UTF8.GetString($logs.Stdout) | ConvertFrom-Json
	$jobs = @($events | Where-Object {
		$_.kind -eq 'rebuild' -and $_.reason -eq 'cancelled' -and
		$_.pid -eq $seed.pid -and $_.triggerPid -eq $ownerId
	})
	if ($jobs.Count -ne 1 -or $jobs[0].rebuildDetail -ne 'invalidate' -or $jobs[0].workerVerified -ne 0 -or
		$jobs[0].foregroundOffers -ne 4 -or $jobs[0].foregroundBatches -ne 1 -or
		$jobs[0].foregroundVerified -ne $added -or $jobs[0].foregroundRejected -ne 3 -or
		$jobs[0].foregroundRejectReason -ne 'no records') {
		throw "Expected one accepted and three empty contributions. $($jobs | ConvertTo-Json -Compress)"
	}
	Write-Host 'Foreground rebuild sharing, revocation and cancellation passed.'
} finally {
	Remove-TestSandbox @($repo)
}
