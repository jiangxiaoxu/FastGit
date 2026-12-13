#requires -Version 7.2
using namespace System.IO
using namespace System.Diagnostics

[CmdletBinding()]
param(
	[Parameter(Mandatory)][string]$Root,
	[ValidateRange(2, 1000000)][int]$Files = 20000,
	[ValidateRange(1, 1000)][int]$Iterations = 3,
	[switch]$SkipHash
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../tests/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$git = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if (![File]::Exists($Exe)) { throw "Missing daemon at $Exe" }
$utf8 = [Text.Encoding]::UTF8
$bypass = @{ FASTGIT_BYPASS = '1' }
$status = 'status', '--porcelain=v2', '-z', '-uall'
$query = @('--no-optional-locks') + $status
$disk = @('-c', 'core.fsmonitor=false', '-c', 'core.fscache=false',
	'-c', 'core.untrackedCache=false') + $query
$writers = [ordered]@{
	add = 'add', '--', 'action.txt'
	commit = 'commit', '-qm', 'Change action'
	checkout = 'checkout', '-q', 'main'
	'fast-forward' = 'merge', '-q', '--ff-only', 'bench'
	merge = 'merge', '-q', '--no-ff', '--no-edit', 'peer'
}
$samples = [Collections.Generic.List[object]]::new()
$services = [Collections.Generic.List[object]]::new()
$totals = [ordered]@{
	writerChecks = 0
	indexTransitions = 0
	indexPrefetches = 0
	fullScans = 0
	overflows = 0
}

function Invoke-Native([string[]]$Arguments) {
	Invoke-Program $git $Arguments -Environment $bypass -TimeoutMs 600000
}

function Get-Median([double[]]$Values) {
	$sorted = @($Values | Sort-Object)
	$mid = [Math]::Floor($sorted.Count / 2)
	if ($sorted.Count % 2) { return $sorted[$mid] }
	($sorted[$mid - 1] + $sorted[$mid]) / 2
}

function Initialize-Repository {
	[void][Directory]::CreateDirectory($repo)
	$build = Invoke-Native @('version', '--build-options')
	if (!$utf8.GetString($build.Stdout).Contains('worktree-accelerator')) {
		throw 'Expected a native FastGit build'
	}
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	$config = @{
		'user.name' = 'Benchmark'
		'user.email' = 'bench@example.invalid'
		'core.autocrlf' = 'false'
		'core.fsmonitor' = 'true'
		'core.fscache' = 'false'
		'core.untrackedCache' = 'true'
		'index.skipHash' = $SkipHash.ToString().ToLowerInvariant()
		'gc.auto' = '0'
	}
	foreach ($key in $config.Keys) {
		$value = $config[$key]
		$null = Invoke-Native @('config', '--local', $key, $value)
	}
	[File]::WriteAllText("$repo/action.txt", 'base')
	[File]::WriteAllText("$repo/peer.txt", 'base')
	$stamp = [DateTime]::UtcNow.AddMinutes(-5)
	for ($i = 0; $i -lt $Files - 2; $i++) {
		if ($i % 100 -eq 0) {
			$dir = [Directory]::CreateDirectory("$repo/Dir$i")
		}
		$path = "$($dir.FullName)/$i.txt"
		[File]::WriteAllText($path, 'unchanged')
		[File]::SetLastWriteTimeUtc($path, $stamp)
	}
	$null = Invoke-Native @('add', '-A')
	$null = Invoke-Native @('commit', '-qm', 'base')
	$null = Invoke-Native @('checkout', '-qb', 'peer')
	[File]::WriteAllText("$repo/peer.txt", 'peer change')
	$null = Invoke-Native @('commit', '-qam', 'Change peer')
}

function Measure-Reads([string]$Action, $WriterMs) {
	# Query twice before running stats, validation or a disk scan.
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$timer = [Stopwatch]::StartNew()
	$one = Invoke-Program @timed -Arguments $query
	$first = $timer.Elapsed.TotalMilliseconds
	$timer.Restart()
	$two = Invoke-Program @timed -Arguments $query
	$repeat = $timer.Elapsed.TotalMilliseconds
	$label = "$mode $round $Action"
	Assert-ProgramEqual $two $one "$label repeat"
	if ($round -eq 1) {
		Assert-ProgramEqual $one (Invoke-Native $disk) "$label disk"
	}
	if ([File]::GetLastWriteTimeUtc($index) -ne $stamp) {
		throw "Read-only status changed the index after $label"
	}
	$expected = switch ($Action) {
		'preheat' { '\A1 \.M [^\0]* action\.txt\0\z' }
		'add' { '\A1 M\. [^\0]* action\.txt\0\z' }
		default { '\A\z' }
	}
	if ($one.Stderr.Length -or
		$utf8.GetString($one.Stdout) -cnotmatch $expected) {
		throw "Unexpected status after $label"
	}
	[pscustomobject]@{
		Mode = $mode
		Action = $Action
		Writer = $WriterMs
		First = $first
		Repeat = $repeat
	}
}

function Assert-Merge {
	$refs = Invoke-Native @('rev-parse', 'bench', 'peer')
	$parents = $utf8.GetString($refs.Stdout).Trim() -replace '\n', ' '
	$head = Invoke-Native @('rev-list', '--parents', '-1', 'HEAD')
	$actual = $utf8.GetString($head.Stdout).Trim().Split(' ', 2)
	$action = Invoke-Native @('cat-file', 'blob', 'HEAD:action.txt')
	$peer = Invoke-Native @('cat-file', 'blob', 'HEAD:peer.txt')
	if ($actual.Count -ne 2 -or $actual[1] -cne $parents -or
		$utf8.GetString($action.Stdout) -cne $edit -or
		$utf8.GetString($peer.Stdout) -cne 'peer change') {
		throw "Wrong merge parents or HEAD content in $mode $round"
	}
}

function Measure-Trial([string]$Mode, [int]$Round) {
	$hot = $Mode -eq 'hot'
	$timed = @{ Program = $git; TimeoutMs = 600000 }
	if (!$hot) { $timed.Environment = $bypass }
	if ((Get-Stats).running) { throw 'Expected a cold worktree' }
	$null = Invoke-Native @('checkout', '-q', '-B', 'bench', 'peer^')
	$null = Invoke-Native @('branch', '-f', 'main', 'peer^')
	# Prime Git's own monitor and index in both groups.
	foreach ($pass in 1, 2) {
		if ((Invoke-Native $status).Stdout.Length) {
			throw "Dirty initial state in $Mode $Round"
		}
	}
	$null = Invoke-Native @('fsmonitor--daemon', 'status')
	# Unique, equal-size edits keep both groups writing new blobs.
	$edit = "change $Round $($Mode[0])"
	[File]::WriteAllText("$repo/action.txt", $edit)
	$samples.Add((Measure-Reads 'preheat'))
	$before = Get-Stats
	if ($hot -ne $before.running -or
		($hot -and (!$before.watching -or !$before.hits))) {
		throw "Wrong daemon state before $Mode $Round"
	}
	foreach ($name in $writers.Keys) {
		$command = $writers[$name]
		$timer = [Stopwatch]::StartNew()
		$null = Invoke-Program @timed -Arguments $command
		$elapsed = $timer.Elapsed.TotalMilliseconds
		$samples.Add((Measure-Reads $name $elapsed))
		if ($name -eq 'checkout' -and
			[File]::ReadAllText("$repo/action.txt") -cne 'base') {
			throw "Wrong checkout content in $Mode $Round"
		}
	}
	$after = Get-Stats
	Assert-Merge
	if (!$hot) {
		if ($after.running) { throw 'Bypass started FastGit' }
		return
	}
	if (!$after.running -or $before.pid -ne $after.pid -or
		$after.writerChecks -le $before.writerChecks -or
		$after.indexWrites -ne $before.indexWrites) {
		throw "Unexpected daemon state after $Mode $Round"
	}
	foreach ($key in @($totals.Keys)) {
		$totals[$key] += $after.$key - $before.$key
	}
	$services.Add($after)
	$null = Invoke-Program $git @('fastgit', 'stop')
}

$sandbox = New-TestSandbox
$repo = "$sandbox/writers"
$index = "$repo/.git/index"
try {
	Write-Host "$git files=$Files iterations=$Iterations skipHash=$SkipHash"
	Initialize-Repository
	for ($i = 1; $i -le $Iterations; $i++) {
		$order = 'native', 'hot'
		if ($i % 2 -eq 0) { [array]::Reverse($order) }
		foreach ($mode in $order) { Measure-Trial $mode $i }
	}
	Write-Host 'Median wall time (ms), preheat precedes the first writer'
	$format = '{0,-14} {1,-8} {2,10} {3,10} {4,10}'
	Write-Host ($format -f 'operation', 'mode', 'writer', 'first', 'repeat')
	foreach ($group in ($samples | Group-Object Action, Mode)) {
		$rows = $group.Group
		$writer = if ($rows[0].Action -eq 'preheat') { '-' }
			else { '{0:F2}' -f (Get-Median $rows.Writer) }
		$first = '{0:F2}' -f (Get-Median $rows.First)
		$repeat = '{0:F2}' -f (Get-Median $rows.Repeat)
		Write-Host ($format -f $rows[0].Action, $rows[0].Mode,
			$writer, $first, $repeat)
	}
	$counts = foreach ($key in $totals.Keys) { "$key=$($totals[$key])" }
	Write-Host "Hot totals after preheat: $counts"
	$ws = (Get-Median $services.workingSetBytes) / 1MB
	$private = (Get-Median $services.privateBytes) / 1MB
	Write-Host ('Daemon median MiB: workingSet={0:F2} private={1:F2}' -f
		$ws, $private)
} finally {
	try {
		if ([Directory]::Exists("$repo/.git")) {
			$monitor = 'fsmonitor--daemon', 'status'
			$state = Invoke-Program $git $monitor -ExpectedExit -1
			if (!$state.ExitCode) {
				$null = Invoke-Native @($monitor[0], 'stop')
			}
		}
	} finally {
		# Stops FastGit on errors and removes only this temporary tree.
		Remove-TestSandbox @($repo)
	}
}
