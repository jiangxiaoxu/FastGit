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
$manage = 'self'
if ([Path]::GetFileName($client) -eq 'git.exe') {
	$manage = 'fastgit'
	$root = Split-Path (Split-Path $client)
	$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
	if (!$Git) { $Git = $client }
}
if (!$Git) {
	$Git = (Get-Command git.exe -CommandType Application |
		Select-Object -First 1).Source
}
$Git = (Get-Item -LiteralPath $Git).FullName
$owner = @{ FG_SUBMODULE_CALLER = 'owner'; GIT_NO_LAZY_FETCH = '1' }
$other = @{ FG_SUBMODULE_CALLER = 'other'; GIT_NO_LAZY_FETCH = '1' }
$status = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
$branch = '-c', 'core.fsmonitor=false', '--no-optional-locks', 'status',
	'--porcelain=v2', '--branch', '--no-ahead-behind', '--ignore-submodules=dirty'
$long = '--no-optional-locks', 'status', '--long'
$others = 'ls-files', '--others', '--exclude-standard', '-z'
$stage = 'ls-files', '--stage', '-z'
$sandbox = New-TestSandbox
$repo = "$sandbox/super project"
$link = "$repo/deps/empty"
$prepared = "$sandbox/prepared"
$store = "$sandbox/external gitdir"
$log = "$sandbox/filter.log"

function Invoke-Reference([string[]]$Command, [hashtable]$Caller = $owner) {
	$settings = $Caller + @{ FASTGIT_BYPASS = '1' }
	Invoke-Program $Git $Command $repo $settings
}

function Read-Status([string[]]$Command, [hashtable]$Caller = $owner) {
	$index = "$repo/.git/index"
	$before = [Convert]::ToBase64String([File]::ReadAllBytes($index))
	$actual = Invoke-Program $client $Command $repo $Caller -ExpectedExit -1
	$expected = Invoke-Reference $Command $Caller
	Assert-ProgramEqual $actual $expected "$Command"
	if ($before -cne [Convert]::ToBase64String([File]::ReadAllBytes($index))) {
		throw "Read changed the index on $Command"
	}
	Get-Stats
}

function Set-Warm([string[]]$Command) {
	$null = Get-HotReadStats { Read-Status $Command }
}

function Assert-Route([string[]]$Command, [switch]$Forward) {
	$before = Get-Stats
	$after = Read-Status $Command $other
	$hit = [int](!$Forward)
	if ($after.pid -ne $before.pid -or
		$after.forwarded -ne $before.forwarded + [int]$Forward.IsPresent -or
		$after.hits -ne $before.hits + $hit -or
		$after.sharedReads -ne $before.sharedReads + $hit -or
		$after.misses -ne $before.misses -or
		$after.gitCalls -ne $before.gitCalls -or
		$after.fullScans -ne $before.fullScans -or
		$after.baselineStarts -ne $before.baselineStarts -or
		$after.indexWrites -ne $before.indexWrites) {
		$data = @($before, $after) | ConvertTo-Json -Compress
		throw "Unexpected route for $Command (forward=$Forward). $data"
	}
}

function Assert-Refused([string[]]$Options, [string]$Reason = 'original environment') {
	$before = Get-Stats
	$r = Invoke-Program $client (@($manage) + $Options) $repo $other -ExpectedExit 1
	$after = Get-Stats
	if ([Text.Encoding]::UTF8.GetString($r.Stderr) -notmatch $Reason -or
		$after.gitCalls -ne $before.gitCalls -or $after.baselineStarts -ne $before.baselineStarts -or
		!$after.watching -or $after.pid -ne $before.pid) {
		throw "Unexpected management work or result for $Options"
	}
}

