#Requires -Version 7.0
using namespace System.IO

# Cache both archives beneath artifacts. They can also be supplied offline.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if (!$IsWindows) { throw 'Use PowerShell 7 on Windows.' }
$artifacts = [Path]::GetFullPath("$PSScriptRoot/../../../artifacts")
$github = 'https://github.com/git-for-windows'
$release = "$github/git/releases/download/v2.56.1.windows.2"
$sdk = "$github/git-sdk-64/releases/download/ci-artifacts"

# ci-artifacts is a rolling release. Never silently accept a new toolchain.
$sdkSha = 'C71377C4BFA7DBFAE8491ACF455A05075378080AC880EA5772E6844E77B79BB5'
$gitSha = '61C3B2828A05E801C8B0F70ABFD6DF3D8AF8C25DFD117D96AADB28F6F326F391'
$gccSha = 'F6FF9378C1EDB591131304518EAC6456708D28720284105930D0D687136BCDD3'
$exeSha = 'E7A4965B06AA75AC8F1ED6799E19567C30A268E4F12412E748D162C04414D0F0'

function Assert-Hash([string] $File, [string] $Expected) {
	$actual = (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash
	if ($actual -ne $Expected) {
		throw "Bad SHA256 for $File. Expected $Expected, got $actual."
	}
}

function Get-Archive([string] $Url, [string] $File, [string] $Hash) {
	if ([File]::Exists($File)) {
		Assert-Hash $File $Hash
		return
	}
	$temp = "$File.$([guid]::NewGuid()).tmp"
	try {
		Write-Host "Downloading $Url"
		Invoke-WebRequest -Uri $Url -OutFile $temp -MaximumRetryCount 2
		Assert-Hash $temp $Hash
		[File]::Move($temp, $File)
	} finally {
		[File]::Delete($temp)
	}
}

function Expand-PortableGit([string] $Archive, [string] $Target) {
	# Wait for the GUI extractor and its bundled post-install script.
	$start = [Diagnostics.ProcessStartInfo]::new($Archive)
	$start.UseShellExecute = $false
	$start.ArgumentList.Add("-o$Target")
	$start.ArgumentList.Add('-y')
	$process = [Diagnostics.Process]::Start($start)
	try {
		$process.WaitForExit()
		$code = $process.ExitCode
		if ($code) { throw "PortableGit extraction failed ($code)" }
	} finally {
		$process.Dispose()
	}
}

function Assert-Layout($Dir, $Required, $Binary, $Digest) {
	foreach ($name in $Required) {
		if (![File]::Exists("$Dir/$name")) {
			throw "Incomplete tree at $Dir. Missing $name."
		}
	}
	Assert-Hash "$Dir/$Binary" $Digest
}

function Initialize-Archive($Folder, $Name, $Suffix, $Source, $Hash,
	$Required, $Binary, $Digest) {
	$parent = [Directory]::CreateDirectory("$artifacts/$Folder").FullName
	$target = Join-Path $parent $Name
	$file = "$target$Suffix"
	if ([Directory]::Exists($target)) {
		Assert-Layout $target $Required $Binary $Digest
		if ([File]::Exists($file)) { Assert-Hash $file $Hash }
		Write-Host "Reusing $target"
		return
	}

	Get-Archive "$Source/$Name$Suffix" $file $Hash
	# Publish a complete tree only. Never merge with a previous extraction.
	$tmp = Join-Path $parent ([Path]::GetRandomFileName())
	$temp = [Directory]::CreateDirectory($tmp).FullName
	if ([Path]::GetDirectoryName($temp) -ne $parent -or
	    [Path]::GetDirectoryName($target) -ne $parent) {
		throw "Unexpected extraction path $temp"
	}
	try {
		if ($Suffix -eq '.tar.gz') {
			& "$env:SystemRoot/System32/tar.exe" -xzf $file -C $temp
			$code = $LASTEXITCODE
			if ($code) { throw "SDK extraction failed ($code)" }
		} else {
			Expand-PortableGit $file $temp
		}
		Assert-Layout $temp $Required $Binary $Digest
		[Directory]::Move($temp, $target)
		Write-Host "Prepared $target"
	} finally {
		if ([Directory]::Exists($temp)) {
			[Directory]::Delete($temp, $true)
		}
	}
}

$toolchain = @{
	Folder = 'sdk'
	Name = 'git-sdk-x86_64-minimal'
	Suffix = '.tar.gz'
	Source = $sdk
	Hash = $sdkSha
	Binary = 'ucrt64/bin/gcc.exe'
	Digest = $gccSha
	Required = 'usr/bin/bash.exe', 'usr/bin/make.exe',
		'ucrt64/bin/strip.exe'
}
Initialize-Archive @toolchain

$portable = @{
	Folder = 'portable-base'
	Name = 'PortableGit-2.56.1.2-64-bit'
	Suffix = '.7z.exe'
	Source = $release
	Hash = $gitSha
	Binary = 'ucrt64/bin/git.exe'
	Digest = $exeSha
	Required = 'cmd/git.exe', 'bin/git.exe', 'usr/bin/bash.exe',
		'etc/mtab', 'etc/gitconfig', 'ucrt64/bin/git-lfs.exe',
		'ucrt64/libexec/git-core/git.exe'
}
Initialize-Archive @portable
