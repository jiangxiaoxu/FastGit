#requires -Version 7.2
using namespace System.IO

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
$scan = '-c', 'core.fsmonitor=false', '-c', 'core.fscache=false',
	'-c', 'core.untrackedCache=false'
$status = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
$stage = 'ls-files', '-s', '-z'

function Get-DiskText([string[]]$Command, [hashtable]$Environment = @{}) {
	$result = Invoke-Program $git ($scan + $Command) `
		-Environment ($bypass + $Environment)
	$utf8.GetString($result.Stdout).TrimEnd("`n")
}

function Assert-Read([string[]]$Command, [hashtable]$Environment = @{}) {
	$got = Invoke-Program $git $Command -Environment $Environment
	$want = Invoke-Program $git ($scan + $Command) `
		-Environment ($bypass + $Environment)
	Assert-ProgramEqual $got $want "$Command"
}

function Assert-HotView {
	$null = Get-HotReadStats {
		Assert-Read $status
		Get-Stats
	}
	Assert-Read $stage
}

function Assert-BusyWriter {
	# Hold the foreground status inside its filter. Other clients must
	# still reach the daemon and the writer must not replay the read.
	$filter = @'
if test "$GIT_OPTIONAL_LOCKS" = 0 && test -f .git/hold-read
then
	printf x >>.git/reading
	i=0
	while test -f .git/hold-read; do
		i=$((i + 1))
		test "$i" -lt 200 || exit 1
		sleep 0.1
	done
fi
cat
'@
	[File]::WriteAllText("$repo/.git/filter", $filter.Replace("`r", ''))
	[File]::WriteAllText("$repo/.git/info/attributes",
		"entry filter=hold`n")
	$null = Get-DiskText @('config', 'filter.hold.clean', 'sh .git/filter')
	$null = Get-DiskText @('config', 'filter.hold.required', 'true')
	Assert-HotView
	$before = Get-Stats
	[File]::WriteAllText("$repo/entry", 'later')
	[File]::SetLastWriteTimeUtc("$repo/entry", [DateTime]::UnixEpoch)
	# The blocked status has already read the index. Compare it with
	# that version, then check the next status against the new index.
	$want = Invoke-Program $git ($scan + $status) -Environment $bypass
	if (!$utf8.GetString($want.Stdout).Contains("? loose`0")) {
		throw 'Expected loose to be untracked before the concurrent add'
	}
	[File]::WriteAllText("$repo/.git/hold-read", '')
	$actual = Invoke-Program $git $status -OnStarted {
		param($reader)
		try {
			$timer = [Diagnostics.Stopwatch]::StartNew()
			while (![File]::Exists("$repo/.git/reading")) {
				if ($reader.WaitForExit(10) -or
					$timer.ElapsedMilliseconds -gt 5000) {
					throw 'No read in the filter'
				}
			}
			# A single-object lookup cannot wait for this blocked filter.
			$blob = 'cat-file', '-p', ':entry'
			$expected = Invoke-Program $git $blob -Environment $bypass
			$actual = Invoke-Program $git $blob -TimeoutMs 3000
			Assert-ProgramEqual $actual $expected 'index lookup during a busy read'
			$add = 'add', '--', 'loose'
			$null = Invoke-Program $git $add -TimeoutMs 5000
		} finally {
			[File]::Delete("$repo/.git/hold-read")
		}
	}
	Assert-ProgramEqual $actual $want 'status concurrent with add'
	$after = Get-Stats
	if (!$after.running -or $after.pid -ne $before.pid -or
		$after.writerChecks -ne $before.writerChecks + 1 -or
		$after.indexHits -le $before.indexHits -or
		[File]::ReadAllText("$repo/.git/reading") -cne 'x' -or
		(Get-DiskText @('cat-file', 'blob', ':loose')) -cne 'main') {
		throw 'Expected one filter call and independent lookup and writer checks'
	}
	Assert-HotView
}

function Invoke-Writer(
	[string[]]$Command, [string]$Directory = $repo,
	[hashtable]$Environment = @{}
) {
	$before = Get-Stats
	$result = Invoke-Program $git $Command $Directory $Environment
	$after = Get-Stats
	if (!$after.running -or $after.pid -ne $before.pid -or
		$after.writerChecks -le $before.writerChecks) {
		throw "No writer check for $Command in $Directory"
	}
	if ($result.Stdout.Length -or $result.Stderr.Length) {
		throw "Unexpected output from $Command"
	}
	Assert-HotView
}

