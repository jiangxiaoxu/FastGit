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
$settings = @{}
if (!$bundled) { $settings.PATH = "$(Split-Path $Git);$env:PATH" }
$utf8 = [Text.Encoding]::UTF8
$names = 'diff', '--no-ext-diff', '--no-textconv', '--no-renames', '--name-only', '-z'
$raw = 'diff', '--raw', '-z', '--no-renames', '--full-index', '--no-abbrev', 'HEAD', '--', 'Source', 'Plugins'
$paths = ':(top,glob)**/Source/*.cpp', ':(glob)Plugins/**'
$commit = '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm'

function Invoke-Native([string[]]$Command, [int]$Exit = 0) {
	Invoke-Program $Git $Command -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit $Exit
}

function Get-Revision([string]$Name) {
	$utf8.GetString((Invoke-Native @('rev-parse', '--verify', $Name)).Stdout).Trim()
}

function Read-Diff([string[]]$Command, [hashtable]$Environment = @{}, [int]$Exit = 0,
	[switch]$Refresh, [byte[]]$StdinBytes = @()) {
	# Git can refresh stat-only mismatches even with optional locks disabled.
	# Both Git processes must see the same starting bytes and racy boundary.
	$before = [File]::ReadAllBytes($index)
	$time = [File]::GetLastWriteTimeUtc($index)
	$copy = "$sandbox/reference.index"
	[File]::WriteAllBytes($copy, $before)
	[File]::SetLastWriteTimeUtc($copy, $time)
	$query = @('--no-optional-locks') + $Command
	$caller = $settings + $Environment
	if ($bundled -or $Refresh) {
		[File]::WriteAllText($trace, '')
		$caller.GIT_TRACE2_EVENT = $trace.Replace('\', '/')
		$caller.GIT_TRACE2_EVENT_NESTING = '8'
	}
	$actual = Invoke-Program $client $query -Environment $caller `
		-StdinBytes $StdinBytes -ExpectedExit -1
	$reference = $Environment + @{ FASTGIT_BYPASS = '1'; GIT_INDEX_FILE = $copy }
	$expected = Invoke-Program $Git $query -Environment $reference -StdinBytes $StdinBytes -ExpectedExit $Exit
	Assert-ProgramEqual $actual $expected "$format $Command"
	$published = [File]::ReadAllBytes($copy)
	$changed = ![Linq.Enumerable]::SequenceEqual($before, $published)
	if ($changed -ne $Refresh.IsPresent -or
		(!$Refresh -and $time -ne [File]::GetLastWriteTimeUtc($index)) -or
		[File]::Exists("$index.lock") -or
		![Linq.Enumerable]::SequenceEqual($published, [File]::ReadAllBytes($index))) {
		throw "Unexpected index update for $format $Command (refresh=$Refresh)"
	}
	if ($Refresh) {
		$writes = @([File]::ReadLines($trace) | Where-Object { $_.Contains('"do_write_index"') } |
			ConvertFrom-Json | Where-Object event -CEQ 'region_enter')
		if ($writes.Count -ne 1) { throw "Expected one Git index write for $Command" }
		if ($Command -notcontains '--' -and $utf8.GetString($actual.Stdout) -cne "other`0") {
			throw 'Expected the racy same-size edit outside the narrower pathspecs'
		}
	}
	if ($bundled) { Get-Stats }
}

function Assert-Tracked([string[]]$Command, [int]$Exit = 0) {
	# Git re-evaluates the revision and pathspecs on every invocation.
	# Only matching clean entries can be reused across clients.
	Invoke-MonitoredTrial {
		$before = Read-Diff $Command -Exit $Exit
		foreach ($caller in @{}, @{ GIT_EDITOR = 'other'; GIT_NO_LAZY_FETCH = '1' }) {
			$after = Read-Diff $Command $caller $Exit
			if (!$bundled) { continue }
			Assert-ReadContinuity $before $after "$format $Command" -DeferredDelete
			$reused = Get-FastGitTraceValue $trace 'tracked/hits'
			if (!$after.running -or !$after.watching -or $before.pid -ne $after.pid -or
				$after.overflows -ne $before.overflows -or
				($before.journal -and ($reused -lt 1 -or $after.trackedHits -ne $before.trackedHits + 1 -or
				 $after.trackedMisses -ne $before.trackedMisses))) {
				$data = @($before, $after) | Select-Object pid, journal, trackedHits, trackedMisses,
					cleanEntries, overflows, lastGap, lastInvalidation | ConvertTo-Json -Compress
				throw "Expected tracked stat reuse for $Command. $data"
			}
			$before = $after
		}
	}
}

function Assert-NoLookup($Before, $After, [string]$Context) {
	if ($bundled -and ($After.pid -ne $Before.pid -or
		$null -ne (Get-FastGitTraceValue $trace 'tracked/checked') -or
		$After.hits -ne $Before.hits -or $After.misses -ne $Before.misses)) {
		throw "Unexpected cache lookup for $Context"
	}
}

