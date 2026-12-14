#requires -Version 7.2
using namespace System.IO
using namespace System.IO.Compression

param([Parameter(Mandatory)][string]$Dist)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. "$PSScriptRoot/Commands.ps1"

# Never launch the installer. Its upgrade workflow can uninstall the
# current Git even if another destination was given on the command line.
$Dist = (Get-Item -LiteralPath $Dist).FullName
$names = & "$PSScriptRoot/../scripts/Get-PackageNames.ps1"
$gitVersion = $names.GitVersion
$version = $names.FileVersion
$tag = $names.Tag
$installer = Join-Path $Dist $names.Installer
$update = Join-Path $Dist $names.Update
$portable = Join-Path $Dist $names.Portable
$daemon = 'ucrt64/libexec/fastgit/fastgit-daemon'
$sums = [File]::ReadAllLines("$Dist/$($names.Checksums)")
foreach ($artifact in $installer, $update, $portable) {
	$name = [Path]::GetFileName($artifact)
	$hash = (Get-FileHash -LiteralPath $artifact).Hash
	$record = '  ' + [regex]::Escape($name) + '$'
	$lines = @($sums -cmatch $record)
	if ($lines.Count -ne 1 -or $lines[0] -ne "$hash  $name") {
		throw "Expected one matching checksum for $artifact"
	}
}

