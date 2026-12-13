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
$portable = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
$utf8 = [Text.Encoding]::UTF8
$backups = 'index.fastgit-stale-*.bak'

function Assert-Blob([string]$TreePath, [string]$Value,
	[string]$Worktree = $repo, [hashtable]$Context = @{}) {
	$read = 'cat-file', 'blob', $TreePath
	$blob = Invoke-Program $Git $read $Worktree $Context
	if ($utf8.GetString($blob.Stdout) -cne $Value) {
		throw "Wrong $TreePath in $Worktree, expected '$Value'"
	}
}

function Assert-IndependentRecovery([string]$Label) {
	$marker = [byte[]](0, 255, 65, 10, 13, 0, 128)
	$existing = [Directory]::GetFiles("$other/.git", $backups)
	$path = "$other/.git/index.lock"
	[File]::WriteAllBytes($path, $marker)
	[File]::WriteAllText("$other/sub/file.txt", "unrelated $Label")
	$bounded = @{ FASTGIT_LOCK_TIMEOUT_MS = '8000' }
	$add = 'add', '--', 'file.txt'
	$result = Invoke-Program $portable $add "$other/sub" $bounded `
		-TimeoutMs 9000
	if ($result.Stdout.Length -or $result.Stderr.Length) {
		throw 'Unexpected output from add after recovery'
	}
	Assert-Blob ':sub/file.txt' "unrelated $Label" $other
	$saved = @([Directory]::GetFiles("$other/.git", $backups) |
		Where-Object { $_ -notin $existing })
	if ([File]::Exists($path) -or $saved.Length -ne 1 -or
		[Convert]::ToBase64String([File]::ReadAllBytes($saved[0])) -cne
		[Convert]::ToBase64String($marker)) {
		throw 'Expected one byte-exact backup in the other repository'
	}
}

function Test-HeldCommit([string]$Client, [string]$Label,
	[string]$Target = $repo, [switch]$Recover, [switch]$Crash,
	[Diagnostics.Process]$EarlierWaiter, [switch]$Bypass, [switch]$Nested) {
	$parse = 'rev-parse', '--path-format=absolute', '--git-path', 'index'
	$resolved = Invoke-Program $Git $parse $Target
	$index = $utf8.GetString($resolved.Stdout).Trim()
	$dir = [Path]::GetDirectoryName($index)
	if ($Nested) {
		# Model a hook still updating its parent's pending index.
		[File]::Copy($index, "$index.lock")
		$index = "$index.lock"
		$outer = (Get-FileHash -LiteralPath $index).Hash
	}
	$lock = "$index.lock"
	$context = @{}
	if ($Target -ne $repo -or $Nested) { $context.GIT_INDEX_FILE = $index }
	if ($Bypass) { $context.FASTGIT_BYPASS = '1' }
	[File]::Delete("$repo/.git/hook-active")
	[File]::Delete("$repo/.git/hook-release")
	[File]::WriteAllText("$repo/tracked.txt", $Label)

	# The launcher starts in the other repo. The real Git changes
	# directory and may also use a different worktree's index.
	$cmd = '-C', $repo, '-c', 'core.lockfilePid=false',
		'commit', '-qam', $Label
	$expected = if ($Crash) { -1 } else { 0 }
	$result = Invoke-Program $Client $cmd $other $context `
		-ExpectedExit $expected -OnStarted {
		param($commit)
		try {
			$timer = [Diagnostics.Stopwatch]::StartNew()
			while (![File]::Exists("$repo/.git/hook-active")) {
				if ($commit.WaitForExit(50) -or
					$timer.ElapsedMilliseconds -gt 10000) {
					throw "Hook not ready for $Label"
				}
			}
			if ([File]::Exists("$index~pid.lock")) {
				throw "Unexpected PID file for $Label"
			}
			# Verify the hook left a closed, replaceable lock.
			[File]::Open($lock, 'Open', 'Read', 'None').Dispose()
			$before = (Get-FileHash -LiteralPath $lock).Hash
			$pending = @{ GIT_INDEX_FILE = $lock }
			Assert-Blob ':tracked.txt' $Label $repo $pending
			Assert-Blob ':hook.txt' "hook $Label" $repo $pending
			if ($Crash) {
				# Only this test's blocked commit and hook.
				$commit.Kill($true)
				return
			}
			if ($Recover) { Assert-IndependentRecovery $Label }
			if ($EarlierWaiter) {
				if (!$EarlierWaiter.WaitForExit(8500)) {
					throw 'New Git blocked prior recovery'
				}
				$code = $EarlierWaiter.ExitCode
				if ($code) { throw "Waiter exited $code" }
			}

			# Wait past the stable-file observation period.
			$wait = 'fastgit', 'lock', 'wait'
			$limit = @{ FASTGIT_LOCK_TIMEOUT_MS = '3000' }
			$timer.Restart()
			$check = Invoke-Program $portable $wait $Target $limit `
				-ExpectedExit 75
			if ($timer.ElapsedMilliseconds -lt 3000 -or
				$check.Stdout.Length -or
				!$check.Stderr.Length) {
				throw "Invalid lock timeout for $Label"
			}
			$after = (Get-FileHash -LiteralPath $lock).Hash
			if ($Nested -and
				(Get-FileHash -LiteralPath $index).Hash -cne $outer) {
				throw "Lost the parent index for $Label"
			}
			if ($commit.HasExited -or $after -cne $before -or
				[Directory]::GetFiles($dir, $backups).Length) {
				throw "Lost the active lock for $Label"
			}
		} finally {
			[File]::WriteAllText("$repo/.git/hook-release", '')
			# Let the blocked child release its working directory if
			# an assertion above failed.
			[void]$commit.WaitForExit(5000)
		}
	}
	if ($Crash) {
		if (!$result.ExitCode -or ![File]::Exists($lock)) {
			throw 'Expected an abandoned index after forced exit'
		}
		$hash = (Get-FileHash -LiteralPath $lock).Hash
		$limit = @{ FASTGIT_LOCK_TIMEOUT_MS = '8000' }
		$wait = 'fastgit', 'lock', 'wait'
		$null = Invoke-Program $portable $wait $Target $limit
		$saved = [Directory]::GetFiles($dir, $backups)
		if ($saved.Length -ne 1 -or [File]::Exists($lock) -or
			(Get-FileHash -LiteralPath $saved[0]).Hash -cne $hash) {
			throw 'Crash recovery did not preserve the candidate'
		}
		return
	}
	Assert-Blob 'HEAD:tracked.txt' $Label
	Assert-Blob 'HEAD:hook.txt' "hook $Label"
	Assert-Blob ':tracked.txt' $Label $Target $context
	Assert-Blob ':hook.txt' "hook $Label" $Target $context
	if ([File]::Exists($lock)) { throw "$Label left a lock" }
	if ($Nested) { [File]::Delete($index) }
}

$sandbox = New-TestSandbox
$repo = "$sandbox/held commit"
$other = "$sandbox/other repo"
$linked = "$sandbox/alternate index"
try {
	foreach ($path in $repo, $other) {
		[void][Directory]::CreateDirectory($path)
		$null = Invoke-Program $Git @('init', '-q', '-b', 'main') $path
	}
	$build = 'version', '--build-options'
	$feature = '(?m)^feature: worktree-accelerator\r?$'
	$candidate = Invoke-Program $portable $build
	$stock = Invoke-Program $Git $build
	if ($utf8.GetString($candidate.Stdout) -notmatch $feature -or
		$utf8.GetString($stock.Stdout) -match $feature) {
		throw 'Expected native FastGit and an official reference'
	}
	[void][Directory]::CreateDirectory("$other/sub")
	$null = Invoke-Program $Git @('config', 'user.name', 'Test')
	$null = Invoke-Program $Git @('config', 'user.email', 'a@test.invalid')
	[File]::WriteAllText("$repo/tracked.txt", 'base')
	$null = Invoke-Program $Git @('add', '--', 'tracked.txt')
	$null = Invoke-Program $Git @('commit', '-qm', 'base')

	# Replace index.lock via the hook's GIT_INDEX_FILE before waiting.
	$hook = @'
#!/bin/sh
set -e
printf 'hook %s' "$(cat tracked.txt)" >hook.txt
git add -- hook.txt
: >.git/hook-active
i=0
while test ! -f .git/hook-release; do
	i=$((i + 1))
	test "$i" -lt 300 || exit 1
	sleep 0.1
done
'@
	[void][Directory]::CreateDirectory("$repo/.git/hooks")
	[File]::WriteAllText("$repo/.git/hooks/pre-commit",
		$hook.Replace("`r", '') + "`n")
	# An older Git client can keep a cat-file reader open indefinitely.
	$start = [Diagnostics.ProcessStartInfo]::new($Git)
	$start.WorkingDirectory = $repo
	$start.UseShellExecute = $false
	$start.CreateNoWindow = $true
	$start.RedirectStandardInput = $true
	$start.RedirectStandardOutput = $true
	foreach ($key in @($start.Environment.Keys)) {
		if ($key -match '^(FAST)?GIT_') {
			[void]$start.Environment.Remove($key)
		}
	}
	$start.Environment['HOME'] = $sandbox
	$start.Environment['XDG_CONFIG_HOME'] = $sandbox
	$start.Environment['GIT_CONFIG_GLOBAL'] = "$sandbox/empty.config"
	$start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
	$start.ArgumentList.Add('cat-file')
	$start.ArgumentList.Add('--batch')
	$reader = [Diagnostics.Process]::Start($start)
	try {
		$reader.StandardInput.NewLine = "`n"
		$reader.StandardInput.WriteLine('no-such-object')
		$reader.StandardInput.Flush()
		$reply = $reader.StandardOutput.ReadLineAsync()
		if (!$reply.Wait(5000) -or
			$reply.Result -cne 'no-such-object missing') {
			throw 'Stock Git batch reader did not become ready'
		}
		Test-HeldCommit $portable 'native' -Recover
		if ($reader.HasExited) { throw 'Stock Git reader stopped' }
	} finally {
		$reader.StandardInput.Close()
		$reader.WaitForExit()
		$reader.Dispose()
	}

	# Start a long stock Git after observation of the stale lock began.
	# It cannot own B's lock but must still protect its own in A.
	[File]::WriteAllText("$other/.git/index.lock", 'older lock')
	$wait = 'fastgit', 'lock', 'wait'
	$bounded = @{ FASTGIT_LOCK_TIMEOUT_MS = '8000' }
	# Run the real client directly to identify the waiting PID.
	$client = "$Root/ucrt64/bin/git.exe"
	$earlier = Invoke-Program $client $wait $other $bounded -OnStarted {
		param($waiter)
		$name = "Local\FastGit.index-wait.$($waiter.Id)"
		$signal = $null
		$timer = [Diagnostics.Stopwatch]::StartNew()
		while (![Threading.EventWaitHandle]::TryOpenExisting(
			$name, [ref]$signal)) {
			if ($waiter.WaitForExit(10) -or
				$timer.ElapsedMilliseconds -gt 5000) {
				throw 'No waiting client'
			}
		}
		try {
			if (!$signal.WaitOne(5000)) {
				throw 'Waiter did not observe the stale lock'
			}
		} finally {
			$signal.Dispose()
		}
		Test-HeldCommit $Git 'stock' -EarlierWaiter $waiter
	}
	if (!$utf8.GetString($earlier.Stdout).StartsWith('recovered:') -or
		[Directory]::GetFiles("$other/.git", $backups).Length -ne 2) {
		throw 'Expected a second backup in the unrelated repository'
	}
	Test-HeldCommit $portable 'bypass' -Bypass -Recover

	# A linked worktree exposes the overridden index to a normal waiter.
	$link = 'worktree', 'add', '-q', '--detach', $linked, 'HEAD'
	$null = Invoke-Program $Git $link
	Test-HeldCommit $portable 'pending index' $linked -Nested
	Test-HeldCommit $portable 'native alternate' $linked
	Test-HeldCommit $Git 'stock alternate' $linked

	$prior = (Get-FileHash -LiteralPath "$repo/.git/index").Hash
	Test-HeldCommit $portable 'interrupted' -Crash
	Assert-Blob 'HEAD:tracked.txt' 'stock alternate'
	if ((Get-FileHash -LiteralPath "$repo/.git/index").Hash -cne $prior) {
		throw 'Unpublished changes replaced the live index'
	}
	Write-Host 'Portable lock scope tests passed.'
} finally {
	Remove-TestSandbox @($repo, $other, $linked)
}
