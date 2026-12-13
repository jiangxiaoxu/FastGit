#requires -Version 7.2
using namespace System.IO

param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$git = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if (![File]::Exists($Exe)) { throw "Missing daemon at $Exe" }
$bypass = @{ FASTGIT_BYPASS = '1' }
$scan = '-c', 'core.fsmonitor=false'
$query = '--no-optional-locks', 'status', '--porcelain=v2', '-z'
$utf8 = [Text.Encoding]::UTF8

function Get-NativeText([string[]]$Arguments) {
	$result = Invoke-Program $git $Arguments -Environment $bypass
	$utf8.GetString($result.Stdout)
}

function Initialize-FrozenIndex {
	# A preceding writer can invalidate every FSMonitor bit.
	foreach ($pass in 1, 2) {
		if (Get-NativeText @('status', '--short')) {
			throw 'Expected a clean tree before priming FSMonitor'
		}
	}
}

function Get-HotStatus([string[]]$Command, $Reference) {
	Assert-ProgramEqual (Invoke-Program $git $Command) $Reference "$Command"
	$first = Get-Stats
	Assert-ProgramEqual (Invoke-Program $git $Command) $Reference "$Command"
	$hot = Get-Stats
	if (!$hot.running -or !$hot.watching -or $hot.pid -ne $first.pid -or
		$hot.hits -le $first.hits) {
		throw "No hot snapshot for $Command"
	}
	$hot
}

function Assert-HotChanges([string]$Expected) {
	if (Get-NativeText $query) {
		throw "Frozen FSMonitor did not hide $Expected"
	}
	$want = Invoke-Program $git ($scan + $query) -Environment $bypass
	$records = $utf8.GetString($want.Stdout) -split "`0"
	$changes = foreach ($line in $records) {
		if (!$line) { continue }
		$fields = $line -split ' ', 9
		"$($fields[1]) $($fields[8])"
	}
	if (($changes -join ', ') -cne $Expected) {
		throw "Expected $Expected from uncached Git, got $changes"
	}
	Get-HotStatus $query $want
}

function Assert-Writer($Before, [string]$Action, [switch]$Prefetch) {
	$timer = [Diagnostics.Stopwatch]::StartNew()
	do {
		$after = Get-Stats
		if (!$after.running -or $after.pid -ne $Before.pid -or
			$after.writerChecks -le $Before.writerChecks) {
			throw "$Action did not consult the hot daemon"
		}
		if (!$Prefetch -or
			$after.indexPrefetches -gt $Before.indexPrefetches) {
			return
		}
		if ($after.overflows -gt $Before.overflows) {
			Write-Host "$Action saw a gap: $($after.lastGap)"
			return
		}
		Start-Sleep -Milliseconds 50
	} while ($timer.Elapsed.TotalSeconds -lt 5)
	throw "No index prefetch after $Action"
}

function Assert-Rejected([string[]]$Command, $Before) {
	$got = Invoke-Program $git $Command -ExpectedExit 1
	Assert-Writer $Before "$Command"
	$want = Invoke-Program $git ($scan + $Command) -Environment $bypass `
		-ExpectedExit 1
	Assert-ProgramEqual $got $want "$Command"
	if (!$utf8.GetString($got.Stderr).Contains('conflict') -or
		[File]::ReadAllText("$repo/conflict") -cne 'local edit' -or
		(Get-NativeText @('branch', '--show-current')) -cne "main`n" -or
		(Get-NativeText @('rev-parse', 'HEAD')) -cne $base) {
		throw "$Command did not protect the local edit and HEAD"
	}
}

