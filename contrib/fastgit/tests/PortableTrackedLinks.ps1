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
$Exe = (Get-Item -LiteralPath "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe").FullName
$Git = (Get-Item -LiteralPath $Git).FullName
if ($Git -eq $client) { throw 'Use official Git as the reference' }
$format = [DriveInfo]::new([Path]::GetPathRoot([Path]::GetTempPath())).DriveFormat
if ($format -notin 'NTFS', 'ReFS') {
	Write-Output "Skipping tracked hard links on $format. The test requires NTFS or ReFS."
	return
}

function Assert-Index([string]$Step) {
	if ([File]::GetLastWriteTimeUtc($index) -ne $stamp -or
		![Linq.Enumerable]::SequenceEqual([File]::ReadAllBytes($index), $initial)) {
		throw "$Step changed the index"
	}
}

function Read-Candidate([string]$Step, [string[]]$Command) {
	$trace = "$sandbox/$Step.jsonl".Replace('\', '/')
	$actual = Invoke-Program $client $Command -Environment @{
		GIT_TEST_PRELOAD_INDEX = '1'
		GIT_TRACE2_EVENT = $trace
	} -ExpectedExit -1
	Assert-Index "FastGit $Step"
	[pscustomobject]@{
		Step = $Step
		Trace = $trace
		Command = $Command
		Actual = $actual
		Hits = Get-FastGitTraceValue $trace 'tracked/hits'
		Checked = Get-FastGitTraceValue $trace 'tracked/checked'
	}
}

function Assert-Read($Read, [string]$Pattern, [switch]$Direct) {
	$command = $Read.Command
	if ($Direct) { $command = @('-c', 'core.fscache=false') + $command }
	$expected = Invoke-Program $Git $command -Environment @{ GIT_TEST_PRELOAD_INDEX = '1' }
	Assert-Index "Git $($Read.Step)"
	$context = "$($Read.Step) on $format, hits=$($Read.Hits), checked=$($Read.Checked)"
	Assert-ProgramEqual $Read.Actual $expected $context
	$text = [Text.Encoding]::UTF8.GetString($expected.Stdout)
	if ($text -cnotmatch $Pattern) { throw "Unexpected Git output for $context. [$text]" }
}

function Initialize-Tree([string]$Name, [switch]$Linked) {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '--template=', '-b', 'main')
	[File]::AppendAllLines("$repo/.git/config", [string[]]@(
		'[core]', 'fscache = true', 'ignoreCase = true', 'preloadIndex = true',
		'fsmonitor = false', 'autocrlf = false'
	))
	foreach ($file in $Name, 'anchor.txt') {
		[File]::WriteAllText("$repo/$file", 'original text')
		[File]::SetLastWriteTimeUtc("$repo/$file", $old)
	}
	if ($Linked) {
		$null = New-Item -ItemType HardLink -Path $outside -Target "$repo/$Name"
	}
	$null = Invoke-Program $Git @('-c', 'core.longpaths=true', 'add', '--all')
	$null = Invoke-Program $Git @('-c', 'core.longpaths=true', '-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
}

function Test-LongLeaf([string]$Repo) {
	# The parent fits MAX_PATH even though a direct leaf lookup cannot.
	# Keep hard links out of this fixture so they cannot mask the fallback.
	Initialize-Tree (('f' * 225) + '.txt')
	$index = "$repo/.git/index"
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$short = @('-c', 'core.longpaths=false') + $status
	$cold = Read-Candidate long-cold $short
	Assert-Read $cold '\A\z'
	$before = Get-Stats -Wait
	Assert-InitialRebuild $before $cold.Trace
	Assert-Index 'Long leaf rebuild'
	$hot = Read-Candidate long-hot $short
	Assert-Read $hot '\A\z'
	$after = Get-Stats
	if (!$after.running -or $after.pid -ne $before.pid -or $after.overflows -ne $before.overflows -or
		($before.journal -and ($before.cleanEntries -ne 1 -or $hot.Hits -ne 1 -or $hot.Checked -ne 1))) {
		throw "Expected only anchor.txt to be reusable next to the long name on $format"
	}
}

function Test-GapRecheck([string]$Repo) {
	# Start with a certified single-link file and an unrelated clean sibling.
	[void][Directory]::CreateDirectory("$repo/Anchor")
	Initialize-Tree 'Anchor/primary.txt'
	$index = "$repo/.git/index"
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$cold = Read-Candidate gap-cold $status
	Assert-Read $cold '\A\z'
	$before = Get-Stats -Wait
	Assert-InitialRebuild $before $cold.Trace
	Assert-Index 'Gap recheck rebuild'
	if (!$before.journal) {
		Write-Output 'Skipping hard-link gap recheck. No USN journal.'
		return
	}
	if ($before.cleanEntries -ne 2) { throw 'Expected two certified paths before creating the alias' }

	# ReFS can unlink an open directory with LINK|CLOSE. The vanished
	# parent forces a gap in the same batch as the external alias write.
	$dir = "$sandbox/transient"
	[void][Directory]::CreateDirectory($dir)
	$null = New-Item -ItemType HardLink -Path "$sandbox/new.tmp" -Target "$repo/Anchor/primary.txt"
	[File]::Move("$sandbox/new.tmp", "$dir/alias.bin")
	[File]::AppendAllText("$dir/alias.bin", ' edit')
	$entries = [Directory]::EnumerateFileSystemEntries($dir).GetEnumerator()
	try {
		if (!$entries.MoveNext()) { throw 'Missing temporary alias' }
		[File]::Delete("$dir/alias.bin")
		[Directory]::Delete($dir)
	} finally { $entries.Dispose() }

	# Opening the original name can refresh its stale directory entry.
	# FastGit must see the edit on its first read, before the direct oracle.
	$read = Read-Candidate gap-first $status
	Assert-Read $read '\A1 \.M [^\0]+ Anchor/primary\.txt\0\z' -Direct
	if ([File]::ReadAllText("$repo/Anchor/primary.txt") -cne 'original text edit') {
		throw 'Unexpected contents after editing the external alias'
	}
	$after = Get-Stats -Wait
	Assert-Index 'Gap recheck'
	if (!$after.running -or $after.pid -ne $before.pid) { throw 'Lost the original hard-link watch' }
	$paths = Get-FastGitTraceValue $read.Trace 'tracked/recheck_paths'
	$lstats = Get-FastGitTraceValue $read.Trace 'tracked/recheck_lstat'
	# Some ReFS versions deliver a regular directory delete even with an
	# enumeration open. A different drain can also consume the gap first.
	if (!$paths -and !$lstats -and
		($after.overflows -eq $before.overflows -or $after.lastGapPhase -ne 'begin')) {
		Write-Output 'Hard-link first read passed without a foreground rebuild gap. Recheck path not exercised.'
		return
	}
	if ($paths -ne 1 -or $lstats -lt 1 -or $read.Hits -or $after.overflows -le $before.overflows -or
		(Get-FastGitTraceValue $read.Trace 'rebuild_bypass') -ne 1) {
		throw "Expected one withdrawn hard-link path and a direct recheck. Paths=$paths, lstat=$lstats, hits=$($read.Hits)"
	}
	Write-Host "Hard-link first read after a ReFS gap passed. Paths=$paths, lstat=$lstats."
}

$sandbox = New-TestSandbox
$repo = "$sandbox/tree"
$outside = "$sandbox/outside.txt"
$index = "$repo/.git/index"
$old = [DateTime]::UnixEpoch.AddYears(50)
$status = '--no-optional-locks', 'status', '--porcelain=v2', '-uall', '-z'
$modified = '\A1 \.M [^\0]+ alias\.txt\0\z'
try {
	Initialize-Tree alias.txt -Linked
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)

	# Establish the write reasons before the watch starts. Further writes
	# through the same handle need not produce another USN record until close.
	$writer = [File]::Open($outside, 'Open', 'ReadWrite', 'ReadWrite, Delete')
	try {
		$writer.Position = $writer.Length - 1
		$last = $writer.ReadByte()
		$writer.SetLength($writer.Length - 1)
		$writer.Position = $writer.Length
		$writer.WriteByte($last)
		$writer.Flush($true)
		[File]::SetLastWriteTimeUtc($writer.SafeFileHandle, $old)
		$cold = Read-Candidate cold $status
		Assert-Read $cold '\A\z'
		# The same external handle must span the entire background scan.
		$before = Get-Stats -Wait
		Assert-InitialRebuild $before $cold.Trace
		Assert-Index 'Hard link rebuild'
		if (!$before.running -or !$before.watching -or $before.indexEntries -ne 2) {
			throw "Missing tracked watch on $format. $($before | ConvertTo-Json -Compress)"
		}

		$writer.Position = $writer.Length
		$writer.WriteByte(0x41)
		$writer.Flush($true)
		# A current directory listing can still lag the direct lookup.
		# Compare the warm FSCache read before the stock direct checks.
		$listing = Read-Candidate listing @('--no-optional-locks', 'ls-files', '-m', '-z')
		$warm = Read-Candidate warm $status
		Assert-Read $warm "$modified|\A\z"
		$direct = Read-Candidate direct (@('-c', 'core.fscache=false') + $status)
		Assert-Read $listing '\Aalias\.txt\0\z'
		Assert-Read $direct $modified
	} finally {
		$writer.Dispose()
	}
	Assert-Read (Read-Candidate closed $status) $modified
	Test-LongLeaf "$sandbox/long"

	if (!$before.journal) {
		Write-Output "Skipping tracked reuse assertions on $format. No USN journal. $($before.lastGap)"
		return
	}
	$after = Get-Stats
	if (!$after.running -or $after.pid -ne $before.pid -or $after.overflows -ne $before.overflows -or
		$before.cleanEntries -ne 1) {
		throw "Expected one reusable file on the same watch on $format. $before $after"
	}
	foreach ($read in $listing, $warm, $direct) {
		if ($read.Hits -ne 1 -or $read.Checked -ne 1) {
			throw "$($read.Step) on $format should reuse only anchor.txt. Hits=$($read.Hits), checked=$($read.Checked). $((Get-Stats) | ConvertTo-Json -Compress)"
		}
	}
	$null = Invoke-Program $Exe @('self', 'stop')
	# The open writer can revoke the directory handoff after the tracked scan.
	Assert-RebuildPreload $before $cold.Trace 2 -TrackedOnly
	if ($format -eq 'ReFS') { Test-GapRecheck "$sandbox/recheck" }
	Write-Host "Tracked hard link, long leaf and single-link reuse passed on $format."
} finally {
	Remove-TestSandbox @($repo, "$sandbox/long", "$sandbox/recheck")
}
