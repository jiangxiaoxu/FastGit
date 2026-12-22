#requires -Version 7.2
param([Parameter(Mandatory)][string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$client = (Get-Item -LiteralPath $Exe).FullName
$root = Split-Path (Split-Path $client)
$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if ([IO.Path]::GetFileName($client) -ne 'git.exe' -or ![IO.File]::Exists($Exe)) {
	throw 'Expected -Exe <FastGit>/cmd/git.exe'
}
if (!$Git) { $Git = $client }
$Git = (Get-Item -LiteralPath $Git).FullName
$scan = @('-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false',
	'-c', 'core.fscache=false')
$status = @('status', '--porcelain=v2', '-z')
$all = $status + '-uall'
$normal = $status + '-unormal'
$stage = @('ls-files', '--stage', '-z')
$oldTime = [DateTimeOffset]::FromUnixTimeSeconds(1600000000).UtcDateTime

function Invoke-Native([string[]]$Arguments) {
	# The portable reference can be the same Git with no acceleration.
	Invoke-Program $Git $Arguments -Environment @{ FASTGIT_BYPASS = '1' }
}

function Get-IndexState {
	$ticks = [IO.File]::GetLastWriteTimeUtc($index).Ticks
	"$ticks " + [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))
}

function Assert-Query(
	[string]$Action, [string[]]$Command, [string]$Pattern, $Before,
	[switch]$AfterStatus, [string]$State, [switch]$IndexChanged, [switch]$RefOnly
) {
	if ($AfterStatus) { $prior = Get-Stats }
	if (!$State) { $State = Get-IndexState }
	$read = @('--no-optional-locks') + $Command
	if ($Command[0] -eq 'diff') {
		# diff.autoRefreshIndex can write even with --no-optional-locks.
		$read = @('-c', 'diff.autoRefreshIndex=false') + $read
	}
	$trace = "$sandbox/changes.jsonl".Replace('\', '/')
	[IO.File]::WriteAllText($trace, '')
	$actual = Invoke-Program $client $read -ExpectedExit -1 `
		-Environment @{ GIT_TRACE2_EVENT = $trace }
	$expected = Invoke-Native ($scan + $read)
	Assert-ProgramEqual $actual $expected "$Action ($Command)"
	if ((Get-IndexState) -cne $State) {
		throw "$Action changed the index during a read-only query"
	}
	$events = Get-Content -LiteralPath $trace | ConvertFrom-Json
	$top = $events | Where-Object event -eq 'cmd_name' | Select-Object -First 1
	if (!$top -or $top.name -cne $Command[0]) { throw "$Action did not run $Command" }
	$own = $events | Where-Object sid -eq $top.sid
	$writes = @($own | Where-Object event -eq 'data' | Where-Object key -eq 'write/cache_nr')
	$prints = @($own | Where-Object event -eq 'region_enter' |
		Where-Object category -eq 'status' | Where-Object label -eq 'print')
	if ($writes.Count -or $prints.Count -ne [int]($Command[0] -eq 'status')) {
		throw "$Action unexpectedly wrote the index or skipped native status output"
	}
	$text = [Text.Encoding]::UTF8.GetString($expected.Stdout)
	if ($Pattern -and $text -cnotmatch $Pattern) {
		throw "$Action did not reproduce /$Pattern/ in Git: $text"
	}
	if ($AfterStatus) {
		Assert-StatusAfterListing $prior {
			Assert-Query "$Action status" $all
		}
	}
	if (!$Before) { return }
	$after = Get-Stats
	if (!$after.running -or $after.pid -ne $Before.pid) {
		throw "$Action lost the daemon"
	}
	if (Test-ReadReset $Before $after) {
		Write-Host "$Action reopened the watch after $($after.lastGap)"
		$hot = Get-HotReadStats {
			Assert-Query $Action $Command $Pattern -State $State
			Get-Stats
		}
		if ($hot.pid -ne $Before.pid) { throw "$Action restarted the service" }
		return
	}
	if ($after.baselineStarts -ne $Before.baselineStarts -or
		$after.overflows -ne $Before.overflows -or
		($IndexChanged -and $after.indexTransitions -le $Before.indexTransitions) -or
		($RefOnly -and $after.indexTransitions -ne $Before.indexTransitions) -or
		($Command[0] -eq 'status' -and $Before.journal -and
			($after.trackedHits -le $Before.trackedHits -or
			 [int](Get-FastGitTraceValue $trace 'tracked/hits') -lt 1))) {
		$stats = @($Before, $after) | ConvertTo-Json -Compress
		throw "Lost verified index or worktree data for $Action. $stats"
	}
}

function Test-FsCache {
	$repo = "$sandbox/fscache"
	$index = "$repo/.git/index"
	[void][IO.Directory]::CreateDirectory($repo)
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	$null = Invoke-Native @('config', 'core.filemode', 'false')
	# The filter sees the effective setting on every foreground command.
	[IO.File]::AppendAllText("$repo/.git/config",
		"[core]`nfscache = true`n[filter `"probe`"]`n" +
		"clean = cat >/dev/null && git config --get core.fscache`n")
	[IO.File]::WriteAllText("$repo/.git/info/attributes", 'z.txt filter=probe')
	$old = [DateTimeOffset]::FromUnixTimeSeconds(1600000000).UtcDateTime
	foreach ($file in 'a.txt', 'z.txt', 'anchor') {
		[IO.File]::WriteAllText("$repo/$file", "true`n")
		[IO.File]::SetLastWriteTimeUtc("$repo/$file", $old)
	}
	$null = Invoke-Native @('add', '--', 'a.txt', 'z.txt', 'anchor')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	foreach ($file in 'a.txt', 'z.txt') {
		[IO.File]::SetLastWriteTimeUtc("$repo/$file", $old.AddMinutes(1))
	}
	$read = @('--no-optional-locks') + $all
	$on = '-c', 'core.fscache=true'
	$off = '-c', 'CORE.FSCACHE=false'
	$state = Get-IndexState
	$clean = Invoke-Native $read
	$dirty = Invoke-Native ($off + $read)
	if ($clean.Stdout.Length -or
		$utf8.GetString($dirty.Stdout) -cnotmatch '^1 \.M [^\0]+ z\.txt\0$') {
		throw 'The clean filter did not distinguish the FSCache settings'
	}
	$before = Get-HotReadStats {
		Assert-ProgramEqual (Invoke-Program $client $read) $clean 'inherited FSCache'
		Get-Stats
	}
	Assert-ProgramEqual (Invoke-Program $client ($on + $off + $read)) $dirty 'FSCache off'
	Assert-ProgramEqual (Invoke-Program $client ($off + $on + $read)) $clean 'FSCache on'
	$upper = @('-c', 'core.fscache=TRUE') + $read
	Assert-ProgramEqual (Invoke-Program $client $upper) (Invoke-Native $upper) 'literal override'
	Assert-ProgramEqual (Invoke-Program $client $read) $clean 'unchanged baseline'
	$after = Get-Stats
	if ((Get-IndexState) -cne $state -or $after.pid -ne $before.pid -or
		($before.journal -and $after.trackedHits -le $before.trackedHits)) {
		throw 'FSCache overrides wrote the index or lost the untouched anchor'
	}
	foreach ($attempt in 1, 2) {
		$verify = Invoke-Program $client @('fastgit', 'verify', '--full') -ExpectedExit 1
		if ($utf8.GetString($verify.Stderr) -notmatch 'Git status comparison failed' -or
			(Get-IndexState) -cne $state) {
			throw "Verification $attempt missed the discrepancy or modified the index"
		}
	}
	Assert-ProgramEqual (Invoke-Program $client $read) $clean 'status after verification'

	# A private -c or --literal-pathspecs would hide a same-size edit.
	# Only the original refresh can update a.txt and leave z.txt alone.
	$filter = 'if test -n "$GIT_LITERAL_PATHSPECS$GIT_CONFIG_PARAMETERS" || test "$GIT_OPTIONAL_LOCKS" = false; ' +
		'then cat >/dev/null && printf "true\n"; else cat; fi'
	$null = Invoke-Native @('config', 'filter.probe.clean', $filter)
	[IO.File]::WriteAllText("$repo/z.txt", "edit`n")
	[IO.File]::SetLastWriteTimeUtc("$repo/z.txt", $old.AddMinutes(2))
	$copy = @{ GIT_INDEX_FILE = "$sandbox/filter.index"; FASTGIT_BYPASS = '1' }
	[IO.File]::Copy($index, $copy.GIT_INDEX_FILE)
	$debug = 'ls-files', '--debug', '--', 'z.txt'
	$prior = Invoke-Native $debug
	$staged = Invoke-Native $stage
	$null = Get-HotReadStats {
		Assert-ProgramEqual (Invoke-Program $client $read) $dirty 'filter read without private config'
		Get-Stats
	}
	$branch = $read + '--branch'
	Assert-ProgramEqual (Invoke-Program $client $branch) (Invoke-Native $branch) 'filter with headers'
	$locks = @{ GIT_OPTIONAL_LOCKS = 'false' }
	Assert-ProgramEqual (Invoke-Program $client $all -Environment $locks) $clean 'literal lock setting'
	$command = 'update-index', '--refresh'
	$expected = Invoke-Program $Git $command -Environment $copy -ExpectedExit 1
	$before = Get-IndexState
	$refresh = Invoke-Program $client $command -ExpectedExit 1
	Assert-ProgramEqual $refresh $expected 'custom filter refresh'
	if ($utf8.GetString($refresh.Stdout).TrimEnd() -cne 'z.txt: needs update' -or
		(Get-IndexState) -ceq $before -or [IO.File]::Exists("$index.lock") -or
		![Linq.Enumerable]::SequenceEqual([IO.File]::ReadAllBytes($index),
			[IO.File]::ReadAllBytes($copy.GIT_INDEX_FILE))) {
		throw 'Expected Git to refresh with the original filter environment'
	}
	$entries = 'ls-files', '--debug'
	Assert-ProgramEqual (Invoke-Native $entries) (Invoke-Program $Git $entries -Environment $copy) 'filter stat'
	Assert-ProgramEqual (Invoke-Native $debug) $prior 'dirty entry after refresh'
	Assert-ProgramEqual (Invoke-Native $stage) $staged 'filter staged objects'
	Assert-ProgramEqual (Invoke-Native $read) $dirty 'edit after refresh'
}

function Test-ReplacedAliases {
	$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($sandbox))
	if ($drive.DriveFormat -notin 'NTFS', 'ReFS') { return }
	# Keep late closes from repository setup outside the watched trees.
	$repo = $seed = "$sandbox/alias-seed"
	[void][IO.Directory]::CreateDirectory("$sandbox/outside")
	foreach ($dir in 'A', 'B') {
		[void][IO.Directory]::CreateDirectory("$seed/$dir")
		[IO.File]::WriteAllText("$seed/$dir/anchor", 'base')
		[IO.File]::SetLastWriteTimeUtc("$seed/$dir/anchor", $oldTime)
	}
	[IO.File]::WriteAllText("$seed/A/file", 'base')
	[IO.File]::SetLastWriteTimeUtc("$seed/A/file", $oldTime)
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	$null = Invoke-Native @('add', '--', 'A', 'B')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')

	foreach ($action in 'delete', 'move-existing', 'move-new', 'external') {
		$changed = '^1 \.M [^\0]+ A/anchor\x00' + '1 \.M [^\0]+ A/file\0'
		$repo = "$sandbox/alias-$action"
		Copy-Item -LiteralPath $seed -Destination $repo -Recurse -Force
		$index = "$repo/.git/index"
		$null = Invoke-Native @('update-index', '--refresh')
		$state = Get-IndexState
		$alias = if ($action -eq 'external') { "$sandbox/outside/external" } else { "$repo/B/alias" }
		$target = "$repo/A/file"
		$initial = '\A\z'
		# Moving a pre-existing alias can leave no link change in
		# the journal between the warm read and the replacement.
		if ($action -ne 'move-new') {
			$null = New-Item -ItemType HardLink -Path $alias -Target $target
			if ($action -ne 'external') { $initial = '^\? B/alias\0$' }
		}
		$before = Get-HotReadStats {
			Assert-Query "before alias $action" $all $initial -State $state
			Get-Stats
		}

		# The sibling edit can be the only notification under A.
		# Do not probe either name before the first FastGit read.
		if ($action -eq 'move-new') {
			$null = New-Item -ItemType HardLink -Path $alias -Target $target
		}
		[IO.File]::AppendAllText($alias, ' written via alias')
		if ($action -ne 'external') {
			if ($action -eq 'delete') { [IO.File]::Delete($alias) }
			else { [IO.File]::Move($alias, "$sandbox/outside/$action") }
			[IO.File]::WriteAllText($alias, 'base')
			$changed += '\? B/alias\0'
		}
		[IO.File]::AppendAllText("$repo/A/anchor", ' edit')
		Assert-Query "alias $action" $all ($changed + '$') -State $state
		$after = Get-Stats
		if (!$after.running -or !$after.watching -or $after.pid -ne $before.pid -or
			$after.trackedHits + $after.trackedMisses -le
				$before.trackedHits + $before.trackedMisses -or
			($before.journal -and !$before.cleanEntries)) {
			throw "Alias $action bypassed or restarted PID $($before.pid)"
		}
		Assert-Query "listing after alias $action" $stage ' 0\tA/file\0' -State $state
	}

	# diff-files can seed clean positions without a status command.
	# A subsequent add must not certify the new multi-link entry.
	$external = "$sandbox/outside/late"
	[IO.File]::WriteAllText($external, 'base')
	[IO.File]::SetLastWriteTimeUtc($external, $oldTime)
	$repo = "$sandbox/alias-late"
	Copy-Item -LiteralPath $seed -Destination $repo -Recurse -Force
	$index = "$repo/.git/index"
	$null = New-Item -ItemType HardLink -Path "$repo/A/late" -Target $external
	# diff-files reports stale stat entries in a copied index even
	# when the bytes are identical. Start from the copied files' stats.
	$null = Invoke-Native @('update-index', '--refresh')
	$names = 'diff-files', '--name-only', '-z', '--'
	foreach ($phase in 'before', 'after') {
		if ($phase -eq 'after') { $null = Invoke-Native @('add', '--', 'A/late') }
		$state = Get-IndexState
		$hot = Get-HotReadStats {
			Assert-Query "$phase adding the alias" $names '^$' -State $state
			Get-Stats
		}
		if ($hot.journal -and ($hot.cleanEntries -ne 3 -or !$hot.trackedHits)) {
			throw "Unexpected clean entries $phase adding the multi-link file"
		}
	}
	[IO.File]::AppendAllText($external, ' edit')
	Assert-Query 'edit after adding the alias' $names '^A/late\0$' -State $state
}

