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
if ([Path]::GetFileName($client) -eq 'git.exe') {
	$root = Split-Path (Split-Path $client)
	$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
	if (!$Git) { $Git = $client }
}
if (!$Git) { $Git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source }
$Git = (Get-Item -LiteralPath $Git).FullName
$utf8 = [Text.Encoding]::UTF8
$names = 'diff', '--no-ext-diff', '--no-textconv', '--no-renames', '--name-only', '-z'
$raw = 'diff', '--raw', '-z', '--no-renames', '--full-index', '--no-abbrev', 'HEAD', '--', 'Source', 'Plugins'
$paths = ':(top,glob)**/Source/*.cpp', ':(glob)Plugins/**'
$commit = '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm'

function Invoke-Native([string[]]$Command, [int]$Exit = 0) {
	Invoke-Program $Git $Command -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit $Exit
}

function Get-Revision([string]$Name) {
	$utf8.GetString((Invoke-Native @('rev-parse', '--verify', $Name)).Stdout).Trim()
}

function Read-Diff([string[]]$Command, [hashtable]$Environment = @{}, [int]$Exit = 0) {
	$before = [File]::ReadAllBytes($index)
	$time = [File]::GetLastWriteTimeUtc($index)
	$query = @('--no-optional-locks') + $Command
	$actual = Invoke-Program $client $query -Environment $Environment -ExpectedExit -1
	$expected = Invoke-Native $query $Exit
	Assert-ProgramEqual $actual $expected "$format $Command"
	if ($time -ne [File]::GetLastWriteTimeUtc($index) -or
		![Linq.Enumerable]::SequenceEqual($before, [File]::ReadAllBytes($index))) {
		throw "Read changed the index on $Command"
	}
	Get-Stats
}

function Assert-Warm([string[]]$Command, [int]$Exit = 0) {
	# ReFS can deliver a delayed close during a later comparison. Verify
	# the forced rescan, then require both hot reads on the same daemon.
	Invoke-MonitoredTrial {
		$before = Read-Diff $Command -Exit $Exit
		foreach ($caller in @{}, @{ GIT_EDITOR = 'other'; GIT_NO_LAZY_FETCH = '1' }) {
			$after = Read-Diff $Command $caller $Exit
			Assert-ReadContinuity $before $after "$format $Command" -DeferredDelete
			if (!$after.running -or !$after.watching -or $before.pid -ne $after.pid -or
				$after.hits -ne $before.hits + 1 -or $after.misses -ne $before.misses -or
				$after.gitCalls -ne $before.gitCalls -or $after.forwarded -ne $before.forwarded -or
				$after.overflows -ne $before.overflows -or
				$after.fullScans -ne $before.fullScans -or $after.indexWrites) {
				$data = @($before, $after) | ConvertTo-Json -Compress
				throw "Expected a cached read without starting Git for $Command. $data"
			}
			$before = $after
		}
	}
}

function Assert-Uncached([string[]]$Command, [int]$Exit = 0) {
	$before = Get-Stats
	$null = Read-Diff $Command -Exit $Exit
	$after = Read-Diff $Command -Exit $Exit
	if ($after.hits -ne $before.hits -or $after.fullScans -ne $before.fullScans) {
		throw "Unexpected cached diff for $Command"
	}
}

function Test-StatOnlyDiff {
	$null = Invoke-Native @('-c', 'core.untrackedCache=true', 'status', '--porcelain=v2')
	# The unscoped diff must also see a same-size edit with the original
	# mtime. A freshly timestamped index copy would hide this racy entry.
	$other = "$repo/other"
	$stamp = [File]::GetLastWriteTimeUtc($other)
	[File]::WriteAllText($other, 'Outside pathspecs')
	[File]::SetLastWriteTimeUtc($other, $stamp)
	[File]::SetLastWriteTimeUtc($index, $stamp)
	$before = [File]::ReadAllBytes($index)
	$time = [File]::GetLastWriteTimeUtc($index)
	if (![Text.Encoding]::Latin1.GetString($before).Contains('UNTR')) {
		throw 'Expected an index with an untracked cache'
	}
	$file = "$repo/Source/一.cpp"
	[File]::SetLastWriteTimeUtc($file, [File]::GetLastWriteTimeUtc($file).AddHours(-1))

	# Even --no-optional-locks lets Git refresh a stat-only change. Give
	# the reference process its own index with the original timestamp.
	$reference = @{ FASTGIT_BYPASS = '1'; GIT_INDEX_FILE = "$sandbox/reference.index" }
	foreach ($command in @($names, $tipDiff, $raw)) {
		$query = @('--no-optional-locks') + $command
		[File]::Copy($index, $reference.GIT_INDEX_FILE, $true)
		$expected = Invoke-Program $Git $query -Environment $reference
		if ([Linq.Enumerable]::SequenceEqual($before, [File]::ReadAllBytes($reference.GIT_INDEX_FILE))) {
			throw "Expected Git to refresh the private index for $command"
		}
		$null = Get-HotReadStats {
			$actual = Invoke-Program $client $query -ExpectedExit -1
			Assert-ProgramEqual $actual $expected "$format stat-only $command"
			if ([File]::Exists("$index.lock") -or $time -ne [File]::GetLastWriteTimeUtc($index) -or
				![Linq.Enumerable]::SequenceEqual($before, [File]::ReadAllBytes($index))) {
				throw "Stat-only diff changed the real index for $command"
			}
			Get-Stats
		}
	}
}

