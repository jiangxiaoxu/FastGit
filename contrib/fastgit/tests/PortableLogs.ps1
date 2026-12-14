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

	# The small repository does not trigger a directory scan. Supply
	# a scan, a separate recovery and a native client event instead.
	[File]::WriteAllLines($file, [string[]]@(
		('{"command":"status","context":"shared","treeMs":25.5,"forwarded":1,"gaps":1,' +
			'"gap":"USN missing parent","gapDetail":"delete history incomplete"}')
		'{"command":"status","kind":"recovery","context":"shared","recoveredDeletes":4}'
		'{"command":"status","kind":"native","elapsedMs":80,"nativeMs":50}'
	))
	$full = Invoke-Program $client $query $repo $common
	$self = Invoke-Program $Exe @('self', 'report', '--json') $repo $common
	Assert-ProgramEqual $full $self 'offline report'
	$report = $utf8.GetString($full.Stdout) | ConvertFrom-Json
	$text = Read-Logs @()
	if ($full.Stderr.Length -or $report.loggedEvents -ne 3 -or
		$report.statusScans -ne 1 -or $report.forwardedScansWithGap -ne 1 -or
		$report.forwardedTreeMs -ne 25.5 -or $report.loggedRecoveredDeletes -ne 4 -or
		$report.reasons.reason -notcontains 'delete history incomplete' -or
		!$text.Contains('USN missing parent (delete history incomplete)') -or
		!$text.Contains('recoveredDeletes=4')) {
		throw 'Incorrect status scan report'
	}
	$tail = Invoke-Program $client ($query + '--limit', '1') $repo $common
	$last = $utf8.GetString($tail.Stdout) | ConvertFrom-Json
	if ($tail.Stderr.Length -or $last.loggedEvents -ne 1 -or
		!$last.atLimit -or $last.statusScans -ne 0 -or $last.loggedRecoveredDeletes -ne 0 -or
		(Read-Events).Count -ne 3 -or (Read-Service).running) {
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
	$got = Invoke-Program $client $status $Tree $Settings
	$want = Invoke-Program $Git $status $Tree $Settings
	Assert-ProgramEqual $got $want 'logged status'
	if ($Tree -eq $repo) {
		$shown = $utf8.GetString($want.Stdout).Contains($private)
		if ($shown -eq $Settings.ContainsKey('GIT_CONFIG_GLOBAL')) {
			throw 'Unexpected untracked paths in reference status'
		}
	}
}

