#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$Git = (Get-Item -LiteralPath $Git).FullName
$client = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if ($Git -eq $client) { throw 'Use the official Git as the reference' }
$utf8 = [Text.Encoding]::UTF8
$status = '--no-optional-locks', 'status', '--porcelain=v2', '-z'

function Read-Logs([string[]]$Options, [string]$Tree = $repo) {
	$query = @('fastgit', 'logs') + $Options
	$result = Invoke-Program $client $query $Tree $common
	if ($result.Stderr.Length) { throw 'Unexpected logs diagnostic' }
	$utf8.GetString($result.Stdout).TrimEnd()
}

function Read-Events([string[]]$Options = @()) {
	$json = Read-Logs (@('--json') + $Options)
	if (!$json.StartsWith('[')) { throw 'Expected a JSON array' }
	$json | ConvertFrom-Json -NoEnumerate
}

function Assert-Report {
	$query = 'fastgit', 'report', '--json'
	$absent = Invoke-Program $client $query $repo $common
	$empty = $utf8.GetString($absent.Stdout) | ConvertFrom-Json
	if ($absent.Stderr.Length -or $empty.loggedEvents -ne 0 -or
		$empty.limit -ne 1000 -or [File]::Exists($file)) {
		throw 'Reporting absent logs must return an empty summary'
	}

	# The same worktree can have both legacy command logs and data events.
	[File]::WriteAllLines($file, [string[]]@(
		('{"command":"status","context":"shared","treeMs":25.5,"forwarded":1,"gaps":1,' +
			'"gap":"USN missing parent","gapDetail":"delete history incomplete"}')
		'{"command":"status","kind":"recovery","context":"shared","recoveredDeletes":4}'
		'{"command":"status","kind":"native","elapsedMs":80,"nativeMs":50}'
		'{"command":"directory","kind":"cache","elapsedMs":1.25,"reason":"partial fill"}'
		'{"command":"watch","kind":"gap","gap":"invalid notification","reason":"invalid notification"}'
		'{"command":"add","kind":"lock","elapsedMs":100,"reason":"index lock timeout"}'
	))
	$full = Invoke-Program $client $query $repo $common
	$self = Invoke-Program $Exe @('self', 'report', '--json') $repo $common
	Assert-ProgramEqual $full $self 'offline report'
	$report = $utf8.GetString($full.Stdout) | ConvertFrom-Json
	$text = Read-Logs @()
	if ($full.Stderr.Length -or $report.loggedEvents -ne 6 -or
		$report.cacheEvents -ne 1 -or $report.cacheMs -ne 1.25 -or
		$report.gapEvents -ne 1 -or $report.lockEvents -ne 1 -or
		$report.eventReasons.reason -notcontains 'partial fill' -or
		$report.eventReasons.reason -notcontains 'invalid notification' -or
		$report.statusScans -ne 1 -or $report.forwardedScansWithGap -ne 1 -or
		$report.forwardedTreeMs -ne 25.5 -or $report.loggedRecoveredDeletes -ne 4 -or
		$report.reasons.reason -notcontains 'delete history incomplete' -or
		!$text.Contains('USN missing parent (delete history incomplete)') -or
		!$text.Contains('recoveredDeletes=4')) {
		throw 'Incorrect mixed-version report'
	}
	$tail = Invoke-Program $client ($query + '--limit', '1') $repo $common
	$last = $utf8.GetString($tail.Stdout) | ConvertFrom-Json
	if ($tail.Stderr.Length -or $last.loggedEvents -ne 1 -or
		!$last.atLimit -or $last.statusScans -ne 0 -or $last.loggedRecoveredDeletes -ne 0 -or
		$last.lockEvents -ne 1 -or $last.cacheEvents -or $last.gapEvents -or
		(Read-Events).Count -ne 6 -or (Read-Service).running) {
		throw 'Report must limit events before filtering and stay offline'
	}
	$null = Read-Logs @('--clear')
}

function Read-Service([string]$Tree = $repo) {
	$query = 'self', 'stats', '--full', '--json'
	$result = Invoke-Program $Exe $query $Tree $common
	$utf8.GetString($result.Stdout) | ConvertFrom-Json
}

function Stop-Services {
	foreach ($tree in $repo, $linked) {
		if (Test-Path -LiteralPath "$tree/.git") {
			$stop = 'self', 'stop'
			$null = Invoke-Program $Exe $stop $tree $common
		}
	}
}

