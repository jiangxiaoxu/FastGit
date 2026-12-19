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
$repo = "$sandbox/selection"
$isolated = @{
	PATH = "$Root\cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
}

function Invoke-SelectionGit([string[]]$Arguments, [string]$Stdin = '') {
	$result = Invoke-Program $git $Arguments $repo $isolated ([Text.Encoding]::UTF8.GetBytes($Stdin))
	[Text.Encoding]::UTF8.GetString($result.Stdout)
}

function Assert-LfsFailure([string]$Command, [string]$Pattern) {
	$result = Invoke-Program $git @('lfs', $Command) $repo $isolated -ExpectedExit -1
	$message = [Text.Encoding]::UTF8.GetString($result.Stderr)
	if (!$result.ExitCode -or $message -notmatch $Pattern) {
		throw "Expected lfs $Command failure matching [$Pattern], got $($result.ExitCode) $message"
	}
}

try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-SelectionGit @('init', '-q', '-b', 'main')
	$null = Invoke-SelectionGit @('lfs', 'install', '--local')
	[File]::WriteAllText("$repo/.gitattributes", "*.bin filter=lfs -text`n")
	foreach ($stage in 1..3) {
		[File]::WriteAllText("$repo/$stage.bin", "content$stage-" * 520)
	}
	$null = Invoke-SelectionGit @('add', '--', '.gitattributes', '1.bin', '2.bin', '3.bin')
	$null = Invoke-SelectionGit @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
		'commit', '-qm', 'LFS stages')
	$blobs = (Invoke-SelectionGit @('ls-files', '--format=%(objectname)', '--', '*.bin')).Trim() -split "`n"
	$pointer = Invoke-SelectionGit @('cat-file', 'blob', $blobs[2])
	$media = [File]::ReadAllText("$repo/3.bin")
	$live = "$repo/live.bin"

	# A new entry has no cached stat data. Allow reads but prevent the final index rename.
	$null = Invoke-SelectionGit @('update-index', '--index-info') "100644 $($blobs[2])`tlive.bin`n"
	$index = "$repo/.git/index"
	$before = (Get-FileHash -LiteralPath $index).Hash
	$held = [File]::Open($index, 'Open', 'Read', 'Read')
	try {
		Assert-LfsFailure checkout 'updating the Git index|update-index|write new index'
	} finally {
		$held.Dispose()
	}
	if ([File]::ReadAllText($live) -cne $media -or (Get-FileHash -LiteralPath $index).Hash -cne $before) {
		throw 'Expected checkout to expand live.bin and fail only at index publication'
	}

	# Simulate a transfer that selected the previous blob before the user
	# staged a new one. No shared proof is needed to protect the index.
	$refresh = 'update-index', '-q', '--unmerged', '--refresh', '-z', '--stdin'
	$guard = $isolated + @{ FASTGIT_LFS_INDEX = '1' }
	$stale = [Text.Encoding]::UTF8.GetBytes("100644,$($blobs[0]),live.bin`0")
	$result = Invoke-Program $git $refresh $repo $guard $stale -ExpectedExit 128
	if ([Text.Encoding]::UTF8.GetString($result.Stderr) -notmatch 'index entry changed.*live\.bin' -or
		(Get-FileHash -LiteralPath $index).Hash -cne $before) {
		throw 'A stale LFS refresh overwrote the staged entry'
	}

	$entries = foreach ($stage in 1..3) {
		"100644 $($blobs[$stage - 1]) $stage`tchosen.bin`n"
	}
	$null = Invoke-SelectionGit @('update-index', '--index-info') ($entries -join '')
	$chosen = "$repo/chosen.bin"
	[File]::WriteAllText($chosen, $pointer)
	$stageQuery = 'ls-files', '--stage', '-z'
	$stages = Invoke-SelectionGit $stageQuery
	foreach ($command in 'checkout', 'pull', 'export') {
		if ($command -eq 'export') {
			$null = Invoke-SelectionGit @('lfs', 'checkout', '--to', 'out', '--theirs', 'chosen.bin')
			if ([File]::ReadAllText("$repo/out") -cne $media) { throw 'Incorrect stage 3 export' }
		} elseif ($command -eq 'checkout') {
			$null = Invoke-SelectionGit @('lfs', 'checkout', 'chosen.bin')
		} else {
			[File]::WriteAllText($live, $pointer)
			$null = Invoke-SelectionGit @('lfs', $command)
			if ([File]::ReadAllText($live) -cne $media) { throw "lfs $command skipped live.bin" }
		}
		if ([File]::ReadAllText($chosen) -cne $pointer -or (Invoke-SelectionGit $stageQuery) -cne $stages) {
			throw "LFS $command changed the conflict or staged entries"
		}
	}

	# A failed export must not replace an existing destination with a pointer.
	$oid = [regex]::Match($pointer, 'oid sha256:([0-9a-f]{64})').Groups[1].Value
	[File]::Delete("$repo/.git/lfs/objects/$($oid.Substring(0,2))/$($oid.Substring(2,2))/$oid")
	[File]::WriteAllText("$repo/out", 'previous export')
	$export = 'lfs', 'checkout', '--to', 'out', '--theirs', 'chosen.bin'
	$result = Invoke-Program $git $export $repo $isolated -ExpectedExit -1
	if (!$result.ExitCode -or !$result.Stderr.Length -or [File]::ReadAllText("$repo/out") -cne 'previous export' -or
		(Invoke-SelectionGit $stageQuery) -cne $stages) {
		throw 'Missing stage 3 media changed an existing export or the index'
	}

	$missing = '1' * $blobs[0].Length
	$null = Invoke-SelectionGit @('update-index', '--index-info') "100644 $missing`tzz-missing.bin`n"
	Assert-LfsFailure checkout 'git ls-files'
} finally {
	Remove-TestSandbox @($repo)
}
Write-Host 'Portable LFS selection and error checks passed.'
