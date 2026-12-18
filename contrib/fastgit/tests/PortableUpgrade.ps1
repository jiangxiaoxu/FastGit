#requires -Version 7.2
using namespace System.IO
using namespace System.IO.Compression

param([Parameter(Mandatory)][string]$Dist)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"

$Dist = (Get-Item -LiteralPath $Dist).FullName
$names = & "$PSScriptRoot/../scripts/Get-PackageNames.ps1"
$full = Join-Path $Dist $names.Portable
$sums = Get-Content -LiteralPath "$Dist/$($names.Checksums)"
$hash = (Get-FileHash -LiteralPath $full).Hash
if ($sums -notcontains "$hash  $([Path]::GetFileName($full))") {
	throw "Missing or incorrect checksum for $full"
}

function Invoke-GitText([string[]]$Arguments) {
	$result = Invoke-Program $git $Arguments $repo $isolated
	[Text.Encoding]::UTF8.GetString($result.Stdout).Trim()
}

function Get-StatusStats {
	$result = Invoke-Program $git $query $repo $isolated
	Assert-ProgramEqual $result $expected "status in $root"
	$json = Invoke-GitText @('fastgit', 'stats', '--full', '--json')
	$stats = $json | ConvertFrom-Json
	if (!$stats.running -or $stats.git -ne $git -or
		$stats.clientVersion -cne $names.Tag -or $stats.daemonVersion -cne $names.Tag) {
		throw "Wrong daemon after status in $root. $json"
	}
	$stats
}

function Test-LiveUpgrade($Before) {
	$OldId = $Before.pid
	$old = Get-Process -Id $OldId
	try {
		if ($old.Path -eq $manager) {
			throw 'Daemon is running from the installed image'
		}
		$extra = "$root/local-notes.txt"
		[File]::WriteAllText($extra, 'keep me')
		[ZipFile]::ExtractToDirectory($full, $root, $true)
		if ([File]::ReadAllText($extra) -cne 'keep me') {
			throw 'Upgrade changed an unrelated file'
		}
		if ([File]::GetLastWriteTimeUtc($manager) -ne $stamp -or
			[File]::ReadAllText($buildFile) -cne $buildStamp) {
			throw 'Upgrade did not restore the packaged build'
		}
		# The release ID changed, but both binaries have the same version.
		# Reading stats must leave the previous daemon and its data intact.
		$stats = (Invoke-GitText @('fastgit', 'stats', '--full', '--json')) | ConvertFrom-Json
		if ($old.HasExited -or !$stats.running -or $stats.pid -ne $OldId -or
			$stats.clientVersion -cne $names.Tag -or $stats.daemonVersion -cne $names.Tag -or
			$stats.hits -ne $Before.hits -or $stats.misses -ne $Before.misses -or
			$stats.generation -ne $Before.generation -or $stats.cleanEntries -ne $Before.cleanEntries -or
			$stats.directoryViews -ne $Before.directoryViews) {
			throw "Expected daemon $OldId to survive extraction and stats. $stats"
		}
		# The first status after extraction must handle the change.
		$new = Get-HotReadStats { Get-StatusStats }
		if ($new.pid -eq $OldId -or !$old.WaitForExit(5000)) {
			throw "Daemon did not retire. Old $OldId, new $($new.pid)"
		}
		foreach ($view in $Before, $new) {
			if ($view.indexEntries -ne 2 -or $view.directoryHits -lt 1 -or
				($view.journal -and ($view.cleanEntries -ne 1 -or $view.trackedHits -lt 1))) {
				throw "Expected reusable worktree data on both builds. $view"
			}
		}
		Write-Host "Live upgrade passed. PID $OldId -> $($new.pid)."
	} finally {
		$old.Dispose()
	}
}