function Assert-Commit(
	[string]$Author, [string]$Committer, [string]$Subject,
	[string]$Entry, [string]$Calls
) {
	$format = '--format=%an <%ae>|%cn <%ce>|%s'
	$log = Get-DiskText @('log', '-1', $format)
	if ($log -cne "$Author|$Committer|$Subject" -or
		(Get-DiskText @('cat-file', 'blob', 'HEAD:entry')) -cne
			$Entry -or
		(Get-DiskText @('cat-file', 'blob', 'HEAD:sub/entry')) -cne
			'new sub' -or
		[File]::ReadAllText("$repo/.git/calls") -cne $Calls) {
		throw "Unexpected commit or pre-commit calls for $log"
	}
}

function Assert-NativeRoutes {
	$index = "$repo/.git/index"
	$original = [File]::ReadAllBytes($index)
	$copy = @{ GIT_INDEX_FILE = "$sandbox/other.index" }
	[File]::Copy($index, $copy.GIT_INDEX_FILE)
	$admin = Get-DiskText @('-C', $linked, 'rev-parse',
		'--absolute-git-dir')
	$redirect = @{ GIT_DIR = $admin; GIT_WORK_TREE = $linked }
	$ignore = "$sandbox/ignore"
	[File]::WriteAllText($ignore, "/loose`n")
	$before = Get-Stats
	Assert-Read @('-C', 'sub', '--no-optional-locks', 'status', '--porcelain=v2')
	Assert-Read (@('-C', 'sub') + $status + @('--', 'entry'))
	Assert-Read (@('-C', 'sub') + $stage)
	Assert-Read (@('-c', "core.excludesFile=$ignore") + $status)
	if ((Get-Stats).writerChecks -ne $before.writerChecks) {
		throw 'Native status overrides requested writer hints'
	}
	$before = Get-Stats
	Assert-Read (@("--work-tree=$linked") + $status)
	Assert-Read $stage @{ GIT_COMMON_DIR = "$repo/.git" }

	# Stage the same path with different bytes in two alternate indexes.
	foreach ($envMap in $copy, $redirect) {
		$add = 'add', '--', 'loose'
		$null = Invoke-Program $git $add -Environment $envMap
		$blob = Get-DiskText @('cat-file', 'blob', ':loose') $envMap
		$want = if ($envMap -eq $copy) { 'main' } else { 'linked' }
		if ($blob -cne $want) { throw "Expected $want, got $blob" }
		Assert-Read $status $envMap
		Assert-Read $stage $envMap
	}
	$after = Get-Stats
	foreach ($key in 'pid', 'hits', 'misses', 'writerChecks') {
		if ($after.$key -ne $before.$key) {
			throw "Redirected command changed the root $key"
		}
	}
	if ((Get-Stats $linked).running -or
		![Linq.Enumerable]::SequenceEqual($original,
			[File]::ReadAllBytes($index))) {
		throw 'Unexpected linked daemon or main index change'
	}
	Assert-HotView
}

function Assert-SubdirectoryReads {
	foreach ($options in @('--porcelain'), @('--porcelain=2', '-z', '-uall'), @('-sz')) {
		$query = @('-C', 'sub', '--no-optional-locks', 'status') + $options
		$null = Get-HotReadStats {
			Assert-Read $query
			Get-Stats
		}
	}
	if ((Get-Stats "$repo/sub").running) { throw 'Started a subdirectory daemon' }
}

function Assert-DashedReadRoute {
	$gitImage = "$Root/ucrt64/libexec/git-core/git.exe"
	# A dashed builtin cannot take global options. Match the read-only
	# status above so an optional refresh cannot invalidate the listing.
	$readOnly = @{ GIT_OPTIONAL_LOCKS = '0' }
	foreach ($command in ($status | Select-Object -Skip 1), $stage) {
		$name = $command[0]
		$options = $command[1..($command.Length - 1)]
		$dashed = "$Root/ucrt64/libexec/git-core/git-$name.exe"
		$created = $false
		if (![File]::Exists($dashed)) {
			$null = New-Item -ItemType HardLink -Path $dashed -Target $gitImage
			$created = $true
		}
		try {
			$expected = Invoke-Program $git ($scan + $command) `
				-Environment ($bypass + $readOnly)
			$null = Get-HotReadStats {
				$actual = Invoke-Program $dashed $options -Environment $readOnly
				Assert-ProgramEqual $actual $expected "git-$name.exe"
				Get-Stats
			}
			$null = Get-HotReadStats {
				$actual = Invoke-Program $git (@("$name.exe") + $options) `
					-Environment $readOnly
				Assert-ProgramEqual $actual $expected "git $name.exe"
				Get-Stats
			}
		} finally {
			if ($created -and [File]::Exists($dashed)) { [File]::Delete($dashed) }
		}
	}
}

