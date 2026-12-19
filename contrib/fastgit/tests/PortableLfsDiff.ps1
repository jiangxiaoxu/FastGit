#requires -Version 7.2
using namespace System.IO
using namespace System.Text

param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$Exe = "$Root/cmd/git.exe"
$sandbox = New-TestSandbox
$repo = "$sandbox/LFS diff"
$isolated = @{
	PATH = "$Root\cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
}

try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Exe @('init', '-q', '-b', 'main') $repo $isolated
	$null = Invoke-Program $Exe @('lfs', 'install', '--local') $repo $isolated
	[File]::WriteAllText("$repo/.gitattributes", "*.bin filter=lfs diff=lfs merge=lfs -text`n*.gate filter=gate -text`n")
	[File]::WriteAllText("$repo/a.bin", 'base')
	[File]::WriteAllText("$repo/z.gate", 'base')
	$null = Invoke-Program $Exe @('add', '--', '.gitattributes', 'a.bin', 'z.gate') $repo $isolated
	$index = (Get-FileHash -LiteralPath "$repo/.git/index").Hash

	$data = [byte[]]::new(8193)
	[Random]::new(527).NextBytes($data)
	$oid = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($data)).ToLowerInvariant()
	$media = ".git/lfs/objects/$($oid.Substring(0, 2))/$($oid.Substring(2, 2))/$oid"
	$diff = '--no-optional-locks', 'diff', '--no-textconv', '-p', '--', 'a.bin'

	# A literal pointer needs no local media.
	$pointer = "version https://git-lfs.github.com/spec/v1`noid sha256:$oid`nsize $($data.Length)`n"
	[File]::WriteAllText("$repo/a.bin", $pointer)
	$result = Invoke-Program $Exe $diff $repo $isolated
	if ($result.Stderr.Length -or ![Encoding]::UTF8.GetString($result.Stdout).Contains("+oid sha256:$oid") -or
		[File]::Exists("$repo/$media") -or [File]::ReadAllText("$repo/a.bin") -cne $pointer) {
		throw 'Unexpected diff for a pointer without local media'
	}

	# Run between the initial clean and patch generation, after verifying the new object.
	[File]::WriteAllBytes("$repo/a.bin", $data)
	[File]::WriteAllText("$repo/z.gate", 'changed')
	$gate = "cmp -s a.bin $media && printf X >$media && cat"
	$command = @('-c', 'filter.gate.required=true', '-c', "filter.gate.clean=$gate") + $diff + 'z.gate'
	$result = Invoke-Program $Exe $command $repo $isolated -ExpectedExit 128
	$errorText = [Encoding]::UTF8.GetString($result.Stderr)
	if ($result.Stdout.Length -or !$errorText.Contains("Files don't match") -or !$errorText.Contains($oid) -or
		[File]::ReadAllText("$repo/$media") -cne 'X') {
		throw "Expected diff to report the truncated LFS object. $errorText"
	}
	if ((Get-FileHash -LiteralPath "$repo/.git/index").Hash -cne $index -or
		(Get-FileHash -LiteralPath "$repo/a.bin").Hash -ine $oid -or
		[File]::ReadAllText("$repo/z.gate") -cne 'changed') {
		throw 'LFS diff modified the index or working files'
	}
	Write-Output 'LFS diff pointer and truncated media checks passed.'
} finally {
	Remove-TestSandbox @($repo)
}
