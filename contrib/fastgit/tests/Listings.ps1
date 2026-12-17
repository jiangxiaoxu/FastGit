#requires -Version 7.2
using namespace System.IO

param([string]$Exe, [string]$Git, [switch]$Overflow)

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
if (!$Git) {
	$Git = (Get-Command git.exe -CommandType Application |
		Select-Object -First 1).Source
}
$Git = (Get-Item -LiteralPath $Git).FullName
$cached = 'ls-files', '--cached'
$stage = 'ls-files', '--stage', '-z'
$others = 'ls-files', '--others', '--exclude-standard', '-z'
$rawOthers = 'ls-files', '-oz'
$text = 'ls-files', '-o', '--full-name', '--exclude-standard'
$status = 'status', '--porcelain=v2', '-z'
$utf8 = [Text.Encoding]::UTF8

function Invoke-Native([string[]]$Command, [string]$Directory = $repo) {
	Invoke-Program $Git $Command $Directory -Environment @{ FASTGIT_BYPASS = '1' }
}

function Read-Checked([string[]]$Command, [string]$Pattern, [switch]$AllowForwarded) {
	$data = [File]::ReadAllBytes($index)
	$mtime = [File]::GetLastWriteTimeUtc($index)
	$read = @('--no-optional-locks') + $Command
	$actual = Invoke-Program $client $read -ExpectedExit -1
	$expected = Invoke-Native $read
	Assert-ProgramEqual $actual $expected "$Command"
	if ($Pattern -and $utf8.GetString($expected.Stdout) -cnotmatch $Pattern) {
		throw "Unexpected Git output for $Command. Expected /$Pattern/"
	}
	if ([File]::GetLastWriteTimeUtc($index) -ne $mtime -or
		![Linq.Enumerable]::SequenceEqual($data, [File]::ReadAllBytes($index))) {
		throw "$Command changed the index"
	}
	$after = Get-Stats
	if (!$after.watching -or (!$AllowForwarded -and $after.forwarded) -or $after.indexWrites) {
		throw "$Command lost acceleration. $($after | ConvertTo-Json -Compress)"
	}
	$after
}

function Assert-Hit([string[]]$Command, $Before) {
	$after = Read-Checked $Command
	if ($Command -contains '--others') {
		Assert-ReadContinuity $Before $after "hot $Command" -Others
	}
	if ($after.pid -ne $Before.pid -or $after.hits -ne $Before.hits + 1 -or
		$after.misses -ne $Before.misses -or $after.gitCalls -ne $Before.gitCalls) {
		$data = @($Before, $after) | Select-Object pid, hits, misses, gitCalls,
			cachedReplies, fullScans, untrackedScans, overflows, lastGap,
			lastInvalidation, baselineStarts | ConvertTo-Json -Compress
		throw "Expected a hot reply for $Command. $data"
	}
	$after
}

function Test-IndependentListing([scriptblock]$OnWarm, [string[]]$Command = $others) {
	Invoke-MonitoredTrial {
		param($retry)
		if ($retry) {
			$null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
			$null = Read-Checked $stage
		}
		$before = Get-Stats
		$after = Read-Checked $Command
		Assert-ReadContinuity $before $after "cold $Command" -Others -DeferredDelete
		# A deferred ReFS close can also arrive during discovery. The
		# daemon must discard that scan, reopen the watch and enumerate
		# once more. Repeat the complete cold/hot measurement once.
		if (!$retry -and $before.journal -and $after.running -and $after.pid -eq $before.pid -and
			$after.lastGap -ceq 'USN missing parent' -and $after.lastGapDetail -clike 'delete *' -and
			$after.lastInvalidation -ceq 'working tree changed during query: USN missing parent' -and
			$after.overflows -eq $before.overflows + 1 -and
			$after.baselineStarts -eq $before.baselineStarts + 1 -and
			$after.generation -eq $before.generation + 1 -and
			$after.hits -eq $before.hits -and $after.misses -eq $before.misses + 2 -and
			$after.untrackedScans -eq $before.untrackedScans + 2 -and
			$after.gitCalls -eq $before.gitCalls + 4 -and !$after.observedAt -and
			$after.fullScans -eq $before.fullScans -and $after.statScans -eq $before.statScans -and
			$after.incrementalScans -eq $before.incrementalScans -and
			$after.indexTransitions -eq $before.indexTransitions) {
			$gap = [InvalidOperationException]::new("Cold $Command retried after $($after.lastGapDetail)")
			$gap.Data['FastGitReadGap'] = $true
			$gap.Data['FastGitPid'] = $after.pid
			throw $gap
		}
		if ($after.observedAt -or $after.fullScans -ne $before.fullScans -or
			$after.statScans -ne $before.statScans -or
			$after.untrackedScans -ne $before.untrackedScans + 1 -or
			$after.gitCalls -ne $before.gitCalls + 1) {
			$data = @($before, $after) | Select-Object hits, misses, fullScans, statScans,
				untrackedScans, gitCalls, observedAt, generation, baselineStarts,
				overflows, lastGap, lastGapDetail, lastInvalidation, indexTransitions,
				backgroundBatches, incrementalScans | ConvertTo-Json -Compress
			throw "Cold ls-files --others must enumerate only untracked paths. $data"
		}
		if ($OnWarm -and !$after.journal) {
			Write-Host 'USN unavailable. Checking listing output without requiring reuse across writes.'
			return
		}
		$warm = Assert-Hit $Command $after
		if ($OnWarm) { & $OnWarm $warm }
	}
}

