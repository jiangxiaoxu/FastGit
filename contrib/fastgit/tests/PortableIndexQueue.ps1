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
$status = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
$utf8 = [Text.Encoding]::UTF8

function Assert-Read([string[]]$Command) {
	$want = Invoke-Program $Git $Command
	$got = Invoke-Program $client $Command -TimeoutMs 5000
	Assert-ProgramEqual $got $want "$Command"
}

function Assert-IndependentClients {
	$add = 'add', '--', 'other'
	$null = Invoke-Program $client $add $linked -TimeoutMs 5000
	$read = Invoke-Program $Git @('show', ':other') $linked
	if ($utf8.GetString($read.Stdout) -cne 'linked') {
		throw 'Linked worktree did not publish its own index'
	}

	$after = Get-HotReadStats {
		Assert-Read $status
		Get-Stats
	}
	if ($after.pid -ne $before.pid) {
		throw 'Daemon changed while a writer waited'
	}
	Assert-Read @('ls-files', '-s', '-z')

	$add = 'add', '--', 'outer'
	$disabled = @{ FASTGIT_LOCK_TIMEOUT_MS = '0' }
	$got = Invoke-Program $client $add $repo $disabled `
		-ExpectedExit 128 -TimeoutMs 5000
	$want = Invoke-Program $Git $add -ExpectedExit 128
	Assert-ProgramEqual $got $want 'disabled queue'
}

function Test-PathspecInput([Diagnostics.ProcessStartInfo]$Start) {
	# Reuse the isolated client's environment, keeping stdin open.
	$Start.ArgumentList.Clear()
	foreach ($arg in 'rm', '-q', '--pathspec-from-file=-',
		'--pathspec-file-nul') {
		$Start.ArgumentList.Add($arg)
	}
	$rm = [Diagnostics.Process]::Start($Start)
	try {
		# Exceed the pipe buffer to prove rm is consuming input.
		$data = $utf8.GetBytes("old`0" * 32768)
		$pipe = $rm.StandardInput.BaseStream
		if (!$pipe.WriteAsync($data, 0, $data.Length).Wait(5000)) {
			throw 'rm did not start reading stdin'
		}
		$add = 'add', '--', 'later'
		$null = Invoke-Program $client $add -TimeoutMs 5000
		if ($rm.HasExited) { throw 'rm did not wait for EOF' }
		$rm.StandardInput.Close()
		if (!$rm.WaitForExit(5000)) { throw 'rm stuck after EOF' }
		if ($rm.ExitCode) { throw $rm.StandardError.ReadToEnd() }
	} finally {
		if (!$rm.HasExited) {
			$rm.Kill($true)
			[void]$rm.WaitForExit(5000)
		}
		$rm.Dispose()
	}
}

$sandbox = New-TestSandbox
$repo = "$sandbox/main"
$linked = "$sandbox/linked tree"
$admin = "$repo/.git"
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main')
	foreach ($name in 'old', 'outer', 'inner', 'later') {
		[File]::WriteAllText("$repo/$name", $name)
	}
	[File]::SetLastWriteTimeUtc("$repo/old", [DateTime]::UtcNow.AddHours(-1))
	$null = Invoke-Program $Git @('add', '--', 'old')
	$seed = '-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm', 'base'
	$null = Invoke-Program $Git $seed
	$link = 'worktree', 'add', '-q', '--detach', $linked, 'HEAD'
	$null = Invoke-Program $Git $link
	[File]::WriteAllText("$linked/other", 'linked')
	Assert-Read $status
	$before = Get-Stats
	if (!$before.running) { throw 'Expected a running daemon' }

	# Make the second add eligible even in the hook environment.
	$hook = @'
#!/bin/sh
echo "${FASTGIT_TEST_NESTED:-outer}" >>.git/published
test "$FASTGIT_TEST_NESTED" = inner && exit 0
unset GIT_EXEC_PATH GIT_PREFIX
FASTGIT_TEST_NESTED=inner git add -- inner
'@
	$hook = $hook.Replace("`r", '') + "`n"
	$path = "$admin/hooks/post-index-change"
	$lock = "$admin/index.lock"
	$envs = @{ PATH = "$Root\ucrt64\bin;$Root\usr\bin;$env:PATH" }
	$gate = [File]::Open($lock, 'CreateNew', 'Write', 'ReadWrite, Delete')
	try {
		$add = 'add', '--', 'outer'
		$run = Invoke-Program $client $add $repo $envs -OnStarted {
			param($writer)
			Wait-IndexClient $writer
			Assert-IndependentClients
			if ($writer.HasExited) { throw 'Writer left early' }
			[File]::WriteAllText($path, $hook)
			$gate.Dispose()
			[File]::Delete($lock)
			if (!$writer.WaitForExit(10000)) {
				throw 'Nested git add deadlocked'
			}
			[File]::Delete($path)
			Test-PathspecInput $writer.StartInfo
		}
	} finally {
		$gate.Dispose()
	}
	if ($run.Stderr.Length -or $run.Stdout.Length -or
		[File]::ReadAllText("$admin/published") -cne "outer`ninner`n") {
		throw 'Expected one publication per add and no diagnostics'
	}
	$files = Invoke-Program $Git @('ls-files')
	if ($utf8.GetString($files.Stdout) -cne "inner`nlater`nouter`n" -or
		[File]::Exists($lock)) {
		throw 'Wrong final index after reentrant and delayed writes'
	}
	Assert-Read $status
	Assert-Read @('ls-files', '-s', '-z')
	Write-Host 'Portable index queue isolation tests passed.'
} finally {
	Remove-TestSandbox @($repo, $linked)
}
