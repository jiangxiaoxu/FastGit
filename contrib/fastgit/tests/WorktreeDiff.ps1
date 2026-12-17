#requires -Version 7.2
using namespace System.IO
param([string]$Exe, [string]$Git, [switch]$WideOnly)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if (!$Exe) { $Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe" }
$client = $Exe = (Get-Item -LiteralPath $Exe).FullName
$bundled = [Path]::GetFileName($client) -eq 'git.exe'
if ($bundled) {
	$root = Split-Path (Split-Path $client)
	$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
	if (!$Git) { $Git = $client }
}
if (!$Git) { $Git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source }
$Git = (Get-Item -LiteralPath $Git).FullName
$settings = @{}
if (!$bundled) { $settings.PATH = "$(Split-Path $Git);$env:PATH" }
$native = @{ FASTGIT_BYPASS = '1' }
$utf8 = [Text.Encoding]::UTF8
$status = 'status', '--porcelain=v2', '-z', '-uall'
$tracked = 'status', '--porcelain=v2', '-z', '-uno'
$names = 'diff', '--name-only', '-z'
$files = 'diff-files', '--name-only', '-z', '--'

function Invoke-Native([string[]]$Command) {
	Invoke-Program $Git $Command -Environment $native
}

function Get-PreloadCounts([string]$Events) {
	$Events.Split("`n") | Where-Object { $_.Contains('preload/sum_lstat') } |
		ConvertFrom-Json | ForEach-Object { [int]$_.value }
}

function Read-Checked([string[]]$Command, [int]$Exit = 0, [int]$Lstat = -1,
	$Output = $null, $Before = $null, [switch]$LengthError) {
	$query = @('--no-optional-locks') + $Command
	$bytes = [File]::ReadAllBytes($index)
	$time = [File]::GetLastWriteTimeUtc($index)
	if (!$bundled) { [File]::WriteAllText($trace, '') }
	$actual = Invoke-Program $client $query -Environment $settings -ExpectedExit -1
	# Even read-only stock diff can refresh a stat-only change.
	$copy = "$sandbox/reference.index"
	[File]::WriteAllBytes($copy, $bytes)
	[File]::SetLastWriteTimeUtc($copy, $time)
	if (!$bundled) { $events = [File]::ReadAllText($trace) }
	$expected = Invoke-Program $Git $query -ExpectedExit $Exit `
		-Environment ($native + @{ GIT_INDEX_FILE = $copy })
	Assert-ProgramEqual $actual $expected "$Command"
	if ($null -ne $Output -and $utf8.GetString($expected.Stdout) -cne $Output) {
		throw "Unexpected reference output for $Command"
	}
	if ($LengthError -and !$utf8.GetString($expected.Stderr).Contains('Filename too long')) {
		throw "Expected a long-path diagnostic for $Command"
	}
	if ($time -ne [File]::GetLastWriteTimeUtc($index) -or [File]::Exists("$index.lock") -or
		![Linq.Enumerable]::SequenceEqual($bytes, [File]::ReadAllBytes($index))) {
		throw "Changed the index for $Command"
	}
	$after = Get-Stats
	if ($Before) {
		Assert-ReadContinuity $Before $after "$Command" -DeferredDelete
	}
	if (!$bundled -and $Lstat -ge 0) {
		$counts = @(Get-PreloadCounts $events)
		if (($Lstat -eq 0 -and ($counts.Count -or $events.Contains('do_read_index'))) -or
			($Lstat -gt 0 -and ($counts.Count -ne 1 -or $counts[0] -ne $Lstat))) {
			$data = @($Before, $after) | Select-Object pid, hits, misses, fullScans,
				gitCalls, forwarded, overflows, lastGap, lastGapDetail, lastInvalidation |
				ConvertTo-Json -Compress
			throw "Expected $Lstat preload lstat calls for $Command, got [$counts]. $data"
		}
	}
	$after
}

function Assert-Diff([string[]]$Command, [int]$Lstat, [switch]$Full, [int]$Exit = 0,
	$Output = $null, [int]$Calls = 1, [switch]$Uncached) {
	$before = Get-Stats
	# On a volume without journal coverage, compare the full result
	# twice. A pathspec supplied by the user still limits Git's preload.
	if (!$before.journal -and !$Full) {
		$Lstat = $count
		$Full = $true
	}
	$repeat = [int]($Uncached -or (!$before.journal -and
		($Command -notcontains '--cached' -or $volume -eq 'ReFS')))
	$cold = Read-Checked $Command $Exit $Lstat $Output $before
	$hot = Read-Checked $Command $Exit ($Lstat * $repeat) $Output $cold
	if ($before.pid -ne $cold.pid -or $cold.pid -ne $hot.pid -or
		$hot.forwarded -ne $before.forwarded -or $cold.hits -ne $before.hits -or
		$cold.misses -ne $before.misses + 1 -or $cold.gitCalls -le $before.gitCalls -or
		($before.watching -and $cold.gitCalls -ne $before.gitCalls + $Calls) -or
		$cold.fullScans -ne $before.fullScans + [int]$Full.IsPresent -or
		$hot.statScans -ne $before.statScans -or $hot.nativeScans -ne $before.nativeScans -or
		$hot.hits -ne $cold.hits + 1 - $repeat -or $hot.misses -ne $cold.misses + $repeat -or
		$hot.fullScans -ne $cold.fullScans + $repeat -or
		$hot.gitCalls -ne $cold.gitCalls + $Calls * $repeat) {
		$data = @($before, $cold, $hot) | Select-Object pid, hits, misses, fullScans,
			statScans, nativeScans, incrementalScans, gitCalls, forwarded, overflows,
			lastGap, lastGapDetail, lastInvalidation | ConvertTo-Json -Compress
		throw "Unexpected diff reuse for $Command. $data"
	}
}

function Test-View([scriptblock]$Checks, [switch]$GitBaseline, [switch]$DiffFirst,
	[switch]$TrackedOnly) {
	Invoke-MonitoredTrial {
		$null = Invoke-Program $Exe @('self', 'cache', 'invalidate') -Environment $settings
		if ($DiffFirst) { Assert-Diff $files $count -Full -Uncached -Output '' }
		$before = Get-Stats
		$query = if ($TrackedOnly) { $tracked } else { $status }
		$after = Read-Checked $query -Before $before
		if ($after.fullScans -ne $before.fullScans + 1 -or
			$after.nativeScans -ne $before.nativeScans + [int](!$GitBaseline) -or
			(!$GitBaseline -and ([bool]$after.scannedDirectories -eq [bool]$TrackedOnly -or
			 $after.statScans -ne $before.statScans + [int]$TrackedOnly.IsPresent)) -or
			$after.forwarded -ne $before.forwarded) {
			$data = @($before, $after) | Select-Object pid, hits, misses, fullScans,
				nativeScans, statScans, scannedDirectories, baselineStarts, generation,
				scanBatches, overflows, forwarded, scanFallback, lastInvalidation |
				ConvertTo-Json -Compress
			throw "Unexpected status baseline for $query. $data"
		}
		& $Checks
	}
}

function Test-OutsideLink([switch]$TrackedOnly) {
	Test-View -TrackedOnly:$TrackedOnly {
		# A stat-only scan can collect IDs on newer Windows versions.
		if ($TrackedOnly) {
			$first = Read-Checked $files -Output ''
			$null = Read-Checked $files -Output '' -Before $first
		} else { Assert-Diff $files 1 -Output '' }
		$before = Get-Stats
		try {
			# Do not open the tracked name before the first client query.
			[File]::AppendAllText($outside, ' edit')
			$expectedStats = if ($TrackedOnly) { -1 } else { $count }
			$fresh = Read-Checked $names -Before $before -Lstat $expectedStats -Output "linked`0"
			$again = Read-Checked $files -Before $fresh -Lstat $expectedStats -Output "linked`0"
			if (!$TrackedOnly -and ($again.pid -ne $before.pid -or $again.hits -ne $before.hits -or
				$again.misses -ne $before.misses + 2 -or
				$again.fullScans -ne $before.fullScans + 2 -or
				$again.forwarded -ne $before.forwarded)) {
				throw 'Reused a diff across an outside write'
			}
		} finally {
			[File]::WriteAllText($outside, 'base')
			[File]::SetLastWriteTimeUtc($outside, $stamp)
			# NTFS can leave the tracked directory entry at its old size
			# until the next open. Settle it before starting a new watch.
			if ([File]::ReadAllText("$repo/linked") -cne 'base') {
				throw 'The restored tracked name did not reflect the outside write'
			}
		}
	}
}

