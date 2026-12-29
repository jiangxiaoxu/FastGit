#requires -Version 7.2
param(
	[Parameter(Mandatory)][string]$Exe,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$client = (Get-Item -LiteralPath $Exe).FullName
$Git = (Get-Item -LiteralPath $Git).FullName
if ([IO.Path]::GetFileName($client) -ne 'git.exe' -or $client -eq $Git) {
	throw 'Use the bundled cmd/git.exe and a separate official Git'
}
$root = Split-Path (Split-Path $client)
$Exe = (Get-Item -LiteralPath "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe").FullName
$version = [IO.File]::ReadAllText("$PSScriptRoot/../VERSION").Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid VERSION: $version" }
$label = [regex]::Escape($version)
$summaryKeys = 'running', 'clientVersion', 'daemonVersion', 'pid', 'root',
	'startedAt', 'priorityClass', 'processorAffinity', 'efficiencyCoresOnly',
	'workingSetBytes', 'watching', 'journal', 'hits', 'misses', 'overflows'
$cacheKeys = 'indexEntries', 'cleanEntries', 'trackedHits', 'trackedMisses',
	'trackedPublishes', 'directoryHits', 'directoryMisses', 'directoryRefreshes',
	'directoryPublishes', 'directoryViews', 'directoryBytes', 'indexHits',
	'indexMisses', 'rejectedPublishes', 'matchedWriteParents', 'deferredProbes',
	'rebuildsStarted', 'rebuildsCompleted', 'rebuildsFailed', 'rebuildBypasses'

function Read-Stats {
	$timeout = if ($args -contains '--wait') { 370000 } else { 30000 }
	$result = Invoke-Program $client (@('fastgit') + $args) -TimeoutMs $timeout
	if ($result.Stderr.Length) { throw [Text.Encoding]::UTF8.GetString($result.Stderr) }
	$text = [Text.Encoding]::UTF8.GetString($result.Stdout)
	if ($args -notcontains '--json') { return $text }

	$data = $text | ConvertFrom-Json
	$daemon = if ($data.running) { $version }
	if ($data.running -isnot [bool] -or $data.clientVersion -cne $version -or
		$daemon -cne $data.daemonVersion -or
		$text -cnotmatch '(?m)^[ \t]+"clientVersion":' -or
		($data.running -and ($data.root -ne $repo -or !$text.Contains('工作树')))) {
		throw "Unexpected $args output: $text"
	}
	$data
}

function Test-Stopped {
	$text = Read-Stats stats
	if ($text -notmatch "^FastGit\s+$label\s+daemon\s+stopped\b") {
		throw "Unexpected stopped message: $text"
	}
	foreach ($view in (Read-Stats stats --json), (Read-Stats status --full --json),
		(Read-Stats stats --wait --full --json)) {
		if ($view.running -or $view.PSObject.Properties.Name.Count -ne 3) {
			throw "Expected only the client version and stopped state: $view"
		}
	}
}

function Test-Running([bool]$Watching) {
	$before = Read-Stats stats --full --json
	$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
	if (!$before.running -or $before.pid -ne $daemonId -or $before.watching -ne $Watching -or
		$before.sessionId -ne $session -or $before.clientSessionId -ne $session -or
		[bool]$before.indexEntries -ne $Watching -or !$before.git -or
		!$before.startedAt -or $before.workingSetBytes -le 0) {
		throw "Unexpected daemon state (watching=$Watching): $before"
	}
	$keys = $summaryKeys
	if ($before.lastGap) { $keys += 'lastGap' }
	foreach ($key in $cacheKeys) {
		if ($before.$key -isnot [int] -and $before.$key -isnot [long] -or
			$before.$key -lt 0 -or (!$Watching -and $before.$key)) {
			throw "Invalid data counter $key in $before"
		}
	}
	if ($before.rebuilding -isnot [bool] -or $before.rebuilding -or $before.rebuildPid -or $before.rebuildsFailed -or
		$before.rebuildsStarted -ne $before.rebuildsCompleted -or
		$before.rebuildBypasses -ne $before.rebuildsStarted -or
		($before.rebuildsCompleted -and ($null -eq $before.lastRebuildMs -or $before.lastRebuildMs -lt 0)) -or
		($Watching -and $before.journal -and !$before.rebuildsCompleted)) {
		throw "Unexpected rebuild state after the planned reads. $before"
	}
	foreach ($old in 'forwarded', 'fullScans', 'gitCalls', 'indexWrites', 'cachedReplies',
		'renewalBlocker', 'candidateLimit', 'lastFallback', 'coldFillResumes', 'coldFillResumeHits',
		'directoryFillResumes', 'directoryFillResumeHits') {
		if ($old -in $before.PSObject.Properties.Name) { throw "Obsolete counter $old" }
	}
	Assert-CacheCounters $before
	$summary = Read-Stats stats --json
	$alias = Read-Stats status --json
	foreach ($view in $summary, $alias) {
		if (Compare-Object $keys $view.PSObject.Properties.Name -CaseSensitive) {
			throw "Unexpected summary fields: $view"
		}
	}
	$text = Read-Stats stats
	$full = Read-Stats stats --full
	$header = "^FastGit\s+$label\s+daemon\s+$label\s+\(PID $($before.pid)\)\s+session $session\b"
	foreach ($view in $text, $full) {
		if (!$view.Contains($repo) -or $view -notmatch $header -or
			$view -notmatch '\d\d:\d\d:\d\d' -or $view -notmatch '\bMiB\b') {
			throw "Missing worktree, PID, time, memory or versions: $view"
		}
	}
	if ($text.Contains($before.git) -or !$full.Contains($before.git)) {
		throw "Expected Git path only in the detailed output: $full"
	}
	foreach ($key in 'Tracked', 'Directory data', 'Index cache', 'Watch history', 'Publishes', 'Rebuilds') {
		if ($text.Contains($key) -or !$full.Contains($key)) {
			throw "Expected $key only in detailed stats. $full"
		}
	}
	if ($Watching -and ($before.indexEntries -ne 1 -or !$before.directoryViews -or
		!$before.directoryPublishes -or !$before.directoryBytes -or
		($before.journal -and ($before.cleanEntries -ne 1 -or !$before.trackedPublishes)))) {
		throw "Missing cache data after native status. $full"
	}

	if ($text -match '(?m)^Rebuild\s' -or $full -notmatch '(?m)^Rebuild\s+idle\b') {
		throw "Expected an idle rebuild only in the detailed output. $full"
	}
	$after = Read-Stats status --json --wait --full
	foreach ($view in $summary, $alias, $after) {
		foreach ($key in 'pid', 'watching', 'hits', 'misses', 'overflows') {
			if ($view.$key -ne $before.$key) { throw "Query changed $key in $view" }
		}
	}
	foreach ($key in $cacheKeys + @('baselineStarts', 'generation', 'indexTransitions',
		'rebuilding', 'rebuildPid', 'lastRebuildMs')) {
		if ($after.$key -ne $before.$key) { throw "Query changed $key in $after" }
	}
}

$sandbox = New-TestSandbox
$repo = Join-Path $sandbox 'FastGit stats with a long path and spaces 工作树'
try {
	[void][IO.Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main')
	# Both the foreground command and the private worker must resolve
	# this relative to the gitdir, even with a different process cwd.
	[IO.File]::AppendAllText("$repo/.git/config", "[core]`nworktree=..`n[status]`nshowUntrackedFiles=all`n")
	[IO.File]::WriteAllText("$repo/file", 'tracked')
	[IO.File]::SetLastWriteTimeUtc("$repo/file", [DateTime]::UnixEpoch.AddYears(50))
	$null = Invoke-Program $Git @('add', '--', 'file')
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	[IO.File]::WriteAllText("$repo/loose", 'untracked')

	foreach ($command in 'stats', 'status') {
		$help = Read-Stats $command --help
		if (!$help.Contains("$command [--full] [--json] [--wait]")) {
			throw "Missing stats options in $help"
		}
	}
	foreach ($invalid in @('stats', '--full', '--full'), @('status', '--json', '--json'),
		@('stats', '--wait', '--wait'), @('stats', '--unknown'), @('status', '--short')) {
		$bad = Invoke-Program $client (@('fastgit') + $invalid) -ExpectedExit 2
		if ($bad.Stdout.Length -or !$bad.Stderr.Length) { throw "Bad error for $invalid" }
	}
	Test-Stopped
	$start = Invoke-Program $client @('fastgit', 'start')
	if ([Text.Encoding]::UTF8.GetString($start.Stdout) -notmatch '\bPID (\d+)\b') {
		throw 'Missing PID after start'
	}
	$daemonId = [int]$Matches[1]
	Test-Running $false
	$query = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
	$want = Invoke-Program $Git $query
	$trace = "$sandbox/status.jsonl"
	$hot = Get-HotReadStats {
		[IO.File]::WriteAllText($trace, '')
		$got = Invoke-Program $client $query -Environment @{ GIT_TRACE2_EVENT = $trace }
		Assert-ProgramEqual $got $want 'native status with passive stats'
		if ((Get-FastGitTraceValue $trace 'rebuild_bypass') -eq 1) {
			$finished = Read-Stats stats --wait --full --json
			Assert-RebuildTrace $trace
			if (!$finished.running -or $finished.pid -ne $daemonId -or $finished.rebuilding -or
				!$finished.rebuildsCompleted -or $finished.rebuildsFailed) {
				throw "The explicit wait did not finish the original rebuild. $finished"
			}
			$finished
		} else {
			Read-Stats stats --full --json
		}
	}
	if (!$hot.directoryHits -or (Get-FastGitTraceValue $trace 'directory/hit') -ne 1 -or
		($hot.journal -and (!$hot.trackedHits -or
			(Get-FastGitTraceValue $trace 'tracked/hits') -ne 1))) {
		throw "Native status did not reuse the published data. $hot"
	}
	Test-Running $true
	$bytes = [IO.File]::ReadAllBytes("$repo/.git/index")
	$mtime = [IO.File]::GetLastWriteTimeUtc("$repo/.git/index")
	[IO.File]::WriteAllText($trace, '')
	$queued = Invoke-Program $client @('fastgit', 'cache', 'rebuild') -Environment @{ GIT_TRACE2_EVENT = $trace }
	$done = Read-Stats stats --wait --full --json
	if ($queued.Stderr.Length -or [Text.Encoding]::UTF8.GetString($queued.Stdout).Trim() -cne 'Background rebuild queued.' -or
		$done.pid -ne $daemonId -or $done.rebuilding -or $done.rebuildsFailed -or
		$done.rebuildsCompleted -ne $hot.rebuildsCompleted + 1 -or
		$done.rebuildBypasses -ne $hot.rebuildBypasses -or
		($done.journal -and ($done.cleanEntries -ne 1 -or $done.directoryViews -ne 1)) -or
		[IO.File]::ReadAllText($trace) -match '"name":"status"' -or
		$mtime -ne [IO.File]::GetLastWriteTimeUtc("$repo/.git/index") -or
		![Linq.Enumerable]::SequenceEqual($bytes, [IO.File]::ReadAllBytes("$repo/.git/index"))) {
		throw "Expected a single read-only background rebuild without a foreground status. $done"
	}
	$null = Invoke-Program $client @('fastgit', 'stop')
	Test-Stopped
	Write-Host "FastGit $version passive stats and status passed."
} finally {
	Remove-TestSandbox @($repo)
}