$sandbox = New-TestSandbox
try {
	foreach ($format in 'sha1', 'sha256') {
		$repo = "$sandbox/diff $format"
		$index = "$repo/.git/index"
		[void][Directory]::CreateDirectory("$repo/Source")
		[void][Directory]::CreateDirectory("$repo/Plugins")
		$null = Invoke-Native @('init', '-q', '-b', 'main', "--object-format=$format")
		[File]::WriteAllText("$repo/Source/一.cpp", 'old')
		[File]::WriteAllText("$repo/Plugins/base.txt", 'base')
		[File]::WriteAllText("$repo/other", 'other')
		$null = Invoke-Native @('add', '--', 'Source', 'Plugins', 'other')
		$null = Invoke-Native ($commit + 'target')
		$target = Get-Revision HEAD
		[File]::WriteAllText("$repo/Source/一.cpp", 'new revision')
		[File]::WriteAllText("$repo/other", 'outside pathspecs')
		$null = Invoke-Native @('add', '--', 'Source', 'other')
		$null = Invoke-Native ($commit + 'tip')
		$tip = Get-Revision HEAD
		$diff = $names + $target + '--' + $paths
		$tipDiff = $names + $tip + '--' + $paths
		if ($utf8.GetString((Invoke-Native $diff).Stdout) -cnotmatch '^Source/一\.cpp\0$' -or
			(Invoke-Native $tipDiff).Stdout.Length) {
			throw 'Expected a different baseline and a filtered NUL listing'
		}
		[File]::WriteAllText("$repo/$target", 'same name as revision')
		Assert-Warm $diff
		Assert-Warm $tipDiff
		Assert-Warm @('diff', '--name-status', '-z', $target, '--exit-code', '--', 'Source') 1
		Assert-Warm @('diff', '--raw', '-z', '--no-abbrev', $target, '--', 'Source', 'other')
		Assert-Warm @('diff', '-z', '--name-only', 'HEAD', '--', 'Source', 'Plugins')
		Assert-Warm ($names + $target + '--')
		Assert-Warm ($diff + (1..42 | ForEach-Object { ":(top,glob)unrelated/$_/**" }))
		Assert-Warm $raw
		[File]::WriteAllText("$repo/Plugins/base.txt", 'working change')
		Assert-Warm $diff
		Assert-Warm $raw
		[File]::WriteAllText("$repo/Plugins/new file", 'add')
		$null = Invoke-Native @('add', '--', 'Plugins')
		Assert-Warm $diff
		Assert-Warm $raw

		$null = Invoke-Native @('replace', $target, $tip)
		Assert-Warm $diff
		$null = Invoke-Native @('replace', '-d', $target)
		Assert-Warm $diff
		# Both a warning from a root ref and loss of the object must
		# reach the caller, even when the previous response was cached.
		[File]::WriteAllText("$repo/.git/$target", "$tip`n")
		Assert-Uncached $diff
		[File]::Delete("$repo/.git/$target")
		Assert-Warm $diff
		$object = "$repo/.git/objects/$($target.Substring(0, 2))/$($target.Substring(2))"
		[File]::Move($object, "$sandbox/object")
		try { Assert-Uncached $diff 128 }
		finally { [File]::Move("$sandbox/object", $object) }
		Assert-Warm $diff
		$null = Invoke-Native @('repack', '-ad')
		Assert-Warm $diff

		# Git also accepts trees, a blob vs. a single file and two commits.
		Assert-Uncached ($names + (Get-Revision 'HEAD^{tree}') + '--' + $paths)
		Assert-Uncached ($names + (Get-Revision 'HEAD:other') + '--' + 'Plugins/base.txt')
		Assert-Uncached ($names + $target + $tip + '--' + $paths)
		Assert-Uncached ($names + $target.Substring(0, 12) + '--' + $paths)
		if ($format -eq 'sha256') {
			Assert-Uncached ($names + $target.Substring(0, 40) + '--' + $paths)
		}
		Test-StatOnlyDiff
		Write-Host "$format commit diff, pathspecs and invalidation passed."
	}
} finally {
	Remove-TestSandbox @("$sandbox/diff sha1", "$sandbox/diff sha256")
}
