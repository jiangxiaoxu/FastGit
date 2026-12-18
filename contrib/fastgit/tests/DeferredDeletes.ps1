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
$listing = '--no-optional-locks', 'ls-files', '--others', '--exclude-standard', '-z'

function Read-View([string]$Context, $Before, [string]$Pattern, [switch]$Hit, [switch]$Others) {
	$command = if ($Others) { $listing } else { $status }
	$trace = "$sandbox/$([guid]::NewGuid()).jsonl"
	$actual = Invoke-Program $client $command -Environment @{ GIT_TRACE2_EVENT = $trace }
	$expected = Invoke-Program $Git $command -Environment @{ FASTGIT_BYPASS = '1' }
	Assert-ProgramEqual $actual $expected $Context
	if ([File]::GetLastWriteTimeUtc($index) -ne $stamp -or
		![Linq.Enumerable]::SequenceEqual([File]::ReadAllBytes($index), $initial)) {
		throw "$Context changed the index"
	}
	$text = [Text.Encoding]::UTF8.GetString($expected.Stdout)
	if ($text -cnotmatch $Pattern) {
		throw "Unexpected Git output for $Context. [$text]"
	}
	$after = Get-Stats
	if (!$after.running -or !$after.watching -or !$after.journal -or
		($Before -and ($after.pid -ne $Before.pid -or
			$after.directoryHits + $after.directoryMisses -ne
				$Before.directoryHits + $Before.directoryMisses + 1 -or
			$after.trackedHits + $after.trackedMisses -ne
				$Before.trackedHits + $Before.trackedMisses + [int](!$Others)))) {
		throw "$Context lost journal monitoring. $($after | ConvertTo-Json -Compress)"
	}
	if (!$Others -and $text.StartsWith('1 ') -and
		(Get-FastGitTraceValue $trace 'tracked/checked') -lt 1) {
		throw "$Context did not recheck the changed tracked file"
	}
	if ($Hit -and ($after.directoryHits -ne $Before.directoryHits + 1 -or
		$after.overflows -ne $Before.overflows -or $after.baselineStarts -ne $Before.baselineStarts -or
		(!$Others -and $Before.cleanEntries -gt 0 -and
			($after.trackedHits -ne $Before.trackedHits + 1 -or
				(Get-FastGitTraceValue $trace 'tracked/hits') -lt 1)) -or
		($Others -and (Get-FastGitTraceValue $trace 'directory/hit') -ne 1))) {
		$data = @($Before, $after) | Select-Object trackedHits, trackedMisses, directoryHits,
			directoryMisses, cleanEntries, overflows, baselineStarts, lastGap, lastGapDetail, lastInvalidation,
			recoveredDeletes, transientDirectories | ConvertTo-Json -Compress
		throw "$Context lost validated cache data. $data"
	}
	$after
}

function Read-Status([string]$Context, $Before, [switch]$Hit, [switch]$Modified) {
	$pattern = if ($Modified) { '^1 \.M [^\0]+ tracked\.txt\0$' } else { '\A\z' }
	Read-View $Context $Before $pattern -Hit:$Hit
}

function Test-MetadataClose([string]$Case) {
	$repo = "$sandbox/$Case"
	Copy-Item -LiteralPath $seed -Destination $repo -Recurse -Force
	$common = "$repo/.git"
	$index = "$common/index"
	if ($Case -eq 'common') {
		$null = Invoke-Program $Git @('worktree', 'add', '-q', '--detach',
			"$sandbox/linked", 'HEAD')
		$repo = "$sandbox/linked"
		$index = "$common/worktrees/linked/index"
	}
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$recover = $Case -in 'main', 'common'
	$pattern = if ($recover) { '\A\z' } else { '^\? loose\0$' }
	$options = "$common/options"
	$name = if ($Case -eq 'named') { "$common/other" } else { $options }
	[File]::WriteAllText("$common/options.lock", "[core]`nexcludesFile = .git/hide`n")
	[File]::Move("$common/options.lock", $name)
	if ($Case -eq 'named') {
		$null = New-Item -ItemType HardLink -Path $options -Target $name
	}
	if (!$recover) {
		# Removing the last name changes the effective configuration.
		[File]::AppendAllText("$common/config", "`n[include]`npath = options`n")
		[File]::WriteAllText("$common/hide", "loose`n")
		[File]::WriteAllText("$repo/loose", 'data')
	}
	$reader = [File]::OpenHandle($name, [FileMode]::Open,
		[FileAccess]::Read, [FileShare]'ReadWrite, Delete')
	try {
		# A link change before startup can still leave a live name.
		if ($Case -ne 'active') { [File]::Delete($name) }
		$before = Get-HotReadStats { Read-Status "$Case metadata warmup" }
		# Drain the active unlink and final close in the same request.
		if (!$recover) { [File]::Delete($options) }
	} finally { $reader.Dispose() }
	$after = Read-View "$Case metadata close" $before $pattern -Hit:$recover
	$delta = $after.recoveredDeletes - $before.recoveredDeletes
	if ($recover) {
		if ($delta -lt 1) { throw "Missing deferred close in $Case metadata" }
	} else {
		$detail = if ($Case -eq 'active') { 'delete in Git metadata' } else { 'delete history mismatch' }
		if ($delta -or $after.directoryMisses -ne $before.directoryMisses + 1 -or
			$after.directoryPublishes -ne $before.directoryPublishes + 1 -or
			$after.overflows -le $before.overflows -or $after.baselineStarts -le $before.baselineStarts -or
			$after.lastGap -cne 'USN missing parent' -or $after.lastGapDetail -cne $detail) {
			throw "Expected a rebuild for $Case metadata. $($after | ConvertTo-Json -Compress)"
		}
	}
	Write-Output "ReFS metadata close ($Case) passed. Recovered $delta."
}

