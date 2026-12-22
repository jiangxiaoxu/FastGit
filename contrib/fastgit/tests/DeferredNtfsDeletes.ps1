#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$drive = [Path]::GetPathRoot([Path]::GetTempPath())
if ([DriveInfo]::new($drive).DriveFormat -ne 'NTFS') {
	Write-Output 'Skipping NTFS deferred deletes: the test directory requires NTFS.'
	return
}
$Root = (Get-Item -LiteralPath $Root).FullName
$Git = (Get-Item -LiteralPath $Git).FullName
$client = "$Root/cmd/git.exe"
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if (![File]::Exists($Exe)) { throw "Missing daemon at $Exe" }
$status = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'

function Remove-HeldFile([string]$Path) {
	$held.Add([File]::OpenHandle($Path, [FileMode]::Open,
		[FileAccess]::Read, [FileShare]'ReadWrite, Delete'))
	[File]::Delete($Path)
}

function Read-Status([string]$Context, $Before, [int]$Unlinks = -1, [string]$Change) {
	$trace = "$sandbox/$([guid]::NewGuid()).jsonl"
	$actual = Invoke-Program $client $status -Environment @{ GIT_TRACE2_EVENT = $trace }
	$expected = Invoke-Program $Git $status -Environment @{ FASTGIT_BYPASS = '1' }
	Assert-ProgramEqual $actual $expected $Context
	if ([File]::GetLastWriteTimeUtc($index) -ne $stamp -or
		![Linq.Enumerable]::SequenceEqual([File]::ReadAllBytes($index), $initial)) {
		throw "$Context changed the index"
	}
	$text = [Text.Encoding]::UTF8.GetString($expected.Stdout)
	$pattern = switch ($Change) {
		'?' { '^\? hidden\.txt\0$' }
		'' { '^$' }
		default { "^1 \.$Change [^\0]+ tracked\.txt\0$" }
	}
	if ($text -cnotmatch $pattern) {
		throw "Unexpected Git status for $Context. [$text]"
	}
	$after = Wait-ReadRebuild (Get-Stats)
	if (!$after.running -or !$after.watching -or (!$Before -and !$after.journal) -or
		($Before -and ($after.pid -ne $Before.pid -or
			$after.directoryHits + $after.directoryMisses -ne
				$Before.directoryHits + $Before.directoryMisses + 1))) {
		throw "$Context lost monitoring. $($after | ConvertTo-Json -Compress)"
	}
	if ($Change -in 'M', 'D') {
		if ((Get-FastGitTraceValue $trace 'rebuild_bypass') -eq 1) {
			Assert-RebuildTrace $trace
			if ($after.overflows -le $Before.overflows -or
				$after.rebuildsCompleted -ne $Before.rebuildsCompleted + 1 -or
				$after.cleanEntries -ge $after.indexEntries) {
				throw "$Context failed to rebuild after a gap with a changed tracked file"
			}
		} elseif (!$after.journal) {
			if ($after.cleanEntries -or $null -ne (Get-FastGitTraceValue $trace 'tracked/checked') -or
				$null -ne (Get-FastGitTraceValue $trace 'tracked/hits')) {
				throw "$Context returned tracked data without USN"
			}
		} elseif ((Get-FastGitTraceValue $trace 'tracked/checked') -lt 1) {
			throw "$Context did not recheck the changed tracked file"
		}
	}
	if ($Unlinks -ge 0 -and (!$after.journal -or
		$after.trackedHits -ne $Before.trackedHits + 1 -or
		$after.directoryHits -ne $Before.directoryHits + 1 -or
		(Get-FastGitTraceValue $trace 'tracked/hits') -lt 1 -or
		(Get-FastGitTraceValue $trace 'directory/hit') -ne 1 -or
		$after.overflows -ne $Before.overflows -or
		$after.baselineStarts -ne $Before.baselineStarts -or
		$after.ntfsUnlinks -ne $Before.ntfsUnlinks + $Unlinks)) {
		$data = @($Before, $after) | Select-Object journal, trackedHits, trackedMisses,
			directoryHits, directoryMisses, overflows, baselineStarts, lastGap,
			lastGapDetail, lastInvalidation, cleanEntries,
			ntfsUnlinks, ntfsUnlinksFromHistory | ConvertTo-Json -Compress
		throw "$Context expected a warm hit with $Unlinks new NTFS unlinks. $data"
	}
	$after
}