function Test-SavedWrites([string]$Repo) {
	$index = "$repo/.git/index"
	$log = "$repo/Saved/Logs/Editor/session"
	[void][Directory]::CreateDirectory([Path]::GetDirectoryName($log))
	[void][Directory]::CreateDirectory("$repo/src")
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	[File]::WriteAllText("$repo/.gitignore", "/Saved/`n")
	[File]::WriteAllText("$repo/src/anchor", 'base')
	$null = Invoke-Native @('add', '--', 'src/anchor', '.gitignore')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	[File]::WriteAllText("$repo/leaf", 'untracked')
	[File]::WriteAllText($log, 'start')
	if ($utf8.GetString((Invoke-Native $others).Stdout) -cne "leaf`0") {
		throw 'Expected only leaf outside the ignored Saved tree'
	}
	# The standalone survey also walks ignored directories. Settle
	# first-enumeration timestamps before measuring edits to the log.
	$null = [Directory]::GetFiles("$repo/Saved", '*', [SearchOption]::AllDirectories)
	$null = Get-HotReadStats { Read-Checked $stage }
	Test-IndependentListing {
		param($warm)
		# A closed append and repeated writes on one open log handle
		# must both leave the independent list of names reusable.
		[File]::AppendAllText($log, ' closed')
		$last = Assert-Hit $others $warm
		$writer = [File]::Open($log, [FileMode]::Append,
			[FileAccess]::Write, [FileShare]'ReadWrite, Delete')
		try {
			foreach ($i in 1..3) {
				$writer.WriteByte($i)
				$writer.Flush()
				$last = Assert-Hit $others $last
			}
		} finally { $writer.Dispose() }
		if (!$last.journal -or $last.observedAt -or $last.baselineStarts -ne $warm.baselineStarts -or
			$last.untrackedScans -ne $warm.untrackedScans) {
			throw 'Log writes invalidated the independent listing'
		}
	}

	[File]::WriteAllText("$repo/extra", 'new')
	$null = Read-Checked $others '^extra\0leaf\0$'
	[File]::Move("$repo/extra", "$repo/next")
	$null = Read-Checked $others '^leaf\0next\0$'
	[File]::Delete("$repo/next")
	$null = Read-Checked $others '^leaf\0$'

	# The listing may defer a tracked write, but a cached diff cannot.
	$diff = 'diff', '--name-only', '-z', '--'
	$null = Get-HotReadStats { Read-Checked $diff '\A\z' }
	$before = Read-Checked $others '^leaf\0$'
	[File]::AppendAllText("$repo/src/anchor", ' changed')
	if ($before.journal) { $null = Assert-Hit $others $before }
	else { $null = Read-Checked $others '^leaf\0$' }
	$null = Read-Checked $diff '^src/anchor\0$'
	$view = Read-Checked ($status + '-uall') '^1 \.M [^\0]+ src/anchor\0\? leaf\0$'
	[File]::AppendAllText($log, ' more')
	if ($view.journal) { $null = Assert-Hit $others $view }
	else { $null = Read-Checked $others '^leaf\0$' }
	[File]::AppendAllText("$repo/.gitignore", "/leaf`n")
	$null = Read-Checked $others '\A\z'
}

function Set-SameStamp([string]$Path, [byte[]]$Data) {
	$stamp = [File]::GetLastWriteTimeUtc($Path)
	if ([FileInfo]::new($Path).Length -ne $Data.Length) { throw "Size change: $Path" }
	[File]::WriteAllBytes($Path, $Data)
	[File]::SetLastWriteTimeUtc($Path, $stamp)
}