function Test-IndexClose([string]$Case) {
	$repo = "$sandbox/$Case"
	Copy-Item -LiteralPath $seed -Destination $repo -Recurse -Force
	$index = "$repo/.git/index"
	# Give the watched index Git's lock-and-rename history, even though
	# the rest of the fixture was copied. Only the shadow uses File.Copy.
	[File]::Delete($index)
	$null = Invoke-Program $Git @('config', 'index.skipHash', 'true')
	$null = Invoke-Program $Git @('add', '--', 'tracked.txt', 'anchor', 'leaf', 'Code')
	$old = $initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	[File]::WriteAllText("$repo/tracked.txt", 'changed')
	$before = Get-HotReadStats { Read-Status "$Case warmup" -Modified }
	if (!$before.cleanEntries) { throw "No clean entries before $Case" }

	[File]::WriteAllText("$repo/Code/stage.txt", 'new')
	[File]::SetLastWriteTimeUtc("$repo/Code/stage.txt", [DateTime]::UnixEpoch.AddYears(50))
	$add = 'add', '--', 'Code/stage.txt'
	$target = $index
	$program = $client
	$options = @{}
	if ($Case -eq 'shadow') {
		$target = "$outside/shadow.index"
		[File]::Copy($index, $target)
		$program = $Git
		$options.GIT_INDEX_FILE = $target
	}
	$reader = [File]::OpenHandle($target, [FileMode]::Open,
		[FileAccess]::Read, [FileShare]'ReadWrite, Delete')
	try {
		$actual = Invoke-Program $program $add -Environment $options
		$written = [File]::ReadAllBytes($target)
		if ($Case -eq 'shadow') {
			$pattern = '^1 \.M [^\0]+ tracked\.txt\0\? Code/stage\.txt\0$'
		} else {
			$initial = $written
			$stamp = [File]::GetLastWriteTimeUtc($index)
			$pattern = '^1 A\. [^\0]+ Code/stage\.txt\x001 \.M [^\0]+ tracked\.txt\0$'
		}
		# Consume the unlink while the old file is still open.
		$held = Read-View "$Case replacement" $before $pattern -Hit
	} finally { $reader.Dispose() }
	$after = Read-View "$Case last close" $held $pattern -Hit
	if ($after.recoveredDeletes -le $held.recoveredDeletes) {
		throw "Missing deferred close after $Case index replacement"
	}

	# Keep the oracle's own replacement out of the two measured drains.
	$copy = "$outside/$Case.reference"
	[File]::WriteAllBytes($copy, $old)
	$expected = Invoke-Program $Git $add -Environment @{ GIT_INDEX_FILE = $copy }
	Assert-ProgramEqual $actual $expected "$Case add"
	if (![Linq.Enumerable]::SequenceEqual($written, [File]::ReadAllBytes($copy)) -or
		![Linq.Enumerable]::SequenceEqual($written, [File]::ReadAllBytes($target))) {
		throw "Unexpected index bytes after $Case add"
	}
	Write-Output "ReFS index replacement ($Case) passed."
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
	[void][Directory]::CreateDirectory("$seed/Code")
	[void][Directory]::CreateDirectory($outside)
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main') $seed
	# Copying the fixture changes creation times. Keep stable, non-racy
	# entries outside the paths that each late close must invalidate.
	$null = Invoke-Program $Git @('config', 'core.trustctime', 'false') $seed
	foreach ($path in 'tracked.txt', 'anchor', 'leaf', 'Code/anchor', 'Code/leaf') {
		[File]::WriteAllText("$seed/$path", 'base')
		[File]::SetLastWriteTimeUtc("$seed/$path", [DateTime]::UnixEpoch.AddYears(50))
	}
	$null = Invoke-Program $Git @('add', '--', 'tracked.txt', 'anchor', 'leaf', 'Code') $seed
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base') $seed
	Copy-Item -LiteralPath $seed -Destination $repo -Recurse -Force
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$before = Get-HotReadStats { Read-Status 'warmup' }
	if (!$before.cleanEntries) { throw 'No clean tracked files in the ReFS fixture' }

	foreach ($case in 'batch', 'split', 'wide', 'large-copy', 'overflow', 'worktree', 'link') {
		$parent = if ($case -eq 'worktree') { $repo } else { $outside }
		$held = [Collections.Generic.List[IDisposable]]::new()
		try {
			# ReFS records a link change at unlink and a zero-parent
			# delete when the last handle closes. Renaming 128 files
			# fills more than one journal page even before the closes.
			$count = switch ($case) {
				'batch' { 65 }
				'split' { 128 }
				'wide' { 129 }
				'large-copy' { 1 }
				'overflow' { 513 }
				default { 4 }
			}
			foreach ($i in 1..$count) {
				$tmp = "$parent/$case-$i.tmp"
				$name = "$parent/$case-$i.bin"
				if ($case -eq 'large-copy') {
					# CopyFile can temporarily set SparseFile on a large index copy.
					[File]::WriteAllText($tmp, 'x' * 327887)
					[File]::Copy($tmp, $name)
				} else {
					[File]::WriteAllBytes($tmp, [byte[]](1, 2, 3, 4))
					[File]::Move($tmp, $name)
				}
				$held.Add([File]::OpenHandle($name, [FileMode]::Open,
					[FileAccess]::Read, [FileShare]'ReadWrite, Delete'))
				[File]::Delete($name)
				# Drain the prefix while handles are open so the final
				# closes hit the file limit before the busy-read deadline.
				if ($case -eq 'overflow' -and $i % 256 -eq 0) {
					$before = Read-Status "before closing $i files" $before -Hit
				}
			}
			if ($case -in 'split', 'large-copy') {
				$before = Read-Status 'before last close' $before -Hit
			}
			if ($case -in 'split', 'wide', 'large-copy', 'overflow') {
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
		$recover = $case -in 'batch', 'split', 'wide', 'large-copy'
		$after = Read-Status $case $before -Hit:$recover -Modified:($case -ne 'batch')
		$delta = $after.recoveredDeletes - $before.recoveredDeletes
		if ($recover -and $delta -lt $count) {
			throw "$case recovered only $delta of $count deferred deletes"
		}
		if ($case -eq 'overflow' -and ($after.baselineStarts -ne $before.baselineStarts + 1 -or
			$after.directoryMisses -ne $before.directoryMisses + 1 -or
			$after.directoryPublishes -ne $before.directoryPublishes + 1 -or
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

	# Start a fresh watch after the overflow and late-close cases.
	$null = Invoke-Program $Exe @('self', 'stop')
	[File]::WriteAllText($tracked, 'base')
	$before = Get-HotReadStats { Read-Status 'held unlink warmup' }
	foreach ($prefix in 'Code/', '') {
		$anchor = $prefix + 'anchor'
		foreach ($others in $false, $true) {
			$leaf = if ($others) { $prefix + 'other' } else { $prefix + 'leaf' }
			$file = "$repo/$leaf"
			if ($others) { [File]::WriteAllText($file, 'base') }
			$pattern = if ($others) { "^\? $leaf\0$" } else { '\A\z' }
			$before = Read-View "before edit $leaf" $before $pattern
			[File]::AppendAllText($file, ' edit')
			if (!$others) { $pattern = "^1 \.M [^\0]+ $leaf\0$" }
			$before = Get-HotReadStats { Read-View "edited $leaf" $null $pattern }
			if ($others) {
				$before = Read-View "shared $leaf" $before "^$leaf\0$" -Others -Hit
			}

			$changed = "^1 \.M [^\0]+ $anchor\x00"
			if (!$others) { $changed += "1 \.D [^\0]+ $leaf\0" }
			$changed += '$'
			$deleted = if ($others) { '\A\z' } else { $changed }
			$reader = [File]::OpenHandle($file, [FileMode]::Open,
				[FileAccess]::Read, [FileShare]'ReadWrite, Delete')
			try {
				# ReFS can notify only the sibling edit. Looking up the
				# deleted name before FastGit reads can mask the stale view.
				[File]::Delete($file)
				[File]::AppendAllText("$repo/$anchor", ' edit')
				$after = Read-View "held $leaf" $before $deleted -Others:$others
			} finally { $reader.Dispose() }
			$before = Read-View "closed $leaf" $after $changed
			[File]::WriteAllText("$repo/$anchor", 'base')
			if (!$others) { [File]::WriteAllText($file, 'base') }
			Write-Output "ReFS held unlink with sibling edit ($leaf) passed."
		}
	}

	foreach ($case in 'main', 'active', 'named', 'common') {
		Test-MetadataClose $case
	}
	foreach ($case in 'native', 'shadow') {
		Test-IndexClose $case
	}
} finally {
	Remove-TestSandbox @($repo, "$sandbox/main", "$sandbox/active",
		"$sandbox/named", "$sandbox/linked", "$sandbox/native", "$sandbox/shadow")
}
