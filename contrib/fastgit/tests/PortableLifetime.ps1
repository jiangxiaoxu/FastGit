#requires -Version 7.2
using namespace System.IO

param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$git = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$direct = (Get-Item -LiteralPath "$Root/ucrt64/bin/git.exe").FullName
$daemon = 'fastgit-daemon'
$manager = "$Root/ucrt64/libexec/fastgit/$daemon.exe"
$image = Get-Item -LiteralPath $manager
if ($image.VersionInfo.FileDescription -cne 'FastGit Daemon') {
	throw 'Unexpected Task Manager description for the daemon'
}
$Exe = $image.FullName
$query = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
$stamp = [DateTime]::UnixEpoch.AddYears(51)

function Get-TestWorktree([string]$Name) {
	$path = [Path]::GetFullPath($Name, $sandbox)
	if ([Path]::GetDirectoryName($path) -ne $sandbox) {
		throw "Unexpected worktree path $path"
	}
	$path
}

function Get-WorktreeStats([string]$Path, [switch]$Wait) {
	Get-Stats $Path $git -Environment $isolated -Wait:$Wait
}

function Write-VolumeStats([string]$Step, $Stats) {
	$fields = 'pid', 'watching', 'journal', 'baselineStarts', 'overflows',
		'lastGap', 'lastGapDetail', 'lastInvalidation', 'cachedOutsideParents',
		'outsideParentHits', 'journalPagesPrefetched', 'journalPagesReused',
		'indexEntries', 'cleanEntries', 'trackedHits', 'trackedMisses',
		'directoryHits', 'directoryMisses', 'rejectedPublishes'
	$data = $Stats | Select-Object -Property $fields | ConvertTo-Json -Compress
	Write-Host "USN $Step $data"
}

function New-TestRepository([string]$Path, [string]$Marker) {
	[void][Directory]::CreateDirectory($Path)
	$init = 'init', '-q', '-b', 'main'
	$null = Invoke-Program $git $init $Path $isolated
	$null = Invoke-Program $git @('--version') $Path $isolated
	$parse = 'rev-parse', '--show-toplevel'
	$null = Invoke-Program $git $parse $Path $isolated
	if ((Get-WorktreeStats $Path).running) {
		throw "Started a daemon without a query in $Path"
	}

	[File]::WriteAllText("$Path/tracked.txt", $Marker)
	[File]::SetLastWriteTimeUtc("$Path/tracked.txt", $stamp)
	$null = Invoke-Program $git @('add', 'tracked.txt') $Path $native
	$commit = '-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm', 'base'
	$null = Invoke-Program $git $commit $Path $native
	[File]::WriteAllText("$Path/$Marker.txt", 'untracked')
}