$sandbox = New-TestSandbox
$repo = "$sandbox/tree"
$outside = "$sandbox/outside"
$index = "$repo/.git/index"
$tracked = "$repo/tracked.txt"
$held = [Collections.Generic.List[IDisposable]]::new()
try {
	[void][Directory]::CreateDirectory($outside)
	# POSIX unlink releases the name before the last handle closes.
	[File]::WriteAllText("$outside/probe", 'probe')
	Remove-HeldFile "$outside/probe"
	if ([Directory]::GetFiles($outside).Length) {
		Write-Output 'Skipping NTFS deferred deletes: POSIX unlink unavailable.'
		return
	}
	$held[0].Dispose()
	$held.Clear()

	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main')
	$null = Invoke-Program $Git @('config', 'filter.lfs.process', 'git-lfs filter-process')
	[void][Directory]::CreateDirectory("$repo/.git/lfs/tmp")
	[File]::WriteAllText($tracked, 'base')
	[File]::SetLastWriteTimeUtc($tracked, [DateTime]::UnixEpoch.AddYears(50))
	[File]::WriteAllText("$repo/anchor", 'stable')
	[File]::SetLastWriteTimeUtc("$repo/anchor", [DateTime]::UnixEpoch.AddYears(50))
	$null = Invoke-Program $Git @('add', '--', 'tracked.txt', 'anchor')
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)

	# The first and last files close before startup. The two moves in
	# between must still be verified before their handles close.
	foreach ($name in 12341..12344) {
		$tmp = "$repo/.git/lfs/tmp/$name"
		[File]::WriteAllBytes($tmp, [byte[]](1, 2, 3))
		Remove-HeldFile $tmp
	}
	$held[0].Dispose()
	$held[3].Dispose()
	$before = Read-Status 'LFS startup'
	foreach ($handle in $held) { $handle.Dispose() }
	$held.Clear()
	$before = Read-Status 'LFS close after startup' $before -Unlinks 0
	if ($before.ntfsUnlinksFromHistory) {
		throw 'A pre-existing LFS unlink affected the current batch'
	}
	Write-Output 'NTFS LFS close after startup passed.'

	# A completed unlink alone cannot identify the protected destination.
	$before = Get-HotReadStats { Read-Status 'unverified warmup' }
	[File]::WriteAllText("$outside/unverified", 'unverified')
	Remove-HeldFile "$outside/unverified"
	$held[-1].Dispose()
	$after = Read-Status 'unverified closed unlink' $before
	if ($before.ntfsUnlinks -or $after.ntfsUnlinks -or
		$after.lastGap -cne 'USN parent open failed: 5' -or
		!(Test-ReadReset $before $after) -or
		$after.baselineStarts -ne $before.baselineStarts + 1 -or
		$after.directoryMisses -ne $before.directoryMisses + 1 -or
		$after.directoryPublishes -ne $before.directoryPublishes + 1) {
		throw "Expected a rebuild without prior evidence. $($after | ConvertTo-Json -Compress)"
	}
	Write-Output 'NTFS unverified closed unlink rebuilt safely.'
	$held.Clear()
	$null = Invoke-Program $Exe @('self', 'stop')

	$before = Get-HotReadStats { Read-Status 'warmup' }

	[File]::WriteAllText("$outside/one", 'one')
	Remove-HeldFile "$outside/one"
	$before = Read-Status 'before last close' $before -Unlinks 1
	$held[0].Dispose()
	$before = Read-Status 'after last close' $before -Unlinks 0
	Write-Output 'NTFS deferred delete across reads passed.'

	# A different file is already gone at first observation. The previous
	# file established the destination, and its close was consumed above.
	[File]::WriteAllText("$outside/closed", 'closed')
	Remove-HeldFile "$outside/closed"
	$held[-1].Dispose()
	$closed = Read-Status 'verified closed unlink' $before -Unlinks 1
	$after = Read-Status 'after verified closed unlink' $closed -Unlinks 0
	if ($before.ntfsUnlinksFromHistory -ne 0 -or $closed.ntfsUnlinksFromHistory -ne 1 -or
		$after.ntfsUnlinksFromHistory -ne 1) {
		$counts = @($before, $closed, $after).ntfsUnlinksFromHistory
		throw "Expected one historical unlink. Counts: $counts. Another handle may still be open."
	}
	$before = $after
	Write-Output 'NTFS closed unlink after a verified destination passed.'

	foreach ($i in 1..3) {
		[File]::WriteAllText("$outside/$i", 'batch')
		Remove-HeldFile "$outside/$i"
	}
	$before = Read-Status 'multiple unlinks' $before -Unlinks 3
	# Interleave closing one file and unlinking a new file of the same name.
	$held[-2].Dispose()
	[File]::WriteAllText("$outside/2", 'replacement')
	Remove-HeldFile "$outside/2"
	$before = Read-Status 'interleaved close and unlink' $before -Unlinks 1
	foreach ($handle in $held) { $handle.Dispose() }
	$before = Read-Status 'remaining closes' $before -Unlinks 0
	Write-Output 'NTFS interleaved deferred deletes passed.'

	# Hold an LFS temporary file past the first status so the cleanup
	# cannot race ahead of the journal and directory notification checks.
	$tmp = "$repo/.git/lfs/tmp/12345"
	[File]::WriteAllBytes($tmp, [byte[]](1, 2, 3))
	Remove-HeldFile $tmp
	$before = Read-Status 'LFS unlink' $before -Unlinks 1
	$held[-1].Dispose()
	$before = Read-Status 'LFS final close' $before -Unlinks 0
	Write-Output 'NTFS deferred LFS close passed.'

	# Even an established destination cannot replace a live check for
	# a file from Git metadata. The LFS exception is per file.
	$tmp = "$repo/.git/lfs/tmp/12346"
	[File]::WriteAllBytes($tmp, [byte[]](4, 5, 6))
	Remove-HeldFile $tmp
	$held[-1].Dispose()
	$after = Read-Status 'closed LFS unlink' $before
	if (!(Test-ReadReset $before $after) -or $after.lastGap -cne 'USN parent open failed: 5' -or
		$after.lastGapDetail -cne 'delete in Git metadata' -or
		$after.ntfsUnlinks -ne $before.ntfsUnlinks -or
		$after.ntfsUnlinksFromHistory -ne $before.ntfsUnlinksFromHistory -or
		$after.baselineStarts -ne $before.baselineStarts + 1 -or
		$after.directoryMisses -ne $before.directoryMisses + 1 -or
		$after.directoryPublishes -ne $before.directoryPublishes + 1) {
		throw "Expected a rebuild for a closed LFS file. $($after | ConvertTo-Json -Compress)"
	}
	Write-Output 'NTFS closed LFS unlink rebuilt safely.'
	$null = Invoke-Program $Exe @('self', 'stop')
	$before = Get-HotReadStats { Read-Status 'worktree warmup' }

	# A real worktree change must still appear, even if it requires a scan.
	[File]::WriteAllText("$outside/mixed", 'mixed')
	Remove-HeldFile "$outside/mixed"
	[File]::WriteAllText($tracked, 'in-tree edit')
	$before = Read-Status 'concurrent tracked edit' $before -Change M
	Remove-HeldFile $tracked
	$before = Read-Status 'tracked unlink' $before -Change D
	foreach ($handle in $held) { $handle.Dispose() }
	$null = Read-Status 'tracked unlink after close' $before -Change D
	Write-Output 'NTFS deferred deletes with worktree changes passed.'

	# The tracked unlink can disable USN. Start with a fresh journal
	# and an external rule that hides the only untracked file.
	$null = Invoke-Program $Exe @('self', 'stop')
	[File]::WriteAllText($tracked, 'base')
	[void][Directory]::CreateDirectory("$sandbox/config")
	$rules = "$sandbox/config/excludes"
	[File]::WriteAllText($rules, "hidden.txt`n")
	$null = Invoke-Program $Git @('config', 'core.excludesFile', $rules.Replace('\', '/'))
	[File]::WriteAllText("$repo/hidden.txt", 'untracked')
	$before = Get-HotReadStats { Read-Status 'external excludes warmup' }

	# Keep the old handle open and make the replacement indistinguishable
	# by length and timestamps. The first read must see the rule change.
	$old = Get-Item -LiteralPath $rules | Select-Object Length, CreationTimeUtc, LastWriteTimeUtc
	Remove-HeldFile $rules
	[File]::WriteAllText($rules, "absent.txt`n")
	[File]::SetCreationTimeUtc($rules, $old.CreationTimeUtc)
	[File]::SetLastWriteTimeUtc($rules, $old.LastWriteTimeUtc)
	$new = Get-Item -LiteralPath $rules
	if ($new.Length -ne $old.Length -or $new.CreationTimeUtc -ne $old.CreationTimeUtc -or
		$new.LastWriteTimeUtc -ne $old.LastWriteTimeUtc) {
		throw 'External excludes replacement changed the file stamp'
	}
	$after = Read-Status 'external excludes replacement' $before -Change '?'
	if ($after.directoryMisses -ne $before.directoryMisses + 1) {
		throw 'Reused a directory view with different external excludes'
	}
	$held[-1].Dispose()
	$null = Read-Status 'external excludes after close' $after -Change '?'
	Write-Output 'NTFS external excludes replacement passed.'
} finally {
	foreach ($handle in $held) { $handle.Dispose() }
	Remove-TestSandbox @($repo)
}