function Test-StatusLock {
	# Hide the other native binary. The foreground Git must handle the
	# read and the explicit writer without a second Git invocation.
	$reader = "$root/ucrt64/bin/git.exe"
	$builtin = "$root/ucrt64/libexec/git-core/git.exe"
	$lock = "$repo/.git/index.lock"
	$wait = $isolated + @{ FASTGIT_LOCK_TIMEOUT_MS = '100' }
	$cmd = 'status', '--porcelain=v2', '-z'
	$hash = (Get-FileHash -LiteralPath "$repo/.git/index").Hash
	$modified = [File]::GetLastWriteTimeUtc("$repo/.git/index")
	[File]::Move($reader, "$reader.saved")
	try {
		$gate = [File]::Open($lock, 'CreateNew', 'Write', 'None')
		try {
			$reference = Invoke-Program $builtin $cmd $repo $native
			$result = Invoke-Program $builtin $cmd $repo $wait -TimeoutMs 5000
			Assert-ProgramEqual $result $reference 'optional status lock'
			$result = Invoke-Program $builtin @('update-index', '--refresh') $repo $wait `
				-ExpectedExit 75 -TimeoutMs 5000
			$text = [Text.Encoding]::UTF8.GetString($result.Stderr)
			$prefix = '^fastgit: timed out waiting for '
			if ($result.Stdout.Length -or $text -cnotmatch $prefix) {
				throw 'Expected an explicit refresh lock timeout'
			}
			if (![File]::Exists($lock) -or $gate.Length -or
				(Get-FileHash -LiteralPath "$repo/.git/index").Hash -ne $hash -or
				[File]::GetLastWriteTimeUtc("$repo/.git/index") -ne $modified) {
				throw 'A contended status or refresh modified the index or live lock'
			}
		} finally {
			$gate.Dispose()
			[File]::Delete($lock)
		}
	} finally {
		[File]::Move("$reader.saved", $reader)
	}
	$stats = (Invoke-GitText @('fastgit', 'stats', '--full', '--json')) | ConvertFrom-Json
	if (!$stats.running -or !$stats.watching -or $stats.indexEntries -ne 2) {
		throw 'The remaining Git entry point did not initialize the cache'
	}
}

$sandbox = New-TestSandbox
$repo = Join-Path $sandbox 'worktree'
$root = Join-Path $sandbox 'fresh portable'
$git = Join-Path $root 'cmd\git.exe'
$service = Join-Path $root 'ucrt64\libexec\fastgit'
$manager = Join-Path $service 'fastgit-daemon.exe'
$isolated = @{
	PATH = "$root\cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	LOCALAPPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
	BASH_ENV = ''
	GIT_CONFIG_NOSYSTEM = '0'
}
$query = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
try {
	[ZipFile]::ExtractToDirectory($full, $root)
	if ([File]::Exists("$root/cmd/fastgit.exe") -or
		[File]::Exists("$root/cmd/fastgit-daemon.exe") -or
		[File]::Exists("$root/cmd/fastgit-daemon.build") -or
		[File]::Exists("$root/cmd/fastgit.build")) {
		throw 'Internal daemon files should not be in cmd'
	}
	$source = [ZipFile]::OpenRead("$root/usr/share/fastgit/source.zip")
	try {
		$files = $source.Entries.FullName
		foreach ($file in 'COPYING', 'git.c', 'compat/win32/fastgit.c',
			'compat/win32/fastgit-dir.c',
			'compat/win32/fastgit-preload.c',
			'compat/win32/fastgit-lfs.c',
			'compat/win32/fastgit-lfs.h',
			'contrib/fastgit/lfs/filter-process.patch',
			'contrib/fastgit/lfs/local-transfer.patch',
			'contrib/fastgit/scripts/Build-Lfs.ps1',
			'contrib/fastgit/src/FastGit/NativeClient.cs',
			'contrib/fastgit/src/FastGit/NativeCache.cs',
			'contrib/fastgit/src/FastGit/CacheProtocol.cs',
			'contrib/fastgit/src/FastGit/Index/TrackedCache.cs',
			'contrib/fastgit/scripts/Build-NativeGit.ps1') {
			if ($files -cnotcontains "$($names.SourceRoot)/$file") {
				throw "Missing release source: $file"
			}
		}
	} finally { $source.Dispose() }

	# Use the packaged Git's own builtins as the reference.
	[void][Directory]::CreateDirectory($repo)
	$native = $isolated + @{ FASTGIT_BYPASS = '1' }
	$init = 'init', '-q', '-b', 'main'
	$null = Invoke-Program $git $init $repo $native
	[File]::WriteAllText("$repo/tracked.txt", 'before')
	[File]::WriteAllText("$repo/clean.txt", 'clean')
	[File]::SetLastWriteTimeUtc("$repo/clean.txt", [DateTime]::UnixEpoch.AddYears(50))
	$null = Invoke-Program $git @('add', 'tracked.txt', 'clean.txt') $repo $native
	$commit = '-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm', 'base'
	$null = Invoke-Program $git $commit $repo $native
	[File]::WriteAllText("$repo/tracked.txt", 'after')
	[File]::WriteAllText("$repo/new.txt", 'new')
	$expected = Invoke-Program $git $query $repo $native

	$client = Invoke-GitText @('fastgit', 'version')
	if ($client -cne "FastGit $($names.Tag)") {
		throw "Unexpected version in $root. $client"
	}
	$bash = "$root/usr/bin/bash.exe"
	$argsBash = '--noprofile', '--norc', '-c', 'git version --build-options'
	$build = Invoke-Program $bash $argsBash $repo $isolated
	if ([Text.Encoding]::UTF8.GetString($build.Stdout) -notmatch
		'(?m)^feature: worktree-accelerator\r?$') {
		throw "Git Bash did not find native FastGit in $root"
	}

	# ZIP timestamps and file sizes may match across builds.
	# Change the release ID only and keep the executable intact.
	$stamp = [File]::GetLastWriteTimeUtc($manager)
	$buildFile = Join-Path $service 'fastgit-daemon.build'
	$buildStamp = [File]::ReadAllText($buildFile)
	[File]::WriteAllText($buildFile, 'prior build')
	try {
		$first = Get-HotReadStats { Get-StatusStats }
		Test-LiveUpgrade $first
	} finally {
		$null = Invoke-GitText @('fastgit', 'stop')
	}

	try { Test-StatusLock }
	finally { $null = Invoke-GitText @('fastgit', 'stop') }
	[File]::Delete("$root/ucrt64/bin/fastgit-client.dll")
	$fallback = Invoke-Program $git $query $repo $isolated
	Assert-ProgramEqual $fallback $expected 'status without client DLL'
	Write-Host "Portable and native fallback passed in $root."
} finally {
	Remove-TestSandbox @()
}
