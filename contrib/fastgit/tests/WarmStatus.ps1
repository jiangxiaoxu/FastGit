#requires -Version 7.2
using namespace System.IO

param([string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if (!$Exe) {
	$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe"
}
$client = $Exe = (Get-Item -LiteralPath $Exe).FullName
$bundled = [Path]::GetFileName($client) -eq 'git.exe'
if ($bundled) {
	# Use the independent manager for stats and cleanup.
	$root = Split-Path (Split-Path $client)
	$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
	if (!$Git) { $Git = $client }
}
if (!$Git) {
	$Git = (Get-Command git.exe -CommandType Application |
		Select-Object -First 1).Source
}
$Git = (Get-Item -LiteralPath $Git).FullName
$settings = @{}
if (!$bundled) { $settings.PATH = "$(Split-Path $Git);$env:PATH" }
$utf8 = [Text.Encoding]::UTF8
$scan = @('--no-optional-locks', '-c', 'core.fsmonitor=false',
	'-c', 'core.fscache=false', '-c', 'core.untrackedCache=false')
$long = @('status')
$machine = 'status', '--porcelain=v2', '-z'
$all = $machine + '-uall'
$normal = $machine + '-unormal'
$none = $machine + '-uno'
$stage = 'ls-files', '--stage', '-z'

function Invoke-Native([string[]]$Command) {
	Invoke-Program $Git $Command -Environment @{ FASTGIT_BYPASS = '1' }
}

function Get-IndexState {
	$ticks = [File]::GetLastWriteTimeUtc($index).Ticks
	"$ticks " + (Get-FileHash -LiteralPath $index -Algorithm SHA256).Hash
}

function Remove-GeneratedTree {
	$path = [Path]::GetFullPath($generated)
	$expected = [Path]::Combine($sandbox, 'warm status', 'Tools', 'Generated')
	if ($path -cne [Path]::GetFullPath($expected)) { throw "Bad path $path" }
	if ([Directory]::Exists($path)) { [Directory]::Delete($path, $true) }
}

function Compare-Status(
	[string[]]$Command, $Before, [switch]$Edit, [switch]$Hit
) {
	$context = "$scenario ($Command)"
	$request = $Command
	if ($readOnly) { $request = @('--no-optional-locks') + $Command }
	# Query immediately after the edit. Git must not refresh first.
	$actual = Invoke-Program $client $request -Environment $settings `
		-ExpectedExit -1
	$expected = Invoke-Native ($scan + $Command)
	Assert-ProgramEqual $actual $expected $context
	if ((Get-IndexState) -cne $initialIndex) {
		throw "$context rewrote an index with no stat updates"
	}
	if ($Command -contains '-uall' -and $Command -contains '-z') {
		$text = $utf8.GetString($expected.Stdout)
		$listed = $text.Contains("? Tools/new.txt`0")
		if ($listed -ne [File]::Exists($loose)) {
			throw "$context did not exercise Tools/new.txt"
		}
	}
	$after = Get-Stats
	if (!$after.running -or !$after.watching -or !$after.observedAt -or
		!$after.fullScans -or $after.forwarded) {
		$info = $after | ConvertTo-Json -Compress
		throw "$context did not use a monitored snapshot. $info"
	}
	if (!$Before) { return $after }
	$hits = $after.hits - $Before.hits
	$misses = $after.misses - $Before.misses
	if ($after.pid -ne $Before.pid -or $hits + $misses -lt 1) {
		throw "$context bypassed or restarted PID $($Before.pid)"
	}
	Assert-ReadContinuity $Before $after $context
	if ($after.overflows -ne $Before.overflows -or
		$after.fullScans -ne $Before.fullScans -or
		$after.statScans -ne $Before.statScans -or
		($Hit -and ($hits -lt 1 -or $misses)) -or
		($Edit -and
		 $after.incrementalScans -le $Before.incrementalScans)) {
		$info = @($Before, $after) | ConvertTo-Json -Compress
		throw "$context lost warm status. $info"
	}
	$after
}

function Test-WarmStatus([string]$Scenario, [switch]$ReadOnly) {
	$initialIndex = Get-IndexState
	$entries = Invoke-Native $stage
	Invoke-MonitoredTrial {
		param($retry)
		if ($retry) {
			[File]::Delete($loose)
			[File]::Delete("$repo/Tools/second.txt")
			Remove-GeneratedTree
			if ($scenario -eq 'bulk') {
				foreach ($file in $base[99..630]) {
					[File]::WriteAllText($file, 'base')
					[File]::SetLastWriteTimeUtc($file, $stamp)
				}
			}
			$reset = 'self', 'cache', 'invalidate'
			$null = Invoke-Program $Exe $reset -Environment $settings
		}
		Test-WarmSequence
	}
	$null = Invoke-Program $Exe @('self', 'stop')
}

function Test-WarmSequence {
	if ($scenario -eq 'modes') {
		$last = Compare-Status $none
		$last = Compare-Status $all $last
		$last = Compare-Status $normal $last
		$last = Compare-Status $long $last
	} else {
		$last = Compare-Status $long
	}
	$last = Compare-Status $long $last -Hit

	if ($scenario -eq 'bulk') {
		# More than 512 changes, but only two affected parent trees.
		foreach ($file in $base[99..630]) {
			[File]::WriteAllText($file, 'longer')
			[File]::SetLastWriteTimeUtc($file, $stamp.AddDays(1))
		}
		$last = Compare-Status $long $last -Edit
		$last = Compare-Status $long $last -Hit
	}

	[File]::WriteAllText($loose, 'new')
	$last = Compare-Status $long $last -Edit
	$last = Compare-Status $all $last
	$last = Compare-Status ($all + '--') $last -Hit
	$last = Compare-Status ($none + '--') $last
	$last = Compare-Status $normal $last
	$last = Compare-Status ($long + '--') $last -Hit
	if ($scenario -eq 'modes') {
		# Normal still reports Tools/ while -uall sees both files.
		$other = "$repo/Tools/second.txt"
		[File]::WriteAllText($other, 'another')
		$last = Compare-Status $long $last -Edit -Hit
		$last = Compare-Status $all $last
		[File]::Delete($other)
		$last = Compare-Status $long $last -Edit -Hit

		# Deleting a whole tree can leave USN with only its surviving
		# parent. Keep a visible sibling in the same untracked scope.
		foreach ($group in 1..8) {
			$dir = "$generated/group$group"
			[void][Directory]::CreateDirectory($dir)
			foreach ($i in 1..17) {
				[File]::WriteAllText("$dir/test-$i.cs", 'generated')
			}
		}
		$last = Compare-Status $all $last -Edit
		$last = Compare-Status $long $last -Hit
		Remove-GeneratedTree
		$last = Compare-Status $all $last -Edit
		$last = Compare-Status $long $last -Hit
	}
	if ($scenario -eq 'rename') {
		$last = Compare-Status ($all + '--no-renames') $last
		$last = Compare-Status ($all + '--branch' + '--renames') $last
	}

	[File]::Delete($loose)
	$last = Compare-Status $long $last -Edit -Hit:($scenario -eq 'modes')
	$last = Compare-Status $all $last
	$last = Compare-Status $normal $last
	Assert-ProgramEqual (Invoke-Native $stage) $entries "$scenario OIDs"
	Write-Host "$scenario passed with $($last.fullScans) full scans," `
		"$($last.statScans) stat scans and $($last.hits) hits."
}

$sandbox = New-TestSandbox
$repo = "$sandbox/warm status"
$index = "$repo/.git/index"
$loose = "$repo/Tools/new.txt"
$generated = "$repo/Tools/Generated"
$stamp = [DateTime]::UnixEpoch.AddYears(50)
$raceTime = $stamp.AddYears(1)
$race = "$repo/base/1.txt"
try {
	[void][Directory]::CreateDirectory("$repo/Tools")
	$version = Invoke-Program $client @('--version') -Environment $settings
	$reference = Invoke-Native @('--version')
	$suffix = ' \(FastGit [^)]+\)$'
	$have = $utf8.GetString($version.Stdout).Trim() -replace $suffix
	$want = $utf8.GetString($reference.Stdout).Trim() -replace $suffix
	if ($have -cne $want) { throw "Git versions differ: $have, $want" }
	$null = Invoke-Native @('init', '-q', '-b', 'main',
		'--object-format=sha1')
	$null = Invoke-Native @('config', 'core.autocrlf', 'false')
	$null = Invoke-Native @('config', 'core.trustctime', 'false')
	$null = Invoke-Native @('config', 'advice.statusUoption', 'false')
	# Two leaves exceed both 128 pathspecs and 16k characters.
	$bulk = foreach ($group in 'one', 'two') {
		$dir = "$repo/Source/Packages/$group/Private/Generated/Files"
		[void][Directory]::CreateDirectory($dir)
		foreach ($i in 1..160) { "$dir/component-$i.txt" }
	}
	[void][Directory]::CreateDirectory("$repo/base")
	$base = foreach ($i in 1..3904) { "$repo/base/$i.txt" }
	foreach ($file in ($base + $bulk)) {
		[File]::WriteAllText($file, 'base')
		[File]::SetLastWriteTimeUtc($file, $stamp)
	}
	[File]::SetLastWriteTimeUtc($race, $raceTime)
	$null = Invoke-Native @('add', '-A')
	$null = Invoke-Native @('-c', 'user.name=Test',
		'-c', 'user.email=test@example.invalid',
		'commit', '-qm', 'base')
	Test-WarmStatus 'modes'

	$staged = "$repo/base/2.txt"
	[File]::WriteAllText($staged, 'staged')
	[File]::SetLastWriteTimeUtc($staged, $stamp.AddDays(1))
	$null = Invoke-Native @('add', '--', 'base/2.txt')
	$expected = Invoke-Native ($scan + $all)
	if ($utf8.GetString($expected.Stdout) -cnotmatch
		'^1 M\. .* base/2\.txt\0$') {
		throw 'Expected a staged modification relative to HEAD'
	}
	Test-WarmStatus 'staged'
	[File]::WriteAllText($staged, 'base')
	[File]::SetLastWriteTimeUtc($staged, $stamp)
	$null = Invoke-Native @('add', '--', 'base/2.txt')

	# Both endpoints must be visible when narrowing the Git formatter.
	$destination = 'Source/Packages/new name.txt'
	$null = Invoke-Native @('mv', 'base/3.txt', $destination)
	$expected = Invoke-Native ($scan + $all)
	if ($utf8.GetString($expected.Stdout) -cnotmatch
		'^2 R\. .* R100 Source/Packages/new name\.txt\0base/3\.txt\0$') {
		throw 'Expected a cross-directory staged rename'
	}
	Test-WarmStatus 'rename'
	$null = Invoke-Native @('mv', $destination, 'base/3.txt')

	# Keep size and stat identical. Only the index timestamp changes
	# whether Git must inspect the actual bytes of this one file.
	[File]::WriteAllText($race, 'edit')
	[File]::SetLastWriteTimeUtc($race, $raceTime)
	if ((Invoke-Native ($scan + $all)).Stdout.Length) {
		throw 'Expected a clean stat before entering the racy window'
	}
	$original = [File]::GetLastWriteTimeUtc($index)
	[File]::SetLastWriteTimeUtc($index, $raceTime)
	$expected = Invoke-Native ($scan + $all)
	if ($utf8.GetString($expected.Stdout) -cnotmatch
		'^1 \.M .* base/1\.txt\0$') {
		throw 'Expected Git to detect the same-size racy edit'
	}
	Test-WarmStatus 'racy' -ReadOnly
	[File]::WriteAllText($race, 'base')
	[File]::SetLastWriteTimeUtc($race, $raceTime)
	[File]::SetLastWriteTimeUtc($index, $original)

	foreach ($file in $bulk) {
		[File]::WriteAllText($file, 'edit')
		[File]::SetLastWriteTimeUtc($file, $stamp.AddDays(1))
	}
	$expected = Invoke-Native ($scan + $all)
	$text = $utf8.GetString($expected.Stdout)
	if ([regex]::Matches($text, '1 \.M ').Count -ne $bulk.Count) {
		throw 'Expected 320 tracked worktree changes'
	}
	Test-WarmStatus 'bulk'
} finally {
	Remove-TestSandbox @($repo)
}