function Test-GitAlias(
	[string]$Path, [byte[]]$Replacement, [string[]]$Query,
	[string]$Initial, [string]$Changed
) {
	$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($repo))
	if ($drive.DriveFormat -notin 'NTFS', 'ReFS') { return }
	$alias = "$repo/.git/editor-state"
	$original = [IO.File]::ReadAllBytes($Path)
	$mtime = [IO.File]::GetLastWriteTimeUtc($Path)
	if ($Replacement.Length -ne $original.Length) {
		throw "Alias edit would change the size of $Path"
	}
	# Warm a real single-link index before introducing its second name.
	# For worktree files, retain a pre-existing alias across the cold read.
	$isIndex = $Path -ceq $index
	if (!$isIndex) { $null = New-Item -ItemType HardLink -Path $alias -Target $Path }
	try {
		$null = Invoke-Program $client @('fastgit', 'cache', 'invalidate')
		$hot = Get-HotReadStats {
			Assert-Query "before alias edit of $Path" $Query $Initial
			Get-Stats
		}
		if ($isIndex) {
			$null = New-Item -ItemType HardLink -Path $alias -Target $Path
			Assert-Query 'linked index before edit' $Query $Initial
		}
		[IO.File]::WriteAllBytes($alias, $Replacement)
		[IO.File]::SetLastWriteTimeUtc($alias, $mtime)
		Assert-Query "alias edit of $Path" $Query $Changed
		if ($isIndex) {
			Assert-Query 'lookup after linked index write' @('rev-parse', '--verify', ':tracked.txt')
			$after = Get-Stats
			if ($after.indexHits -ne $hot.indexHits -or $after.indexMisses -ne $hot.indexMisses) {
				throw 'An index with multiple hard links entered the cache'
			}
		}
	} finally {
		[IO.File]::Delete($alias)
		[IO.File]::WriteAllBytes($Path, $original)
		[IO.File]::SetLastWriteTimeUtc($Path, $mtime)
	}
}

