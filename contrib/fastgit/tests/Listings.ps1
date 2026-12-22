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
$bundled = [Path]::GetFileName($client) -eq 'git.exe'
if ($Overflow -and !$bundled) { throw '-Overflow requires the bundled git.exe' }
if ($bundled) {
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

function Assert-Listing([string[]]$Command, [string]$Pattern, [switch]$Trace) {
	$data = [File]::ReadAllBytes($index)
	$mtime = [File]::GetLastWriteTimeUtc($index)
	$read = @('--no-optional-locks') + $Command
	$environment = @{}
	if ($Trace) {
		[File]::WriteAllText($tracePath, '')
		$environment.GIT_TRACE2_EVENT = $tracePath.Replace('\', '/')
	}
	$actual = Invoke-Program $client $read -ExpectedExit -1 -Environment $environment
	$expected = Invoke-Native $read
	Assert-ProgramEqual $actual $expected "$Command"
	if ($Pattern -and $utf8.GetString($expected.Stdout) -cnotmatch $Pattern) {
		throw "Unexpected Git output for $Command. Expected /$Pattern/"
	}
	if ([File]::Exists("$index.lock") -or [File]::GetLastWriteTimeUtc($index) -ne $mtime -or
		![Linq.Enumerable]::SequenceEqual($data, [File]::ReadAllBytes($index))) {
		throw "$Command changed the index"
	}
	if ($Trace) {
		$builtin = if ($Command[0] -ceq 'status') { 'status' } else { 'ls-files' }
		$names = @([File]::ReadLines($tracePath) | ConvertFrom-Json | Where-Object event -eq 'cmd_name')
		if ($names.Count -ne 1 -or $names[0].name -cne $builtin) {
			throw "Expected exactly one native $builtin for $Command"
		}
	}
}

function Read-Checked([string[]]$Command, [string]$Pattern, [switch]$Trace) {
	Assert-Listing @PSBoundParameters
	if ($bundled) { Wait-ReadRebuild (Get-Stats -Program $client) }
}

function Test-DirectoryCache($Stats) {
	if (!$bundled) { return $false }
	if (!$Stats.running -or !$Stats.watching) { throw 'No active watch for the directory trial' }
	$Stats.journal -or $volume -eq 'NTFS'
}

function Get-DirectoryVisitCount {
	$visits = @([File]::ReadLines($tracePath) | Where-Object { $_.Contains('"directories-visited"') } |
		ConvertFrom-Json | Where-Object { $_.event -ceq 'data' -and
			$_.category -ceq 'read_directory' -and $_.key -ceq 'directories-visited' })
	if ($visits.Count -ne 1) { throw "Expected one directory traversal, got $($visits.Count)" }
	[long]$visits[0].value
}

function Assert-Hit([string[]]$Command, $Before,
	[ValidateSet('directory', 'index', 'tracked')][string]$Kind = 'directory',
	[string]$Pattern, [switch]$Trace) {
	$after = Read-Checked $Command $Pattern -Trace:$Trace
	if (!$bundled) { return }
	Assert-ReadContinuity $Before $after "hot $Command" -DeferredDelete `
		-IndexOnly:($Kind -eq 'index') -Others:($Kind -eq 'directory')
	if (!$Before.running -or !$Before.watching -or !$after.running -or !$after.watching -or $Before.pid -ne $after.pid) {
		throw "Lost the monitored index for $Command"
	}
	if (($Kind -eq 'tracked' -and !$Before.journal) -or
		($Kind -eq 'directory' -and !(Test-DirectoryCache $Before))) { return $after }
	$hits = $Kind + 'Hits'
	$misses = $Kind + 'Misses'
	if ($after.$hits -ne $Before.$hits + 1 -or $after.$misses -ne $Before.$misses -or
		$after.overflows -ne $Before.overflows -or
		($Kind -eq 'index' -and ($after.hits -ne $Before.hits + 1 -or
			$after.misses -ne $Before.misses)) -or
		($Trace -and $Kind -eq 'directory' -and
			(Get-FastGitTraceValue $tracePath 'directory/hit') -ne 1)) {
		$data = @($Before, $after) | Select-Object pid, hits, misses, indexHits, indexMisses,
			trackedHits, trackedMisses, directoryHits, directoryMisses, directoryRefreshes,
			directoryPublishes, rejectedPublishes, overflows, lastGap, lastGapDetail,
			lastInvalidation, baselineStarts | ConvertTo-Json -Compress
		throw "Expected a $Kind cache hit for $Command. $data"
	}
	$after
}

# Only the bundled client can reuse data on a second pass.
function Read-Pair([string[]]$Command, [string]$Pattern, [string]$Kind) {
	if (!$bundled -or !$Kind) {
		Assert-Listing $Command $Pattern
		if ($bundled) { Assert-Listing $Command $Pattern }
		return
	}
	Invoke-MonitoredTrial {
		$cold = Read-Checked $Command $Pattern
		Assert-Hit $Command $cold $Kind $Pattern
	}
}

function Test-IndependentListing([scriptblock]$OnWarm, [string[]]$Command = $others) {
	Invoke-MonitoredTrial {
		param($retry)
		if ($retry) {
			$null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
			$null = Read-Checked $stage
		}
		if ($bundled) { $before = Get-Stats }
		$cold = Read-Checked $Command -Trace
		# A delayed ReFS close can interrupt publication itself. Only
		# repeat a verified cold read if that fill was rejected and the
		# old watch was retired. Git's command must still have run once.
		if ($bundled -and !$retry -and $before.journal -and $cold.running -and !$cold.watching -and
			$cold.pid -eq $before.pid -and $cold.overflows -eq $before.overflows + 1 -and
			$cold.lastGap -ceq 'USN missing parent' -and $cold.lastGapDetail -clike 'delete *' -and
			$cold.lastGap -eq $cold.lastInvalidation -and $cold.baselineStarts -eq $before.baselineStarts -and
			$cold.directoryMisses -eq $before.directoryMisses + 1 -and
			$cold.misses -eq $before.misses + 1 -and $cold.hits -eq $before.hits -and
			$cold.rejectedPublishes -eq $before.rejectedPublishes + 1 -and
			$cold.directoryPublishes -eq $before.directoryPublishes -and !$cold.directoryViews -and
			(Get-FastGitTraceValue $tracePath 'directory/published') -eq 0) {
			$gap = [InvalidOperationException]::new("Cold $Command rejected after $($cold.lastGapDetail)")
			$gap.Data['FastGitReadGap'] = $true
			$gap.Data['FastGitPid'] = $cold.pid
			throw $gap
		}
		if ($bundled) {
			Assert-ReadContinuity $before $cold "cold $Command" -Others -DeferredDelete
		}
		if (Test-DirectoryCache $cold) {
			if ($cold.pid -ne $before.pid -or !$cold.watching -or
				$cold.directoryMisses -ne $before.directoryMisses + 1 -or
				$cold.directoryPublishes -ne $before.directoryPublishes + 1 -or
				$cold.directoryViews -lt 1 -or !$cold.directoryBytes -or
				$cold.misses -ne $before.misses + 1 -or $cold.hits -ne $before.hits -or
				$cold.trackedPublishes -ne $before.trackedPublishes -or
				(Get-FastGitTraceValue $tracePath 'directory/published') -ne 1 -or
				(Get-FastGitTraceValue $tracePath 'directory/reused') -ne 0) {
				$data = @($before, $cold) | ConvertTo-Json -Compress
				throw "Expected one cold directory fill without a tracked scan for $Command. $data"
			}
		}
		$warm = Assert-Hit $Command $cold -Trace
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
	[File]::SetLastWriteTimeUtc("$repo/src/anchor", [DateTime]::UnixEpoch.AddYears(50))
	$null = Invoke-Native @('add', '--', 'src/anchor', '.gitignore')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	[File]::WriteAllText("$repo/leaf", 'untracked')
	[File]::WriteAllText($log, 'start')
	if ($utf8.GetString((Invoke-Native $others).Stdout) -cne "leaf`0") {
		throw 'Expected only leaf outside the ignored Saved tree'
	}
	# Settle first-enumeration timestamps before measuring edits to the log.
	$null = [Directory]::GetFiles("$repo/Saved", '*', [SearchOption]::AllDirectories)
	$null = Read-Pair $stage -Kind index
	Test-IndependentListing {
		param($warm)
		function Read-AfterAppend($previous) {
			if ($bundled -and $previous.journal) { Assert-Hit $others $previous }
			else { Read-Checked $others }
		}
		# A closed append and repeated writes on one open log handle
		# must both leave the independent list of names reusable.
		[File]::AppendAllText($log, ' closed')
		$last = Read-AfterAppend $warm
		$writer = [File]::Open($log, [FileMode]::Append,
			[FileAccess]::Write, [FileShare]'ReadWrite, Delete')
		try {
			foreach ($i in 1..3) {
				$writer.WriteByte($i)
				$writer.Flush()
				$last = Read-AfterAppend $last
			}
		} finally { $writer.Dispose() }
		if ($bundled -and $warm.journal -and (!$last.journal -or
			$last.baselineStarts -ne $warm.baselineStarts -or
			$last.directoryMisses -ne $warm.directoryMisses)) {
			throw 'Log writes invalidated the independent listing'
		}
	}

	[File]::WriteAllText("$repo/extra", 'new')
	Assert-Listing $others '^extra\0leaf\0$'
	[File]::Move("$repo/extra", "$repo/next")
	Assert-Listing $others '^leaf\0next\0$'
	[File]::Delete("$repo/next")
	Assert-Listing $others '^leaf\0$'

	# A pure content change can preserve names but must revoke the stat.
	$diff = 'diff', '--name-only', '-z', '--'
	$null = Read-Pair $diff '\A\z' tracked
	$before = Read-Checked $others '^leaf\0$'
	[File]::AppendAllText("$repo/src/anchor", ' changed')
	if ($bundled -and $before.journal) { $null = Assert-Hit $others $before }
	else { Assert-Listing $others '^leaf\0$' }
	Assert-Listing $diff '^src/anchor\0$'
	$view = Read-Checked ($status + '-uall') '^1 \.M [^\0]+ src/anchor\0\? leaf\0$'
	[File]::AppendAllText($log, ' more')
	if ($bundled -and $view.journal) { $null = Assert-Hit $others $view }
	else { Assert-Listing $others '^leaf\0$' }
	[File]::AppendAllText("$repo/.gitignore", "/leaf`n")
	Assert-Listing $others '\A\z'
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
	$null = Invoke-Native @('config', 'core.fsmonitor', 'false')
	foreach ($name in 'Docs/Guide.MD', 'Docs/guide[1].md', 'Docs/guide1.md', 'README.md', '中文.txt', '--') {
		[File]::WriteAllText("$repo/$name", 'base')
	}
	$null = Invoke-Native @('add', '--', 'Docs', 'README.md', '中文.txt', '--')
	$before = Read-Pair $stage -Kind index
	$plain = '--no-replace-objects', 'ls-files', '-sz'
	$before = Assert-Hit $plain $before index -Trace
	$icase = 'ls-files', '-sz', '--', ':(icase)*.md'
	$glob = 'ls-files', '-z', '--', ':(glob)Docs/*.md'
	$brackets = 'ls-files', '-z', '--', 'Docs/guide[1].md'
	$quote = 'ls-files', '--', '中文.txt'
	$format = '--format=%(objectmode) %(objecttype) %(objectname) %(stage)%x09%(path)'
	# The full index is shared across prefixes, globs, format strings and
	# quoting policies. Git applies each caller's options after the seed.
	foreach ($command in $icase, $glob, $brackets, (@('--literal-pathspecs') + $brackets),
		(@('--literal-pathspecs') + $glob), (@('-c', 'core.quotePath=false') + $quote),
		(@('-c', 'core.quotePath=true') + $quote), @('ls-files', '-z', $format),
		@('ls-files', '--format', '%(path)%x00%(stage)', '--', ':(literal)Docs/guide[1].md'),
		@('ls-files', '-z', '--', ':(top,glob,icase)**/*.md', ':(exclude)Docs/guide1.md', '--')) {
		$before = Assert-Hit $command $before index
	}
	$before = Assert-Hit $brackets $before index
	$lookup = 'rev-parse', '--verify', ':README.md'
	$before = Assert-Hit $lookup $before index
	[File]::WriteAllText("$repo/README.md", 'changed')
	$before = Assert-Hit $icase $before index
	$null = Invoke-Native @('add', '--', 'README.md')
	$cold = Read-Checked $icase
	if ($bundled -and ($cold.pid -ne $before.pid -or
		($cold.indexTransitions -le $before.indexTransitions -and $cold.indexMisses -le $before.indexMisses))) {
		throw 'A staged object change did not update the index cache'
	}
	$before = Assert-Hit $lookup $cold index
	# A repeated --format reads the current worktree, even with a warm index.
	$eol = 'ls-files', '--format=%(eolinfo:worktree)', '--', 'README.md'
	[File]::WriteAllText("$repo/README.md", "line`r`n")
	$before = Assert-Hit $eol $before index '^crlf\n$'
	[File]::WriteAllText("$repo/README.md", "line`n")
	$before = Assert-Hit $eol $before index '^lf\n$'
	foreach ($tail in @('--format=%(objectsize)'), @('--format=%(eolinfo:worktree)'),
		@('--', ':(attr:lang)*'), @('--', ':(unknown)*'), @('-s', '--format=%(path)')) {
		$command = @('ls-files') + $tail
		$actual = Invoke-Program $client $command -ExpectedExit -1
		$expected = Invoke-Program $Git $command -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit -1
		Assert-ProgramEqual $actual $expected "$command"
	}
	if ($bundled) {
		$after = Get-Stats
		if ($after.directoryHits -or $after.directoryMisses -or $after.trackedHits -or $after.trackedMisses) {
			throw 'An index-only listing requested directory or stat data'
		}
	}
	# Git writes matching entries before reporting an unmatched path.
	$failed = 'ls-files', '--error-unmatch', '--', ':(icase)readme.md', ':(glob)missing-*'
	$expected = Invoke-Program $Git $failed -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit 1
	foreach ($i in 1..2) {
		Assert-ProgramEqual (Invoke-Program $client $failed -ExpectedExit 1) $expected "unmatched $i"
	}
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
	Assert-Listing $query '^test\.tmp\0$'
	Assert-Listing ($status + '-unormal') '^1 A\.'
	[File]::Move("$objects/$loose", "$sandbox/rule-blob")
	Assert-Listing $query '^$'
	Assert-Listing ($status + '-unormal') '\? test\.tmp\0'
	[File]::Move("$sandbox/rule-blob", "$objects/$loose")
	$after = Read-Checked $query '^test\.tmp\0$'
	if ($bundled -and $after.directoryPublishes) {
		throw 'A directory walk depending on an alternate rule blob was published'
	}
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
	[void][Directory]::CreateDirectory("$repo/nested/deep")
	foreach ($name in 'replaced/child', 'ignored/one', 'loose/名', 'loose/hidden.tmp',
		'nested/child', 'nested/deep/other', '--exclude-standard', '-oz') {
		[File]::WriteAllText("$repo/$name", 'data')
	}
	Copy-Item -LiteralPath $repo -Destination $Target -Recurse -Force
	$repo = $Target
	$index = "$repo/.git/index"
	$standard = $rawOthers + '--exclude-standard'
	$folded = 'ls-files', '-zo', '--directory', '--no-empty-directory', '--exclude-standard'
	$ignored = 'ls-files', '-ioz', '--exclude-standard'
	$null = Invoke-Native $rawOthers
	# Settle the initial directory timestamp before observing nested/.
	$null = [Directory]::GetFiles("$repo/nested")
	$null = [Directory]::GetFiles("$repo/nested/deep")
	$null = Read-Pair @('ls-files', '-sz', '--abbrev=0') -Kind index
	Assert-Listing @('ls-files', '-s', '--abbrev=40')
	Assert-Listing @('ls-files', '-s', '--no-abbrev')
	Test-IndependentListing -Command $rawOthers

	# A tracked file replaced by a directory hides its children in
	# normal mode. A nested repository keeps its slash in both views.
	$normal = Read-Pair ($status + '-unormal') '\? loose/\0\? nested/\0$' directory
	$null = Assert-Hit $folded $normal -Trace
	$null = Read-Pair ($standard + '--directory') 'empty/\0' directory
	$all = Read-Pair ($status + '-uall') '\? nested/\0\? replaced/child\0$' directory
	$hot = Assert-Hit $standard $all -Trace
	$null = Assert-Hit @('ls-files', '-zo', '--exclude-standard') $hot
	$null = Read-Pair $rawOthers 'ignored/one\0' directory
	$null = Read-Pair $ignored 'loose/hidden\.tmp\0' directory
	$hot = Read-Checked $standard
	$hot = Assert-Hit @('ls-files', '-coz', '--exclude-standard') $hot directory 'replaced\0$' -Trace
	$null = Assert-Hit @('ls-files', '-vo', '--exclude-standard') $hot directory '\? nested/\n' -Trace
	Assert-Listing @('ls-files', '-o', '--', '--exclude-standard', '-oz') '^--exclude-standard\n-oz\n$'

	# Ordinary status may suppress an ignored edit. Other directory
	# views still need to see files created and removed under it.
	[File]::WriteAllText("$repo/ignored/two", 'new')
	Assert-Listing ($status + '-unormal')
	Assert-Listing $rawOthers 'ignored/two\0'
	Assert-Listing $ignored 'ignored/two\0'
	[File]::Delete("$repo/ignored/one")
	Assert-Listing $rawOthers
	Assert-Listing $ignored

	# Both inline patterns and the exact contents read from an external
	# exclude file contribute to the directory key, independently of argv.
	$null = Read-Pair ($rawOthers + '-x', '*.tmp') 'ignored/two\0' directory
	$null = Read-Pair ($rawOthers + '--exclude=ignored/') 'loose/hidden\.tmp\0' directory
	$exclude = "$sandbox/listing.rules"
	[File]::WriteAllText($exclude, "*.tmp`n")
	$external = $rawOthers + '-X', $exclude
	$before = Read-Pair $external 'ignored/two\0' directory
	Set-SameStamp $exclude ($utf8.GetBytes("*.txt`n"))
	$after = Read-Checked $external 'loose/hidden\.tmp\0'
	if ((Test-DirectoryCache $before) -and $after.directoryMisses -ne $before.directoryMisses + 1) {
		throw 'An external -X rule changed without changing the directory key'
	}
	$null = Assert-Hit $external $after -Trace

	# Tracking a single entry below nested/ makes Git descend into it.
	# The previous walk never saw deep/, even though deep/ did not change.
	$before = Read-Pair $standard 'nested/\0' directory
	$oid = $utf8.GetString((Invoke-Native @('rev-parse', ':replaced')).Stdout).Trim()
	$null = Invoke-Native @('update-index', '--add', '--cacheinfo', "100644,$oid,nested/child")
	$opened = Read-Checked $standard 'nested/deep/other\0' -Trace
	if ((Test-DirectoryCache $before) -and
		($opened.directoryRefreshes -ne $before.directoryRefreshes + 1 -or
		(Get-FastGitTraceValue $tracePath 'directory/reused') -lt 1)) {
		throw 'Expected Git to enter nested/ while reusing unrelated subtrees'
	}
	$null = Assert-Hit $standard $opened -Trace
	$null = Invoke-Native @('update-index', '--force-remove', '--', 'nested/child')
	Assert-Listing $standard 'nested/\0'

	# With case-sensitive Git names, fscache and the native Windows open
	# can disagree about a differently cased .gitignore. Match each walk.
	[File]::WriteAllText("$repo/loose/.GITIGNORE", "case-only`n")
	[File]::WriteAllText("$repo/loose/case-only", 'example')
	foreach ($fscache in 'true', 'false', 'true') {
		$options = '-c', 'core.ignoreCase=false', '-c', 'core.untrackedCache=false',
			'-c', "core.fscache=$fscache"
		Assert-Listing ($options + $status + '-uall')
	}
}

function Test-FoldedListings([string]$Repo) {
	$index = "$repo/.git/index"
	[void][Directory]::CreateDirectory("$repo/src")
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	[File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
	[File]::WriteAllText("$repo/src/t", 'base')
	$null = Invoke-Native @('add', '--', '.gitignore', 'src/t')
	[void][Directory]::CreateDirectory("$repo/A")
	[File]::WriteAllText("$repo/A/anchor", 'base')
	[void][Directory]::CreateDirectory("$repo/A/deep")
	[File]::WriteAllText("$repo/A/deep/other", 'visible')
	[void][Directory]::CreateDirectory("$repo/empty")
	$leaves = 8
	foreach ($i in 1..$leaves) {
		[void][Directory]::CreateDirectory("$repo/build/d$i")
		[File]::WriteAllText("$repo/build/d$i/ignore.tmp", 'ignored')
	}
	$folded = 'ls-files', '-oz', '--exclude-standard', '--directory', '--no-empty-directory'
	$null = Invoke-Native $others
	$null = Invoke-Native $folded

	# Only the leaves match *.tmp. Git has to descend into build/ to
	# prove it has no visible files, but a change in src/ cannot undo that.
	$cold = Read-Checked $folded '^A/\0$' -Trace
	if (Test-DirectoryCache $cold) { $visited = Get-DirectoryVisitCount }
	$warm = Assert-Hit $folded $cold -Trace
	[File]::WriteAllText("$repo/src/new", 'visible')
	$partial = Read-Checked $folded '^A/\0src/new\0$' -Trace
	if (Test-DirectoryCache $warm) {
		$remaining = Get-DirectoryVisitCount
		$checks = Get-FastGitTraceValue $tracePath 'directory/checks'
		if ($partial.directoryRefreshes -ne $warm.directoryRefreshes + 1 -or
			$checks -lt 1 -or $remaining -lt 1 -or $visited - $remaining -lt $leaves) {
			throw "Expected check_only reuse for build/. visits=$visited now=$remaining checks=$checks"
		}
	}

	# A/ could stop at anchor. An unseen A/deep/ has no negative result.
	$oid = $utf8.GetString((Invoke-Native @('rev-parse', ':src/t')).Stdout).Trim()
	$null = Invoke-Native @('update-index', '--add', '--cacheinfo', "100644,$oid,A/anchor")
	$opened = Read-Checked $folded '^A/deep/\0src/new\0$' -Trace
	if ((Test-DirectoryCache $partial) -and $opened.directoryRefreshes -ne $partial.directoryRefreshes + 1) {
		throw 'Expected a partial walk after tracking A/anchor'
	}
	$null = Assert-Hit $folded $opened -Trace
	Assert-Listing ($status + '-unormal') '\? A/deep/\0\? src/new\0$'
	$null = Invoke-Native @('update-index', '--force-remove', '--', 'A/anchor')
	Assert-Listing $folded '^A/\0src/new\0$'
	[File]::Move("$repo/A/anchor", "$sandbox/removed-anchor")
	Assert-Listing $folded '^A/\0src/new\0$'
	[File]::Move("$repo/A/deep/other", "$sandbox/removed-other")
	Assert-Listing $folded '^src/new\0$'
	[File]::WriteAllText("$repo/build/d1/visible", 'new')
	[File]::WriteAllText("$repo/empty/visible", 'new')
	$shown = '^build/\0empty/\0src/new\0$'
	$before = Read-Pair $folded $shown directory
	[File]::Delete("$repo/build/d1/visible")
	$after = Read-Checked $folded '^empty/\0src/new\0$' -Trace
	if ((Test-DirectoryCache $before) -and $before.overflows -eq $after.overflows -and
		(Get-FastGitTraceValue $tracePath 'directory/checks') -lt ($leaves - 1)) {
		throw 'An early stop in build/d1 discarded the untouched siblings'
	}

	# A sibling changed while the walk still stopped at d1. Its old
	# negative result must not reappear when d1 becomes empty again.
	[File]::WriteAllText("$repo/build/d1/visible", 'first')
	Assert-Listing $folded $shown
	[File]::WriteAllText("$repo/build/d8/visible", 'later')
	Assert-Listing $folded $shown
	[File]::Delete("$repo/build/d1/visible")
	Assert-Listing $folded $shown
}

function Test-WorktreeListings([string]$Repo) {
	$index = "$repo/.git/index"
	[void][Directory]::CreateDirectory("$repo/src")
	[void][Directory]::CreateDirectory("$repo/block")
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	$null = Invoke-Native @('config', 'core.fsmonitor', 'false')
	[File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
	$old = [DateTime]::UnixEpoch.AddYears(50)
	[File]::SetLastWriteTimeUtc("$repo/.gitignore", $old)
	foreach ($name in 'src/edited', 'src/gone', 'leaf', 'block/file') {
		[File]::WriteAllText("$repo/$name", 'base')
		[File]::SetLastWriteTimeUtc("$repo/$name", $old)
	}
	$null = Invoke-Native @('add', '--', 'src', 'block', 'leaf', '.gitignore')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	[File]::WriteAllText("$repo/src/loose", 'untracked')
	[File]::WriteAllText("$repo/src/skip.tmp", 'ignored')
	$modified = 'ls-files', '-mz', '--', 'src/edited'
	$mixed = 'ls-files', '--modified', '-otz', '--exclude-standard', '--', ':(glob)src/*'
	# --debug exposes CE_HASHED from the directory walk. Compare flags
	# before and after another command has warmed the same directory key.
	$debug = '-c', 'core.fsmonitor=false', 'ls-files', '-co', '--debug', '--exclude-standard'
	$hashed = '\tflags: [0-9a-f]*[13579bdf][0-9a-f]{5}\n' # CE_HASHED is bit 20.
	Assert-Listing $debug $hashed -Trace
	$warm = Read-Pair ($status + '-uall') '^\? src/loose\0$' directory
	$null = Read-Pair $debug $hashed

	function Read-TrackedSlice([string[]]$Command, $Before, [int]$Hits, [int]$Checked,
		[string]$Pattern = '\A\z') {
		$after = Assert-Hit $Command $Before tracked $Pattern -Trace
		if ($bundled -and $Before.journal) {
			$reused = Get-FastGitTraceValue $tracePath 'tracked/hits'
			$direct = Get-FastGitTraceValue $tracePath 'tracked/checked'
			if ($reused -ne $Hits -or $direct -ne $Checked) {
				throw "$Command expected hits=$Hits checked=$Checked, got hits=$reused checked=$direct"
			}
		}
		$after
	}

	# The src/ slice skips three leading index entries. Test both the
	# full slice and a single match within it.
	$both = 'ls-files', '-dmz'
	$pruned = 'ls-files', '-mdz', '--', 'src/'
	$relative = '-C', 'src', 'ls-files', '-mz'
	$warm = Read-TrackedSlice $both $warm 5 0
	$warm = Read-TrackedSlice $pruned $warm 2 0
	$warm = Read-TrackedSlice $relative $warm 2 0
	$null = Read-TrackedSlice $modified $warm 1 0
	$before = Read-Pair $mixed '^\? src/loose\0$' directory
	[File]::WriteAllText("$repo/src/edited", 'EDIT')
	[File]::SetLastWriteTimeUtc("$repo/src/edited", [DateTime]::UtcNow.AddHours(-1))
	$dirty = Read-TrackedSlice $pruned $before 1 1 '^src/edited\0$'
	$dirty = Read-TrackedSlice $relative $dirty 1 1 '^edited\0$'
	$dirty = Read-TrackedSlice $modified $dirty 0 1 '^src/edited\0$'
	$null = Read-TrackedSlice $both $dirty 4 1 '^src/edited\0$'
	$null = Read-Pair $mixed '^\? src/loose\0C src/edited\0$' directory
	$null = Read-Pair $modified '^src/edited\0$'

	# A names-only read can reuse the directory after a same-size
	# restore. The next -m must check the file again.
	$before = Read-Checked $others '^src/loose\0$'
	[File]::WriteAllText("$repo/src/edited", 'base')
	[File]::SetLastWriteTimeUtc("$repo/src/edited", [DateTime]::UtcNow.AddHours(-2))
	if ($bundled -and $before.journal) { $null = Assert-Hit $others $before }
	else { Assert-Listing $others }
	$null = Read-Pair $modified '\A\z'
	$null = Read-Pair $mixed '^\? src/loose\0$' directory

	[File]::Delete("$repo/src/gone")
	$null = Read-Pair $modified '\A\z'
	$null = Read-Pair $both '^src/gone\0src/gone\0$' tracked
	$null = Read-Pair ($both + '--deduplicate') '^src/gone\0$' tracked
	$tagged = 'ls-files', '-dmctz', '--deduplicate', '--', 'src/gone'
	$null = Read-Pair $tagged '^H src/gone\0R src/gone\0C src/gone\0$'
	$deleted = 'ls-files', '--deleted'
	$null = Read-Pair $deleted '^src/gone\n$' tracked
	[File]::WriteAllText("$repo/src/gone", 'base')
	$null = Read-Pair $deleted '\A\z' tracked
	$null = Read-Pair $both '\A\z' tracked

	# Block a tracked directory with a file and a tracked file with a directory.
	$killed = 'ls-files', '--killed', '-vz'
	$null = Read-Pair $killed '\A\z' directory
	[Directory]::Move("$repo/block", "$sandbox/block")
	[File]::Move("$repo/leaf", "$repo/block")
	[void][Directory]::CreateDirectory("$repo/leaf")
	[File]::WriteAllText("$repo/leaf/child", 'new')
	$null = Read-Pair $killed '^K block\0K leaf/child\0$' directory
	$withOthers = 'ls-files', '-kotz', '--exclude-standard'
	$null = Read-Pair $withOthers '^\? block\0\? leaf/child\0\? src/loose\0K block\0K leaf/child\0$' directory
	[File]::Delete("$repo/block")
	[File]::Delete("$repo/leaf/child")
	$null = Read-Pair $killed '\A\z' directory
}

function Test-ScopedListings([string]$Repo) {
	$index = "$repo/.git/index"
	[void][Directory]::CreateDirectory("$repo/Source")
	[void][Directory]::CreateDirectory("$repo/Plugins/Unit/Source")
	[void][Directory]::CreateDirectory("$repo/Assets")
	[void][Directory]::CreateDirectory("$repo/Assets-cache")
	$null = Invoke-Native @('init', '-q', '-b', 'main', '--object-format=sha1')
	$ignore = "$repo/Source/.gitignore"
	[File]::WriteAllText($ignore, "hidden.cpp`n")
	[File]::WriteAllText("$repo/.gitignore", "/Assets/z.ext`n")
	[File]::WriteAllText("$repo/Assets/anchor", 'base')
	# Keep one non-racy stat through the later update to Source/.
	[File]::SetLastWriteTimeUtc("$repo/Assets/anchor", [DateTime]::UnixEpoch.AddYears(50))
	$null = Invoke-Native @('add', '--', 'Source/.gitignore', '.gitignore', 'Assets/anchor')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	foreach ($name in 'Source/Feature.cpp', 'Source/hidden.cpp', 'Source/other 名.txt',
		'Plugins/Unit/Source/Mod.cpp', 'Assets/a.ext', 'Assets/z.ext', 'loose', '-z', '--') {
		[File]::WriteAllText("$repo/$name", 'data')
	}
	$roots = $others + '--', 'Source', 'Plugins'
	$globs = $others + '--', ':(top,glob)**/Source/**/*.cpp', ':(glob)**/Source/**/*.h'
	$globs += 1..42 | ForEach-Object { ":(top,glob)Config/$_/**" }
	$null = Invoke-Native $others
	$null = Read-Pair $stage -Kind index
	Test-IndependentListing -Command $roots
	if ($bundled) { $before = Get-Stats }
	$full = Read-Checked $others 'loose\0'
	if ($bundled -and (Test-JournalFallback $before $full)) {
		# A reset during the full listing retired the scoped view.
		# Populate it again and require both to hit on the new watch.
		$full = Assert-Hit $others (Read-Checked $roots)
	}
	$null = Assert-Hit $roots $full

	# Neither a folded nor a complete status view can answer a pathspec.
	$normal = Read-Checked ($status + '-unormal')
	$cold = Read-Checked $globs '^Plugins/Unit/Source/Mod\.cpp\0Source/Feature\.cpp\0$'
	if ((Test-DirectoryCache $normal) -and
		($cold.directoryMisses -ne $normal.directoryMisses + 1 -or
		$cold.directoryPublishes -ne $normal.directoryPublishes + 1)) {
		throw 'Expected one independent scoped traversal after normal status'
	}
	$null = Assert-Hit $globs $cold -Trace
	Assert-Listing ($status + '-uall')
	$null = Read-Pair ($text + 'Source', 'Plugins') -Kind directory
	Assert-Listing ($text + '--', '-z', '--') '^--\n-z\n$'
	Assert-Listing ($others + '--', 'Source/')
	$null = Read-Pair ($others + '--', 'source/') -Kind directory
	$missing = $others + '--', 'missing'
	$null = Read-Pair $missing '\A\z' directory
	[File]::WriteAllText("$repo/missing", 'new')
	Assert-Listing $missing '^missing\0$'
	Assert-Listing $globs
	[File]::Move("$repo/Source/Feature.cpp", "$repo/Source/rename.cpp")
	Assert-Listing $globs 'Source/rename\.cpp\0'
	Set-SameStamp $ignore ($utf8.GetBytes("rename.cpp`n"))
	Assert-Listing $globs 'Source/hidden\.cpp\0'
	$null = Invoke-Native @('add', '--', 'Source/hidden.cpp')
	Assert-Listing $globs '^Plugins/Unit/Source/Mod\.cpp\0$'
	Assert-Listing $others 'loose\0'

	# A sibling with a similar name must not force a walk of Assets/.
	$scopes = ($others + '--', 'Assets/'), ($status + '-uall', '--', 'Assets/'), (@('-C', 'Assets') + $others)
	$single = $others + '--', 'Assets/a.ext'
	$queries = $scopes + ,$single
	foreach ($query in $queries) { $warm = Read-Pair $query 'a\.ext\0' directory }
	$outside = "$repo/Assets-cache/transient"
	foreach ($create in $true, $false) {
		if ($create) { [File]::WriteAllText($outside, 'other') }
		else { [File]::Delete($outside) }
		foreach ($query in $queries) {
			$before = $warm
			$warm = Assert-Hit $query $before directory 'a\.ext\0' -Trace
			if ((Test-DirectoryCache $before) -and
				($warm.directoryRefreshes -ne $before.directoryRefreshes + 1 -or
				(Get-DirectoryVisitCount) -ne 0)) {
				throw "Expected a dirty but disjoint view with no directory visits for $query"
			}
		}
	}
	# Git's prefix ends at the slash even when the argument continues.
	[File]::WriteAllText("$repo/Assets/b.ext", 'new')
	$inside = Read-Checked $single '^Assets/a\.ext\0$' -Trace
	if ((Test-DirectoryCache $inside) -and (Get-DirectoryVisitCount) -lt 1) {
		throw 'A sibling of a.ext did not trigger a fresh walk of Assets/'
	}
	foreach ($query in $scopes) { Assert-Listing $query 'b\.ext\0' }
	Set-SameStamp "$repo/.gitignore" ($utf8.GetBytes("/Assets/a.ext`n"))
	foreach ($query in $scopes) { Assert-Listing $query 'z\.ext\0' }
	Assert-Listing $single '\A\z'

	# Attribute rules, noncanonical prefixes and diagnostics stay with Git.
	if ($bundled) { $before = Get-Stats }
	foreach ($tail in @('--exclude-per-directory=.custom'), @('--', ':(attr:policy)Source'), @('--', ':(bad)Source'),
		@('--', ':(top,literal)Assets/./'), @('--', ':(top,literal)Plugins\Unit/Source/'),
		@('--', ''), @('--', '../outside'), @('Source', '--bad-option')) {
		$command = $others + $tail
		$actual = Invoke-Program $client $command -ExpectedExit -1
		$expected = Invoke-Program $Git $command -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit -1
		Assert-ProgramEqual $actual $expected "$command"
	}
	if ($bundled) {
		$after = Get-Stats
		if ($after.directoryHits -ne $before.directoryHits -or
			$after.directoryMisses -ne $before.directoryMisses) {
			throw 'An unsupported pathspec or option reached the directory cache'
		}
	}

	# With this common prefix Git prunes the gitlink and lists its child.
	$null = Invoke-Native @('update-index', '--add', '--cacheinfo', "160000,$('1' * 40),Plugins")
	$before = Read-Pair $roots '^Source/other 名\.txt\0$' directory
	$deep = $others + '--', 'Plugins/Unit/Source/Mod.cpp'
	$after = Read-Checked $deep '^Plugins/Unit/Source/Mod\.cpp\0$'
	if ($bundled -and $after.directoryHits -ne $before.directoryHits) {
		throw 'A pathspec below a gitlink reused an unrelated directory view'
	}
	Assert-Listing $deep
}

function Test-ScopedRefresh([string]$Repo) {
	$index = "$repo/.git/index"
	[void][Directory]::CreateDirectory("$repo/Source/Hot")
	[void][Directory]::CreateDirectory("$repo/Plugins/Deep")
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	[File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
	[File]::WriteAllText("$repo/Source/Hot/tracked", 'base')
	[File]::SetLastWriteTimeUtc("$repo/Source/Hot/tracked", [DateTime]::UnixEpoch.AddYears(50))
	[File]::WriteAllText("$repo/reserve", 'base')
	$null = Invoke-Native @('add', '--', '.gitignore', 'Source/Hot/tracked', 'reserve')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	[File]::WriteAllText("$repo/Plugins/anchor.cpp", 'base')
	[File]::WriteAllText("$repo/Plugins/Deep/other.cpp", 'visible')
	# Hotfix/ has no output, but proving that requires visiting every leaf.
	$leaves = 8
	foreach ($i in 1..$leaves) {
		[void][Directory]::CreateDirectory("$repo/Source/Hotfix/d$i")
		[File]::WriteAllText("$repo/Source/Hotfix/d$i/ignore.tmp", 'ignored')
	}
	$roots = '--', 'Source', 'Plugins'
	$glob = '--', ':(glob)**/*.cpp'
	$icase = '--', ':(icase,glob)sOuRcE/**/*.CpP'
	$exclude = $roots + ':(exclude)Plugins'
	$normal = $status + '-unormal'
	$all = $status + '-uall'
	$matching = $all + '--ignored=matching', '--', ':(glob)**/*.cpp', ':(glob)**/*.tmp'
	# Match Plugins/ itself but not anchor.cpp. Only the return value
	# from walking Deep/ tells Git whether Plugins/ has visible contents.
	$matchingFolded = $normal + '--ignored=matching', '--', 'Source', ':(top,glob)Plugin?/',
		':(glob)Plugins/Deep/*.cpp', ':(glob)Plugins/Deep/*.tmp'
	$folded = $others + '--directory', '--no-empty-directory'
	$cases = @(
		@{ Command = $normal + '--', '.'; Checks = $true }
		@{ Command = $normal + $roots; Checks = $true }
		@{ Command = $folded + $roots; Checks = $true }
		@{ Command = $all + '--', '.'; Checks = $false }
		@{ Command = $all + $roots; Checks = $false }
		@{ Command = $others + $roots; Checks = $false }
		@{ Command = $normal + $glob; Checks = $false }
		@{ Command = $others + $glob; Checks = $false }
		# Hotfix/ contributes only ignored names, Plugins/ only untracked
		# ones. Both groups must survive each edit to their sibling.
		@{ Command = $all + '--ignored=matching'; Checks = $false }
		@{ Command = $matching; Checks = $false }
		@{ Command = $normal + $icase; Checks = $false }
		@{ Command = $others + $icase; Checks = $false }
		@{ Command = $normal + $exclude; Checks = $true }
		@{ Command = $others + $exclude; Checks = $false }
		@{ Command = $others + '--', ':(top,glob)Source/**/*.cpp'; Checks = $false }
		@{ Command = $others + '--', ':(literal)Source/'; Checks = $false }
	)
	$null = Invoke-Native $others
	# The helper never receives a caller's pathspec. Establish tracked
	# data first so all scoped walks below create their own directory views.
	if ($bundled) { $null = Read-Checked ($status + '-uno') }
	foreach ($case in $cases) {
		$before = Read-Checked $case.Command -Trace
		if (Test-DirectoryCache $before) { $case.Visits = Get-DirectoryVisitCount }
	}
	# A second edit needs evidence carried forward from the first partial walk.
	foreach ($leaf in 'first', 'second') {
		[File]::WriteAllText("$repo/Source/Hot/$leaf.cpp", 'new')
		foreach ($case in $cases) {
			$command = $case.Command
			$after = Read-Checked $command "Source/Hot/$leaf\.cpp\0" -Trace
			if (Test-DirectoryCache $before) {
				$visited = Get-DirectoryVisitCount
				$reuse = Get-FastGitTraceValue $tracePath 'directory/reused'
				$checks = Get-FastGitTraceValue $tracePath 'directory/checks'
				if ($after.directoryRefreshes -ne $before.directoryRefreshes + 1 -or
					$after.directoryPublishes -ne $before.directoryPublishes + 1 -or
					$visited -lt 1 -or $case.Visits - $visited -lt $leaves -or
					$reuse -lt 1 -or ($case.Checks -and $checks -lt 1)) {
					throw "Expected partial $command. cold=$($case.Visits) visits=$visited reused=$reuse checks=$checks"
				}
			}
			$before = $after
		}
	}
	# Retain only completed checks for these exact pathspecs when d1
	# temporarily makes the rest of Hotfix/ unnecessary.
	[File]::WriteAllText("$repo/Source/Hotfix/d1/visible", 'new')
	foreach ($case in $cases.Where({ $_.Checks })) {
		$before = Read-Checked $case.Command 'Source/Hotfix/\0'
	}
	[File]::Delete("$repo/Source/Hotfix/d1/visible")
	foreach ($case in $cases.Where({ $_.Checks })) {
		$after = Read-Checked $case.Command -Trace
		if ((Test-DirectoryCache $before) -and $before.overflows -eq $after.overflows -and
			(Get-FastGitTraceValue $tracePath 'directory/checks') -lt ($leaves - 1)) {
			throw "Discarded untouched siblings for $($case.Command)"
		}
		$before = $after
	}

	# A new rule in a skipped sibling must instead invalidate its check.
	$command = $normal + '--', '.'
	[File]::WriteAllText("$repo/Source/Hotfix/d1/visible", 'new')
	Assert-Listing $command 'Source/Hotfix/\0'
	[File]::WriteAllText("$repo/Source/Hotfix/d8/.gitignore", ".gitignore`n!*.tmp`n")
	Assert-Listing $command 'Source/Hotfix/\0'
	[File]::Delete("$repo/Source/Hotfix/d1/visible")
	Assert-Listing $command 'Source/Hotfix/\0'
	# Plugins/ stays excluded while the new rule exposes a formerly ignored leaf.
	Assert-Listing ($normal + $exclude) '\? Source/Hotfix/\0'
	Assert-Listing ($others + $exclude) 'Source/Hotfix/d8/ignore\.tmp\0'
	Assert-Listing $matching '\? Source/Hotfix/d8/ignore\.tmp\0'
	[File]::Delete("$repo/Source/Hotfix/d8/.gitignore")
	Assert-Listing $matching '! Source/Hotfix/d8/ignore\.tmp\0'
	[File]::WriteAllText("$repo/Plugins/Deep/hidden.tmp", 'ignored')
	$before = Read-Checked ($normal + $roots)

	# Keep the index count fixed. Opening a formerly folded Plugins/ must
	# also expose Deep/, even if its first check stopped at anchor.cpp.
	$null = Invoke-Native @('update-index', '--force-remove', '--', 'reserve')
	$null = Invoke-Native @('add', '--', 'Plugins/anchor.cpp')
	$opened = Read-Checked ($normal + $roots) '\? Plugins/Deep/\0' -Trace
	if ((Test-DirectoryCache $before) -and
		($opened.directoryRefreshes -ne $before.directoryRefreshes + 1 -or
		(Get-FastGitTraceValue $tracePath 'directory/reused') -lt 1)) {
		throw 'Expected to reopen Plugins/ while reusing Source/'
	}
	$before = Assert-Hit ($normal + $roots) $opened -Trace
	# Folding keeps the ignored file in Deep/ but can discard other.cpp.
	# The ignored name alone cannot certify a complete walk of Deep/.
	$before = Read-Checked $matchingFolded '! Plugins/Deep/hidden\.tmp\0'
	# No common prefix means neither listing needs to prune the index.
	# Removing and adding an entry can still retain disjoint subtrees.
	foreach ($track in $false, $true) {
		if ($track) {
			$null = Invoke-Native @('add', '--', 'Plugins/anchor.cpp')
			$pattern = '\? Plugins/Deep/\0'
		} else {
			$null = Invoke-Native @('update-index', '--force-remove', '--', 'Plugins/anchor.cpp')
			$pattern = '\? Plugins/\0'
		}
		foreach ($command in ($normal + $roots), $matchingFolded) {
			$expected = if ($track -and $command -contains '--ignored=matching') {
				'\? Plugins/Deep/other\.cpp\0'
			} else { $pattern }
			$after = Read-Checked $command $expected -Trace
			if ((Test-DirectoryCache $before) -and
				($after.directoryRefreshes -ne $before.directoryRefreshes + 1 -or
				(Get-FastGitTraceValue $tracePath 'directory/reused') -lt 1)) {
				throw "An index count change invalidated all scoped subtrees for $command"
			}
			$before = $after
		}
	}

	# Matching reports a directly ignored directory as one entry. An
	# indexed child forces Git to reopen it, exposing the ignored sibling.
	[File]::AppendAllText("$repo/.gitignore", "/Plugins/`n")
	$null = Invoke-Native @('update-index', '--force-remove', '--', 'Plugins/anchor.cpp')
	$before = Read-Checked $matching '! Plugins/\0'
	$null = Invoke-Native @('add', '-f', '--', 'Plugins/anchor.cpp')
	$opened = Read-Checked $matching '! Plugins/Deep/\0' -Trace
	if ((Test-DirectoryCache $before) -and
		($opened.directoryRefreshes -ne $before.directoryRefreshes + 1 -or
		(Get-FastGitTraceValue $tracePath 'directory/reused') -lt 1)) {
		throw 'Reopening an ignored directory lost the disjoint matching subtree'
	}
	$null = Assert-Hit $matching $opened -Trace

	# Git can open .git through a differently cased explicit prefix.
	[void][Directory]::CreateDirectory("$repo/.git/probe")
	[File]::WriteAllText("$repo/.git/probe/one", 'one')
	$alias = '-c', 'core.ignoreCase=false', 'ls-files', '-o', '-z', '--', '.GIT/probe/'
	if ($bundled) { $before = Get-Stats }
	Assert-Listing $alias '^\.GIT/probe/one\0$'
	[File]::WriteAllText("$repo/.git/probe/two", 'two')
	$after = Read-Checked $alias '^\.GIT/probe/one\0\.GIT/probe/two\0$'
	if ($bundled -and ($after.directoryHits -ne $before.directoryHits -or
		$after.directoryMisses -ne $before.directoryMisses)) {
		throw 'A .GIT/ prefix reached the directory cache'
	}
}

function Test-MetadataCase([string]$Repo) {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	[File]::WriteAllText("$repo/tracked", 'base')
	$null = Invoke-Native @('add', '--', 'tracked')
	[Directory]::Move("$repo/.git", "$repo/renaming")
	[Directory]::Move("$repo/renaming", "$repo/.GIT")
	$index = "$repo/.GIT/index"
	[void][Directory]::CreateDirectory("$repo/.GIT/probe")
	$command = '-c', 'core.ignoreCase=false', 'ls-files', '-o', '-z'
	foreach ($leaf in 'one', 'two') {
		[File]::WriteAllText("$repo/.GIT/probe/$leaf", 'data')
		Assert-Listing $command "\.GIT/probe/$leaf\0" -Trace
		if ($bundled -and ((Get-FastGitTraceValue $tracePath 'directory/published') -eq 1 -or
			(Get-FastGitTraceValue $tracePath 'directory/hit') -eq 1)) {
			throw 'A walk into the physical .GIT/ directory was cached'
		}
	}
	$null = Read-Pair (@('-c', 'core.ignoreCase=true') + $rawOthers) '\A\z' directory
}

function Test-OtherInputs([string]$Repo) {
	$index = "$repo/.git/index"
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
				# Cross-command reuse must also revalidate the external HEAD.
				$all = @('--no-optional-locks') + $status + '-uall'
				Assert-ProgramEqual (Invoke-Program $client $all) (Invoke-Native $all) "status $name"
			}
		}
	}

	# The daemon can offer the previous records, but Git must recheck
	# each external dependency before consuming or publishing them.
	function Read-InvalidNested($Before, [string]$Pattern) {
		$after = Read-Checked $others $Pattern -Trace
		if ($bundled -and ($after.directoryPublishes -ne $Before.directoryPublishes -or
			$null -ne (Get-FastGitTraceValue $tracePath 'directory/hit'))) {
			throw 'Git used or published an invalid external gitdir'
		}
		$after
	}
	function Read-ValidNested {
		# A delayed close after the external refs move can retire the
		# watch on either hot read. Check the whole read-only sequence
		# against one baseline, including the change of output format.
		Invoke-MonitoredTrial {
			$cold = Read-Checked $others '^nested/\0$'
			$before = if ($bundled) { Assert-Hit $others $cold directory '^nested/\0$' }
			Assert-Hit $text $before directory '^nested/\n$' -Trace
		}
	}
	$hot = Read-ValidNested
	[File]::WriteAllText($head, "invalid`n")
	$invalid = Read-InvalidNested $hot '\A\z'
	[File]::WriteAllText("$repo/nested/new", 'added while invalid')
	$null = Read-InvalidNested $invalid '^nested/new\0$'
	[File]::WriteAllText($head, $valid)
	$hot = Read-ValidNested
	$marker = "$repo/nested/.git"
	[File]::Move($marker, "$sandbox/original-gitfile")
	[File]::WriteAllText($marker, "malformed gitfile`n")
	$null = Read-InvalidNested $hot '^nested/new\0$'

	# With a local HEAD and a commondir, the objects and refs belonging
	# to the nested repository are still outside the worktree watch.
	[File]::Move($marker, "$sandbox/malformed-gitfile")
	[void][Directory]::CreateDirectory($marker)
	[File]::WriteAllText("$marker/HEAD", $valid)
	$common = "$sandbox/store".Replace('\', '/') + "`n"
	[File]::WriteAllText("$marker/commondir", $common)
	$null = Invoke-Native $others
	$hot = Read-ValidNested
	[Directory]::Move("$sandbox/store/refs", "$sandbox/parked-refs")
	try {
		$null = Read-InvalidNested $hot '^nested/new\0$'
	} finally { [Directory]::Move("$sandbox/parked-refs", "$sandbox/store/refs") }
	$null = Read-ValidNested
	[File]::WriteAllText("$marker/commondir", '')
	$actual = Invoke-Program $client $others -ExpectedExit -1
	$expected = Invoke-Program $Git $others -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit 128
	Assert-ProgramEqual $actual $expected 'empty nested commondir'
	[File]::WriteAllText("$marker/commondir", $common)

	$null = Invoke-Native @('update-index', '--split-index')
	if ($bundled) { $before = Get-Stats }
	Assert-ProgramEqual (Invoke-Program $client $others) (Invoke-Native $others) 'split index'
	if ($bundled) {
		$after = Get-Stats
		if ($after.directoryHits -ne $before.directoryHits -or
			$after.directoryMisses -ne $before.directoryMisses) {
			throw 'A split index reached the directory cache'
		}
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
		if ($bundled) { $null = Invoke-Program $Exe @('self', 'cache', 'invalidate') }
		$empty = Invoke-Native $read
		if ($empty.Stdout.Length) { throw "Expected all paths ignored for $Command" }
		$before = Read-Checked $stage
		$cold = Read-Checked $Command
		if ((Test-DirectoryCache $before) -and
			($cold.directoryMisses -ne $before.directoryMisses + 1 -or
			$cold.directoryPublishes -ne $before.directoryPublishes + 1)) {
			throw 'Expected a fresh empty directory view for the single-link rule'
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
			$again = Assert-Hit $stage $warm index
			if ($bundled -and $again.baselineStarts -ne $warm.baselineStarts) {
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
	Assert-Listing $others
	Assert-Listing $others
	foreach ($rule in '/bar', '/foo') {
		[File]::WriteAllText($rules, "$rule`n")
		$null = Assert-RuleReads $read "external rule $rule" $initial $stamp
	}
	Test-LateLinkedIgnore $others "/foo`n" "/bar`n"
}

function Test-LargeListing([string]$Repo) {
	# Large enough to exercise partial directory reuse and threaded stat.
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
	$seed = Read-Checked $stage
	if ($seed.indexEntries -ne 4097 -or $seed.trackedMisses -or $seed.directoryMisses) {
		throw 'Stage listing did not seed the index independently'
	}
	Test-IndependentListing
	$before = Get-Stats
	[File]::WriteAllText("$repo/loose/added", 'new')
	$partial = Read-Checked $others '^loose/added\0loose/file\0$' -Trace
	if ((Test-DirectoryCache $before) -and
		($partial.directoryRefreshes -ne $before.directoryRefreshes + 1 -or
		$partial.directoryPublishes -ne $before.directoryPublishes + 1 -or
		(Get-FastGitTraceValue $tracePath 'directory/published') -ne 1 -or
		(Get-FastGitTraceValue $tracePath 'directory/reused') -lt 1)) {
		throw 'Expected a partial walk of loose/ that skips the unchanged tracked/ subtree'
	}
	$null = Assert-Hit $text $partial -Trace
	Write-Host 'Large directory listing and scoped refresh passed.'

	# Even an empty result depends on the rule. Changing it through
	# its second name need not wake the worktree watch.
	if ([DriveInfo]::new($repo).DriveFormat -notin 'NTFS', 'ReFS') { return }
	$rules = "$sandbox/hidden.rules"
	[File]::WriteAllText($rules, "/.gitignore`n/loose/`n")
	$null = New-Item -ItemType HardLink -Path "$repo/.gitignore" -Target $rules
	$before = Get-Stats
	$cold = Read-Checked ($status + '-uall') '\A\z'
	if ($cold.directoryPublishes -ne $before.directoryPublishes) {
		throw 'A multiply linked rule allowed an empty directory result to be published'
	}
	[File]::WriteAllText($rules, "/.gitignore`n/other/`n")
	Assert-Listing $others
	Assert-Listing ($status + '-uall')
	Test-LateLinkedIgnore ($status + '-uall') "/.gitignore`n/loose/`n" "/.gitignore`n/other/`n"
}

function Test-Overflow([string[]]$Command, $Before) {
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
		!$after.watching -or $after.directoryViews -or $after.cleanEntries -or
		$after.indexMisses -ne $Before.indexMisses + 1 -or
		$after.hits -ne $Before.hits -or $after.misses -ne $Before.misses + 1) {
		$data = @($Before, $after) | Select-Object hits, misses, indexMisses, overflows,
			lastGap, baselineStarts, directoryViews, cleanEntries | ConvertTo-Json -Compress
		throw "Unexpected gap recovery for $Command. $data"
	}
	Write-Host "$Command seeded a fresh index after $($after.lastGap)."
	$after
}

$sandbox = New-TestSandbox
$tracePath = "$sandbox/listings.jsonl"
$volume = [DriveInfo]::new($sandbox).DriveFormat
$oldPath = $env:PATH
$main = "$sandbox/main"
$repo = "$sandbox/tree"
$special = "$sandbox/other"
$patterns = "$sandbox/patterns"
$modes = "$sandbox/modes"
$foldedTree = "$sandbox/folded-tree"
$worktree = "$sandbox/worktree"
$scoped = "$sandbox/scoped"
$scopedRefresh = "$sandbox/scoped-refresh"
$metadataCase = "$sandbox/metadata-case"
$saved = "$sandbox/saved"
$large = "$sandbox/large"
$linkedRule = "$sandbox/linked-rule"
$private = "$main/.git/worktrees/tree"
$index = "$private/index"
$config = "$main/.git/quotes"
try {
	if (!$bundled) { $env:PATH = [Path]::GetDirectoryName($Git) + [Path]::PathSeparator + $oldPath }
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
		Assert-Listing $status
		Assert-Listing $cached
		$before = Read-Checked $stage
		[File]::WriteAllText("$repo/loose/new", 'new')
		$null = Invoke-Native $others
		$after = Test-Overflow $stage $before
		$null = Assert-Hit $cached $after index
	} else {
		Assert-Listing $stage
	}

	Test-IndependentListing
	# Snapshot is an explicit foreground Git read, even with no preceding status.
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$snapshot = Invoke-Program $Exe @('self', 'snapshot')
	Assert-ProgramEqual $snapshot (Invoke-Native (@('--no-optional-locks') + $status)) 'snapshot'
	if ([File]::GetLastWriteTimeUtc($index) -ne $stamp -or
		![Linq.Enumerable]::SequenceEqual($original, [File]::ReadAllBytes($index))) {
		throw 'Snapshot changed the index'
	}
	if (!$bundled -and (Get-Stats).running) { throw 'Stock Git launched a cache daemon' }
	Assert-Listing $text
	[File]::WriteAllText("$repo/loose/.gitignore", "待提交*`n")
	Assert-Listing $others
	$before = Read-Checked $stage
	Set-SameStamp $index $changed
	if ($Overflow) { $null = Test-Overflow $stage $before }
	else { Assert-Listing $stage }
	$before = Read-Checked $cached
	Set-SameStamp $config ($utf8.GetBytes("[core]`nquotePath=0`n"))
	if ($Overflow) { $null = Test-Overflow $cached $before }
	else { Assert-Listing $cached }

	if ([DriveInfo]::new($repo).DriveFormat -in 'NTFS', 'ReFS') {
		$null = New-Item -ItemType HardLink -Path "$repo/link1" -Target $index
		$null = New-Item -ItemType HardLink -Path "$repo/link2" -Target $config
		if ($bundled) {
			$null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
			$cleared = Get-Stats
			if ($cleared.indexEntries -or $cleared.cleanEntries -or $cleared.directoryViews -or
				$cleared.directoryBytes) { throw 'Manual invalidation retained cached data' }
		}
		# The native index handle cannot certify multiple links.
		$null = Read-Pair $stage
		Set-SameStamp "$repo/link1" $original
		Assert-Listing $stage
		$null = Read-Pair $cached
		Set-SameStamp "$repo/link2" ($utf8.GetBytes("[core]`nquotePath=1`n"))
		$linked = Read-Checked $cached
		if ($bundled -and ($linked.indexHits -ne $cleared.indexHits -or
			$linked.indexMisses -ne $cleared.indexMisses)) {
			throw 'A multiply linked index reached the seed cache'
		}
	}
	Assert-Listing $others
	$null = Invoke-Native @('add', '--', 'loose/.gitignore')
	$before = Read-Checked $others
	[void][Directory]::CreateDirectory("$repo/folded")
	[File]::WriteAllText("$repo/folded/first", 'one')
	$normal = Read-Checked ($status + '-unormal') '\? folded/\0'
	if ((Test-DirectoryCache $before) -and $normal.directoryMisses -ne $before.directoryMisses + 1) {
		throw 'The full directory view stood in for a folded one'
	}
	[File]::WriteAllText("$repo/folded/second", 'two')
	$expanded = Read-Checked $others 'folded/first\0folded/second\0' -Trace
	if ((Test-DirectoryCache $normal) -and
		$expanded.directoryRefreshes -ne $normal.directoryRefreshes + 1) {
		throw 'Expected a partial refresh of the original full-tree view'
	}
	$null = Assert-Hit $text $expanded -Trace
	$before = Read-Checked $stage
	foreach ($contents in 'OTHER', 'other') {
		# A same-size edit needs a content check. Neither listing needs
		# that check, but the next status must still see the edit.
		[File]::WriteAllText("$repo/中文", $contents)
		[File]::SetLastWriteTimeUtc("$repo/中文", [DateTime]::UtcNow.AddHours(-1))
		if ($contents -ceq 'OTHER') {
			$first = Assert-Hit $others $before
			$second = Assert-Hit $stage $first index
		} else {
			$first = Assert-Hit $stage $before index
			$second = Assert-Hit $others $first
		}
		$after = Read-Checked $status
		if ($bundled -and $before.journal -and
			($second.trackedHits -ne $before.trackedHits -or $second.trackedMisses -ne $before.trackedMisses -or
			$after.trackedHits + $after.trackedMisses -ne $before.trackedHits + $before.trackedMisses + 1)) {
			throw 'Only status should have requested tracked data'
		}
		$before = $after
	}
	Test-SavedWrites $saved
	Test-IndexPatterns $patterns
	Test-SkippedIgnore "$sandbox/skipped-ignore"
	Test-ListingModes $modes
	Test-FoldedListings $foldedTree
	Test-WorktreeListings $worktree
	Test-ScopedListings $scoped
	Test-ScopedRefresh $scopedRefresh
	Test-MetadataCase $metadataCase
	Test-OtherInputs $special
	Test-LinkedIgnore $linkedRule
	if ($bundled) { Test-LargeListing $large }
	Write-Host 'Index, directory and worktree listings passed.'
} finally {
	try {
		Remove-TestSandbox @($repo, $saved, $patterns, $modes, $foldedTree, $worktree, $scoped, $special, $linkedRule, $large,
			$scopedRefresh, $metadataCase, "$sandbox/skipped-ignore")
	} finally { $env:PATH = $oldPath }
}
