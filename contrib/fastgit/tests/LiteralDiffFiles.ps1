#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Exe,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Exe = (Get-Item -LiteralPath $Exe).FullName
$Git = (Get-Item -LiteralPath $Git).FullName
$utf8 = [Text.Encoding]::UTF8

function Assert-Paths([string[]]$Command, [string[]]$Paths,
	[int]$Exit = 0, [switch]$Argv, [switch]$Fallback,
	[int]$NativeChecks = -1, [hashtable]$Environment = @{}) {
	$context = "$Command ($($Paths.Count) paths, argv=$Argv)"
	$diffFiles = $Command -ccontains 'diff-files'
	$stdin = @()
	if ($Argv) {
		$Command += @('--') + $Paths
	} else {
		# -z applies to output only. Git reads one path per line.
		$Command += '--stdin'
		$stdin = $utf8.GetBytes("--`n" + ($Paths -join "`n") + "`n")
	}
	$want = Invoke-Program $Git $Command -StdinBytes $stdin `
		-ExpectedExit $Exit -Environment $Environment
	$trace = "$sandbox/paths.jsonl".Replace('\', '/')
	[File]::WriteAllText($trace, '')
	$got = Invoke-Program $Exe $Command -StdinBytes $stdin `
		-ExpectedExit -1 -Environment ($Environment + @{ GIT_TRACE2_EVENT = $trace })
	Assert-ProgramEqual $got $want $context
	if ([File]::Exists("$index.lock") -or
		[File]::GetLastWriteTimeUtc($index) -ne $stamp -or
		![Linq.Enumerable]::SequenceEqual(
			$bytes, [File]::ReadAllBytes($index))) {
		throw "$context changed the index"
	}
	# Verify creation and each consumer independently in the original Git.
	$sid = $null
	$builtin = if ($diffFiles) { 'diff-files' } else { 'ls-files' }
	$commands = 0
	$seen = @{}
	foreach ($line in [File]::ReadLines($trace)) {
		if (!$sid) { $sid = ($line | ConvertFrom-Json).sid }
		if (!$line.Contains('"cmd_name"') -and !$line.Contains('"fastgit"') -and
			!$line.Contains('preload/sum_lstat')) { continue }
		$event = $line | ConvertFrom-Json
		if ($event.sid -cne $sid) { continue }
		if ($event.event -ceq 'cmd_name') {
			if ($event.name -cne $builtin) { throw "$context unexpected builtin. $line" }
			$commands++
			continue
		}
		if ($NativeChecks -ge 0 -and $event.event -ceq 'region_enter' -and
			$event.category -ceq 'fastgit' -and $event.label -clike 'tracked-*') {
			throw "$context requested a tracked ticket. $line"
		}
		if ($event.event -cne 'data') { continue }
		$key = $event.key
		if ($event.category -ceq 'fastgit' -and $key -clike 'pathspec/*') {
			if ($Fallback -or [int]$event.value -ne $Paths.Count -or $seen.ContainsKey($key)) {
				throw "$context invalid pathspec count. $line"
			}
			$seen[$key] = $true
		} elseif ($NativeChecks -ge 0 -and $event.category -ceq 'index' -and
			$key -ceq 'preload/sum_lstat') {
			if (!$NativeChecks -or [int]$event.value -ne $NativeChecks -or $seen.ContainsKey($key)) {
				throw "$context expected $NativeChecks native checks. $line"
			}
			$seen[$key] = $true
		}
	}
	if ($commands -ne 1) { throw "$context expected one $builtin, got $commands" }
	if ((!$Fallback -and !$seen['pathspec/literals']) -or
		([bool]$seen['pathspec/diff_literals'] -ne ($diffFiles -and !$Fallback)) -or
		($NativeChecks -ge 0 -and
			([bool]$seen['pathspec/preload_literals'] -ne [bool]$NativeChecks -or
			 [bool]$seen['preload/sum_lstat'] -ne [bool]$NativeChecks))) {
		throw "$context unexpected bitmap consumers. $($seen.Keys)"
	}
}