function Get-ActiveDaemon([string]$Path, [string]$Marker, $Result) {
	$expected = [pscustomobject]@{
		ExitCode = 0
		Stdout = [Text.Encoding]::UTF8.GetBytes("? $Marker.txt`0")
		Stderr = [byte[]]@()
	}
	Assert-ProgramEqual $Result $expected "first status in $Path"
	$stats = Get-WorktreeStats $Path -Wait
	Assert-InitialRebuild $stats
	if (!$stats.running -or !$stats.watching -or $stats.root -ne $Path -or
		!$stats.baselineStarts -or $stats.indexEntries -ne 1 -or
		!$stats.directoryMisses -or ($stats.journal -and !$stats.cleanEntries)) {
		$info = $stats | ConvertTo-Json -Compress
		throw "Missing initial cache data in $Path. $info"
	}
	$process = Get-Process -Id $stats.pid
	$processes.Add($process)
	if ($process.ProcessName -ne $daemon) {
		throw "Unexpected daemon image for PID $($stats.pid)"
	}
	# The idle service must not pin the index or tracked data.
	$index = [Path]::GetFullPath($stats.indexPath)
	if (!$index.StartsWith("$sandbox\", 'OrdinalIgnoreCase')) {
		throw "Index outside the test directory: $index"
	}
	foreach ($file in $index, "$Path/tracked.txt") {
		[File]::Open($file, 'Open', 'Read', 'None').Dispose()
	}
	$process
}

function Test-IdleEviction([string]$Path, [int]$DaemonId, [int]$TimeoutMs) {
	$timer = [Diagnostics.Stopwatch]::new()
	function Get-IdleReadStats([string[]]$Options, [int]$Evictions) {
		$expected = Invoke-Program $direct $Options $Path $native
		$sample = {
			$timer.Restart()
			$actual = Invoke-Program $direct $Options $Path $isolated
			Assert-ProgramEqual $actual $expected "idle test $Options"
			Get-WorktreeStats $Path
		}
		if ($refs -and $Options -contains 'status' -and !(Get-WorktreeStats $Path).journal) {
			# An idle daemon also reports no journal. Check the new
			# watch before expecting either reuse or disk-only reads.
			$cold = Wait-ReadRebuild (& $sample)
			$stats = & $sample
			if (!$stats.journal -and ($stats.cleanEntries -or $stats.directoryViews -or
				$stats.directoryMisses -le $cold.directoryMisses -or
				$stats.directoryHits -ne $cold.directoryHits)) {
				throw "Expected a fresh ReFS read without USN. $stats"
			}
		} else {
			$stats = Get-HotReadStats $sample
		}
		if (!$stats.watching -or $stats.pid -ne $DaemonId -or
			$stats.idleTimeoutMs -ne $TimeoutMs -or
			$stats.idleEvictions -ne $Evictions) {
			throw "Unexpected daemon after $Options. $stats"
		}
		$stats
	}

	# Prime the index as well as status. Only the first query supplied
	# the timeout, so subsequent clients must keep the daemon setting.
	$list = 'ls-files', '--stage', '-z'
	$listed = Get-IdleReadStats $list 0
	$before = Get-IdleReadStats $query 0
	if (!$listed.indexHits -or $before.indexEntries -ne 1 -or
		(($before.journal -or !$refs) -and (!$before.observedAt -or !$before.directoryViews -or
			!$before.directoryBytes -or $before.directoryHits -le $listed.directoryHits)) -or
		($before.journal -and ($before.cleanEntries -ne 1 -or
			$before.trackedHits -le $listed.trackedHits))) {
		throw "Expected cached index, directory and tracked data before idle. $before"
	}

	# Neither notifications nor continuous passive stats should keep
	# the snapshot alive. Poll across the service health check interval.
	$peakBatch = $before.peakBatchBytes
	$peakQueue = $before.peakQueueBytes
	while ($true) {
		[File]::AppendAllText("$Path/tracked.txt", '.')
		$idle = Get-WorktreeStats $Path
		if (!$idle.running -or $idle.pid -ne $DaemonId) {
			throw "Lost the idle daemon. $idle"
		}
		if (!$idle.watching) { break }
		$peakBatch = [Math]::Max($peakBatch, $idle.peakBatchBytes)
		$peakQueue = [Math]::Max($peakQueue, $idle.peakQueueBytes)
		if ($timer.ElapsedMilliseconds -gt $TimeoutMs + 6000) {
			throw "Idle snapshot still active. $idle"
		}
		Start-Sleep -Milliseconds 75
	}
	if ($timer.ElapsedMilliseconds -lt $TimeoutMs - 50 -or
		$idle.backgroundBatches -le $before.backgroundBatches -or
		$idle.peakBatchBytes -lt $peakBatch -or
		$idle.peakQueueBytes -lt $peakQueue -or
		$idle.idleEvictions -ne 1 -or
		$idle.indexEntries -or $idle.cleanEntries -or
		$idle.directoryViews -or $idle.directoryBytes -or
		$idle.lastInvalidation -cne 'idle timeout' -or
		$idle.journal -or $idle.watchBufferBytes -or
		$null -ne $idle.indexPath -or $null -ne $idle.observedAt) {
		throw "Unexpected idle eviction. $idle"
	}
	foreach ($name in 'hits', 'misses', 'baselineStarts', 'generation',
		'trackedHits', 'trackedMisses', 'trackedPublishes', 'directoryHits',
		'directoryMisses', 'directoryPublishes', 'indexHits', 'indexMisses') {
		if ($idle.$name -ne $before.$name) {
			throw "Idle changed $name from $($before.$name) to $($idle.$name)"
		}
	}

	# Change the index and untracked names while no watch exists.
	[File]::WriteAllText("$Path/after.txt", 'staged after eviction')
	[File]::SetLastWriteTimeUtc("$Path/after.txt", $stamp)
	$null = Invoke-Program $direct @('add', 'after.txt') $Path $isolated
	[File]::WriteAllText("$Path/fresh.txt", 'untracked after eviction')
	$written = Get-WorktreeStats $Path
	if ($written.pid -ne $DaemonId -or $written.watching -or
		$written.writerChecks -ne $idle.writerChecks -or
		$written.baselineStarts -ne $idle.baselineStarts) {
		throw "Writer revived an idle snapshot. $written"
	}
	$index = $before.indexPath
	$bytes = [File]::ReadAllBytes($index)
	$mtime = [File]::GetLastWriteTimeUtc($index)
	$hot = Get-IdleReadStats $query 1
	if ($hot.indexPath -ne $index -or
		$hot.baselineStarts -le $idle.baselineStarts -or
		$hot.indexEntries -ne 2 -or $hot.directoryMisses -le $idle.directoryMisses -or
		(($hot.journal -or !$refs) -and (!$hot.observedAt -or $hot.directoryHits -le $idle.directoryHits)) -or
		($hot.journal -and ($hot.cleanEntries -ne 1 -or
			$hot.trackedMisses -le $idle.trackedMisses))) {
		throw "Missing cache rebuild after idle. $hot"
	}
	$listed = Get-IdleReadStats $list 1
	if ($listed.indexHits -le $hot.indexHits) { throw 'Expected the new index to be reused' }
	if ($mtime -ne [File]::GetLastWriteTimeUtc($index) -or
		![Linq.Enumerable]::SequenceEqual($bytes, [File]::ReadAllBytes($index))) {
		throw 'Read after idle changed the index'
	}
}

$sandbox = New-TestSandbox
$refs = [DriveInfo]::new([Path]::GetPathRoot($sandbox)).DriveFormat -eq 'ReFS'
$repo = Get-TestWorktree 'original repository'
$linked = Get-TestWorktree 'linked worktree'
$ready = Get-TestWorktree 'replacement'
$moved = Get-TestWorktree 'moved'
$isolated = @{
	PATH = "$Root\cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	LOCALAPPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
	BASH_ENV = ''
}
$native = $isolated + @{ FASTGIT_BYPASS = '1' }
$processes = [Collections.Generic.List[Diagnostics.Process]]::new()
$finished = $false
try {
	New-TestRepository $repo 'old'
	New-TestRepository $ready 'new'
	# Git's read-only loose objects would prevent recursive deletion.
	$objects = "$ready/.git/objects"
	$files = [Directory]::EnumerateFiles($objects, '*', 'AllDirectories')
	foreach ($file in $files) {
		[File]::SetAttributes($file, [FileAttributes]::Normal)
	}
	$add = 'worktree', 'add', '-q', '--detach', $linked, 'HEAD'
	$null = Invoke-Program $git $add $repo $native
	[File]::SetLastWriteTimeUtc("$linked/tracked.txt", $stamp)
	$null = Invoke-Program $git @('update-index', '--refresh') $linked $native
	[File]::WriteAllText("$linked/other.txt", 'untracked')

	# A profile containing a forward slash can put the private runtime
	# image beyond MAX_PATH even though the worktree itself is short.
	$deepUser = "$sandbox/profile-".PadRight(161, 'x')
	$null = [Directory]::CreateDirectory("$deepUser/AppData/Local")
	$longProfile = $isolated.Clone()
	$longProfile.USERPROFILE = $deepUser
	$longProfile.LOCALAPPDATA = $deepUser
	$null = Invoke-Program $git @('fastgit', 'start') $repo $longProfile
	$idle = Get-WorktreeStats $repo
	if (!$idle.running -or $idle.watching -or $idle.indexPath -or
		$idle.idleTimeoutMs -ne 0 -or $idle.idleEvictions -ne 0 -or
		$idle.hits -or $idle.misses -or $idle.baselineStarts -or $idle.generation -or
		$idle.indexEntries -or $idle.cleanEntries -or $idle.directoryViews) {
		$info = $idle | ConvertTo-Json -Compress
		throw "Unexpected startup work. $info"
	}
	$result = Invoke-Program $git $query $repo $isolated
	$first = Get-ActiveDaemon $repo 'old' $result
	if ($first.Id -ne $idle.pid -or (Get-WorktreeStats $linked).running) {
		throw 'Expected one daemon for the explicitly started worktree'
	}

	# A client using a different case must find the active worktree.
	$variant = Get-TestWorktree 'Original Repository'
	if ([Directory]::Exists($variant)) {
		$check = '-C', $variant, 'fastgit', 'stats', '--json'
		$answer = Invoke-Program $git $check $sandbox $isolated
		$json = [Text.Encoding]::UTF8.GetString($answer.Stdout)
		$stats = $json | ConvertFrom-Json
		if (!$stats.running -or $stats.pid -ne $first.Id) {
			throw "Case variant could not reach the daemon. $json"
		}
	}

	# Unrelated volume activity must not make every lookup scan the tree.
	$initial = Get-WorktreeStats $repo
	if ($initial.idleTimeoutMs -ne 0 -or $initial.idleEvictions -ne 0) {
		throw "Loading the index enabled idle eviction. $initial"
	}
	if ($initial.journal) {
		Write-VolumeStats 'before volume load' $initial
		$noise = Get-TestWorktree 'outside'
		$prior = $initial
		foreach ($round in 1, 2) {
			for ($i = 0; $i -lt 192; ++$i) {
				$dir = "$noise/$i"
				[void][Directory]::CreateDirectory($dir)
				[File]::WriteAllText("$dir/temp", "$round")
			}
			$r = Invoke-Program $git $query $repo $isolated
			Assert-ProgramEqual $r $result "busy volume $round"
			$now = Get-WorktreeStats $repo -Wait
			Write-VolumeStats "after round $round" $now
			if (!$now.watching -or $now.pid -ne $initial.pid -or $now.indexEntries -ne 1) {
				throw 'Lost monitoring under volume load'
			}
			# The complete batch may fit the extended read budget.
			# A real gap must rebuild once, then keep serving hits.
			if ((Test-ReadReset $prior $now) -or (Test-JournalFallback $prior $now)) {
				foreach ($name in 'overflows', 'baselineStarts') {
					$want = $initial.$name + 1
					if ($now.$name -ne $want) {
						throw "Unexpected $name after round $round. Expected $want, got $($now.$name)"
					}
				}
			} elseif ($now.directoryHits -le $prior.directoryHits -or
				($now.journal -and $now.trackedHits -le $prior.trackedHits) -or
				$now.baselineStarts -ne $prior.baselineStarts -or
				$now.overflows -ne $prior.overflows -or
				$now.journal -ne $prior.journal) {
				throw 'Repeated rescan under volume load'
			}
			$prior = $now
		}
		$r = Invoke-Program $git $query $repo $isolated
		Assert-ProgramEqual $r $result 'reuse after volume load'
		$hot = Get-WorktreeStats $repo
		Write-VolumeStats 'reuse after volume load' $hot
		if ($hot.directoryHits -le $prior.directoryHits -or $hot.pid -ne $initial.pid -or
			($hot.journal -and $hot.trackedHits -le $prior.trackedHits) -or
			$hot.baselineStarts -ne $prior.baselineStarts) {
			throw 'Missing cache hit after volume load'
		}
		[File]::WriteAllText("$repo/live.txt", 'new')
		$r = Invoke-Program $git $query $repo $isolated
		$disk = Invoke-Program $git $query $repo $native
		Assert-ProgramEqual $r $disk 'watch after volume load'
		if ($r.Stdout.Length -le $result.Stdout.Length) {
			throw 'Watcher missed the in-tree change'
		}
	}

	# Bypass the cmd launcher so the real Git inherits our extra handle.
	$timeout = 1500
	$shortIdle = $isolated + @{ FASTGIT_IDLE_TIMEOUT_MS = "$timeout" }
	$probe = Join-Path $sandbox 'inherited.bin'
	$held = [File]::Open($probe, 'CreateNew', 'Write', 'Inheritable')
	try {
		$result = Invoke-Program $direct $query $linked $shortIdle
	} finally { $held.Dispose() }
	[File]::Open($probe, 'Open', 'ReadWrite', 'None').Dispose()
	$other = Get-ActiveDaemon $linked 'other' $result
	if ($first.Id -eq $other.Id -or $first.HasExited) {
		throw 'Linked worktrees must have independent daemons'
	}
	Test-IdleEviction $linked $other.Id $timeout
	# The default service stays warm while the linked worktree expires.
	$retained = Get-WorktreeStats $repo
	if (!$retained.watching -or $retained.pid -ne $first.Id -or
		$retained.idleTimeoutMs -ne 0 -or $retained.idleEvictions -ne 0 -or
		$retained.indexEntries -ne 1) {
		throw "Unexpected eviction in the original worktree. $retained"
	}
	[Directory]::Delete($linked, $true)
	if (!$other.WaitForExit(10000) -or $first.HasExited) {
		throw 'Deleting a linked worktree must retire only its daemon'
	}

	# Replacing the directory must retire a daemon even without an idle timeout.
	[Directory]::Move($repo, $moved)
	[Directory]::Move($ready, $repo)
	$result = Invoke-Program $git $query $repo $isolated
	$fresh = Get-ActiveDaemon $repo 'new' $result
	if ($fresh.Id -eq $first.Id -or !$first.WaitForExit(10000)) {
		throw 'The old daemon survived replacement of the repository'
	}

	# Do not send another request to trigger cleanup after deletion.
	[Directory]::Delete($repo, $true)
	if (!$fresh.WaitForExit(10000)) {
		throw 'Daemon did not exit after deletion of the repository'
	}
	$finished = $true
	Write-Host 'On-demand startup, isolation, idle eviction and retirement passed.'
} finally {
	foreach ($process in $processes) { $process.Dispose() }
	if (!$finished) {
		foreach ($path in $repo, $linked, $ready) {
			# Vanished worktrees retire without an explicit stop.
			$stop = '-C', $path, 'self', 'stop'
			try {
				$null = Invoke-Program $Exe $stop $sandbox `
					$isolated
			} catch { Write-Warning "Could not stop $path. $_" }
		}
	}
	Remove-TestSandbox
}
