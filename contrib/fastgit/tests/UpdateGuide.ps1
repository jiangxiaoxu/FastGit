#requires -Version 7.2
using namespace System.IO

param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$guide = & "$PSScriptRoot/../scripts/Get-UpdateGuide.ps1"
$tag = (& "$PSScriptRoot/../scripts/Get-PackageNames.ps1").Tag
$utf8 = [Text.Encoding]::UTF8

# Never execute an upstream updater, even if both packages shipped it.
foreach ($name in $guide.Paths) {
	$bytes = [File]::ReadAllBytes("$Root/$name")
	if (!$guide.Text.Equals($utf8.GetString($bytes))) {
		throw "Unexpected contents of $name"
	}
}
$core = 'ucrt64/libexec/git-core'
foreach ($dir in 'bin', 'cmd', 'usr/bin', 'ucrt64/bin', $core) {
	$files = [Directory]::EnumerateFiles("$Root/$dir", 'git-update*')
	foreach ($file in $files) {
		$name = [Path]::GetFileName($file)
		if ($name -notmatch '^git-update(-git-for-windows)?(\..*)?$') {
			continue
		}
		if ($guide.Paths -cnotcontains "$dir/$name") {
			throw "Unexpected updater at $file"
		}
	}
}

$sandbox = New-TestSandbox
try {
	$run = @{
		Program = "$Root/cmd/git.exe"
		Directory = $sandbox
		Environment = @{
			PATH = "$Root\cmd;$Root\ucrt64\bin;$Root\usr\bin"
			BASH_ENV = ''
			ENV = ''
			USERPROFILE = $sandbox
			LOCALAPPDATA = $sandbox
			APPDATA = $sandbox
			TEMP = $sandbox
			TMP = $sandbox
		}
	}
	$exec = Invoke-Program @run -Arguments @('--exec-path')
	$path = $utf8.GetString($exec.Stdout).TrimEnd()
	if ([Path]::GetFullPath($path) -ne [Path]::GetFullPath("$Root/$core")) {
		throw "Unexpected Git exec path: $path"
	}
	$url = 'https://github.com/jiangxiaoxu/FastGit/releases/latest'
	foreach ($cmd in 'update-git-for-windows', 'update') {
		$ok = Invoke-Program @run -Arguments @($cmd)
		$text = $utf8.GetString($ok.Stdout)
		if ($ok.Stderr.Length -or ($text -split '\r?\n')[0] -cne
			"FastGit $tag" -or !$text.Contains($url) -or
			!$text.Contains('Manual updates only.') -or
			!$text.Contains('registered FastGit installation') -or
			!$text.Contains('same Git for Windows base') -or
			!$text.Contains('Update EXE or choose Hot update in the installer') -or
			!$text.Contains('portable ZIP into a new directory') -or
			!$text.Contains('cmd\git.exe')) {
			throw "Missing offline instructions from git $cmd"
		}
		$help = Invoke-Program @run -Arguments @($cmd, '-h')
		Assert-ProgramEqual $help $ok "git $cmd -h"
		foreach ($option in '-y', '--yes', '--quiet --gui', '--testing',
			'--check', '--apply', '--unknown', '-h --yes') {
			$query = @($cmd) + $option.Split(' ')
			$bad = Invoke-Program @run -Arguments $query `
				-ExpectedExit 129
			$errorText = $utf8.GetString($bad.Stderr)
			if ($bad.Stdout.Length -or
				!$errorText.EndsWith($text) -or
				!$errorText.StartsWith('error: unsupported')) {
				throw "Expected option error from git $query"
			}
		}
	}
	Write-Host "Verified offline update instructions for FastGit $tag."
} finally {
	Remove-TestSandbox @()
}
