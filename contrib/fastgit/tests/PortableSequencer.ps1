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

# Only interactive writers get these overrides. The daemon starts without them.
$editors = @{ GIT_EDITOR = ':'; GIT_SEQUENCE_EDITOR = ':' }
$bypass = @{ FASTGIT_BYPASS = '1' }
$scan = '-c', 'core.fsmonitor=false', '-c', 'core.fscache=false',
	'-c', 'core.untrackedCache=false'
$utf8 = [Text.Encoding]::UTF8

function Get-DiskText([string[]]$Command) {
	$result = Invoke-Program $git ($scan + $Command) -Environment $bypass
	$utf8.GetString($result.Stdout).TrimEnd("`n")
}

function Get-CheckedRead([string]$Action, [string[]]$Command, [hashtable]$Environment = @{}) {
	$read = @('--no-optional-locks') + $Command
	$actual = Invoke-Program $git $read -Environment $Environment
	$disk = Invoke-Program $git ($scan + $read) -Environment $bypass
	Assert-ProgramEqual $actual $disk "$Action ($Command)"
	$utf8.GetString($disk.Stdout)
}

function Assert-View([string]$Action, [string]$Tracked = '', [hashtable]$Environment = @{}) {
	$query = 'status', '--porcelain=v1', '-uall', '-z'
	$status = Get-CheckedRead $Action $query $Environment
	if (!$status.Equals($Tracked + "?? loose/draft`0") -or
		[File]::ReadAllText("$repo/loose/draft") -cne 'mine') {
		throw "Unexpected worktree after $Action [$status]"
	}
	$prior = Wait-ReadRebuild (Get-Stats)
	$stage = Get-CheckedRead $Action @('ls-files', '--stage', '-z')
	$unmerged = ($stage -split "`0") -cmatch ' [123]\t'
	$expected = if ($Tracked.Contains('UU shared')) {
		# Base, upstream and the commit being replayed.
		foreach ($i in 1..3) {
			"100644 $($blobs[$i - 1]) $i`tshared"
		}
	}
	if (($unmerged -join "`n") -cne ($expected -join "`n")) {
		throw "Unexpected conflict stages after $Action [$stage]"
	}
	Assert-StatusAfterListing $prior {
		if ((Get-CheckedRead $Action $query) -cne $status) {
			throw "Status changed after listing the index for $Action"
		}
	}
	# Attribute the writer's work to its first status. The subsequent
	# listing has its own baseline and recovery assertions above.
	$prior
}

