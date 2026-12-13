#requires -Version 7.2
using namespace System.IO
using namespace System.IO.Compression

param(
	[Parameter(Mandatory)][string]$Dist,
	[Parameter(Mandatory)][string]$BaseDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"

$Dist = (Get-Item -LiteralPath $Dist).FullName
$BaseDirectory = (Get-Item -LiteralPath $BaseDirectory).FullName
$prefix = 'FastGit-2.56.1.2-64-bit'
$full = "$Dist/$prefix-portable.zip"
$overlay = "$Dist/$prefix-overlay.zip"
$sums = Get-Content -LiteralPath "$Dist/SHA256SUMS"
foreach ($zip in $full, $overlay) {
	$hash = (Get-FileHash -LiteralPath $zip).Hash
	if ($sums -notcontains "$hash  $([Path]::GetFileName($zip))") {
		throw "Missing or incorrect checksum for $zip"
	}
}

function Expand-Overlay {
	[ZipFile]::ExtractToDirectory($overlay, $root, $true)
	foreach ($file in $original) {
		$hash = (Get-FileHash -LiteralPath $file.Path).Hash
		if ($hash -ne $file.Hash) {
			throw "Overlay changed $($file.Path)"
		}
	}
}

function Invoke-GitText([string[]]$Arguments) {
	$result = Invoke-Program $git $Arguments $repo $isolated
	[Text.Encoding]::UTF8.GetString($result.Stdout).Trim()
}

function Get-StatusStats {
	$result = Invoke-Program $git $query $repo $isolated
	Assert-ProgramEqual $result $expected "status in $root"
	$json = Invoke-GitText @('fastgit', 'stats', '--json')
	$stats = $json | ConvertFrom-Json
	if (!$stats.running -or $stats.git -ne $git) {
		throw "Wrong daemon after status in $root. $json"
	}
	$stats
}

function Assert-Hot {
	$cold = Get-StatusStats
	$hot = Get-StatusStats
	if ($hot.pid -ne $cold.pid -or $hot.hits -le $cold.hits) {
		$details = $hot | ConvertTo-Json -Compress
		throw "No cache hit in $root. $details"
	}
	$hot.pid
}

function Test-LiveUpgrade([int]$OldId) {
	$old = Get-Process -Id $OldId
	try {
		if ($old.Path -eq $manager) {
			throw 'Daemon is running from the installed image'
		}
		Expand-Overlay
		if ([File]::GetLastWriteTimeUtc($manager) -ne $stamp -or
			[File]::ReadAllText($buildFile) -cne $buildStamp) {
			throw 'Overlay did not restore the packaged build'
		}
		# The first command after extraction must handle the change.
		$newId = Assert-Hot
		if ($newId -eq $OldId -or !$old.WaitForExit(5000)) {
			throw "Daemon did not retire. Old $OldId, new $newId"
		}
		Write-Host "Live upgrade passed. PID $OldId -> $newId."
	} finally {
		$old.Dispose()
	}
}

function Test-Distribution([string]$Root, [switch]$Upgrade) {
	$git = Join-Path $Root 'cmd\git.exe'
	$manager = Join-Path $Root 'cmd\fastgit.exe'
	$isolated.PATH = "$Root\cmd;$systemPath"
	if ($Upgrade) {
		Expand-Overlay
		# ZIP timestamps and file sizes may match across builds.
		# Change the release ID only and keep the executable intact.
		$stamp = [File]::GetLastWriteTimeUtc($manager)
		$buildFile = "$Root/cmd/fastgit.build"
		$buildStamp = [File]::ReadAllText($buildFile)
		[File]::WriteAllText($buildFile, 'prior build')
		$key = @('config', '--system', '--get', 'upgrade.sentinel')
		if ((Invoke-GitText $key) -cne 'kept') {
			throw 'System configuration was lost'
		}
	} else {
		[ZipFile]::ExtractToDirectory($full, $Root)
	}

	$source = [ZipFile]::OpenRead("$Root/usr/share/fastgit/source.zip")
	try {
		$files = $source.Entries.FullName
		foreach ($file in 'git.c', 'compat/win32/fastgit.c',
			'contrib/fastgit/src/FastGit/NativeClient.cs',
			'contrib/fastgit/scripts/Build-NativeGit.ps1', 'COPYING') {
			if ($files -cnotcontains "$prefix/$file") {
				throw "Missing release source: $file"
			}
		}
	} finally { $source.Dispose() }

	$version = Invoke-GitText @('fastgit', 'version')
	if ($version -cnotmatch '^FastGit \d+\.\d+\.\d+$') {
		throw "Unexpected version in $Root. $version"
	}
	$bash = "$Root/usr/bin/bash.exe"
	$argsBash = '--noprofile', '--norc', '-c', 'git version --build-options'
	$build = Invoke-Program $bash $argsBash $repo $isolated
	if ([Text.Encoding]::UTF8.GetString($build.Stdout) -notmatch
		'(?m)^fastgit: native v1\r?$') {
		throw "Git Bash did not find native FastGit in $Root"
	}
	try {
		$first = Assert-Hot
		if ($Upgrade) { Test-LiveUpgrade $first }
	} finally {
		$stop = @('self', 'stop')
		$null = Invoke-Program $manager $stop $repo $isolated
	}

	[File]::Delete("$Root/ucrt64/bin/fastgit-client.dll")
	$fallback = Invoke-Program $git $query $repo $isolated
	Assert-ProgramEqual $fallback $expected 'status without client DLL'
	Write-Host "Portable and native fallback passed in $Root."
}

$sandbox = New-TestSandbox
$repo = Join-Path $sandbox 'worktree'
$patched = Join-Path $sandbox 'official portable'
$systemPath = "$([Environment]::SystemDirectory);$env:SystemRoot"
$isolated = @{
	PATH = "$patched\cmd;$systemPath"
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
	Copy-Item -LiteralPath $BaseDirectory -Destination $patched `
		-Recurse -Force
	$config = "$patched/etc/gitconfig"
	[File]::AppendAllText($config, "`n[upgrade]`nsentinel = kept`n")
	$original = Get-FileHash -LiteralPath "$patched/cmd/git.exe",
		"$patched/ucrt64/bin/git-lfs.exe", $config

	# Capture the official result before replacing any binaries.
	[void][Directory]::CreateDirectory($repo)
	$git = Join-Path $patched 'cmd/git.exe'
	$null = Invoke-GitText @('init', '-q', '-b', 'main')
	[File]::WriteAllText("$repo/tracked.txt", 'before')
	$null = Invoke-GitText @('add', 'tracked.txt')
	$null = Invoke-GitText @('-c', 'user.name=Test',
		'-c', 'user.email=a@test.invalid', 'commit', '-qm', 'base')
	[File]::WriteAllText("$repo/tracked.txt", 'after')
	[File]::WriteAllText("$repo/new.txt", 'new')
	$expected = Invoke-Program $git $query $repo $isolated

	Test-Distribution $patched -Upgrade
	Test-Distribution (Join-Path $sandbox 'fresh portable')
} finally {
	Remove-TestSandbox @()
}
