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
$client = "$Root/ucrt64/bin/git.exe"
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
$utf8 = [Text.Encoding]::UTF8
$bounded = @{ FASTGIT_LOCK_TIMEOUT_MS = '100' }

function Get-IndexState {
	# A sparse-checkout writer can change configuration before it locks.
	$state = foreach ($name in 'index', 'config', 'config.worktree',
		'info/sparse-checkout') {
		$file = "$admin/$name"
		if ([File]::Exists($file)) {
			$name
			[Convert]::ToBase64String([File]::ReadAllBytes($file))
		}
	}
	$state -join ' '
}

function Assert-Blocked([string[]]$Command) {
	$result = Invoke-Program $client $Command -Environment $bounded `
		-ExpectedExit 75 -TimeoutMs 5000
	if ($result.Stdout.Length -or $utf8.GetString($result.Stderr) -cnotmatch
		'^fastgit: timed out waiting for .+index\.lock after \d+ ms\.') {
		throw "Unexpected timeout response for $Command"
	}
	if ((Get-IndexState) -cne $before -or ![File]::Exists($lock)) {
		throw "Index, lock or sparse configuration changed during $Command"
	}
}

function Assert-Native([string[]]$Command, [int]$Code = 0,
	[byte[]]$Bytes = @(), [hashtable]$Files = @{}, [hashtable]$EnvVars = $bounded) {
	$results = foreach ($program in $Git, $client) {
		foreach ($file in $Files.Keys) {
			if ([File]::Exists("$repo/$file")) { [File]::Delete("$repo/$file") }
		}
		Invoke-Program $program $Command -StdinBytes $Bytes `
			-Environment $EnvVars -ExpectedExit $Code -TimeoutMs 5000
		foreach ($file in $Files.Keys) {
			if ([File]::ReadAllText("$repo/$file") -cne $Files[$file]) {
				throw "Wrong checkout of $file by $program $Command"
			}
		}
	}
	Assert-ProgramEqual $results[1] $results[0] "$Command"
	if ((Get-IndexState) -cne $before -or ![File]::Exists($lock)) {
		throw "Read changed index, lock or sparse configuration for $Command"
	}
}

