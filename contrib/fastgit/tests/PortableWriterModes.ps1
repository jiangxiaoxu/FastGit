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

function Assert-Blocked([string[]]$Command, [byte[]]$Bytes = @()) {
	$result = Invoke-Program $client $Command -Environment $bounded -StdinBytes $Bytes `
		-ExpectedExit 75 -TimeoutMs 5000
	if ($result.Stdout.Length -or $utf8.GetString($result.Stderr) -cnotmatch
		'^fastgit: timed out waiting for .+index\.lock after \d+ ms\.') {
		throw "Unexpected timeout response for $Command"
	}
	if ((Get-IndexState) -cne $before -or ![File]::Exists($lock)) {
		throw "Index, lock or sparse configuration changed during $Command"
	}
}

function New-Patch([string]$Name) {
	$lines = "diff --git a/$Name b/$Name", 'new file mode 100644',
		'--- /dev/null', "+++ b/$Name", '@@ -0,0 +1 @@', "+$Name", ''
	return ,$utf8.GetBytes($lines -join [char]10)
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
	$identity = '-c', 'user.name=Test', '-c', 'user.email=a@test.invalid'
	$null = Invoke-Program $Git ($identity + @('commit', '-qm', 'base'))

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

		# Git decides whether to update the index after parsing the patch.
		$patch = New-Patch 'patched'
		$broken = $utf8.GetBytes("--- a/entry`n+++ b/entry`n@@ -1 +1 @@`n-entry`n")
		Assert-Native @('apply', '--check', '--index', '--allow-empty')
		Assert-Native @('apply', '--index', '--allow-empty')
		Assert-Native @('apply', '--index') 128
		Assert-Native @('apply', '--cached') 128 $broken
		Assert-Native @('apply', '--check', '--index') -Bytes $patch
		Assert-Native @('apply', '--numstat', '-') -Bytes $patch
		Assert-Native @('apply', '--numstat', '--cached', '-') -Bytes $patch
		Assert-Native @('-C', $sandbox, 'apply', '--index') 128 $patch -EnvVars @{
			GIT_CEILING_DIRECTORIES = [Directory]::GetParent($sandbox).FullName
		}
		Assert-Native @('apply', '--index') 128 $patch -EnvVars @{ FASTGIT_BYPASS = '1' }
		Assert-Native @('apply', '--index') 128 $patch -EnvVars @{
			GIT_PREFIX = 'keep/'
			FASTGIT_LOCK_TIMEOUT_MS = '100'
		}
		foreach ($mode in '--index', '--cached', '-3', '-N', '--intent-to-add') {
			Assert-Blocked @('apply', $mode) $patch
		}
		Assert-Blocked @('apply', '--index', '--numstat', '--apply') $patch
		if ([File]::Exists("$repo/patched")) { throw 'Blocked apply changed the worktree' }

		# Only a real writer should wait. Let Git parse options and report
		# invalid interactive requests before a busy lock can mask them.
		[File]::WriteAllText("$repo/-n", "drop/b`n")
		Assert-Blocked @('add', '--pathspec-from-file', '-n')
		Assert-Blocked @('rm', '--pathspec-from-file', '-n')
		[File]::Delete("$repo/-n")
		[File]::WriteAllText("$repo/--dry-run", "drop/b`n")
		Assert-Blocked @('restore', '--pathspec-from-file', '--dry-run')
		[File]::Delete("$repo/--dry-run")
		Assert-Native @('checkout', '-h')
		Assert-Blocked @('mv', '--', 'keep/a', 'moved')
		Assert-Native @('stage', '-n', '--', 'entry') 128
		Assert-Native @('rm', '--dry-run', '--', 'drop/b') 128
		Assert-Native @('mv', '-n', '--', 'keep/a', 'moved') 128
		if (![File]::Exists("$repo/drop/b") -or ![File]::Exists("$repo/keep/a") -or
			[File]::Exists("$repo/moved")) {
			throw 'A blocked rm or mv changed the worktree'
		}
		Assert-Native @('add', '-h')
		Assert-Blocked @('add', '--interactive')
		Assert-Native @('add', '--interactive', '--pathspec-from-file=-n') 128
		Assert-Blocked ($identity + @('commit', '-am', '-h'))
		Assert-Native ($identity + @('commit', '--dry-run')) 128
		Assert-Native @('stash', 'list')
		Assert-Native @('update-index', '--show-index-v')
		Assert-Native @('rebase', '--show-current-patch') 128
		Assert-Native ($identity + @('am', '--show-current-patch=diff')) 128
		# Status only tries the optional lock. An explicit refresh must wait.
		Assert-Native @('status', '--verbose')
		Assert-Native @('status', '--porcelain=v2', '-z', '-uall')
		Assert-Native @('--no-optional-locks', 'status', '--verbose')
		Assert-Blocked @('update-index', '--refresh')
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

	# One lock and one hint request cover both patch inputs.
	foreach ($mode in '--index', '--intent-to-add') {
		$name = "patched$mode"
		$patch = New-Patch $name
		[File]::WriteAllBytes("$sandbox/next.patch", (New-Patch "$name-next"))
		$apply = 'apply', $mode, '-', "$sandbox/next.patch"
		$want = Invoke-Program $Git $apply -StdinBytes $patch -Environment $other
		$expected = Invoke-Program $Git $listing -Environment $other
		[File]::Delete("$repo/$name")
		[File]::Delete("$repo/$name-next")
		$gate = [File]::Open($lock, 'CreateNew', 'Write', 'ReadWrite, Delete')
		try {
			$before = Get-IndexState
			Assert-Native $apply 128 $patch -EnvVars @{ FASTGIT_LOCK_TIMEOUT_MS = '0' }
			$checks = (Get-Stats).writerChecks
			$got = Invoke-Program $client $apply -StdinBytes $patch -OnStarted {
				param($writer)
				Wait-IndexClient $writer
				$gate.Dispose()
				[File]::Delete($lock)
			}
		} finally {
			$gate.Dispose()
		}
		Assert-ProgramEqual $got $want "$apply"
		Assert-ProgramEqual (Invoke-Program $Git $listing) $expected "$apply index"
		if ([File]::ReadAllText("$repo/$name") -cne "$name`n" -or
			[File]::ReadAllText("$repo/$name-next") -cne "$name-next`n" -or
			[File]::Exists($lock) -or (Get-Stats).writerChecks -ne $checks + 1) {
			throw "Expected one writer check and a completed $apply"
		}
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
