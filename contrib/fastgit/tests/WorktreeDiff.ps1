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

function Read-Checked([string[]]$Command, [int]$Exit = 0, $Output = $null,
	[int]$Checked = -1, [int]$Matched = $count, $Before = $null,
	[switch]$Optional, [switch]$Refresh, [switch]$LengthError, [switch]$Cached, [switch]$Hot,
	[switch]$EmptyBaseline, [int]$LiteralCount = 0) {
	$query = if ($Optional) { $Command } else { @('--no-optional-locks') + $Command }
	$bytes = [File]::ReadAllBytes($index)
	$time = [File]::GetLastWriteTimeUtc($index)
	$trace = "$sandbox/worktree.jsonl"
	[File]::WriteAllText($trace, '')
	$traced = $settings + @{ GIT_TRACE2_EVENT = $trace.Replace('\', '/'); GIT_TRACE2_EVENT_NESTING = '8' }
	$actual = Invoke-Program $client $query -Environment $traced -ExpectedExit -1

	# Give the reference process the exact index the caller started with.
	$copy = "$sandbox/reference.index"
	[File]::WriteAllBytes($copy, $bytes)
	[File]::SetLastWriteTimeUtc($copy, $time)
	$expected = Invoke-Program $Git $query -ExpectedExit $Exit `
		-Environment ($native + @{ GIT_INDEX_FILE = $copy })
	Assert-ProgramEqual $actual $expected "$Command"
	if ($null -ne $Output -and $utf8.GetString($expected.Stdout) -cne $Output) {
		throw "Unexpected reference output for $Command"
	}
	if ($LengthError -and !$utf8.GetString($expected.Stderr).Contains('Filename too long')) {
		throw "Expected a long-path diagnostic for $Command"
	}
	$published = [File]::ReadAllBytes($copy)
	$changed = ![Linq.Enumerable]::SequenceEqual($bytes, $published)
	if ($changed -ne $Refresh.IsPresent -or [File]::Exists("$index.lock") -or
		(!$Refresh -and $time -ne [File]::GetLastWriteTimeUtc($index)) -or
		![Linq.Enumerable]::SequenceEqual($published, [File]::ReadAllBytes($index))) {
		throw "Unexpected index update for $Command (refresh=$Refresh)"
	}

	# Even a fully warm invocation executes the original builtin once.
	$events = [File]::ReadLines($trace) | Where-Object {
		$_.Contains('"cmd_name"') -or $_.Contains('"do_write_index"')
	} | ConvertFrom-Json
	$commands = @($events | Where-Object event -CEQ 'cmd_name' |
		Where-Object { $_.name -in 'status', 'diff', 'diff-files', 'diff-index' })
	if ($commands.Count -ne 1 -or $commands[0].name -ne $Command[0]) {
		throw "Expected one Git invocation for $Command, got $($commands.Count)"
	}
	$writes = @($events | Where-Object event -CEQ 'region_enter' |
		Where-Object sid -CEQ $commands[0].sid | Where-Object label -CEQ 'do_write_index')
	if ($writes.Count -ne [int]$Refresh.IsPresent) {
		throw "$Command wrote $($writes.Count) indexes"
	}
	if (!$bundled) { return }
	$bypass = Get-FastGitTraceValue $trace 'rebuild_bypass'
	$after = Get-Stats -Wait:($null -ne $bypass)
	$hits = Get-FastGitTraceValue $trace 'tracked/hits'
	$direct = Get-FastGitTraceValue $trace 'tracked/checked'
	if ($Cached) {
		if ($null -ne $bypass -or $null -ne $hits -or $null -ne $direct -or
			$after.hits -ne $Before.hits -or $after.misses -ne $Before.misses) {
			throw "A staged comparison requested worktree data for $Command"
		}
		return $after
	}
	if ($Before -and $Before.running -and $Before.watching -and !$Refresh) {
		Assert-ReadContinuity $Before $after "$Command" -DeferredDelete
	}
	if (!$after.running -or !$after.watching) { throw "No active worktree watch for $Command" }
	if ($null -ne $bypass) {
		Assert-RebuildTrace $trace -LiteralCount $LiteralCount
		# The first full scan belongs to the worker. Never accept a
		# bypass for the second read or an expected incremental preload.
		if ($Hot -or $EmptyBaseline -or ($Checked -ge 0 -and $Checked -lt $Matched) -or
			!$after.rebuildsCompleted -or $after.rebuildsFailed -or (!$after.journal -and $after.cleanEntries) -or
			($Before -and $Before.running -and ($after.pid -ne $Before.pid -or
				$after.rebuildsCompleted -ne $Before.rebuildsCompleted + 1 -or
				$after.trackedMisses -ne $Before.trackedMisses + 1))) {
			throw "Unexpected tracked rebuild for $Command. $after"
		}
		return $after
	}
	# Without a journal or after a verified all-racy baseline, Git uses
	# its native preload. Neither case should start another rebuild.
	if (!$after.journal -or $EmptyBaseline) {
		if ($null -ne $hits -or $null -ne $direct -or $after.cleanEntries -or
			($EmptyBaseline -and (!$Before.running -or !$Before.watching -or $Before.cleanEntries -or
				$Before.rebuilding -or $after.rebuilding -or $after.generation -ne $Before.generation -or
				$after.trackedPublishes -ne $Before.trackedPublishes)) -or
			($Before -and $Before.running -and ($after.trackedHits -ne $Before.trackedHits -or
				$after.trackedMisses -ne $Before.trackedMisses + 1 -or
				$after.rebuildsStarted -ne $Before.rebuildsStarted))) {
			throw "Expected a native preload without tracked data for $Command. $after"
		}
		return $after
	}
	# The preload consumes only matching, ordinary stage-zero entries.
	if ($null -eq $hits -or $null -eq $direct -or [int]$hits + [int]$direct -ne $Matched -or
		($Checked -ge 0 -and $direct -ne $Checked)) {
		throw "Tracked preload for $Command checked $direct, reused $hits, expected $Checked of $Matched"
	}
	$after
}

function Assert-Diff([string[]]$Command, [int]$Checked, [int]$Matched = $count,
	[int]$Exit = 0, $Output = $null, [int]$FirstChecked = -1, [switch]$Cached, [switch]$EmptyBaseline,
	[int]$LiteralCount = 0) {
	$before = if ($bundled) { Get-Stats }
	$cold = Read-Checked $Command $Exit $Output $FirstChecked $Matched $before `
		-Cached:$Cached -EmptyBaseline:$EmptyBaseline -LiteralCount $LiteralCount
	if (!$bundled -or $Cached) { return }
	$hot = Read-Checked $Command $Exit $Output $Checked $Matched $cold -Hot -EmptyBaseline:$EmptyBaseline
	if ($cold.pid -ne $hot.pid -or $hot.overflows -ne $cold.overflows -or
		($cold.journal -and $Checked -lt $Matched -and
		 ($hot.trackedHits -ne $cold.trackedHits + 1 -or $hot.trackedMisses -ne $cold.trackedMisses))) {
		$data = @($cold, $hot) | Select-Object pid, journal, trackedHits, trackedMisses,
			cleanEntries, overflows, lastGap, lastInvalidation | ConvertTo-Json -Compress
		throw "Unexpected tracked reuse for $Command. $data"
	}
}

function Test-View([scriptblock]$Checks, [switch]$DiffFirst, [switch]$TrackedOnly,
	[int]$Matched = $count) {
	Invoke-MonitoredTrial {
		if ($bundled) { $null = Invoke-Program $Exe @('self', 'cache', 'invalidate') }
		if ($DiffFirst) {
			Assert-Diff $files $links -FirstChecked $count -Output ''
		}
		$before = if ($bundled) { Get-Stats }
		$query = if ($TrackedOnly) { $tracked } else { $status }
		$after = Read-Checked $query -Matched $Matched -Before $before
		if ($bundled -and $before.running) {
			$trackedReads = $after.trackedHits + $after.trackedMisses - $before.trackedHits - $before.trackedMisses
			$directories = $after.directoryHits + $after.directoryMisses - $before.directoryHits - $before.directoryMisses
			if (($after.journal -and $trackedReads -ne 1) -or
				($DiffFirst -and $after.journal -and $after.trackedHits -ne $before.trackedHits + 1) -or
				($TrackedOnly -and $directories) -or ($DiffFirst -and $directories -ne 1)) {
				throw "Unexpected data requests for $query (tracked=$trackedReads, directories=$directories)"
			}
		}
		& $Checks
	}
}

function Test-OutsideLink([switch]$TrackedOnly) {
	Test-View -TrackedOnly:$TrackedOnly {
		# Multi-link files must be checked even when every other path is warm.
		Assert-Diff $files 1 -Output '' -FirstChecked 1
		$before = if ($bundled) { Get-Stats }
		try {
			# Do not open the tracked name before the first client query.
			[File]::AppendAllText($outside, ' edit')
			$fresh = Read-Checked $names -Before $before -Output "linked`0"
			$null = Read-Checked $files -Before $fresh -Output "linked`0"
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
	foreach ($optional in $false, $true) {
		[File]::SetLastWriteTimeUtc("$repo/base/1.txt", $stamp.AddHours(1 + [int]$optional))
		Test-View { Assert-Diff $files ($dirty + 1) -Output $touched }
		# Both forms of Git diff may update a stat-only entry. Run each
		# writer once, outside any monitoring retry.
		$null = Read-Checked $names -Output $modified -Optional:$optional -Refresh
		$null = Read-Checked $files -Output $modified
	}
}

function Test-WideDiff {
	$sandbox = New-TestSandbox
	$repo = "$sandbox/wide diff"
	$index = "$repo/.git/index"
	try {
		[void][Directory]::CreateDirectory($repo)
		$null = Invoke-Native @('init', '-q', '-b', 'main', '--object-format=sha1')
		[File]::AppendAllText("$repo/.git/config", "[core]`nlongpaths=true`nautocrlf=false`nfscache=false`n")
		# Cover a wide, literal user scope and non-ASCII path ordering.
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

		$ready = Read-Checked $tracked -Checked $count -Output ''
		Assert-InitialRebuild $ready "$sandbox/worktree.jsonl"
		if ($ready.journal -and ($ready.cleanEntries -ne $count -or !$ready.trackedPublishes)) {
			throw "Expected a clean baseline for all $count tracked paths"
		}
		foreach ($path in $changed) { [File]::WriteAllText("$repo/$path", 'edit') }
		[File]::SetLastWriteTimeUtc("$repo/stat-only.txt", $stamp.AddHours(1))
		$raw = 'diff-files', '--raw', '--no-abbrev', '-z'
		# A monitoring gap can invalidate the previous seed. Reseed with
		# the current modified files only after a verified gap.
		Invoke-MonitoredTrial {
			param($retry)
			if ($retry) { $null = Read-Checked $tracked }
			Assert-Diff $raw $paths.Count -FirstChecked $paths.Count
			# Exclude one modified path. Even in reverse argument order,
			# a literal user pathspec must preserve the index's ordering.
			$selected = $changed[0..128] + 'stat-only.txt'
			$expected = ($selected -join "`0") + "`0"
			[Array]::Reverse($selected)
			$literal = $selected | ForEach-Object { ':(literal)' + $_ }
			Assert-Diff ($files + $literal) $selected.Count -Matched $selected.Count -Output $expected `
				-LiteralCount $literal.Count
			# A scoped request must not discard the other clean bits.
			Assert-Diff $raw $paths.Count -FirstChecked $paths.Count
		}
		$expected = ($changed -join "`0") + "`0"
		$null = Read-Checked $names -Refresh -Output $expected -Checked $paths.Count
		Assert-Diff $files $changed.Count -Output $expected
		Write-Host "Verified wide native diff and stat refresh on $count paths."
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
$links = [int]($volume -in 'NTFS', 'ReFS')
try {
	[void][Directory]::CreateDirectory("$repo/base")
	$null = Invoke-Native @('init', '-q', '-b', 'main', '--object-format=sha1')
	# In-place edits avoid deferred closes of replaced config files on ReFS.
	$config = "$repo/.git/config"
	[File]::AppendAllText($config, "[core]`nlongpaths=true`nautocrlf=false`nfscache=false`n[diff]`nrenames=copies`n")
	$stamp = [DateTime]::UnixEpoch.AddYears(50)
	$longName = ('x' * 140) + '/' + ('y' * 130)
	[void][Directory]::CreateDirectory([Path]::GetDirectoryName("$repo/$longName"))
	$special = '--', '[ab].txt', 'a.txt', 'b.txt', $longName
	foreach ($path in $special + (0..15 | ForEach-Object { "base/$_.txt" })) {
		[File]::WriteAllText("$repo/$path", 'base')
		[File]::SetLastWriteTimeUtc("$repo/$path", $stamp)
	}
	if ($links) {
		$outside = "$sandbox/outside"
		[File]::WriteAllText($outside, 'base')
		[File]::SetLastWriteTimeUtc($outside, $stamp)
		$null = New-Item -ItemType HardLink -Path "$repo/linked" -Target $outside
		$special += 'linked'
	}
	$count = 16 + $special.Count
	$null = Invoke-Native (@('--literal-pathspecs', 'add', '--', 'base') + $special)
	$null = Invoke-Native @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
		'commit', '-qm', 'base')
	Test-View -DiffFirst { Assert-Diff $names $links -FirstChecked $links -Output '' }
	if ($links) {
		Test-OutsideLink -TrackedOnly
		Test-OutsideLink
	}
	# The long-path setting is part of the native stat policy. A clean
	# entry from a previous invocation must not hide Git's diagnostic.
	[File]::AppendAllText($config, "[core]`nlongpaths=false`n")
	$null = Read-Checked $status -LengthError
	$null = Read-Checked $files -LengthError
	[File]::AppendAllText($config, "[core]`nlongpaths=true`n")

	[File]::AppendAllText("$repo/--", ' edit')
	[File]::AppendAllText("$repo/[ab].txt", ' edit')
	Test-View { Assert-Diff $names (2 + $links) -Output "--`0[ab].txt`0" }
	[File]::Delete("$repo/b.txt")
	$modified = "--`0[ab].txt`0b.txt`0"
	$touched = $modified + "base/1.txt`0"
	# Multi-link entries are checked on each invocation, even if clean.
	$dirty = 3 + $links
	Test-View {
		Assert-Diff $names $dirty -FirstChecked $dirty -Output $modified
		Assert-Diff $files $dirty -Output $modified
		Assert-Diff @('diff', '--raw', '-z', '--no-abbrev', '--') $dirty
		Assert-Diff @('diff', '--name-status', '--exit-code', '-z') $dirty -Exit 1
		Assert-Diff @('diff', '--quiet') $dirty -Exit 1 -Output ''
		# The last -- here is a filename. Only matched entries count.
		Assert-Diff ($names + '--' + '--') 1 -Matched 1 -Output "--`0"
		Assert-Diff ($names + '--' + ':(glob)b.txt') 1 -Matched 1 -Output "b.txt`0"

		try {
			[File]::AppendAllText("$repo/a.txt", ' changed')
			Assert-Diff $files ($dirty + 1) -FirstChecked ($dirty + 1) `
				-Output ($modified.Replace("b.txt", "a.txt`0b.txt"))
		} finally {
			[File]::WriteAllText("$repo/a.txt", 'base')
			[File]::SetLastWriteTimeUtc("$repo/a.txt", $stamp)
		}
		# The restored entry can be certified again after a direct check.
		Assert-Diff $files $dirty -FirstChecked ($dirty + 1) -Output $modified
	}
	Test-OptionalRefresh
	[File]::SetLastWriteTimeUtc("$repo/base/1.txt", $stamp.AddHours(3))
	[File]::AppendAllText($config, "[diff]`nautoRefreshIndex=false`n")
	Test-View { Assert-Diff ($names + '--') ($dirty + 1) -Output $touched }

	$mtime = [File]::GetLastWriteTimeUtc($index)
	[File]::SetLastWriteTimeUtc($index, $stamp)
	Test-View { Assert-Diff $files $count -EmptyBaseline }
	[File]::SetLastWriteTimeUtc($index, $mtime)

	# A nonempty blob with zero stat fields must be checked on each read.
	$oid = $utf8.GetString((Invoke-Native @('rev-parse', 'HEAD:base/3.txt')).Stdout).Trim()
	$null = Invoke-Native @('update-index', '--cacheinfo', "100644,$oid,base/3.txt")
	Test-View { Assert-Diff $files ($dirty + 2) -Output ($touched + "base/3.txt`0") }

	[File]::AppendAllText("$repo/base/2.txt", ' staged')
	[File]::SetLastWriteTimeUtc("$repo/base/2.txt", $stamp)
	$null = Invoke-Native @('add', '--', 'base/2.txt')
	Test-View {
		Assert-Diff $names ($dirty + 2)
		Assert-Diff ($names + 'HEAD' + '--') ($dirty + 2)
		Assert-Diff ($names + '--cached' + '--') 0 -Cached -Output "base/2.txt`0"
	}
	$stages = "0 $('0' * 40)`tbase/3.txt`n"
	foreach ($stage in 1..3) { $stages += "100644 $oid $stage`tbase/3.txt`n" }
	$null = Invoke-Program $Git @('update-index', '--index-info') -Environment $native `
		-StdinBytes $utf8.GetBytes($stages)
	Test-View -Matched ($count - 1) {
		# Index preload skips every nonzero stage.
		Assert-Diff @('diff-files', '--name-status', '-z') ($dirty + 1) -Matched ($count - 1)
	}
	Write-Host "Verified native worktree comparisons, pathspecs and index updates on $count paths."
} finally {
	Remove-TestSandbox @($repo)
}
