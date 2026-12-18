#requires -Version 7.2
param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git,
	[switch]$SkipLock
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$Git = (Get-Item -LiteralPath $Git).FullName
$portable = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$service = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
$Exe = (Get-Item -LiteralPath $service).FullName
if ($Git -eq $portable) { throw 'Use the official Git as the reference' }

$status = @('status', '--porcelain=v2', '-z', '-uall')
$readOnly = @('--no-optional-locks') + $status
$editor = @('status', '-z', '-uall')
$codex = @(
	'-c', 'safe.bareRepository=explicit',
	'-c', 'core.hooksPath=NUL',
	'-c', 'core.fsmonitor=false',
	'status', '--porcelain=v2', '--branch', '--no-ahead-behind',
	'--ignore-submodules=dirty'
)
$noLocks = @{ GIT_OPTIONAL_LOCKS = '0' }
$stage = @('ls-files', '-s', '-z')
$binary = [byte[]](0, 255, 10, 13, 10, 128, 0, 26)
$stamp = [DateTime]::UnixEpoch.AddYears(50)
$comparisons = 0

function Assert-Git {
	param(
		[string[]]$Arguments, [hashtable]$Environment,
		[string]$Directory = $repo, [byte[]]$StdinBytes,
		[int]$ExpectedExit = 0
	)
	# Query the fork first so the reference cannot hide a stale result.
	$actual = Invoke-Program $portable @PSBoundParameters
	$expected = Invoke-Program $Git @PSBoundParameters
	Assert-ProgramEqual $actual $expected "$Arguments in $Directory"
	$script:comparisons++
}

function Get-PortableStats([string]$Command = 'stats') {
	$query = @('fastgit', $Command, '--full', '--json')
	$result = Invoke-Program $portable $query
	[Text.Encoding]::UTF8.GetString($result.Stdout) | ConvertFrom-Json
}

function Assert-Hot([string[]]$Arguments, [hashtable]$Environment = @{}) {
	$null = Get-HotReadStats {
		Assert-Git $Arguments $Environment
		Get-PortableStats
	}
}

function Assert-CachedStatus {
	$trace = "$sandbox/status-$([guid]::NewGuid()).jsonl"
	$before = Get-PortableStats
	$actual = Invoke-Program $portable $readOnly -Environment @{ GIT_TRACE2_EVENT = $trace }
	Assert-ProgramEqual $actual (Invoke-Program $Git $readOnly) 'warm status'
	$script:comparisons++
	$stats = Get-PortableStats
	Assert-ReadContinuity $before $stats 'warm status' -DeferredDelete
	$events = Get-Content -LiteralPath $trace | ConvertFrom-Json
	$commands = @($events | Where-Object { $_.event -eq 'cmd_name' -and $_.name -eq 'status' })
	if ($commands.Count -ne 1) { throw "Expected one Git status, got $($commands.Count)" }
	$regions = $events | Where-Object event -eq 'region_enter' | Where-Object sid -eq $commands[0].sid
	$prints = @($regions | Where-Object category -eq 'status' | Where-Object label -eq 'print')
	if ($prints.Count -ne 1 -or $stats.pid -ne $before.pid -or
		(Get-FastGitTraceValue $trace 'directory/hit') -ne 1 -or
		($stats.journal -and ((Get-FastGitTraceValue $trace 'tracked/hits') -ne $stats.indexEntries -or
			(Get-FastGitTraceValue $trace 'tracked/checked') -ne 0))) {
		throw 'Expected a single Git status and print using the clean worktree and directory data'
	}
}

function Assert-IndexDiff([string[]]$Arguments) {
	# --cached reads the current object database. Its abbreviations are
	# independent of any worktree data retained by the daemon.
	$before = Get-PortableStats
	Assert-Git $Arguments
	Assert-Git $Arguments
	$after = Get-PortableStats
	if ($after.pid -ne $before.pid -or $after.hits -ne $before.hits -or
		$after.misses -ne $before.misses) {
		throw "Unexpected cache request for $Arguments"
	}
}

