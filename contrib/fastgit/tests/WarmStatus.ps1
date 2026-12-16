#requires -Version 7.2
using namespace System.IO

param([string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if (!$Exe) {
	$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe"
}
$client = $Exe = (Get-Item -LiteralPath $Exe).FullName
$bundled = [Path]::GetFileName($client) -eq 'git.exe'
if ($bundled) {
	# Use the independent manager for stats and cleanup.
	$root = Split-Path (Split-Path $client)
	$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
	if (!$Git) { $Git = $client }
}
if (!$Git) {
	$Git = (Get-Command git.exe -CommandType Application |
		Select-Object -First 1).Source
}
$Git = (Get-Item -LiteralPath $Git).FullName
$settings = @{}
if (!$bundled) { $settings.PATH = "$(Split-Path $Git);$env:PATH" }
$utf8 = [Text.Encoding]::UTF8
$scan = @('--no-optional-locks', '-c', 'core.fsmonitor=false',
	'-c', 'core.fscache=false', '-c', 'core.untrackedCache=false')
$long = @('status')
$machine = 'status', '--porcelain=v2', '-z'
$all = $machine + '-uall'
$normal = $machine + '-unormal'
$none = $machine + '-uno'
$stage = 'ls-files', '--stage', '-z'

function Invoke-Native([string[]]$Command) {
	Invoke-Program $Git $Command -Environment @{ FASTGIT_BYPASS = '1' }
}

function Get-IndexState {
	$ticks = [File]::GetLastWriteTimeUtc($index).Ticks
	"$ticks " + (Get-FileHash -LiteralPath $index -Algorithm SHA256).Hash
}

function Remove-GeneratedTree {
	$path = [Path]::GetFullPath($generated)
	$expected = [Path]::Combine($sandbox, 'warm status', 'Tools', 'Generated')
	if ($path -cne [Path]::GetFullPath($expected)) { throw "Bad path $path" }
	if ([Directory]::Exists($path)) { [Directory]::Delete($path, $true) }
}

function Compare-Status(
	[string[]]$Command, $Before, [switch]$Edit, [switch]$Hit,
	[string[]]$ExpectedRows
) {
	$context = "$scenario ($Command)"
	$request = $Command
	if ($readOnly) { $request = @('--no-optional-locks') + $Command }
	# Query immediately after the edit. Git must not refresh first.
	$actual = Invoke-Program $client $request -Environment $settings `
		-ExpectedExit -1
	$expected = Invoke-Native ($scan + $Command)
	Assert-ProgramEqual $actual $expected $context
	if ((Get-IndexState) -cne $initialIndex) {
		throw "$context rewrote an index with no stat updates"
	}
	if ($Command -contains '-uall' -and $Command -contains '-z') {
		$text = $utf8.GetString($expected.Stdout)
		$listed = $text.Contains("? Tools/new.txt`0")
		if ($listed -ne [File]::Exists($loose)) {
			throw "$context did not exercise Tools/new.txt"
		}
		if ($null -ne $ExpectedRows) {
			# Strip only ordinary unstaged modifications. Keep '? ' on
			# untracked names and reject a deletion in place of an edit.
			$rows = $text.Split([char]0,
				[StringSplitOptions]::RemoveEmptyEntries) -creplace
				'^1 \.M (?:\S+ ){6}', ''
			if ($rows.Count -ne $ExpectedRows.Count) {
				throw "$context unexpected Git records: $rows"
			}
			foreach ($row in $ExpectedRows) {
				if ($rows -cnotcontains $row) { throw "$context missed $row" }
			}
		}
	}
	$after = Get-Stats
	if (!$after.running -or !$after.watching -or !$after.observedAt -or
		!$after.fullScans -or $after.forwarded) {
		$info = $after | ConvertTo-Json -Compress
		throw "$context did not use a monitored snapshot. $info"
	}
	if (!$Before) { return $after }
	$hits = $after.hits - $Before.hits
	$misses = $after.misses - $Before.misses
	if ($after.pid -ne $Before.pid -or $hits + $misses -lt 1) {
		throw "$context bypassed or restarted PID $($Before.pid)"
	}
	Assert-ReadContinuity $Before $after $context
	if ($after.overflows -ne $Before.overflows -or
		$after.fullScans -ne $Before.fullScans -or
		$after.statScans -ne $Before.statScans -or
		($Hit -and ($hits -lt 1 -or $misses)) -or
		($Edit -and
		 $after.incrementalScans -le $Before.incrementalScans)) {
		$info = @($Before, $after) | ConvertTo-Json -Compress
		throw "$context lost warm status. $info"
	}
	$after
}

function Test-StableLinks {
	$readOnly = $true
	$initialIndex = Get-IndexState
	$first = "$repo/base/7.txt"
	$second = "$repo/base/8.txt"
	$alias = "$repo/Scratch/shared.txt"
	$outside = "$sandbox/warm status sibling.txt"
	$saved = "$sandbox/original-8.txt"
	[File]::Move($second, $saved)
	try {
		[void][Directory]::CreateDirectory("$repo/Scratch")
		$null = New-Item -ItemType HardLink -Path $second -Target $first
		$null = New-Item -ItemType HardLink -Path $alias -Target $first
		foreach ($external in $false, $true) {
			# Keep the same link count but put one name outside the
			# worktree before starting a new watch.
			if ($external) {
				[File]::Move($alias, $outside)
				$scenario = 'external link'
				$writes = @($first)
			} else {
				$scenario = 'stable links'
				$writes = $alias, $first, $second, $alias
			}
			Invoke-MonitoredTrial {
				param($retry)
				[File]::WriteAllText($first, 'base')
				[File]::SetLastWriteTimeUtc($first, $stamp)
				# On NTFS the second name can still list the old size
				# until its next open. Settle it before starting the watch.
				if ($external -and [File]::ReadAllText($second) -cne 'base') {
					throw "$scenario failed to restore the second link"
				}
				$null = Invoke-Program $Exe @('self', 'cache', 'invalidate') `
					-Environment $settings
				$cold = Get-Stats
				$before = Get-HotReadStats { Compare-Status $all -ExpectedRows @() }
				if ($before.nativeScans -le $cold.nativeScans -or
					!$before.scannedDirectories) {
					throw "$scenario did not start from a tree scan"
				}
				$dirty = $false
				foreach ($name in $writes) {
					$dirty = !$dirty
					if ($dirty) {
						[File]::WriteAllText($name, 'linked edit')
						# Isolate the outside-link rejection from a late
						# directory update during the replacement scan.
						if ($external -and
							[File]::ReadAllText($second) -cne 'linked edit') {
							throw 'The second link did not reflect the edit'
						}
						$rows = 'base/7.txt', 'base/8.txt'
					} else {
						[File]::WriteAllText($name, 'base')
						$rows = @()
					}
					$after = Compare-Status $all -ExpectedRows $rows
					Assert-ReadContinuity $before $after $scenario
					if ($after.pid -ne $before.pid -or
						$after.overflows -ne $before.overflows) {
						throw "$scenario lost its watch after writing $name"
					}
					$rebuilt = $after.fullScans -eq $before.fullScans + 1 -and
						$after.baselineStarts -eq $before.baselineStarts + 1 -and
						$after.misses -eq $before.misses + 1
					# A link change elsewhere on the volume can block
					# enumeration. Repeat the complete sequence only once.
					if (!$retry -and $before.journal -and $rebuilt -and
						$after.lastInvalidation -eq 'worktree links changed') {
						$gap = [InvalidOperationException]::new(
							"$scenario saw a volume link change")
						$gap.Data['FastGitReadGap'] = $true
						$gap.Data['FastGitPid'] = $after.pid
						throw $gap
					}
					if ($external -or !$before.journal) {
						# The rejection can occur in either foreground
						# drain. A late timestamp can also arrive while
						# verifying the first replacement baseline.
						$reason = $after.lastInvalidation
						$scans = $after.fullScans - $before.fullScans
						if ($scans -notin 1, 2 -or
							$after.baselineStarts -ne $before.baselineStarts + $scans -or
							$after.misses -ne $before.misses + $scans -or
							$reason -notin 'multiple worktree links',
								'working tree changed during query: multiple worktree links') {
							$info = @($before, $after) | ConvertTo-Json -Compress
							throw "$scenario failed to rebuild. $info"
						}
						if ($external) {
							$null = Compare-Status $all $after -Hit -ExpectedRows $rows
						}
					} elseif (!$after.journal -or $after.fullScans -ne $before.fullScans -or
						$after.statScans -ne $before.statScans -or
						$after.incrementalScans -le $before.incrementalScans -or
						$after.hits -le $before.hits) {
						$info = @($before, $after) | ConvertTo-Json -Compress
						throw "$scenario lost incremental status after writing $name. $info"
					}
					$before = $after
				}
				Write-Host "$scenario passed with journal=$($before.journal)."
			}
		}
	} finally {
		[File]::Delete($alias)
		[File]::Delete($outside)
		[File]::Move($saved, $second, $true)
		[File]::WriteAllText($first, 'base')
		[File]::SetLastWriteTimeUtc($first, $stamp)
	}
}

function Test-DirectoryRemoval([string]$Scenario) {
	$readOnly = $true
	$initialIndex = Get-IndexState
	$directory = if ($scenario -eq 'root') {
		"$repo/ScratchTop"
	} else {
		"$repo/Scratch/Generated"
	}
	$file = "$directory/single.txt"
	$tracked = "$repo/base/4.txt"
	$linked = "$repo/base/5.txt"
	Invoke-MonitoredTrial {
		# Start with a real ignored tree. Creating and deleting a file
		# in one batch would exercise a different USN sequence.
		[void][Directory]::CreateDirectory($directory)
		if ($scenario -eq 'link') {
			$null = New-Item -ItemType HardLink -Path $file -Target $linked
		} else {
			[File]::WriteAllText($file, 'initial')
		}
		if ($scenario -eq 'rules') {
			[File]::WriteAllText("$repo/Scratch/keep.txt", 'hidden')
		}
		$null = Invoke-Program $Exe @('self', 'cache', 'invalidate') `
			-Environment $settings
		$cold = Get-Stats
		$before = Get-HotReadStats { Compare-Status $all -ExpectedRows @() }
		if ($before.nativeScans -le $cold.nativeScans -or
			!$before.scannedDirectories -or !$before.untrackedCandidates) {
			throw "$scenario did not start from a tree scan. $($before.scanFallback)"
		}
		$expected = @('base/4.txt')
		[File]::WriteAllText($tracked, 'tracked edit')
		if ($scenario -in 'rewrite', 'link') {
			# Close the write before unlinking the same name.
			[File]::WriteAllText($file, 'rewritten')
			if ($scenario -eq 'link') { $expected += 'base/5.txt' }
		}
		if ($scenario -eq 'rules') {
			[File]::WriteAllText($ignore, "/ScratchTop/`n")
			$expected += '.gitignore', '? Scratch/keep.txt'
		}
		if ($scenario -eq 'move') {
			[File]::Move($file, "$repo/exported.txt")
			$expected += '? exported.txt'
		} else {
			[File]::Delete($file)
		}
		[Directory]::Delete($directory)
		try {
			# Watch-only monitoring cannot rule out a vanished alias.
			# Complex batches may also need to rebuild the snapshot.
			if ($before.journal -and $scenario -in 'delete', 'rewrite', 'root') {
				$after = Compare-Status $all $before -Edit -ExpectedRows $expected
				if ($after.untrackedScans -ne $before.untrackedScans) {
					throw "$scenario relisted the entire worktree"
				}
			} else {
				$after = Compare-Status $all -ExpectedRows $expected
				if ($after.pid -ne $before.pid -or $after.hits + $after.misses -le
					$before.hits + $before.misses) {
					throw "$scenario bypassed or restarted PID $($before.pid)"
				}
			}
			Write-Host "$scenario passed with journal=$($before.journal)," `
				"$($after.fullScans - $before.fullScans) additional full scans."
		} finally {
			[File]::WriteAllText($tracked, 'base')
			[File]::SetLastWriteTimeUtc($tracked, $stamp)
			if ($scenario -eq 'link') {
				[File]::WriteAllText($linked, 'base')
				[File]::SetLastWriteTimeUtc($linked, $stamp)
			}
			if ($scenario -eq 'rules') {
				[File]::Delete("$repo/Scratch/keep.txt")
				[File]::WriteAllText($ignore, $rules)
				[File]::SetLastWriteTimeUtc($ignore, $stamp)
			}
			if ($scenario -eq 'move') { [File]::Delete("$repo/exported.txt") }
		}
	}
}

function Test-InterruptedScan {
	# Hold a content check after enumeration. Move the index timestamp
	# during the first, deliberately long scan, before any optional write.
	$filter = @'
if test -f ../hold
then
	: >../started
	i=0
	while test -f ../hold
	do
		i=$((i + 1))
		test "$i" -lt 200 || exit 1
		sleep 0.05
	done
fi
cat
'@
	$null = Invoke-Program $Exe @('self', 'logs', '--clear') -Environment $settings
	$path = "$repo/base/6.txt"
	$attributes = "$repo/.git/info/attributes"
	[File]::WriteAllText($attributes, "base/6.txt filter=pause`n")
	$null = Invoke-Native @('config', 'filter.pause.clean', $filter.Replace("`r", ''))
	[File]::SetLastWriteTimeUtc($path, $stamp.AddDays(2))
	$ticket = [File]::GetLastWriteTimeUtc($index).AddSeconds(5)
	$hash = (Get-FileHash -LiteralPath $index).Hash
	$read = @('--no-optional-locks') + $all
	[File]::WriteAllText("$sandbox/hold", '')
	$actual = Invoke-Program $client $read -Environment $settings -OnStarted {
		param($reader)
		try {
			$clock = [Diagnostics.Stopwatch]::StartNew()
			while (![File]::Exists("$sandbox/started")) {
				if ($reader.WaitForExit(10) -or $clock.ElapsedMilliseconds -gt 8000) {
					throw 'No content check in progress'
				}
			}
			[File]::SetLastWriteTimeUtc($index, $ticket)
			Start-Sleep -Milliseconds 1500
		} finally {
			[File]::Delete("$sandbox/hold")
		}
	}
	Assert-ProgramEqual $actual (Invoke-Native ($scan + $all)) 'interrupted scan'
	$after = Get-Stats
	if ($after.abortedScans -ne 1 -or $after.fullScans -or $after.indexWrites -or
		$after.forwarded -ne 1 -or $after.observedAt -or
		$after.lastInvalidation -ne 'index changed during scan' -or
		[File]::GetLastWriteTimeUtc($index) -ne $ticket -or
		(Get-FileHash -LiteralPath $index).Hash -cne $hash) {
		throw "Unexpected interrupted scan. $($after | ConvertTo-Json -Compress)"
	}
	$result = Invoke-Program $Exe @('self', 'report', '--json') -Environment $settings
	$report = $utf8.GetString($result.Stdout) | ConvertFrom-Json
	if ($report.statusScans -ne 1 -or $report.abortedScans -ne 1 -or
		$report.forwardedScans -ne 1 -or $report.treeMs -le 0 -or
		$report.treeMs -ne $report.forwardedTreeMs -or
		$report.reasons.reason -notcontains 'index changed during scan') {
		throw "Missing scan interruption in report. $($utf8.GetString($result.Stdout))"
	}
	$actual = Invoke-Program $client $read -Environment $settings
	Assert-ProgramEqual $actual (Invoke-Native ($scan + $all)) 'after interruption'
	$ready = Get-Stats
	if ($ready.pid -ne $after.pid -or $ready.fullScans -ne 1 -or
		!$ready.observedAt -or $ready.forwarded -ne $after.forwarded) {
		throw 'The next status did not establish a fresh baseline'
	}
	$null = Invoke-Program $Exe @('self', 'stop')
	[File]::Delete($attributes)
	$null = Invoke-Native @('config', '--unset', 'filter.pause.clean')
	[File]::SetLastWriteTimeUtc($path, $stamp)
	Write-Host 'Interrupted scan handed off to Git once and recovered.'
}

function Test-WarmStatus([string]$Scenario, [switch]$ReadOnly) {
	$initialIndex = Get-IndexState
	$entries = Invoke-Native $stage
	Invoke-MonitoredTrial {
		param($retry)
		if ($retry) {
			[File]::Delete($loose)
			[File]::Delete("$repo/Tools/second.txt")
			Remove-GeneratedTree
			if ($scenario -eq 'bulk') {
				foreach ($file in $base[99..630]) {
					[File]::WriteAllText($file, 'base')
					[File]::SetLastWriteTimeUtc($file, $stamp)
				}
			}
			$reset = 'self', 'cache', 'invalidate'
			$null = Invoke-Program $Exe $reset -Environment $settings
		}
		Test-WarmSequence
	}
	$null = Invoke-Program $Exe @('self', 'stop')
}

function Test-RemovedGitlink {
	# No gitlink remains in the index. The default diff-index probe
	# can still hide a staged deletion that status has to report.
	$scenario = 'last gitlink removed'
	$readOnly = $true
	$head = $utf8.GetString((Invoke-Native @('rev-parse', 'HEAD')).Stdout).Trim()
	$modules = "$repo/.gitmodules"
	[File]::WriteAllLines($modules, [string[]]@(
		'[submodule "dep"]', 'path = dep', 'url = ./unused', 'ignore = all'))
	[File]::SetLastWriteTimeUtc($modules, $stamp)
	$null = Invoke-Native @('add', '--', '.gitmodules')
	$null = Invoke-Native @('update-index', '--add', '--cacheinfo', "160000,$head,dep")
	$null = Invoke-Native @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
		'commit', '-qm', 'add ignored submodule')
	$null = Invoke-Native @('update-index', '--force-remove', '--', 'dep')
	$null = Invoke-Native @('diff-index', '--cached', '--quiet', 'HEAD', '--')
	$initialIndex = Get-IndexState
	$policy = $all + '--no-renames' + '--ignore-submodules=none'
	$expected = Invoke-Native ($scan + $policy)
	if ($utf8.GetString($expected.Stdout) -cnotmatch '^1 D\. S\.\.\. .* dep\0$') {
		throw 'Expected Git to report the staged gitlink deletion'
	}
	$null = Get-HotReadStats { Compare-Status $policy }
	$null = Get-HotReadStats { Compare-Status ($all + '--ignore-submodules=all') }
	$null = Compare-Status $all
	Write-Host 'Staged deletion of the last gitlink passed.'
}

function Test-WarmSequence {
	if ($scenario -eq 'modes') {
		$last = Compare-Status $none
		$last = Compare-Status $all $last
		$last = Compare-Status $normal $last
		$last = Compare-Status $long $last
	} else {
		$last = Compare-Status $long
	}
	$last = Compare-Status $long $last -Hit

	if ($scenario -eq 'bulk') {
		# More than 512 changes, but only two affected parent trees.
		foreach ($file in $base[99..630]) {
			[File]::WriteAllText($file, 'longer')
			[File]::SetLastWriteTimeUtc($file, $stamp.AddDays(1))
		}
		$last = Compare-Status $long $last -Edit
		$last = Compare-Status $long $last -Hit
	}

	[File]::WriteAllText($loose, 'new')
	$last = Compare-Status $long $last -Edit
	$last = Compare-Status $all $last
	$last = Compare-Status ($all + '--') $last -Hit
	$last = Compare-Status ($none + '--') $last
	$last = Compare-Status $normal $last
	$last = Compare-Status ($long + '--') $last -Hit
	if ($scenario -eq 'modes') {
		# Normal still reports Tools/ while -uall sees both files.
		$other = "$repo/Tools/second.txt"
		[File]::WriteAllText($other, 'another')
		$last = Compare-Status $long $last -Edit -Hit
		$last = Compare-Status $all $last
		[File]::Delete($other)
		$last = Compare-Status $long $last -Edit -Hit

		# Deleting a whole tree can leave USN with only its surviving
		# parent. Keep a visible sibling in the same untracked scope.
		foreach ($group in 1..8) {
			$dir = "$generated/group$group"
			[void][Directory]::CreateDirectory($dir)
			foreach ($i in 1..17) {
				[File]::WriteAllText("$dir/test-$i.cs", 'generated')
			}
		}
		$last = Compare-Status $all $last -Edit
		$last = Compare-Status $long $last -Hit
		Remove-GeneratedTree
		$last = Compare-Status $all $last -Edit
		$last = Compare-Status $long $last -Hit
	}
	if ($scenario -eq 'rename') {
		$last = Compare-Status ($all + '--no-renames') $last
		$last = Compare-Status ($all + '--branch' + '--renames') $last
	}

	[File]::Delete($loose)
	$last = Compare-Status $long $last -Edit -Hit:($scenario -eq 'modes')
	$last = Compare-Status $all $last
	$last = Compare-Status $normal $last
	Assert-ProgramEqual (Invoke-Native $stage) $entries "$scenario OIDs"
	Write-Host "$scenario passed with $($last.fullScans) full scans," `
		"$($last.statScans) stat scans and $($last.hits) hits."
}

$sandbox = New-TestSandbox
$repo = "$sandbox/warm status"
$index = "$repo/.git/index"
$loose = "$repo/Tools/new.txt"
$generated = "$repo/Tools/Generated"
$stamp = [DateTime]::UnixEpoch.AddYears(50)
$raceTime = $stamp.AddYears(1)
$race = "$repo/base/1.txt"
$ignore = "$repo/.gitignore"
$rules = "/Scratch/`n/ScratchTop/`n"
try {
	[void][Directory]::CreateDirectory("$repo/Tools")
	$version = Invoke-Program $client @('--version') -Environment $settings
	$reference = Invoke-Native @('--version')
	$suffix = ' \(FastGit [^)]+\)$'
	$have = $utf8.GetString($version.Stdout).Trim() -replace $suffix
	$want = $utf8.GetString($reference.Stdout).Trim() -replace $suffix
	if ($have -cne $want) { throw "Git versions differ: $have, $want" }
	$null = Invoke-Native @('init', '-q', '-b', 'main',
		'--object-format=sha1')
	$null = Invoke-Native @('config', 'core.autocrlf', 'false')
	$null = Invoke-Native @('config', 'core.trustctime', 'false')
	$null = Invoke-Native @('config', 'advice.statusUoption', 'false')
	[File]::WriteAllText($ignore, $rules)
	[File]::SetLastWriteTimeUtc($ignore, $stamp)
	# Two leaves exceed both 128 pathspecs and 16k characters.
	$bulk = foreach ($group in 'one', 'two') {
		$dir = "$repo/Source/Packages/$group/Private/Generated/Files"
		[void][Directory]::CreateDirectory($dir)
		foreach ($i in 1..160) { "$dir/component-$i.txt" }
	}
	[void][Directory]::CreateDirectory("$repo/base")
	$base = foreach ($i in 1..3904) { "$repo/base/$i.txt" }
	foreach ($file in ($base + $bulk)) {
		[File]::WriteAllText($file, 'base')
		[File]::SetLastWriteTimeUtc($file, $stamp)
	}
	[File]::SetLastWriteTimeUtc($race, $raceTime)
	$null = Invoke-Native @('add', '--', '.gitignore', 'base', 'Source')
	$null = Invoke-Native @('-c', 'user.name=Test',
		'-c', 'user.email=test@example.invalid',
		'commit', '-qm', 'base')
	Test-WarmStatus 'modes'

	foreach ($case in 'delete', 'rewrite', 'root', 'move', 'rules') {
		Test-DirectoryRemoval $case
	}
	$format = [DriveInfo]::new([Path]::GetPathRoot($repo)).DriveFormat
	if ($format -in 'NTFS', 'ReFS') {
		Test-DirectoryRemoval 'link'
		Test-StableLinks
	}
	$null = Invoke-Program $Exe @('self', 'stop')
	[Directory]::Delete("$repo/Scratch")
	Test-InterruptedScan

	$staged = "$repo/base/2.txt"
	[File]::WriteAllText($staged, 'staged')
	[File]::SetLastWriteTimeUtc($staged, $stamp.AddDays(1))
	$null = Invoke-Native @('add', '--', 'base/2.txt')
	$expected = Invoke-Native ($scan + $all)
	if ($utf8.GetString($expected.Stdout) -cnotmatch
		'^1 M\. .* base/2\.txt\0$') {
		throw 'Expected a staged modification relative to HEAD'
	}
	Test-WarmStatus 'staged'
	[File]::WriteAllText($staged, 'base')
	[File]::SetLastWriteTimeUtc($staged, $stamp)
	$null = Invoke-Native @('add', '--', 'base/2.txt')

	# Both endpoints must be visible when narrowing the Git formatter.
	$destination = 'Source/Packages/new name.txt'
	$null = Invoke-Native @('mv', 'base/3.txt', $destination)
	$expected = Invoke-Native ($scan + $all)
	if ($utf8.GetString($expected.Stdout) -cnotmatch
		'^2 R\. .* R100 Source/Packages/new name\.txt\0base/3\.txt\0$') {
		throw 'Expected a cross-directory staged rename'
	}
	Test-WarmStatus 'rename'
	$null = Invoke-Native @('mv', $destination, 'base/3.txt')

	# Keep size and stat identical. Only the index timestamp changes
	# whether Git must inspect the actual bytes of this one file.
	[File]::WriteAllText($race, 'edit')
	[File]::SetLastWriteTimeUtc($race, $raceTime)
	if ((Invoke-Native ($scan + $all)).Stdout.Length) {
		throw 'Expected a clean stat before entering the racy window'
	}
	$original = [File]::GetLastWriteTimeUtc($index)
	[File]::SetLastWriteTimeUtc($index, $raceTime)
	$expected = Invoke-Native ($scan + $all)
	if ($utf8.GetString($expected.Stdout) -cnotmatch
		'^1 \.M .* base/1\.txt\0$') {
		throw 'Expected Git to detect the same-size racy edit'
	}
	Test-WarmStatus 'racy' -ReadOnly
	[File]::WriteAllText($race, 'base')
	[File]::SetLastWriteTimeUtc($race, $raceTime)
	[File]::SetLastWriteTimeUtc($index, $original)

	foreach ($file in $bulk) {
		[File]::WriteAllText($file, 'edit')
		[File]::SetLastWriteTimeUtc($file, $stamp.AddDays(1))
	}
	$expected = Invoke-Native ($scan + $all)
	$text = $utf8.GetString($expected.Stdout)
	if ([regex]::Matches($text, '1 \.M ').Count -ne $bulk.Count) {
		throw 'Expected 320 tracked worktree changes'
	}
	Test-WarmStatus 'bulk'
	foreach ($file in ($bulk + $base[99..630])) {
		[File]::WriteAllText($file, 'base')
		[File]::SetLastWriteTimeUtc($file, $stamp)
	}
	Test-RemovedGitlink
} finally {
	Remove-TestSandbox @($repo)
}