$sandbox = New-TestSandbox
$repo = "$sandbox/work tree"
$admin = "$repo/.git"
$index = "$admin/index"
$lock = "$index.lock"
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main')
	foreach ($dir in 'keep', 'drop') { [void][Directory]::CreateDirectory("$repo/$dir") }
	$names = 'entry', '-u', '--index', 'keep/a', 'drop/b'
	foreach ($name in $names) { [File]::WriteAllText("$repo/$name", $name) }
	$null = Invoke-Program $Git (@('add', '--') + $names)
	$seed = '-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm', 'base'
	$null = Invoke-Program $Git $seed

	# Prepare the previous writer's index with a changed blob and an
	# unrelated addition. Both must survive checkout-index's stat update.
	$other = @{ GIT_INDEX_FILE = "$sandbox/pending" }
	[File]::Copy($index, $other.GIT_INDEX_FILE)
	[File]::WriteAllText("$repo/entry", 'published')
	[File]::WriteAllText("$repo/extra", 'unrelated')
	$null = Invoke-Program $Git @('add', '--', 'entry', 'extra') -Environment $other
	$command = 'checkout-index', '-fuz', '--stdin'
	$bytes = $utf8.GetBytes("entry`0")
	[File]::Delete("$repo/entry")
	$want = Invoke-Program $Git $command -StdinBytes $bytes -Environment $other
	$listing = 'ls-files', '--stage', '-z'
	$expected = Invoke-Program $Git $listing -Environment $other
	$current = Invoke-Program $Git $listing
	$warm = Get-HotReadStats {
		Assert-ProgramEqual (Invoke-Program $client $listing) $current 'initial index'
		Get-Stats
	}
	[File]::Copy($other.GIT_INDEX_FILE, $lock)
	$gate = [File]::Open($lock, 'Open', 'Write', 'ReadWrite, Delete')
	try {
		$before = Get-IndexState
		Assert-Native @('checkout-index', '-fu', '--no-index', '--', 'entry') `
			-Files @{ entry = 'entry' }
		Assert-Native @('checkout-index', '-f', '--', '-u', '--index') `
			-Files @{ '-u' = '-u'; '--index' = '--index' }
		Assert-Native @('checkout-index', '-u', '--prefix=copy/', '--', 'entry') `
			-Files @{ 'copy/entry' = 'entry' }
		Assert-Native @('checkout-index', '--prefix', '-u', '--', 'entry') `
			-Files @{ '-uentry' = 'entry' }
		Assert-Native @('checkout-index', '-u', '--temp', '--', 'missing') 1
		Assert-Native @('checkout-index', '-u', '--stage=all', '--', 'entry')
		Assert-Native @('checkout-index', '-u', '--stage=all', '--no-temp') 128
		Assert-Native $command 128 $bytes -EnvVars @{ FASTGIT_LOCK_TIMEOUT_MS = '0' }
		Assert-Native $command 128 $bytes -EnvVars @{ FASTGIT_BYPASS = '1' }
		Assert-Native @('stash', 'list')
		# A forwarded status still participates in optional-lock waits.
		Assert-Blocked @('status', '--verbose')
		Assert-Native @('--no-optional-locks', 'status', '--verbose')
		[File]::WriteAllText("$repo/entry", 'unstaged content')
		# A nested command inherits Git's setup environment. Never wait
		# for a lock that could be held by its own parent.
		Assert-Native @('stash', 'create') 128 -EnvVars @{
			GIT_PREFIX = 'keep/'
			FASTGIT_LOCK_TIMEOUT_MS = '100'
		}
		Assert-Native @('merge-ours', '--', 'HEAD', 'HEAD')
		Assert-Native @('merge-recursive', '--', 'HEAD') 129
		foreach ($strategy in 'merge-recursive', 'merge-recursive-ours',
			'merge-recursive-theirs', 'merge-subtree') {
			Assert-Blocked @($strategy, '--', 'HEAD', 'HEAD')
		}
		Assert-Blocked @('checkout-index', '--ind', '-f', '--', 'entry')
		Assert-Blocked @('checkout-index', '--prefix=', '--index', '--', 'entry')
		Assert-Blocked @('write-tree')
		Assert-Blocked @('stash', 'create')
		Assert-Blocked @('sparse-checkout', 'set', '--cone', 'keep')

		$got = Invoke-Program $client $command -StdinBytes $bytes -OnStarted {
			param($writer)
			Wait-IndexClient $writer
			if ((Get-Stats).writerChecks -ne $warm.writerChecks) {
				throw 'A reader or blocked writer requested hints before acquiring the lock'
			}
			if ([File]::ReadAllText("$repo/entry") -cne 'unstaged content') {
				throw 'Checkout modified a file before acquiring the lock'
			}
			$gate.Dispose()
			[File]::Move($lock, $index, $true)
		}
	} finally {
		$gate.Dispose()
	}
	Assert-ProgramEqual $got $want "$command"
	$after = Get-Stats
	if (!$after.running -or $after.pid -ne $warm.pid -or
		$after.writerChecks -ne $warm.writerChecks + 1) {
		throw 'Expected one daemon check after acquiring the checkout-index lock'
	}
	Assert-ProgramEqual (Invoke-Program $Git $listing) $expected 'published index'
	Assert-ProgramEqual (Invoke-Program $client $listing) $expected 'refreshed listing'
	if ([File]::ReadAllText("$repo/entry") -cne 'published' -or [File]::Exists($lock)) {
		throw 'Checkout used an old index or leaked its lock'
	}

	$null = Invoke-Program $Git @('sparse-checkout', 'set', '--cone', 'keep')
	$gate = [File]::Open($lock, 'CreateNew', 'Write', 'ReadWrite, Delete')
	try {
		$before = Get-IndexState
		Assert-Native @('sparse-checkout', 'list')
		Assert-Native @('sparse-checkout', 'check-rules', '-z') `
			-Bytes $utf8.GetBytes("keep/a`0drop/b`0")
		Assert-Blocked @('sparse-checkout', 'init')
		Assert-Blocked @('sparse-checkout', 'add', 'drop')
		Assert-Blocked @('sparse-checkout', 'reapply')
		Assert-Blocked @('sparse-checkout', 'disable')
		if ([File]::Exists("$repo/drop/b") -or ![File]::Exists("$repo/keep/a")) {
			throw 'A blocked sparse-checkout changed the worktree'
		}
	} finally {
		$gate.Dispose()
	}
	Write-Host 'Portable writer mode tests passed.'
} finally {
	Remove-TestSandbox @($repo)
}