function Assert-MergeHelper {
	# A stock helper in the distribution would force checkout over new/.
	$dir = "$sandbox/merge-helper"
	[void][IO.Directory]::CreateDirectory("$dir/new")
	[IO.File]::WriteAllBytes("$dir/new/local", $binary)
	$null = Invoke-Program $portable @('init', '-q') -Directory $dir
	$blob = Invoke-Program $portable @('hash-object', '-w', '--stdin') `
		-Directory $dir -StdinBytes $utf8.GetBytes('incoming')
	$oid = $utf8.GetString($blob.Stdout).Trim()
	$null = Invoke-Program $portable @('merge-one-file', '', '', $oid,
		'new', '', '', '100644') -Directory $dir -ExpectedExit 1
	$files = Invoke-Program $portable @('ls-files') -Directory $dir
	if ($files.Stdout.Length -or
		[Convert]::ToBase64String([IO.File]::ReadAllBytes("$dir/new/local")) `
			-cne [Convert]::ToBase64String($binary)) {
		throw 'merge-one-file replaced an untracked directory'
	}
}

function Assert-Abbreviations {
	# "base" and "edit" have SHA-1 prefixes 8681f and 8491a.
	# Add objects outside the history without changing refs or the index.
	$raw = @('--no-optional-locks', 'diff', '--cached', '--raw', '-z',
		'--', 'tracked.txt')
	$null = Invoke-Program $Git @('config', 'core.abbrev', '4')
	$objects = "$sandbox/other-objects"
	[void][IO.Directory]::CreateDirectory("$objects/pack")
	$other = @{ GIT_OBJECT_DIRECTORY = $objects }
	$write = @('hash-object', '-w', '--stdin')
	# An alternate object directory gets no notifications here.
	$alternates = "$repo/.git/objects/info/alternates"
	[IO.File]::WriteAllText($alternates, $objects.Replace('\', '/') + "`n")
	Assert-Hot $readOnly
	Assert-IndexDiff $raw
	$blob = Invoke-Program $Git $write -Environment $other `
		-StdinBytes $utf8.GetBytes('test-33327') # 8491c
	Assert-Git $raw
	$shared = Invoke-Program $Git $raw
	[IO.File]::Delete($alternates)
	Assert-IndexDiff $raw
	$before = Invoke-Program $Git $raw

	$null = Invoke-Program $Git @('pack-objects',
		"$repo/.git/objects/pack/pack") -Environment $other `
		-StdinBytes $blob.Stdout
	Assert-IndexDiff $raw
	$packed = Invoke-Program $Git $raw
	Assert-Hot $readOnly
	$warm = Get-PortableStats
	$null = Invoke-Program $Git $write `
		-StdinBytes $utf8.GetBytes('test-106970') # 86816
	Assert-Git $readOnly
	$after = Get-PortableStats
	if (Test-ReadReset $warm $after -DeferredDelete) {
		Assert-Hot $readOnly
	} elseif ($after.pid -ne $warm.pid -or $after.directoryHits -le $warm.directoryHits -or
		($warm.journal -and $after.trackedHits -le $warm.trackedHits) -or
		$after.indexTransitions -ne $warm.indexTransitions -or
		$after.baselineStarts -ne $warm.baselineStarts) {
		throw 'Publishing a loose object invalidated the worktree'
	}
	Assert-IndexDiff $raw
	$loose = Invoke-Program $Git $raw
	if ($utf8.GetString($shared.Stdout) -cnotmatch ' 8681 8491a M' -or
		$utf8.GetString($before.Stdout) -cnotmatch ' 8681 8491 M' -or
		$utf8.GetString($packed.Stdout) -cnotmatch ' 8681 8491a M' -or
		$utf8.GetString($loose.Stdout) -cnotmatch ' 8681f 8491a M') {
		throw 'Raw diff did not require both longer abbreviations'
	}
}

function Assert-Refresh {
	$refresh = @('update-index', '--refresh')
	$debug = @('ls-files', '--debug', '--', 'clean.txt')
	$staged = Invoke-Program $Git $stage
	$old = Invoke-Program $Git $debug
	# Give official Git the same index and timestamp as the fork.
	$copy = @{ GIT_INDEX_FILE = "$sandbox/reference.index" }
	[IO.File]::Copy($index, $copy.GIT_INDEX_FILE)
	$expected = Invoke-Program $Git $refresh -Environment $copy `
		-ExpectedExit 1
	$stat = Invoke-Program $Git $debug -Environment $copy
	if ([Convert]::ToBase64String($old.Stdout) -ceq
		[Convert]::ToBase64String($stat.Stdout)) {
		throw 'Official Git did not refresh the fixture'
	}
	$trace = "$sandbox/refresh.jsonl"
	$before = Get-PortableStats
	$actual = Invoke-Program $portable $refresh -ExpectedExit 1 -Environment @{ GIT_TRACE2_EVENT = $trace }
	$after = Get-PortableStats
	Assert-ProgramEqual $actual $expected 'update-index --refresh'
	$events = Get-Content -LiteralPath $trace | ConvertFrom-Json
	$commands = @($events | Where-Object { $_.event -eq 'cmd_name' -and $_.name -eq 'update-index' })
	if ($commands.Count -ne 1) { throw "Expected one Git refresh, got $($commands.Count)" }
	$writes = @($events | Where-Object {
		$_.sid -eq $commands[0].sid -and $_.event -eq 'data' -and $_.key -eq 'write/cache_nr'
	})
	if ($before.pid -ne $after.pid -or $after.writerChecks -ne $before.writerChecks + 1 -or
		$writes.Count -ne 1 -or [int]$writes[0].value -ne $before.indexEntries -or
		[IO.File]::Exists($lock)) {
		throw 'Expected one native refresh and index write with no remaining lock'
	}
	Assert-ProgramEqual (Invoke-Program $Git $debug) $stat 'stat'
	Assert-ProgramEqual (Invoke-Program $Git $stage) $staged 'OIDs'
}

function Assert-Locks {
	$short = @{ FASTGIT_LOCK_TIMEOUT_MS = '400' }
	$bounded = @{ FASTGIT_LOCK_TIMEOUT_MS = '20000' }
	$add = @('add', '--', 'pending.bin')
	[IO.File]::WriteAllBytes("$repo/pending.bin", $binary)
	$writer = [IO.File]::Open($lock, 'CreateNew', 'Write',
		[IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
	try {
		$writer.Write($binary, 0, $binary.Length)
		$writer.Flush()
		$blocked = Invoke-Program $portable $add -Environment $short `
			-ExpectedExit 75
		if ($blocked.Stdout.Length -or !$blocked.Stderr.Length) {
			throw 'Expected a timeout diagnostic only on stderr'
		}
		$null = Invoke-Program $portable $add -Environment $bounded `
			-OnStarted {
			param($pending)
			Assert-Git $readOnly $short
			Assert-Git $editor ($short + $noLocks)
			Assert-Git $stage $short
			if ($pending.WaitForExit(1200)) {
				throw 'add ignored a live writer'
			}
			$writer.Dispose()
			[IO.File]::Delete($lock)
		}
	} finally {
		$writer.Dispose()
	}
	$blob = Invoke-Program $Git @('cat-file', 'blob', ':pending.bin')
	if ([Convert]::ToBase64String($blob.Stdout) -cne
		[Convert]::ToBase64String($binary)) {
		throw 'add failed to stage the expected bytes'
	}

	# Optional status locks never wait for or recover another writer's lock.
	[IO.File]::WriteAllBytes($lock, $binary)
	$hash = (Get-FileHash -LiteralPath $index).Hash
	$modified = [IO.File]::GetLastWriteTimeUtc($index)
	$expected = Invoke-Program $Git $status
	foreach ($program in $portable, "$Root/bin/git.exe") {
		$result = Invoke-Program $program $status -Environment $short -TimeoutMs 5000
		Assert-ProgramEqual $result $expected "optional status lock via $program"
		if ((Get-FileHash -LiteralPath $index).Hash -ne $hash -or
			[IO.File]::GetLastWriteTimeUtc($index) -ne $modified -or
			[Convert]::ToBase64String([IO.File]::ReadAllBytes($lock)) -cne
			[Convert]::ToBase64String($binary)) {
			throw "Status changed the index or stale lock via $program"
		}
	}
	# Queue two explicit writers through the launchers. Only one may
	# recover the abandoned lock and neither should change the staged blob.
	$staged = Invoke-Program $Git $stage
	$first = Invoke-Program $portable $add -Environment $bounded -OnStarted {
		$second = Invoke-Program "$Root/bin/git.exe" $add -Environment $bounded
		if ($second.Stdout.Length -or $second.Stderr.Length) { throw 'Unexpected bin/git add output' }
	}
	if ($first.Stdout.Length -or $first.Stderr.Length) { throw 'Unexpected cmd/git add output' }
	Assert-ProgramEqual (Invoke-Program $Git $stage) $staged 'concurrent add'
	$backups = [IO.Directory]::GetFiles("$repo/.git",
		'index.fastgit-stale-*.bak')
	if ([IO.File]::Exists($lock) -or $backups.Length -ne 1) {
		throw 'Expected one backup of the abandoned lock'
	}
	$saved = [IO.File]::ReadAllBytes($backups[0])
	if ([Convert]::ToBase64String($saved) -cne
		[Convert]::ToBase64String($binary)) {
		throw 'Backup did not preserve the original lock'
	}
}

$sandbox = New-TestSandbox
$repo = "$sandbox/portable `u{6d4b}`u{8bd5}"
$index = "$repo/.git/index"
$lock = "$index.lock"
try {
	[void][IO.Directory]::CreateDirectory("$repo/dir")
	[IO.File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
	[IO.File]::WriteAllBytes("$repo/raw.bin", $binary)
	foreach ($file in 'clean.txt', 'tracked.txt', 'dir/a b.txt') {
		[IO.File]::WriteAllText("$repo/$file", 'base')
	}
	# Exercise a multithreaded preload and a large native ls-files output.
	for ($i = 0; $i -lt 4096; $i++) {
		[IO.File]::WriteAllText("$repo/dir/file-$i.txt", 'shared')
	}
	$files = [IO.Directory]::EnumerateFiles($repo, '*', 'AllDirectories')
	foreach ($file in $files) {
		[IO.File]::SetLastWriteTimeUtc($file, $stamp)
	}
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main')
	foreach ($key in 'filemode', 'autocrlf', 'fsmonitor', 'lockFilePid') {
		$null = Invoke-Program $Git @('config', "core.$key", 'false')
	}
	$null = Invoke-Program $Git @('add', '-A')
	$null = Invoke-Program $Git @('-c', 'user.name=Test',
		'-c', 'user.email=a@test.invalid', 'commit', '-qm', 'base')

	$build = @('version', '--build-options')
	$version = Invoke-Program $portable $build
	$official = Invoke-Program $Git $build
	$utf8 = [Text.Encoding]::UTF8
	$marker = '(?m)^feature: worktree-accelerator\r?$'
	if ($utf8.GetString($version.Stdout) -notmatch $marker -or
		$utf8.GetString($official.Stdout) -match $marker) {
		throw 'Expected native FastGit and an official reference'
	}
	$internal = 'FastGit ' + [IO.File]::ReadAllText(
		"$PSScriptRoot/../VERSION").Trim()
	$baseVersion = (Invoke-Program $Git @('--version')).Stdout
	$expectedVersion = $utf8.GetString($baseVersion).TrimEnd() +
		" ($internal)"
	foreach ($command in '--version', 'version') {
		$actual = Invoke-Program $portable @($command)
		$line = $utf8.GetString($actual.Stdout).TrimEnd()
		if ($actual.Stderr.Length -or $line -cne $expectedVersion) {
			throw "Unexpected $command output"
		}
	}
	$reported = Invoke-Program $portable @('fastgit', 'version')
	if ($utf8.GetString($reported.Stdout).TrimEnd() -cne $internal -or
		($utf8.GetString($version.Stdout) -split '\r?\n')[0] -cne
			$expectedVersion) {
		throw 'Inconsistent build versions'
	}
	& "$PSScriptRoot/UpdateGuide.ps1" -Root $Root
	if ((Get-PortableStats status).running) { throw 'Unexpected daemon' }
	Assert-MergeHelper
	foreach ($value in '1', '0') {
		$bypass = @{
			FASTGIT_BYPASS = $value
			FASTGIT_LOCK_TIMEOUT_MS = '400'
		}
		Assert-Git $status $bypass
		Assert-Git $stage $bypass
		if (!$SkipLock) {
			[IO.File]::WriteAllBytes($lock, $binary)
			try {
				Assert-Git $status $bypass
				Assert-Git @('add', '--', 'clean.txt') $bypass `
					-ExpectedExit 128
			} finally {
				[IO.File]::Delete($lock)
			}
		}
		if ((Get-PortableStats).running) {
			throw "FASTGIT_BYPASS=$value started the daemon"
		}
	}

	Invoke-MonitoredTrial {
		Assert-Hot $readOnly
		Assert-CachedStatus
	}
	$started = Get-PortableStats
	$self = Get-Stats
	$processName = (Get-Process -Id $started.pid).ProcessName
	if (!$self.running -or $started.pid -ne $self.pid -or
		$processName -ne 'fastgit-daemon' -or
		$started.git -ne $portable -or !$started.watching -or $started.indexEntries -ne 4101 -or
		$started.directoryPublishes -lt 1 -or $started.directoryHits -lt 1 -or
		($started.journal -and ($started.cleanEntries -ne $started.indexEntries -or
			$started.trackedPublishes -lt 1 -or $started.trackedHits -lt 1))) {
		$details = $started | ConvertTo-Json -Compress
		throw "Wrong daemon or missing worktree data. $details"
	}
	Assert-Git $readOnly @{ FASTGIT_BYPASS = 'debug' }
	$bypassed = Get-PortableStats
	if ($started.hits -ne $bypassed.hits -or
		$started.misses -ne $bypassed.misses) {
		throw 'Bypassed query reached the warm daemon'
	}
	$before = $started
	foreach ($attempt in 0, 1) {
		Assert-Hot $stage
		Assert-Hot $codex $noLocks
		# Keep the same directory. Real rule edits follow below.
		[IO.Directory]::SetLastWriteTimeUtc("$repo/.git/info",
			$stamp.AddSeconds($attempt))
		foreach ($value in 'false', 'true', 'keep') {
			$flags = '-c', 'core.fsmonitor=false',
				'-c', 'core.fscache=true',
				'-c', "core.untrackedCache=$value"
			Assert-Hot ($flags + $readOnly)
		}
		$after = Get-PortableStats
		if ($after.baselineStarts -eq $before.baselineStarts -and
			$after.indexHits -gt $before.indexHits -and
			$after.directoryHits -gt $before.directoryHits -and
			(!$before.journal -or ($after.trackedHits -gt $before.trackedHits -and
				$after.trackedMisses -eq $before.trackedMisses))) { break }
		if ($attempt -or !(Test-ReadReset $before $after -DeferredDelete)) {
			$stats = @($before, $after) | ConvertTo-Json -Compress
			throw "Formatting rescanned a clean tree. $stats"
		}
		# Rebuild the independent stat and directory views after a gap.
		Write-Host "Rebuilding after $($after.lastGap)"
		$clear = 'fastgit', 'cache', 'invalidate'
		$null = Invoke-Program $portable $clear
		Assert-Hot $readOnly
		$before = Get-PortableStats
	}
	Assert-Git @('help')
	Assert-Git @('status', '-h')
	Assert-Git @('status', '--unknown-fastgit-option') -ExpectedExit 129
	Assert-Git @('hash-object', '--stdin') -StdinBytes $binary
	Assert-Git @('cat-file', 'blob', 'HEAD:raw.bin')
	Assert-Git @('rev-parse', '--sq-quote', '', 'a "b"', 'two words\')

	[IO.File]::WriteAllText("$repo/tracked.txt", 'edit')
	[IO.File]::SetLastWriteTimeUtc("$repo/tracked.txt",
		$stamp.AddMinutes(1))
	Assert-Git $readOnly
	$null = Invoke-Program $Git @('add', '--', 'tracked.txt')
	Assert-Git $stage
	[IO.File]::WriteAllText("$repo/tracked.txt", 'unstaged')
	[IO.File]::Delete("$repo/dir/a b.txt")
	[IO.File]::WriteAllText("$repo/dir/new `u{4e2d}.txt", 'new')
	[IO.File]::WriteAllText("$repo/dir/ignore.tmp", 'ignore')
	Assert-Git $readOnly
	Assert-Git $editor
	Assert-Hot $editor $noLocks
	$exclude = "$repo/.git/info/exclude"
	$oldRules = [IO.File]::ReadAllBytes($exclude)
	[IO.File]::AppendAllText($exclude, "`ndir/new *`n")
	Assert-Git $readOnly
	[IO.File]::WriteAllBytes($exclude, $oldRules)
	Assert-Git $readOnly
	Assert-Git @('-c', 'alias.quick=status --short', 'quick')
	Assert-Git @('-C', 'dir', 'status', '--short', '--', '.')
	Assert-Git $stage -Directory "$repo/dir"
	Assert-Git @('diff', '--quiet') -ExpectedExit 1

	# Implicit --no-index depends on data outside the watched tree.
	$external = @('--no-optional-locks', 'diff', '--quiet', '--',
		'clean.txt', '../outside.txt')
	[IO.File]::WriteAllText("$sandbox/outside.txt", 'base')
	Assert-Git $external
	[IO.File]::WriteAllText("$sandbox/outside.txt", 'changed')
	Assert-Git $external -ExpectedExit 1
	$external[-2] = '-'
	Assert-Git $external -StdinBytes ($utf8.GetBytes('changed'))
	Assert-Git $external -StdinBytes $binary -ExpectedExit 1

	# A clean file with a new stat lets a mistaken optional write show up.
	[IO.File]::SetLastWriteTimeUtc("$repo/clean.txt", $stamp.AddMinutes(2))
	$hash = (Get-FileHash -LiteralPath $index).Hash
	$modified = [IO.File]::GetLastWriteTimeUtc($index)
	Assert-Hot $readOnly
	Assert-Hot $editor $noLocks
	Assert-Hot $codex $noLocks
	Assert-Git (@('-c', 'status.showUntrackedFiles=no') + $codex) $noLocks
	if ((Get-FileHash -LiteralPath $index).Hash -ne $hash -or
		[IO.File]::GetLastWriteTimeUtc($index) -ne $modified) {
		throw 'Read-only status modified the index'
	}
	Assert-Refresh
	Assert-Abbreviations
	if ($SkipLock) { Write-Host 'Skipped index.lock checks.' }
	else { Assert-Locks }
	$stats = Get-PortableStats status
	if (!$stats.running -or $stats.pid -ne $started.pid) {
		throw 'Daemon restarted during portable checks'
	}
	# Observation must never claim a daemon already used by a client.
	$report = "$sandbox/observe.json"
	$observe = '-NoProfile', '-File', "$PSScriptRoot/../benchmarks/Observe.ps1",
		'-Repository', $repo, '-Exe', $portable, '-ReferenceGit', $Git,
		'-Iterations', '2', '-IntervalSeconds', '0', '-CheckEvery', '2',
		'-Output', $report
	$null = Invoke-Program "$PSHOME/pwsh.exe" $observe -ExpectedExit 1
	if ([IO.File]::Exists($report) -or (Get-PortableStats).pid -ne $started.pid) {
		throw 'Observation took over an existing daemon'
	}
	$null = Invoke-Program $portable @('fastgit', 'stop')
	if ((Get-PortableStats status).running -or (Get-Stats).running) {
		throw 'git fastgit stop did not stop the daemon'
	}
	$null = Invoke-Program "$PSHOME/pwsh.exe" $observe
	$observed = [IO.File]::ReadAllText($report) | ConvertFrom-Json
	if (!$observed.ok -or !$observed.stopped -or (Get-PortableStats).running -or
		$observed.counts.matched -ne 1 -or $observed.counts.observed -ne 1) {
		throw 'Expected one unpaired sample and one verified status'
	}
	Write-Host "Portable passed. $comparisons checks, $($stats.hits) hits."
} finally {
	# Stop through the independent manager even if the Git entry failed.
	if ([IO.Directory]::Exists("$repo/.git")) {
		$null = Invoke-Program $Exe @('self', 'stop')
		if ((Get-Stats).running) { throw "Daemon active in $repo" }
	}
	Remove-TestSandbox @("$sandbox/merge-helper")
}