function Invoke-Writer(
	[string[]]$Command, [string]$Tracked = '', [int]$ExitCode = 0,
	[hashtable]$Environment = @{}, [switch]$Incremental,
	[int]$Checks = 1
) {
	# Each write runs once. Only replay read-only queries for comparison.
	$before = Get-Stats
	if (!$before.running -or !$before.watching -or
		$before.pid -ne $daemonPid) {
		throw "Daemon was not warm before $Command"
	}
	$null = Invoke-Program $git $Command -Environment $Environment `
		-ExpectedExit $ExitCode
	$readEnvironment = @{}
	if ($Incremental) {
		$trace = "$sandbox/sequencer.jsonl"
		[File]::WriteAllText($trace, '')
		$readEnvironment.GIT_TRACE2_EVENT = $trace.Replace('\', '/')
	}
	$after = Assert-View "$Command" $Tracked $readEnvironment
	if (!$after.running -or $after.pid -ne $daemonPid -or
		$after.writerChecks -lt $before.writerChecks + $Checks) {
		$stats = @($before, $after) | ConvertTo-Json -Compress
		$line = $MyInvocation.ScriptLineNumber
		throw "Line $line, $Command (exit $ExitCode) expected " +
			"at least $Checks writer checks. $stats"
	}
	if (!$Incremental) { return }
	if ($after.overflows -gt $before.overflows) {
		$deleted = 'USN ambiguous or deleted worktree directory'
		if ($after.lastGap -eq $deleted) {
			throw "Sequencer cleanup invalidated $Command"
		}
		Write-Host "$Command saw a gap: $($after.lastGap)"
		return
	}
	# The first status must see the new index and reuse at least the
	# unchanged file even if the sequencer introduced conflict stages.
	$hits = Get-FastGitTraceValue $trace 'tracked/hits'
	if ($after.indexTransitions -le $before.indexTransitions -or
		$after.baselineStarts -ne $before.baselineStarts -or
		$after.trackedHits -le $before.trackedHits -or $hits -lt 1) {
		$stats = @($before, $after) | ConvertTo-Json -Compress
		throw "Expected incremental status after $Command. Tracked hits [$hits]. $stats"
	}
}

function Assert-Head([string]$Branch, [string]$Commit) {
	$name = Get-DiskText @('branch', '--show-current')
	$oid = Get-DiskText @('rev-parse', 'HEAD')
	if ($name -cne $Branch -or $oid -cne $Commit) {
		throw "Expected $Branch at $Commit, got $name at $oid"
	}
}

function Assert-Replay([string]$Branch, [string[]]$Subjects, [string]$Text) {
	$count = $Subjects.Count
	$log = Get-DiskText @('log', '--reverse', '--format=%s', "$onto..HEAD")
	$parent = Get-DiskText @('rev-parse', "HEAD~$count")
	$shared = Get-DiskText @('cat-file', 'blob', 'HEAD:shared')
	if ($parent -cne $onto -or $log -cne ($Subjects -join "`n") -or
		$shared -cne $Text -or
		[Directory]::Exists("$repo/.git/rebase-merge")) {
		throw "Unexpected replay on $Branch [$log] [$shared]"
	}
	Assert-Head $Branch (Get-DiskText @('rev-parse', $Branch))
}

function Start-Conflict {
	Invoke-Writer @('rebase', 'main') "UU shared`0" 1 -Incremental
	Assert-Head '' $onto
	if ((Get-DiskText @('rev-parse', 'REBASE_HEAD')) -cne $pick) {
		throw 'Rebase stopped at the wrong commit'
	}
}

