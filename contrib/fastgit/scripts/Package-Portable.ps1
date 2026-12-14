#Requires -Version 7.0
using namespace System.IO
using namespace System.IO.Compression

[CmdletBinding()]
param(
	[Parameter(Mandatory)][string] $GitExe,
	[Parameter(Mandatory)][string] $ClientDll,
	[Parameter(Mandatory)][string] $FastGitExe,
	[Parameter(Mandatory)][string] $LfsDirectory,
	[string] $BaseDirectory,
	[string] $SourceArchive,
	[string] $OutputDirectory = "$PSScriptRoot/../../../artifacts/dist"
)

$ErrorActionPreference = 'Stop'
$names = & "$PSScriptRoot/Get-PackageNames.ps1"
if (!$BaseDirectory) {
	$cache = "$PSScriptRoot/../../../artifacts/portable-base"
	$BaseDirectory = "$cache/Portable$($names.SourceRoot)"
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
	[void][Directory]::CreateDirectory("$repo/artifacts/source")
	$SourceArchive = "$repo/artifacts/source/$($names.Source)"
	& $stock -C $repo archive --format=zip "--prefix=$($names.SourceRoot)/" `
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
$lfs = Get-Item -LiteralPath "$LfsDirectory/git-lfs.exe"
$vendor = 'git-lfs-vendor-v3.8.1.tar.gz'
$components = $GitExe, $ClientDll, $FastGitExe, $lfs.FullName
$digests = (Get-FileHash -LiteralPath $components -Algorithm SHA256).Hash
[File]::WriteAllText($buildName, ($digests -join "`n") + "`n")
$product = [ordered]@{
	'ucrt64/bin/git-lfs.exe' = $lfs
	'usr/share/fastgit/lfs/LICENSE.md' =
		Get-Item -LiteralPath "$LfsDirectory/LICENSE.md"
	"usr/share/fastgit/lfs/$vendor" =
		Get-Item -LiteralPath "$LfsDirectory/$vendor"
	'usr/share/fastgit/source.zip' = Get-Item -LiteralPath $SourceArchive
	'usr/share/fastgit/COPYING' = Get-Item -LiteralPath "$repo/COPYING"
	'usr/share/fastgit/dotnet/LICENSE.TXT' =
		Get-Item -LiteralPath "$runtimeDir/LICENSE.TXT"
	'usr/share/fastgit/dotnet/THIRD-PARTY-NOTICES.TXT' =
		Get-Item -LiteralPath "$runtimeDir/THIRD-PARTY-NOTICES.TXT"
	'ucrt64/libexec/fastgit/fastgit-daemon.build' =
		Get-Item -LiteralPath $buildName
	'README.portable' = Get-Item -LiteralPath "$PSScriptRoot/../PORTABLE.md"
	'ucrt64/libexec/fastgit/fastgit-daemon.exe' =
		Get-Item -LiteralPath $FastGitExe
	'ucrt64/bin/fastgit-client.dll' = Get-Item -LiteralPath $ClientDll
	'ucrt64/libexec/git-core/git-merge-one-file' =
		Get-Item -LiteralPath "$repo/git-merge-one-file"
}
$git = Get-Item -LiteralPath $GitExe
# This release has three copies of the real Git and two small launchers.
$expected = 'E7A4965B06AA75AC8F1ED6799E19567C30A268E4F12412E748D162C04414D0F0'
foreach ($name in 'ucrt64/bin/git.exe', 'ucrt64/libexec/git-core/git.exe',
	'ucrt64/libexec/git-core/dlls-copied.exe') {
	$path = Join-Path $base.FullName $name
	if ((Get-FileHash -LiteralPath $path).Hash -ne $expected) {
		throw "Expected stock Portable$($names.SourceRoot) at $path"
	}
	$product[$name] = $git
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
foreach ($name in $product.Keys) {
	if ($product[$name] -isnot [FileInfo] -or !$product[$name].Length) {
		throw "Expected a non-empty file for $name"
	}
	$full[$name] = $product[$name]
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

$file = Join-Path $out $names.Portable
$temp = "$file.$([guid]::NewGuid()).tmp"
$guideFile = "$buildName.update"
try {
	$guide = & "$PSScriptRoot/Get-UpdateGuide.ps1"
	[File]::WriteAllText($guideFile, $guide.Text)
	foreach ($name in $guide.Paths) {
		$full[$name] = Get-Item -LiteralPath $guideFile
	}
	Write-PortableZip $temp $full
	$hash = (Get-FileHash -LiteralPath $temp).Hash.ToLowerInvariant()

	# Re-extract from the ZIP so the build tests use the shipped payload.
	$tree = Join-Path $out ([Path]::GetFileNameWithoutExtension($file))
	$mtab = "$tree/etc/mtab"
	if ([File]::Exists($mtab)) {
		[File]::SetAttributes($mtab, 'Normal')
	}
	try {
		[ZipFile]::ExtractToDirectory($temp, $tree, $true)
	} finally {
		if ([File]::Exists($mtab)) {
			[File]::SetAttributes($mtab, 'System')
		}
	}
	[File]::Move($temp, $file, $true)
	$line = "$hash  $($names.Portable)"
	[File]::WriteAllText("$out/$($names.Checksums)", $line + "`n")
	"Portable root: $tree"
	$line
} finally {
	[File]::Delete($guideFile)
	[File]::Delete($buildName)
	[File]::Delete($temp)
}
