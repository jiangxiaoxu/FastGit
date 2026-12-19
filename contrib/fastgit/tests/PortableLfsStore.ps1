#requires -Version 7.2
using namespace System.IO

param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$git = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
$sandbox = New-TestSandbox
$repo = "$sandbox/store"
$bare = "$sandbox/remote.git"
$isolated = @{
	PATH = "$Root\cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	LOCALAPPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
}

function Invoke-StoreGit([string[]]$Arguments, [hashtable]$Extra = @{}, [switch]$Fail) {
	$result = Invoke-Program $git $Arguments $repo ($isolated + $Extra) -ExpectedExit -1
	$errorText = [Text.Encoding]::UTF8.GetString($result.Stderr)
	if ($Fail) {
		if (!$result.ExitCode -or !$errorText.Trim()) {
			throw "Expected git $Arguments to report failure, got $($result.ExitCode). $errorText"
		}
	} elseif ($result.ExitCode) {
		throw "git $Arguments exited $($result.ExitCode). $errorText"
	}
	$result
}

function Assert-ProtectedFailure([string[]]$Arguments, [string]$Name) {
	$before = Invoke-StoreGit @('ls-files', '--stage', '--debug', '-z')
	$hash = (Get-FileHash -LiteralPath "$repo/$Name").Hash
	$null = Invoke-StoreGit $Arguments -Fail
	if ((Get-FileHash -LiteralPath "$repo/$Name").Hash -ne $hash) {
		throw "git $Arguments changed the worktree file for $Name"
	}
	$after = Invoke-StoreGit @('ls-files', '--stage', '--debug', '-z')
	Assert-ProgramEqual $after $before "git $Arguments index"
}

try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-StoreGit @('init', '-q', '-b', 'main')
	$null = Invoke-StoreGit @('init', '-q', '--bare', $bare)
	$null = Invoke-StoreGit @('remote', 'add', 'origin', [uri]::new($bare).AbsoluteUri)
	[File]::WriteAllText("$repo/.gitattributes", "*.bin filter=lfs diff=lfs merge=lfs -text`n")
	$good = [Text.Encoding]::ASCII.GetBytes("verified local media`n")
	$oid = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($good)).ToLowerInvariant()
	$relative = "lfs/objects/$($oid.Substring(0,2))/$($oid.Substring(2,2))/$oid"
	$media = "$repo/.git/$relative"
	$prefix = "version https://git-lfs.github.com/spec/v1`noid sha256:$oid`nsize "
	$pointer = "$prefix$($good.Length)`n"
	$file = "$repo/a.bin"
	[File]::WriteAllText($file, $pointer)
	[File]::WriteAllText("$repo/zero.bin", "${prefix}0`n")
	[File]::WriteAllText("$repo/short.bin", "$prefix$($good.Length - 1)`n")
	# Stage the literal pointers before enabling filters.
	$null = Invoke-StoreGit @('add', '--', '.gitattributes', '*.bin')
	$null = Invoke-StoreGit @('-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm', 'Shared LFS media')
	$null = Invoke-StoreGit @('lfs', 'install', '--local')

	# Git honors GIT_COMMON_DIR. LFS derives the store from the private gitdir.
	$privateDir = "$sandbox/private"
	foreach ($dir in $privateDir, "$repo/.git", $bare) {
		[void][Directory]::CreateDirectory([Path]::GetDirectoryName("$dir/$relative"))
	}
	[File]::Copy("$repo/.git/HEAD", "$privateDir/HEAD")
	[File]::Copy("$repo/.git/index", "$privateDir/index")
	[File]::WriteAllBytes("$privateDir/$relative", $good)
	$bad = $good.Clone()
	$bad[0] = $bad[0] -bxor 1
	[File]::WriteAllBytes($media, $bad)
	[File]::Delete($file)
	$split = @{ GIT_DIR = $privateDir; GIT_COMMON_DIR = "$repo/.git"; GIT_WORK_TREE = $repo }
	$null = Invoke-StoreGit @('restore', '--', 'a.bin') $split
	if ((Get-FileHash -LiteralPath $file).Hash -ne $oid) {
		throw 'restore used the wrong LFS store with GIT_COMMON_DIR'
	}

	[File]::WriteAllText($file, $pointer)
	Assert-ProtectedFailure @('lfs', 'checkout', 'a.bin') 'a.bin'
	Assert-ProtectedFailure @('lfs', 'pull', '--include=a.bin', 'origin') 'a.bin'
	[File]::WriteAllBytes("$repo/new.bin", $good)
	Assert-ProtectedFailure @('add', '--', 'new.bin') 'new.bin'

	# A genuinely truncated object can still be replaced from a local remote.
	[File]::WriteAllBytes("$bare/$relative", $good)
	[File]::WriteAllBytes($media, [byte[]]@(1))
	$null = Invoke-StoreGit @('lfs', 'pull', '--include=a.bin', 'origin')
	if ((Get-FileHash -LiteralPath $media).Hash -ne $oid -or
		(Get-FileHash -LiteralPath $file).Hash -ne $oid) {
		throw 'LFS pull did not recover truncated media'
	}

	[File]::Delete("$bare/$relative")
	$extra = @{}
	if ([DriveInfo]::new([Path]::GetPathRoot($repo)).DriveFormat -eq 'ReFS') {
		$extra.GIT_LFS_SKIP_SMUDGE = '1'
	}
	foreach ($name in 'zero.bin', 'short.bin') {
		Assert-ProtectedFailure @('lfs', 'checkout', $name) $name
		if ((Get-FileHash -LiteralPath $media).Hash -ne $oid) {
			throw "LFS checkout damaged valid media for $name"
		}
		[File]::Delete("$repo/$name")
		$null = Invoke-StoreGit @('restore', '--', $name) $extra -Fail
		if ([File]::Exists("$repo/$name") -or (Get-FileHash -LiteralPath $media).Hash -ne $oid) {
			throw "Incorrect size in $name created a work file or damaged valid media"
		}
	}
	Write-Host 'Portable LFS store checks passed.'
} finally {
	Remove-TestSandbox @($repo)
}