function Test-LinkedInputs([string]$Repo, [string]$Common) {
	$Common = $Common.Replace('\', '/')
	$private = "$Common/worktrees/linked"
	$index = "$private/index"
	$exclude = "$Common/tools/excludes"
	$include = "$private/tools/options"
	$order = "$private/tools/order"
	foreach ($dir in $Common, $private) {
		[void][IO.Directory]::CreateDirectory("$dir/tools")
	}
	[IO.File]::WriteAllText($exclude, "loose-a`n")
	[IO.File]::WriteAllText($include, "[status]`nshowUntrackedFiles = all`n")
	[IO.File]::WriteAllText($order, "stable/3.txt`nstable/2.txt`n")
	[IO.File]::AppendAllText("$Common/config",
		"[core]`nexcludesFile = `"$exclude`"`n" +
		"[include]`npath = `"$include`"`n" +
		"[diff]`norderFile = `"$order`"`n")
	[IO.File]::SetLastWriteTimeUtc("$repo/stable/1.txt", $oldTime)
	$null = Invoke-Native @('update-index', '--refresh')

	# Leave the input's size and timestamps unchanged.
	function Update-Rule([string]$Path, [string]$Text) {
		$file = [IO.FileInfo]::new($Path)
		$mtime = $file.LastWriteTimeUtc
		if ($file.Length -ne [Text.Encoding]::UTF8.GetByteCount($Text)) {
			throw "Rule size changed for $Path"
		}
		[IO.File]::WriteAllText($Path, $Text)
		[IO.File]::SetLastWriteTimeUtc($Path, $mtime)
	}

	[IO.File]::WriteAllText("$repo/loose-a", 'a')
	[IO.File]::WriteAllText("$repo/loose-b", 'b')
	$null = Get-HotReadStats {
		Assert-Query 'linked rules' $status '^\? loose-b\0$'
		Get-Stats
	}
	Update-Rule $exclude "loose-b`n"
	$null = Get-HotReadStats {
		Assert-Query 'common excludes' $status '^\? loose-a\0$'
		Get-Stats
	}
	# No directory notification covers a rule outside both worktrees.
	$external = "$sandbox/excludes".Replace('\', '/')
	[IO.File]::Copy($exclude, $external)
	$null = Invoke-Native @('config', 'core.excludesFile', $external)
	$null = Get-HotReadStats {
		Assert-Query 'external excludes' $status '^\? loose-a\0$'
		Get-Stats
	}
	Update-Rule $external "loose-a`n"
	Assert-Query 'external rule edit' $status '^\? loose-b\0$'
	Update-Rule $include "[status]`nshowUntrackedFiles =  no`n"
	Assert-Query 'private include' $status '^$'

	foreach ($i in 2, 3) {
		[IO.File]::WriteAllText("$repo/stable/$i.txt", "changed $i`n")
	}
	$diff = 'diff', '--name-only', '-z', '--', 'stable/'
	$null = Get-HotReadStats {
		Assert-Query 'linked order' $diff '^stable/3\.txt\0stable/2\.txt\0$'
		Get-Stats
	}
	Update-Rule $order "stable/2.txt`nstable/3.txt`n"
	Assert-Query 'private order' $diff '^stable/2\.txt\0stable/3\.txt\0$'

	$external = "$sandbox/order".Replace('\', '/')
	[IO.File]::Copy($order, $external)
	$null = Invoke-Native @('config', 'diff.orderFile', $external)
	$null = Get-HotReadStats {
		Assert-Query 'external order' $diff '^stable/2\.txt\0stable/3\.txt\0$'
		Get-Stats
	}
	$prior = Get-Item -LiteralPath $external | Select-Object Length, CreationTimeUtc, LastWriteTimeUtc
	[IO.File]::WriteAllText("$external.new", "stable/3.txt`nstable/2.txt`n")
	[IO.File]::Move("$external.new", $external, $true)
	[IO.File]::SetCreationTimeUtc($external, $prior.CreationTimeUtc)
	[IO.File]::SetLastWriteTimeUtc($external, $prior.LastWriteTimeUtc)
	$current = Get-Item -LiteralPath $external
	if ($current.Length -ne $prior.Length -or $current.CreationTimeUtc -ne $prior.CreationTimeUtc -or
		$current.LastWriteTimeUtc -ne $prior.LastWriteTimeUtc) {
		throw 'External order replacement changed the file stamp'
	}
	Assert-Query 'external order replacement' $diff '^stable/3\.txt\0stable/2\.txt\0$'
}

$sandbox = New-TestSandbox
$repo = "$sandbox/index changes"
$linked = "$sandbox/linked"
$index = "$repo/.git/index"
$tracked = "$repo/tracked.txt"
try {
	[void][IO.Directory]::CreateDirectory("$repo/stable")
	$version = Invoke-Program $client @('--version')
	$reference = Invoke-Native @('--version')
	$utf8 = [Text.Encoding]::UTF8
	$current = $utf8.GetString($version.Stdout).Trim()
	$native = $utf8.GetString($reference.Stdout).Trim()
	$suffix = ' \(FastGit [^)]+\)$'
	if (($current -replace $suffix) -cne ($native -replace $suffix)) {
		throw "Expected matching Git versions: $current vs $native"
	}
	$null = Invoke-Native @('init', '-q', '-b', 'main',
		'--object-format=sha1')
	[IO.File]::AppendAllText("$repo/.git/config",
		"[user]`nname = Test`nemail = test@example.invalid`n" +
		"[core]`nautocrlf = false`n")
	$null = Invoke-Native @('config', 'core.ignorecase', 'true')
	$null = Invoke-Native @('config', 'core.symlinks', 'false')
	[IO.File]::WriteAllText($tracked, "base`n")
	[IO.File]::WriteAllText("$repo/old.txt", "rename me`n")
	foreach ($i in 1..24) {
		[IO.File]::WriteAllText("$repo/stable/$i.txt", "fixed $i`n")
		[IO.File]::SetLastWriteTimeUtc("$repo/stable/$i.txt", $oldTime)
	}
	$null = Invoke-Native @('add', '-A')
	# Keep a tracked symlink across ordinary writes and ref changes.
	# Git can store its target as text without Windows symlink privileges.
	$link = "$repo/stable-link"
	[IO.File]::WriteAllText($link, 'stable')
	$blob = Invoke-Native @('hash-object', '-w', '--', 'stable-link')
	$oid = $utf8.GetString($blob.Stdout).Trim()
	$null = Invoke-Native @('update-index', '--add', '--cacheinfo',
		"120000,$oid,stable-link")
	$null = Invoke-Native @('commit', '-qm', 'base')
	$null = Invoke-Native @('branch', 'old')
	Assert-Query 'baseline listing' $stage
	$before = Get-Stats -Wait
	if ($before.rebuildsCompleted -ne 1 -or $before.indexEntries -ne 27 -or
		$before.cleanEntries -or $before.directoryViews -or $before.trackedMisses -or $before.directoryMisses) {
		throw "A cold stage listing must seed only the index. $before"
	}
	[IO.File]::WriteAllText($tracked, "listed only`n")
	$null = Invoke-Program $client @('add', '--', 'tracked.txt')
	Assert-Query 'index-only update' $stage -Before $before -IndexChanged
	$listed = Get-Stats
	if ($listed.indexEntries -ne 27 -or $listed.trackedHits -or $listed.trackedMisses -or
		$listed.directoryHits -or $listed.directoryMisses -or $listed.cleanEntries -or
		$listed.directoryViews) {
		throw 'An index-only update queried or populated worktree data'
	}
	$null = Invoke-Native @('checkout', 'HEAD', '--', 'tracked.txt')
	Assert-Query 'baseline' $all '^$'
	$null = Get-Stats -Wait
	Assert-Query 'restored listing' $stage -AfterStatus
	$before = Get-Stats
	$null = Invoke-Native @('update-ref',
		'refs/prefetch/remotes/origin/main', 'HEAD')
	Assert-Query 'prefetch with a tracked symlink' $all '^$' $before -RefOnly

	# No intervening status between publishing the index and editing again.
	$before = Get-Stats
	[IO.File]::WriteAllText($tracked, "staged`n")
	$null = Invoke-Program $client @('add', '--', 'tracked.txt')
	[IO.File]::WriteAllText($tracked, "worktree edit`n")
	Assert-Query 'add then edit' $all '^1 MM ' $before -IndexChanged
	Assert-Query 'new staged object' $stage -AfterStatus
	$before = Get-Stats
	$null = Invoke-Program $client @('commit', '-qm', 'staged')
	Assert-Query 'commit' $all '^1 \.M ' $before
	$null = Invoke-Program $client @('commit', '-qm', 'one', '--',
		'tracked.txt')
	Assert-Query 'path commit' $all '^$'
	Assert-Query 'path commit listing' $stage -AfterStatus
	$before = Get-Stats
	$null = Invoke-Program $client @('checkout', '-q', 'old')
	Assert-Query 'checkout' $all '^$' $before -IndexChanged
	Assert-Query 'checkout listing' $stage -AfterStatus
	$null = Invoke-Program $client @('merge', '-q', '--ff-only', 'main')
	Assert-Query 'fast-forward' $all '^$'
	Assert-Query 'fast-forward listing' $stage -AfterStatus

	# The working tree and index stay put while the checked-out ref moves.
	$state = Get-IndexState
	$before = Get-Stats
	$null = Invoke-Native @('update-ref', 'HEAD', 'main^')
	if ($state -cne (Get-IndexState)) { throw 'update-ref changed index' }
	Assert-Query 'external HEAD change' $all '^1 M\. ' $before -RefOnly
	$before = Get-Stats
	$null = Invoke-Native @('update-ref', 'HEAD', 'main')
	Assert-Query 'restore HEAD' $all '^$' $before -RefOnly

	# Reflog expiry can change the detached HEAD description without
	# changing the ref, index or any working tree file.
	$null = Invoke-Native @('tag', 'detached-tip')
	$null = Invoke-Native @('switch', '-q', '--detach', 'detached-tip')
	$plain = 'status', '--long', '-uall'
	Assert-Query 'detached records' $all '^$'
	$before = Get-HotReadStats {
		Assert-Query 'detached status' $plain '^HEAD detached at detached-tip'
		Get-Stats
	}
	$null = Invoke-Native @('reflog', 'expire', '--expire=all', 'HEAD')
	Assert-Query 'expired HEAD log' $plain '^Not currently on any branch' $before -RefOnly
	$null = Invoke-Native @('switch', '-q', 'old')
	Assert-Query 'back on branch' $all '^$'

	# Target text, mode and directory replacements must all follow Git.
	[IO.File]::WriteAllText($link, 'absent')
	[IO.File]::SetLastWriteTimeUtc($link, [DateTime]::UnixEpoch.AddYears(49))
	Assert-Query 'changed link target' $all '^1 \.M .* stable-link\0$'
	$before = Get-Stats
	$null = Invoke-Native @('add', '--', 'stable-link')
	Assert-Query 'staged link target' $all '^1 M\. .* stable-link\0$' $before -IndexChanged
	Assert-Query 'link mode' $stage '120000 [a-f0-9]{40} 0\tstable-link\0'
	[IO.File]::Delete($link)
	Assert-Query 'missing link' $all '^1 MD .* stable-link\0$'
	[void][IO.Directory]::CreateDirectory($link)
	[IO.File]::WriteAllText("$link/inside", 'replacement')
	Assert-Query 'link replaced by directory' $all '\? stable-link/inside\0'
	[IO.File]::Delete("$link/inside")
	[IO.Directory]::Delete($link)
	$null = Invoke-Native @('checkout', 'HEAD', '--', 'stable-link')
	Assert-Query 'restored link' $all '^$'

	# Equal-length index files, zero checksums and no worktree events.
	foreach ($rev in 'main^', 'main') {
		$before = Get-Stats
		$blob = Invoke-Native @('rev-parse', "${rev}:tracked.txt")
		$oid = $utf8.GetString($blob.Stdout).Trim()
		$null = Invoke-Native @('-c', 'index.skipHash=true',
			'update-index', '--cacheinfo',
			"100644,$oid,tracked.txt")
		$data = [IO.File]::ReadAllBytes($index)
		if ($data[-20..-1] -ne 0) { throw 'Expected a zero checksum' }
		if ($rev -eq 'main^') {
			$stagedIndex = $data
			$stagedOid = $oid
			Assert-Query 'external skipHash stage' $all '^1 MM ' $before -IndexChanged
		} else {
			if ($data.Length -ne $stagedIndex.Length) {
				throw 'skipHash index size changed'
			}
			Assert-Query 'external skipHash restore' $all '^$' $before -IndexChanged
		}
		$seeded = Get-Stats
		Assert-Query 'skipHash index lookup' @('rev-parse', '--verify', ':tracked.txt') "^$oid\n$"
		if ((Get-Stats).indexHits -ne $seeded.indexHits + 1) {
			throw "The status did not seed a lookup of $rev"
		}
	}
	Test-GitAlias $index $stagedIndex $stage "$oid 0\ttracked\.txt\0" `
		"$stagedOid 0\ttracked\.txt\0"
	$null = Invoke-Native @('mv', 'old.txt', 'new name.txt')
	$rename = '^2 R\. .* R100 new name\.txt\0old\.txt\0$'
	Assert-Query 'staged rename' $all $rename
	$null = Invoke-Native @('mv', 'new name.txt', 'old.txt')
	Assert-Query 'undo rename' $all '^$'

	# The file has the old stat but new content. Moving only the index
	# timestamp into its racy window must cause a content check.
	$null = Invoke-Native @('config', 'core.trustctime', 'false')
	$race = "$repo/old.txt"
	$original = [IO.File]::ReadAllBytes($race)
	$when = [DateTime]::UnixEpoch.AddYears(52)
	[IO.File]::SetLastWriteTimeUtc($race, $when)
	$null = Invoke-Native @('update-index', '--refresh')
	[IO.File]::WriteAllText($race, ('x' * $original.Length))
	[IO.File]::SetLastWriteTimeUtc($race, $when)
	Assert-Query 'same stat' $all '^$'
	[IO.File]::SetLastWriteTimeUtc($index, $when)
	Assert-Query 'index timestamp only' $all '^1 \.M .* old\.txt\0$'
	# Keep Git's content check active, but skip the tree scan that
	# could otherwise identify the tracked file by its USN file ID.
	$edited = [IO.File]::ReadAllBytes($race)
	[IO.File]::WriteAllBytes($race, $original)
	[IO.File]::SetLastWriteTimeUtc($race, $when)
	Test-GitAlias $race $edited ($status + '-uno') '^$' '^1 \.M .* old\.txt\0$'
	$null = Invoke-Native @('update-index', '--refresh')
	$null = Invoke-Native @('config', '--unset', 'core.trustctime')
	Assert-Query 'restore racy path' $all '^$'

	# Only the index changes. The on-disk spelling stays Foo.txt.
	[IO.File]::WriteAllText("$repo/Foo.txt", 'case')
	$blob = Invoke-Native @('hash-object', '-w', '--', 'Foo.txt')
	$oid = $utf8.GetString($blob.Stdout).Trim()
	Assert-Query 'untracked case' $all '^\? Foo\.txt\0$'
	$null = Invoke-Native @('update-index', '--add', '--cacheinfo',
		"100644,$oid,foo.txt")
	Assert-Query 'track alias' $all '^1 A\. .* foo\.txt\0$'
	$null = Invoke-Native @('update-index', '--force-remove', '--',
		'foo.txt')
	Assert-Query 'untrack alias' $all '^\? Foo\.txt\0$'
	[IO.File]::Delete("$repo/Foo.txt")

	# The first and last tracked path change how normal folds the parent.
	[void][IO.Directory]::CreateDirectory("$repo/loose/nested")
	$file = 'loose/nested/first.txt'
	[IO.File]::WriteAllText("$repo/$file", 'first')
	[IO.File]::WriteAllText("$repo/loose/other.txt", 'other')
	Assert-Query 'all loose' $all '\? loose/nested/first\.txt\0'
	Assert-Query 'folded' $normal '^\? loose/\0$'
	$null = Invoke-Native @('add', '--', $file)
	Assert-Query 'first tracked' $normal '\? loose/other\.txt\0$'
	Assert-Query 'first tracked all' $all '^1 A\. '
	$null = Invoke-Native @('rm', '-q', '--cached', '--', $file)
	Assert-Query 'last removed all' $all '\? loose/nested/first\.txt\0'
	Assert-Query 'folded again' $normal '^\? loose/\0$'

	# Switch to an equal tree where includeIf hides the same loose files.
	[IO.File]::WriteAllText("$repo/.git/quiet.config",
		"[status]`nshowUntrackedFiles = no`n")
	$null = Invoke-Native @('config', 'includeIf.onbranch:quiet.path',
		'quiet.config')
	Assert-Query 'before include' $status '^\? loose/\0$'
	$null = Invoke-Program $client @('switch', '-qc', 'quiet')
	Assert-Query 'onbranch include' $status '^$'
	[IO.File]::WriteAllText($tracked, "quiet branch`n")
	$null = Invoke-Native @('commit', '-qam', 'quiet')
	$null = Invoke-Program $client @('switch', '-q', 'main')
	Assert-Query 'after include' $status '^\? loose/\0$'
	[IO.File]::WriteAllText($tracked, "main branch`n")
	$null = Invoke-Native @('commit', '-qam', 'main')
	Assert-Query 'before conflict' $all '^\? '
	$null = Invoke-Program $client @('merge', '--no-edit', 'quiet') `
		-ExpectedExit 1
	Assert-Query 'conflict' $all '^u UU '
	Assert-Query 'unmerged stages' $stage
	$null = Invoke-Native @('merge', '--abort')
	Assert-Query 'abort merge' $all '^\? '

	$null = Invoke-Native @('config', '--unset',
		'includeIf.onbranch:quiet.path')

	# A ref-only update must retain the submodule dirt visible to -uall.
	$null = Invoke-Native @('init', '-q', '-b', 'main',
		'--object-format=sha1', 'sub')
	$null = Invoke-Native @('-C', 'sub', '-c', 'user.name=Test',
		'-c', 'user.email=test@example.invalid',
		'commit', '-qm', 'base', '--allow-empty')
	$head = Invoke-Native @('-C', 'sub', 'rev-parse', 'HEAD')
	$commit = $utf8.GetString($head.Stdout).Trim()
	$null = Invoke-Native @('update-index', '--add', '--cacheinfo',
		"160000,$commit,sub")
	$null = Invoke-Native @('add', '--', 'loose')
	$null = Invoke-Native @('commit', '-qm', 'gitlink')
	Assert-Query 'clean gitlink' $all '^$'
	[IO.File]::WriteAllText("$repo/sub/extra.txt", 'extra')
	$dirty = '^1 \.M S\.\.U .* sub\0$'
	Assert-Query 'untracked in submodule' $all $dirty
	$null = Invoke-Native @('branch', 'another')
	Assert-Query 'new ref with dirty submodule' $all $dirty

	$null = Invoke-Native @('worktree', 'add', '-q', '--detach', $linked,
		'detached-tip')
	Test-LinkedInputs $linked "$repo/.git"
	Test-ReplacedAliases
	Test-FsCache
	Write-Host 'Index change tests passed.'
} finally {
	Remove-TestSandbox @("$repo/sub", $repo, $linked, "$sandbox/fscache",
		"$sandbox/alias-delete", "$sandbox/alias-move-existing",
		"$sandbox/alias-move-new", "$sandbox/alias-external", "$sandbox/alias-late")
}
