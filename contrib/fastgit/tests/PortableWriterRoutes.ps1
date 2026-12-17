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
	# Hold a real read until a writer finishes on a different file.
	# Waiting indefinitely for the daemon would deadlock this pair.
	$filter = @'
if test "$GIT_OPTIONAL_LOCKS" = 0 && test -f .git/hold-read
then
	: >.git/reading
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
			$add = 'add', '--', 'loose'
			$null = Invoke-Program $git $add -TimeoutMs 5000
		} finally {
			[File]::Delete("$repo/.git/hold-read")
		}
	}
	$want = Invoke-Program $git ($scan + $status) -Environment $bypass
	Assert-ProgramEqual $actual $want 'status concurrent with add'
	$after = Get-Stats
	if (!$after.running -or $after.pid -ne $before.pid -or
		$after.writerChecks -ne $before.writerChecks -or
		(Get-DiskText @('cat-file', 'blob', ':loose')) -cne 'main') {
		throw 'Unexpected writer result with a busy daemon'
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
	Assert-Read (@('-C', 'sub') + $status)
	Assert-Read (@('-C', 'sub') + $stage)
	Assert-Read (@('-c', "core.excludesFile=$ignore") + $status)
	if ((Get-Stats).writerChecks -ne $before.writerChecks) {
		throw 'Native status overrides requested writer hints'
	}
	Assert-Read (@("--work-tree=$linked") + $status)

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
	foreach ($key in 'pid', 'hits', 'misses', 'forwarded', 'writerChecks') {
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

function Assert-DashedReadRoute {
	# Built-in hardlinks enter git.c through the dashed argv[0] path.
	# Keep one in the packaged git-core directory so load_client() sees
	# the same installation layout as a normal git.exe invocation.
	$dashed = "$Root/ucrt64/libexec/git-core/git-status.exe"
	$gitImage = "$Root/ucrt64/libexec/git-core/git.exe"
	$created = $false
	if (![File]::Exists($dashed)) {
		$null = New-Item -ItemType HardLink -Path $dashed -Target $gitImage
		$created = $true
	}
	try {
		$before = Get-Stats
		$actual = Invoke-Program $dashed @('--porcelain=v2', '-z', '-uall')
		$expected = Invoke-Program $git ($scan + $status) -Environment $bypass
		Assert-ProgramEqual $actual $expected 'dashed git-status route'
		$after = Get-Stats
		if ($after.hits -le $before.hits) {
			throw 'Dashed git-status did not use the daemon route'
		}
	} finally {
		if ($created -and [File]::Exists($dashed)) { [File]::Delete($dashed) }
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
	$null = Get-DiskText @('add', '--', 'entry', 'sub/entry')
	$null = Get-DiskText @('commit', '-qm', 'base')
	$null = Get-DiskText @('worktree', 'add', '-q', '--detach', $linked)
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
	Invoke-Writer @('add', '--', 'entry') "$repo/sub"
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
	Assert-DashedReadRoute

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
