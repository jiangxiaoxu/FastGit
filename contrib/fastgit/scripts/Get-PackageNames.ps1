#Requires -Version 7.0
using namespace System.IO

# Prefix published artifacts only. The installer retains Git's upgrade
# identity and the source directory inside the archive stays stable.
$tag = [File]::ReadAllText("$PSScriptRoot/../VERSION").Trim()
if ($tag -cnotmatch '^\d+\.\d+\.\d+$') {
	throw 'Expected a FastGit version in major.minor.patch form.'
}
$gitVersion = '2.56.1.windows.2'
$version = $gitVersion.Replace('.windows.', '.')
$prefix = "FastGit-$tag"
$gitName = "Git-$version-64-bit"
[pscustomobject]@{
	Tag = $tag
	GitVersion = $gitVersion
	FileVersion = $version
	SourceRoot = $gitName
	Installer = "$prefix-$gitName.exe"
	Update = "$prefix-Update-$gitName.exe"
	Portable = "$prefix-Portable$gitName.zip"
	Source = "$prefix-$gitName-source.zip"
	Checksums = "$prefix-SHA256SUMS"
}