function Expand-Installer {
	# This release of innounp understands Inno Setup 7.1.1.
	$cache = [Path]::GetFullPath(
		"$PSScriptRoot/../../../artifacts/gfw-installer")
	$archive = Join-Path $cache 'innounp-ui_2_2_14.zip'
	$zipHash =
	'078ddb005aa17e669f0b5545980bff92200f7401418174172dca0d75f9e5d8f0'
	$exeHash =
	'516be0ae6b7d7e402e31e6bc2c9f81f6f0b5552beb68e88676da7af4bd95b16d'
	$file = $archive
	if (![File]::Exists($archive)) {
		$file = Join-Path $sandbox 'innounp.zip'
		$url = 'https://github.com/jrathlev/InnoUnpacker-Windows-GUI' +
			'/releases/download/ui_2_2_14/innounp-2.zip'
		Invoke-WebRequest -Uri $url -OutFile $file -MaximumRetryCount 2
	}
	if ((Get-FileHash -LiteralPath $file).Hash -ne $zipHash) {
		throw "Unexpected innounp archive at $file"
	}
	if ($file -ne $archive) {
		[void][Directory]::CreateDirectory($cache)
		[File]::Copy($file, $archive)
	}
	$tool = Join-Path $sandbox 'innounp.exe'
	$zip = [ZipFile]::OpenRead($file)
	try {
		$entry = $zip.GetEntry('innounp.exe')
		[ZipFileExtensions]::ExtractToFile($entry, $tool)
	} finally { $zip.Dispose() }
	if ((Get-FileHash -LiteralPath $tool).Hash -ne $exeHash) {
		throw "Unexpected innounp executable at $tool"
	}

	[void][Directory]::CreateDirectory($output)
	$options = '-x', '-a', '-m', '-b', '-q', '-o', "-d$output", $installer
	$unpack = Invoke-Program $tool $options $sandbox $isolated `
		-TimeoutMs 180000 -ExpectedExit (-1)
	if ($unpack.ExitCode) {
		$details = [Text.Encoding]::UTF8.GetString(
			$unpack.Stdout + $unpack.Stderr)
		throw "innounp failed ($($unpack.ExitCode)). $details"
	}
}

function Assert-Metadata {
	foreach ($file in $installer, $update) {
		$pe = [Reflection.PortableExecutable.PEReader]::new(
			[File]::OpenRead($file))
		try {
			if ($pe.PEHeaders.CoffHeader.Machine -ne 'Amd64') {
				throw "Expected an x64 executable at $file"
			}
		} finally { $pe.Dispose() }
	}
	$info = [Diagnostics.FileVersionInfo]::GetVersionInfo($installer)
	$parts = $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart,
		$info.FilePrivatePart
	if (($parts -join '.') -ne $version) {
		throw "Wrong installer version. $($info.FileVersion)"
	}
	$title = "FastGit $tag"
	$description = "$title by jiangxiaoxu (based on Git for Windows)"
	$parts = $info.ProductMajorPart, $info.ProductMinorPart,
		$info.ProductBuildPart, $info.ProductPrivatePart
	if (($parts -join '.') -cne "$tag.0" -or
		$info.ProductVersion.Trim() -cne $tag -or
		$info.ProductName.Trim() -cne 'FastGit' -or
		$info.CompanyName.Trim() -cne 'jiangxiaoxu' -or
		$info.FileDescription.Trim() -cne $description) {
		throw "Wrong installer product metadata. $info"
	}

	$script = [File]::ReadAllText("$output/install_script.iss")
	$helper = @($script -split '\r?\n' -match '^Source: .*fastgit-update\.exe')
	if ($helper.Count -ne 1 -or $helper[0] -notmatch 'Flags:[^;]*\bdontcopy\b') {
		throw 'Expected a single temporary update helper'
	}
	$embedded = Join-Path $output '{tmp}/fastgit-update.exe'
	if ((Get-FileHash -LiteralPath $embedded).Hash -ne
		(Get-FileHash -LiteralPath $update).Hash) {
		throw 'Embedded and standalone update executables differ'
	}
	$result = Invoke-Program $update @('--version') $sandbox $isolated
	if ([Text.Encoding]::UTF8.GetString($result.Stdout).TrimEnd() -cne
		"FastGit Update $tag" -or $result.Stderr.Length) {
		throw 'Unexpected standalone update version'
	}
	$setup = @{
		AppId = 'Git'
		AppName = 'FastGit'
		AppPublisher = 'jiangxiaoxu'
		AppVersion = $tag
		AppVerName = "$title (Git for Windows $version)"
		UninstallDisplayName = $title
		DefaultDirName = '{commonpf}\Git'
		DefaultGroupName = 'Git'
	}
	foreach ($key in $setup.Keys) {
		$value = [regex]::Escape($setup[$key])
		$field = '(?m)^\s*' + $key + '\s*=\s*"?' + $value + '"?\s*$'
		if ($script -cnotmatch $field) {
			throw "Expected $key=$($setup[$key]) in setup"
		}
	}
	$gitVersionEntry = 'Subkey: "?Software\\GitForWindows"?; ' +
		'ValueName: "?CurrentVersion"?; .*ValueData: "?' +
		[regex]::Escape($version) + '"?;'
	$fields = @(
		'^\s*Name:\s*"?gitlfs"?\s*;'
		'ValueName:\s*"?InstallPath\b'
		"^Root: HKLM; $gitVersionEntry"
		"^Root: HKCU; $gitVersionEntry"
	)
	foreach ($field in $fields) {
		if ($script -notmatch "(?im)$field") {
			throw "Missing installer metadata matching $field"
		}
	}
	$notes = @($script -split '\r?\n' | Where-Object {
		$_ -match '^Filename: "?\{app\}\\ReleaseNotes\.html"?;'
	})
	$label = 'Description: "?View FastGit release notes"?;'
	if ($notes.Count -ne 1 -or $notes[0] -notmatch $label -or
		$notes[0] -notmatch 'Flags:\s*([^;]+)') {
		throw 'Expected a single release notes action'
	}
	$flags = $Matches[1] -split '\s+'
	foreach ($flag in 'postinstall', 'skipifsilent', 'unchecked') {
		if ($flags -notcontains $flag) {
			throw "Missing release notes flag: $flag"
		}
	}

	# The Explorer components live in the setup records. Pascal code
	# also used to install and remove registry keys for these menus.
	$bytes = [File]::ReadAllBytes("$output/embedded/CompiledCode.bin")
	if ([Text.Encoding]::ASCII.GetString($bytes, 0, 4) -cne 'IFPS') {
		throw 'Expected compiled Pascal code from the installer'
	}
	# Ignore the zero bytes in UTF-16LE strings, at either alignment.
	$code = [Text.Encoding]::ASCII.GetString($bytes).Replace("`0", '')
	if (!$code.Contains('FastGit.stop.')) {
		throw 'Missing FastGit daemon shutdown event in installer'
	}
	if (!$code.Contains('fastgit-update.exe') -or !$code.Contains('--apply')) {
		throw 'Missing FastGit update action in installer'
	}
	if (!$code.Contains('Use Git from Git Bash only') -or
		!$code.Contains('Git from the command line and also from') -or
		$code.Contains('Use Git and optional Unix tools') -or
		$code.Contains('Both Git and the optional Unix tools')) {
		throw 'Expected only BashOnly and Cmd PATH options'
	}
	if (!$code.Contains('Uninstall\Git_is1') -or
		!$code.Contains("$title Uninstall:")) {
		throw 'Expected FastGit branding and Git upgrade identity'
	}
	if ($script -match '(?im)^\s*Name:\s*"?autoupdate"?\s*;' -or
		$code.Contains('Git for Windows Updater')) {
		throw 'Unexpected scheduled upstream updater'
	}
	if (!$code.Contains('&End all Git and daemons...') -or
		$code.Contains('&End selected Git process...')) {
		throw 'Expected a single batch action for Git and its daemons'
	}
	$menus = 'ext\\(shellhere|guihere)|\\shell\\git_(shell|gui)'
	if ($script -match '(?im)^\s*Name:\s*"?ext"?\s*;' -or
		$script -match $menus -or $code -match $menus) {
		throw 'Unexpected Git Explorer integration in installer'
	}
}

