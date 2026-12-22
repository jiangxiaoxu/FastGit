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
	$root = Split-Path (Split-Path $client)
	$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
	if (!$Git) { $Git = $client }
}
if (!$Git) { $Git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source }
$Git = (Get-Item -LiteralPath $Git).FullName
$settings = @{ COLUMNS = '120' }
if (!$bundled) { $settings.PATH = "$(Split-Path $Git);$env:PATH" }
$utf8 = [Text.Encoding]::UTF8

function Invoke-Native([string[]]$Command, [int]$Exit = 0, [string]$IndexFile) {
	$envs = @{ FASTGIT_BYPASS = '1'; COLUMNS = '120' }
	if ($IndexFile) { $envs.GIT_INDEX_FILE = $IndexFile }
	Invoke-Program $Git $Command -Environment $envs -ExpectedExit $Exit
}

function Assert-NativeStatus([string[]]$Query, $Expected, [switch]$Write, [switch]$PassThru) {
	$trace = "$sandbox/$([guid]::NewGuid()).jsonl"
	$envs = $settings + @{ GIT_TRACE2_EVENT = $trace.Replace('\', '/') }
	$actual = Invoke-Program $client $Query -Environment $envs -ExpectedExit -1
	Assert-ProgramEqual $actual $Expected "$Query"
	# Git must execute once, even when every cache request hits. Check
	# rendering separately, since parse failures never reach the printer.
	$events = [File]::ReadLines($trace) | ConvertFrom-Json
	$commands = @($events | Where-Object event -CEQ 'cmd_name' | Where-Object name -CEQ 'status')
	if ($commands.Count -ne 1) { throw "$Query ran $($commands.Count) times" }
	$regions = $events | Where-Object event -CEQ 'region_enter' | Where-Object sid -CEQ $commands[0].sid
	$prints = @($regions | Where-Object category -CEQ 'status' | Where-Object label -CEQ 'print')
	$writes = @($regions | Where-Object category -CEQ 'index' | Where-Object label -CEQ 'do_write_index')
	if ((!$Expected.ExitCode -and $prints.Count -ne 1) -or $writes.Count -ne [int]$Write.IsPresent) {
		throw "$Query printed $($prints.Count) times and wrote $($writes.Count) indexes"
	}
	if ([File]::Exists("$index.lock") -or (!$Write -and
		([File]::GetLastWriteTimeUtc($index) -ne $mtime -or
		 ![Linq.Enumerable]::SequenceEqual($bytes, [File]::ReadAllBytes($index))))) {
		throw "Unexpected index change or lock for $Query"
	}
	if ($PassThru) { $trace }
}

function Assert-Status([string[]]$Options, [string[]]$Config = @(), [string]$Pattern, [int]$Exit = 0) {
	$query = @('--no-optional-locks') + $Config + 'status' + $Options
	$expected = Invoke-Native $query $Exit
	if ($Pattern -and $utf8.GetString($expected.Stdout) -cnotmatch $Pattern) {
		throw "Unexpected Git fixture for $query. Expected /$Pattern/"
	}
	Assert-NativeStatus $query $expected
	# Only the bundled client can serve a second read from FastGit.
	if ($bundled) { Assert-NativeStatus $query $expected }
}

function Assert-ReusedData([string[]]$Seed, [string[]]$Query, [switch]$Different, [switch]$NoUntracked,
	$First = (Invoke-Native $Seed)) {
	$expected = Invoke-Native $Query
	if ($Different) {
		if ([Linq.Enumerable]::SequenceEqual($First.Stdout, $expected.Stdout)) {
			throw "Git did not change the display for $Query"
		}
	} else {
		Assert-ProgramEqual $expected $First "Git options $Query"
	}
	Invoke-MonitoredTrial {
		Assert-NativeStatus $Seed $First
		if ($bundled) { $before = Get-Stats -Wait }
		$trace = Assert-NativeStatus $Query $expected -PassThru
		if (!$bundled) { return }
		$after = Get-Stats
		Assert-ReadContinuity $before $after "$Query" -DeferredDelete
		# A server hit alone does not prove that Git used the data.
		$tracked = Get-FastGitTraceValue $trace 'tracked/hits'
		$directory = Get-FastGitTraceValue $trace 'directory/hit'
		if (!$after.running -or !$after.watching -or $before.pid -ne $after.pid -or
			$after.overflows -ne $before.overflows -or
			($after.journal -and ($after.trackedHits -ne $before.trackedHits + 1 -or $tracked -lt 1)) -or
			(!$NoUntracked -and $directory -ne 1) -or
			$after.directoryHits -ne $before.directoryHits + [int](!$NoUntracked) -or
			$after.directoryMisses -ne $before.directoryMisses) {
			$data = @($before, $after) | Select-Object pid, journal, trackedHits, trackedMisses,
				directoryHits, directoryMisses, overflows, lastGap | ConvertTo-Json -Compress
			throw "Expected data reuse for $Query. Tracked $tracked, directory $directory. $data"
		}
	}
}

function Test-ObjectLoss {
	# A warm worktree cannot hide a missing object under an unchanged HEAD.
	$records = '--porcelain=v2', '-z'
	Assert-Status $records
	$oids = Invoke-Native @('rev-parse', 'HEAD', 'HEAD^{tree}')
	$commit, $tree = $utf8.GetString($oids.Stdout).Trim() -split '\s+'
	foreach ($case in 'tree', 'commit', 'overwrite') {
		$options = $records
		$oid = $commit
		if ($case -ne 'commit') {
			$options += '--branch'
			$oid = $tree
			Assert-Status $options
		}
		$object = "$repo/.git/objects/$($oid.Substring(0, 2))/$($oid.Substring(2))"
		$saved = "$sandbox/saved-object"
		if ($case -eq 'overwrite') { [File]::Copy($object, $saved) }
		else { [File]::Move($object, $saved) }
		try {
			if ($case -eq 'overwrite') {
				[File]::SetAttributes($object, [FileAttributes]::Normal)
				[File]::WriteAllBytes($object, [byte[]]@(0, 1, 2))
			}
			$query = @('--no-optional-locks', 'status') + $options
			$expected = Invoke-Native $query 128
			Assert-NativeStatus $query $expected
		} finally {
			[File]::Move($saved, $object, $true)
		}
		Assert-Status $records
	}
}

function Test-OptionalRefresh {
	# Git must distinguish same-length edits from stat-only
	# touches while retaining the unrelated staged changes in this repo.
	[void][Directory]::CreateDirectory("$repo/.git/info")
	[File]::WriteAllText("$repo/.git/info/attributes", "*.txt text eol=lf`n")
	foreach ($file in 'first.txt', 'second.txt', 'third.txt') {
		[File]::SetLastWriteTimeUtc("$repo/$file", $stamp.AddMinutes(5))
	}
	[File]::WriteAllText("$repo/second.txt", "edit`n")
	[File]::SetLastWriteTimeUtc("$repo/second.txt", $stamp.AddMinutes(6))
	Assert-Status @('-szbuall')
	# Compare a single optional write with Git on an identical private index.
	$query = 'status', '-szbuall'
	$copy = "$sandbox/reference.index"
	[File]::Copy($index, $copy)
	$staged = Invoke-Native @('ls-files', '--stage', '-z')
	$expected = Invoke-Native $query -IndexFile $copy
	if ([Linq.Enumerable]::SequenceEqual($bytes, [File]::ReadAllBytes($copy))) {
		throw 'Expected Git to refresh a stat-only change'
	}
	if ($bundled) { $before = Get-Stats }
	Assert-NativeStatus $query $expected -Write
	if ($bundled) {
		$after = Get-Stats
		if ($after.pid -ne $before.pid -or $after.writerChecks -ne $before.writerChecks) {
			throw 'Optional status entered the explicit writer queue or restarted the service'
		}
	}
	$debug = 'ls-files', '--debug'
	Assert-ProgramEqual (Invoke-Native $debug) (Invoke-Native $debug -IndexFile $copy) 'refreshed stat'
	Assert-ProgramEqual (Invoke-Native @('ls-files', '--stage', '-z')) $staged 'staged objects'
}

$sandbox = New-TestSandbox
$repo = "$sandbox/status options"
$index = "$repo/.git/index"
try {
	foreach ($dir in 'src', 'loose', 'ignored') { [void][Directory]::CreateDirectory("$repo/$dir") }
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	[File]::AppendAllText("$repo/.git/config", "`n[user]`nname=Test`nemail=test@example.invalid`n")
	$stamp = [DateTime]::UtcNow.Date.AddDays(-1)
	[File]::WriteAllText("$repo/.gitignore", "ignored/`n*.tmp`n")
	[File]::WriteAllText("$repo/src/tracked", "base`n")
	[File]::WriteAllText("$repo/old name", "line`n" * 10)
	foreach ($file in 'first.txt', 'second.txt', 'third.txt') {
		[File]::WriteAllText("$repo/$file", "base`n")
		[File]::SetLastWriteTimeUtc("$repo/$file", $stamp)
	}
	foreach ($file in '.gitignore', 'src/tracked', 'old name') {
		[File]::SetLastWriteTimeUtc("$repo/$file", $stamp)
	}
	$null = Invoke-Native @('add', '--', '.gitignore', 'src/tracked', 'old name', '*.txt')
	$null = Invoke-Native @('commit', '-qm', 'base')
	$other = Invoke-Native @('commit-tree', 'HEAD^{tree}', '-p', 'HEAD', '-m', 'other')
	$null = Invoke-Native @('branch', 'upstream', $utf8.GetString($other.Stdout).Trim())
	$null = Invoke-Native @('branch', '--set-upstream-to=upstream')
	$null = Invoke-Native @('commit', '--allow-empty', '-qm', 'ahead')
	$empty = $utf8.GetString((Invoke-Native @('mktree')).Stdout).Trim()
	$replacement = $utf8.GetString((Invoke-Native @('commit-tree', $empty,
		'-m', 'empty replacement')).Stdout).Trim()
	foreach ($item in 1, 2) {
		[File]::AppendAllText("$repo/src/tracked", "stash $item")
		$null = Invoke-Native @('stash', 'push', '-q')
	}
	$null = Invoke-Native @('mv', 'old name', 'new name')
	foreach ($file in 'src/tracked', 'new name') {
		[File]::AppendAllText("$repo/$file", "staged`n")
		[File]::SetLastWriteTimeUtc("$repo/$file", $stamp.AddMinutes(1))
	}
	$null = Invoke-Native @('add', '--', 'src/tracked', 'new name')
	[File]::AppendAllText("$repo/src/tracked", "unstaged`n")
	foreach ($file in 'loose/一', 'ignored/file', 'hidden.tmp', '--verbose', 'other name') {
		[File]::WriteAllText("$repo/$file", 'data')
	}
	# Keep a stat-only change pending throughout the read-only matrix.
	[File]::SetLastWriteTimeUtc("$repo/.gitignore", $stamp.AddMinutes(2))
	$bytes = [File]::ReadAllBytes($index)
	$mtime = [File]::GetLastWriteTimeUtc($index)
	Assert-Status @('--porcelain=2', '-z') -Pattern '2 R\. [^\0]+ new name\0old name\0'

	# Include Git's generated negations and any future public additions.
	$list = Invoke-Native @('status', '--git-completion-helper')
	$options = $utf8.GetString($list.Stdout).Trim() -split '\s+' -cne '--'
	if ($options.Count -lt 27) { throw "Incomplete status option list: $options" }
	foreach ($option in $options) {
		Assert-Status $option
	}
	Assert-Status @('-vv', '--long') -Pattern 'diff --git'
	Assert-Status @('-vvs', '--branch', '--no-ahead-behind')
	Assert-Status @('-vv', '--porcelain=1', '--null', '-uall')
	Assert-Status @('-szbuall') -Pattern '\?\? loose/一\0'
	Assert-Status @('--porcelain=2', '-b', '--no-ahead-behind') -Pattern '# branch.ab \+\? -\?'
	Assert-Status @('--porcelain=v2', '--null', '--no-null', '-b', '--no-branch')
	Assert-Status @('--short', '--no-short', '--verbose', '--no-verbose')
	Assert-Status @('--porcelain=1', '--no-porcelain', '--long', '--no-long', '-z')
	Assert-Status @('--show-stash', '--no-show-stash', '--porcelain=2')
	Assert-Status @('--column=always,row,dense', '--long') -Pattern '--verbose +loose/'
	Assert-Status @('--column', '--no-column', '--long')
	Assert-Status @('--short', '-M100%', '--no-renames')
	Assert-Status @('-s', '--find-renames=50%', '--renames') -Pattern '^R '
	Assert-Status @('-s', '--ignored=matching', '-uall') -Pattern '!! ignored/'
	Assert-Status @('-s', '--ignored=traditional', '--no-ignored', '-unormal')
	Assert-Status @('--ignored=no', '--ignore-submodules=dirty', '--no-ignore-submodules', '-s')
	Assert-Status @('src', '-sb')
	Assert-Status @('-s', '--', '--verbose') -Pattern '^\?\? --verbose\n$'
	Assert-Status @('--porcelain=2', '-z', '--', ':(glob)src/**', 'new name')

	Assert-Status @() -Config @('-c', 'status.short=true', '-c', 'status.branch=true')
	Assert-Status @('-sb') -Config @('-c', 'status.aheadBehind=false')
	Assert-Status @('--porcelain=2') -Config @('-c', 'status.showStash=true') -Pattern '# stash 2'
	Assert-Status @('-z') -Config @('-c', 'status.showUntrackedFiles=no')
	Assert-Status @('-z') -Config @('-c', 'status.showUntrackedFiles=all') -Pattern 'loose/一\0'
	Assert-Status @('-z', '-uno', '--no-untracked-files') -Config @(
		'-c', 'status.showUntrackedFiles=no', '-c', 'status.showUntrackedFiles=all') -Pattern 'loose/一\0'
	Assert-Status @('-zuall') -Config @('-c', 'status.showUntrackedFiles=no') -Pattern 'loose/一\0'
	Assert-Status @('--porcelain=2', '-uall') -Config @('-c', 'core.quotePath=false') -Pattern '\? loose/一\n'

	# Git alone interprets abbreviations and aliases. Reuse the same
	# metadata across both equivalent spellings and distinct printers.
	$read = '--no-optional-locks', 'status'
	$plain = $read + @('--porcelain=v2', '-zuall')
	# The fixture stays read-only. Run every seed, but obtain its Git baseline once.
	$baseline = Invoke-Native $plain
	Assert-ReusedData $plain ($plain + '--ignored=no') -First $baseline
	Assert-ReusedData $plain (@('-c', 'status.showUntrackedFiles=all',
		'-c', 'status.branch=true', '--literal-pathspecs', '--no-optional-locks',
		'status', '--porcelain=2', '--null')) -First $baseline
	Assert-ReusedData $plain (@('-c', 'core.quotePath=false') + $plain) -First $baseline
	Assert-ReusedData $plain ($read + @('--porc=2', '--untr=all',
		'--no-bra', '--null', '--no-show-stash')) -First $baseline
	Assert-ReusedData ($plain + @('-b', '--no-ahead-behind')) ($read +
		@('-zbuall', '--porc=v2', '--ahead-behind', '--no-ahead'))
	Assert-ReusedData ($read + @('--porcelain=2', '-unormal')) ($read +
		@('--porc=2', '--untr=2'))
	Assert-ReusedData ($read + @('-sb', '-uall')) ($read +
		@('--shor', '--no-bra', '--bran', '-u'))
	Assert-ReusedData $plain ($read + @('-vv', '--long', '-uall')) -Different -First $baseline
	Assert-ReusedData ($plain + '-uno') ($read + @('-sb', '-uno')) -Different -NoUntracked
	Assert-Status @('--sho') -Exit 129

	# Move each ref independently, then remove a non-tip stash entry.
	$headers = '--porcelain=2', '--branch', '--show-stash', '--ahead-behind', '-z'
	Assert-Status @('--porcelain=v2', '-z')
	Assert-Status $headers -Pattern '# branch.ab \+1 -1\0# stash 2\0'
	if ($bundled) { $prior = Get-Stats }
	$null = Invoke-Native @('update-ref', 'refs/heads/upstream', 'HEAD^')
	Assert-Status $headers -Pattern '# branch.ab \+1 -0\0# stash 2\0'
	if ($bundled) {
		$next = Get-Stats
		if (Test-ReadReset $prior $next -DeferredDelete) {
			Assert-ReusedData ($read + $headers) ($read + $headers)
		} elseif ($next.pid -ne $prior.pid -or $next.overflows -ne $prior.overflows -or
			$next.indexTransitions -ne $prior.indexTransitions -or
			$next.directoryHits -ne $prior.directoryHits + 2 -or
			($next.journal -and $next.trackedHits -ne $prior.trackedHits + 2)) {
			throw 'An upstream-only update invalidated cached worktree data'
		}
	}
	$null = Invoke-Native @('update-ref', 'refs/heads/main', 'upstream')
	Assert-Status $headers -Pattern '# branch.ab \+0 -0\0# stash 2\0'
	$null = Invoke-Native @('stash', 'drop', '-q', 'stash@{1}')
	Assert-Status $headers -Pattern '# branch.ab \+0 -0\0# stash 1\0'
	$null = Invoke-Native @('stash', 'drop', '-q')
	Assert-Status $headers -Pattern '# branch.ab \+0 -0\0[12] '
	# A replacement changes the staged comparison under the same HEAD.
	$null = Invoke-Native @('replace', 'HEAD', $replacement)
	Assert-Status $headers -Pattern '1 A\. [^\0]+ new name\0'
	$null = Invoke-Native @('replace', '-d', 'HEAD')
	Assert-Status $headers -Pattern '2 R\. [^\0]+ new name\0old name\0'
	Test-ObjectLoss

	Assert-Status @('--long', '-z') -Exit 128
	Assert-Status @('--porcelain=3') -Exit 128
	Assert-Status @('-ubad') -Exit 128
	Assert-Status @('--ignored=matching', '-uno') -Exit 128
	Assert-Status @('--ignore-submodules=bad') -Exit 128
	Assert-Status @('--column=bad') -Exit 129
	Assert-Status @('--no-find-renames') -Exit 129
	# color.status and status.color overwrite the same setting in Git.
	[File]::AppendAllText("$repo/.git/config", "`n[color]`nstatus=never`n[status]`ncolor=always`n")
	Assert-Status @('--porcelain=2', '-s') -Pattern '\e\['
	Assert-Status @('-vs') -Pattern '\e\['
	[File]::AppendAllText("$repo/.git/config", "[color]`nstatus=never`n")
	Assert-Status @('-vs') -Pattern '\A[^\e]*\z'
	Test-OptionalRefresh
	# Git must diagnose the legacy setting even after warm status reads.
	[File]::AppendAllText("$repo/.git/config", "[core]`nuseBuiltinFSMonitor=invalid`n")
	$legacy = '--no-optional-locks', 'status', '--porcelain=v2', '--branch', '-z'
	foreach ($query in $legacy, (@('-C', 'src') + $legacy)) {
		$expected = Invoke-Native $query 128
		Assert-ProgramEqual (Invoke-Program $client $query -Environment $settings -ExpectedExit 128) `
			$expected 'legacy FSMonitor diagnostics'
	}
	if (!$bundled) {
		$stats = Invoke-Program $Exe @('self', 'stats', '--json') -Environment $settings
		if (($utf8.GetString($stats.Stdout) | ConvertFrom-Json).running) {
			throw 'Stock Git unexpectedly started a cache service'
		}
	}
	Write-Host "Status passed for $($options.Count) public options, combinations, refs and refresh."
} finally {
	Remove-TestSandbox @($repo)
}
