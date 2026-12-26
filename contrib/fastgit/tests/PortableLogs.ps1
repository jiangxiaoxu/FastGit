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
		'{"command":"index","kind":"invalidate","reason":"index update","queueDrops":2}'
		'{"command":"publish","kind":"reject","reason":"stale fill"}'
		'{"command":"tracked","kind":"bypass","reason":"journal unavailable","queueDrops":3}'
		'{"command":"add","kind":"lock","elapsedMs":100,"reason":"index lock timeout"}'
	))
	$full = Invoke-Program $client $query $repo $common
	$self = Invoke-Program $Exe @('self', 'report', '--json') $repo $common
	Assert-ProgramEqual $full $self 'offline report'
	$report = $utf8.GetString($full.Stdout) | ConvertFrom-Json
	$text = Read-Logs @()
	if ($full.Stderr.Length -or $report.loggedEvents -ne 9 -or
		$report.cacheEvents -ne 1 -or $report.cacheMs -ne 1.25 -or $report.timedFills -ne 0 -or
		$report.gapEvents -ne 1 -or $report.lockEvents -ne 1 -or
		$report.invalidationEvents -ne 1 -or $report.rejectedEvents -ne 1 -or
		$report.bypassEvents -ne 1 -or $report.queueDrops -ne 5 -or
		$report.eventReasons.reason -notcontains 'index update' -or
		$report.eventReasons.reason -notcontains 'stale fill' -or
		$report.eventReasons.reason -notcontains 'journal unavailable' -or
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
		$last.invalidationEvents -or $last.rejectedEvents -or $last.bypassEvents -or $last.queueDrops -or
		(Read-Events).Count -ne 9 -or (Read-Service).running) {
		throw 'Report must limit events before filtering and stay offline'
	}
	$null = Read-Logs @('--clear')
}

function Read-Service([string]$Tree = $repo, [switch]$Wait) {
	Get-Stats $Tree -Wait:$Wait -Environment $common
}

function Stop-Services([int]$LogPid = 0) {
	$daemon = if ($LogPid) { [Diagnostics.Process]::GetProcessById($LogPid) }
	try {
		foreach ($tree in $repo, $linked) {
			if (Test-Path -LiteralPath "$tree/.git") {
				$null = Invoke-Program $Exe @('self', 'stop') $tree $common
			}
		}
		if ($daemon -and !$daemon.WaitForExit(5000)) { throw 'Log writer did not stop' }
	} finally { if ($daemon) { $daemon.Dispose() } }
}

