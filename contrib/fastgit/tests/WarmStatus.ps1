#requires -Version 7.2
using namespace System.IO

param([string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if (!$Exe -or [Path]::GetFileName($Exe) -ne 'git.exe') {
	throw 'Use -Exe <FastGit>/cmd/git.exe and -Git <stock>/cmd/git.exe'
}
$client = (Get-Item -LiteralPath $Exe).FullName
$Exe = "$(Split-Path (Split-Path $client))/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if (![File]::Exists($Exe)) { throw "Missing bundled daemon at $Exe" }
$Git = if ($Git) { (Get-Item -LiteralPath $Git).FullName } else { $client }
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

function Assert-SingleStatus([string]$Context) {
	$events = [File]::ReadAllLines($trace)
	$commands = @($events -match '"event":"cmd_name"')
	$prints = @($events -match '"event":"region_enter"' -match '"category":"status"' -match '"label":"print"')
	if ($commands.Count -ne 1 -or $commands[0] -notmatch '"name":"status"' -or $prints.Count -ne 1) {
		throw "$Context expected one foreground Git status and one status printer"
	}
}

function Remove-GeneratedTree {
	$path = [Path]::GetFullPath($generated)
	$expected = [Path]::Combine($sandbox, 'warm status', 'Tools', 'Generated')
	if ($path -cne [Path]::GetFullPath($expected)) { throw "Bad path $path" }
	if ([Directory]::Exists($path)) { [Directory]::Delete($path, $true) }
}

function Compare-Status(
	[string[]]$Command, $Before, [switch]$Refresh, [switch]$Hit, [int]$Checks = -1,
	[string[]]$ExpectedRows
) {
	$context = "$scenario ($Command)"
	$request = $Command
	if ($readOnly) { $request = @('--no-optional-locks') + $Command }
	# Query immediately after the edit. Git must not refresh first.
	[File]::WriteAllText($trace, '')
	$actual = Invoke-Program $client $request -Environment @{ GIT_TRACE2_EVENT = $trace } `
		-ExpectedExit -1
	$expected = Invoke-Native ($scan + $Command)
	Assert-ProgramEqual $actual $expected $context
	$bypass = (Get-FastGitTraceValue $trace 'rebuild_bypass') -eq 1
	$after = Get-Stats -Wait:$bypass
	Assert-SingleStatus $context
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
	if (!$after.running -or !$after.watching -or $after.indexEntries -lt 4225) {
		throw "$context lost the monitored index. $($after | ConvertTo-Json -Compress)"
	}
	if ($bypass) {
		Assert-RebuildTrace $trace
		if ($Before) { Assert-ReadContinuity $Before $after $context -DeferredDelete }
		if ($Before -or $Hit -or $Refresh -or $Checks -ge 0 -or !$after.rebuildsCompleted -or
			!$after.rebuildBypasses -or $after.rebuildsStarted -ne $after.rebuildsCompleted) {
			throw "$context unexpected native fallback. $($after | ConvertTo-Json -Compress)"
		}
		return $after
	}
	$checked = Get-FastGitTraceValue $trace 'tracked/checked'
	$reused = Get-FastGitTraceValue $trace 'tracked/hits'
	if (($after.journal -and ($null -eq $checked -or $null -eq $reused -or
			([int]$checked + [int]$reused) -ne $after.indexEntries)) -or
		(!$after.journal -and ($null -ne $checked -or $null -ne $reused -or $after.cleanEntries))) {
		$info = $after | ConvertTo-Json -Compress
		throw "$context checked $checked and reused $reused tracked files. $info"
	}
	if ($Before) {
		Assert-ReadContinuity $Before $after $context -DeferredDelete
		if ($after.pid -ne $Before.pid -or $after.overflows -ne $Before.overflows -or
			$after.baselineStarts -ne $Before.baselineStarts -or
			($Before.journal -and (!$after.journal -or $after.trackedHits -le $Before.trackedHits -or
				$reused -lt 1))) {
			$info = @($Before, $after) | ConvertTo-Json -Compress
			throw "$context lost tracked reuse. $info"
		}
		if ($Command -contains '-uno') {
			if ($after.directoryHits -ne $Before.directoryHits -or
				$after.directoryMisses -ne $Before.directoryMisses) {
				throw "$context unexpectedly requested directory data"
			}
		} elseif ($Hit -and ($after.directoryHits -le $Before.directoryHits -or
			(Get-FastGitTraceValue $trace 'directory/hit') -ne 1)) {
			throw "$context did not reuse the complete directory view"
		} elseif ($Refresh -and ($after.directoryRefreshes -le $Before.directoryRefreshes -or
			$after.directoryPublishes -le $Before.directoryPublishes -or
			(Get-FastGitTraceValue $trace 'directory/reused') -lt 1)) {
			throw "$context did not reuse clean subtrees. $($after | ConvertTo-Json -Compress)"
		}
	}
	if ($after.journal -and $Checks -ge 0 -and $checked -ne $Checks) {
		throw "$context checked $checked tracked files, expected $Checks"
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
				$writes = $outside, $first, $outside, $second
			} else {
				$scenario = 'stable links'
				$writes = $alias, $first, $second, $alias
			}
			Invoke-MonitoredTrial {
				[File]::WriteAllText($first, 'base')
				[File]::SetLastWriteTimeUtc($first, $stamp)
				$null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
				$before = Get-HotReadStats { Compare-Status $all -ExpectedRows @() }
				# Git must inspect the two hardlinks even while clean.
				# A later write may be reported only outside the worktree.
				if ($before.journal -and ($before.cleanEntries -ne $before.indexEntries - 2 -or
					(Get-FastGitTraceValue $trace 'tracked/checked') -ne 2)) {
					throw "$scenario unexpectedly certified a shared file"
				}
				$dirty = $false
				foreach ($name in $writes) {
					$dirty = !$dirty
					if ($dirty) {
						[File]::WriteAllText($name, 'linked edit')
						$rows = 'base/7.txt', 'base/8.txt'
					} else {
						[File]::WriteAllText($name, 'base')
						[File]::SetLastWriteTimeUtc($name, $stamp)
						$rows = @()
					}
					# Check before opening either sibling through its own name.
					$after = Compare-Status $all $before -Checks 2 -ExpectedRows $rows
					$before = Compare-Status $all $after -Checks 2 -Hit -ExpectedRows $rows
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
	$directory = if ($scenario -in 'root', 'root-rewrite') {
		"$repo/ScratchTop"
	} elseif ($scenario -eq 'siblings') {
		"$generated/Old"
	} else {
		"$repo/Scratch/Generated"
	}
	$file = "$directory/single.txt"
	$tracked = "$repo/base/4.txt"
	$linked = "$repo/base/5.txt"
	Invoke-MonitoredTrial {
		# Start with an existing tree. Creating and deleting a file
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
		$initialRows = @()
		if ($scenario -eq 'siblings') {
			$initialRows += '? Tools/Generated/Old/single.txt'
			$survivors = 'Tools/Generated/Existing', 'Source/Packages/one'
			foreach ($dir in $survivors) {
				[void][Directory]::CreateDirectory("$repo/$dir")
				[File]::WriteAllText("$repo/$dir/loose.txt", 'initial')
				[Directory]::SetLastWriteTimeUtc("$repo/$dir", $stamp)
				$initialRows += "? $dir/loose.txt"
			}
			# Settle the initial directories before requiring a full hit.
			foreach ($dir in $directory, $generated, "$repo/Tools") {
				[Directory]::SetLastWriteTimeUtc($dir, $stamp)
			}
		}
		$null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
		$cold = Get-Stats
		$before = Get-HotReadStats { Compare-Status $all -ExpectedRows $initialRows }
		if ($before.directoryPublishes -le $cold.directoryPublishes -or
			(Get-FastGitTraceValue $trace 'directory/hit') -ne 1) {
			throw "$scenario did not start with a verified directory view"
		}
		if ($scenario -eq 'root-rewrite') {
			# Resolve the directory ID in a separate batch while it still exists.
			[File]::WriteAllText($file, 'observed')
			$before = Compare-Status $all $before -Checks 0 -ExpectedRows $initialRows
		}
		$expected = @('base/4.txt')
		[File]::WriteAllText($tracked, 'tracked edit')
		if ($scenario -in 'rewrite', 'root-rewrite', 'link') {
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
			if ($scenario -eq 'siblings') {
				# ReFS may report Existing as modified when it loses a leaf.
				# Keep both directories and remove only their loose files.
				foreach ($dir in $survivors) {
					[File]::Delete("$repo/$dir/loose.txt")
				}
				# Three direct creations outnumber Old and its single leaf.
				foreach ($i in 1..3) {
					[void][Directory]::CreateDirectory("$generated/New$i")
					[File]::WriteAllText("$generated/New$i/file", 'new')
					$expected += "? Tools/Generated/New$i/file"
				}
			}
			# A vanished top-level parent may invalidate all directory
			# entries. Its removal does not dirty unrelated tracked files.
			if ($scenario -in 'delete', 'rewrite', 'root', 'root-rewrite', 'siblings') {
				$after = Compare-Status $all $before -Checks 1 -ExpectedRows $expected `
					-Refresh:($scenario -ne 'root')
			} else {
				$after = Compare-Status $all -ExpectedRows $expected
				if ($after.pid -ne $before.pid -or $after.hits + $after.misses -le
					$before.hits + $before.misses) {
					throw "$scenario bypassed or restarted PID $($before.pid)"
				}
			}
			$settled = Get-HotReadStats { Compare-Status $all -ExpectedRows $expected }
			if ($settled.pid -ne $before.pid -or
				(Get-FastGitTraceValue $trace 'directory/hit') -ne 1) {
				throw "$scenario did not establish a reusable view after deletion"
			}
			Write-Host "$scenario passed with journal=$($before.journal)."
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
			if ($scenario -eq 'siblings') {
				Remove-GeneratedTree
				# Leave the empty parent stable for the next case.
				[Directory]::SetLastWriteTimeUtc("$repo/Tools", $stamp)
			}
		}
	}
}

