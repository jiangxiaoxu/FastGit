#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][Alias('Git')][string]$StockGit
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$StockGit = (Get-Item -LiteralPath $StockGit).FullName
$git = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if (![File]::Exists($Exe)) { throw "Missing daemon at $Exe" }
$bypass = @{ FASTGIT_BYPASS = '1' }
$scan = '-c', 'core.fsmonitor=false'
$query = '--no-optional-locks', 'status', '--porcelain=v2', '-z'
$utf8 = [Text.Encoding]::UTF8

function Get-NativeText([string[]]$Arguments) {
	$result = Invoke-Program $git $Arguments -Environment $bypass
	$utf8.GetString($result.Stdout)
}

function Initialize-FrozenIndex {
	# A preceding writer can invalidate every FSMonitor bit.
	foreach ($pass in 1, 2) {
		if (Get-NativeText @('status', '--short')) {
			throw 'Expected a clean tree before priming FSMonitor'
		}
	}
}

function Initialize-FrozenEdits(
	[string]$Branch, [string]$Staged, [switch]$StageOnly
) {
	$start = 'checkout', '-qf', '-b', $Branch, $base.Trim()
	$null = Get-NativeText ($scan + $start)
	[File]::WriteAllText("$repo/$Staged", "staged $Branch")
	# A single racy entry makes Git publish the parent's in-memory
	# invalidations before it starts the stash child.
	foreach ($name in $files) {
		[File]::SetLastWriteTimeUtc("$repo/$name", $old)
	}
	$null = Get-NativeText ($scan + @('add', '--', $Staged))
	foreach ($pass in 1, 2) {
		if ((Get-NativeText @('status', '--short')) -cne
			"M  $Staged`n") {
			throw "Expected only staged $Staged before $Branch"
		}
	}
	$debug = Get-NativeText @('ls-files', '--debug')
	$times = [regex]::Matches($debug, '(?m)^\s+mtime: (\d+):')
	$seconds = ([DateTimeOffset]$old).ToUnixTimeSeconds()
	if ($times.Count -ne $files.Count -or
		($times | Where-Object {
			[long]$_.Groups[1].Value -gt $seconds
		}) -or (Get-NativeText @('ls-files', '-f', '--', 'f')) -cne
		"h f`n") {
		throw "Expected old timestamps and a clean FSMN bit for f"
	}
	if ($StageOnly) { return }
	[File]::WriteAllText("$repo/f", "unstaged $Branch")
	if ((Get-NativeText $query) -cnotmatch "^1 M\. [^\0]+ $Staged\0$") {
		throw "Frozen FSMonitor did not hide f from $Branch"
	}
}

function Get-HotQuery([string[]]$Command, $Reference) {
	Get-HotReadStats {
		$actual = Invoke-Program $git $Command
		Assert-ProgramEqual $actual $Reference "$Command"
		Get-Stats
	}
}

function Assert-HotChanges([string]$Expected) {
	if (Get-NativeText $query) {
		throw "Frozen FSMonitor did not hide $Expected"
	}
	$want = Invoke-Program $git ($scan + $query) -Environment $bypass
	$records = $utf8.GetString($want.Stdout) -split "`0"
	$changes = foreach ($line in $records) {
		if (!$line) { continue }
		$fields = $line -split ' ', 9
		"$($fields[1]) $($fields[8])"
	}
	if (($changes -join ', ') -cne $Expected) {
		throw "Expected $Expected from uncached Git, got $changes"
	}
	Get-HotQuery $query $want
}

function Assert-Writer($Before, [string]$Action, [switch]$Prefetch) {
	$timer = [Diagnostics.Stopwatch]::StartNew()
	do {
		$after = Get-Stats
		if (!$after.running -or $after.pid -ne $Before.pid -or
			$after.writerChecks -le $Before.writerChecks) {
			throw "$Action did not consult the hot daemon"
		}
		if (!$Prefetch -or
			$after.indexPrefetches -gt $Before.indexPrefetches) {
			return
		}
		if ($after.overflows -gt $Before.overflows) {
			Write-Host "$Action saw a gap: $($after.lastGap)"
			return
		}
		Start-Sleep -Milliseconds 50
	} while ($timer.Elapsed.TotalSeconds -lt 5)
	$stats = @($Before, $after) | ConvertTo-Json -Compress
	throw "No index prefetch after $Action. $stats"
}

function Assert-IdleService([string]$Action) {
	$idle = Get-Stats
	if (!$idle.running -or $idle.watching -or $idle.generation -or
		$idle.hits -or $idle.misses -or $idle.indexEntries -or
		$idle.writerChecks -or $idle.indexPrefetches) {
		throw "$Action activated the idle daemon"
	}
}

function Get-WriterBaseline([switch]$Empty) {
	$list = 'ls-files', '-mz'
	if ($Empty) {
		$total = $clean = 3
	} else {
		$list += '--', 'anchor'
		$total = 8195
		$clean = 1
	}
	$read = Invoke-Program $git $list
	$before = Get-Stats -Wait
	if ($read.Stdout.Length -or $read.Stderr.Length -or !$before.watching -or
		$before.indexEntries -ne $total -or
		($before.journal -and $before.cleanEntries -ne $clean)) {
		throw "Expected $clean verified entries out of $total. $before"
	}
	$before
}

