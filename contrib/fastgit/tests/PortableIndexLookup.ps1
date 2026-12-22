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
$client = "$Root/cmd/git.exe"
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
$utf8 = [Text.Encoding]::UTF8
$listing = 'ls-files', '--stage', '-z'

function Assert-Query([string[]]$Command, [switch]$Hit, [switch]$NoIndex,
	[int]$Code = 0, [hashtable]$EnvVars = @{}, [byte[]]$Bytes = @()) {
	$before = Get-Stats
	$state = Get-IndexState
	$options = @{ StdinBytes = $Bytes; ExpectedExit = $Code }
	$want = Invoke-Program $Git $Command -Environment $EnvVars @options
	$trace = "$sandbox/lookup.jsonl".Replace('\', '/')
	[File]::WriteAllText($trace, '')
	$got = Invoke-Program $client $Command @options `
		-Environment ($EnvVars + @{ GIT_TRACE2_EVENT = $trace })
	Assert-ProgramEqual $got $want "$format $Command"
	if ((Get-IndexState) -cne $state) { throw "$Command modified the index" }

	# A hit replaces only the index load. The builtin must still run
	# exactly once, including when Git diagnoses a missing stage or path.
	$events = Get-Content -LiteralPath $trace | ConvertFrom-Json
	$builtins = @($events | Where-Object event -eq 'cmd_name')
	$data = @($events | Where-Object event -eq 'data' | Where-Object category -eq 'index')
	$reads = @($data | Where-Object key -eq 'read/cache_nr')
	if ($builtins.Count -ne 1 -or $Command -cnotcontains $builtins[0].name -or
		$reads.Count -ne [int](!$Hit -and !$NoIndex) -or
		($data | Where-Object key -eq 'write/cache_nr')) {
		throw "Unexpected native execution for $format $Command (hit=$Hit, reads=$($reads.Count), options=$($EnvVars.Keys))"
	}
	$after = Get-Stats
	if (!$before.running) {
		if ($after.running -or $Hit) { throw "Cold $Command started a daemon" }
		return
	}
	if (!$after.running -or $after.pid -ne $before.pid -or
		$after.indexHits -ne $before.indexHits + [int]$Hit.IsPresent -or
		$after.writerChecks -ne $before.writerChecks -or
		$after.trackedPublishes -ne $before.trackedPublishes -or
		$after.directoryPublishes -ne $before.directoryPublishes -or
		$after.baselineStarts -ne $before.baselineStarts) {
		$stats = @($before, $after) | ConvertTo-Json -Compress
		throw "Unexpected lookup counters for $format $Command (hit=$Hit). $stats"
	}
}

function Initialize-Listing {
	$want = Invoke-Program $Git $listing
	$hot = Get-HotReadStats {
		Assert-ProgramEqual (Invoke-Program $client $listing) $want "$format listing"
		Get-Stats
	}
	if ($hot.indexEntries -ne 5 -or !$hot.indexHits) {
		throw 'Expected two regular entries and three conflict stages in the hot index'
	}
}

function Get-IndexState {
	$ticks = [File]::GetLastWriteTimeUtc($index).Ticks
	"$ticks " + [Convert]::ToBase64String([File]::ReadAllBytes($index))
}

function Test-Lookup([string]$format) {
	$repo = "$sandbox/work tree $format"
	$index = "$repo/.git/index"
	[void][Directory]::CreateDirectory("$repo/dir")
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main',
		"--object-format=$format")
	[File]::WriteAllBytes("$repo/entry", [byte[]](0, 13, 10, 27, 128, 255))
	[File]::WriteAllText("$repo/dir/file 甲", 'alternate')
	# Keep one independently certifiable entry after editing the other.
	# A racy index could otherwise schedule a new baseline mid-test.
	foreach ($name in 'entry', 'dir/file 甲') {
		[File]::SetLastWriteTimeUtc("$repo/$name", [DateTime]::UnixEpoch.AddYears(50))
	}
	$null = Invoke-Program $Git @('add', '--', 'entry', 'dir')
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c',
		'user.email=example@test.invalid', 'commit', '-qm', 'base')
	$ids = foreach ($path in 'entry', 'dir/file 甲') {
		$utf8.GetString((Invoke-Program $Git @('rev-parse', ":$path")).Stdout).Trim()
	}
	$stages = "100644 $($ids[0]) 1`tclash`n" +
		"100755 $($ids[1]) 2`tclash`n" +
		"120000 $($ids[0]) 3`tclash`n"
	$skip = "index.skipHash=$($format -eq 'sha256')"
	$null = Invoke-Program $Git @('-c', $skip, 'update-index',
		'--index-version=4', '--index-info') -StdinBytes $utf8.GetBytes($stages)
	$original = Get-IndexState

	Assert-Query @('show', ':entry')
	$null = Invoke-Program $client @('fastgit', 'start')
	Assert-Query @('cat-file', '-p', ':entry')
	if ((Get-Stats).watching) { throw 'A lookup activated the idle daemon' }
	Initialize-Listing
	Assert-Query @('show', ':entry') -Hit
	Assert-Query @('rev-parse', '--verify', '--end-of-options', ':0:entry') -Hit
	Assert-Query @('rev-parse', '--short=9', ':entry') -Hit
	Assert-Query @('rev-parse', '--verify', ':1:clash') -Hit
	Assert-Query @('show', '--no-textconv', ':2:clash') -Hit
	Assert-Query @('cat-file', 'blob', ':3:clash') -Hit
	foreach ($option in '-p', '-s', '-t', '-e') {
		Assert-Query @('cat-file', $option, ':2:clash') -Hit
	}
	Assert-Query @('-C', 'dir', 'show', ':./file 甲') -Hit
	Assert-Query @('-C', 'dir', 'cat-file', 'blob', ':../entry') -Hit
	Assert-Query @('-C', 'dir', 'rev-parse', '--verify', ':./file 甲') -Hit

	# Misses, ranges, commit searches and multi-object commands keep
	# native diagnostics and one consistent index snapshot.
	Assert-Query @('cat-file', '-t', ':clash') -Code 128
	Assert-Query @('cat-file', '-t', ':4:clash') -Code 128
	Assert-Query @('cat-file', '-t', ':Entry') -Code 128
	Assert-Query @('rev-parse', '--verify', '-q', ':missing') -Code 1
	Assert-Query @('rev-parse', 'HEAD') -NoIndex
	Assert-Query @('rev-parse', ':/base') -NoIndex
	Assert-Query @('rev-parse', ':entry', ':1:clash')
	Assert-Query @('show', ':entry', ':2:clash')
	Assert-Query @('show', '--textconv', ':entry')
	Assert-Query @('cat-file', '--batch') `
		-Bytes $utf8.GetBytes(":entry`n:2:clash`n:missing`n")
	Assert-Query @('-c', 'core.fsmonitor=false', 'show', ':entry') -Hit
	Assert-Query @('-c', 'core.useBuiltinFSMonitor=false', 'show', ':entry')
	Assert-Query @('show', ':entry') -EnvVars @{ LOOKUP_TEST = 'changed' } -Hit
	Assert-Query @('show', ':entry') -EnvVars @{ FASTGIT_BYPASS = '1' }
	Assert-Query @('show', ':entry') -EnvVars @{ GIT_DIR = "$repo/.git" }
	Assert-Query @('show', ':entry') -EnvVars @{ GIT_INDEX_FILE = $index }

	# An alternate index has a different staged object for the same name.
	$alternate = @{ GIT_INDEX_FILE = "$sandbox/$format.other" }
	[File]::Copy($index, $alternate.GIT_INDEX_FILE)
	$null = Invoke-Program $client @('-c', $skip, 'update-index',
		'--cacheinfo', "100755,$($ids[1]),entry") -Environment $alternate
	Assert-Query @('cat-file', 'blob', ':entry') -EnvVars $alternate
	Assert-Query @('cat-file', 'blob', ':entry') -Hit
	if ((Get-IndexState) -cne $original) { throw 'A lookup modified the index' }

	# An in-flight edit belongs to the next status. An index replacement
	# must force this lookup to use Git until a new listing is validated.
	$status = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uno'
	Assert-ProgramEqual (Invoke-Program $client $status) `
		(Invoke-Program $Git $status) 'before worktree edit'
	$null = Get-Stats -Wait
	[File]::WriteAllText("$repo/entry", 'unstaged')
	Assert-Query @('cat-file', '-p', ':entry') -Hit
	Assert-ProgramEqual (Invoke-Program $client $status) `
		(Invoke-Program $Git $status) 'pending worktree edit'
	# The replacement must follow any background work triggered by the
	# previous query, or that work could already have read the new index.
	$null = Get-Stats -Wait
	[File]::SetLastWriteTimeUtc($alternate.GIT_INDEX_FILE,
		[File]::GetLastWriteTimeUtc($index))
	[File]::Move($alternate.GIT_INDEX_FILE, $index, $true)
	Assert-Query @('show', ':entry')
	Initialize-Listing
	Assert-Query @('show', ':entry') -Hit

	# Reading an index can run a configured FSMonitor hook.
	$hook = '#!/bin/sh', 'printf x >>"$HOME/monitor.log"', 'printf "fresh\0"', ''
	[void][Directory]::CreateDirectory("$repo/.git/hooks")
	[File]::WriteAllText("$repo/.git/hooks/monitor", ($hook -join "`n"))
	$null = Invoke-Program $Git @('config', 'core.fsmonitor', '.git/hooks/monitor')
	$null = Invoke-Program $Git @('config', 'core.fsmonitorHookVersion', '2')
	Initialize-Listing
	[File]::WriteAllText("$sandbox/monitor.log", '')
	Assert-Query @('cat-file', '-p', ':entry')
	if ([File]::ReadAllText("$sandbox/monitor.log") -cne 'xx') {
		throw 'Expected one FSMonitor call from each Git'
	}
}

$sandbox = New-TestSandbox
try {
	Test-Lookup 'sha1'
	Test-Lookup 'sha256'
	Write-Host 'Portable index lookup tests passed.'
} finally {
	Remove-TestSandbox @("$sandbox/work tree sha1", "$sandbox/work tree sha256")
}