function Assert-Payload {
	$files = @(
		'cmd/git.exe', 'bin/git.exe', 'cmd/scalar.exe'
		'cmd/git-gui.exe', 'cmd/gitk.exe'
		'bin/bash.exe', 'bin/sh.exe', 'git-bash.exe', 'git-cmd.exe'
		'ucrt64/bin/git.exe', 'ucrt64/libexec/git-core/git.exe'
		'ucrt64/libexec/git-core/git-merge-one-file'
		'ucrt64/bin/git-update-git-for-windows'
		'ucrt64/libexec/git-core/git-update'
		'ucrt64/libexec/git-core/git-update-git-for-windows'
		'ucrt64/bin/git-lfs.exe'
		'ucrt64/bin/git-credential-manager.exe'
		'ucrt64/bin/fastgit-client.dll', "$daemon.exe", "$daemon.build"
		'ucrt64/share/git/builtins.txt'
		'ucrt64/share/git/git-wrapper.exe'
		'usr/bin/bash.exe', 'usr/bin/sh.exe', 'usr/bin/ssh.exe'
		'usr/bin/perl.exe', 'usr/bin/mintty.exe'
		'usr/share/fastgit/source.zip', 'usr/share/fastgit/COPYING'
		'usr/share/fastgit/lfs/LICENSE.md'
		'usr/share/fastgit/lfs/git-lfs-vendor-v3.8.1.tar.gz'
		'usr/share/fastgit/dotnet/LICENSE.TXT'
		'usr/share/fastgit/dotnet/THIRD-PARTY-NOTICES.TXT'
	)
	$zip = [ZipFile]::OpenRead($portable)
	try {
		# The installer creates git-core DLL links after extraction.
		$dlls = $zip.Entries.FullName -match
			'^(usr|ucrt64)/bin/[^/]+\.dll$'
		$names = ($files + $dlls) | Sort-Object -Unique
		foreach ($name in $names) {
			$entry = $zip.GetEntry($name)
			if (!$entry -or !$entry.Length) {
				throw "Missing portable file $name"
			}
			$stream = $entry.Open()
			try {
				$want = (Get-FileHash -InputStream $stream).Hash
			} finally { $stream.Dispose() }
			$path = Join-Path $root $name
			if ((Get-FileHash -LiteralPath $path).Hash -ne $want) {
				throw "Installer and ZIP differ at $name"
			}
		}
		Write-Host "Matched $($names.Count) payload files to the ZIP."
	} finally { $zip.Dispose() }

	$required = @(
		'ReleaseNotes.html', 'usr/share/git/ReleaseNotes.css'
		'LICENSE.txt', 'cmd/aslr-manager.ps1'
		'etc/package-versions.txt'
		'ucrt64/bin/blocked-file-util.exe', 'ucrt64/bin/wintoast.exe'
		'post-install.bat', 'etc/post-install/01-devices.post'
		'etc/post-install/03-mtab.post'
		'etc/post-install/06-windows-files.post'
	)
	foreach ($name in $required) {
		if (!(Get-Item -LiteralPath "$root/$name").Length) {
			throw "Empty installer dependency $name"
		}
	}
	$notes = [File]::ReadAllText("$root/ReleaseNotes.html")
	if (!$notes.Contains("FastGit $tag by jiangxiaoxu") -or
		!$notes.Contains('Hot update') -or !$notes.Contains('git fastgit report') -or
		!$notes.Contains('git fastgit stats --full --json') -or
		!$notes.Contains('git update') -or
		![File]::Exists("$root/usr/share/fastgit/README.md")) {
		throw 'Missing release documentation'
	}
	$packages = [File]::ReadAllLines("$root/etc/package-versions.txt")
	foreach ($pkg in "git $version-1", 'git-lfs 3.8.1-1') {
		if ($packages -cnotcontains "mingw-w64-ucrt-x86_64-$pkg") {
			throw "Missing $pkg in package-versions.txt"
		}
	}
	foreach ($file in 'README.portable',
		'etc/post-install/13-copy-dlls.post',
		'ucrt64/libexec/git-core/dlls-copied.exe') {
		if ([File]::Exists("$root/$file")) {
			throw "Unexpected portable-only file $file"
		}
	}
}

