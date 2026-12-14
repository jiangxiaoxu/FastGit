#requires -Version 7.2
using namespace System.IO

param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$git = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$direct = (Get-Item -LiteralPath "$Root/ucrt64/bin/git.exe").FullName
$daemon = 'fastgit-daemon'
$manager = "$Root/ucrt64/libexec/fastgit/$daemon.exe"
$image = Get-Item -LiteralPath $manager
if ($image.VersionInfo.FileDescription -cne 'FastGit Daemon') {
	throw 'Unexpected Task Manager description for the daemon'
}
$Exe = $image.FullName
$query = '--no-optional-locks', 'status', '--porcelain=v2', '-z'

function Get-TestWorktree([string]$Name) {
	$path = [Path]::GetFullPath($Name, $sandbox)
	if ([Path]::GetDirectoryName($path) -ne $sandbox) {
		throw "Unexpected worktree path $path"
	}
	$path
}

function Get-WorktreeStats([string]$Path) {
	$stats = 'fastgit', 'stats', '--full', '--json'
	$result = Invoke-Program $git $stats $Path $isolated
	[Text.Encoding]::UTF8.GetString($result.Stdout) | ConvertFrom-Json
}

function New-TestRepository([string]$Path, [string]$Marker) {
	[void][Directory]::CreateDirectory($Path)
	$init = 'init', '-q', '-b', 'main'
	$null = Invoke-Program $git $init $Path $isolated
	$null = Invoke-Program $git @('--version') $Path $isolated
	$parse = 'rev-parse', '--show-toplevel'
	$null = Invoke-Program $git $parse $Path $isolated
	if ((Get-WorktreeStats $Path).running) {
		throw "Started a daemon without a query in $Path"
	}

	[File]::WriteAllText("$Path/tracked.txt", $Marker)
	$null = Invoke-Program $git @('add', 'tracked.txt') $Path $native
	$commit = '-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm', 'base'
	$null = Invoke-Program $git $commit $Path $native
	[File]::WriteAllText("$Path/$Marker.txt", 'untracked')
}

