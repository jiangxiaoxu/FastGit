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
if ([DriveInfo]::new($drive).DriveFormat -ne 'ReFS') {
	Write-Output 'Skipping deferred deletes: the test directory requires ReFS.'
	return
}
$Root = (Get-Item -LiteralPath $Root).FullName
$Git = (Get-Item -LiteralPath $Git).FullName
$client = "$Root/cmd/git.exe"
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if (![File]::Exists($Exe)) { throw "Missing daemon at $Exe" }
$status = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'

function Read-Status([string]$Context, $Before, [switch]$Hit, [switch]$Modified) {
	$actual = Invoke-Program $client $status
	$expected = Invoke-Program $Git $status
	Assert-ProgramEqual $actual $expected $Context
	if ([File]::GetLastWriteTimeUtc($index) -ne $stamp -or
		![Linq.Enumerable]::SequenceEqual([File]::ReadAllBytes($index), $initial)) {
		throw "$Context changed the index"
	}
	$text = [Text.Encoding]::UTF8.GetString($expected.Stdout)
	if (($Modified -and $text -cnotmatch '^1 \.M [^\0]+ tracked\.txt\0$') -or
		(!$Modified -and $text)) {
		throw "Unexpected Git status for $Context. [$text]"
	}
	$after = Get-Stats
	if (!$after.running -or !$after.watching -or !$after.observedAt -or
		!$after.journal -or $after.forwarded -or
		($Before -and ($after.pid -ne $Before.pid -or
			$after.hits + $after.misses -le $Before.hits + $Before.misses))) {
		throw "$Context lost journal monitoring. $($after | ConvertTo-Json -Compress)"
	}
	if ($Hit -and ($after.hits -le $Before.hits -or
		$after.misses -ne $Before.misses -or $after.overflows -ne $Before.overflows -or
		$after.baselineStarts -ne $Before.baselineStarts -or
		$after.fullScans -ne $Before.fullScans -or $after.statScans -ne $Before.statScans)) {
		$data = @($Before, $after) | Select-Object hits, misses, overflows,
			fullScans, statScans, baselineStarts, lastGap, lastGapDetail, lastInvalidation,
			recoveredDeletes, transientDirectories | ConvertTo-Json -Compress
		throw "$Context lost the warm snapshot. $data"
	}
	$after
}

$sandbox = New-TestSandbox
$seed = "$sandbox/seed"
$repo = "$sandbox/tree"
$outside = "$sandbox/outside"
$index = "$repo/.git/index"
$tracked = "$repo/tracked.txt"
try {
	# Replacements of config and index during setup can themselves
	# close late. Keep their original parent outside the watched tree.
	[void][Directory]::CreateDirectory($seed)
	[void][Directory]::CreateDirectory($outside)
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main') $seed
	[File]::WriteAllText("$seed/tracked.txt", 'base')
	$null = Invoke-Program $Git @('add', '--', 'tracked.txt') $seed
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base') $seed
	Copy-Item -LiteralPath $seed -Destination $repo -Recurse -Force
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$before = Get-HotReadStats { Read-Status 'warmup' }

	foreach ($case in 'batch', 'split', 'overflow', 'worktree', 'link') {
		$parent = if ($case -eq 'worktree') { $repo } else { $outside }
		$held = [Collections.Generic.List[IDisposable]]::new()
		try {
			# ReFS records a link change at unlink and a zero-parent
			# delete when the last handle closes. Renaming 128 files
			# fills more than one journal page even before the closes.
			$count = switch ($case) {
				'batch' { 65 }
				'split' { 128 }
				'overflow' { 129 }
				default { 4 }
			}
			foreach ($i in 1..$count) {
				$tmp = "$parent/$case-$i.tmp"
				$name = "$parent/$case-$i.bin"
				[File]::WriteAllBytes($tmp, [byte[]](1, 2, 3, 4))
				[File]::Move($tmp, $name)
				$held.Add([File]::OpenHandle($name, [FileMode]::Open,
					[FileAccess]::Read, [FileShare]'ReadWrite, Delete'))
				[File]::Delete($name)
			}
			if ($case -eq 'split') {
				$before = Read-Status 'before last close' $before -Hit
			}
			if ($case -in 'split', 'overflow') {
				[File]::WriteAllText($tracked, 'edit')
			} elseif ($case -eq 'worktree') {
				[File]::WriteAllText($tracked, 'in-tree edit')
			} elseif ($case -eq 'link') {
				# Only the external name is written. It is gone by
				# the time status looks for changes to tracked.txt.
				$alias = "$outside/alias.txt"
				$null = New-Item -ItemType HardLink -Path $alias -Target $tracked
				[File]::WriteAllText($alias, 'linked edit')
				[File]::Delete($alias)
			}
		} finally {
			foreach ($handle in $held) { $handle.Dispose() }
		}
		$recover = $case -in 'batch', 'split'
		$after = Read-Status $case $before -Hit:$recover -Modified:($case -ne 'batch')
		$delta = $after.recoveredDeletes - $before.recoveredDeletes
		if ($recover -and $delta -lt $count) {
			throw "$case recovered only $delta of $count deferred deletes"
		}
		if ($case -eq 'overflow' -and ($after.fullScans -ne $before.fullScans + 1 -or
			$after.overflows -ne $before.overflows + 1 -or $delta -ne 0 -or
			$after.lastGap -cne 'USN missing parent' -or
			$after.lastGapDetail -cne 'delete file limit')) {
			throw "Expected one rebuild for $count closes. $($after | ConvertTo-Json -Compress)"
		}
		$before = $after
		if ($case -ne 'batch') {
			[File]::WriteAllText($tracked, 'base')
			$before = Read-Status "restore after $case" $before
		}
		Write-Output "ReFS deferred deletes ($case) passed."
	}

	# Some ReFS versions report a normal directory delete even with an
	# enumeration open. Use a single directory to check which path ran.
	$transient = $false
	foreach ($count in 1, 3) {
		foreach ($i in 1..$count) {
			$dir = "$outside/dir-$count-$i"
			[void][Directory]::CreateDirectory($dir)
			[File]::WriteAllBytes("$dir/file", [byte[]](1, 2, 3))
			if ($count -gt 1 -and $i -eq 1) {
				# Only the first sibling spans two journal drains.
				$before = Read-Status 'before directory unlink' $before -Hit
				[File]::WriteAllText($tracked, 'mixed edit')
			}
			$entries = [Directory]::EnumerateFileSystemEntries($dir).GetEnumerator()
			try {
				if (!$entries.MoveNext()) { throw "Empty directory $dir" }
				[File]::Delete("$dir/file")
				[Directory]::Delete($dir)
			} finally { $entries.Dispose() }
		}
		$after = Read-Status "$count held directories" $before -Hit -Modified:($count -gt 1)
		$delta = $after.transientDirectories - $before.transientDirectories
		if ($count -eq 1) { $transient = $delta -gt 0 }
		if (($transient -or $delta) -and $delta -lt $count) {
			throw "Recovered only $delta of $count transient directories"
		}
		Write-Output "ReFS held directories ($count) passed. Recovered $delta."
		$before = $after
	}
} finally {
	Remove-TestSandbox @($repo)
}
