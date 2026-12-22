#requires -Version 7.2
using namespace System.IO
param([string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if (!$Exe -or [Path]::GetFileName($Exe) -ne 'git.exe') {
	throw 'Pass -Exe <FastGit>/cmd/git.exe and optionally -Git <stock>/cmd/git.exe.'
}
$client = (Get-Item -LiteralPath $Exe).FullName
$root = Split-Path (Split-Path $client)
$Exe = (Get-Item -LiteralPath "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe").FullName
if (!$Git) { $Git = $client }
$Git = (Get-Item -LiteralPath $Git).FullName
$owner = @{ FG_SUBMODULE_CALLER = 'owner'; GIT_NO_LAZY_FETCH = '1' }
$other = @{ FG_SUBMODULE_CALLER = 'other'; GIT_NO_LAZY_FETCH = '1' }
$status = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
$branch = '-c', 'core.fsmonitor=false', '--no-optional-locks', 'status',
	'--porcelain=v2', '--branch', '--no-ahead-behind', '--ignore-submodules=dirty'
$launcher = '--no-optional-locks', 'status', '--porcelain=v2', '--no-renames',
	'--ignore-submodules=none', '--untracked-files=all', '-z'
$changes = '--no-optional-locks', '--literal-pathspecs', 'status', '--porcelain=v2',
	'-z', '--renames', '--untracked-files=all', '--ignored=no'
$changesBranch = $changes[0..3] + @('--branch', '--no-ahead-behind') + $changes[4..7]
$ignoreAll = $status + '--ignore-submodules=all'
$long = '--no-optional-locks', 'status', '--long'
$others = 'ls-files', '--others', '--exclude-standard', '-z'
$stage = 'ls-files', '--stage', '-z'
$sandbox = New-TestSandbox
$repo = "$sandbox/super project"
$editor = "$sandbox/editor"
$link = "$repo/deps/empty"
$prepared = "$sandbox/prepared"
$store = "$sandbox/external gitdir"
$log = "$sandbox/filter.log"
$trace = "$sandbox/submodule.jsonl"
$stamp = [DateTime]::UnixEpoch.AddYears(50)
$utf8 = [Text.Encoding]::UTF8

function Invoke-Reference([string[]]$Command, [hashtable]$Caller = $owner, [int]$ExpectedExit = 0) {
	$settings = $Caller + @{ FASTGIT_BYPASS = '1' }
	Invoke-Program $Git $Command $repo $settings -ExpectedExit $ExpectedExit
}

function Read-Status([string[]]$Command, [hashtable]$Caller = $owner, [int]$ExpectedExit = 0) {
	$index = "$repo/.git/index"
	$before = [File]::ReadAllBytes($index)
	$mtime = [File]::GetLastWriteTimeUtc($index)
	[File]::Delete($trace)
	[File]::WriteAllText($log, '')
	$traced = $Caller + @{ GIT_TRACE2_EVENT = $trace }
	$actual = Invoke-Program $client $Command $repo $traced -ExpectedExit -1
	$seen = [File]::ReadAllLines($log)
	[File]::WriteAllText($log, '')
	$expected = Invoke-Reference $Command $Caller $ExpectedExit
	Assert-ProgramEqual $actual $expected "$Command"
	# A reference call must not supply the only evidence of a filter run.
	$reference = [File]::ReadAllLines($log)
	if (($seen -cne $Caller.FG_SUBMODULE_CALLER) -or
		($seen.Length -eq 0) -ne ($reference.Length -eq 0)) {
		throw "Unexpected nested filter environment on $Command. Actual [$seen] Git [$reference]"
	}
	if (!$ExpectedExit -and $Command -contains 'status') {
		$prints = @([File]::ReadLines($trace) | Where-Object {
			$_ -match '"event":"region_enter"' -and $_ -match '"category":"status"' -and
				$_ -match '"label":"print"'
		} | ConvertFrom-Json | Where-Object { !$_.sid.Contains('/') })
		if ($prints.Count -ne 1) { throw "Expected one superproject status printer on $Command" }
	}
	if ([File]::Exists("$index.lock") -or [File]::GetLastWriteTimeUtc($index) -ne $mtime -or
		![Linq.Enumerable]::SequenceEqual($before, [File]::ReadAllBytes($index))) {
		throw "Read changed the index on $Command"
	}
	Get-Stats
}

function Set-Warm([string[]]$Command) {
	$null = Get-HotReadStats { Read-Status $Command }
}

function Assert-Read([string[]]$Command, [switch]$Reuse,
	[hashtable]$Caller = $other, [int]$ExpectedExit = 0) {
	$before = Get-Stats
	$after = Read-Status $Command $Caller $ExpectedExit
	if (!$after.running -or $after.pid -ne $before.pid) {
		throw "Lost PID $($before.pid) on $Command"
	}
	if (!$Reuse) { return }
	Assert-ReadContinuity $before $after "$Command" -DeferredDelete
	$valid = $after.watching -and $after.overflows -eq $before.overflows
	if ($Command -contains '--stage') {
		$valid = $valid -and $after.indexHits -gt $before.indexHits
	} else {
		if ($Command -contains 'status' -and $after.journal) {
			$valid = $valid -and $after.trackedHits -gt $before.trackedHits -and
				(Get-FastGitTraceValue $trace 'tracked/hits') -gt 0
		}
		if ($Command -notcontains '-uno') {
			$valid = $valid -and $after.directoryHits -gt $before.directoryHits -and
				(Get-FastGitTraceValue $trace 'directory/hit') -eq 1
		}
	}
	if (!$valid) {
		$data = @($before, $after) | ConvertTo-Json -Compress
		throw "Expected data reuse for $Command. $data"
	}
}

function Test-EditorStatus {
	$repo = $editor
	[void][Directory]::CreateDirectory("$repo/src")
	$null = Invoke-Reference @('init', '-q', '-b', 'main')
	$null = Invoke-Reference @('config', 'diff.autoRefreshIndex', 'false')
	[File]::WriteAllText("$repo/.gitignore", "*.ignored`n")
	[File]::SetLastWriteTimeUtc("$repo/.gitignore", $stamp)
	[File]::WriteAllText("$repo/old name", 'rename')
	foreach ($name in 'a', '[ab]') { [File]::WriteAllText("$repo/src/$name", 'base') }
	$null = Invoke-Reference @('add', '--', '.gitignore', 'old name', 'src')
	$null = Invoke-Reference $commit
	$null = Invoke-Reference @('mv', '--', 'old name', 'new name')
	foreach ($name in 'a', '[ab]') {
		[File]::WriteAllText("$repo/src/$name", 'edit')
		[File]::SetLastWriteTimeUtc("$repo/src/$name", [DateTime]::UtcNow.AddHours(-1))
	}
	[File]::WriteAllText("$repo/loose file", 'untracked')
	[File]::WriteAllText("$repo/hidden.ignored", 'excluded')

	# Start with the global switch. Subsequent nonliteral reads must
	# still reach the same daemon and retain their own argument order.
	foreach ($query in $changesBranch, $changes, $launcher, $status,
		($status + '--ignored=traditional'), ($status + '--ignored=no')) {
		Invoke-MonitoredTrial {
			Set-Warm $query
			Assert-Read $query -Reuse
			if ($query -contains '--literal-pathspecs') {
				Assert-Read ($query + '--') -Reuse
			}
		}
	}
	Assert-Read ($changes + @('--', 'src/[ab]'))
	Assert-Read ($changes + @('--', '--'))
	Assert-Read ($launcher + @('--', 'src'))
	Assert-Read (@('-c', 'core.fsmonitor=false') + $changes)
	Assert-Read (@('--no-literal-pathspecs') + $changes)
	Assert-Read $status -Caller ($other + @{ GIT_LITERAL_PATHSPECS = '1' })
	Assert-Read ($status + '--ignore-submodules=invalid') -ExpectedExit 128

	# A filter may read the global flag even without a path argument.
	$clean = 'cat >/dev/null && printf %s "${GIT_LITERAL_PATHSPECS:-base}"'
	$null = Invoke-Reference @('config', 'filter.probe.clean', $clean)
	[File]::WriteAllText("$repo/.git/info/attributes", "src/a filter=probe`n")
	if ([Text.Encoding]::UTF8.GetString((Invoke-Reference $status).Stdout).Contains(' src/a') -or
		![Text.Encoding]::UTF8.GetString((Invoke-Reference $changes).Stdout).Contains(' src/a')) {
		throw 'Expected the clean filter to distinguish literal status'
	}
	Set-Warm $status
	Assert-Read $changes -Caller $owner -Reuse
	Assert-Read $status -Caller $other -Reuse
	# The revised content must still go through the caller's own filter.
	[File]::WriteAllText("$repo/src/a", 'same')
	[File]::SetLastWriteTimeUtc("$repo/src/a", [DateTime]::UtcNow.AddHours(-2))
	Assert-Read $launcher -Caller $owner
	Set-Warm $status

	# Only the user's -c options should reach the clean filter.
	$clean = 'cat >/dev/null && if test -n "$GIT_CONFIG_PARAMETERS"; then printf base; else printf filtered; fi'
	$null = Invoke-Reference @('config', 'filter.probe.clean', $clean)
	Set-Warm $stage
	$oid = [Text.Encoding]::UTF8.GetString((Invoke-Reference @('rev-parse', 'HEAD')).Stdout).Trim()
	$diff = '--no-optional-locks', 'diff', '--no-ext-diff', '--no-textconv',
		'--name-only', '-z', $oid, '--', 'src'
	foreach ($query in $launcher, ($status + '--ignored=no'),
		(@('-c', 'status.short=true') + $status), $diff) {
		Assert-Read $query -Caller $owner
	}
}

function Assert-Inspection([string[]]$Options, [string]$Pattern) {
	$index = "$repo/.git/index"
	$bytes = [File]::ReadAllBytes($index)
	$mtime = [File]::GetLastWriteTimeUtc($index)
	$before = Get-Stats
	$r = Invoke-Program $client (@('fastgit') + $Options) $repo $other
	$rebuild = $Options -contains 'rebuild'
	$after = Get-Stats -Wait:$rebuild
	if ($rebuild -and ($after.rebuildsCompleted -ne $before.rebuildsCompleted + 1 -or
		$after.rebuildsFailed -ne $before.rebuildsFailed)) {
		throw "Expected one background rebuild. $after"
	}
	$text = $utf8.GetString($r.Stdout)
	if ($text -cnotmatch $Pattern -or $r.Stderr.Length -or
		!$after.running -or $after.pid -ne $before.pid -or
		[File]::Exists("$index.lock") -or [File]::GetLastWriteTimeUtc($index) -ne $mtime -or
		![Linq.Enumerable]::SequenceEqual($bytes, [File]::ReadAllBytes($index))) {
		throw "Unexpected management work or result for $Options. $text"
	}
}

try {
	[void][Directory]::CreateDirectory($link)
	$null = Invoke-Reference @('init', '-q', '-b', 'main', '--object-format=sha1',
		'--separate-git-dir', $store, $prepared)
	$commit = '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
		'commit', '-qm', 'base'
	Test-EditorStatus
	[File]::WriteAllText("$prepared/tracked", 'other')
	$null = Invoke-Reference @('-C', $prepared, 'add', '--', 'tracked')
	$null = Invoke-Reference (@('-C', $prepared) + $commit)
	$head = Invoke-Reference @('-C', $prepared, 'rev-parse', 'HEAD')
	$oid = [Text.Encoding]::UTF8.GetString($head.Stdout).Trim()
	$null = Invoke-Reference @('init', '-q', '-b', 'main', '--object-format=sha1')
	$null = Invoke-Reference @('config', 'diff.autoRefreshIndex', 'false')
	[File]::WriteAllLines("$repo/.gitmodules", [string[]]@(
		'[submodule "example"]', 'path = deps/empty', 'url = ./unused'))
	[File]::SetLastWriteTimeUtc("$repo/.gitmodules", $stamp)
	$null = Invoke-Reference @('add', '--', '.gitmodules')
	$null = Invoke-Reference @('update-index', '--add', '--cacheinfo',
		"160000,$oid,deps/empty")
	$null = Invoke-Reference $commit
	[File]::WriteAllText("$repo/loose file", 'untracked')

	# Git checks gitlinks itself. The ordinary file, index identity and
	# directory view remain reusable across callers and presentation flags.
	Set-Warm $stage
	Assert-Read $status
	Assert-Read $others -Reuse
	Set-Warm $status
	Assert-Read $status -Reuse
	Assert-Read $stage -Reuse
	Assert-Read @('--no-optional-locks', 'status', '--porcelain=v1', '-uall') -Reuse
	Assert-Read $branch
	Set-Warm $branch
	Assert-Read $branch -Reuse
	Set-Warm $long
	Assert-Read $long -Reuse
	Assert-Read ($status + @('--', 'deps/empty'))

	# A staged gitlink update is visible with none and untracked, but
	# not with all. Git applies each policy even when all data is hot.
	$changed = ('0' * 39) + '2'
	$null = Invoke-Reference @('update-index', '--cacheinfo', "160000,$changed,deps/empty")
	Set-Warm $status
	if (!$utf8.GetString((Invoke-Reference $launcher).Stdout).Contains(' deps/empty') -or
		$utf8.GetString((Invoke-Reference $ignoreAll).Stdout).Contains(' deps/empty')) {
		throw 'Expected the staged gitlink to distinguish ignore policies'
	}
	foreach ($query in $launcher, $changes, $changesBranch, $ignoreAll,
		($status + '--ignore-submodules'), ($status + '--ignore-submodules=none'),
		($status + '--ignore-submodules=untracked')) {
		Assert-Read $query -Reuse
		Assert-Read $query -Caller $owner -Reuse
	}
	$null = Invoke-Reference @('update-index', '--cacheinfo', "160000,$oid,deps/empty")
	Set-Warm $status

	# Change the directory contents and then replace the boundary itself.
	[File]::WriteAllText("$repo/more", 'more')
	Assert-Read $status
	Set-Warm $status
	Assert-Read $status -Reuse
	Set-Warm $launcher
	[File]::WriteAllText("$link/unknown", 'unknown')
	Assert-Read $launcher
	Assert-Read $status
	Set-Warm $status
	[File]::Delete("$link/unknown")
	Assert-Read $status
	Set-Warm $status
	[Directory]::Move($link, "$sandbox/retired")
	[void][Directory]::CreateDirectory($link)
	Assert-Read $status
	Set-Warm $status
	Assert-Read $status -Reuse

	$null = Invoke-Reference @('config', 'status.submoduleSummary', 'true')
	Set-Warm $long
	Assert-Read $long -Reuse
	$null = Invoke-Reference @('config', '--unset', 'status.submoduleSummary')

	# The owner cannot dictate the caller's fetch or filter environment.
	# Explicit inspections use foreground Git even with edits pending.
	$null = Invoke-Reference @('config', 'remote.local.promisor', 'true')
	Set-Warm $stage
	Assert-Read $stage -Reuse
	Set-Warm $status
	[File]::WriteAllText("$repo/pending", 'new')
	Assert-Read $stage -Reuse
	Assert-Inspection @('doctor', '--json') '"running"\s*:\s*true'
	Assert-Inspection @('index', 'verify') '^Verified 2 index entries'
	Assert-Inspection @('index', 'inspect') 'Entries: 2'
	$null = Invoke-Reference @('config', '--unset', 'remote.local.promisor')
	$null = Invoke-Reference @('config', 'filter.unused.clean', 'cat')
	Set-Warm $status
	[File]::WriteAllText("$repo/another", 'new')
	Assert-Inspection @('doctor', '--json') '"running"\s*:\s*true'
	Assert-Inspection @('cache', 'rebuild') 'Background rebuild queued'
	Assert-Read $status
	$null = Invoke-Reference @('config', '--unset', 'filter.unused.clean')

	# Compare each real Git refresh with a private copy of the same index.
	# Only the ordinary file needs a stat update. Preserve the gitlink.
	$index = "$repo/.git/index"
	$copy = "$sandbox/reference.index"
	$private = $other + @{ GIT_INDEX_FILE = $copy }
	$debug = 'ls-files', '--debug', '-z'
	$staged = Invoke-Reference $stage
	foreach ($writer in $status[1..4], @('update-index', '-q', '--refresh')) {
		Set-Warm $status
		$stamp = $stamp.AddMinutes(1)
		[File]::SetLastWriteTimeUtc("$repo/.gitmodules", $stamp)
		[File]::Copy($index, $copy, $true)
		$before = Invoke-Reference $debug
		$expected = Invoke-Reference $writer $private
		$refreshed = Invoke-Reference $debug $private
		if ([Linq.Enumerable]::SequenceEqual($before.Stdout, $refreshed.Stdout)) {
			throw "Expected Git to update .gitmodules stat for $writer"
		}
		$r = Invoke-Program $client $writer $repo $other
		Assert-ProgramEqual $r $expected "$writer"
		Assert-ProgramEqual (Invoke-Reference $debug) $refreshed "stat after $writer"
		Assert-ProgramEqual (Invoke-Reference $stage) $staged "objects after $writer"
		if ([File]::Exists("$index.lock")) { throw "Leaked index lock after $writer" }
	}
	Set-Warm $status
	Assert-Read $status -Reuse

	# This submodule's clean filter is invisible to the superproject.
	# It marks the caller and produces different status in each environment.
	$clean = 'cat >/dev/null && printf "%s\n" "$FG_SUBMODULE_CALLER" >>"$HOME/filter.log" && printf %s "$FG_SUBMODULE_CALLER"'
	$null = Invoke-Reference @('-C', $prepared, 'config', 'filter.probe.clean', $clean)
	[File]::WriteAllText("$store/info/attributes", 'tracked filter=probe')
	[File]::WriteAllText("$prepared/tracked", 'edits')
	[File]::SetLastWriteTimeUtc("$prepared/tracked", [DateTime]::UtcNow.AddHours(-1))
	[Directory]::Delete($link)
	[Directory]::Move($prepared, $link)
	Assert-Read $status
	$dirty = Invoke-Reference $status
	$clean = Invoke-Reference $status $other
	if ([Convert]::ToBase64String($dirty.Stdout) -ceq [Convert]::ToBase64String($clean.Stdout)) {
		throw 'Expected the two native submodule results to differ'
	}
	Set-Warm $stage
	foreach ($query in $status, $launcher, $changes, $ignoreAll, ($status + '--ignore-submodules=untracked')) {
		Assert-Read $query -Caller $owner
		Assert-Read $query
	}
	# Even all can report a broken external gitdir during index refresh.
	$config = [File]::ReadAllBytes("$store/config")
	try {
		[File]::AppendAllText("$store/config", "`n[bad config`n")
		Assert-Read $ignoreAll -Caller $owner -ExpectedExit 128
	} finally {
		[File]::WriteAllBytes("$store/config", $config)
	}
	Assert-Read $status
	Assert-Read $others
	Assert-Read @('--no-optional-locks', 'diff', '--name-only')
	[File]::WriteAllText($log, '')
	Assert-Inspection @('verify') '^Verified 2 index entries and default status'
	Assert-Inspection @('check', '--', 'deps/empty') 'Comparison: consistent'
	Assert-Inspection @('index', 'plan') 'Git diff-files candidates'
	$seen = [File]::ReadAllLines($log)
	if (!$seen.Length -or ($seen -cne 'other')) {
		throw "Unexpected nested filter environment: $seen"
	}
	[File]::WriteAllText($log, '')
	Assert-Inspection @('cache', 'rebuild') 'Background rebuild queued'
	if ([File]::ReadAllText($log)) { throw 'A rebuild ran a nested clean filter' }

	# Moving just the external HEAD sends no worktree notification.
	# The same caller must see the new commit even with dirty and -uno.
	$plain = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uno'
	$dirtyOnly = $plain + '--ignore-submodules=dirty'
	$queries = $plain, $dirtyOnly, ($dirtyOnly + @('--', 'deps/empty')),
		@('--no-optional-locks', 'diff', '--name-only')
	$before = Invoke-Reference $dirtyOnly
	Assert-Read $plain -Caller $owner -Reuse
	foreach ($query in $queries) { Assert-Read $query -Caller $owner }
	$null = Invoke-Reference (@('-C', $link) + $commit + '--allow-empty')
	$after = Invoke-Reference $dirtyOnly
	if ($before.Stdout.Length -or [Text.Encoding]::UTF8.GetString($after.Stdout) -cnotmatch '^1 \.M SC\.\. ') {
		throw 'Expected only the external submodule HEAD to change'
	}
	Assert-Read $dirtyOnly -Caller $owner -Reuse
	foreach ($query in $queries) { Assert-Read $query -Caller $owner }
	Write-Host 'Submodule policy, foreground filters and cache reuse passed.'
} finally {
	Remove-TestSandbox @($link, $repo, $editor)
}
