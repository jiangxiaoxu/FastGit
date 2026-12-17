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
		$got = Invoke-Program $git ($extra + $write)
		Assert-ProgramEqual $got $want $context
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
	$files = $selected + $outside + 'old'
	foreach ($name in $files) { [File]::WriteAllText("$repo/$name", $name) }
	$null = Invoke-Program $git (@('--literal-pathspecs', 'add', '--') + $files) `
		-Environment $bypass
	$status = '--no-optional-locks', '-c', 'core.fsmonitor=false', '-c',
		'core.untrackedCache=false', '-c', 'core.fscache=false',
		'--literal-pathspecs', 'status', '--porcelain=v2', '-z', '--no-show-stash', '-uno'
	$option = '--internal-worktree-paths'
	$one = $utf8.GetBytes("a`0")
	$index = "$repo/.git/index"
	function Get-ScopeIndexState {
		$ticks = [File]::GetLastWriteTimeUtc($index).Ticks
		"$ticks " + [Convert]::ToBase64String([File]::ReadAllBytes($index))
	}
	$before = Get-ScopeIndexState
	$want = Invoke-Program $git $status -Environment $bypass
	$got = Invoke-Program $git ($status + "$option=2") -Environment $bypass -StdinBytes $one
	Assert-ProgramEqual $got $want 'initial staged paths outside the worktree scope'
	if ((Get-ScopeIndexState) -cne $before) { throw 'Initial status changed the index' }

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

	# The full reference includes only the selected worktree edits. Later
	# edits outside the scope must leave the staged entries unchanged.
	foreach ($name in $selected) { [File]::AppendAllText("$repo/$name", ' edit') }
	$want = Invoke-Program $git $status -Environment $bypass
	$text = $utf8.GetString($want.Stdout)
	if (!$text.Contains(" new/dest`0old`0") -or !$text.Contains('u UU ')) {
		throw 'Expected a staged rename and three conflict stages'
	}
	foreach ($name in $outside + 'new/dest') { [File]::AppendAllText("$repo/$name", ' edit') }
	$before = Get-ScopeIndexState
	# Removed index paths can be absent. Put a real match beyond 32K.
	$missing = foreach ($n in 1..2048) { "removed-from-index-$n" }
	$paths = @('a', $literal, 'case', 'conflict') + $missing + 'last'
	$payload = $utf8.GetBytes(($paths -join "`0") + "`0")
	$got = Invoke-Program $git ($status + "$option=$($payload.Length)") `
		-Environment $bypass -StdinBytes $payload
	Assert-ProgramEqual $got $want 'literal worktree scope with global staged changes'

	# A filter batch must not repeat the global rename or unrelated
	# conflict. A staged file in the batch only contributes its Y column.
	$batch = $utf8.GetBytes((($selected + 'staged') -join "`0") + "`0")
	$check = $status + '--no-renames' + '--internal-worktree-only'
	$got = Invoke-Program $git ($check + "$option=$($batch.Length)") `
		-Environment @{ FASTGIT_BYPASS = 'client' } -StdinBytes $batch
	$rows = $utf8.GetString($got.Stdout).Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)
	if ($got.Stderr.Length -or $rows.Count -ne $selected.Count + 1 -or
		($rows -cnotmatch '^1 \.M N\.\.\. ') -or
		(Compare-Object ($selected + 'staged') ($rows -creplace '^1 \.M (?:\S+ ){6}', '') -CaseSensitive)) {
		throw 'Expected only the selected worktree modifications'
	}

	function Assert-RejectedScope([string]$Length, [byte[]]$Data,
		[string[]]$Command = $status, [string[]]$Extra = @()) {
		$read = $Command + "$option=$Length" + $Extra
		$result = Invoke-Program $git $read -Environment $bypass `
			-StdinBytes $Data -ExpectedExit -1
		if (!$result.ExitCode -or $result.Stdout.Length -or
			!$utf8.GetString($result.Stderr).Contains('invalid internal worktree status request')) {
			throw "Expected rejection of $read with stdin $([Convert]::ToHexString($Data))"
		}
	}
	Assert-RejectedScope 0 @()
	Assert-RejectedScope '2x' $one
	Assert-RejectedScope 3 $one
	Assert-RejectedScope 1 $utf8.GetBytes('a')
	Assert-RejectedScope 3 $utf8.GetBytes("a`0`0")
	Assert-RejectedScope 2 $utf8.GetBytes("a`0b`0")
	Assert-RejectedScope 2 @(0xff, 0)
	Assert-RejectedScope 5 $utf8.GetBytes("../a`0")
	Assert-RejectedScope 2 $one -Extra @('--', 'a')
	Assert-RejectedScope 2 $one -Command ($status -ne '--no-optional-locks')
	Assert-RejectedScope 2 $one -Command $check
	if ((Get-ScopeIndexState) -cne $before) {
		throw 'Worktree scope changed the index'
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
		if ($watch.watchBufferBytes -ne 16MB -or
			[File]::Exists("$repo/.git/index")) {
			throw 'Missing full watch before the first index'
		}
		$null = Invoke-Program $git @('fastgit', 'stop')
	}
	Test-TrackedAdd
	$repo = "$sandbox/worktree paths"
	$repos += $repo
	Test-WorktreePaths
	Write-Output 'Portable index, SHA1DC, tracked add, commit and worktree paths passed.'
} finally {
	Remove-TestSandbox $repos
}
