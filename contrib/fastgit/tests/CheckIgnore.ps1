#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$client = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Git = (Get-Item -LiteralPath $Git).FullName
$utf8 = [Text.Encoding]::UTF8

function Assert-CheckIgnore([string[]]$Paths, [int]$Exit = 0) {
	$command = '-c', 'core.ignoreCase=true', 'check-ignore', '-v', '-z', '--stdin'
	$bytes = $utf8.GetBytes(($Paths -join "`0") + "`0")
	$expected = Invoke-Program $Git $command -ExpectedExit $Exit -StdinBytes $bytes
	Assert-ListingIndex "Git check-ignore $Paths"
	$actual = Invoke-Program $client $command -ExpectedExit -1 -StdinBytes $bytes
	Assert-ListingIndex "FastGit check-ignore $Paths"
	Assert-ProgramEqual $actual $expected "check-ignore $Paths"
}

$sandbox = New-TestSandbox
$repo = "$sandbox/work tree"
$index = "$repo/.git/index"
try {
	[void][Directory]::CreateDirectory("$repo/out")
	# Any missed index match becomes visible under the catch-all rule.
	[File]::WriteAllText("$repo/.gitignore", "*`n!keep.tmp`nout/`n")
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main', '--object-format=sha1')
	$oid = '1' * 40
	$entries = @(
		"160000 $oid 3`tconflict"
		"100644 $oid 2`tconflict/file"
		"160000 $oid 1`tfirst"
		"100644 $oid 2`tfirst"
		"100644 $oid 0`tfoo.txt"
		"100644 $oid 0`tfoo/file.tmp"
		"160000 $oid 0`tmod/sub"
		"160000 $oid 2`tsecond"
		"100644 $oid 3`tsecond"
		"100644 $oid 0`tskip"
		"100644 $oid 2`tthird"
		"160000 $oid 3`tthird"
	)
	$null = Invoke-Program $Git @('update-index', '--index-info') -StdinBytes $utf8.GetBytes(($entries -join "`n") + "`n")
	$null = Invoke-Program $Git @('update-index', '--skip-worktree', 'skip')
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)

	# foo.txt sorts between foo and foo/. Only a directory or a gitlink
	# matches a trailing slash, including a gitlink in any conflict stage.
	Assert-CheckIgnore @(
		'foo', 'foo/', 'foo.txt', 'foo.txt/', 'foo/file.tmp', 'foo/new', 'FOO.TXT',
		'mod/sub', 'mod/sub/', 'MOD/sub/child', 'first/', 'second/', 'third/', 'skip',
		':/', ':/foo/file.tmp', 'f*.txt', 'missing?.txt', "一 file`t`n.tmp", 'keep.tmp', 'out/child'
	)
	# A gitlink ancestor takes precedence even over an exact stage-2 file.
	# Keep earlier records and stop at the first submodule error.
	foreach ($path in 'mod/sub/deep/file', 'third/child', 'conflict/file') {
		Assert-CheckIgnore @('before.tmp', $path, 'after.tmp') -Exit 128
	}
	Write-Host 'Index matches and submodule path diagnostics passed.'
} finally {
	Remove-TestSandbox @()
}