function Assert-AliasRoutes {
	$readOnly = @{ GIT_OPTIONAL_LOCKS = '0' }
	$null = Get-DiskText @('config', 'alias.view', 'status --porcelain=v2 -z -uall')
	$null = Get-DiskText @('config', 'alias.deep', 'view')
	$null = Get-DiskText @('config', 'alias.entries', 'ls-files -s -z')
	$null = Get-DiskText @('config', 'alias.info', 'fastgit stats --full --json')
	$null = Get-DiskText @('config', 'alias.shell-view',
		'!printf x >>.git/shell-calls && git status --porcelain=v2 -z -uall')
	$warm = Get-HotReadStats {
		Assert-Read @('deep') $readOnly
		Get-Stats
	}
	foreach ($command in $status, @('view'), @('entries'), $stage) {
		$warm = Get-HotReadStats {
			Assert-Read $command $readOnly
			Get-Stats
		}
	}
	$stats = Invoke-Program $git @('info')
	if (($utf8.GetString($stats.Stdout) | ConvertFrom-Json).pid -ne $warm.pid) {
		throw 'Management alias selected a different service'
	}
	# Git executes the shell once for each side of the comparison.
	Assert-Read @('shell-view') $readOnly
	if ([File]::ReadAllText("$repo/.git/shell-calls") -cne 'xx') {
		throw 'Unexpected number of shell alias executions'
	}
	$null = Get-HotReadStats {
		Assert-Read $status @{ GIT_EXEC_PATH = "$Root/ucrt64/libexec/git-core" }
		Get-Stats
	}
	$null = Get-HotReadStats {
		Assert-Read @('-c', 'alias.local=status -sb', 'local') $readOnly
		Get-Stats
	}
	$loop = '-c', 'alias.fgloop=fastgit', '-c', 'alias.fastgit=fgloop', 'fgloop'
	$original = Invoke-Program $git $loop -Environment $bypass -ExpectedExit 128
	$result = Invoke-Program $git $loop -ExpectedExit 128 -TimeoutMs 3000
	Assert-ProgramEqual $result $original 'disabled management alias loop'
	$after = Get-Stats
	if ($after.pid -ne $warm.pid -or $after.writerChecks -ne $warm.writerChecks) {
		throw 'An alias read changed the service or requested writer hints'
	}
}