function Assert-WriterTrace([string]$Path, [hashtable]$Expected) {
	$events = Get-Content -LiteralPath $Path | ConvertFrom-Json
	foreach ($key in $Expected.Keys) {
		$values = $events | Where-Object {
			$_.sid -ceq $events[0].sid -and $_.event -ceq 'data' -and $_.key -ceq $key
		} | ForEach-Object value
		if (($values -join ',') -ne $Expected[$key]) {
			throw "Expected one $key=$($Expected[$key]) in $Path. Got [$values]"
		}
	}
}

function Test-UntrackedHints([switch]$Empty) {
	[Directory]::SetLastWriteTimeUtc("$repo/d", $old)
	[Directory]::SetLastWriteTimeUtc($repo, $old)
	foreach ($pass in 1, 2) {
		if ((Get-NativeText @('status', '--porcelain')) -cne "?? d/old`n") {
			throw 'Expected only d/old while priming the untracked cache'
		}
	}
	if (!$Empty) {
		# Even a scoped first read now seeds the full worktree. Leave
		# both d/ entries stat-dirty under the frozen FSMonitor bits so
		# only anchor can be certified before the 4 MiB + 1 hint test.
		foreach ($name in 'd/f', 'd/g') {
			[File]::SetLastWriteTimeUtc("$repo/$name", $old.AddMinutes(-1))
		}
	}
	$before = Get-WriterBaseline -Empty:$Empty
	if (!$Empty) {
		# Restore the indexed stat before commit refreshes it. A stat-only
		# refresh would clear the frozen FSMN bits needed by scoped add.
		foreach ($name in 'd/f', 'd/g') {
			[File]::SetLastWriteTimeUtc("$repo/$name", $old)
		}
	}
	[File]::WriteAllText("$repo/d/new", 'new')
	$status = '--no-optional-locks', 'status', '--porcelain'
	if ((Get-NativeText $status) -cne "?? d/old`n") {
		throw 'Frozen FSMonitor did not hide d/new'
	}
	$trace = "$sandbox/commit-$Empty.trace".Replace('\', '/')
	$got = Invoke-Program $git @('commit', '--porcelain') -ExpectedExit 1 `
		-Environment @{ GIT_TRACE2_EVENT = $trace }
	Assert-Writer $before 'commit --porcelain'
	if ($got.Stderr.Length -or $utf8.GetString($got.Stdout) -cne
		"?? d/new`n?? d/old`n") {
		throw 'Writer hints hid d/new from commit --porcelain'
	}

	# With complete evidence the writer must reopen d/ without falling
	# back to "/" and checking all three tracked files.
	if (!$Empty -or !$before.journal) { return }
	$after = Get-Stats
	if (!$after.journal -or $after.overflows -gt $before.overflows -or
		$after.deferredProbes -gt $before.deferredProbes) { return }
	Assert-WriterTrace $trace @{ apply_count = 0; 'refresh/sum_lstat' = 0; opendir = 1 }
}

function Test-WriterHints {
	# Reuse the frozen hook with only anchor and d/ in the new index.
	$null = Get-NativeText ($scan + @('checkout', '-qf', 'main'))
	$null = Get-NativeText ($scan + @('switch', '--orphan', 'wide'))
	$null = Get-NativeText @('config', 'core.longpaths', 'true')
	$null = Get-NativeText @('config', 'core.fscache', 'false')
	[void][Directory]::CreateDirectory("$repo/d")
	foreach ($name in 'anchor', 'd/f', 'd/g') {
		[File]::WriteAllText("$repo/$name", 'base')
		[File]::SetLastWriteTimeUtc("$repo/$name", $old)
	}
	$null = Get-NativeText ($scan + @('add', '--', 'anchor', 'd'))
	$null = Get-NativeText ($scan + @('commit', '-qm', 'small'))
	$null = Get-NativeText @('config', 'core.untrackedCache', 'true')
	[File]::WriteAllText("$repo/d/old", 'old')
	Test-UntrackedHints -Empty
	# Drop the verified d/f and d/g before warming just anchor.
	$null = Invoke-Program $git @('fastgit', 'stop')
	[File]::Delete("$repo/d/new")

	# 8191 * 512 + 505 bytes, plus d/f and d/g including NULs, force
	# the 4 MiB + 1 writer payload to collapse to d/. Keep it index-only.
	$oid = (Get-NativeText @('rev-parse', ':d/f')).Trim()
	$entries = [Text.StringBuilder]::new()
	$pad = '文' * 168
	for ($i = 0; $i -lt 8191; $i++) {
		[void]$entries.Append("100644 $oid`td/$($i.ToString('D5'))$pad`0")
	}
	[void]$entries.Append("100644 $oid`td/0$('文' * 167)`0")
	$null = Invoke-Program $git @('update-index', '--add', '-z', '--index-info') `
		-Environment $bypass -StdinBytes ($utf8.GetBytes($entries.ToString()))
	$names = Invoke-Program $git @('ls-files', '-z', '--', 'd/0*') -Environment $bypass
	if ($names.Stdout.Length + 8 -ne 4MB + 1) { throw 'Wrong writer hint size' }
	$null = Invoke-Program $git @('update-index', '--skip-worktree', '-z', '--stdin') `
		-Environment $bypass -StdinBytes $names.Stdout
	$null = Get-NativeText ($scan + @('commit', '-qm', 'wide'))
	Test-UntrackedHints

	[File]::WriteAllText("$repo/d/f", 'hidden edit')
	if ((Get-NativeText @('ls-files', '-f', '--', 'd/f', 'd/g')) -cne
		"h d/f`nh d/g`n" -or (Get-NativeText @('diff-files', '--', 'd/f'))) {
		throw 'Expected clean FSMN bits to hide d/f before scoped add'
	}
	$before = Get-WriterBaseline
	$trace = "$sandbox/scoped-add.trace".Replace('\', '/')
	$null = Invoke-Program $git @('add', '--', 'd/f') -Environment @{ GIT_TRACE2_EVENT = $trace }
	Assert-Writer $before 'scoped add with directory hints'
	Assert-WriterTrace $trace @{ 'preload/sum_lstat' = 1 }
	if ((Get-NativeText @('cat-file', 'blob', ':d/f')) -cne 'hidden edit' -or
		(Get-NativeText @('ls-files', '-f', '--', 'd/g')) -cne "h d/g`n") {
		throw 'Directory hints lost the edit to d/f or cleared d/g'
	}
}