$sandbox = New-TestSandbox
$repo = "$sandbox/literal diff"
$index = "$repo/.git/index"
try {
	[void][Directory]::CreateDirectory("$repo/dir")
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main')
	[File]::WriteAllText("$repo/clean", 'clean')
	[File]::WriteAllText("$repo/edit", 'base')
	[File]::WriteAllText("$repo/dir/hidden", 'hidden')
	$null = Invoke-Program $Git @('add', '--', 'clean', 'edit', 'dir/hidden')
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base')
	$ids = Invoke-Program $Git @('rev-parse', 'HEAD', ':clean', ':edit')
	$head, $ours, $theirs = $utf8.GetString($ids.Stdout).Trim() -split
		'\r?\n'
	$diff = '--literal-pathspecs', 'diff-files'
	$names = $diff + @('--name-only', '-z')
	$null = Invoke-Program $Git @('sparse-checkout', 'set', '--cone', '--sparse-index', 'other')
	$sparse = Invoke-Program $Git @('ls-files', '--sparse', '-z')
	if ($utf8.GetString($sparse.Stdout).Split([char]0) -cnotcontains 'dir/') {
		throw 'Expected the directory to be collapsed in the index'
	}
	$bytes = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	Assert-Paths $names @('edit', 'dir/hidden') -Fallback
	$null = Invoke-Program $Git @('sparse-checkout', 'disable')
	[File]::WriteAllText("$repo/edit", 'changed')
	[File]::WriteAllText("$repo/clash", 'resolved')

	# Missing entries exercise threaded preload without creating a
	# thousand files. Interleave selected and unselected deletions.
	$bulk = foreach ($i in 0..2047) { 'bulk/{0:D4}' -f $i }
	$batch = for ($i = 2047; $i -ge 0; $i -= 4) { $bulk[$i] }
	$bracket = "dir/`u{4e2d} [ab].txt"
	$deleted = $bulk + @('Case', '--', 'dir-1', 'dir.txt', 'dir0',
		'dir/sub/z', 'dir/sub.txt', $bracket, "dir/`u{4e2d} a.txt")
	$rows = foreach ($path in $deleted) { "100644 $ours`t$path" }
	$rows += @("100644 $ours 1`tclash", "100644 $ours 2`tclash",
		"100644 $theirs 3`tclash", "160000 $head`tlink")
	$null = Invoke-Program $Git @('update-index', '--index-info') `
		-StdinBytes $utf8.GetBytes(($rows -join "`n") + "`n")
	$bytes = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)

	$selected = $batch + @('edit', 'clean', 'clash', '--', 'link',
		'case', $bracket, 'dir/sub', 'dir/sub/z', 'edit', 'missing')
	$none = ($batch -replace 'bulk', 'none') + @('clean', 'edit/', 'case')
	# Exact-case FSCache leaves diff-files with native preload and no ticket.
	$native = '-c', 'core.fsmonitor=false', '-c', 'core.ignorecase=false', '-c', 'core.fscache=true'
	foreach ($preload in 'true', 'false') {
		$config = '-c', "core.preloadindex=$preload"
		$cmd = $config + $names
		# The distinct ordinary entries besides bulk are edit, clean, --,
		# the bracketed name and dir/sub/z. Serial diff does no preload.
		$checks = if ($preload -eq 'true') { $batch.Count + 5 } else { 0 }
		Assert-Paths ($native + $cmd) $selected -NativeChecks $checks
		Assert-Paths ($cmd + '--exit-code') $selected 1
		Assert-Paths ($native + $config + $diff + '--theirs') $selected -Argv -NativeChecks $checks
		Assert-Paths $cmd ($batch + @('dir/sub/', 'link/'))
		Assert-Paths ($cmd + '--relative=dir') `
			($batch + @('dir/sub', 'dir', 'edit'))
		Assert-Paths ($cmd + '--exit-code') $none
	}
	# dir-1 and dir.txt precede dir/ in the index. Neither matches dir.
	Assert-Paths $names ($batch + 'dir')
	Assert-Paths (@('-C', 'dir') + $names + '--relative') `
		(($batch -replace '^', '../') + @('sub', '../edit'))
	Assert-Paths ($diff + '--quiet') $selected 1
	Assert-Paths $names @('clean', 'edit')
	Assert-Paths $names @('clean', 'edit') -Fallback -Environment @{ FASTGIT_BYPASS = '1' }
	Assert-Paths $names @('clean', 'edit') -Fallback -Environment @{ GIT_INDEX_FILE = $index }
	Assert-Paths $names @('edit') -Fallback
	Assert-Paths ($names + '--full-diff') $selected -Fallback
	Assert-Paths $names ($batch + '.') -Fallback
	Assert-Paths $names ($batch + '') 128 -Fallback
	# A literal item does not turn its wildcard siblings into literals.
	$plain = 'diff-files', '--name-only', '-z'
	Assert-Paths $plain @(':(literal)edit', 'clean') -Fallback
	Assert-Paths $plain @(':(attr:!missing)clean', ':(literal)edit') -Fallback
	Assert-Paths $plain ($batch + @(':(literal)edit', 'dir/*.txt')) `
		-Fallback
	Assert-Paths $plain ($batch + @(':(icase)case', 'dir',
		':(exclude)dir/sub')) -Fallback

	$stage = '--literal-pathspecs', 'ls-files', '-v', '--stage'
	$listing = $stage + '-z'
	Assert-Paths $listing ($selected + 'clash') -Argv
	# Common prefixes can prune and shift the index before listing.
	Assert-Paths $listing $batch -Argv
	Assert-Paths $listing @('dir', 'dir/sub', 'edit/') -Argv
	Assert-Paths $listing @('link/', 'link/child') -Argv
	Assert-Paths $listing @('edit/', 'edit/child') -Argv
	Assert-Paths (@('-C', 'dir') + $listing) `
		@('sub/', '../Case', $bracket.Substring(4)) -Argv

	# Keep Git's quoting, unmatched-path diagnostics and worktree checks.
	Assert-Paths $stage @($bracket, 'clash') -Argv -Fallback
	Assert-Paths ($listing + '--error-unmatch') `
		@('clash', 'missing') 1 -Argv -Fallback
	Assert-Paths ($listing + '-m') @('edit', 'clean') -Argv -Fallback
	$plain = 'ls-files', '-v', '--stage', '-z'
	Assert-Paths $plain @(':(literal)edit', 'dir/*.txt') -Argv -Fallback
	Write-Host 'Literal diff-files and ls-files comparisons passed.'
} finally {
	Remove-TestSandbox @($repo)
}