function Assert-WithoutWorktree([string[]]$Command, [int]$Exit = 0, [byte[]]$StdinBytes = @()) {
	$before = if ($bundled) { Get-Stats }
	$null = Read-Diff $Command -Exit $Exit -StdinBytes $StdinBytes
	$after = Read-Diff $Command -Exit $Exit -StdinBytes $StdinBytes
	Assert-NoLookup $before $after "$Command"
}

function Test-DiffDrivers {
	# Both drivers depend on a file outside the watch. Even a quiet
	# query can run them. Let the original process do it exactly once.
	$probe = "$sandbox/different"
	$calls = "$sandbox/calls"
	$attributes = "$repo/.git/info/attributes"
	[File]::WriteAllText("$sandbox/external", 'printf x >>"$HOME/calls"
test ! -f "$HOME/different"'.Replace("`r", ''))
	[File]::WriteAllText("$sandbox/text", 'printf t >>"$HOME/calls"
if test -f "$HOME/different"; then cat "$1"; else printf same; fi'.Replace("`r", ''))
	$query = 'diff', '--cached', '--quiet', '--diff-filter=M', $target, '--', 'Source/一.cpp'
	$null = Invoke-Native @('config', 'diff.trustExitCode', 'true')
	foreach ($driver in 'external', 'text') {
		if ($driver -eq 'external') {
			$key = 'diff.external'
			$expected = 'xx'
		} else {
			$key = 'diff.probe.textconv'
			[File]::WriteAllText($attributes, "*.cpp diff=probe`n")
			$expected = 'tttt'
		}
		$null = Invoke-Native @('config', $key, ('sh "$HOME/' + $driver + '"'))
		foreach ($exit in 0, 1) {
			if ($exit) { [File]::WriteAllText($probe, '') }
			else { [File]::Delete($probe) }
			[File]::WriteAllText($calls, '')
			$before = if ($bundled) { Get-Stats }
			$after = Read-Diff $query -Exit $exit
			Assert-NoLookup $before $after "$driver diff"
			if ([File]::ReadAllText($calls) -cne $expected) {
				throw "Skipped or replayed $driver diff"
			}
		}
		Assert-WithoutWorktree (@('diff', '--no-ext-diff') + $query[1..($query.Length - 1)]) 1
		$null = Invoke-Native @('config', '--unset', $key)
	}
	[File]::Delete($attributes)
	$null = Invoke-Native @('config', '--unset', 'diff.trustExitCode')
}

function Test-StatOnlyDiff {
	$null = Invoke-Native @('-c', 'core.untrackedCache=true', 'status', '--porcelain=v2')
	# The unscoped diff must also see a same-size edit with the original
	# mtime. A freshly timestamped index copy would hide this racy entry.
	$other = "$repo/other"
	$stamp = [File]::GetLastWriteTimeUtc($other)
	[File]::WriteAllText($other, 'Outside pathspecs')
	[File]::SetLastWriteTimeUtc($other, $stamp)
	if (![Text.Encoding]::Latin1.GetString([File]::ReadAllBytes($index)).Contains('UNTR')) {
		throw 'Expected an index with an untracked cache'
	}
	$file = "$repo/Source/一.cpp"
	# Each shape gets a distinct stat-only change. Do not retry a writer.
	foreach ($command in @($names, $tipDiff, $raw)) {
		[File]::SetLastWriteTimeUtc($file, [File]::GetLastWriteTimeUtc($file).AddHours(-1))
		[File]::SetLastWriteTimeUtc($index, $stamp)
		$null = Read-Diff $command -Refresh
	}
}

$sandbox = New-TestSandbox
$trace = "$sandbox/commit-diff.jsonl"
try {
	foreach ($format in 'sha1', 'sha256') {
		$repo = "$sandbox/diff $format"
		$index = "$repo/.git/index"
		[void][Directory]::CreateDirectory("$repo/Source")
		[void][Directory]::CreateDirectory("$repo/Plugins")
		$null = Invoke-Native @('init', '-q', '-b', 'main', "--object-format=$format")
		$old = [DateTime]::UnixEpoch.AddYears(50)
		[File]::WriteAllText("$repo/Source/一.cpp", 'old')
		[File]::WriteAllText("$repo/Plugins/base.txt", 'base')
		[File]::WriteAllText("$repo/other", 'other')
		[File]::SetLastWriteTimeUtc("$repo/Plugins/base.txt", $old)
		$null = Invoke-Native @('add', '--', 'Source', 'Plugins', 'other')
		$null = Invoke-Native ($commit + 'target')
		$target = Get-Revision HEAD
		[File]::WriteAllText("$repo/Source/一.cpp", 'new revision')
		[File]::WriteAllText("$repo/other", 'outside pathspecs')
		# Keep a non-racy clean entry inside every warmed pathspec.
		[File]::SetLastWriteTimeUtc("$repo/Source/一.cpp", $old)
		[File]::SetLastWriteTimeUtc("$repo/other", $old.AddDays(1))
		$null = Invoke-Native @('add', '--', 'Source', 'other')
		$null = Invoke-Native ($commit + 'tip')
		$tip = Get-Revision HEAD
		$diff = $names + $target + '--' + $paths
		$tipDiff = $names + $tip + '--' + $paths
		if ($utf8.GetString((Invoke-Native $diff).Stdout) -cnotmatch '^Source/一\.cpp\0$' -or
			(Invoke-Native $tipDiff).Stdout.Length) {
			throw 'Expected a different baseline and a filtered NUL listing'
		}
		[File]::WriteAllText("$repo/$target", 'same name as revision')
		Assert-Tracked $diff
		Assert-Tracked $tipDiff
		Assert-Tracked @('diff', '--name-status', '-z', $target, '--exit-code', '--', 'Source') 1
		Assert-Tracked @('diff', '--raw', '-z', '--no-abbrev', $target, '--', 'Source', 'other')
		Assert-Tracked @('diff', '-z', '--name-only', 'HEAD', '--', 'Source', 'Plugins')
		Assert-Tracked ($names + $target + '--')
		Assert-Tracked ($diff + (1..42 | ForEach-Object { ":(top,glob)unrelated/$_/**" }))
		Assert-Tracked $raw
		[File]::WriteAllText("$repo/Plugins/base.txt", 'working change')
		Assert-Tracked $diff
		Assert-Tracked $raw
		[File]::WriteAllText("$repo/Plugins/new file", 'add')
		$null = Invoke-Native @('add', '--', 'Plugins')
		Assert-Tracked $diff
		Assert-Tracked $raw
		# Plumbing defaults to raw. Exercise inclusion, exclusion and
		# all-or-none filters with staged and unstaged changes present.
		$tree = Get-Revision 'HEAD^{tree}'
		Assert-Tracked @('diff-files', '-z', '--diff-filter=d', '--')
		Assert-Tracked @('diff-index', 'HEAD', '--name-only', '-z', '--')
		foreach ($command in @(
			@('diff-index', '--cached', 'HEAD', '--diff-filter=ACMR', '--'),
			@('diff-index', '--cached', '-z', $target, '--', 'Source'),
			@('diff', '--cached', '--name-status', '--diff-filter', 'A*', $tree, '--'),
			@('diff', '--staged', '--raw', '-M50%', '--abbrev=10', $target, '--'),
			@('diff', '--cached', '--name-only', '--find-renames=80%', '--diff-filter=AM', '--')
		)) {
			Assert-WithoutWorktree $command
		}
		Assert-WithoutWorktree @('diff-files', '--diff-filter=Z') 129

		$null = Invoke-Native @('replace', $target, $tip)
		Assert-Tracked $diff
		$null = Invoke-Native @('replace', '-d', $target)
		Assert-Tracked $diff
		# Git must resolve each object again, even with warm stat data.
		[File]::WriteAllText("$repo/.git/$target", "$tip`n")
		Assert-Tracked $diff
		[File]::Delete("$repo/.git/$target")
		Assert-Tracked $diff
		$object = "$repo/.git/objects/$($target.Substring(0, 2))/$($target.Substring(2))"
		[File]::Move($object, "$sandbox/object")
		try { Assert-WithoutWorktree $diff 128 }
		finally { [File]::Move("$sandbox/object", $object) }
		Assert-Tracked $diff
		$null = Invoke-Native @('repack', '-ad')
		Assert-Tracked $diff

		# Git also accepts trees, a blob vs. a single file and two commits.
		Assert-Tracked ($names + (Get-Revision 'HEAD^{tree}') + '--' + $paths)
		Assert-WithoutWorktree ($names + (Get-Revision 'HEAD:other') + '--' + 'Plugins/base.txt')
		Assert-WithoutWorktree ($names + $target + $tip + '--' + $paths)
		Assert-Tracked ($names + $target.Substring(0, 12) + '--' + $paths)
		if ($format -eq 'sha256') {
			Assert-Tracked ($names + $target.Substring(0, 40) + '--' + $paths)
		}
		Assert-WithoutWorktree @('diff', '--no-index', '--name-only', '-z', '--', '-', 'Source/一.cpp') `
			-Exit 1 -StdinBytes $utf8.GetBytes("stdin`0bytes`n")
		if ($format -eq 'sha1') { Test-DiffDrivers }
		Test-StatOnlyDiff
		Write-Host "$format commit diff, pathspecs and invalidation passed."
	}
} finally {
	Remove-TestSandbox @("$sandbox/diff sha1", "$sandbox/diff sha256")
}
