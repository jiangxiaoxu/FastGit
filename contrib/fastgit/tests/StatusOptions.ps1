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

function Assert-Status([string[]]$Options, [string[]]$Config = @(), [string]$Pattern,
	[switch]$Native, [int]$Exit = 0) {
	$query = @('--no-optional-locks') + $Config + 'status' + $Options
	$expected = Invoke-Native $query $Exit
	if ($Pattern -and $utf8.GetString($expected.Stdout) -cnotmatch $Pattern) {
		throw "Unexpected Git fixture for $query. Expected /$Pattern/"
	}
	Invoke-MonitoredTrial {
		$before = Get-Stats
		foreach ($pass in 1, 2) {
			$actual = Invoke-Program $client $query -Environment $settings -ExpectedExit -1
			Assert-ProgramEqual $actual $expected "$query"
			if ([File]::Exists("$index.lock") -or [File]::GetLastWriteTimeUtc($index) -ne $mtime -or
				![Linq.Enumerable]::SequenceEqual($bytes, [File]::ReadAllBytes($index))) {
				throw "Read changed the index for $query"
			}
			$after = Get-Stats
			if (!$after.running -or !$after.watching -or $after.indexWrites -or
				($before.running -and $after.pid -ne $before.pid)) {
				throw "Lost the read-only watch for $query"
			}
			if ($Native -or $Exit) {
				if ($after.hits -ne $before.hits -or ($Native -and
					($after.misses -ne $before.misses -or $after.gitCalls -ne $before.gitCalls))) {
					throw "Unexpected daemon query for $query"
				}
			} elseif ($before.running -and $after.forwarded -ne $before.forwarded) {
				throw "Unexpected fallback for $query. $($after.lastFallback)"
			} elseif ($pass -eq 2) {
				Assert-ReadContinuity $before $after "$query" -DeferredDelete
				if ($after.hits -ne $before.hits + 1 -or $after.misses -ne $before.misses -or
					$after.gitCalls -ne $before.gitCalls -or $after.overflows -ne $before.overflows -or
					$after.fullScans -ne $before.fullScans) {
					$data = @($before, $after) | ConvertTo-Json -Compress
					throw "Expected a hot reply for $query. $data"
				}
			}
			$before = $after
		}
	}
}

function Assert-EquivalentStatus([string[]]$Seed, [string[]]$Query) {
	$expected = Invoke-Native $Seed
	Assert-ProgramEqual (Invoke-Native $Query) $expected "Git options $Query"
	Invoke-MonitoredTrial {
		$before = Get-HotReadStats {
			Assert-ProgramEqual (Invoke-Program $client $Seed -Environment $settings) $expected "$Seed"
			Get-Stats
		}
		Assert-ProgramEqual (Invoke-Program $client $Query -Environment $settings) $expected "$Query"
		$after = Get-Stats
		Assert-ReadContinuity $before $after "$Query" -DeferredDelete
		if ($after.hits -ne $before.hits + 1 -or $after.gitCalls -ne $before.gitCalls -or
			$after.misses -ne $before.misses -or $after.fullScans -ne $before.fullScans -or
			$after.forwarded -ne $before.forwarded -or $after.indexWrites -or
			[File]::GetLastWriteTimeUtc($index) -ne $mtime -or
			![Linq.Enumerable]::SequenceEqual($bytes, [File]::ReadAllBytes($index))) {
			throw "Equivalent options did not share a read-only result for $Query"
		}
	}
}

function Test-ObjectLoss {
	# HEAD and the index never move. Exercise both the combined headers
	# and a records-only view with no cached Git text.
	$records = '--porcelain=v2', '-z'
	Assert-Status $records
	foreach ($case in 'tree', 'commit', 'overwrite') {
		$options = $records
		$revision = 'HEAD'
		if ($case -ne 'commit') {
			$options += '--branch'
			$revision = 'HEAD^{tree}'
			Assert-Status $options
		}
		$oid = $utf8.GetString((Invoke-Native @('rev-parse', $revision)).Stdout).Trim()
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
			$actual = Invoke-Program $client $query -Environment $settings -ExpectedExit -1
			Assert-ProgramEqual $actual $expected "object loss ($case)"
		} finally {
			[File]::Move($saved, $object, $true)
		}
		Assert-Status $records
	}
}