function Get-StashWriterStats($Reference, [bool]$Cold) {
	if ($Cold) {
		$null = Invoke-Program $git @('fastgit', 'stop')
		return
	}
	Get-HotQuery $query $Reference
}

function Invoke-StashPush([string[]]$Command, $Before) {
	$null = Invoke-Program $git $Command
	if ($Before) {
		Assert-Writer $Before "$Command"
	} elseif ((Get-Stats).running) {
		throw 'Stash started a cold daemon'
	}
}

function Assert-Rejected([string[]]$Command, $Before) {
	$got = Invoke-Program $git $Command -ExpectedExit 1
	Assert-Writer $Before "$Command"
	$want = Invoke-Program $git ($scan + $Command) -Environment $bypass `
		-ExpectedExit 1
	Assert-ProgramEqual $got $want "$Command"
	if (!$utf8.GetString($got.Stderr).Contains('conflict') -or
		[File]::ReadAllText("$repo/conflict") -cne 'local edit' -or
		(Get-NativeText @('branch', '--show-current')) -cne "main`n" -or
		(Get-NativeText @('rev-parse', 'HEAD')) -cne $base) {
		throw "$Command did not protect the local edit and HEAD"
	}
}

function Test-PathspecFilename {
	# Git consumes the next argument as a filename, even for -n or -h.
	# Start each spelling from the same clean bit hiding the edit to f.
	$index = "$repo/.git/index"
	$original = [File]::ReadAllBytes($index)
	$edit = [File]::ReadAllText("$repo/f")
	$ref = @{ GIT_INDEX_FILE = "$sandbox/pathspec.index" }
	$list = 'ls-files', '--stage', '-z'
	$names = '-n', '-h', '--dry-run'
	foreach ($name in $names) { [File]::WriteAllText("$repo/$name", "f`n") }
	foreach ($command in @('add', '--pathspec-from-file', '-n'),
		@('add', '--pathspec-from-file=-n'),
		@('stage', '--pathspec-from-file', '-n'),
		@('stage', '--pathspec-from-file=-n'),
		@('stage', '--pathspec-from-file', '-h'),
		@('rm', '--pathspec-from-file', '-n'),
		@('rm', '--pathspec-from-file=-n'),
		@('restore', '--pathspec-from-file', '--dry-run'),
		@('checkout', '--pathspec-from-file', '-h')) {
		[File]::WriteAllBytes($ref.GIT_INDEX_FILE, $original)
		$remove = $command[0] -eq 'rm'
		$want = Invoke-Program $StockGit ($scan + $command) -Environment $ref `
			-ExpectedExit ([int]$remove)
		$entries = Invoke-Program $StockGit $list -Environment $ref
		# The reference index is private, but both commands use the same file.
		$expected = [File]::ReadAllText("$repo/f")
		$restore = $command[0] -in 'restore', 'checkout'
		if ($restore) {
			if ($expected -cne 'base') { throw "Git did not restore f for $command" }
			[File]::WriteAllText("$repo/f", $edit)
		}
		$got = Invoke-Program $git $command -ExpectedExit -1
		if (![File]::Exists("$repo/f") -or [File]::ReadAllText("$repo/f") -cne $expected) {
			throw "$command did not leave the expected contents of f"
		}
		if ($remove -and ![Linq.Enumerable]::SequenceEqual($original, [File]::ReadAllBytes($index))) {
			throw "$command changed the index after rejecting removal"
		}
		Assert-ProgramEqual $got $want "$command"
		Assert-ProgramEqual (Invoke-Program $StockGit $list) $entries "$command index"
		if ($restore) { [File]::WriteAllText("$repo/f", $edit) }
		[File]::WriteAllBytes($index, $original)
	}
	foreach ($name in $names) { [File]::Delete("$repo/$name") }
}

function Test-DelayedPathspec([string]$Verb, [string]$GitDir = "$repo/.git",
	[string]$Other) {
	# Reuse the isolated reader's environment but keep stdin open.
	$probe = @{}
	$before = Get-HotReadStats {
		$read = Invoke-Program $git $query -OnStarted {
			param($reader)
			$probe.Start = $reader.StartInfo
		}
		if ($read.Stdout.Length -or $read.Stderr.Length) {
			throw "Expected a clean tree before delayed $Verb"
		}
		Get-Stats
	}
	$start = $probe.Start
	$start.ArgumentList.Clear()
	$command = $Verb, '--pathspec-from-file=-', '--pathspec-file-nul'
	if ($Other -and $Verb -eq 'add') { $command += '-u' }
	foreach ($arg in $command) { $start.ArgumentList.Add($arg) }
	$ref = @{ GIT_INDEX_FILE = "$sandbox/$Verb.index" }
	if ($Other) { $ref.GIT_INDEX_FILE = "$sandbox/retarget-$Verb.index" }
	[File]::Copy("$GitDir/index", $ref.GIT_INDEX_FILE)
	$edit = "edited during $Verb"
	$data = $utf8.GetBytes("late file`0" * 16384)
	$writer = [Diagnostics.Process]::Start($start)
	$stdout = [MemoryStream]::new()
	$stderr = [MemoryStream]::new()
	try {
		$out = $writer.StandardOutput.BaseStream.CopyToAsync($stdout)
		$err = $writer.StandardError.BaseStream.CopyToAsync($stderr)
		# Exceed the pipe buffer to prove Git is reading pathspecs.
		$pipe = $writer.StandardInput.BaseStream
		if (!$pipe.WriteAsync($data, 0, $data.Length).Wait(5000)) {
			throw "$Verb did not consume the pathspec pipe"
		}
		$pending = Get-Stats
		if (!$pending.running -or $pending.pid -ne $before.pid) {
			throw "Lost the hot daemon during $Verb"
		}
		[File]::WriteAllText("$repo/late file", $edit)
		if ((Get-NativeText $query) -or $writer.HasExited) {
			throw "Expected a hidden edit before $Verb received EOF"
		}
		if ($Other) {
			# Both writers must remember the original index. Only add
			# holds the lock before EOF. The other index lacks 'late file'.
			if ([File]::Exists("$GitDir/index.lock") -ne ($Verb -eq 'add')) {
				throw "Unexpected index lock during $Verb pathspec input"
			}
			$link = [File]::ReadAllText("$repo/.git")
			[File]::SetAttributes("$repo/.git", [FileAttributes]::Normal)
			[File]::WriteAllText("$repo/.git", "gitdir: $Other`n")
			$bytes = [File]::ReadAllBytes("$Other/index")
			$null = Invoke-Program $git @('ls-files', '-mz')
			$pending = Get-Stats -Wait
			if (!$pending.watching -or $pending.indexEntries -ne 1 -or
				($pending.journal -and $pending.cleanEntries -ne 1)) {
				throw 'Expected the other index to verify only keep'
			}
		}
		$writer.StandardInput.Close()
		if (!$writer.WaitForExit(10000) -or !$out.Wait(5000) -or
			!$err.Wait(5000)) {
			throw "$Verb did not finish after pathspec EOF"
		}
		$got = [pscustomobject]@{
			ExitCode = $writer.ExitCode
			Stdout = $stdout.ToArray()
			Stderr = $stderr.ToArray()
		}
	} finally {
		if (!$writer.HasExited) {
			$writer.Kill($true)
			[void]$writer.WaitForExit(5000)
		}
		$writer.Dispose()
		$stdout.Dispose()
		$stderr.Dispose()
	}
	if ($Other) {
		[File]::WriteAllText("$repo/.git", $link)
		if ([File]::Exists("$Other/index.lock") -or
			![Linq.Enumerable]::SequenceEqual($bytes, [File]::ReadAllBytes("$Other/index"))) {
			throw "Delayed $Verb locked or changed the other index"
		}
	}
	if ([File]::Exists("$GitDir/index.lock")) {
		throw "$Verb left index.lock after reading pathspecs"
	}
	if (![File]::Exists("$repo/late file") -or
		[File]::ReadAllText("$repo/late file") -cne $edit) {
		throw ("$Verb lost the edit (exit $($got.ExitCode)) " +
			$utf8.GetString($got.Stderr))
	}
	$code = [int]($Verb -eq 'rm')
	$want = Invoke-Program $StockGit ($scan + $command) -Environment $ref `
		-StdinBytes $data -ExpectedExit $code
	Assert-ProgramEqual $got $want "delayed $Verb"
	$list = 'ls-files', '--stage', '-z'
	$want = Invoke-Program $StockGit $list -Environment $ref
	$got = Invoke-Program $StockGit $list
	Assert-ProgramEqual $got $want "staged entries after delayed $Verb"
	Assert-Writer $pending "$Verb after pathspec EOF"
	if ($Other -and $Verb -eq 'add') { return }
	$reset = 'checkout', 'HEAD', '--', 'late file'
	$null = Get-NativeText ($scan + $reset)
	Initialize-FrozenIndex
}

function Test-RetargetedWriters([string]$Repo) {
	[void][Directory]::CreateDirectory($repo)
	$first = "$sandbox/first"
	$other = "$sandbox/second".Replace('\', '/')
	foreach ($name in 'keep', 'late file') {
		[File]::WriteAllText("$repo/$name", 'base')
		[File]::SetLastWriteTimeUtc("$repo/$name", $old)
	}
	$init = 'init', '-q', '--template=', '--separate-git-dir'
	$null = Get-NativeText ($init + $other)
	$null = Get-NativeText @('add', 'keep')
	[File]::Delete("$repo/.git")
	$null = Get-NativeText ($init + $first)
	$null = Get-NativeText @('add', '--all')
	$null = Get-NativeText @('-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm', 'base')
	[File]::WriteAllText("$sandbox/frozen", ($hook -join "`n"))
	[File]::AppendAllLines("$first/config", [string[]]@(
		'[core]', 'fsmonitor = ../frozen', 'fsmonitorHookVersion = 2'))
	Initialize-FrozenIndex
	Test-DelayedPathspec 'rm' $first $other
	Test-DelayedPathspec 'add' $first $other
}

$sandbox = New-TestSandbox
$repo = "$sandbox/writer hints"
$add = 'add', '-u'
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $git @('init', '-q', '-b', 'main')
	$null = Invoke-Program $git @('config', 'user.name', 'Test')
	$null = Invoke-Program $git @('config', 'user.email', 'a@test.invalid')
	$files = 'conflict', 'edit', 'gone', 'keep', 'late file', 'tracked',
		'only-exact', 'f', 'g'
	$old = [DateTime]::UtcNow.AddMinutes(-10)
	foreach ($name in $files) {
		[File]::WriteAllText("$repo/$name", 'base')
		[File]::SetLastWriteTimeUtc("$repo/$name", $old)
	}
	$null = Invoke-Program $git (@('add', '--') + $files)
	$null = Invoke-Program $git @('commit', '-qm', 'base')
	if ((Get-Stats).running) { throw 'Cold writers started a daemon' }

	$null = Invoke-Program $git @('fastgit', 'start')
	$null = Invoke-Program $git @('switch', '-qc', 'other')
	[File]::WriteAllText("$repo/conflict", 'other branch')
	$null = Invoke-Program $git @('commit', '-qam', 'other')
	$null = Invoke-Program $git @('switch', '-q', 'main')
	[File]::SetLastWriteTimeUtc("$repo/conflict", $old)
	Assert-IdleService 'Switch and commit'

	# Only return a V2 token. Prime FSMN on the clean tree.
	$hook = '#!/bin/sh', '[ "$1" = "2" ] || exit 1', "printf 'frozen\0'", ''
	[void][Directory]::CreateDirectory("$repo/.git/hooks")
	[File]::WriteAllText("$repo/.git/hooks/frozen", ($hook -join "`n"))
	$null = Invoke-Program $git @('config', 'core.fsmonitor',
		'.git/hooks/frozen')
	$null = Invoke-Program $git @('config', 'core.fsmonitorHookVersion',
		'2')
	Initialize-FrozenIndex

	# Only f is selected. Keep the unrelated FSMN bit for g even when
	# no service is available to supply a list of dirty files.
	$null = Invoke-Program $git @('fastgit', 'stop')
	$bits = 'ls-files', '-f', '--', 'f', 'g'
	foreach ($flag in '--no-fsmonitor-valid', '--fsmonitor-valid',
		'--no-fsmonitor-v', '--fsmonitor-v') {
		$null = Invoke-Program $git @('update-index', $flag, 'f')
		$tag = if ($flag.StartsWith('--no-')) { 'H' } else { 'h' }
		if ((Get-NativeText $bits) -cne "$tag f`nh g`n") {
			throw "Unexpected monitor flags after $flag"
		}
	}
	[File]::WriteAllText("$repo/f", 'scoped edit')
	if (Get-NativeText $query) { throw 'Expected a hidden edit to f' }
	Test-PathspecFilename
	$null = Invoke-Program $git @('add', '--', 'f')
	if ((Get-NativeText @('cat-file', 'blob', ':f')) -cne 'scoped edit' -or
		(Get-NativeText @('ls-files', '-f', '--', 'g')) -cne "h g`n" -or
		(Get-Stats).running) {
		throw 'Scoped add missed f, cleared g or started a daemon'
	}
	$null = Get-NativeText ($scan + @('checkout', 'HEAD', '--', 'f'))
	Initialize-FrozenIndex

	# Make an edit invisible to both the frozen hook and a status
	# baseline built with FSCache. A writer still needs to recheck f.
	$null = Get-NativeText @('config', 'core.fscache', 'true')
	$filter = 'if test "$(git config --get core.fscache)" = true; then cat >/dev/null && printf base; else cat; fi'
	$null = Get-NativeText @('config', 'filter.probe.clean', $filter)
	[File]::WriteAllText("$repo/.git/info/attributes", 'f filter=probe')
	[File]::WriteAllText("$repo/f", 'edit')
	[File]::SetLastWriteTimeUtc("$repo/f", $old.AddMinutes(1))
	$off = '-c', 'core.fscache=false'
	if ((Get-NativeText ($off + $query)) -or
		(Get-NativeText ($off + $scan + $query)) -cnotmatch '^1 \.M [^\0]+ f\0$') {
		throw 'Expected only the strict check to find f'
	}
	$before = Assert-HotChanges ''
	$null = Invoke-Program $git ($off + @('add', '--', 'f'))
	Assert-Writer $before 'add after FSCache status'
	if ((Get-NativeText @('cat-file', 'blob', ':f')) -cne 'edit') {
		throw 'The FSCache baseline hid an edit from add'
	}
	[File]::Delete("$repo/.git/info/attributes")
	$null = Get-NativeText @('config', '--unset', 'filter.probe.clean')
	$null = Get-NativeText @('config', '--unset', 'core.fscache')
	$null = Get-NativeText ($scan + @('checkout', 'HEAD', '--', 'f'))
	Initialize-FrozenIndex

	# Plain status must find the edit before the next writer.
	$plain = '--no-optional-locks', 'status'
	[File]::WriteAllText("$repo/only-exact", 'plain edit')
	$want = Invoke-Program $git ($scan + $plain) -Environment $bypass
	if ((Get-NativeText $plain).Contains('only-exact') -or
		!$utf8.GetString($want.Stdout).Contains('only-exact')) {
		throw 'Expected only uncached Git to see the plain status edit'
	}
	$before = Get-HotQuery $plain $want
	$null = Invoke-Program $git $add
	Assert-Writer $before 'add -u after plain status'
	$blob = Get-NativeText @('cat-file', 'blob', ':only-exact')
	if ($blob -cne 'plain edit') { throw 'Plain status lost the edit' }
	$null = Invoke-Program $git @('checkout', 'HEAD', '--', 'only-exact')
	Initialize-FrozenIndex

	Test-DelayedPathspec 'add'
	Test-DelayedPathspec 'rm'

	# The target is still a fast-forward from main.
	$base = Get-NativeText @('rev-parse', 'HEAD')
	[File]::WriteAllText("$repo/conflict", 'local edit')
	foreach ($verb in 'checkout', 'switch', 'merge') {
		$before = Assert-HotChanges '.M conflict'
		$command = @($verb)
		if ($verb -eq 'merge') { $command += '--ff-only' }
		Assert-Rejected ($command + 'other') $before
	}

	# Both status and the hook now hide the edit. Consume the external
	# index change so it cannot force a blanket invalidation on checkout.
	foreach ($flag in '--assume-unchanged', '--fsmonitor-valid') {
		$null = Get-NativeText @('update-index', $flag, 'conflict')
	}
	foreach ($verb in 'checkout', 'switch') {
		$before = Assert-HotChanges ''
		foreach ($flag in '-v', '-f') {
			$list = 'ls-files', $flag, '--', 'conflict'
			if ((Get-NativeText $list) -cne "h conflict`n") {
				throw "Expected lowercase $flag tag"
			}
		}
		Assert-Rejected @($verb, 'other') $before
	}
	foreach ($flag in '--no-assume-unchanged', '--fsmonitor-valid') {
		$null = Get-NativeText @('update-index', $flag, 'conflict')
	}
	$null = Assert-HotChanges '.M conflict'
	$null = Invoke-Program $git @('checkout', '-q', '--force', 'other')
	if ([File]::ReadAllText("$repo/conflict") -cne 'other branch' -or
		(Get-NativeText @('branch', '--show-current')) -cne "other`n") {
		throw 'Forced checkout failed to replace the local edit'
	}
	$null = Invoke-Program $git @('switch', '-q', 'main')
	Initialize-FrozenIndex

	[File]::WriteAllText("$repo/edit", 'staged')
	[File]::Delete("$repo/gone")
	[File]::WriteAllText("$repo/keep", 'temporary')
	$before = Assert-HotChanges '.M edit, .D gone, .M keep'
	[File]::WriteAllText("$repo/keep", 'base')
	# Use a second index to exercise Git with and without the stale bits.
	$ref = $bypass + @{ GIT_INDEX_FILE = "$sandbox/reference.index" }
	[File]::Copy("$repo/.git/index", $ref.GIT_INDEX_FILE)
	$null = Invoke-Program $git $add -Environment $ref
	$diff = 'diff', '--cached', '--name-only'
	if ((Invoke-Program $git $diff -Environment $ref).Stdout.Length) {
		throw 'Native add -u did not reproduce the false clean result'
	}
	$want = Invoke-Program $git ($scan + $add) -Environment $ref
	Assert-ProgramEqual (Invoke-Program $git $add) $want 'add -u'
	Assert-Writer $before 'add -u' -Prefetch
	$stage = 'ls-files', '--stage', '-z'
	$want = Invoke-Program $git $stage -Environment $ref
	$got = Invoke-Program $git $stage -Environment $bypass
	Assert-ProgramEqual $got $want 'staged entries after add -u'
	if ((Get-NativeText $diff) -cne "edit`ngone`n" -or
		(Get-NativeText @('cat-file', 'blob', ':edit')) -cne 'staged') {
		throw 'Expected only the edit and deletion in the index'
	}
	$null = Invoke-Program $git @('commit', '-qm', 'staged')

	$late = 'ls-files', '-f', '--', 'late file'
	if ((Get-NativeText $late) -cne "h late file`n") {
		throw 'Expected the pending edit to start FSMonitor-clean'
	}
	[File]::WriteAllText("$repo/tracked", 'known edit')
	$before = Assert-HotChanges '.M tracked'
	# No status between this edit and the writer.
	[File]::WriteAllText("$repo/late file", 'last minute')
	$null = Invoke-Program $git @('commit', '-a', '-qm', 'updated')
	Assert-Writer $before 'commit -a'
	if ((Get-NativeText @('cat-file', 'blob', 'HEAD:tracked')) -cne
		'known edit' -or
		(Get-NativeText @('cat-file', 'blob', 'HEAD:late file')) -cne
		'last minute') {
		throw 'commit -a lost a known or pending edit'
	}

	# An unrelated Git process can replace just the index. No edit
	# notification arrives when it puts old "clean" FSMN bits back.
	Initialize-FrozenIndex
	$path = "$repo/.git/index"
	$previous = "$sandbox/old.index"
	[File]::Copy($path, $previous)
	[File]::WriteAllText("$repo/edit", 'replacement')
	$null = Get-NativeText ($scan + $add)
	$want = Invoke-Program $git ($scan + $query) -Environment $bypass
	if (!$utf8.GetString($want.Stdout).StartsWith('1 M. ')) {
		throw 'Expected only a staged change'
	}
	$before = Get-HotQuery $query $want
	[File]::Move($previous, $path, $true)
	if (Get-NativeText $query) { throw 'Old FSMN bits were not stale' }
	$null = Invoke-Program $git $add
	Assert-Writer $before 'add -u after external index replacement'
	if ((Get-NativeText @('cat-file', 'blob', ':edit')) -cne
		'replacement') {
		throw 'External index replacement hid a worktree change'
	}

	$null = Get-NativeText @('config', 'core.untrackedCache', 'false')
	# The first edit predates the watch. An index-only service can see
	# the second edit but cannot infer a complete set of dirty paths.
	$prefix = @{ f = 'unstaged'; g = 'staged'; 'late file' = 'late' }
	foreach ($case in 'cold-commit', 'idle-add', 'listing-stash') {
		Initialize-FrozenEdits $case 'g'
		$null = Invoke-Program $git @('fastgit', 'stop')
		if ($case -eq 'idle-add') {
			$null = Invoke-Program $git @('fastgit', 'start')
		} elseif ($case -eq 'listing-stash') {
			$want = Invoke-Program $git $stage -Environment $bypass
			$before = Get-HotQuery $stage $want
			if (!$before.indexHits -or $before.indexEntries -ne $files.Count -or
				$before.cleanEntries -or $before.directoryViews -or
				$before.trackedMisses -or $before.directoryMisses) {
				throw 'Expected only the index to be cached'
			}
		}
		[File]::WriteAllText("$repo/late file", "late $case")
		if ((Get-NativeText $query) -cnotmatch "^1 M\. [^\0]+ g\0$") {
			throw "Expected both edits to be hidden for $case"
		}
		switch ($case) {
			'cold-commit' {
				# -m consumes --dry-run as the subject. -a must include both edits.
				$null = Invoke-Program $git @('commit', '-qam', '--dry-run')
				if ((Get-Stats).running) { throw 'Commit started a daemon' }
				if ((Get-NativeText @('log', '-1', '--format=%s')) -cne "--dry-run`n") {
					throw 'Commit lost the subject following -m'
				}
				$tree = 'HEAD'
			}
			'idle-add' {
				$null = Invoke-Program $git $add
				Assert-IdleService 'Add'
				$tree = ''
			}
			'listing-stash' {
				Invoke-StashPush @('stash', 'push') $before
				if (Get-NativeText ($scan + $query)) {
					throw 'Stash left a hidden edit behind'
				}
				$tree = 'stash'
			}
		}
		foreach ($name in $prefix.Keys) {
			$blob = Get-NativeText @('cat-file', 'blob', "${tree}:$name")
			if ($blob -cne "$($prefix[$name]) $case") {
				throw "$case missed an edit to $name"
			}
		}
		if ($tree -eq 'stash') {
			$null = Invoke-Program $git @('stash', 'pop', '--index')
		}
	}

	# The stash child must save f before the parent resets the worktree.
	# Staged g alone is enough to trigger autostash even if f was missed.
	$tip = Get-NativeText @('rev-parse', 'other')
	foreach ($verb in 'rebase', 'merge') {
		$branch = "autostash-$verb"
		Initialize-FrozenEdits $branch 'g'
		$want = Invoke-Program $git ($scan + $query) `
			-Environment $bypass
		$records = $utf8.GetString($want.Stdout) -split "`0"
		if ($records[0] -cnotmatch '^1 \.M .* f$' -or
			$records[1] -cnotmatch '^1 M\. .* g$') {
			throw "Missing unstaged f or staged g before $verb"
		}
		$before = Get-HotQuery $query $want
		$cmd = '-c', 'user.name=Test', $verb, '--autostash', 'other'
		$result = Invoke-Program $git $cmd
		Assert-Writer $before "$cmd"
		if (!$utf8.GetString($result.Stdout).Contains(
			'Created autostash:')) {
			throw "$verb skipped autostash"
		}
		if ([File]::ReadAllText("$repo/f") -cne "unstaged $branch") {
			throw "$verb --autostash lost the unstaged edit"
		}
		if ([File]::ReadAllText("$repo/g") -cne "staged $branch") {
			throw "$verb --autostash lost the staged edit"
		}
		$current = Get-NativeText @('branch', '--show-current')
		if ((Get-NativeText @('rev-parse', 'HEAD')) -cne $tip -or
			$current -cne "$branch`n") {
			throw "$verb --autostash left the wrong HEAD"
		}
		if ((Get-NativeText @('stash', 'list')) -or
			[File]::Exists("$repo/.git/MERGE_AUTOSTASH") -or
			[File]::Exists("$repo/.git/rebase-apply/autostash") -or
			[File]::Exists("$repo/.git/rebase-merge/autostash")) {
			throw "$verb left an unapplied autostash"
		}
	}

	# The worktree version of a partially staged file can differ from
	# both HEAD and the index. Check the two stash trees separately.
	foreach ($case in 'implicit', 'explicit', 'cold') {
		Initialize-FrozenEdits $case 'f'
		$command = 'stash', 'push'
		if ($case -eq 'implicit') {
			$command = 'stash', '-u'
			[File]::WriteAllText("$repo/draft", 'untracked')
		}
		$want = Invoke-Program $git ($scan + $query) `
			-Environment $bypass
		if (!$utf8.GetString($want.Stdout).StartsWith('1 MM ')) {
			throw 'Expected a partially staged file'
		}
		$before = Get-StashWriterStats $want ($case -eq 'cold')
		Invoke-StashPush $command $before
		$work = Get-NativeText @('cat-file', 'blob', 'stash@{0}:f')
		$saved = Get-NativeText @('cat-file', 'blob', 'stash@{0}^2:f')
		if ($work -cne "unstaged $case" -or
			$saved -cne "staged $case" -or
			[File]::ReadAllText("$repo/f") -cne 'base' -or
			(Get-NativeText ($scan + $query))) {
			throw "Incorrect stash contents or reset for $case"
		}
		$draft = 'cat-file', 'blob', 'stash@{0}^3:draft'
		if ($case -eq 'implicit' -and
			(Get-NativeText $draft) -cne 'untracked') {
			throw 'Implicit stash -u lost an untracked file'
		}
	}

	# Staged g triggers the reset even when FSMonitor hides the
	# replacement of f. Its child must survive without -u.
	foreach ($case in 'df-hot', 'df-cold') {
		Initialize-FrozenEdits $case 'g' -StageOnly
		$staged = Invoke-Program $git ($scan + $query) `
			-Environment $bypass
		$before = Get-StashWriterStats $staged ($case -eq 'df-cold')
		[File]::Delete("$repo/f")
		[void][Directory]::CreateDirectory("$repo/f")
		[File]::WriteAllText("$repo/f/child", $case)
		$frozen = Invoke-Program $git $query -Environment $bypass
		Assert-ProgramEqual $frozen $staged "frozen status for $case"
		$index = Get-NativeText $stage
		$want = Invoke-Program $git ($scan + $query) `
			-Environment $bypass
		Invoke-StashPush @('stash', 'push') $before
		$child = 'cat-file', 'blob', 'stash^3:f/child'
		if ((Get-NativeText @('ls-tree', 'stash', '--', 'f')) -or
			(Get-NativeText $child) -cne $case -or
			[File]::ReadAllText("$repo/f") -cne 'base' -or
			(Get-NativeText ($scan + $query))) {
			throw "Incorrect stash contents or reset for $case"
		}
		$null = Invoke-Program $git @('stash', 'pop', '--index')
		$got = Invoke-Program $git ($scan + $query) `
			-Environment $bypass
		Assert-ProgramEqual $got $want "pop --index for $case"
		if ((Get-NativeText $stage) -cne $index -or
			[File]::ReadAllText("$repo/f/child") -cne $case) {
			throw "Incorrect index or child after pop for $case"
		}
	}

	Test-WriterHints
	Test-RetargetedWriters "$sandbox/retarget"
	Write-Host 'Portable writer checks passed with frozen FSMonitor.'
} finally {
	Remove-TestSandbox @($repo, "$sandbox/retarget")
}
