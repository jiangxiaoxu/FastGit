#Requires -Version 7.0
using namespace System.IO

$ErrorActionPreference = 'Stop'
$names = & "$PSScriptRoot/Get-PackageNames.ps1"
$template = [File]::ReadAllText("$PSScriptRoot/update-guide.sh")
[pscustomobject]@{
	# Keep both upstream entry points. Also put the full name in
	# Git's exec path, ahead of any other Git installation on PATH.
	Paths = @(
		'ucrt64/bin/git-update-git-for-windows'
		'ucrt64/libexec/git-core/git-update'
		'ucrt64/libexec/git-core/git-update-git-for-windows'
	)
	Text = $template.Replace("`r`n", "`n").Replace('@VERSION@', $names.Tag)
}