function Test-IndexPatterns([string]$Repo) {
	$index = "$repo/.git/index"
	[void][Directory]::CreateDirectory("$repo/Docs")
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	foreach ($name in 'Docs/Guide.MD', 'Docs/guide[1].md', 'Docs/guide1.md', 'README.md', '中文.txt', '--') {
		[File]::WriteAllText("$repo/$name", 'base')
	}
	$null = Invoke-Native @('add', '--', 'Docs', 'README.md', '中文.txt', '--')
	$before = Get-HotReadStats { Read-Checked $stage }
	$plain = '--no-replace-objects', 'ls-files', '-sz'
	$cold = Read-Checked $plain
	if ($cold.gitCalls -ne $before.gitCalls -or $cold.misses -ne $before.misses + 1) {
		throw 'Full stage IDs must render from the index with --no-replace-objects'
	}
	$before = Assert-Hit $plain $cold
	$icase = 'ls-files', '-sz', '--', ':(icase)*.md'
	$glob = 'ls-files', '-z', '--', ':(glob)Docs/*.md'
	$brackets = 'ls-files', '-z', '--', 'Docs/guide[1].md'
	$quote = 'ls-files', '--', '中文.txt'
	$format = '--format=%(objectmode) %(objecttype) %(objectname) %(stage)%x09%(path)'
	# Identical argv after ls-files can have different results with
	# global literal or quote settings. Each key must warm independently.
	foreach ($command in $icase, $glob, $brackets, (@('--literal-pathspecs') + $brackets),
		(@('--literal-pathspecs') + $glob), (@('-c', 'core.quotePath=false') + $quote),
		(@('-c', 'core.quotePath=true') + $quote), @('ls-files', '-z', $format),
		@('ls-files', '--format', '%(path)%x00%(stage)', '--', ':(literal)Docs/guide[1].md'),
		@('ls-files', '-z', '--', ':(top,glob,icase)**/*.md', ':(exclude)Docs/guide1.md', '--')) {
		$cold = Read-Checked $command
		if ($cold.observedAt -or $cold.fullScans -or $cold.statScans -or $cold.untrackedScans -or
			$cold.pid -ne $before.pid -or $cold.misses -ne $before.misses + 1 -or
			$cold.hits -ne $before.hits -or $cold.gitCalls -ne $before.gitCalls + 1) {
			throw "Expected one index-only Git query for $command. $($cold | ConvertTo-Json -Compress)"
		}
		$before = Assert-Hit $command $cold
	}
	$before = Assert-Hit $brackets $before
	[File]::WriteAllText("$repo/README.md", 'changed')
	$before = Assert-Hit $icase $before
	$null = Invoke-Native @('add', '--', 'README.md')
	$cold = Read-Checked $icase
	if ($cold.misses -le $before.misses -or $cold.gitCalls -le $before.gitCalls) {
		throw 'A complex listing survived a staged object change'
	}
	$before = Assert-Hit $icase $cold
	foreach ($tail in @('--format=%(objectsize)'), @('--format=%(eolinfo:worktree)'),
		@('--', ':(attr:lang)*'), @('--', ':(unknown)*'), @('-s', '--format=%(path)')) {
		$command = @('ls-files') + $tail
		$actual = Invoke-Program $client $command -ExpectedExit -1
		$expected = Invoke-Program $Git $command -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit -1
		Assert-ProgramEqual $actual $expected "$command"
	}
	$after = Get-Stats
	if ($after.gitCalls -ne $before.gitCalls -or $after.hits -ne $before.hits -or
		$after.misses -ne $before.misses) {
		throw 'A non-index input or invalid format reached the listing cache'
	}
	# Git writes matching entries before reporting an unmatched path.
	$failed = 'ls-files', '--error-unmatch', '--', ':(icase)readme.md', ':(glob)missing-*'
	$expected = Invoke-Program $Git $failed -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit 1
	foreach ($i in 1..2) {
		Assert-ProgramEqual (Invoke-Program $client $failed -ExpectedExit 1) $expected "unmatched $i"
	}
	if ((Get-Stats).forwarded -ne $after.forwarded + 2) { throw 'A failed listing was cached' }
	$null = Invoke-Native @('config', 'index.threads', 'invalid')
	$expected = Invoke-Program $Git $plain -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit 128
	Assert-ProgramEqual (Invoke-Program $client $plain -ExpectedExit 128) $expected 'invalid index.threads'
}