$sandbox = New-TestSandbox
$repo = "$sandbox/writer hints"
$add = 'add', '-u'
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $git @('init', '-q', '-b', 'main')
	$null = Invoke-Program $git @('config', 'user.name', 'Test')
	$null = Invoke-Program $git @('config', 'user.email', 'a@test.invalid')
	$files = 'conflict', 'edit', 'gone', 'keep', 'late file', 'tracked',
		'only-exact'
	$old = [DateTime]::UtcNow.AddMinutes(-10)
	foreach ($name in $files) {
		[File]::WriteAllText("$repo/$name", 'base')
		[File]::SetLastWriteTimeUtc("$repo/$name", $old)
	}
	$null = Invoke-Program $git (@('add', '--') + $files)
	$null = Invoke-Program $git @('commit', '-qm', 'base')
	if ((Get-Stats).running) { throw 'Cold writers started a daemon' }

	$null = Invoke-Program $git @('fastgit', 'start')
	$null = Invoke-Program $git @('switch', '-qc', 'other')
	[File]::WriteAllText("$repo/conflict", 'other branch')
	$null = Invoke-Program $git @('commit', '-qam', 'other')
	$null = Invoke-Program $git @('switch', '-q', 'main')
	[File]::SetLastWriteTimeUtc("$repo/conflict", $old)
	$idle = Get-Stats
	if (!$idle.running -or $idle.watching -or $idle.generation -or
		$idle.gitCalls -or $idle.indexPath) {
		throw 'Writers activated the idle daemon'
	}

	# Only return a V2 token. Prime FSMN on the clean tree.
	$hook = '#!/bin/sh', '[ "$1" = "2" ] || exit 1', "printf 'frozen\0'", ''
	[void][Directory]::CreateDirectory("$repo/.git/hooks")
	[File]::WriteAllText("$repo/.git/hooks/frozen", ($hook -join "`n"))
	$null = Invoke-Program $git @('config', 'core.fsmonitor',
		'.git/hooks/frozen')
	$null = Invoke-Program $git @('config', 'core.fsmonitorHookVersion',
		'2')
	Initialize-FrozenIndex

	# Warm only the exact output cache before the first writer.
	$plain = '--no-optional-locks', 'status'
	[File]::WriteAllText("$repo/only-exact", 'plain edit')
	$want = Invoke-Program $git ($scan + $plain) -Environment $bypass
	if ((Get-NativeText $plain).Contains('only-exact') -or
		!$utf8.GetString($want.Stdout).Contains('only-exact')) {
		throw 'Expected only uncached Git to see the plain status edit'
	}
	$before = Get-HotStatus $plain $want
	$null = Invoke-Program $git $add
	Assert-Writer $before 'add -u after plain status'
	$blob = Get-NativeText @('cat-file', 'blob', ':only-exact')
	if ($blob -cne 'plain edit') { throw 'Plain status lost the edit' }
	$null = Invoke-Program $git @('checkout', 'HEAD', '--', 'only-exact')
	Initialize-FrozenIndex

	# The target is still a fast-forward from main.
	$base = Get-NativeText @('rev-parse', 'HEAD')
	[File]::WriteAllText("$repo/conflict", 'local edit')
	foreach ($verb in 'checkout', 'switch', 'merge') {
		$before = Assert-HotChanges '.M conflict'
		$command = @($verb)
		if ($verb -eq 'merge') { $command += '--ff-only' }
		Assert-Rejected ($command + 'other') $before
	}

	# Both status and the hook now hide the edit. Consume the external
	# index change so it cannot force a blanket invalidation on checkout.
	foreach ($flag in '--assume-unchanged', '--fsmonitor-valid') {
		$null = Get-NativeText @('update-index', $flag, 'conflict')
	}
	foreach ($verb in 'checkout', 'switch') {
		$before = Assert-HotChanges ''
		foreach ($flag in '-v', '-f') {
			$list = 'ls-files', $flag, '--', 'conflict'
			if ((Get-NativeText $list) -cne "h conflict`n") {
				throw "Expected lowercase $flag tag"
			}
		}
		Assert-Rejected @($verb, 'other') $before
	}
	foreach ($flag in '--no-assume-unchanged', '--fsmonitor-valid') {
		$null = Get-NativeText @('update-index', $flag, 'conflict')
	}
	$null = Assert-HotChanges '.M conflict'
	$null = Invoke-Program $git @('checkout', '-q', '--force', 'other')
	if ([File]::ReadAllText("$repo/conflict") -cne 'other branch' -or
		(Get-NativeText @('branch', '--show-current')) -cne "other`n") {
		throw 'Forced checkout failed to replace the local edit'
	}
	$null = Invoke-Program $git @('switch', '-q', 'main')
	Initialize-FrozenIndex

	[File]::WriteAllText("$repo/edit", 'staged')
	[File]::Delete("$repo/gone")
	[File]::WriteAllText("$repo/keep", 'temporary')
	$before = Assert-HotChanges '.M edit, .D gone, .M keep'
	[File]::WriteAllText("$repo/keep", 'base')
	# Use a second index to exercise Git with and without the stale bits.
	$ref = $bypass + @{ GIT_INDEX_FILE = "$sandbox/reference.index" }
	[File]::Copy("$repo/.git/index", $ref.GIT_INDEX_FILE)
	$null = Invoke-Program $git $add -Environment $ref
	$diff = 'diff', '--cached', '--name-only'
	if ((Invoke-Program $git $diff -Environment $ref).Stdout.Length) {
		throw 'Native add -u did not reproduce the false clean result'
	}
	$want = Invoke-Program $git ($scan + $add) -Environment $ref
	Assert-ProgramEqual (Invoke-Program $git $add) $want 'add -u'
	Assert-Writer $before 'add -u' -Prefetch
	$stage = 'ls-files', '--stage', '-z'
	$want = Invoke-Program $git $stage -Environment $ref
	$got = Invoke-Program $git $stage -Environment $bypass
	Assert-ProgramEqual $got $want 'staged entries after add -u'
	if ((Get-NativeText $diff) -cne "edit`ngone`n" -or
		(Get-NativeText @('cat-file', 'blob', ':edit')) -cne 'staged') {
		throw 'Expected only the edit and deletion in the index'
	}
	$null = Invoke-Program $git @('commit', '-qm', 'staged')

	$late = 'ls-files', '-f', '--', 'late file'
	if ((Get-NativeText $late) -cne "h late file`n") {
		throw 'Expected the pending edit to start FSMonitor-clean'
	}
	[File]::WriteAllText("$repo/tracked", 'known edit')
	$before = Assert-HotChanges '.M tracked'
	# No status between this edit and the writer.
	[File]::WriteAllText("$repo/late file", 'last minute')
	$null = Invoke-Program $git @('commit', '-a', '-qm', 'updated')
	Assert-Writer $before 'commit -a'
	if ((Get-NativeText @('cat-file', 'blob', 'HEAD:tracked')) -cne
		'known edit' -or
		(Get-NativeText @('cat-file', 'blob', 'HEAD:late file')) -cne
		'last minute') {
		throw 'commit -a lost a known or pending edit'
	}

	# An unrelated Git process can replace just the index. No edit
	# notification arrives when it puts old "clean" FSMN bits back.
	Initialize-FrozenIndex
	$path = "$repo/.git/index"
	$previous = "$sandbox/old.index"
	[File]::Copy($path, $previous)
	[File]::WriteAllText("$repo/edit", 'replacement')
	$null = Get-NativeText ($scan + $add)
	$want = Invoke-Program $git ($scan + $query) -Environment $bypass
	if (!$utf8.GetString($want.Stdout).StartsWith('1 M. ')) {
		throw 'Expected only a staged change'
	}
	$before = Get-HotStatus $query $want
	[File]::Move($previous, $path, $true)
	if (Get-NativeText $query) { throw 'Old FSMN bits were not stale' }
	$null = Invoke-Program $git $add
	Assert-Writer $before 'add -u after external index replacement'
	if ((Get-NativeText @('cat-file', 'blob', ':edit')) -cne
		'replacement') {
		throw 'External index replacement hid a worktree change'
	}

	Write-Host 'Portable writer checks passed with frozen FSMonitor.'
} finally {
	Remove-TestSandbox @($repo)
}