$sandbox = New-TestSandbox
$repo = "$sandbox/sequencer tests"
try {
	[void][Directory]::CreateDirectory("$repo/loose")
	$null = Get-DiskText @('init', '-q', '-b', 'main')
	$null = Get-DiskText @('config', 'user.name', 'Test')
	$null = Get-DiskText @('config', 'user.email', 'a@test.invalid')
	$null = Get-DiskText @('config', 'core.autocrlf', 'false')
	[File]::WriteAllText("$repo/shared", "base`n")
	[File]::WriteAllText("$repo/local", "base`n")
	[File]::WriteAllText("$repo/stable", "stable`n")
	[File]::SetLastWriteTimeUtc("$repo/stable", [DateTime]::UtcNow.AddHours(-1))
	$null = Get-DiskText @('add', '--', 'shared', 'local', 'stable')
	$null = Get-DiskText @('commit', '-qm', 'base')
	[File]::WriteAllText("$repo/shared", "upstream`n")
	$null = Get-DiskText @('commit', '-qam', 'upstream')
	$onto = Get-DiskText @('rev-parse', 'main')

	# A conflict followed by an independent commit tests the remaining
	# todo list after both --skip and --continue.
	$null = Get-DiskText @('switch', '-qc', 'topic', 'main^')
	[File]::WriteAllText("$repo/shared", "topic`n")
	$null = Get-DiskText @('commit', '-qam', 'conflict')
	$pick = Get-DiskText @('rev-parse', 'HEAD')
	[File]::WriteAllText("$repo/tail", "tail`n")
	$null = Get-DiskText @('add', '--', 'tail')
	$null = Get-DiskText @('commit', '-qm', 'tail')
	$original = Get-DiskText @('rev-parse', 'HEAD')
	$null = Get-DiskText @('branch', 'resolve')
	$blobs = (Get-DiskText @('rev-parse', 'main^:shared', 'main:shared',
		'topic:shared')) -split "`n"

	$null = Get-DiskText @('switch', '-qc', 'plain', 'main^')
	foreach ($name in 'one', 'two') {
		[File]::WriteAllText("$repo/$name", "$name`n")
		$null = Get-DiskText @('add', '--', $name)
		$null = Get-DiskText @('commit', '-qm', $name)
	}
	$plain = Get-DiskText @('rev-parse', 'HEAD')
	$null = Get-DiskText @('branch', 'interactive')
	$null = Get-DiskText @('branch', 'external')
	$null = Get-DiskText @('branch', 'autostash')
	$null = Get-DiskText @('branch', 'patches')
	$null = Get-DiskText @('branch', 'local-pull')
	[File]::WriteAllText("$repo/loose/draft", 'mine')
	$daemonPid = (Assert-View 'initial snapshot').pid

	# No intervening status before the rejected rebase.
	[File]::WriteAllText("$repo/local", 'last minute edit')
	Invoke-Writer @('rebase', 'main') " M local`0" 1
	Assert-Head 'plain' $plain
	if ([File]::ReadAllText("$repo/local") -cne 'last minute edit') {
		throw 'Rejected rebase lost an unstaged change'
	}
	Invoke-Writer @('restore', '--', 'local')
	Invoke-Writer @('rebase', 'main') -Incremental
	Assert-Replay 'plain' @('one', 'two') 'upstream'
	Invoke-Writer @('switch', '-q', 'interactive')
	$edit = 'printf x >>.git/todo-editor'
	[File]::WriteAllText("$repo/.git/edit-todo", $edit + "`n")
	$todo = @{ GIT_EDITOR = ':'; GIT_SEQUENCE_EDITOR = 'sh .git/edit-todo' }
	# SourceGit configures todo abbreviations and comment markers per invocation.
	Invoke-Writer @('-c', 'credential.helper=manager', '-c', 'rebase.abbreviateCommands=true',
		'-c', 'core.commentChar=^', '-c', 'core.commentString=±',
		'rebase', '-i', '--autosquash', 'main') -Environment $todo -Checks 2
	Assert-Replay 'interactive' @('one', 'two') 'upstream'
	if ([File]::ReadAllText("$repo/.git/todo-editor") -cne 'x') {
		throw 'Expected one invocation of the todo editor'
	}

	# The command edits a file after the initial writer check.
	Invoke-Writer @('switch', '-q', 'external')
	$exec = 'printf changed >local'
	Invoke-Writer @('rebase', '--exec', $exec, 'main') " M local`0" 1 `
		-Checks 2
	if ([File]::ReadAllText("$repo/local") -cne 'changed') {
		throw 'External command edit was lost'
	}
	Invoke-Writer @('rebase', '--abort')
	Assert-Head 'external' $plain

	Invoke-Writer @('switch', '-q', 'autostash')
	[File]::WriteAllText("$repo/local", 'keep this edit')
	Invoke-Writer @('rebase', '--autostash', 'main') " M local`0"
	Assert-Replay 'autostash' @('one', 'two') 'upstream'
	if ([File]::ReadAllText("$repo/local") -cne 'keep this edit' -or
		(Get-DiskText @('stash', 'list'))) {
		throw 'Autostash did not restore the local change'
	}
	Invoke-Writer @('restore', '--', 'local')
	Invoke-Writer @('switch', '-q', 'patches')
	Invoke-Writer @('rebase', '--apply', 'main')
	Assert-Replay 'patches' @('one', 'two') 'upstream'

	# Fetch from this same repository, without contacting a remote.
	Invoke-Writer @('switch', '-q', 'local-pull')
	Invoke-Writer @('pull', '--rebase', '.', 'main')
	Assert-Replay 'local-pull' @('one', 'two') 'upstream'

	# Invoke am directly as well as through the apply backend.
	Invoke-Writer @('switch', '-qc', 'mailbox', 'main')
	$format = 'format-patch', '--stdout', '-1', 'plain^'
	$mail = Invoke-Program $git $format -Environment $bypass
	[File]::WriteAllBytes("$repo/.git/inbox", $mail.Stdout)
	Invoke-Writer @('am', '.git/inbox')
	Assert-Replay 'mailbox' @('one') 'upstream'

	Invoke-Writer @('switch', '-q', 'topic')
	Start-Conflict
	# Showing the stopped patch must not wait for an unrelated writer.
	$lock = "$repo/.git/index.lock"
	$gate = [File]::Open($lock, 'CreateNew', 'Write', 'ReadWrite, Delete')
	try {
		$show = 'rebase', '--show-current-patch'
		$want = Invoke-Program $git $show -Environment $bypass
		$got = Invoke-Program $git $show -Environment @{ FASTGIT_LOCK_TIMEOUT_MS = '100' }
		Assert-ProgramEqual $got $want "$show"
		if (!$want.Stdout.Length) { throw 'Missing stopped patch' }
	} finally {
		$gate.Dispose()
		[File]::Delete($lock)
	}
	Invoke-Writer @('rebase', '--abort')
	Assert-Head 'topic' $original
	Start-Conflict
	Invoke-Writer @('rebase', '--skip')
	Assert-Replay 'topic' @('tail') 'upstream'

	Invoke-Writer @('switch', '-q', 'resolve')
	Start-Conflict
	[File]::WriteAllText("$repo/shared", "resolved`n")
	Invoke-Writer @('add', '--', 'shared') "M  shared`0"
	Invoke-Writer @('rebase', '--continue') -Environment $editors
	Assert-Replay 'resolve' @('conflict', 'tail') 'resolved'
	if ([File]::ReadAllText("$repo/tail") -cne "tail`n") {
		throw 'Rebase did not replay the remaining commit'
	}

	Invoke-Writer @('switch', '-q', 'main')
	[File]::WriteAllText("$repo/local", 'keep through merge')
	$dirty = " M local`0"
	Invoke-Writer @('merge', '--no-edit', $pick) ($dirty + "UU shared`0") 1
	Assert-Head 'main' $onto
	Invoke-Writer @('merge', '--abort') $dirty
	Assert-Head 'main' $onto
	if ([File]::Exists("$repo/.git/MERGE_HEAD") -or
		[File]::ReadAllText("$repo/local") -cne 'keep through merge') {
		throw 'Merge --abort failed to restore the pre-merge state'
	}
	Invoke-Writer @('restore', '--', 'local')

	Invoke-Writer @('switch', '-qc', 'manual-merge')
	$merge = 'merge', '--no-edit', $pick
	Invoke-Writer $merge "UU shared`0" 1 -Incremental
	[File]::WriteAllText("$repo/shared", "resolved`n")
	Invoke-Writer @('add', '--', 'shared') "M  shared`0"
	Invoke-Writer @('merge', '--continue') -Environment $editors
	$parents = Get-DiskText @('log', '-1', '--format=%P')
	if ($parents -cne "$onto $pick" -or
		(Get-DiskText @('cat-file', 'blob', 'HEAD:shared')) -cne
			'resolved' -or
		[File]::Exists("$repo/.git/MERGE_HEAD")) {
		throw 'Merge --continue did not commit the resolution'
	}

	Invoke-Writer @('switch', '-q', 'main')
	Invoke-Writer @('cherry-pick', 'plain^') -Incremental
	Assert-Replay 'main' @('one') 'upstream'
	if ([File]::ReadAllText("$repo/one") -cne "one`n") {
		throw 'Cherry-pick did not apply the first commit'
	}
	Invoke-Writer @('revert', '--no-edit', 'HEAD')
	Assert-Replay 'main' @('one', 'Revert "one"') 'upstream'
	$tree = Get-DiskText @('rev-parse', 'HEAD^{tree}')
	if ($tree -cne (Get-DiskText @('rev-parse', "$onto^{tree}"))) {
		throw 'Revert did not restore the upstream tree'
	}
	Write-Host 'Portable sequencer checks passed.'
} finally {
	Remove-TestSandbox @($repo)
}