function Test-OptionalRefresh {
	# Seed the same argv with a read-only result that skipped the write.
	Test-View { Assert-Diff $names 4 -Output $modified }
	$copy = "$sandbox/reference.index"
	[File]::Copy($index, $copy, $true)
	$expected = Invoke-Program $Git $names -Environment ($native + @{ GIT_INDEX_FILE = $copy })
	$refreshed = [File]::ReadAllBytes($copy)
	if ([Linq.Enumerable]::SequenceEqual($refreshed, [File]::ReadAllBytes($index))) {
		throw 'Expected stock diff to refresh the stat-only entry'
	}
	# Run the actual writer once, outside any monitoring retry.
	$actual = Invoke-Program $client $names -Environment $settings
	Assert-ProgramEqual $actual $expected 'default optional diff'
	if ([File]::Exists("$index.lock") -or
		![Linq.Enumerable]::SequenceEqual($refreshed, [File]::ReadAllBytes($index))) {
		throw 'Default diff did not publish the same index as Git'
	}
}

function Test-WideDiff {
	$sandbox = New-TestSandbox
	$repo = "$sandbox/wide diff"
	$index = "$repo/.git/index"
	$volume = [DriveInfo]::new([Path]::GetPathRoot($sandbox)).DriveFormat
	try {
		[void][Directory]::CreateDirectory($repo)
		$null = Invoke-Native @('init', '-q', '-b', 'main', '--object-format=sha1')
		[File]::AppendAllText("$repo/.git/config", "[core]`nlongpaths=true`nautocrlf=false`nfscache=false`n")
		# Root files cannot be compacted to a common directory. Exceed
		# both the path count and the 16000-character command-line budget.
		$suffix = 'x' * 120
		$changed = @('a [x] 一.txt') + (1..129 | ForEach-Object { 'd{0:D3}-{1}.txt' -f $_, $suffix })
		$paths = $changed + 'stat-only.txt'
		$all = $paths + 'a x 一.txt' + (1..8 | ForEach-Object { "clean-$_.txt" })
		$count = $all.Count
		$stamp = [DateTime]::UnixEpoch.AddYears(50)
		foreach ($path in $all) {
			[File]::WriteAllText("$repo/$path", 'base')
			[File]::SetLastWriteTimeUtc("$repo/$path", $stamp)
		}
		$null = Invoke-Native (@('--literal-pathspecs', 'add', '--') + $all)
		$null = Invoke-Native @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
			'commit', '-qm', 'base')

		# Small indexes need an optional status to prepare the stat plan.
		$seed = Invoke-Program $client $tracked
		Assert-ProgramEqual $seed (Invoke-Native (@('--no-optional-locks') + $tracked)) 'wide status'
		$ready = Get-Stats
		if ($seed.Stdout.Length -or !$ready.watching -or $ready.statScans -ne 1 -or
			$ready.forwarded -or $ready.indexWrites) {
			throw 'Expected one clean refresh plan before editing the worktree'
		}
		$bytes = [File]::ReadAllBytes($index)
		$time = [File]::GetLastWriteTimeUtc($index)
		foreach ($path in $changed) { [File]::WriteAllText("$repo/$path", 'edit') }
		[File]::SetLastWriteTimeUtc("$repo/stat-only.txt", $stamp.AddHours(1))
		$raw = 'diff-files', '--raw', '--no-abbrev', '-z'
		# The first incremental read also batches one check-attr call.
		Assert-Diff $names $paths.Count -Calls 2 -Output (($changed -join "`0") + "`0")
		Assert-Diff $raw $paths.Count

		# Omit one dirty path to check run_diff_files independently of
		# preload. Git must still emit the remaining pairs in index order.
		$selected = $changed[0..128] + 'stat-only.txt'
		[Array]::Reverse($selected)
		$payload = $utf8.GetBytes(($selected -join "`0") + "`0")
		$disk = '--no-optional-locks', '-c', 'core.fsmonitor=false',
			'-c', 'core.fscache=false', '-c', 'core.untrackedCache=false'
		$trace = "$sandbox/reader.jsonl"
		$reader = @{ FASTGIT_BYPASS = 'client'; GIT_TEST_PRELOAD_INDEX = '1'
			GIT_TRACE2_EVENT = $trace.Replace('\', '/') }
		foreach ($command in @($names, $raw)) {
			[File]::WriteAllText($trace, '')
			$query = $disk + $command
			$actual = Invoke-Program $client ($query + "--internal-worktree-paths=$($payload.Length)") `
				-Environment $reader -StdinBytes $payload
			$copy = "$sandbox/reference.index"
			[File]::Copy($index, $copy, $true)
			$expected = Invoke-Program $Git ($disk + '--literal-pathspecs' + $command + '--' + $selected) `
				-Environment ($native + @{ GIT_INDEX_FILE = $copy })
			Assert-ProgramEqual $actual $expected "private $command"
			$counts = @(Get-PreloadCounts ([File]::ReadAllText($trace)))
			if ($counts.Count -ne 1 -or $counts[0] -ne $selected.Count) {
				throw "Expected $($selected.Count) preload lstat calls for $command, got [$counts]"
			}
			$bad = Invoke-Program $client ($query + '--internal-worktree-paths=1') `
				-Environment $reader -StdinBytes ([byte[]]@(0)) -ExpectedExit -1
			if (!$bad.ExitCode) { throw "Accepted an empty private path for $command" }
		}
		if ($time -ne [File]::GetLastWriteTimeUtc($index) -or [File]::Exists("$index.lock") -or
			![Linq.Enumerable]::SequenceEqual($bytes, [File]::ReadAllBytes($index))) {
			throw 'Wide worktree comparisons changed the index'
		}
		Write-Host "Verified $($paths.Count) candidates and private preload on $count paths."
	} finally {
		Remove-TestSandbox @($repo)
	}
}

if ($WideOnly -and !$bundled) { throw '-WideOnly requires the bundled git.exe' }
if ($bundled) { Test-WideDiff }
if ($WideOnly) { return }

$sandbox = New-TestSandbox
$volume = [DriveInfo]::new([Path]::GetPathRoot($sandbox)).DriveFormat
$repo = "$sandbox/worktree diff"
$index = "$repo/.git/index"
$trace = "$sandbox/preload.jsonl"
try {
	[void][Directory]::CreateDirectory("$repo/base")
	$null = Invoke-Native @('init', '-q', '-b', 'main', '--object-format=sha1')
	# Enable Trace2 in the standalone reader. Tracing the outer Git
	# exports GIT_TRACE2_PARENT_SID, which disables native routing.
	if (!$bundled) {
		$null = Invoke-Native @('config', '--global', 'trace2.eventTarget', $trace.Replace('\', '/'))
	}
	# In-place edits avoid deferred closes of replaced config files on ReFS.
	$config = "$repo/.git/config"
	[File]::AppendAllText($config, "[core]`nlongpaths=true`nautocrlf=false`nfscache=false`n[diff]`nrenames=copies`n")
	$stamp = [DateTime]::UnixEpoch.AddYears(50)
	$longName = ('x' * 140) + '/' + ('y' * 130)
	[void][Directory]::CreateDirectory([Path]::GetDirectoryName("$repo/$longName"))
	$special = '--', '[ab].txt', 'a.txt', 'b.txt', $longName
	foreach ($path in $special + (0..4095 | ForEach-Object { "base/$_.txt" })) {
		[File]::WriteAllText("$repo/$path", 'base')
		[File]::SetLastWriteTimeUtc("$repo/$path", $stamp)
	}
	if ($volume -in 'NTFS', 'ReFS') {
		$outside = "$sandbox/outside"
		[File]::WriteAllText($outside, 'base')
		[File]::SetLastWriteTimeUtc($outside, $stamp)
		$null = New-Item -ItemType HardLink -Path "$repo/linked" -Target $outside
		$special += 'linked'
	}
	$count = 4096 + $special.Count
	$null = Invoke-Native (@('--literal-pathspecs', 'add', '--', 'base') + $special)
	$null = Invoke-Native @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
		'commit', '-qm', 'base')
	Test-View -DiffFirst { Assert-Diff $names 1 -Output '' }
	if ($volume -in 'NTFS', 'ReFS') {
		Test-OutsideLink -TrackedOnly
		Test-OutsideLink
	}
	if ($bundled) {
		# Both accelerated reads must defer to their original builtin.
		[File]::AppendAllText($config, "[core]`nlongpaths=false`n")
		$before = Get-Stats
		$null = Read-Checked $status -LengthError
		$after = Read-Checked $files -LengthError
		if ($after.forwarded -ne $before.forwarded + 2) {
			throw 'Expected Git to report both long-path errors'
		}
		[File]::AppendAllText($config, "[core]`nlongpaths=true`n")
	}

	[File]::AppendAllText("$repo/--", ' edit')
	[File]::AppendAllText("$repo/[ab].txt", ' edit')
	# Two internal pathspecs must not trigger an implicit --no-index.
	Test-View { Assert-Diff $names 2 -Output "--`0[ab].txt`0" }
	[File]::Delete("$repo/b.txt")
	[File]::SetLastWriteTimeUtc("$repo/base/1.txt", $stamp.AddHours(1))
	$modified = "--`0[ab].txt`0b.txt`0"
	$touched = $modified + "base/1.txt`0"
	Test-View {
		Assert-Diff $names 4 -Output $modified
		Assert-Diff $files 4 -Output $touched
		Assert-Diff @('diff', '--raw', '-z', '--no-abbrev', '--') 4
		Assert-Diff @('diff', '--name-status', '--exit-code', '-z') 4 -Exit 1
		Assert-Diff @('diff', '--quiet') 4 -Exit 1 -Output ''
		# The last -- here is a filename. The caller's scope must win.
		Assert-Diff ($names + '--' + '--') 1 -Full -Output "--`0"
		Assert-Diff ($names + '--' + ':(glob)b.txt') 1 -Full -Output "b.txt`0"

		# Update and remove a candidate without rebuilding the status plan.
		try {
			[File]::AppendAllText("$repo/a.txt", ' changed')
			Assert-Diff $files 5 -Output ($touched.Replace("b.txt", "a.txt`0b.txt"))
		} finally {
			[File]::WriteAllText("$repo/a.txt", 'base')
			[File]::SetLastWriteTimeUtc("$repo/a.txt", $stamp)
		}
		Assert-Diff $files 4 -Output $touched
	}
	Test-OptionalRefresh
	[File]::SetLastWriteTimeUtc("$repo/base/1.txt", $stamp.AddHours(2))
	[File]::AppendAllText($config, "[diff]`nautoRefreshIndex=false`n")
	Test-View { Assert-Diff ($names + '--') 4 -Output $touched }

	$mtime = [File]::GetLastWriteTimeUtc($index)
	[File]::SetLastWriteTimeUtc($index, $stamp)
	Test-View -GitBaseline { Assert-Diff $files $count -Full -Uncached }
	[File]::SetLastWriteTimeUtc($index, $mtime)

	# A nonempty blob with zero stat fields is a smudged index entry.
	$oid = $utf8.GetString((Invoke-Native @('rev-parse', 'HEAD:base/3.txt')).Stdout).Trim()
	$null = Invoke-Native @('update-index', '--cacheinfo', "100644,$oid,base/3.txt")
	Test-View { Assert-Diff $files $count -Full -Output ($touched + "base/3.txt`0") }

	[File]::AppendAllText("$repo/base/2.txt", ' staged')
	[File]::SetLastWriteTimeUtc("$repo/base/2.txt", $stamp)
	$null = Invoke-Native @('add', '--', 'base/2.txt')
	Test-View -GitBaseline {
		Assert-Diff $names $count -Full -Uncached
		Assert-Diff ($names + 'HEAD' + '--') $count -Full -Calls 2 -Uncached
		Assert-Diff ($names + '--cached' + '--') -1 -Full -Output "base/2.txt`0"
	}
	$stages = "0 $('0' * 40)`tbase/3.txt`n"
	foreach ($stage in 1..3) { $stages += "100644 $oid $stage`tbase/3.txt`n" }
	$null = Invoke-Program $Git @('update-index', '--index-info') -Environment $native `
		-StdinBytes $utf8.GetBytes($stages)
	Test-View -GitBaseline {
		# Index preload skips every nonzero stage.
		Assert-Diff @('diff-files', '--name-status', '-z') ($count - 1) -Full -Uncached
	}
	Write-Host "Verified worktree diff candidates, fallbacks and exact hits on $count paths."
} finally {
	Remove-TestSandbox @($repo)
}
