#Requires -Version 7.0
using namespace System.IO
using namespace System.IO.Compression

[CmdletBinding()]
param(
	[Parameter(Mandatory)][string] $GitExe,
	[Parameter(Mandatory)][string] $ClientDll,
	[Parameter(Mandatory)][string] $FastGitExe,
	[string] $BaseDirectory,
	[string] $SourceArchive,
	[string] $OutputDirectory = "$PSScriptRoot/../../../artifacts/dist"
)

$ErrorActionPreference = 'Stop'
$version = '2.56.1.2-64-bit'
if (!$BaseDirectory) {
	$cache = "$PSScriptRoot/../../../artifacts/portable-base"
	$BaseDirectory = "$cache/PortableGit-$version"
}
$base = Get-Item -LiteralPath $BaseDirectory
$out = [Path]::GetFullPath($OutputDirectory, $PWD.ProviderPath)
$prefix = $base.FullName.TrimEnd('\') + '\'
if ("$out\".StartsWith($prefix, 'OrdinalIgnoreCase')) {
	throw 'OutputDirectory must be outside the PortableGit base.'
}

$repo = [Path]::GetFullPath("$PSScriptRoot/../../..")
[void][Directory]::CreateDirectory($out)

# Keep matching source and runtime notices inside each redistributable.
if (!$SourceArchive) {
	if (![Directory]::Exists("$repo/.git")) {
		throw 'Pass -SourceArchive when building from a source ZIP.'
	}
	$stock = Join-Path $base.FullName 'cmd/git.exe'
	$dirty = & $stock -C $repo --no-optional-locks status --porcelain
	$code = $LASTEXITCODE
	if ($code -or $dirty) {
		throw 'Commit the release sources before archiving HEAD.'
	}
	$SourceArchive = "$out/FastGit-$version-source.zip"
	& $stock -C $repo archive --format=zip "--prefix=FastGit-$version/" `
		"--output=$SourceArchive" HEAD
	$code = $LASTEXITCODE
	if ($code) { throw "git archive failed ($code)" }
}
$assets = "$repo/contrib/fastgit/src/FastGit/obj/project.assets.json"
$restore = [File]::ReadAllText($assets) | ConvertFrom-Json -AsHashtable
$packages = $restore.project.restore.packagesPath
$deps = $restore.project.frameworks['net10.0'].downloadDependencies
$runtime = $deps | Where-Object name -eq `
	'Microsoft.NETCore.App.Runtime.NativeAOT.win-x64'
if (!$runtime) { throw 'Publish both NativeAOT targets first.' }
$runtimeVersion = $runtime.version.TrimStart('[').Split(',')[0]
$runtimeDir = [Path]::Combine($packages, $runtime.name, $runtimeVersion)
$buildName = "$out/fastgit.$([guid]::NewGuid()).build"
$components = $GitExe, $ClientDll, $FastGitExe
$digests = (Get-FileHash -LiteralPath $components -Algorithm SHA256).Hash
[File]::WriteAllText($buildName, ($digests -join "`n") + "`n")
$overlay = [ordered]@{
	'usr/share/fastgit/source.zip' = Get-Item -LiteralPath $SourceArchive
	'usr/share/fastgit/COPYING' = Get-Item -LiteralPath "$repo/COPYING"
	'usr/share/fastgit/dotnet/LICENSE.TXT' =
		Get-Item -LiteralPath "$runtimeDir/LICENSE.TXT"
	'usr/share/fastgit/dotnet/THIRD-PARTY-NOTICES.TXT' =
		Get-Item -LiteralPath "$runtimeDir/THIRD-PARTY-NOTICES.TXT"
	'cmd/fastgit.build' = Get-Item -LiteralPath $buildName
	'FASTGIT.md' = Get-Item -LiteralPath "$PSScriptRoot/../PORTABLE.md"
	'cmd/fastgit.exe' = Get-Item -LiteralPath $FastGitExe
	'ucrt64/bin/fastgit-client.dll' = Get-Item -LiteralPath $ClientDll
}
$git = Get-Item -LiteralPath $GitExe
# This release has three copies of the real Git and two small launchers.
$expected = 'E7A4965B06AA75AC8F1ED6799E19567C30A268E4F12412E748D162C04414D0F0'
foreach ($name in 'ucrt64/bin/git.exe', 'ucrt64/libexec/git-core/git.exe',
	'ucrt64/libexec/git-core/dlls-copied.exe') {
	$path = Join-Path $base.FullName $name
	if ((Get-FileHash -LiteralPath $path).Hash -ne $expected) {
		throw "Expected stock PortableGit-$version at $path"
	}
	$overlay[$name] = $git
}

# PortableGit post-install copies these files from the build machine.
$local = 'etc/hosts', 'etc/networks', 'etc/protocols', 'etc/services'
$full = [ordered]@{}
foreach ($item in $base.EnumerateFileSystemInfos('*', 'AllDirectories')) {
	$name = [Path]::GetRelativePath($base.FullName, $item.FullName)
	$name = $name.Replace('\', '/')
	if ($name -in $local) { continue }
	if ($item -is [DirectoryInfo]) { $name += '/' }
	$full[$name] = $item
}
foreach ($name in 'README.portable', 'LICENSE.txt', 'bin/git.exe',
	'cmd/git.exe', 'git-bash.exe', 'usr/bin/bash.exe', 'etc/mtab',
	'etc/gitconfig', 'ucrt64/bin/git-lfs.exe') {
	if (!$full.Contains($name)) {
		throw "Use an initialized PortableGit base. Missing $name"
	}
}
foreach ($name in $overlay.Keys) {
	if ($overlay[$name] -isnot [FileInfo] -or !$overlay[$name].Length) {
		throw "Expected a non-empty file for $name"
	}
	$full[$name] = $overlay[$name]
}

function Write-PortableZip($path, $files) {
	$zip = [ZipFile]::Open($path, 'Create')
	try {
		foreach ($name in $files.Keys) {
			$item = $files[$name]
			if ($item -is [DirectoryInfo]) {
				$e = $zip.CreateEntry($name)
				$e.LastWriteTime = $item.LastWriteTime
			} else {
				$e = [ZipFileExtensions]::CreateEntryFromFile(
					$zip, $item.FullName, $name)
			}
			$e.ExternalAttributes = [int]$item.Attributes
		}
	} finally {
		$zip.Dispose()
	}
}

$portable = "FastGit-$version-portable"
$archives = [ordered]@{
	"$portable.zip" = $full
	"FastGit-$version-overlay.zip" = $overlay
}
$temp = ".$([guid]::NewGuid()).tmp"
try {
	$sums = foreach ($name in $archives.Keys) {
		$path = "$out/$name$temp"
		Write-PortableZip $path $archives[$name]
		$hash = (Get-FileHash -LiteralPath $path).Hash
		"$($hash.ToLowerInvariant())  $name"
	}

	# Never package an existing test tree. Refresh it from the new ZIP.
	$tree = "$out/$portable"
	$mtab = "$tree/etc/mtab"
	if ([File]::Exists($mtab)) {
		[File]::SetAttributes($mtab, 'Normal')
	}
	try {
		[ZipFile]::ExtractToDirectory("$tree.zip$temp", $tree, $true)
	} finally {
		# MSYS recognizes its /proc/mounts link by the System bit.
		if ([File]::Exists($mtab)) {
			[File]::SetAttributes($mtab, 'System')
		}
	}

	foreach ($name in $archives.Keys) {
		[File]::Move("$out/$name$temp", "$out/$name", $true)
	}
	if ([Path]::GetDirectoryName([Path]::GetFullPath($SourceArchive)) -eq $out) {
		$sourceHash = (Get-FileHash -LiteralPath $SourceArchive).Hash
		$sums += $sourceHash.ToLowerInvariant() + '  ' +
			[Path]::GetFileName($SourceArchive)
	}
	[File]::WriteAllText("$out/SHA256SUMS", ($sums -join "`n") + "`n")
	"Portable root: $tree"
	$sums
} finally {
	[File]::Delete($buildName)
	foreach ($name in $archives.Keys) {
		[File]::Delete("$out/$name$temp")
	}
}