function Get-ActiveDaemon([string]$Path, [string]$Marker, $Result) {
	$expected = [pscustomobject]@{
		ExitCode = 0
		Stdout = [Text.Encoding]::UTF8.GetBytes("? $Marker.txt`0")
		Stderr = [byte[]]@()
	}
	Assert-ProgramEqual $Result $expected "first status in $Path"
	$stats = Get-WorktreeStats $Path
	if (!$stats.running -or !$stats.watching -or $stats.root -ne $Path -or
		!$stats.generation -or !$stats.gitCalls -or !$stats.fullScans) {
		$info = $stats | ConvertTo-Json -Compress
		throw "Missing initial snapshot in $Path. $info"
	}
	$process = Get-Process -Id $stats.pid
	$processes.Add($process)
	if ($process.ProcessName -ne $daemon) {
		throw "Unexpected daemon image for PID $($stats.pid)"
	}
	# The idle service must not pin the index or tracked data.
	$index = [Path]::GetFullPath($stats.indexPath)
	if (!$index.StartsWith("$sandbox\", 'OrdinalIgnoreCase')) {
		throw "Index outside the test directory: $index"
	}
	foreach ($file in $index, "$Path/tracked.txt") {
		[File]::Open($file, 'Open', 'Read', 'None').Dispose()
	}
	$process
}

$sandbox = New-TestSandbox
$repo = Get-TestWorktree 'original repository'
$linked = Get-TestWorktree 'linked worktree'
$ready = Get-TestWorktree 'replacement'
$moved = Get-TestWorktree 'moved'
$isolated = @{
	PATH = "$Root\cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	LOCALAPPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
	BASH_ENV = ''
}
$native = $isolated + @{ FASTGIT_BYPASS = '1' }
$processes = [Collections.Generic.List[Diagnostics.Process]]::new()
$finished = $false
try {
	New-TestRepository $repo 'old'
	New-TestRepository $ready 'new'
	# Git's read-only loose objects would prevent recursive deletion.
	$objects = "$ready/.git/objects"
	$files = [Directory]::EnumerateFiles($objects, '*', 'AllDirectories')
	foreach ($file in $files) {
		[File]::SetAttributes($file, [FileAttributes]::Normal)
	}
	$add = 'worktree', 'add', '-q', '--detach', $linked, 'HEAD'
	$null = Invoke-Program $git $add $repo $native
	[File]::WriteAllText("$linked/other.txt", 'untracked')

	$null = Invoke-Program $git @('fastgit', 'start') $repo $isolated
	$idle = Get-WorktreeStats $repo
	if (!$idle.running -or $idle.watching -or $idle.indexPath -or
		$idle.gitCalls -or $idle.generation -or $idle.fullScans) {
		$info = $idle | ConvertTo-Json -Compress
		throw "Unexpected startup work. $info"
	}
	$result = Invoke-Program $git $query $repo $isolated
	$first = Get-ActiveDaemon $repo 'old' $result
	if ($first.Id -ne $idle.pid -or (Get-WorktreeStats $linked).running) {
		throw 'Expected one daemon for the explicitly started worktree'
	}

	# A client using a different case must find the active worktree.
	$variant = Get-TestWorktree 'Original Repository'
	if ([Directory]::Exists($variant)) {
		$check = '-C', $variant, 'fastgit', 'stats', '--json'
		$answer = Invoke-Program $git $check $sandbox $isolated
		$json = [Text.Encoding]::UTF8.GetString($answer.Stdout)
		$stats = $json | ConvertFrom-Json
		if (!$stats.running -or $stats.pid -ne $first.Id) {
			throw "Case variant could not reach the daemon. $json"
		}
	}

	# Unrelated volume activity must not make every lookup scan the tree.
	$initial = Get-WorktreeStats $repo
	if ($initial.journal) {
		$noise = Get-TestWorktree 'outside'
		$prior = $initial
		foreach ($round in 1, 2) {
			for ($i = 0; $i -lt 192; ++$i) {
				$dir = "$noise/$i"
				[void][Directory]::CreateDirectory($dir)
				[File]::WriteAllText("$dir/temp", "$round")
			}
			$r = Invoke-Program $git $query $repo $isolated
			Assert-ProgramEqual $r $result "busy volume $round"
			$now = Get-WorktreeStats $repo
			if (!$now.watching -or $now.pid -ne $initial.pid -or
				$now.forwarded -ne $initial.forwarded) {
				throw 'Lost monitoring under volume load'
			}
			# The complete batch may fit the extended read budget.
			# A real gap must rebuild once, then keep serving hits.
			if (Test-JournalFallback $prior $now) {
				$counts = 'fullScans', 'overflows',
					'baselineStarts'
				foreach ($name in $counts) {
					$want = $initial.$name + 1
					if ($now.$name -ne $want) {
						throw "Unexpected $name"
					}
				}
			} elseif ($now.hits -le $prior.hits -or
				$now.fullScans -ne $prior.fullScans -or
				$now.overflows -ne $prior.overflows -or
				$now.journal -ne $prior.journal) {
				throw 'Repeated rescan under volume load'
			}
			$prior = $now
		}
		$r = Invoke-Program $git $query $repo $isolated
		Assert-ProgramEqual $r $result 'reuse after volume load'
		$hot = Get-WorktreeStats $repo
		if ($hot.hits -le $prior.hits -or $hot.pid -ne $initial.pid -or
			$hot.fullScans -ne $prior.fullScans) {
			throw 'Missing cache hit after volume load'
		}
		[File]::WriteAllText("$repo/live.txt", 'new')
		$r = Invoke-Program $git $query $repo $isolated
		$disk = Invoke-Program $git $query $repo $native
		Assert-ProgramEqual $r $disk 'watch after volume load'
		if ($r.Stdout.Length -le $result.Stdout.Length) {
			throw 'Watcher missed the in-tree change'
		}
	}

	# Bypass the cmd launcher so the real Git inherits our extra handle.
	$probe = Join-Path $sandbox 'inherited.bin'
	$held = [File]::Open($probe, 'CreateNew', 'Write', 'Inheritable')
	try {
		$result = Invoke-Program $direct $query $linked $isolated
	} finally { $held.Dispose() }
	[File]::Open($probe, 'Open', 'ReadWrite', 'None').Dispose()
	$other = Get-ActiveDaemon $linked 'other' $result
	if ($first.Id -eq $other.Id -or $first.HasExited) {
		throw 'Linked worktrees must have independent daemons'
	}
	[Directory]::Delete($linked, $true)
	if (!$other.WaitForExit(10000) -or $first.HasExited) {
		throw 'Deleting a linked worktree must retire only its daemon'
	}

	# Swap two directories without waiting for the next idle check.
	[Directory]::Move($repo, $moved)
	[Directory]::Move($ready, $repo)
	$result = Invoke-Program $git $query $repo $isolated
	$fresh = Get-ActiveDaemon $repo 'new' $result
	if ($fresh.Id -eq $first.Id -or !$first.WaitForExit(10000)) {
		throw 'The old daemon survived replacement of the repository'
	}

	# Do not send another request to trigger cleanup after deletion.
	[Directory]::Delete($repo, $true)
	if (!$fresh.WaitForExit(10000)) {
		throw 'Daemon did not exit after deletion of the repository'
	}
	$finished = $true
	Write-Host 'On-demand startup, isolation and retirement passed.'
} finally {
	foreach ($process in $processes) { $process.Dispose() }
	if (!$finished) {
		foreach ($path in $repo, $linked, $ready) {
			# Vanished worktrees retire without an explicit stop.
			$stop = '-C', $path, 'self', 'stop'
			try {
				$null = Invoke-Program $Exe $stop $sandbox `
					$isolated
			} catch { Write-Warning "Could not stop $path. $_" }
		}
	}
	Remove-TestSandbox
}