$sandbox = New-TestSandbox
$repo = "$sandbox/writer routes"
$linked = "$sandbox/linked tree"
try {
	[void][Directory]::CreateDirectory("$repo/sub")
	$null = Get-DiskText @('init', '-q', '-b', 'main')
	$null = Get-DiskText @('config', 'user.name', 'Local')
	$null = Get-DiskText @('config', 'user.email', 'a@test.invalid')
	$null = Get-DiskText @('config', 'core.autocrlf', 'false')
	[File]::WriteAllText("$repo/entry", 'root')
	[File]::WriteAllText("$repo/sub/entry", 'sub')
	$old = [DateTime]::UtcNow.AddHours(-1)
	[File]::WriteAllText("$repo/stable", 'stable')
	[File]::SetLastWriteTimeUtc("$repo/stable", $old)
	$null = Get-DiskText @('add', '--', 'entry', 'sub/entry', 'stable')
	$null = Get-DiskText @('commit', '-qm', 'base')
	# An inherited configuration can leave stash without a writer client.
	# It still asks for a full refresh even with an empty hint list.
	$null = Invoke-Program $git @('-c', 'stash.showStat=false', 'stash', 'push', '-q')
	if ((Get-DiskText @('stash', 'list')) -or (Get-Stats).running) {
		throw 'A clean native stash created a stash or started FastGit'
	}
	$null = Get-DiskText @('worktree', 'add', '-q', '--detach', $linked)
	[File]::SetLastWriteTimeUtc("$linked/stable", $old)
	$null = Get-DiskText @('-C', $linked, 'update-index', '--refresh')
	[File]::WriteAllText("$linked/loose", 'linked')
	[File]::WriteAllText("$repo/loose", 'main')
	[File]::WriteAllText("$repo/entry", 'new root')
	[File]::WriteAllText("$repo/sub/entry", 'new sub')

	# Record exactly what Git passed through to the hook.
	$hook = '#!/bin/sh', 'printf x >>.git/calls',
		'for key in core.fsmonitor core.fscache core.untrackedCache',
		'do', '    git config --get "$key" || :',
		'done >.git/cache-flags', ''
	[void][Directory]::CreateDirectory("$repo/.git/hooks")
	[File]::WriteAllText("$repo/.git/hooks/pre-commit", ($hook -join "`n"))
	$script = 'printf "from editor\n" >"$1"'
	[File]::WriteAllText("$repo/.git/editor", $script + "`n")
	$empty = "$sandbox/empty hooks"
	[void][Directory]::CreateDirectory($empty)

	Assert-HotView
	# SourceGit adds these global options even to local operations.
	Invoke-Writer @('--no-pager', '-c', 'core.quotepath=off',
		'-c', 'credential.helper=manager', '-c', 'core.editor="SourceGit.exe" --core-editor',
		'add', '--', 'entry') "$repo/sub"
	Invoke-Writer @('-C', 'sub', '-c', 'user.name=One Shot',
		'-c', 'user.email=b@test.invalid', 'commit', '-qm', 'relative')
	$one = 'One Shot <b@test.invalid>'
	$local = 'Local <a@test.invalid>'
	Assert-Commit $one $one 'relative' 'root' 'x'

	Invoke-Writer @('stage', '--', 'entry')
	$author = @{
		GIT_EDITOR = 'sh .git/editor'
		GIT_AUTHOR_NAME = 'Guest'
		GIT_AUTHOR_EMAIL = 'c@test.invalid'
	}
	Invoke-Writer ($scan + @('commit', '-q')) -Environment $author
	Assert-Commit 'Guest <c@test.invalid>' $local 'from editor' `
		'new root' 'xx'
	$flags = [File]::ReadAllText("$repo/.git/cache-flags")
	if ($flags -cne "false`nfalse`nfalse`n") {
		throw "Hook received the wrong cache flags [$flags]"
	}

	[File]::WriteAllText("$repo/entry", 'third')
	Invoke-Writer @('-c', "core.hooksPath=$empty", 'commit', '-qam',
		'no hook')
	Assert-Commit $local $local 'no hook' 'third' 'xx'
	Assert-NativeRoutes
	Assert-SubdirectoryReads
	Assert-DashedReadRoute
	Assert-AliasRoutes

	$main = Get-Stats
	$index = "$repo/.git/index"
	$original = [File]::ReadAllBytes($index)
	# Scope the helpers' default repository to the linked worktree.
	& {
		$repo = $linked
		$parent = Get-DiskText @('rev-parse', 'HEAD')
		[File]::WriteAllText("$repo/sub/entry", 'linked edit')
		Assert-HotView
		if ((Get-Stats).pid -eq $main.pid) {
			throw 'The worktrees shared a daemon'
		}
		Invoke-Writer @('add', '--', 'entry') "$repo/sub"
		# The shared hook writes inside .git, a file in this tree.
		$commit = '-c', 'user.name=Linked Writer',
			'-c', "core.hooksPath=$empty", 'commit', '-qm', 'linked'
		Invoke-Writer $commit "$repo/sub"
		$log = Get-DiskText @('log', '-1', '--format=%P|%an|%s')
		$entry = Get-DiskText @('cat-file', 'blob', 'HEAD:sub/entry')
		$loose = Get-DiskText @('cat-file', 'blob', 'HEAD:loose')
		if ($log -cne "$parent|Linked Writer|linked" -or
			$entry -cne 'linked edit' -or $loose -cne 'linked') {
			throw "Unexpected linked HEAD or tree for $log"
		}
	}
	$after = Get-Stats
	if ($after.pid -ne $main.pid -or
		$after.writerChecks -ne $main.writerChecks -or
		![Linq.Enumerable]::SequenceEqual($original,
			[File]::ReadAllBytes($index))) {
		throw 'Linked writes affected the primary daemon or index'
	}
	Assert-BusyWriter
	Write-Host 'Portable writer routes passed.'
} finally {
	Remove-TestSandbox @($repo, $linked)
}