function Assert-DirectoryWarning {
	# dirent_opendir includes the trailing slash in its MAX_PATH - 2 check.
	# Force Git to open the directory itself, without an FSCache prefetch.
	$rootPath = [Path]::GetFullPath($repo)
	$short = [Path]::GetFullPath("$repo/recovered")
	$length = 257 - $rootPath.Length - 1
	if ($length -notin 1..255 -or $short.Length -ge 257) {
		Write-Host 'Skipping directory warning. The temporary path cannot fit the boundary name.'
		return
	}
	$name = 'p' * $length
	$long = [Path]::GetFullPath("$repo/$name")
	if ([Path]::GetDirectoryName($long) -cne $rootPath -or
		[Path]::GetDirectoryName($short) -cne $rootPath) {
		throw 'Expected both directory names inside the test worktree'
	}
	[void][Directory]::CreateDirectory($long)
	[File]::WriteAllText("$long/u", 'untracked')
	$index = "$repo/.git/index"
	$before = [File]::ReadAllBytes($index)
	$cmd = @('-c', 'core.longpaths=false', '-c', 'core.fscache=false') + $status + '-uall'
	foreach ($step in 'warning', 'recovery') {
		$want = Invoke-Program $Git $cmd $repo $common
		if (![Linq.Enumerable]::SequenceEqual($before, [File]::ReadAllBytes($index))) {
			throw "Reference directory $step changed the index"
		}
		if ($step -eq 'warning') {
			$warnings = [regex]::Matches($utf8.GetString($want.Stderr), "(?m)^warning: could not open directory '$name/': ")
			if ($warnings.Count -ne 1) { throw 'Expected one directory open warning from Git' }
		} elseif ($want.Stderr.Length -or !$utf8.GetString($want.Stdout).Contains("? recovered/u`0")) {
			throw 'Git did not recover the untracked file after shortening the directory name'
		}
		$got = Invoke-Program $client $cmd $repo $common
		Assert-ProgramEqual $got $want "directory $step"
		if (![Linq.Enumerable]::SequenceEqual($before, [File]::ReadAllBytes($index))) {
			throw "Directory $step changed the index"
		}
		if ($step -eq 'warning') {
			$state = Read-Service -Wait
			Assert-InitialRebuild $state ''
			if (!$state.journal -or $state.directoryPublishes -or $state.directoryViews) {
				throw "Expected a journal-backed rebuild without publishing the failed walk. $state"
			}
			# Keep the same stat settings and query key for the next read.
			[Directory]::Move($long, $short)
		}
	}
	Stop-Services $state.pid
	$raw = [File]::ReadAllText($file)
	$events = Read-Events @('--limit', '1000')
	$sample = @($events | Where-Object {
		$_.kind -eq 'foreground' -and $_.pid -eq $state.pid -and $_.reason -eq 'rebuild trigger'
	})
	if ($raw.Contains($name) -or $raw.Contains('could not open directory') -or
		$sample.Count -ne 1 -or $sample[0].directoryFallback -ne 'rebuild' -or
		$sample[0].directoryDisplay -ne 'all' -or $sample[0].directoryOpenWarnings -ne $warnings.Count -or
		$sample[0].directoryWarningMs -lt 0 -or $sample[0].directoryWarningMs -gt $sample[0].elapsedMs) {
		throw 'Expected the rebuild bypass to record only the warning count and duration'
	}
	Write-Host 'Verified one directory open warning, unchanged Git output and index, and successful recovery.'
}

