#requires -Version 7.2
using namespace System.IO
using namespace System.Security.Cryptography

param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$git = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if (![File]::Exists($Exe)) { throw "Missing daemon at $Exe" }
$utf8 = [Text.Encoding]::UTF8
$bypass = @{ FASTGIT_BYPASS = '1' }

function Test-Index([int]$Version, [string]$Backend, [switch]$SkipHash) {
	$label = "$format backend=$Backend skipHash=$SkipHash"
	$index = "$repo/.git/index"
	$native = $bypass + @{ GIT_INDEX_FILE = "$repo/.git/reference" }
	[File]::Copy($seed, $index, $true)
	[File]::Copy($seed, $native.GIT_INDEX_FILE, $true)
	$options = '-c', 'index.threads=3', '-c', "index.skipHash=$SkipHash"
	$extra = @()
	if ($Backend) { $extra = '-c', "core.sha1DCBackend=$Backend" }

	foreach ($action in 'cacheinfo', 'skip-worktree') {
		if ($action -eq 'cacheinfo') {
			$edit = "--index-version=$Version", '--cacheinfo',
				"100755,$changed,$($names[0])"
			$listing = $cached
		} else {
			$edit = @('--skip-worktree', '--') + $names[0..7]
			$listing = $skipped
			if ($Version -eq 2) { $Version = 3 }
		}
		$context = "$label v$Version --$action"
		$write = $options + 'update-index' + $edit
		$want = Invoke-Program $git $write -Environment $native
		$trace = "$sandbox/write.jsonl".Replace('\', '/')
		[File]::WriteAllText($trace, '')
		$got = Invoke-Program $git ($extra + $write) `
			-Environment @{ GIT_TRACE2_EVENT = $trace }
		Assert-ProgramEqual $got $want $context
		$writes = @(Get-Content -LiteralPath $trace | ConvertFrom-Json |
			Where-Object event -eq 'data' | Where-Object category -eq 'index' |
			Where-Object key -eq 'write/cache_nr')
		if ($writes.Count -ne 1 -or [int]$writes[0].value -ne $names.Count -or
			[File]::Exists("$index.lock")) {
			throw "Expected one native index write for $context"
		}
		$data = [File]::ReadAllBytes($index)
		$ref = [File]::ReadAllBytes($native.GIT_INDEX_FILE)
		if (![Linq.Enumerable]::SequenceEqual($data, $ref)) {
			throw "Index bytes differ for $context"
		}

		# EOIE gives the first extension's offset. In this fixture
		# it must point past two 128 KiB buffers to the IEOT.
		$width = $hash.HashSize / 8
		$body = $data.Length - $width
		$eoie = $body - 12 - $width
		$offset = [Net.IPAddress]::NetworkToHostOrder(
			[BitConverter]::ToInt32($data, $eoie + 8))
		if ($data[7] -ne $Version -or $offset -le 256KB -or
			$utf8.GetString($data, $eoie, 4) -cne 'EOIE' -or
			$utf8.GetString($data, $offset, 4) -cne 'IEOT') {
			throw "Unexpected v$Version index layout for $context"
		}
		$checksum = '00' * $width
		if (!$SkipHash) {
			$digest = $hash.ComputeHash($data, 0, $body)
			$checksum = [Convert]::ToHexString($digest)
		}
		if ([Convert]::ToHexString($data, $body, $width) -cne
			$checksum) {
			throw "Invalid checksum for $context"
		}
		$read = $options + @('ls-files', '-t', '--stage', '-z')
		$result = Invoke-Program $git $read -Environment $bypass
		Assert-ProgramEqual (Invoke-Program $git $read) $result "$context native listing"
		$watch = Get-Stats
		if (!$watch.watching -or $watch.indexEntries -ne $names.Count -or
			$watch.cleanEntries -or $watch.directoryViews) {
			throw "Expected only index data after $context"
		}
		if ($result.Stderr.Length -or
			![Linq.Enumerable]::SequenceEqual($result.Stdout,
				$listing)) {
			throw "Unexpected Git readback for $context"
		}
	}
}

function Test-TrackedAdd {
	$path = "$repo/tracked.txt"
	$index = "$repo/.git/index"
	$add = 'add', '--', 'tracked.txt'
	$commit = '-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm'
	[File]::WriteAllText($path, 'base')
	$null = Invoke-Program $git $add -Environment $bypass
	$null = Invoke-Program $git ($commit + 'base') -Environment $bypass
	$clean = 'cat >/dev/null && printf x >>.git/clean.calls && ' +
		'test "$CLEAN_RESULT" != reject && printf %s "$CLEAN_RESULT"'
	$null = Invoke-Program $git @('config', 'filter.test.clean', $clean)
	$null = Invoke-Program $git @('config', 'filter.test.required', 'true')
	$attributes = "$repo/.gitattributes"
	[File]::WriteAllText($attributes, "tracked.txt filter=test`n")
	[File]::WriteAllText($path, 'changed worktree')
	[File]::SetLastWriteTimeUtc($path, [DateTime]::UtcNow.AddHours(-1))
	$before = [File]::ReadAllBytes($index)
	$failure = Invoke-Program $git $add -ExpectedExit 128 `
		-Environment @{ CLEAN_RESULT = 'reject' }
	$message = $utf8.GetString($failure.Stderr)
	if (!$message.Contains("clean filter 'test'") -or
		![Linq.Enumerable]::SequenceEqual($before,
			[File]::ReadAllBytes($index)) -or
		[File]::ReadAllText("$repo/.git/clean.calls") -cne 'x') {
		throw 'Failed clean filter was skipped, replayed or staged'
	}
	$null = Invoke-Program $git $add `
		-Environment @{ CLEAN_RESULT = 'clean' }
	if ([File]::ReadAllText("$repo/.git/clean.calls") -cne 'xx') {
		throw 'Expected one clean filter call per add'
	}
	[void][Directory]::CreateDirectory("$repo/.git/hooks")
	$hook = "#!/bin/sh`nprintf x >>.git/commit.calls`n"
	[File]::WriteAllText("$repo/.git/hooks/pre-commit", $hook)
	$null = Invoke-Program $git ($commit + 'filtered')
	$blob = Invoke-Program $git @('cat-file', 'blob', 'HEAD:tracked.txt')
	if ($utf8.GetString($blob.Stdout) -cne 'clean' -or
		[File]::ReadAllText("$repo/.git/commit.calls") -cne 'x') {
		throw 'Expected the filtered blob and one pre-commit call'
	}
}

function Test-WorktreePaths {
	[void][Directory]::CreateDirectory("$repo/a/sub")
	[void][Directory]::CreateDirectory("$repo/new")
	$null = Invoke-Program $git @('init', '-q', '-b', 'main') -Environment $bypass
	$literal = '-[x] 文件'
	$selected = 'a/one', 'a/sub/two', $literal, 'last'
	$outside = 'a-', 'a0', '-x 文件', 'Case', 'staged'
	$files = $selected + $outside + @('old', 'anchor', 'a/sub/clean')
	foreach ($name in $files) {
		[File]::WriteAllText("$repo/$name", $name)
		[File]::SetLastWriteTimeUtc("$repo/$name", [DateTime]::UnixEpoch.AddYears(50))
	}
	$null = Invoke-Program $git (@('--literal-pathspecs', 'add', '--') + $files) `
		-Environment $bypass
	$status = '--no-optional-locks', '--literal-pathspecs', 'status',
		'--porcelain=v2', '-z', '--no-show-stash', '-uno'
	$index = "$repo/.git/index"
	$trace = "$sandbox/scope.jsonl".Replace('\', '/')
	function Get-ScopeIndexState {
		$ticks = [File]::GetLastWriteTimeUtc($index).Ticks
		"$ticks " + [Convert]::ToBase64String([File]::ReadAllBytes($index))
	}
	function Read-Scope([string[]]$Paths = @(), [switch]$Hot) {
		$read = $status
		if ($Paths.Count) { $read = $read + '--' + $Paths }
		$before = Get-ScopeIndexState
		$want = Invoke-Program $git $read -Environment $bypass
		[File]::WriteAllText($trace, '')
		$got = Invoke-Program $git $read -Environment @{ GIT_TRACE2_EVENT = $trace }
		Assert-ProgramEqual $got $want "literal status $Paths"
		if ((Get-ScopeIndexState) -cne $before) { throw 'Status changed the index' }
		$events = Get-Content -LiteralPath $trace | ConvertFrom-Json
		$prints = @($events | Where-Object event -eq 'region_enter' |
			Where-Object category -eq 'status' | Where-Object label -eq 'print')
		if ($prints.Count -ne 1 -or ($Hot -and (Get-Stats).journal -and
			[int](Get-FastGitTraceValue $trace 'tracked/hits') -lt 1)) {
			throw "Expected a native status print and reuse of clean paths for $read"
		}
		$utf8.GetString($got.Stdout)
	}
	$null = Read-Scope
	$null = Get-Stats -Wait
	$null = Read-Scope -Paths @('a', $literal) -Hot

	$null = Invoke-Program $git @('-c', 'user.name=Test', '-c',
		'user.email=a@test.invalid', 'commit', '-qm', 'base') -Environment $bypass
	$null = Invoke-Program $git @('mv', 'old', 'new/dest') -Environment $bypass
	[File]::AppendAllText("$repo/staged", ' staged')
	$null = Invoke-Program $git @('add', '--', 'staged') -Environment $bypass
	$blob = Invoke-Program $git @('rev-parse', 'HEAD:old') -Environment $bypass
	$oid = $utf8.GetString($blob.Stdout).Trim()
	$stages = foreach ($n in 1..3) { "100644 $oid $n`tconflict`n" }
	$null = Invoke-Program $git @('update-index', '--index-info') `
		-Environment $bypass -StdinBytes $utf8.GetBytes((-join $stages))
	[File]::WriteAllText("$repo/conflict", 'unmerged')

	# Git owns both pathspec selection and the staged side of a rename.
	foreach ($name in $selected) { [File]::AppendAllText("$repo/$name", ' edit') }
	$globalView = Read-Scope
	if (!$globalView.Contains(" new/dest`0old`0") -or !$globalView.Contains('u UU ')) {
		throw 'Expected a staged rename and three conflict stages'
	}
	foreach ($name in $outside + 'new/dest') { [File]::AppendAllText("$repo/$name", ' edit') }
	$paths = 'a', $literal, 'conflict', 'missing', 'last'
	$scoped = Read-Scope -Paths $paths -Hot
	foreach ($name in $selected + 'conflict') {
		if (!$scoped.Contains(" $name`0")) { throw "Missing path $name" }
	}
	foreach ($name in $outside + 'new/dest') {
		if ($scoped.Contains(" $name`0")) { throw "Unexpected path $name" }
	}
	$complete = Read-Scope -Hot
	if (!$complete.Contains('1 MM ') -or !$complete.Contains('2 RM ')) {
		throw 'A scoped read lost unrelated worktree edits'
	}

	# Exercise the public NUL-delimited pathspec reader, including failure
	# before publication and a literal match beyond the Windows argv limit.
	$add = '--literal-pathspecs', 'add', '--pathspec-from-file=-', '--pathspec-file-nul'
	$state = Get-ScopeIndexState
	foreach ($inputText in "`0", "../outside`0", "a/one`0missing`0") {
		$bytes = $utf8.GetBytes($inputText)
		$want = Invoke-Program $git $add -Environment $bypass -StdinBytes $bytes -ExpectedExit -1
		$got = Invoke-Program $git $add -StdinBytes $bytes -ExpectedExit -1
		Assert-ProgramEqual $got $want 'invalid add pathspec'
		if (!$got.ExitCode -or !$got.Stderr.Length -or (Get-ScopeIndexState) -cne $state -or
			[File]::Exists("$index.lock")) {
			throw 'Rejected pathspec changed the index or left a lock'
		}
	}
	$bytes = $utf8.GetBytes(("a/sub/two`0" * 4096) + "$literal`0last`0")
	$ref = $bypass + @{ GIT_INDEX_FILE = "$sandbox/pathspec.index" }
	[File]::Copy($index, $ref.GIT_INDEX_FILE)
	$want = Invoke-Program $git $add -Environment $ref -StdinBytes $bytes
	$got = Invoke-Program $git $add -StdinBytes $bytes
	Assert-ProgramEqual $got $want 'wide add pathspec'
	if ((Get-ScopeIndexState) -ceq $state -or
		![Linq.Enumerable]::SequenceEqual([File]::ReadAllBytes($index),
		[File]::ReadAllBytes($ref.GIT_INDEX_FILE)) -or [File]::Exists("$index.lock")) {
		throw 'Wide pathspec staged different index entries'
	}
	$remaining = Read-Scope
	if (!$remaining.Contains('u UU ') -or !$remaining.Contains('2 RM ') -or
		$remaining -cnotmatch '1 M\. [^\0]+ last\0') {
		throw 'Staging lost a conflict, rename or trailing path'
	}
}

$sandbox = New-TestSandbox
$repos = @()
try {
	$build = Invoke-Program $git @('version', '--build-options') $sandbox
	if (!$utf8.GetString($build.Stdout).Contains('worktree-accelerator')) {
		throw 'Expected a native FastGit build'
	}
	# All eight padding lengths, including for extended v3 entries.
	$names = foreach ($i in 0..4095) {
		('dir/{0:D4}' -f $i) + ('x' * ($i % 8))
	}
	foreach ($format in 'sha1', 'sha256') {
		$repo = "$sandbox/index $format"
		$repos += $repo
		[void][Directory]::CreateDirectory($repo)
		$null = Invoke-Program $git @('init', '-q', '-b', 'main',
			"--object-format=$format")
		$write = 'hash-object', '-w', '--stdin'
		$old, $changed = foreach ($value in 'base', 'changed') {
			$blob = Invoke-Program $git $write `
				-StdinBytes $utf8.GetBytes($value)
			$utf8.GetString($blob.Stdout).Trim()
		}
		$entries = foreach ($name in $names) { "100644 $old 0`t$name" }
		$info = $utf8.GetBytes(($entries -join "`n") + "`n")
		$seed = "$repo/.git/seed"
		$null = Invoke-Program $git @('update-index', '--index-info') `
			-Environment ($bypass + @{ GIT_INDEX_FILE = $seed }) `
			-StdinBytes $info
		$entries[0] = "100755 $changed 0`t$($names[0])"
		$tags = foreach ($entry in $entries) { "H $entry`0" }
		$cached = $utf8.GetBytes((-join $tags))
		foreach ($i in 0..7) { $tags[$i] = "S $($entries[$i])`0" }
		$skipped = $utf8.GetBytes((-join $tags))
		$hash = if ($format -eq 'sha1') { [SHA1]::Create() }
			else { [SHA256]::Create() }
		try {
			Test-Index 2
			Test-Index 2 -SkipHash
			Test-Index 4
			if ($format -eq 'sha1') {
				Test-Index 2 c
				Test-Index 2 accel
			}
		} finally {
			$hash.Dispose()
		}
	}
	$repo = "$sandbox/tracked add"
	$repos += $repo
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $git @('init', '-q', '-b', 'main')
	if ([DriveInfo]::new($repo).DriveType -eq [DriveType]::Fixed) {
		$check = 'fastgit', 'doctor', '--json'
		$result = Invoke-Program $git $check
		$watch = $utf8.GetString($result.Stdout) | ConvertFrom-Json
		if (!$watch.running -or $watch.indexEntries -or
			[File]::Exists("$repo/.git/index")) {
			throw 'Doctor should report the service without creating an index'
		}
		$null = Invoke-Program $git @('fastgit', 'stop')
	}
	Test-TrackedAdd
	$listing = 'ls-files', '--stage', '-z'
	$want = Invoke-Program $git $listing -Environment $bypass
	$hot = Get-HotReadStats {
		Assert-ProgramEqual (Invoke-Program $git $listing) $want 'staged clean filter result'
		Get-Stats
	}
	if ($hot.indexEntries -ne 1 -or
		([DriveInfo]::new($repo).DriveType -eq [DriveType]::Fixed -and
		$hot.watchBufferBytes -ne 16MB)) {
		throw 'Expected a full watch on the first real index'
	}
	$repo = "$sandbox/worktree paths"
	$repos += $repo
	Test-WorktreePaths
	Write-Output 'Portable index, SHA1DC, tracked add, commit and worktree paths passed.'
} finally {
	Remove-TestSandbox $repos
}