function Invoke-GitText([string[]]$Arguments) {
	$result = Invoke-Program $git $Arguments $repo $isolated
	[Text.Encoding]::UTF8.GetString($result.Stdout).TrimEnd()
}

function Test-ExtractedGit {
	# Recreate only the directories needed by these local commands.
	# Do not run post-install.bat or read the host Git configuration.
	foreach ($dir in 'dev', 'dev/shm', 'dev/mqueue', 'tmp') {
		[void][Directory]::CreateDirectory("$root/$dir")
	}
	[void][Directory]::CreateDirectory($repo)
	$git = Join-Path $root 'cmd/git.exe'
	$isolated.PATH = "$root\cmd;$($isolated.PATH)"
	$line = Invoke-GitText @('--version')
	$fast = Invoke-GitText @('fastgit', 'version')
	$lfs = Invoke-GitText @('lfs', 'version')
	if ($line -cne "git version $gitVersion (FastGit $tag)" -or
		$fast -cne "FastGit $tag" -or
		!$lfs.StartsWith("git-lfs/3.8.1 (FastGit/$tag; ")) {
		throw "Unexpected component versions. $line, $fast, $lfs"
	}
	& "$PSScriptRoot/UpdateGuide.ps1" -Root $root
	$null = Invoke-GitText @('init', '-q', '-b', 'main')
	try {
		[File]::WriteAllText("$repo/probe.txt", 'data')
		$null = Invoke-GitText @('add', 'probe.txt')
		$query = '--no-optional-locks', 'status', '--porcelain=v1', '-z'
		$hot = Get-HotReadStats {
			if ((Invoke-GitText $query) -cne "A  probe.txt`0") {
				throw 'Incorrect status from installer payload'
			}
			$json = Invoke-GitText @('fastgit', 'stats', '--full', '--json')
			$json | ConvertFrom-Json
		}
		if ($hot.git -ne $git) { throw "Wrong daemon for $git" }
		Write-Host "Extracted Git passed. $line"
	} finally {
		$stop = 'self', 'stop'
		$null = Invoke-Program "$root/$daemon.exe" $stop $repo $isolated
	}
}

$sandbox = New-TestSandbox
$output = Join-Path $sandbox 'setup payload'
$root = Join-Path $output '{app}'
$repo = Join-Path $sandbox "test `u{6d4b}`u{8bd5}"
$isolated = @{
	PATH = "$([Environment]::SystemDirectory);$env:SystemRoot"
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	LOCALAPPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
}
try {
	Expand-Installer
	Assert-Metadata
	Assert-Payload
	Test-ExtractedGit
} finally {
	Remove-TestSandbox @()
}