function Assert-Status([hashtable]$Settings = $common,
	[string]$Tree = $repo) {
	[File]::WriteAllText($trace, '')
	$got = Invoke-Program $client $status $Tree ($Settings + @{ GIT_TRACE2_EVENT = $trace })
	$want = Invoke-Program $Git $status $Tree $Settings
	Assert-ProgramEqual $got $want 'logged status'
	$state = Read-Service $Tree -Wait
	if (!$state.running -or !$state.watching -or $state.rebuildsFailed) {
		throw "Expected an active watch after logged status. $state"
	}
	$calls = @([File]::ReadLines($trace) | Where-Object {
		($_.Contains('"event":"region_enter"') -and $_.Contains('"category":"status"') -and
			$_.Contains('"label":"print"')) -or
		($_.Contains('"event":"data"') -and ($_.Contains('"category":"fastgit"') -or
			$_.Contains('"key":"directories-visited"')))
	} | ConvertFrom-Json)
	$prints = @($calls | Where-Object event -eq 'region_enter')
	if ($prints.Count -ne 1 -or $prints[0].sid -notmatch '-P([0-9a-f]{8})$') {
		throw 'Expected one native status printer with its Git process ID'
	}
	$clientId = [Convert]::ToInt32($Matches[1], 16)
	$values = @{}
	foreach ($call in $calls) {
		if ($call.event -eq 'data' -and $call.sid -ceq $prints[0].sid) {
			$values[$call.key] = $call.value
		}
	}
	if ($Tree -eq $repo) {
		$script:lastStatusPid = $clientId
		$clients[$clientId] = $values
		if ($values['rebuild_bypass'] -eq 1) {
			Assert-RebuildTrace $trace
			$triggers[$state.generation] = $values
			$owners[$state.generation] = $clientId
		}
		$shown = $utf8.GetString($want.Stdout).Contains($private)
		if ($shown -eq $Settings.ContainsKey('GIT_CONFIG_GLOBAL')) {
			throw 'Unexpected untracked paths in reference status'
		}
	}
	$state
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
		($after.journal -and ($null -eq $hits -or $checked -lt 2 -or $hits + $checked -ne 3)) -or
		(!$after.journal -and ($null -ne $hits -or $null -ne $checked -or $after.cleanEntries)) -or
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
		$started = [DateTimeOffset]::UtcNow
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
		$tail[0].command -ne 'add' -or [DateTimeOffset]$tail[0].timeUtc -lt $started -or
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
$clients = @{}
$triggers = @{}
$owners = @{}
$finished = $false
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
	$empty = Invoke-Program $client @('fastgit', 'logs', '--jsonl') $repo $common
	if ($empty.Stdout.Length -or $empty.Stderr.Length -or (Read-Events).Count -or (Read-Service).running) {
		throw 'Reading absent logs started a service or created events'
	}

	$hot = Get-HotReadStats {
		$script:hotStart = [DateTimeOffset]::UtcNow
		Assert-Status
	}
	$hotEnd = [DateTimeOffset]::UtcNow
	$recoveredPid = $lastStatusPid
	if ((Get-FastGitTraceValue $trace 'directory/hit') -ne 1 -or
		($hot.journal -and (Get-FastGitTraceValue $trace 'tracked/hits') -lt 1)) {
		throw 'Missing warm reuse in native status'
	}
	if ([DriveInfo]::new($repo).DriveType -eq [DriveType]::Fixed -and
		$hot.watchBufferBytes -ne 16MB) {
		throw 'A small local worktree should have a 16 MiB watch'
	}

	# Creating this untracked file dirties the warm directory view.
	# The configured status skips that listing and can reuse clean stats.
	$config = "$repo/private-config"
	[File]::WriteAllText($config, "[status]`nshowUntrackedFiles = no`n")
	$hidden = Assert-Status ($common + @{ GIT_CONFIG_GLOBAL = $config })
	$quietPid = $lastStatusPid
	if ($hidden.pid -ne $hot.pid -or $hidden.directoryHits -ne $hot.directoryHits -or
		$hidden.directoryMisses -ne $hot.directoryMisses -or
		($hidden.journal -and ($hidden.trackedHits -le $hot.trackedHits -or
			(Get-FastGitTraceValue $trace 'tracked/hits') -lt 1))) {
		throw 'Configured status should only request tracked data'
	}
	Assert-Differences

	[File]::WriteAllText("$linked/$private", 'linked private')
	$linkedState = Assert-Status $common $linked
	Assert-InitialRebuild $linkedState $trace
	if ($linkedState.pid -eq $hot.pid) { throw 'The linked tree reused the main daemon PID' }
	Stop-Services $hot.pid
	# The native timeout is synchronous. No queued daemon event can
	# overtake it in the --limit 1 check after the service has exited.
	Assert-LockEvent
	$keep = Read-Logs @('--json') $linked
	$json = Read-Logs @('--json')
	$jsonl = Read-Logs @('--jsonl', '--limit', '1000')
	$lines = $jsonl -split '\r?\n'
	$events = @(foreach ($line in $lines) {
		if (!$line.StartsWith('{')) { throw 'Expected one JSON object per log line' }
		$line | ConvertFrom-Json
	})
	if ('[' + (($lines | Select-Object -Last 20) -join ',') + ']' -cne $json) {
		throw 'JSONL records differ from the JSON log array'
	}
	# The daemon timestamps each event before queuing it. Use the time
	# of the last successful status trial, independent of disk latency.
	$initial = @($events | Where-Object { [DateTimeOffset]$_.timeUtc -le $hotEnd })
	$cold = @($initial | Where-Object { $_.kind -eq 'cache' -and $_.reason -eq 'cold fill' })
	if (!$cold.Count -or $cold.command -notcontains 'directory' -or
		($hot.journal -and $cold.command -notcontains 'tracked')) {
		throw 'Missing cold data events in native status'
	}
	if ($triggers.Count -ne $hot.rebuildBypasses -or $triggers.Count -ne $hot.rebuildsCompleted -or
		($hot.journal -and !$triggers.Count)) {
		throw "Unexpected number of foreground bypasses and completed rebuilds. $hot"
	}
	$jobs = @($events | Where-Object kind -eq 'rebuild')
	$samples = @($events | Where-Object kind -eq 'foreground')
	$life = @($events | Where-Object { $_.kind -eq 'service' -and $_.pid -eq $hot.pid })
	if ($life.Count -ne 2 -or $life[0].serviceId -le 0 -or
		$life[0].serviceId -ne $life[1].serviceId -or $life[0].systemUptimeMs -lt 0 -or
		$life[0].jobObject -notin 'none','member','kill on close') {
		throw 'Service start and stop must identify the same run.'
	}
	if (($life.reason -join ',') -ne 'started,stopped' -or
		$life[0].serviceDetail -notin 'cold start', 'start' -or
		$life[1].serviceDetail -ne 'stop' -or $life[1].elapsedMs -le 0) {
		throw "Missing service lifetime for PID $($hot.pid). $life"
	}
	$ids = @{}
	foreach ($generation in $owners.Keys) {
		$owner = $owners[$generation]
		$phases = @($jobs | Where-Object triggerPid -eq $owner)
		$sample = @($samples | Where-Object clientPid -eq $owner)
		if (($phases.reason -join ',') -ne 'queued,started,completed' -or
			$phases[0].rebuildId -le 0 -or $phases[0].pid -ne $hot.pid -or
			$phases[0].triggerKind -ne 'tracked' -or $phases[0].triggerPlan -ne 'normal' -or
			($phases[0].trigger -ne 'monitoring gap' -and $phases[0].triggerCommand -ne 'status') -or
			$phases[1].workerPid -ne $phases[2].workerPid -or
			$phases[2].workerExitCode -ne 0 -or $phases[2].progressBatches -ne 0 -or
			$phases[2].generation -ne $generation -or
			$phases[2].queueMs -ne $phases[1].elapsedMs -or
			[math]::Abs($phases[2].queueMs + $phases[2].workerMs +
				$phases[2].validationMs - $phases[2].elapsedMs) -gt 0.001 -or
			$sample.Count -ne 1 -or $sample[0].reason -ne 'rebuild trigger' -or
			$sample[0].command -ne 'status' -or $sample[0].triggerPid -ne $owner -or
			$sample[0].directoryQuery -ne 'status' -or $sample[0].directoryFallback -ne 'rebuild' -or
			$sample[0].directoryWalkMs -lt 0 -or $sample[0].directoryWalkMs -gt $sample[0].elapsedMs -or
			$sample[0].directoryOpenWarnings -ne 0 -or $sample[0].PSObject.Properties['directoryWarningMs'] -or
			$sample[0].PSObject.Properties['trackedLateHits'] -or
			$sample[0].cacheBeginMs -gt $sample[0].elapsedMs -or $sample[0].cachePublishMs -ne 0 -or
			$sample[0].directoriesVisited -ne $triggers[$generation]['directories-visited'] -or
			$sample[0].PSObject.Properties['trackedHits'] -or $sample[0].PSObject.Properties['trackedChecked']) {
			throw "Unexpected rebuild phases or native trigger sample for PID $owner. $phases $sample"
		}
		$ids[$generation] = $phases[0].rebuildId
		foreach ($row in $phases + $sample) {
			if ($row.rebuildId -ne $ids[$generation] -or $row.pid -ne $hot.pid -or
				$row.trigger -ne $phases[0].trigger -or $row.elapsedMs -lt 0) {
				throw "Unlinked rebuild or foreground event. $row"
			}
		}
	}
	if ($ids.ContainsKey($hot.generation)) {
		$reused = @($samples | Where-Object clientPid -eq $recoveredPid)
		$values = $clients[$recoveredPid]
		if ($reused.Count -ne 1 -or $reused[0].reason -ne 'after rebuild' -or
			$reused[0].rebuildId -ne $ids[$hot.generation] -or !$reused[0].directoryHit -or
			$reused[0].directoryRestore -ne 'restored' -or $reused[0].directoryPrepareMs -lt 0 -or
			$reused[0].PSObject.Properties['directoryWalkMs'] -or
			$reused[0].PSObject.Properties['directoryOpenWarnings'] -or
			$reused[0].PSObject.Properties['directoryWarningMs'] -or
			$reused[0].PSObject.Properties['trackedLateHits'] -or
			$reused[0].triggerPid -ne $owners[$hot.generation] -or
			$reused[0].directoriesVisited -ne $values['directories-visited'] -or
			($hot.journal -and ($reused[0].trackedHits -ne $values['tracked/hits'] -or
				$reused[0].trackedChecked -ne $values['tracked/checked']))) {
			throw "First actual reuse disagrees with native Trace2. $reused"
		}
	}
	foreach ($row in $samples) {
		if ($row.clientPid -eq $quietPid -and ($row.reason -ne 'slow command' -or $row.elapsedMs -lt 500)) {
			throw "Ordinary hot status emitted a foreground sample. $row"
		}
	}
	$workers = @{}
	foreach ($row in $cold) {
		$values = $clients[[int]$row.clientPid]
		$trigger = $triggers[$row.generation]
		if ($row.pid -ne $hot.pid -or $row.clientPid -le 0 -or $row.clientPid -eq $row.pid -or
			$row.pathspecItems -ne 0 -or
			$row.indexEntries -ne 3 -or $row.journal -isnot [bool] -or $row.elapsedMs -lt 0) {
			throw "Cache event did not identify the Git client and index. $row"
		}
		if ($trigger) {
			# Only the worker can produce these cold fills. Its caller
			# performed the same single-directory walk without a cache.
			if ($values -or $row.rebuildId -ne $ids[$row.generation] -or $row.workerPid -ne $row.clientPid -or
				($row.command -eq 'tracked' -and !$row.journal) -or
				($workers.ContainsKey($row.generation) -and $workers[$row.generation] -ne $row.clientPid)) {
				throw "Expected one background PID distinct from every foreground status. $row"
			}
			$workers[$row.generation] = $row.clientPid
			if ($row.command -eq 'tracked' -and ($row.trackedMode -ne 'direct' -or
				$row.trackedHits -ne 0 -or $row.trackedChecked -ne 3)) {
				throw "Unexpected background checks for the three tracked entries. $row"
			}
			if ($row.command -eq 'directory' -and ($row.directoryRestore -ne 'cold' -or
				$row.directoriesVisited -ne $trigger['directories-visited'] -or
				$row.directoriesReused -ne 0 -or $row.checksReused -ne 0 -or $row.preloaded)) {
				throw "Unexpected background directory walk. $row"
			}
			continue
		}
		if (!$values) { throw "Missing native Trace2 for the foreground cold fill. $row" }
		if ($row.command -eq 'tracked' -and ($row.trackedMode -notin 'serial', 'fscache', 'direct' -or
			$row.trackedHits -ne $values['tracked/hits'] -or
			$row.trackedChecked -ne $values['tracked/checked'])) {
			throw "Tracked fill disagrees with native Trace2. $row"
		}
		if ($row.command -eq 'directory' -and ($row.directoryRestore -ne 'cold' -or
			$row.directoriesVisited -ne $values['directories-visited'] -or
			$row.directoriesReused -ne $values['directory/reused'] -or
			$row.checksReused -ne $values['directory/checks'] -or
			$row.preloaded -ne [bool]$values['directory/preload_fscache'])) {
			throw "Directory fill disagrees with native Trace2. $row"
		}
	}
	if ($workers.Count -ne $triggers.Count) { throw 'Missing cache events for a completed rebuild' }
	$fills = @($events | Where-Object {
		$_.kind -eq 'cache' -and $_.reason -in 'cold fill', 'partial fill'
	})
	$phases = 'gitMs', 'fastGitMs', 'fastGitClientMs', 'fastGitTransferMs', 'fastGitPublishMs'
	$totals = @{}
	foreach ($row in $fills) {
		if ($row.command -eq 'directory' -and $row.directoryRestore -eq 'cold' -and
			($row.directoryFallback -ne 'cold' -or $row.pathspecKind -ne 'none' -or
				$row.directoryQuery -ne 'status' -or $row.directoryDisplay -ne 'normal' -or
				$row.directoryWritable -or $row.directoryPrefix -or
				[math]::Abs($row.directoryWalkMs - $row.gitMs) -gt 0.006 -or
				$row.directoryPrepareMs + $row.directoryHooksMs + $row.directoryEncodeMs -gt $row.fastGitClientMs + 0.007)) {
			throw "Invalid directory timing or query. $row"
		}
		$ms = @{}
		foreach ($name in $phases + 'elapsedMs') {
			if ($null -eq $row.$name -or $row.$name -lt 0) { throw "Invalid $name in $row" }
			# A direct Double-to-Decimal cast can retain binary rounding
			# noise. Compare the decimal values printed in the JSON.
			$ms[$name] = [decimal]::Parse([string]$row.$name, [Globalization.CultureInfo]::InvariantCulture)
			$totals[$name] += $ms[$name]
		}
		if ($ms.gitMs + $ms.fastGitMs -ne $ms.elapsedMs -or
			$ms.fastGitClientMs + $ms.fastGitTransferMs + $ms.fastGitPublishMs -ne $ms.fastGitMs) {
			throw "Unbalanced cache fill times. $row"
		}
	}
	foreach ($row in $initial) {
		if ([DateTimeOffset]$row.timeUtc -lt $hotStart) { continue }
		if ($row.kind -eq 'foreground' -and $row.clientPid -eq $recoveredPid -and
			($row.reason -eq 'after rebuild' -or ($row.reason -eq 'slow command' -and $row.elapsedMs -ge 500))) { continue }
		if ($row.kind -ne 'cache' -or $row.reason -notin 'slow request', 'partial fill' -or
			$row.elapsedMs -lt 500) {
			throw 'Ordinary cache hits should not emit events'
		}
	}
	$changes = @($events | Where-Object {
		$_.kind -eq 'invalidate' -and $_.command -eq 'watch' -and $_.reason -eq 'worktree change' -and
			$_.pid -eq $hot.pid -and $_.generation -eq $hot.generation -and
			$_.changedPaths -gt 0 -and $_.dirtyViews -gt 0
	})
	if (!$changes.Count) { throw 'Missing directory invalidation after creating an untracked file' }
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
	$workerFills = @($fills | Where-Object { $_.PSObject.Properties['workerPid'] })
	$workerMs = 0D
	foreach ($fill in $workerFills) {
		$workerMs += [decimal]::Parse([string]$fill.elapsedMs, [Globalization.CultureInfo]::InvariantCulture)
	}
	if ($report.Stderr.Length -or $view.loggedEvents -ne $events.Count -or $view.timedFills -ne $fills.Count -or
		$view.mixedVersions -or $view.versions.Count -ne 1 -or
		($view.service.events | Measure-Object -Sum).Sum -ne $life.Count -or
		($view.foregroundDirectories.samples | Measure-Object -Sum).Sum -ne
			@($samples | Where-Object { $_.PSObject.Properties['directoryQuery'] }).Count -or
		$view.workerFills -ne $workerFills.Count -or
		[decimal]::Parse([string]$view.workerFillMs, [Globalization.CultureInfo]::InvariantCulture) -ne $workerMs -or
		$view.rebuildEvents -ne $jobs.Count -or $view.foregroundEvents -ne $samples.Count -or
		$view.rebuilds.completed -ne $owners.Count -or $view.rebuilds.missingEnd -or
		$view.queueDrops -or $view.sampleDrops -or
		$view.invalidationEvents -ne @($events | Where-Object kind -eq 'invalidate').Count -or
		$view.rejectedEvents -ne @($events | Where-Object kind -eq 'reject').Count -or
		$view.bypassEvents -ne @($events | Where-Object kind -eq 'bypass').Count -or
		$view.eventReasons.reason -notcontains 'worktree change' -or $view.cacheEvents -lt $cold.Count -or
		$view.lockEvents -lt 1 -or $view.statusScans -or
		$view.eventReasons.reason -notcontains 'cold fill' -or
		$view.eventReasons.reason -notcontains 'index lock timeout') {
		throw 'Incorrect data events in the offline report'
	}
	if ($owners.Count) {
		$group = @($view.foreground | Where-Object { $_.reason -eq 'rebuild trigger' -and $_.command -eq 'status' })
		$completed = @($view.rebuilds.outcomes | Where-Object reason -eq 'completed')
		if (($group.cacheBegin.timed | Measure-Object -Sum).Sum -ne $owners.Count -or
			($group.cachePublish.maxMs | Measure-Object -Maximum).Maximum -ne 0 -or
			($completed.worker.timed | Measure-Object -Sum).Sum -ne $owners.Count -or
			($completed.validation.timed | Measure-Object -Sum).Sum -ne $owners.Count) {
			throw 'Missing client or worker timing in the offline report'
		}
	}
	foreach ($name in $phases) {
		$total = [decimal]::Parse([string]$view.$name, [Globalization.CultureInfo]::InvariantCulture)
		if ($total -ne $totals[$name]) { throw "Incorrect $name in the offline report" }
	}
	$text = [File]::ReadAllText($file) + $summary + $json + $jsonl + $keep + $reportText
	$mode = [StringComparison]::OrdinalIgnoreCase
	foreach ($value in [Path]::GetFileName($sandbox), $private, $tracked,
		'private-old', 'private-new-content',
		$common.TEST_LOG_VALUE, 'private-config') {
		if ($text.Contains($value, $mode)) {
			throw 'A private value leaked to the logs'
		}
	}
	# Normal differences never become command failures in the data log.
	$errors = $events | Where-Object {
		$_.kind -notin 'cache', 'gap', 'lock', 'invalidate', 'reject', 'bypass', 'rebuild', 'foreground', 'service' -or
			$_.reason -eq 'command failed' -or
			($_.kind -eq 'foreground' -and $_.command -notin 'status', 'diff', 'update-index') -or
			($_.kind -notin 'lock', 'foreground' -and $_.command -notin 'tracked', 'directory', 'index', 'watch', 'publish')
	} | ForEach-Object command
	$null = Read-Logs @('--clear')
	if ($keep -eq '[]' -or (Read-Logs @('--json') $linked) -cne $keep -or
		(Read-Events).Count -or [File]::Exists($file) -or
		(Read-Service).running -or (Read-Service $linked).running) {
		throw 'Log management must stay local to the worktree'
	}
	if ($errors) { throw "Normal differences logged as errors: $errors" }
	Assert-Report
	if ($hot.journal) { Assert-DirectoryWarning }
	else { Write-Host 'Skipping directory warning. A journal-backed rebuild is required.' }
	$finished = $true
	Write-Host 'Portable activity log tests passed.'
} finally {
	try { if (!$finished) { Stop-Services } } finally { Remove-TestSandbox @() }
}