function Assert-Differences {
	# A cached diff still returns 1 when it finds changes.
	foreach ($flag in '--quiet', '--exit-code') {
		$cmd = '--no-optional-locks', 'diff', $flag
		# Full patches stay native. Request a cacheable path list.
		if ($flag -eq '--exit-code') { $cmd += '--name-only' }
		$cmd += '--', $tracked
		$want = Invoke-Program $Git $cmd $repo $common -ExpectedExit 1
		$null = Get-HotReadStats {
			$got = Invoke-Program $client $cmd $repo $common `
				-ExpectedExit 1
			Assert-ProgramEqual $got $want "diff $flag"
			Read-Service
		}
	}

	# Refresh writes the clean file's stat but reports the dirty file.
	$cmd = 'update-index', '--refresh'
	$copy = $common + @{ GIT_INDEX_FILE = "$sandbox/reference.index" }
	[File]::Copy("$repo/.git/index", $copy.GIT_INDEX_FILE)
	$want = Invoke-Program $Git $cmd $repo $copy -ExpectedExit 1
	$before = Read-Service
	$got = Invoke-Program $client $cmd $repo $common -ExpectedExit 1
	$after = Read-Service
	Assert-ProgramEqual $got $want 'update-index --refresh'
	if ($before.pid -ne $after.pid -or
		$before.forwarded -ne $after.forwarded -or
		$after.indexWrites -ne $before.indexWrites + 1) {
		throw 'Expected a daemon refresh despite the dirty path'
	}
}

function Assert-LockEvent {
	$lock = "$repo/.git/index.lock"
	$gate = [File]::Open($lock, 'CreateNew', 'Write', 'None')
	try {
		$wait = $common + @{ FASTGIT_LOCK_TIMEOUT_MS = '100' }
		$add = 'add', '--', $private
		$result = Invoke-Program $client $add $repo $wait `
			-ExpectedExit 75
		$errorText = $utf8.GetString($result.Stderr)
		$pattern = '^fastgit: timed out waiting for .+index\.lock ' +
			'after \d+ ms\. No index changes were made\.\r?\n\z'
		if ($result.Stdout.Length -or $errorText -cnotmatch $pattern) {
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
try {
	[void][Directory]::CreateDirectory($local)
	[void][Directory]::CreateDirectory($repo)
	$init = 'init', '-q', '-b', 'main'
	$null = Invoke-Program $Git $init $repo $common
	[File]::WriteAllText("$repo/base", 'seed')
	[File]::WriteAllText("$repo/$tracked", 'private-old')
	# Keep both entries outside the racy timestamp window.
	$stamp = [DateTime]::UnixEpoch.AddYears(50)
	[File]::SetLastWriteTimeUtc("$repo/base", $stamp)
	[File]::SetLastWriteTimeUtc("$repo/$tracked", $stamp)
	$add = 'add', '--', 'base', $tracked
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

	$null = Get-HotReadStats {
		$script:prior = (Read-Events).Count
		Assert-Status
		Read-Service
	}
	$events = Read-Events
	$first = $events | Where-Object kind -eq baseline |
		Select-Object -First 1
	if (!$first -or $first.command -ne 'status' -or
		$first.baselineStarts -lt 1) {
		throw 'Missing cold status baseline'
	}
	if ([DriveInfo]::new($repo).DriveType -eq [DriveType]::Fixed -and
		($first.watchBufferBytes -ne 16MB -or
		 (Read-Service).watchBufferBytes -ne 16MB)) {
		throw 'A small local worktree should have a 16 MiB watch'
	}
	# A warm hit can still be slow or recover a delayed USN delete.
	foreach ($row in ($events | Select-Object -Skip $prior)) {
		if ($row.kind -eq 'recovery' -and $row.command -eq 'status' -and
			$row.context -in 'shared', 'original' -and $row.elapsedMs -lt 500 -and
			$row.recoveredDeletes -gt 0 -and !$row.gaps -and !$row.forwarded -and
			!$row.fullScans) { continue }
		if ($row.kind -notin 'slow', 'client' -or
			$row.elapsedMs -lt 500) {
			throw 'Ordinary cache hits should not emit events'
		}
	}

	# This client must hide the untracked path and use native Git.
	$config = "$sandbox/private-config"
	[File]::WriteAllText($config, "[status]`nshowUntrackedFiles = no`n")
	Assert-Status ($common + @{ GIT_CONFIG_GLOBAL = $config })
	$events = Read-Events
	$fallback = $events | Where-Object kind -eq fallback |
		Select-Object -Last 1
	$native = $events | Where-Object kind -eq native | Select-Object -Last 1
	if (!$fallback -or !$native -or $fallback.command -ne 'status' -or
		$native.command -ne 'status' -or
		$fallback.context -ne 'incompatible' -or
		$fallback.reason -ne 'Git environment changed' -or
		$fallback.clientPid -ne $native.pid -or
		$native.nativeMs -lt 0) {
		throw 'Expected a correlated fallback and native status'
	}
	Assert-Differences
	Assert-LockEvent

	Assert-Status $common $linked
	Stop-Services
	$keep = Read-Logs @('--json') $linked
	$json = Read-Logs @('--json')
	$summary = Read-Logs @()
	$read = 'self', 'logs', '--json'
	$self = Invoke-Program $Exe $read $repo $common
	if ($self.Stderr.Length -or
		$utf8.GetString($self.Stdout).TrimEnd() -cne $json -or
		!$summary.Contains('index lock timeout')) {
		throw 'Expected readable local logs through both entry points'
	}
	$text = [File]::ReadAllText($file) + $summary + $json + $keep
	$mode = [StringComparison]::OrdinalIgnoreCase
	foreach ($value in [Path]::GetFileName($sandbox), $private, $tracked,
		'private-old', 'private-new-content',
		$common.TEST_LOG_VALUE, 'private-config') {
		if ($text.Contains($value, $mode)) {
			throw 'A private value leaked to the logs'
		}
	}
	# Slow requests and scans remain useful even on normal differences.
	$events = Read-Events @('--limit', '1000')
	$errors = $events | Where-Object {
		$_.command -in 'diff', 'update-index' -and
			($_.kind -eq 'error' -or $_.reason -eq 'command failed')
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
