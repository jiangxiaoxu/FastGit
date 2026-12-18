#Requires -Version 7.0
using namespace System.IO
using namespace System.IO.Compression

[CmdletBinding()]
param(
	[Parameter(Mandatory)][string] $OutputRoot,
	[string] $SourceArchive
)

$ErrorActionPreference = 'Stop'
$names = & "$PSScriptRoot/Get-PackageNames.ps1"
$repo = [Path]::GetFullPath("$PSScriptRoot/../../..")
$artifacts = "$repo/artifacts"
$base = Get-Item -LiteralPath "$artifacts/portable-base/Portable$($names.SourceRoot)"
$out = [Path]::GetFullPath($OutputRoot, $PWD.ProviderPath)
$prefix = $base.FullName.TrimEnd('\') + '\'
if ("$out\".StartsWith($prefix, 'OrdinalIgnoreCase')) {
	throw 'OutputRoot must be outside the PortableGit base.'
}
[void][Directory]::CreateDirectory($out)
if ([Directory]::GetFileSystemEntries($out).Length) {
	throw "Expected an empty runtime directory at $out"
}

foreach ($name in 'README.portable', 'LICENSE.txt', 'bin/git.exe',
	'cmd/git.exe', 'git-bash.exe', 'usr/bin/bash.exe', 'etc/mtab',
	'etc/gitconfig', 'ucrt64/bin/git-lfs.exe') {
	if (![File]::Exists("$($base.FullName)/$name")) {
		throw "Use an initialized PortableGit base. Missing $name"
	}
}

# This release has three copies of the real Git and two small launchers.
$gitCopies = 'ucrt64/bin/git.exe', 'ucrt64/libexec/git-core/git.exe',
	'ucrt64/libexec/git-core/dlls-copied.exe'
$expected = 'E7A4965B06AA75AC8F1ED6799E19567C30A268E4F12412E748D162C04414D0F0'
foreach ($name in $gitCopies) {
	$path = Join-Path $base.FullName $name
	if ((Get-FileHash -LiteralPath $path).Hash -ne $expected) {
		throw "Expected stock Portable$($names.SourceRoot) at $path"
	}
}

# Write the matching source directly into the private runtime.
$source = "$out/usr/share/fastgit/source.zip"
[void][Directory]::CreateDirectory([Path]::GetDirectoryName($source))
if ($SourceArchive) {
	[File]::Copy([Path]::GetFullPath($SourceArchive, $PWD.ProviderPath), $source)
	[File]::SetAttributes($source, 'Normal')
} else {
	if (!(Test-Path -LiteralPath "$repo/.git")) {
		throw 'Pass -SourceArchive when building from a source ZIP.'
	}
	$stock = Join-Path $base.FullName 'cmd/git.exe'
	$dirty = & $stock -C $repo --no-optional-locks status --porcelain
	$code = $LASTEXITCODE
	if ($code -or $dirty) {
		throw 'Commit the release sources before archiving HEAD.'
	}
	& $stock -C $repo archive --format=zip "--prefix=$($names.SourceRoot)/" `
		"--output=$source" HEAD
	$code = $LASTEXITCODE
	if ($code) { throw "git archive failed ($code)" }
}
if (!(Get-Item -LiteralPath $source).Length) { throw "Empty source archive: $source" }
$zip = [ZipFile]::OpenRead($source)
try {
	$entry = $zip.GetEntry("$($names.SourceRoot)/contrib/fastgit/VERSION")
	if (!$entry) { throw 'Missing FastGit VERSION in the source archive.' }
	$reader = [StreamReader]::new($entry.Open())
	try { $version = $reader.ReadToEnd().Trim() } finally { $reader.Dispose() }
	if ($version -cne $names.Tag) {
		throw "Expected FastGit $($names.Tag) source, found $version."
	}
} finally {
	$zip.Dispose()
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
$git = "$artifacts/native/git.exe"
$client = "$artifacts/managed/client/fastgit-client.dll"
$daemon = "$artifacts/managed/host/fastgit-daemon.exe"
$lfs = "$artifacts/lfs"
$vendor = 'git-lfs-vendor-v3.8.1.tar.gz'
$product = @{
	'ucrt64/bin/git-lfs.exe' = "$lfs/git-lfs.exe"
	'usr/share/fastgit/lfs/LICENSE.md' = "$lfs/LICENSE.md"
	"usr/share/fastgit/lfs/$vendor" = "$lfs/$vendor"
	'usr/share/fastgit/COPYING' = "$repo/COPYING"
	'usr/share/fastgit/dotnet/LICENSE.TXT' = "$runtimeDir/LICENSE.TXT"
	'usr/share/fastgit/dotnet/THIRD-PARTY-NOTICES.TXT' =
		"$runtimeDir/THIRD-PARTY-NOTICES.TXT"
	'README.portable' = "$PSScriptRoot/../PORTABLE.md"
	'ucrt64/libexec/fastgit/fastgit-daemon.exe' = $daemon
	'ucrt64/bin/fastgit-client.dll' = $client
	'ucrt64/libexec/git-core/git-merge-one-file' = "$repo/git-merge-one-file"
}
foreach ($name in $gitCopies) { $product[$name] = $git }

# Skip machine-local post-install files and everything replaced below.
$guide = & "$PSScriptRoot/Get-UpdateGuide.ps1"
$fingerprint = 'ucrt64/libexec/fastgit/fastgit-daemon.build'
$skip = @(
	'etc/hosts', 'etc/networks', 'etc/protocols', 'etc/services'
	'usr/share/fastgit/source.zip', $fingerprint
	$guide.Paths
)
foreach ($item in $base.EnumerateFileSystemInfos('*', 'AllDirectories')) {
	$name = [Path]::GetRelativePath($base.FullName, $item.FullName)
	$name = $name.Replace('\', '/')
	if ($item -is [DirectoryInfo]) {
		[void][Directory]::CreateDirectory("$out/$name")
	} elseif (!$product.ContainsKey($name) -and $name -notin $skip) {
		[File]::Copy($item.FullName, "$out/$name")
	}
}
[File]::SetAttributes("$out/etc/mtab", 'System')
foreach ($name in $product.Keys) {
	$file = Get-Item -LiteralPath $product[$name]
	if ($file -isnot [FileInfo] -or !$file.Length) {
		throw "Expected a non-empty file for $name"
	}
	$target = "$out/$name"
	[void][Directory]::CreateDirectory([Path]::GetDirectoryName($target))
	[File]::Copy($file.FullName, $target)
}
foreach ($name in $guide.Paths) {
	[File]::WriteAllText("$out/$name", $guide.Text)
}

# Build-Setup.ps1 and the updater verify the binaries in this order.
$components = $git, $client, $daemon, "$lfs/git-lfs.exe"
$digests = (Get-FileHash -LiteralPath $components -Algorithm SHA256).Hash
[File]::WriteAllText("$out/$fingerprint", ($digests -join "`n") + "`n")
