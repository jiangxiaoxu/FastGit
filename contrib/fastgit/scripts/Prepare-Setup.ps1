#Requires -Version 7.0
using namespace System.IO

[CmdletBinding()]
param(
	[Parameter(Mandatory)][string] $CacheRoot,
	[Parameter(Mandatory)][string] $PortableRoot,
	[Parameter(Mandatory)][string] $OutputRoot
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if (!$IsWindows) { throw 'Use PowerShell 7 on Windows.' }
[void][Directory]::CreateDirectory($OutputRoot)
if ([Directory]::EnumerateFileSystemEntries($OutputRoot) |
    Select-Object -First 1) {
	throw "Expected an empty setup staging directory at $OutputRoot."
}

# An incomplete download must never replace an offline build input.
function Get-SetupFile([string] $Url, [string] $File, [string] $Hash) {
	$path = $File
	$temp = "$File.$([guid]::NewGuid()).tmp"
	try {
		if (![File]::Exists($File)) {
			$parent = [Path]::GetDirectoryName($File)
			[void][Directory]::CreateDirectory($parent)
			$path = $temp
			Write-Host "Downloading $Url"
			Invoke-WebRequest -Uri $Url -OutFile $temp `
				-MaximumRetryCount 2
		}
		$actual = (Get-FileHash -LiteralPath $path).Hash
		if ($actual -ne $Hash) {
			throw "Bad SHA256 for $File. Wanted $Hash, got $actual."
		}
		if ($path -eq $temp) { [File]::Move($temp, $File) }
	} finally {
		[File]::Delete($temp)
	}
}

$commit = 'a648f79df5fca59d713df85a89a2620f62ee3ff3'
$archive = 'https://codeload.github.com/git-for-windows/build-extra'
$source = "$CacheRoot/build-extra-$commit.tar.gz"
$hash = '5DA18D01B5BB896349D7F7EBCA4D245989B82D4467162F06044D879A4B28B624'
Get-SetupFile "$archive/legacy.tar.gz/$commit" $source $hash

# Extract from the verified archive, leaving cached sources untouched.
$files = 'installer', 'git.ico', 'gpl-2.0.rtf', 'LICENSE.txt',
	'aslr-manager.ps1', 'post-install.bat', 'ReleaseNotes.css',
	'ReleaseNotes.md', 'render-release-notes.sh'
$prefix = 'git-for-windows-build-extra-' + $commit.Substring(0, 7)
$entries = foreach ($file in $files) { "$prefix/$file" }
& "$env:SystemRoot/System32/tar.exe" -xzf $source -C $OutputRoot `
	--strip-components=1 @entries
$code = $LASTEXITCODE
if ($code) { throw "build-extra extraction failed ($code)" }

# The SFX runs post-install.bat. Windows tar cannot decode its LZMA lc=8.
$github = 'https://github.com'
$tools = "$github/ip7z/7zip/releases/download/26.06"
$sevenZip = "$CacheRoot/7zr-26.06.exe"
$hash = 'E80DB2DAD715A6C5ADABE292D31ED54E11F4E9B99CA349827B50573B175891BC'
Get-SetupFile "$tools/7zr.exe" $sevenZip $hash

$release = "$github/git-for-windows/git/releases/download/v2.56.1.windows.2"
$base = [Path]::GetFullPath("$PSScriptRoot/../../../artifacts/portable-base")
$name = 'PortableGit-2.56.1.2-64-bit.7z.exe'
$hash = '61C3B2828A05E801C8B0F70ABFD6DF3D8AF8C25DFD117D96AADB28F6F326F391'
Get-SetupFile "$release/$name" "$base/$name" $hash
$tree = Join-Path $OutputRoot 'tree'
& $sevenZip x -y -bso0 "-o$tree" "$base/$name"
$code = $LASTEXITCODE
if ($code) { throw "PortableGit extraction failed ($code)" }

# The installer includes WinToast. Its package list was published after
# the build-extra commit used to build this release.
$raw = 'https://raw.githubusercontent.com/git-for-windows'
$sdk = "$raw/git-sdk-64/3b6e9481753a1ccbd02dfe788609486094e03dc6"
$extras = "$CacheRoot/sdk-3b6e9481"
$hash = '67B48A6FD8DD994DBC0472ED6687D1EA85605F57371DD0A7D1561A671DBBE426'
Get-SetupFile "$sdk/ucrt64/bin/wintoast.exe" "$extras/wintoast.exe" $hash
[File]::Copy("$extras/wintoast.exe", "$tree/ucrt64/bin/wintoast.exe")

$versions = "$raw/build-extra/89df82fdd882b2c1690500933015c92115dddf3a"
$name = 'package-versions-2.56.1.2.txt'
$hash = 'FF1454274579ADDBAA355C71A4A1CB17A728731E968BF778396C1083B4EDE63E'
Get-SetupFile "$versions/versions/$name" "$CacheRoot/$name" $hash
[File]::Copy("$CacheRoot/$name", "$OutputRoot/installer/package-versions.txt")

$tag = [File]::ReadAllText("$PSScriptRoot/../VERSION").Trim()
$notes = "$OutputRoot/ReleaseNotes.md"
$description = @"
## FastGit $tag by jiangxiaoxu

This independent build of Git for Windows shares an in-memory worktree
cache across compatible editors and terminals. The cache starts on
demand. Use **git fastgit stats** to compare the client and daemon
versions and inspect the cache. Scripts that need every counter can
use **git fastgit stats --full --json**. Use **git fastgit report**
to review recent status scans. The daemon normally keeps its cache
and watches while idle. In a small worktree under a temporary directory,
it can exit after five idle minutes. Use **git fastgit cache invalidate**
to clear the cache and watches or **git fastgit stop** to stop the daemon.

For compatible FastGit installations on the same Git for Windows base,
choose **Hot update** or run this installer with **/HOTUPDATE**. Run **git update**
for manual update instructions. This installer adds
no scheduled updater or Explorer context menu commands. See the
[user guide](usr/share/fastgit/README.md) for details.
The upstream release notes follow.

## Introduction
"@
$text = [File]::ReadAllText($notes).Replace('## Introduction', $description)
[File]::WriteAllText($notes, $text)

# Only the renderer needs Markdown. Use the staged PortableGit shell and
# Perl, with no system Git or pacman on the child process's search path.
$hash = '634D3F2CDD37A9AF552ECB656E6C9A0CB9B6A7C27CE4E72746E387DDA438D259'
Get-SetupFile "$sdk/usr/bin/markdown" "$extras/markdown" $hash
[File]::Copy("$extras/markdown", "$OutputRoot/markdown")
Push-Location -LiteralPath $OutputRoot
try {
	$render = 'export PATH="$PWD:/usr/bin"; exec /usr/bin/sh ' +
		'./render-release-notes.sh --css usr/share/git/ ' +
		'--output installer'
	& "$PortableRoot/usr/bin/sh.exe" -c $render
	$code = $LASTEXITCODE
	if ($code) { throw "Release notes rendering failed ($code)" }
} finally {
	Pop-Location
}