function Test-SkippedIgnore([string]$Repo) {
	$index = "$repo/.git/index"
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	[File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
	[File]::WriteAllText("$repo/test.tmp", 'file')
	$null = Invoke-Native @('add', '--', '.gitignore')
	$null = Invoke-Native @('update-index', '--skip-worktree', '.gitignore')
	[File]::Delete("$repo/.gitignore")
	# An alternate's rule blob can disappear outside the watch. Neither
	# a missing file on disk nor the unchanged index proves its contents.
	$oid = $utf8.GetString((Invoke-Native @('rev-parse', ':.gitignore')).Stdout).Trim()
	$loose = $oid.Substring(0, 2) + '/' + $oid.Substring(2)
	$objects = "$sandbox/rules-objects"
	[void][Directory]::CreateDirectory([Path]::GetDirectoryName("$objects/$loose"))
	[File]::Move("$repo/.git/objects/$loose", "$objects/$loose")
	[File]::WriteAllText("$repo/.git/objects/info/alternates", $objects.Replace('\', '/') + "`n")
	$query = 'ls-files', '-oiz', '--exclude-standard'
	$null = Read-Checked $query '^test\.tmp\0$'
	$null = Read-Checked ($status + '-unormal') '^1 A\.'
	[File]::Move("$objects/$loose", "$sandbox/rule-blob")
	$null = Read-Checked $query '^$'
	$null = Read-Checked ($status + '-unormal') '\? test\.tmp\0'
	[File]::Move("$sandbox/rule-blob", "$objects/$loose")
	$null = Read-Checked $query '^test\.tmp\0$'
}

function Test-ListingModes([string]$Target) {
	# Keep late closes of the nested repository's config locks outside
	# the watched tree on ReFS.
	$repo = "$sandbox/modes-seed"
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Native @('init', '-q', '-b', 'main', '--object-format=sha1')
	[File]::WriteAllText("$repo/.gitignore", "/ignored/`n*.tmp`n")
	[File]::WriteAllText("$repo/replaced", 'tracked')
	$null = Invoke-Native @('add', '--', 'replaced', '.gitignore')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	[File]::Move("$repo/replaced", "$sandbox/original")
	foreach ($name in 'replaced', 'empty', 'ignored', 'loose') {
		[void][Directory]::CreateDirectory("$repo/$name")
	}
	$null = Invoke-Native @('init', '-q', 'nested')
	foreach ($name in 'replaced/child', 'ignored/one', 'loose/名', 'loose/hidden.tmp',
		'nested/child', '--exclude-standard', '-oz') {
		[File]::WriteAllText("$repo/$name", 'data')
	}
	Copy-Item -LiteralPath $repo -Destination $Target -Recurse -Force
	$repo = $Target
	$index = "$repo/.git/index"
	$standard = $rawOthers + '--exclude-standard'
	$folded = 'ls-files', '-zo', '--directory', '--no-empty-directory', '--exclude-standard'
	$ignored = 'ls-files', '-ioz', '--exclude-standard'
	$null = Invoke-Native $rawOthers
	# Git stops at nested/. The standalone survey opens it, which can
	# deliver a delayed ReFS timestamp change on first enumeration.
	$null = [Directory]::GetFiles("$repo/nested")
	$null = Get-HotReadStats { Read-Checked @('ls-files', '-sz', '--abbrev=0') }
	$null = Read-Checked @('ls-files', '-s', '--abbrev=40')
	$null = Read-Checked @('ls-files', '-s', '--no-abbrev')
	Test-IndependentListing -Command $rawOthers

	# A tracked file replaced by a directory hides its children in
	# normal mode. A nested repository keeps its slash in both views.
	$normal = Get-HotReadStats { Read-Checked ($status + '-unormal') '\? loose/\0\? nested/\0$' }
	$null = Assert-Hit $folded $normal
	$null = Get-HotReadStats { Read-Checked ($standard + '--directory') 'empty/\0' }
	$all = Get-HotReadStats { Read-Checked ($status + '-uall') '\? nested/\0\? replaced/child\0$' }
	$hot = Assert-Hit $standard $all
	$null = Assert-Hit @('ls-files', '-zo', '--exclude-standard') $hot
	$null = Get-HotReadStats { Read-Checked $rawOthers 'ignored/one\0' }
	$null = Get-HotReadStats { Read-Checked $ignored 'loose/hidden\.tmp\0' }
	$null = Get-HotReadStats { Read-Checked @('ls-files', '-coz', '--exclude-standard') 'replaced\0$' }
	$null = Get-HotReadStats { Read-Checked @('ls-files', '-vo', '--exclude-standard') '\? nested/\n' }
	$null = Read-Checked @('ls-files', '-o', '--', '--exclude-standard', '-oz') '^--exclude-standard\n-oz\n$'

	# Ordinary status may suppress an ignored edit. It must still retire
	# exact listings that include files inside that directory.
	[File]::WriteAllText("$repo/ignored/two", 'new')
	$null = Read-Checked ($status + '-unormal')
	$null = Read-Checked $rawOthers 'ignored/two\0'
	$null = Read-Checked $ignored 'ignored/two\0'
	[File]::Delete("$repo/ignored/one")
	$null = Read-Checked $rawOthers
	$null = Read-Checked $ignored
}

function Test-WorktreeListings([string]$Repo) {
	$index = "$repo/.git/index"
	[void][Directory]::CreateDirectory("$repo/src")
	[void][Directory]::CreateDirectory("$repo/block")
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	$null = Invoke-Native @('config', 'core.fsmonitor', 'false')
	[File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
	foreach ($name in 'src/edited', 'src/gone', 'leaf', 'block/file') {
		[File]::WriteAllText("$repo/$name", 'base')
	}
	$null = Invoke-Native @('add', '--', 'src', 'block', 'leaf', '.gitignore')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	[File]::WriteAllText("$repo/src/loose", 'untracked')
	[File]::WriteAllText("$repo/src/skip.tmp", 'ignored')
	$modified = 'ls-files', '-mz', '--', 'src/edited'
	$mixed = 'ls-files', '--modified', '-otz', '--exclude-standard', '--', ':(glob)src/*'
	$warm = Get-HotReadStats { Read-Checked ($status + '-uall') '^\? src/loose\0$' }
	function Test-ListingResult([string[]]$Command, [string]$Pattern, [switch]$Modified) {
		# Without USN, -m can use foreground Git. The forwarded counter
		# is cumulative, so still require a hit on every names-only repeat.
		if ($Modified -and !$warm.journal) {
			$null = Read-Checked $Command $Pattern -AllowForwarded
		} else {
			$null = Get-HotReadStats { Read-Checked $Command $Pattern -AllowForwarded:(!$warm.journal) }
		}
	}
	Test-ListingResult $modified '\A\z' -Modified
	Test-ListingResult $mixed '^\? src/loose\0$' -Modified
	[File]::WriteAllText("$repo/src/edited", 'EDIT')
	[File]::SetLastWriteTimeUtc("$repo/src/edited", [DateTime]::UtcNow.AddHours(-1))
	Test-ListingResult $mixed '^\? src/loose\0C src/edited\0$' -Modified
	Test-ListingResult $modified '^src/edited\0$' -Modified

	# A names-only read can defer the same-size restore. The next -m
	# must consume it before looking up its previous exact reply.
	$before = Read-Checked $others '^src/loose\0$' -AllowForwarded:(!$warm.journal)
	[File]::WriteAllText("$repo/src/edited", 'base')
	[File]::SetLastWriteTimeUtc("$repo/src/edited", [DateTime]::UtcNow.AddHours(-2))
	if ($before.journal) { $null = Assert-Hit $others $before }
	else { $null = Read-Checked $others -AllowForwarded }
	Test-ListingResult $modified '\A\z' -Modified
	Test-ListingResult $mixed '^\? src/loose\0$' -Modified

	[File]::Delete("$repo/src/gone")
	$both = 'ls-files', '-dmz'
	Test-ListingResult $modified '\A\z' -Modified
	Test-ListingResult $both '^src/gone\0src/gone\0$' -Modified
	Test-ListingResult ($both + '--deduplicate') '^src/gone\0$' -Modified
	$tagged = 'ls-files', '-dmctz', '--deduplicate', '--', 'src/gone'
	Test-ListingResult $tagged '^H src/gone\0R src/gone\0C src/gone\0$' -Modified
	$deleted = 'ls-files', '--deleted'
	Test-ListingResult $deleted '^src/gone\n$'
	[File]::WriteAllText("$repo/src/gone", 'base')
	Test-ListingResult $deleted '\A\z'
	Test-ListingResult $both '\A\z' -Modified

	# Block a tracked directory with a file and a tracked file with a directory.
	$killed = 'ls-files', '--killed', '-vz'
	Test-ListingResult $killed '\A\z'
	[Directory]::Move("$repo/block", "$sandbox/block")
	[File]::Move("$repo/leaf", "$repo/block")
	[void][Directory]::CreateDirectory("$repo/leaf")
	[File]::WriteAllText("$repo/leaf/child", 'new')
	Test-ListingResult $killed '^K block\0K leaf/child\0$'
	$withOthers = 'ls-files', '-kotz', '--exclude-standard'
	Test-ListingResult $withOthers '^\? block\0\? leaf/child\0\? src/loose\0K block\0K leaf/child\0$'
	[File]::Delete("$repo/block")
	[File]::Delete("$repo/leaf/child")
	Test-ListingResult $killed '\A\z'
}

function Test-ScopedListings([string]$Repo) {
	$index = "$repo/.git/index"
	[void][Directory]::CreateDirectory("$repo/Source")
	[void][Directory]::CreateDirectory("$repo/Plugins/Unit/Source")
	$null = Invoke-Native @('init', '-q', '-b', 'main', '--object-format=sha1')
	$ignore = "$repo/Source/.gitignore"
	[File]::WriteAllText($ignore, "hidden.cpp`n")
	$null = Invoke-Native @('add', '--', 'Source/.gitignore')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	foreach ($name in 'Source/Feature.cpp', 'Source/hidden.cpp', 'Source/other 名.txt',
		'Plugins/Unit/Source/Mod.cpp', 'loose', '-z', '--') {
		[File]::WriteAllText("$repo/$name", 'data')
	}
	$roots = $others + '--', 'Source', 'Plugins'
	$globs = $others + '--', ':(top,glob)**/Source/**/*.cpp', ':(glob)**/Source/**/*.h'
	$globs += 1..42 | ForEach-Object { ":(top,glob)Config/$_/**" }
	$null = Invoke-Native $others
	$null = Get-HotReadStats { Read-Checked $stage }
	Test-IndependentListing -Command $roots
	$before = Get-Stats
	$full = Read-Checked $others 'loose\0'
	if (Test-JournalFallback $before $full) {
		# A reset during the full listing retired the scoped reply.
		# Populate it again and require both to hit on the new watch.
		$full = Assert-Hit $others (Read-Checked $roots)
	}
	$null = Assert-Hit $roots $full

	# Neither a folded nor a complete status view can answer a pathspec.
	$normal = Read-Checked ($status + '-unormal')
	$cold = Read-Checked $globs '^Plugins/Unit/Source/Mod\.cpp\0Source/Feature\.cpp\0$'
	if ($cold.untrackedScans -ne $normal.untrackedScans + 1) {
		throw 'Expected one independent scoped traversal after normal status'
	}
	$null = Assert-Hit $globs $cold
	$null = Read-Checked ($status + '-uall')
	$null = Get-HotReadStats { Read-Checked ($text + 'Source', 'Plugins') }
	$null = Read-Checked ($text + '--', '-z', '--') '^--\n-z\n$'
	$null = Read-Checked ($others + '--', 'Source/')
	$null = Get-HotReadStats { Read-Checked ($others + '--', 'source/') }
	$missing = $others + '--', 'missing'
	$null = Get-HotReadStats { Read-Checked $missing '\A\z' }
	[File]::WriteAllText("$repo/missing", 'new')
	$null = Read-Checked $missing '^missing\0$'
	$null = Read-Checked $globs
	[File]::Move("$repo/Source/Feature.cpp", "$repo/Source/rename.cpp")
	$null = Read-Checked $globs 'Source/rename\.cpp\0'
	Set-SameStamp $ignore ($utf8.GetBytes("rename.cpp`n"))
	$null = Read-Checked $globs 'Source/hidden\.cpp\0'
	$null = Invoke-Native @('add', '--', 'Source/hidden.cpp')
	$null = Read-Checked $globs '^Plugins/Unit/Source/Mod\.cpp\0$'
	$null = Read-Checked $others 'loose\0'

	# Attribute rules, errors and options after a path stay with Git.
	$before = Get-Stats
	foreach ($tail in @('--', ':(attr:policy)Source'), @('--', ':(bad)Source'),
		@('--', ''), @('--', '../outside'), @('Source', '--bad-option')) {
		$command = $others + $tail
		$actual = Invoke-Program $client $command -ExpectedExit -1
		$expected = Invoke-Program $Git $command -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit -1
		Assert-ProgramEqual $actual $expected "$command"
	}
	$after = Get-Stats
	if ($after.gitCalls -ne $before.gitCalls -or $after.hits -ne $before.hits) {
		throw 'An unsupported pathspec or option reached the cache'
	}

	# With this common prefix Git prunes the gitlink and lists its child.
	$null = Invoke-Native @('update-index', '--add', '--cacheinfo', "160000,$('1' * 40),Plugins")
	$before = Get-HotReadStats { Read-Checked $roots '^Source/other 名\.txt\0$' }
	$deep = $others + '--', 'Plugins/Unit/Source/Mod.cpp'
	Assert-ProgramEqual (Invoke-Program $client $deep) (Invoke-Native $deep) 'gitlink prefix'
	$after = Get-Stats
	if ($after.forwarded -ne $before.forwarded + 1 -or
		$after.untrackedScans -ne $before.untrackedScans) {
		throw 'A pathspec below a gitlink must use foreground Git'
	}
}

function Test-OtherInputs([string]$Repo) {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	$null = Invoke-Native @('init', '-q', '--separate-git-dir', "$sandbox/store", 'nested')
	$head = "$sandbox/store/HEAD"
	$valid = [File]::ReadAllText($head)
	$child = "$repo/nested/child"
	foreach ($indexed in $false, $true) {
		if ($indexed) {
			[File]::WriteAllText("$repo/anchor", 'base')
			$null = Invoke-Native @('add', '--', 'anchor')
		}
		[File]::WriteAllText($child, 'one')
		if ($indexed) {
			foreach ($command in $rawOthers, ($others + '--', 'nested/child')) {
				foreach ($value in $valid, "invalid`n", $valid) {
					[File]::WriteAllText($head, $value)
					Assert-ProgramEqual (Invoke-Program $client $command) (Invoke-Native $command) "nested $command"
				}
			}
		}
		# Neither direction changes the worktree. With no child, even
		# the empty reply hides a dependency on the external gitdir.
		foreach ($name in 'nested/', 'nested/child', 'nested/', '', 'nested/') {
			if (!$name) { [File]::Delete($child) }
			$value = if ($name -eq 'nested/') { $valid } else { "invalid`n" }
			[File]::WriteAllText($head, $value)
			$actual = Invoke-Program $client $others
			$expected = Invoke-Native $others
			if ($utf8.GetString($expected.Stdout).TrimEnd("`0") -cne $name) {
				throw "Expected Git to list [$name] with an external gitdir"
			}
			Assert-ProgramEqual $actual $expected "nested $indexed $name"
			if ($indexed) {
				# This view must not be used to answer the next listing
				# after only the external HEAD has changed.
				$all = @('--no-optional-locks') + $status + '-uall'
				Assert-ProgramEqual (Invoke-Program $client $all) (Invoke-Native $all) "status $name"
			}
		}
	}
	$null = Invoke-Native @('update-index', '--split-index')
	$before = Get-Stats
	Assert-ProgramEqual (Invoke-Program $client $others) (Invoke-Native $others) 'split index'
	$after = Get-Stats
	if ($after.forwarded -ne $before.forwarded + 1 -or
		$after.untrackedScans -ne $before.untrackedScans) {
		throw 'Split index should go directly to Git'
	}
}

function Assert-RuleReads([string[]]$Read, [string]$Context, [byte[]]$Initial, [datetime]$Stamp) {
	# A reference read can itself deliver a delayed notification for
	# .gitignore. Check both client calls before starting Git.
	$first = Invoke-Program $client $Read
	$second = Invoke-Program $client $Read
	$expected = Invoke-Native $Read
	Assert-ProgramEqual $first $expected $Context
	Assert-ProgramEqual $second $expected "repeat $Context"
	if ([File]::GetLastWriteTimeUtc($index) -ne $Stamp -or
		![Linq.Enumerable]::SequenceEqual($Initial, [File]::ReadAllBytes($index))) {
		throw "Ignore check changed the index for $Context"
	}
	$expected
}

function Test-LateLinkedIgnore([string[]]$Command, [string]$Hidden, [string]$Visible) {
	$file = "$repo/.gitignore"
	$read = @('--no-optional-locks') + $Command
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	foreach ($timing in 'combined', 'separate', 'transient', 'index-first') {
		# Give every trial a fresh, single-link rule and a cold cache.
		[File]::Delete($rules)
		[File]::Delete($file)
		[File]::WriteAllText($file, $Hidden)
		$null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
		$empty = Invoke-Native $read
		if ($empty.Stdout.Length) { throw "Expected all paths ignored for $Command" }
		$before = Get-Stats
		$cold = Read-Checked $Command
		if ($Command[0] -eq 'status' -and ($cold.nativeScans -ne $before.nativeScans + 1 -or
			$cold.untrackedCandidates -ne 2 -or $cold.untrackedScans -ne $before.untrackedScans)) {
			throw 'Expected native check-ignore discovery for both candidates'
		}
		$warm = Assert-Hit $Command $cold
		if ($timing -eq 'index-first') { $warm = Read-Checked $stage }

		$null = New-Item -ItemType HardLink -Path $rules -Target $file
		if ($timing -eq 'separate') {
			Assert-ProgramEqual (Invoke-Program $client $read) $empty "before $timing edit $Command"
		}
		Set-SameStamp $rules ($utf8.GetBytes($Visible))
		if ($timing -eq 'transient') { [File]::Delete($rules) }
		if ($timing -eq 'index-first') {
			# Consuming the link event must retire the old names even if
			# this particular read needs only the unchanged index.
			$again = Assert-Hit $stage $warm
			if ($again.baselineStarts -ne $warm.baselineStarts) {
				throw 'A rule change discarded the index watch'
			}
		}
		$result = Assert-RuleReads $read "$timing external edit $Command" $initial $stamp
		if (!$result.Stdout.Length) { throw "Expected an untracked path for $Command" }
	}
}

function Test-LinkedIgnore([string]$Repo) {
	if ([DriveInfo]::new($repo).DriveFormat -notin 'NTFS', 'ReFS') { return }
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	$rules = "$sandbox/external.rules"
	[File]::WriteAllText($rules, "/foo`n")
	$null = New-Item -ItemType HardLink -Path "$repo/.gitignore" -Target $rules
	$null = Invoke-Native @('add', '--', '.gitignore')
	[File]::WriteAllText("$repo/foo", 'untracked')
	$index = "$repo/.git/index"
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$read = @('--no-optional-locks') + $others
	$null = Read-Checked $others
	$null = Read-Checked $others
	foreach ($rule in '/bar', '/foo') {
		[File]::WriteAllText($rules, "$rule`n")
		$null = Assert-RuleReads $read "external rule $rule" $initial $stamp
	}
	Test-LateLinkedIgnore $others "/foo`n" "/bar`n"
}

function Test-LargeListing([string]$Repo) {
	# Exceed the standalone backend's directory budget as well as the
	# index size threshold for native status discovery.
	[void][Directory]::CreateDirectory("$repo/loose")
	foreach ($i in 1..1025) {
		[void][Directory]::CreateDirectory("$repo/loose/dir-$i")
	}
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	$index = "$repo/.git/index"
	[File]::WriteAllText("$repo/loose/file", 'data')
	[void][Directory]::CreateDirectory("$repo/tracked")
	$stamp = [DateTime]::UnixEpoch.AddYears(50)
	foreach ($i in 1..4097) {
		[File]::WriteAllText("$repo/tracked/$i", 'data')
		[File]::SetLastWriteTimeUtc("$repo/tracked/$i", $stamp)
	}
	$null = Invoke-Native @('add', '--', 'tracked')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	$null = Invoke-Native $others
	if ((Read-Checked $stage).fullScans) { throw 'Stage listing inspected the worktree' }
	Test-IndependentListing
	Write-Host 'Large independent untracked listing reused.'

	# check-ignore is the only reader when both candidates are ignored.
	# Changing the file through its second name need not wake the watch.
	if ([DriveInfo]::new($repo).DriveFormat -notin 'NTFS', 'ReFS') { return }
	$rules = "$sandbox/hidden.rules"
	[File]::WriteAllText($rules, "/.gitignore`n/loose/`n")
	$null = New-Item -ItemType HardLink -Path "$repo/.gitignore" -Target $rules
	$before = Get-Stats
	$cold = Read-Checked ($status + '-uall')
	if ($cold.nativeScans -ne $before.nativeScans + 1 -or
		$cold.untrackedCandidates -ne 2 -or $cold.observedAt -or
		$cold.untrackedScans -ne $before.untrackedScans) {
		$data = @($before, $cold) | Select-Object nativeScans, untrackedCandidates,
			observedAt, untrackedScans, scanFallback, lastGap | ConvertTo-Json -Compress
		throw "An external rule survived an all-ignored scan or discovery was skipped. $data"
	}
	[File]::WriteAllText($rules, "/.gitignore`n/other/`n")
	$null = Read-Checked $others
	$null = Read-Checked ($status + '-uall')
	Test-LateLinkedIgnore ($status + '-uall') "/.gitignore`n/loose/`n" "/.gitignore`n/other/`n"
}

function Test-Overflow([string[]]$Command, $Before, [bool]$Reuse) {
	# Fill the linked worktree's smaller metadata watches. Run separately
	# because reproducing a kernel overflow depends on the filesystem.
	$a = "$private/a" + 'x' * 120
	$b = "$private/b" + 'x' * 120
	[File]::WriteAllText($a, '')
	for ($i = 0; $i -lt 3000; ++$i) {
		[File]::Move($a, $b)
		[File]::Move($b, $a)
	}
	[File]::Delete($a)
	$after = Read-Checked $Command
	if ($after.pid -ne $Before.pid -or $after.overflows -ne $Before.overflows + 1 -or
		$after.baselineStarts -ne $Before.baselineStarts + 1 -or
		$after.observedAt -or $after.fullScans -ne $Before.fullScans -or
		$after.hits -ne $Before.hits + [int]$Reuse -or
		$after.misses -ne $Before.misses + [int](!$Reuse)) {
		$data = @($Before, $after) | Select-Object hits, misses, fullScans, overflows,
			lastGap, baselineStarts, cachedReplies, observedAt | ConvertTo-Json -Compress
		throw "Unexpected gap recovery for $Command (reuse=$Reuse). $data"
	}
	Write-Host "$Command after $($after.lastGap) passed (reuse=$Reuse)."
	$after
}

$sandbox = New-TestSandbox
$main = "$sandbox/main"
$repo = "$sandbox/tree"
$special = "$sandbox/other"
$patterns = "$sandbox/patterns"
$modes = "$sandbox/modes"
$worktree = "$sandbox/worktree"
$scoped = "$sandbox/scoped"
$saved = "$sandbox/saved"
$large = "$sandbox/large"
$linkedRule = "$sandbox/linked-rule"
$private = "$main/.git/worktrees/tree"
$index = "$private/index"
$config = "$main/.git/quotes"
try {
	[void][Directory]::CreateDirectory($main)
	$null = Invoke-Native @('init', '-q', '-b', 'main', '--object-format=sha1') $main
	[File]::WriteAllText($config, "[core]`nquotePath=1`n")
	$null = Invoke-Native @('config', 'include.path', 'quotes') $main
	$null = Invoke-Native @('config', 'index.skipHash', 'true') $main
	$null = Invoke-Native @('config', 'status.showUntrackedFiles', 'all') $main
	[File]::WriteAllText("$main/tracked", 'base')
	[File]::WriteAllText("$main/中文", 'other')
	$null = Invoke-Native @('add', '--', 'tracked', '中文') $main
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base') $main
	$null = Invoke-Native @('worktree', 'add', '-q', '--detach', $repo, 'HEAD') $main
	# Two equally long indexes with different object IDs and no checksum.
	foreach ($name in '中文', 'tracked') {
		$oid = $utf8.GetString((Invoke-Native @('rev-parse', "HEAD:$name")).Stdout).Trim()
		$null = Invoke-Native @('update-index', '--cacheinfo', "100644,$oid,tracked")
		$bytes = [File]::ReadAllBytes($index)
		if ($bytes[-20..-1] -ne 0) { throw 'index.skipHash was not applied' }
		if ($name -eq '中文') { $changed = $bytes } else { $original = $bytes }
	}
	[void][Directory]::CreateDirectory("$repo/loose")
	[File]::WriteAllText("$repo/loose/待提交 file", 'untracked')
	# First enumeration can deliver a delayed Modified for loose itself.
	# Settle that notification before measuring a cold daemon listing.
	$null = Invoke-Native $others
	if ($Overflow) {
		$null = Read-Checked $status
		$null = Read-Checked $cached
		$before = Read-Checked $stage
		[File]::WriteAllText("$repo/loose/new", 'new')
		$null = Invoke-Native $others
		$after = Test-Overflow $stage $before $true
		$null = Assert-Hit $cached $after
	} else {
		$null = Read-Checked $stage
	}

	Test-IndependentListing
	$null = Invoke-Program $Exe @('self', 'snapshot') -ExpectedExit 1
	$null = Read-Checked $text
	[File]::WriteAllText("$repo/loose/.gitignore", "待提交*`n")
	$null = Read-Checked $others
	$before = Read-Checked $stage
	Set-SameStamp $index $changed
	if ($Overflow) { $null = Test-Overflow $stage $before $false }
	else { $null = Read-Checked $stage }
	$before = Read-Checked $cached
	Set-SameStamp $config ($utf8.GetBytes("[core]`nquotePath=0`n"))
	if ($Overflow) { $null = Test-Overflow $cached $before $false }
	else { $null = Read-Checked $cached }

	if ([DriveInfo]::new($repo).DriveFormat -in 'NTFS', 'ReFS') {
		$null = New-Item -ItemType HardLink -Path "$repo/link1" -Target $index
		$null = New-Item -ItemType HardLink -Path "$repo/link2" -Target $config
		$null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
		if ((Get-Stats).cachedReplies) { throw 'Manual invalidation retained listings' }
		$null = Get-HotReadStats { Read-Checked $stage }
		Set-SameStamp "$repo/link1" $original
		$null = Read-Checked $stage
		$null = Get-HotReadStats { Read-Checked $cached }
		Set-SameStamp "$repo/link2" ($utf8.GetBytes("[core]`nquotePath=1`n"))
		$null = Read-Checked $cached
	}
	$null = Read-Checked $others
	$null = Invoke-Native @('add', '--', 'loose/.gitignore')
	$before = Read-Checked $others
	[void][Directory]::CreateDirectory("$repo/folded")
	[File]::WriteAllText("$repo/folded/first", 'one')
	$normal = Read-Checked ($status + '-unormal')
	if (!$normal.observedAt -or $normal.fullScans -ne $before.fullScans + 1) {
		throw 'The independent listing stood in for a status snapshot'
	}
	[File]::WriteAllText("$repo/folded/second", 'two')
	$expanded = Read-Checked $others
	if ($expanded.fullScans -ne $normal.fullScans -or
		$expanded.untrackedScans -ne $normal.untrackedScans) {
		throw 'Expected scoped expansion of the normal status view'
	}
	$before = Assert-Hit $text $expanded
	$before = Read-Checked $stage
	foreach ($contents in 'OTHER', 'other') {
		# A same-size edit needs a content check. Neither listing needs
		# that check, but the next status must still see the edit.
		[File]::WriteAllText("$repo/中文", $contents)
		[File]::SetLastWriteTimeUtc("$repo/中文", [DateTime]::UtcNow.AddHours(-1))
		if ($contents -ceq 'OTHER') {
			$first = Assert-Hit $others $before
			$second = Assert-Hit $stage $first
		} else {
			$first = Assert-Hit $stage $before
			$second = Assert-Hit $others $first
		}
		$after = Read-Checked $status
		if ($second.incrementalScans -ne $before.incrementalScans -or
			$after.incrementalScans -ne $before.incrementalScans + 1 -or
			$after.fullScans -ne $before.fullScans) {
			throw 'Expected one deferred tracked content check at status'
		}
		$before = $after
	}
	Test-SavedWrites $saved
	Test-IndexPatterns $patterns
	Test-SkippedIgnore "$sandbox/skipped-ignore"
	Test-ListingModes $modes
	Test-WorktreeListings $worktree
	Test-ScopedListings $scoped
	Test-OtherInputs $special
	Test-LinkedIgnore $linkedRule
	if ($client -ne $Exe) { Test-LargeListing $large }
	Write-Host 'Index and independent untracked listings passed.'
} finally {
	Remove-TestSandbox @($repo, $saved, $patterns, $modes, $worktree, $scoped, $special, $linkedRule, $large,
		"$sandbox/skipped-ignore")
}