function Test-OptionalRefresh {
	# One Git batch must distinguish same-length edits from stat-only
	# touches while retaining the unrelated staged changes in this repo.
	[void][Directory]::CreateDirectory("$repo/.git/info")
	[File]::WriteAllText("$repo/.git/info/attributes", "*.txt text eol=lf`n")
	foreach ($file in 'first.txt', 'second.txt', 'third.txt') {
		[File]::SetLastWriteTimeUtc("$repo/$file", $stamp.AddMinutes(5))
	}
	[File]::WriteAllText("$repo/second.txt", "edit`n")
	[File]::SetLastWriteTimeUtc("$repo/second.txt", $stamp.AddMinutes(6))
	# Ref transitions can leave a scoped view with no complete stat plan.
	# Start a fresh read-only view before asking for an optional write.
	$null = Invoke-Program $Exe @('self', 'cache', 'invalidate') -Environment $settings
	Assert-Status @('-szbuall')
	# Compare a single optional write with Git on an identical private index.
	$query = 'status', '-szbuall'
	$copy = "$sandbox/reference.index"
	[File]::Copy($index, $copy)
	$staged = Invoke-Native @('ls-files', '--stage', '-z')
	$expected = Invoke-Native $query -IndexFile $copy
	$before = Get-Stats
	$actual = Invoke-Program $client $query -Environment $settings
	$after = Get-Stats
	Assert-ProgramEqual $actual $expected "$query"
	if ($after.gitCalls -ne $before.gitCalls + 2) {
		throw 'Expected one attribute lookup and a single batched content check'
	}
	if ($after.pid -ne $before.pid -or $after.indexWrites -ne $before.indexWrites + 1 -or
		$after.forwarded -ne $before.forwarded -or [File]::Exists("$index.lock")) {
		$data = @($before, $after) | Select-Object pid, hits, misses, forwarded, gitCalls,
			statScans, indexTransitions, indexWrites, lastFallback, lastInvalidation | ConvertTo-Json -Compress
		throw "Expected one daemon index write for $query. $data"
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
	$null = Invoke-Native @('config', 'user.name', 'Test')
	$null = Invoke-Native @('config', 'user.email', 'test@example.invalid')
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
		Assert-Status $option -Native:($option -ceq '--verbose')
	}
	Assert-Status @('-vv', '--long') -Native -Pattern 'diff --git'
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

	$plain = '--no-optional-locks', 'status', '--porcelain=v2', '-zuall'
	Assert-EquivalentStatus $plain ($plain + '--ignored=no')
	Assert-EquivalentStatus $plain (@('-c', 'status.showUntrackedFiles=all',
		'-c', 'status.branch=true', '--literal-pathspecs', '--no-optional-locks',
		'status', '--porcelain=2', '--null'))
	Assert-EquivalentStatus $plain (@('-c', 'core.quotePath=false') + $plain)
	if ($bundled) {
		# Only Git determines which abbreviations are valid. The first
		# request for an equivalent spelling must already be a hit.
		$read = '--no-optional-locks', 'status'
		Assert-EquivalentStatus $plain ($read + @('--porc=2', '--untr=all',
			'--no-bra', '--null', '--no-show-stash'))
		Assert-EquivalentStatus ($plain + @('-b', '--no-ahead-behind')) ($read +
			@('-zbuall', '--porc=v2', '--ahead-behind', '--no-ahead'))
		Assert-EquivalentStatus ($read + @('--porcelain=2', '-unormal')) ($read +
			@('--porc=2', '--untr=2'))
		Assert-EquivalentStatus ($read + @('-sb', '-uall')) ($read +
			@('--shor', '--no-bra', '--bran', '-u'))
		Assert-Status @('--sho') -Exit 129
	}

	# Move each ref independently, then remove a non-tip stash entry.
	$headers = '--porcelain=2', '--branch', '--show-stash', '--ahead-behind', '-z'
	$null = Invoke-Program $Exe @('self', 'cache', 'invalidate') -Environment $settings
	Assert-Status @('--porcelain=v2', '-z')
	Assert-Status $headers -Pattern '# branch.ab \+1 -1\0# stash 2\0'
	$prior = Get-Stats
	$null = Invoke-Native @('update-ref', 'refs/heads/upstream', 'HEAD^')
	Assert-Status $headers -Pattern '# branch.ab \+1 -0\0# stash 2\0'
	$next = Get-Stats
	if ($bundled -and $next.overflows -eq $prior.overflows -and
		($next.gitCalls -ne $prior.gitCalls + 1 -or
		 $next.indexTransitions -ne $prior.indexTransitions -or
		 $next.fullScans -ne $prior.fullScans -or $next.statScans -ne $prior.statScans)) {
		throw 'An upstream-only update did more than recompute the status headers'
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
	# Internal status readers disable FSMonitor. They must not hide a
	# diagnostic from the deprecated setting that Git would have read.
	[File]::AppendAllText("$repo/.git/config", "[core]`nuseBuiltinFSMonitor=invalid`n")
	$legacy = '--no-optional-locks', 'status', '--porcelain=v2', '--branch', '-z'
	if ($bundled) { $legacy = @('-C', 'src') + $legacy }
	$expected = Invoke-Native $legacy 128
	Assert-ProgramEqual (Invoke-Program $client $legacy -Environment $settings -ExpectedExit 128) `
		$expected 'legacy FSMonitor diagnostics'
	Write-Host "Status passed for $($options.Count) public options, combinations, refs and refresh."
} finally {
	Remove-TestSandbox @($repo)
}