try {
	[void][Directory]::CreateDirectory($link)
	$null = Invoke-Reference @('init', '-q', '-b', 'main', '--object-format=sha1',
		'--separate-git-dir', $store, $prepared)
	$commit = '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
		'commit', '-qm', 'base'
	[File]::WriteAllText("$prepared/tracked", 'other')
	$null = Invoke-Reference @('-C', $prepared, 'add', '--', 'tracked')
	$null = Invoke-Reference (@('-C', $prepared) + $commit)
	$head = Invoke-Reference @('-C', $prepared, 'rev-parse', 'HEAD')
	$oid = [Text.Encoding]::UTF8.GetString($head.Stdout).Trim()
	$null = Invoke-Reference @('init', '-q', '-b', 'main', '--object-format=sha1')
	[File]::WriteAllLines("$repo/.gitmodules", [string[]]@(
		'[submodule "example"]', 'path = deps/empty', 'url = ./unused'))
	$null = Invoke-Reference @('add', '--', '.gitmodules')
	$null = Invoke-Reference @('update-index', '--add', '--cacheinfo',
		"160000,$oid,deps/empty")
	$null = Invoke-Reference $commit
	[File]::WriteAllText("$repo/loose file", 'untracked')

	# An index alone cannot authorize a cold status or a new layout.
	Set-Warm $stage
	Assert-Route $status -Forward
	Assert-Route $others -Forward
	Set-Warm $status
	Assert-Route $status
	Assert-Route $stage
	Assert-Route @('--no-optional-locks', 'status', '--porcelain=v1', '-uall')
	Assert-Route $branch -Forward
	Set-Warm $branch
	Assert-Route $branch
	Set-Warm $long
	Assert-Route $long
	Assert-Route ($status + @('--', 'deps/empty')) -Forward

	# A preexisting result cannot survive a new name, a nonempty
	# boundary or replacement of the empty directory by another one.
	[File]::WriteAllText("$repo/more", 'more')
	Assert-Route $status -Forward
	Set-Warm $status
	Assert-Route $status
	[File]::WriteAllText("$link/unknown", 'unknown')
	Assert-Route $status -Forward
	Set-Warm $status
	[File]::Delete("$link/unknown")
	Assert-Route $status -Forward
	Set-Warm $status
	[Directory]::Move($link, "$sandbox/retired")
	[void][Directory]::CreateDirectory($link)
	Assert-Route $status -Forward
	Set-Warm $status
	Assert-Route $status

	$null = Invoke-Reference @('config', 'status.submoduleSummary', 'true')
	Set-Warm $long
	Assert-Route $long -Forward
	$null = Invoke-Reference @('config', '--unset', 'status.submoduleSummary')

	# A pure index can still be shared. Once status exists, the pending
	# edit would make even a listing reconcile the worktree via Git.
	$null = Invoke-Reference @('config', 'remote.local.promisor', 'true')
	Set-Warm $stage
	Assert-Route $stage
	Set-Warm $status
	[File]::WriteAllText("$repo/pending", 'new')
	Assert-Route $stage -Forward
	Assert-Refused @('doctor')
	Assert-Refused @('index', 'verify')
	Assert-Refused @('index', 'inspect')
	$null = Invoke-Reference @('config', '--unset', 'remote.local.promisor')
	$null = Invoke-Reference @('config', 'filter.unused.clean', 'cat')
	Set-Warm $status
	[File]::WriteAllText("$repo/another", 'new')
	Assert-Refused @('doctor') 'filter environment changed'
	Assert-Refused @('cache', 'rebuild') 'filter environment changed'
	$null = Invoke-Reference @('config', '--unset', 'filter.unused.clean')

	# Neither an optional nor an explicit index refresh may consume
	# a read-only proof. Run each writer once in the temporary checkout.
	foreach ($writer in $status[1..4], @('update-index', '-q', '--refresh')) {
		Set-Warm $status
		$before = Get-Stats
		$r = Invoke-Program $client $writer $repo $other
		$after = Get-Stats
		if ($after.forwarded -ne $before.forwarded + 1 -or
			$after.hits -ne $before.hits -or $after.gitCalls -ne $before.gitCalls -or
			$after.indexWrites -ne $before.indexWrites) {
			throw "Unexpected daemon work for $writer"
		}
		if ($writer[0] -eq 'status') {
			Assert-ProgramEqual $r (Invoke-Reference $status $other) "$writer"
		} elseif ($r.Stdout.Length -or $r.Stderr.Length) {
			throw 'Unexpected refresh output'
		}
	}
	Set-Warm $status
	Assert-Route $status

	# This submodule's clean filter is invisible to the superproject.
	# It marks the caller and produces different status in each environment.
	$clean = 'cat >/dev/null && printf "%s\n" "$FG_SUBMODULE_CALLER" >>"$HOME/filter.log" && printf %s "$FG_SUBMODULE_CALLER"'
	$null = Invoke-Reference @('-C', $prepared, 'config', 'filter.probe.clean', $clean)
	[File]::WriteAllText("$store/info/attributes", 'tracked filter=probe')
	[File]::WriteAllText("$prepared/tracked", 'edits')
	[File]::SetLastWriteTimeUtc("$prepared/tracked", [DateTime]::UtcNow.AddHours(-1))
	[Directory]::Delete($link)
	[Directory]::Move($prepared, $link)
	Assert-Route $status -Forward
	$dirty = Invoke-Reference $status
	$clean = Invoke-Reference $status $other
	if ([Convert]::ToBase64String($dirty.Stdout) -ceq [Convert]::ToBase64String($clean.Stdout)) {
		throw 'Expected the two native submodule results to differ'
	}
	Set-Warm $status
	[File]::WriteAllText($log, '')
	Assert-Route $status -Forward
	Assert-Route $others -Forward
	Assert-Route @('--no-optional-locks', 'diff', '--name-only') -Forward
	foreach ($op in @('verify'), @('check', '--', 'deps/empty'),
		@('index', 'plan'), @('cache', 'rebuild')) {
		Assert-Refused $op
	}
	$seen = [File]::ReadAllLines($log)
	if (!$seen.Length -or ($seen -cne 'other')) {
		throw "Unexpected nested filter environment: $seen"
	}
	Write-Host 'Submodule cache sharing and native fallback passed.'
} finally {
	Remove-TestSandbox @($link, $repo)
}
