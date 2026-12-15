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
	$actual = Invoke-Program $client $status
	$expected = Invoke-Program $Git $status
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
	$after = Get-Stats
	if (!$after.running -or !$after.watching -or !$after.observedAt -or
		$after.forwarded -or (!$Before -and !$after.journal) -or
		($Before -and ($after.pid -ne $Before.pid -or
			$after.hits + $after.misses -le $Before.hits + $Before.misses))) {
		throw "$Context lost monitoring. $($after | ConvertTo-Json -Compress)"
	}
	if ($Unlinks -ge 0 -and (!$after.journal -or $after.hits -ne $Before.hits + 1 -or
		$after.misses -ne $Before.misses -or $after.overflows -ne $Before.overflows -or
		$after.baselineStarts -ne $Before.baselineStarts -or
		$after.fullScans -ne $Before.fullScans -or $after.statScans -ne $Before.statScans -or
		$after.incrementalScans -ne $Before.incrementalScans -or
		$after.ntfsUnlinks -ne $Before.ntfsUnlinks + $Unlinks)) {
		$data = @($Before, $after) | Select-Object journal, hits, misses, overflows,
			fullScans, statScans, incrementalScans, baselineStarts, lastGap,
			lastGapDetail, lastInvalidation, renewalBlocker, renewalDetail,
			ntfsUnlinks | ConvertTo-Json -Compress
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
	$null = Invoke-Program $Git @('add', '--', 'tracked.txt')
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$before = Get-HotReadStats { Read-Status 'warmup' }
	if ($before.renewalBlocker) {
		throw "LFS warmup blocked: $($before.renewalBlocker) $($before.renewalDetail)"
	}

	[File]::WriteAllText("$outside/one", 'one')
	Remove-HeldFile "$outside/one"
	$before = Read-Status 'before last close' $before -Unlinks 1
	$held[0].Dispose()
	$before = Read-Status 'after last close' $before -Unlinks 0
	Write-Output 'NTFS deferred delete across reads passed.'

	foreach ($i in 1..3) {
		[File]::WriteAllText("$outside/$i", 'batch')
		Remove-HeldFile "$outside/$i"
	}
	$before = Read-Status 'multiple unlinks' $before -Unlinks 3
	# Interleave closing one file and unlinking a new file of the same name.
	$held[2].Dispose()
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
	if ($before.renewalBlocker) {
		throw "LFS renewal blocked: $($before.renewalBlocker) $($before.renewalDetail)"
	}
	Write-Output 'NTFS deferred LFS renewal passed.'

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
	$null = Read-Status 'external excludes replacement' $before -Change '?'
	Write-Output 'NTFS external excludes replacement passed.'
} finally {
	foreach ($handle in $held) { $handle.Dispose() }
	Remove-TestSandbox @($repo)
}