function Assert-Status([hashtable]$Settings = $common,
	[string]$Tree = $repo) {
	[File]::WriteAllText($trace, '')
	$got = Invoke-Program $client $status $Tree ($Settings + @{ GIT_TRACE2_EVENT = $trace })
	$want = Invoke-Program $Git $status $Tree $Settings
	Assert-ProgramEqual $got $want 'logged status'
	$prints = @([File]::ReadLines($trace) | Where-Object {
		$_ -match '"event":"region_enter"' -and $_ -match '"category":"status"' -and
			$_ -match '"label":"print"'
	} | ConvertFrom-Json)
	if ($prints.Count -ne 1 -or $prints[0].sid -notmatch '-P([0-9a-f]{8})$') {
		throw 'Expected one native status printer with its Git process ID'
	}
	[void]$clients.Add([Convert]::ToInt32($Matches[1], 16))
	if ($Tree -eq $repo) {
		$shown = $utf8.GetString($want.Stdout).Contains($private)
		if ($shown -eq $Settings.ContainsKey('GIT_CONFIG_GLOBAL')) {
			throw 'Unexpected untracked paths in reference status'
		}
	}
}

function Assert-Differences {
	# Both native diff modes return 1 for a normal difference. Leave
	# the clean file's changed stat for the explicit refresh below.
	foreach ($flag in '--quiet', '--exit-code') {
		$cmd = '-c', 'diff.autoRefreshIndex=false', '--no-optional-locks', 'diff', $flag
		if ($flag -eq '--exit-code') { $cmd += '--name-only' }
		$cmd += '--', 'anchor', $tracked
		$want = Invoke-Program $Git $cmd $repo $common -ExpectedExit 1
		$before = Read-Service
		foreach ($pass in 1, 2) {
			$got = Invoke-Program $client $cmd $repo $common -ExpectedExit 1
			Assert-ProgramEqual $got $want "diff $flag"
		}
		$after = Read-Service
		if ($before.pid -ne $after.pid -or
			($after.journal -and $after.trackedHits -le $before.trackedHits)) {
			throw "Expected native diff $flag to reuse clean tracked data"
		}
	}

	# Refresh writes the clean file's stat but reports the dirty file.
	$cmd = 'update-index', '--refresh'
	$copy = $common + @{ GIT_INDEX_FILE = "$sandbox/reference.index" }
	$debug = 'ls-files', '--stage', '--debug', '-z'
	$initial = Invoke-Program $Git $debug $repo $common
	[File]::Copy("$repo/.git/index", $copy.GIT_INDEX_FILE)
	$want = Invoke-Program $Git $cmd $repo $copy -ExpectedExit 1
	$expected = Invoke-Program $Git $debug $repo $copy
	if ([Convert]::ToBase64String($initial.Stdout) -ceq [Convert]::ToBase64String($expected.Stdout)) {
		throw 'The reference refresh must update the clean stat'
	}
	[File]::WriteAllText($trace, '')
	$before = Read-Service
	$got = Invoke-Program $client $cmd $repo ($common + @{ GIT_TRACE2_EVENT = $trace }) -ExpectedExit 1
	$after = Read-Service
	Assert-ProgramEqual $got $want 'update-index --refresh'
	Assert-ProgramEqual (Invoke-Program $Git $debug $repo $common) $expected 'refreshed index'
	# Git can reuse anchor. It must recheck both the touched base and
	# the dirty file before writing the refreshed index.
	$hits = Get-FastGitTraceValue $trace 'tracked/hits'
	$checked = Get-FastGitTraceValue $trace 'tracked/checked'
	if ($before.pid -ne $after.pid -or $after.writerChecks -ne $before.writerChecks + 1 -or
		$checked -lt 2 -or $hits + $checked -ne 3 -or
		($before.journal -and $after.journal -and $before.overflows -eq $after.overflows -and
			($hits -ne 1 -or $after.trackedHits -ne $before.trackedHits + 1 -or
				$after.trackedMisses -ne $before.trackedMisses))) {
		throw "Unexpected native refresh: $hits reused, $checked checked"
	}
}

