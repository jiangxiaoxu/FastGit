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
# Run the real client directly when identifying a waiting PID.
$client = "$Root/ucrt64/bin/git.exe"
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
$utf8 = [Text.Encoding]::UTF8
$backups = 'index.fastgit-stale-*.bak'
$timeout = '^fastgit: timed out waiting for .+index\.lock after (\d+) ms\.'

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

function Test-ConcurrentWriters([string]$Target, [switch]$Limited) {
	[void][Directory]::CreateDirectory($Target)
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main') $Target
	$admin = "$Target/.git"
	$files = 'one.slow', 'two.slow', 'stdin path.slow'
	foreach ($file in $files) {
		[File]::WriteAllText("$Target/$file", "content of $file")
		# Avoid extra clean filters from Git's racy timestamp checks.
		[File]::SetLastWriteTimeUtc("$Target/$file", [DateTime]::UnixEpoch)
	}
	[File]::WriteAllText("$Target/.gitattributes", "*.slow filter=slow`n")
	$clean = @'
printf x >>.git/%f.calls || exit 1
i=0
while test -f .git/hold-filter; do
	i=$((i + 1))
	test "$i" -lt 100 || exit 1
	sleep 0.1
done
sleep 0.2 && cat
'@
	$config = 'config', 'filter.slow.clean', $clean.Replace("`r", '')
	$null = Invoke-Program $Git $config $Target
	$required = 'config', 'filter.slow.required', 'true'
	$null = Invoke-Program $Git $required $Target
	$commands = @(
		@{ Arguments = 'add', '--', $files[0] }
		@{ Arguments = 'stage', '--', $files[1] }
		@{ Arguments = 'add', '--pathspec-from-file=-', '--pathspec-file-nul'
			StdinBytes = $utf8.GetBytes("$($files[2])`0") }
	)
	$limits = @{
		FASTGIT_LOCK_TIMEOUT_MS = '15000'
		PATH = "$Root\ucrt64\bin;$Root\usr\bin;$env:PATH"
	}
	if ($Limited) {
		$limits.FASTGIT_LOCK_TIMEOUT_MS = '5000'
		[File]::WriteAllText("$admin/hold-filter", '')
	} else {
		[File]::WriteAllText("$Target/source", 'move me')
		[File]::WriteAllText("$Target/obsolete", 'remove me')
		$seed = 'add', '--', 'source', 'obsolete'
		$null = Invoke-Program $Git $seed $Target
		$commands += @{ Arguments = 'mv', '--', 'source', 'moved' }
		$commands += @{ Arguments = 'rm', '-qf', '--', 'obsolete' }
	}

	$writers = [Collections.Generic.List[Diagnostics.Process]]::new()
	$results = [object[]]::new($commands.Length)
	function Invoke-Contender([int]$Slot) {
		$request = $commands[$Slot]
		$results[$Slot] = Invoke-Program $client @request -Directory $Target `
			-Environment $limits -ExpectedExit -1 -OnStarted {
			param($child)
			$writers.Add($child)
			if ($writers.Count -lt $commands.Length) {
				Invoke-Contender ($Slot + 1)
				return
			}
			foreach ($writer in $writers) { Wait-IndexClient $writer }
			if ($Limited) { Start-Sleep -Milliseconds 3000 }
			if ($writers.Where({ $_.HasExited }).Count) {
				throw 'Writer exited before the initial lock was released'
			}
			$gate.Dispose()
			[File]::Delete("$admin/index.lock")
			if (!$Limited) { return }

			# Keep the winner in its filter. The others have about two
			# seconds left, even if Git lost a race after preflight.
			$timer = [Diagnostics.Stopwatch]::StartNew()
			try {
				$losers = $writers.Count - 1
				while ($writers.Where({ $_.HasExited }).Count -lt $losers) {
					if ($timer.ElapsedMilliseconds -gt 3500) {
						throw 'Contenders received a fresh lock timeout'
					}
					Start-Sleep -Milliseconds 25
				}
			} finally {
				[File]::Delete("$admin/hold-filter")
			}
		}
	}

	$gate = [File]::Open("$admin/index.lock", 'CreateNew', 'Write', 'None')
	try { Invoke-Contender 0 }
	finally { $gate.Dispose() }

	$staged = @()
	for ($i = 0; $i -lt $commands.Length; $i++) {
		$result = $results[$i]
		$errorText = $utf8.GetString($result.Stderr)
		if ($Limited -and $result.ExitCode -eq 75) {
			if ($result.Stdout.Length -or $errorText -cnotmatch $timeout -or
				[long]$Matches[1] -lt [int]$limits.FASTGIT_LOCK_TIMEOUT_MS -or
				[File]::Exists("$admin/$($files[$i]).calls")) {
				throw "Invalid timeout for $($files[$i]): $errorText"
			}
			continue
		}
		if ($result.ExitCode -or $result.Stdout.Length -or
			$result.Stderr.Length) {
			$command = $commands[$i].Arguments
			throw "$command exited $($result.ExitCode): $errorText"
		}
		if ($i -lt $files.Length) {
			$file = $files[$i]
			if ([File]::ReadAllText("$admin/$file.calls") -cne 'x') {
				throw "Expected exactly one clean filter call for $file"
			}
			Assert-Blob ":$file" "content of $file" $Target
			$staged += $file
		}
	}
	if ($Limited) {
		if ($staged.Length -ne 1) { throw 'Expected a single winning writer' }
	} else {
		if ([File]::Exists("$Target/source") -or
			[File]::Exists("$Target/obsolete") -or
			[File]::ReadAllText("$Target/moved") -cne 'move me') {
			throw 'Concurrent mv or rm lost a worktree change'
		}
		Assert-Blob ':moved' 'move me' $Target
		$staged += 'moved'
	}
	Assert-WriterIndex $Target $staged
}

function Assert-WriterIndex([string]$Target, [string[]]$Staged) {
	$admin = "$Target/.git"
	$list = Invoke-Program $Git @('ls-files', '-z') $Target
	$expected = (($Staged | Sort-Object) -join "`0") + "`0"
	if ($utf8.GetString($list.Stdout) -cne $expected -or
		[Directory]::GetFiles($admin, 'index*.lock').Length -or
		[Directory]::GetFiles($admin, $backups).Length) {
		throw "Unexpected index entries, lock or backup in $Target"
	}
}

function Test-QueuedWriters([string]$Target, [switch]$Interrupt) {
	[void][Directory]::CreateDirectory($Target)
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main') $Target
	$admin = "$Target/.git"
	$files = 'head.q', 'second.q', 'middle.q', 'stdin path.q', 'last.q'
	foreach ($file in $files) {
		$path = "$Target/$file"
		[File]::WriteAllText($path, "content of $file")
		[File]::SetLastWriteTimeUtc($path, [DateTime]::UnixEpoch)
	}
	# The filter runs inside Git's index transaction. Completion
	# times of the processes themselves need not be in FIFO order.
	[File]::WriteAllText("$Target/.gitattributes", "*.q filter=q`n")
	$clean = 'test -f .git/index.lock && ' +
		'printf "%s\n" %f >>.git/order && cat'
	$filter = 'config', 'filter.q.clean', $clean
	$null = Invoke-Program $Git $filter $Target
	$required = 'config', 'filter.q.required', 'true'
	$null = Invoke-Program $Git $required $Target
	$writers = [Collections.Generic.List[Diagnostics.Process]]::new()
	function Invoke-Ticket([int]$Slot) {
		$file = $files[$Slot]
		$expires = $Interrupt -and $Slot -eq 2
		$budget = if ($expires) { 1500 } else { 15000 }
		$limits = @{
			FASTGIT_LOCK_TIMEOUT_MS = "$budget"
			PATH = "$Root\ucrt64\bin;$Root\usr\bin;$env:PATH"
		}
		$cmd = 'add', '--pathspec-from-file=-', '--pathspec-file-nul'
		if ($Slot -eq 1) { $cmd[0] = 'stage' }
		$bytes = $utf8.GetBytes("$file`0")
		$result = Invoke-Program $client $cmd $Target $limits `
			-StdinBytes $bytes -ExpectedExit -1 -OnStarted {
			param($child)
			$writers.Add($child)
			# Registration precedes creation of the wait marker.
			Wait-IndexClient $child
			if ($writers.Count -lt $files.Length) {
				Invoke-Ticket ($Slot + 1)
				return
			}
			if ($Interrupt) {
				if (!$writers[2].WaitForExit(6000)) {
					throw 'Middle writer did not time out'
				}
				if ($writers[0].HasExited) {
					throw 'Head writer exited early'
				}
				$writers[0].Kill($true)
				if (!$writers[0].WaitForExit(5000)) {
					throw 'Head writer did not exit'
				}
			}
			if ([File]::Exists("$admin/order")) {
				throw 'Filter ran before gate release'
			}
			$gate.Dispose()
			[File]::Delete("$admin/index.lock")
		}
		$errorText = $utf8.GetString($result.Stderr)
		if ($Interrupt -and $Slot -eq 0) {
			if (!$result.ExitCode) { throw 'Head survived' }
		} elseif ($expires) {
			if ($result.ExitCode -ne 75 -or
				$result.Stdout.Length -or
				$errorText -cnotmatch $timeout -or
				[long]$Matches[1] -lt $budget) {
				throw "Invalid queued timeout: $errorText"
			}
		} elseif ($result.ExitCode -or $result.Stdout.Length -or
			$result.Stderr.Length) {
			throw "$file exited $($result.ExitCode): $errorText"
		}
	}

	$gate = [File]::Open("$admin/index.lock", 'CreateNew', 'Write', 'None')
	try { Invoke-Ticket 0 }
	finally { $gate.Dispose() }

	$staged = if ($Interrupt) { $files[1, 3, 4] } else { $files }
	foreach ($file in $staged) {
		Assert-Blob ":$file" "content of $file" $Target
	}
	Assert-WriterIndex $Target $staged
	if ((Get-Stats $Target).running) {
		throw 'Queued writers started a daemon'
	}
	$order = [File]::ReadAllLines("$admin/order")
	if (($order -join "`n") -cne ($staged -join "`n")) {
		throw "Expected filter order [$staged], got [$order]"
	}
}

function Assert-ProbeRelease {
	# This stock commit predates the probe and must prevent recovery.
	# Give the helper only a short interval after the observation period.
	$rootPath = [Path]::GetFullPath($sandbox)
	$source = [Path]::GetFullPath("$rootPath/probe")
	$dest = [Path]::GetFullPath("$rootPath/released")
	if ([Path]::GetDirectoryName($source) -cne $rootPath -or
		[Path]::GetDirectoryName($dest) -cne $rootPath) {
		throw 'Unexpected probe paths'
	}
	[void][Directory]::CreateDirectory($source)
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main') $source
	[File]::WriteAllText("$source/.git/index.lock", 'candidate')
	[File]::WriteAllText("$source/file", 'new')
	$limit = @{ FASTGIT_LOCK_TIMEOUT_MS = '1100' }
	$null = Invoke-Program $portable @('add', '--', 'file') $source $limit `
		-ExpectedExit 75
	[Directory]::Move($source, $dest)
	if ([File]::ReadAllText("$dest/.git/index.lock") -cne 'candidate') {
		throw 'Timeout changed the candidate'
	}
}

function Test-HeldCommit([string]$Client, [string]$Label,
	[string]$Target = $repo, [switch]$Recover, [switch]$Crash,
	[Diagnostics.Process]$EarlierWaiter, [switch]$Bypass, [switch]$Nested,
	[switch]$Handoff) {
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
			# Check other repos while this lock stays held.
			$wait = 'fastgit', 'lock', 'wait'
			$budget = 3000
			$limit = @{ FASTGIT_LOCK_TIMEOUT_MS = "$budget" }
			$timer.Restart()
			$check = Invoke-Program $portable $wait $Target $limit `
				-ExpectedExit 75 -OnStarted {
				if ($Recover) {
					Assert-IndependentRecovery $Label
				}
				if (!$EarlierWaiter) { return }
				if (!$EarlierWaiter.WaitForExit(8500)) {
					throw 'New Git blocked prior recovery'
				}
				$code = $EarlierWaiter.ExitCode
				if ($code) { throw "Waiter exited $code" }
				Assert-ProbeRelease
			}
			# The callback can outlast the child. Check both timers.
			$errorText = $utf8.GetString($check.Stderr)
			if ($timer.ElapsedMilliseconds -lt $budget -or
				$check.Stdout.Length -or
				$errorText -cnotmatch $timeout -or
				[long]$Matches[1] -lt $budget) {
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
			if ($Handoff) {
				# The second commit must resolve HEAD after the first publishes.
				# Skip the hook so only the first commit can add hook.txt.
				$next = 'commit', '--no-verify', '--allow-empty', '-qm', 'next'
				$null = Invoke-Program $script:client $next $repo `
					-Environment @{ FASTGIT_LOCK_TIMEOUT_MS = '8000' } -OnStarted {
					param($waiter)
					Wait-IndexClient $waiter
					[File]::WriteAllText("$repo/.git/hook-release", '')
				}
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
	if ($Handoff) { Assert-Blob 'HEAD^:hook.txt' "hook $Label" }
	Assert-Blob ':tracked.txt' $Label $Target $context
	Assert-Blob ':hook.txt' "hook $Label" $Target $context
	if ([File]::Exists($lock)) { throw "$Label left a lock" }
	if ($Nested) { [File]::Delete($index) }
}

$sandbox = New-TestSandbox
$repo = "$sandbox/held commit"
$other = "$sandbox/other repo"
$linked = "$sandbox/alternate index"
$concurrent = "$sandbox/concurrent writers"
$timed = "$sandbox/timed writers"
$queued = "$sandbox/queued writers"
$interrupted = "$sandbox/interrupted queue"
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
		Test-HeldCommit $portable 'native' -Recover -Handoff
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
	$earlier = Invoke-Program $client $wait $other $bounded -OnStarted {
		param($waiter)
		Wait-IndexClient $waiter -Observed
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
	Test-ConcurrentWriters $concurrent
	Test-ConcurrentWriters $timed -Limited
	Test-QueuedWriters $queued
	Test-QueuedWriters $interrupted -Interrupt
	Write-Host 'Portable lock scope tests passed.'
} finally {
	Remove-TestSandbox @($repo, $other, $linked, $concurrent, $timed,
		$queued, $interrupted)
}