function Invoke-PausedStatus([string[]]$Command, [scriptblock]$During) {
	[File]::Delete("$sandbox/checks")
	[File]::WriteAllText("$sandbox/hold", '')
	[File]::WriteAllText($trace, '')
	$observed = @{}
	$actual = Invoke-Program $client $Command `
		-Environment @{ FASTGIT_TEST_PAUSE = '1'; GIT_TRACE2_EVENT = $trace } -OnStarted {
		param($reader)
		try {
			$clock = [Diagnostics.Stopwatch]::StartNew()
			while (![File]::Exists("$sandbox/checks")) {
				if ($reader.WaitForExit(10) -or $clock.ElapsedMilliseconds -gt 8000) {
					throw 'No foreground clean filter in progress'
				}
			}
			# Passive stats must return with the foreground filter still
			# blocked. No worker may start before this reader exits.
			$observed.stats = Get-Stats
			if ($observed.stats.running -and $observed.stats.rebuildPid) {
				throw 'The rebuild worker started while its triggering status was paused'
			}
			& $During
			if ($reader.HasExited) { throw 'The status ended before the filter was released' }
		} finally {
			[File]::Delete("$sandbox/hold")
		}
	}
	if ((Get-FastGitTraceValue $trace 'rebuild_bypass') -eq 1) {
		if (!$observed.stats.running -or !$observed.stats.rebuilding) {
			throw 'Passive stats missed the queued rebuild while the filter was paused'
		}
		$null = Wait-ReadRebuild $observed.stats
		Assert-RebuildTrace $trace
	}
	Assert-SingleStatus "paused $Command"
	if ([File]::ReadAllLines("$sandbox/checks").Length -ne 1) {
		throw 'The foreground status replayed a clean filter'
	}
	$actual
}

function Test-SkipHashStatus {
	# The status has seen base/5.txt when it pauses on base/6.txt. The
	# optional lock is still free for a writer with a different staged OID.
	$other = 'base/5.txt'
	$touch = "$repo/base/6.txt"
	$skip = '-c', 'index.skipHash=true'
	$null = Invoke-Native ($skip + 'update-index' + '--force-write-index')
	$old = [File]::ReadAllBytes($index)
	if ($old[-20..-1] -ne 0) { throw 'Expected an all-zero SHA-1 index checksum before status' }
	$oldOid = $utf8.GetString((Invoke-Native @('rev-parse', '--verify', ":$other")).Stdout).Trim()
	$debug = 'ls-files', '--debug', '--', 'base/6.txt'
	$before = $utf8.GetString((Invoke-Native $debug).Stdout)
	$mtime = $stamp.AddDays(3)
	[File]::SetLastWriteTimeUtc($touch, $mtime)
	$target = "mtime: $([DateTimeOffset]::new($mtime).ToUnixTimeSeconds()):"

	# Prove that the same stat-only edit causes Git to write the index
	# without a concurrent add. Run the control on a private copy.
	$copy = @{ FASTGIT_BYPASS = '1'; GIT_INDEX_FILE = "$sandbox/optional.index" }
	[File]::Copy($index, $copy.GIT_INDEX_FILE)
	$reference = Invoke-Program $Git ($skip + $none) -Environment $copy
	$updated = $utf8.GetString((Invoke-Program $Git $debug -Environment $copy).Stdout)
	if ($reference.Stdout.Length -or $before.Contains($target) -or !$updated.Contains($target) -or
		![Linq.Enumerable]::SequenceEqual($old, [File]::ReadAllBytes($index))) {
		throw "Expected a private stat-only refresh. Before [$before] after [$updated]"
	}
	$published = @{}
	$actual = Invoke-PausedStatus ($skip + $none) {
		if ([File]::Exists("$index.lock")) { throw 'Status locked the index before refresh completed' }
		[File]::WriteAllText("$repo/$other", 'concurrent stage')
		[File]::SetLastWriteTimeUtc("$repo/$other", $stamp.AddDays(4))
		$null = Invoke-Native ($skip + 'add' + '--' + $other)
		$published.oid = $utf8.GetString((Invoke-Native @('rev-parse', '--verify', ":$other")).Stdout).Trim()
		$expectedOid = $utf8.GetString((Invoke-Native @('hash-object', '--', $other)).Stdout).Trim()
		$published.index = [File]::ReadAllBytes($index)
		$published.mtime = [File]::GetLastWriteTimeUtc($index)
		if ($published.oid -ceq $oldOid -or $published.oid -cne $expectedOid -or
			($published.index[-20..-1] -ne 0)) {
			throw 'The concurrent add must publish a new object with a zero index checksum'
		}
	}
	Assert-ProgramEqual $actual $reference 'optional status used its original index'
	$final = $utf8.GetString((Invoke-Native @('rev-parse', '--verify', ":$other")).Stdout).Trim()
	if ($final -cne $published.oid -or [File]::Exists("$index.lock") -or
		[File]::GetLastWriteTimeUtc($index) -ne $published.mtime -or
		![Linq.Enumerable]::SequenceEqual($published.index, [File]::ReadAllBytes($index))) {
		throw "Optional status replaced a concurrent zero-checksum index. Expected $($published.oid), got $final"
	}
	[File]::SetLastWriteTimeUtc($touch, $stamp)
	[File]::WriteAllText("$repo/$other", 'base')
	[File]::SetLastWriteTimeUtc("$repo/$other", $stamp)
	$null = Invoke-Native @('add', '--', $other)
	Write-Host 'Optional status preserved the concurrent add with index.skipHash=true.'
}

function Test-IndexDuringStatus {
	# The same-size edit is clean under the original stat policy. Moving
	# only the index timestamp makes this entry racy for the next Git.
	$filter = @'
echo checked >>../checks
if test -n "$FASTGIT_TEST_PAUSE"
then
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
	$path = "$repo/base/6.txt"
	$attributes = "$repo/.git/info/attributes"
	[File]::WriteAllText($attributes, "base/6.txt filter=pause`n")
	$null = Invoke-Native @('config', 'filter.pause.clean', $filter.Replace("`r", ''))
	$original = $null
	try {
		Test-SkipHashStatus
		$original = [File]::GetLastWriteTimeUtc($index)
		$hash = (Get-FileHash -LiteralPath $index).Hash
		[File]::SetLastWriteTimeUtc($path, $stamp.AddDays(2))
		[File]::WriteAllText($race, 'edit')
		[File]::SetLastWriteTimeUtc($race, $raceTime)
		$reference = Invoke-Native ($scan + $all)
		if ($reference.Stdout.Length) { throw 'Expected the edit to precede the racy window' }

		$actual = Invoke-PausedStatus (@('--no-optional-locks') + $all) {
			[File]::SetLastWriteTimeUtc($index, $raceTime)
		}
		Assert-ProgramEqual $actual $reference 'in-flight status kept its original index'
		if ([File]::GetLastWriteTimeUtc($index) -ne $raceTime -or
			(Get-FileHash -LiteralPath $index).Hash -cne $hash) {
			throw 'Read-only status wrote the index'
		}

		$first = Get-Stats
		$scenario = 'index timestamp changed during status'
		$readOnly = $true
		$initialIndex = Get-IndexState
		$next = Compare-Status $all -ExpectedRows @('base/1.txt')
		if (!$first.running -or $first.pid -ne $next.pid) {
			throw 'Expected the new index version on the original daemon'
		}
		# The racy path and stat-only filter stay uncertified.
		$null = Compare-Status $all $next -Hit -Checks 2 -ExpectedRows @('base/1.txt')
		Write-Host 'Foreground filter ran once. The next Git detected the racy edit.'
	} finally {
		[File]::Delete("$sandbox/hold")
		[File]::Delete($attributes)
		[File]::WriteAllText($race, 'base')
		[File]::SetLastWriteTimeUtc($race, $raceTime)
		if ($original) { [File]::SetLastWriteTimeUtc($index, $original) }
		[File]::SetLastWriteTimeUtc($path, $stamp)
		$null = Invoke-Native @('config', '--unset', 'filter.pause.clean')
		$null = Invoke-Program $Exe @('self', 'stop')
	}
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
			$null = Invoke-Program $Exe $reset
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
		$last = Compare-Status $all $last -Checks 0
		$last = Compare-Status $normal $last -Checks 0
		$last = Compare-Status $long $last -Checks 0 -Hit
	} else {
		$last = Compare-Status $long
	}
	$checks = switch ($scenario) {
		'modes' { 0 }
		'racy' { 1 }
		'bulk' { $bulk.Count }
		default { -1 }
	}
	$last = Compare-Status $long $last -Hit -Checks $checks

	if ($scenario -eq 'bulk') {
		# Add more than 512 changes without forcing another full pass.
		foreach ($file in $base[99..630]) {
			[File]::WriteAllText($file, 'longer')
			[File]::SetLastWriteTimeUtc($file, $stamp.AddDays(1))
		}
		$checks += $base[99..630].Count
		$last = Compare-Status $long $last -Checks $checks
		$last = Compare-Status $long $last -Hit -Checks $checks
	}

	[File]::WriteAllText($loose, 'new')
	$last = Compare-Status $long $last -Refresh -Checks $checks
	$last = Compare-Status $all $last
	$last = Compare-Status ($all + '--') $last -Hit -Checks $checks
	$last = Compare-Status ($none + '--') $last
	$last = Compare-Status $normal $last
	$last = Compare-Status ($long + '--') $last -Hit
	if ($scenario -eq 'modes') {
		# Normal still reports Tools/ while -uall sees both files.
		$other = "$repo/Tools/second.txt"
		[File]::WriteAllText($other, 'another')
		$last = Compare-Status $long $last -Refresh
		$last = Compare-Status $all $last -Refresh
		[File]::Delete($other)
		$last = Compare-Status $long $last -Refresh

		# Deleting a whole tree can leave USN with only its surviving
		# parent. Keep a visible sibling in the same untracked scope.
		foreach ($group in 1..8) {
			$dir = "$generated/group$group"
			[void][Directory]::CreateDirectory($dir)
			foreach ($i in 1..17) {
				[File]::WriteAllText("$dir/test-$i.cs", 'generated')
			}
		}
		$last = Compare-Status $all $last -Refresh
		$last = Compare-Status $long $last -Refresh
		Remove-GeneratedTree
		$last = Compare-Status $all $last -Refresh
		$last = Compare-Status $long $last -Refresh
	}
	if ($scenario -eq 'rename') {
		$last = Compare-Status ($all + '--no-renames') $last
		$last = Compare-Status ($all + '--branch' + '--renames') $last
	}

	[File]::Delete($loose)
	$last = Compare-Status $long $last -Refresh
	$last = Compare-Status $all $last -Refresh
	$last = Compare-Status $normal $last -Hit
	Assert-ProgramEqual (Invoke-Native $stage) $entries "$scenario OIDs"
	Write-Host "$scenario passed with $($last.trackedHits) tracked hits," `
		"$($last.directoryHits) directory hits and $($last.directoryRefreshes) partial refreshes."
}

$sandbox = New-TestSandbox
$repo = "$sandbox/warm status"
$trace = "$sandbox/warm-status.jsonl".Replace('\', '/')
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
	$version = Invoke-Program $client @('--version')
	$reference = Invoke-Native @('--version')
	$suffix = ' \(FastGit [^)]+\)$'
	$have = $utf8.GetString($version.Stdout).Trim() -replace $suffix
	$want = $utf8.GetString($reference.Stdout).Trim() -replace $suffix
	if ($have -cne $want) { throw "Git versions differ: $have, $want" }
	$null = Invoke-Native @('init', '-q', '-b', 'main',
		'--object-format=sha1')
	$null = Invoke-Native @('config', 'core.autocrlf', 'false')
	$null = Invoke-Native @('config', 'core.trustctime', 'false')
	$null = Invoke-Native @('config', 'core.untrackedCache', 'false')
	$null = Invoke-Native @('config', 'advice.statusUoption', 'false')
	[File]::WriteAllText($ignore, $rules)
	[File]::SetLastWriteTimeUtc($ignore, $stamp)
	# Both leaves have enough edits to expose a per-file fallback.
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

	foreach ($case in 'delete', 'rewrite', 'root', 'root-rewrite', 'move', 'rules', 'siblings') {
		Test-DirectoryRemoval $case
	}
	$format = [DriveInfo]::new([Path]::GetPathRoot($repo)).DriveFormat
	if ($format -in 'NTFS', 'ReFS') {
		Test-DirectoryRemoval 'link'
		Test-StableLinks
	}
	$null = Invoke-Program $Exe @('self', 'stop')
	[Directory]::Delete("$repo/Scratch")
	Test-IndexDuringStatus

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

	# Both endpoints must survive a change in native rename policy.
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