function Assert-LockEvent {
	$lock = "$repo/.git/index.lock"
	$original = [Convert]::ToBase64String([File]::ReadAllBytes("$repo/.git/index"))
	$gate = [File]::Open($lock, 'CreateNew', 'Write', 'None')
	try {
		$wait = $common + @{ FASTGIT_LOCK_TIMEOUT_MS = '100' }
		$add = 'add', '--', $private
		$result = Invoke-Program $client $add $repo $wait `
			-ExpectedExit 75
		$errorText = $utf8.GetString($result.Stderr)
		$pattern = '^fastgit: timed out waiting for .+index\.lock ' +
			'after \d+ ms\. No index changes were made\.\r?\n\z'
		if ($result.Stdout.Length -or $errorText -cnotmatch $pattern -or
			$original -cne [Convert]::ToBase64String([File]::ReadAllBytes("$repo/.git/index"))) {
			throw 'Unexpected output on index lock timeout'
		}
	} finally {
		$gate.Dispose()
		[File]::Delete($lock)
	}
	$tail = Read-Events @('--limit', '1')
	if ($tail.Count -ne 1 -or $tail[0].kind -ne 'lock' -or
		$tail[0].command -ne 'add' -or
		$tail[0].reason -ne 'index lock timeout') {
		throw 'Expected the last record to be an add timeout'
	}
}

$sandbox = New-TestSandbox
$repo = "$sandbox/main"
$linked = "$sandbox/linked tree"
$local = [Path]::GetFullPath("$sandbox/local")
$private = 'private-path.txt'
$tracked = 'private-tracked.txt'
$common = @{ LOCALAPPDATA = $local; TEST_LOG_VALUE = 'private-env' }
$trace = "$sandbox/status.jsonl"
$clients = [Collections.Generic.HashSet[int]]::new()
try {
	[void][Directory]::CreateDirectory($local)
	[void][Directory]::CreateDirectory($repo)
	$init = 'init', '-q', '-b', 'main'
	$null = Invoke-Program $Git $init $repo $common
	[File]::WriteAllText("$repo/base", 'seed')
	[File]::WriteAllText("$repo/anchor", 'clean')
	[File]::WriteAllText("$repo/$tracked", 'private-old')
	# Leave a clean entry after changing the stat and content of its siblings.
	$stamp = [DateTime]::UnixEpoch.AddYears(50)
	[File]::SetLastWriteTimeUtc("$repo/base", $stamp)
	[File]::SetLastWriteTimeUtc("$repo/anchor", $stamp)
	[File]::SetLastWriteTimeUtc("$repo/$tracked", $stamp)
	$add = 'add', '--', 'base', 'anchor', $tracked
	$null = Invoke-Program $Git $add $repo $common
	$seed = '-c', 'user.name=Test', '-c', 'user.email=t@test.invalid',
		'commit', '-qm', 'base'
	$null = Invoke-Program $Git $seed $repo $common
	$link = 'worktree', 'add', '-q', '--detach', $linked, 'HEAD'
	$null = Invoke-Program $Git $link $repo $common
	[File]::WriteAllText("$repo/$private", 'local edit')
	[File]::WriteAllText("$repo/$tracked", 'private-new-content')
	[File]::SetLastWriteTimeUtc("$repo/base", $stamp.AddMinutes(2))

	$file = Read-Logs @('--path')
	$folder = [Path]::GetFullPath("$local/FastGit/Logs")
	if ([Path]::GetDirectoryName($file) -ne $folder -or
		[Path]::GetFileName($file) -cnotmatch
			'^fastgit-[0-9A-F]{64}\.jsonl$') {
		throw 'Logs must use the isolated local app data folder'
	}
	if ((Read-Events).Count -or (Read-Service).running) {
		throw 'Reading absent logs started a service or created events'
	}

	$hot = Get-HotReadStats {
		$script:prior = (Read-Events @('--limit', '1000')).Count
		Assert-Status
		Read-Service
	}
	$events = Read-Events @('--limit', '1000')
	$cold = @($events | Where-Object { $_.kind -eq 'cache' -and $_.reason -eq 'cold fill' })
	if (!$cold.Count -or $cold.command -notcontains 'directory' -or
		(Get-FastGitTraceValue $trace 'directory/hit') -ne 1 -or
		($hot.journal -and ($cold.command -notcontains 'tracked' -or
			(Get-FastGitTraceValue $trace 'tracked/hits') -lt 1))) {
		throw 'Missing cold data events or warm reuse in native status'
	}
	foreach ($row in $cold) {
		if ($row.pid -ne $hot.pid -or !$clients.Contains($row.clientPid) -or
			$row.indexEntries -ne 3 -or $row.journal -isnot [bool] -or $row.elapsedMs -lt 0) {
			throw "Cache event did not identify the Git client and index. $row"
		}
	}
	if ([DriveInfo]::new($repo).DriveType -eq [DriveType]::Fixed -and
		$hot.watchBufferBytes -ne 16MB) {
		throw 'A small local worktree should have a 16 MiB watch'
	}
	# A partial fill can still be slow even when the clean data was reused.
	foreach ($row in ($events | Select-Object -Skip $prior)) {
		if ($row.kind -ne 'cache' -or $row.reason -notin 'slow request', 'partial fill' -or
			$row.elapsedMs -lt 500) {
			throw 'Ordinary cache hits should not emit events'
		}
	}

	# Git applies this caller's configuration before deciding whether
	# it needs a directory listing. It can still reuse clean file stats.
	$config = "$sandbox/private-config"
	[File]::WriteAllText($config, "[status]`nshowUntrackedFiles = no`n")
	Assert-Status ($common + @{ GIT_CONFIG_GLOBAL = $config })
	$hidden = Read-Service
	if ($hidden.pid -ne $hot.pid -or $hidden.directoryHits -ne $hot.directoryHits -or
		$hidden.directoryMisses -ne $hot.directoryMisses -or
		($hidden.journal -and ($hidden.trackedHits -le $hot.trackedHits -or
			(Get-FastGitTraceValue $trace 'tracked/hits') -lt 1))) {
		throw 'Configured status should only request tracked data'
	}
	Assert-Differences
	Assert-LockEvent

	[File]::WriteAllText("$linked/$private", 'linked private')
	Assert-Status $common $linked
	Stop-Services
	$keep = Read-Logs @('--json') $linked
	$json = Read-Logs @('--json')
	$summary = Read-Logs @()
	$read = 'self', 'logs', '--json'
	$self = Invoke-Program $Exe $read $repo $common
	if ($self.Stderr.Length -or
		$utf8.GetString($self.Stdout).TrimEnd() -cne $json -or
		!$summary.Contains('cache directory') -or
		!$summary.Contains('index lock timeout')) {
		throw 'Expected readable local logs through both entry points'
	}
	$report = Invoke-Program $client @('fastgit', 'report', '--json') $repo $common
	$reportText = $utf8.GetString($report.Stdout)
	$view = $reportText | ConvertFrom-Json
	if ($report.Stderr.Length -or $view.cacheEvents -lt $cold.Count -or
		$view.lockEvents -lt 1 -or $view.statusScans -or
		$view.eventReasons.reason -notcontains 'cold fill' -or
		$view.eventReasons.reason -notcontains 'index lock timeout') {
		throw 'Missing cache or lock event in the offline report'
	}
	$text = [File]::ReadAllText($file) + $summary + $json + $keep + $reportText
	$mode = [StringComparison]::OrdinalIgnoreCase
	foreach ($value in [Path]::GetFileName($sandbox), $private, $tracked,
		'private-old', 'private-new-content',
		$common.TEST_LOG_VALUE, 'private-config') {
		if ($text.Contains($value, $mode)) {
			throw 'A private value leaked to the logs'
		}
	}
	# Normal differences never become command failures in the data log.
	$events = Read-Events @('--limit', '1000')
	$errors = $events | Where-Object {
		$_.kind -notin 'cache', 'gap', 'lock' -or $_.reason -eq 'command failed' -or
			($_.kind -ne 'lock' -and $_.command -notin 'tracked', 'directory', 'index', 'watch')
	} | ForEach-Object command
	$null = Read-Logs @('--clear')
	if ($keep -eq '[]' -or (Read-Logs @('--json') $linked) -cne $keep -or
		(Read-Events).Count -or [File]::Exists($file) -or
		(Read-Service).running -or (Read-Service $linked).running) {
		throw 'Log management must stay local to the worktree'
	}
	if ($errors) { throw "Normal differences logged as errors: $errors" }
	Assert-Report
	Write-Host 'Portable activity log tests passed.'
} finally {
	try { Stop-Services } finally { Remove-TestSandbox @() }
}
