#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$client = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = (Get-Item -LiteralPath "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe").FullName
$Git = (Get-Item -LiteralPath $Git).FullName
if ($Git -eq $client) { throw 'Use official Git as the reference' }
if ([DriveInfo]::new([Path]::GetTempPath()).DriveFormat -ne 'ReFS' -or [Environment]::ProcessorCount -lt 2) {
	Write-Output 'Skipping directory pipeline. The test requires ReFS and at least two processors.'
	return
}

function Assert-Pipeline([switch]$Local, [switch]$Empty) {
	$metrics = @{}
	$sid = $null
	foreach ($line in [File]::ReadLines($trace)) {
		if (!$sid) { $sid = ($line | ConvertFrom-Json).sid }
		if (!$line.Contains('"fastgit"')) { continue }
		$event = $line | ConvertFrom-Json
		if ($event.sid -cne $sid -or $event.event -cne 'data' -or $event.category -cne 'fastgit') { continue }
		if ($event.key -ceq 'scan/granted_workers' -and $metrics.ContainsKey('prefetch_planned')) {
			$metrics['granted'] = [long]$event.value
		}
		if ($event.key -cmatch '^directory/(prefetched|prefetch_[a-z_]+|prepare_us|listings_available|listings_ticket|fallback|published|hit)$') {
			$key = $Matches[1]
			if ($metrics.ContainsKey($key)) { throw "Repeated directory metric $key" }
			$metrics[$key] = [long]$event.value
		}
	}
	foreach ($key in 'prefetch_workers', 'prefetch_planned', 'prefetch_attempted', 'prefetched', 'prefetch_accepted', 'prefetch_unused',
		'prefetch_skipped', 'prefetch_expired', 'prefetch_invalidated', 'prefetch_scoped_used',
		'prefetch_stage', 'prefetch_us', 'prepare_us') {
		if (!$metrics.ContainsKey($key) -or $metrics[$key] -lt 0) { throw "Missing or invalid $key" }
	}
	$used = $metrics.prefetched - $metrics.prefetch_unused
	if ($metrics['hit'] -or $metrics['listings_available'] -or $metrics['prefetch_watch_error'] -or
		$metrics.prefetch_workers -lt 1 -or $metrics.prefetch_planned -ne $pages -or
		($metrics.ContainsKey('granted') -and $metrics.granted -ne $metrics.prefetch_workers) -or
		$metrics.prefetch_attempted + $metrics.prefetch_skipped -ne $pages -or
		$metrics.prefetch_accepted -gt $metrics.prefetched -or $metrics.prefetched -gt $metrics.prefetch_attempted -or
		$used -lt 1 -or $used -gt $metrics.prefetch_accepted -or $metrics.prefetch_us -gt $metrics.prepare_us) {
		throw "Invalid progress on a cold directory walk. $($metrics | ConvertTo-Json -Compress)"
	}
	# The no-ticket path outside a rebuild can use more than four workers.
	# Empty leaves must stay synchronous even with two full rounds per worker.
	$twoRounds = $pages -ge 8192 * $metrics.prefetch_workers
	if (!$twoRounds -and !($Local -and $metrics['fallback'] -eq 11)) {
		throw "Expected two rounds per worker. $($metrics | ConvertTo-Json -Compress)"
	}
	$pipeline = !$Empty -and $twoRounds
	foreach ($key in 'prefetch_initial', 'prefetch_overlap_us', 'prefetch_tail_us') {
		if ($metrics.ContainsKey($key) -ne $pipeline -or ($pipeline -and $metrics[$key] -lt 0)) {
			throw "Unexpected $key for pipeline=$pipeline. $($metrics | ConvertTo-Json -Compress)"
		}
	}
	if ($pipeline -and ($metrics.prefetch_initial -lt $pages / 2 -or $metrics.prefetch_initial -gt $metrics.prefetch_accepted)) {
		throw "Invalid initial progress. $($metrics | ConvertTo-Json -Compress)"
	}
	if ($Empty -or $Local) {
		if ($metrics.prefetch_stage -or $metrics.prefetched -ne $pages -or
			$metrics.prefetch_accepted -ne $pages -or $metrics.prefetch_expired -or $metrics.prefetch_invalidated) {
			throw "Expected all pages to pass the initial watches. $($metrics | ConvertTo-Json -Compress)"
		}
	}
	if ($Empty) {
		# ReFS must reopen the multi-child roots, but every empty leaf
		# remains available after the speculative first batch is joined.
		if ($used -ne $pages - $branches) { throw "Unexpected empty leaf reuse count $used" }
		Write-Host "Empty leaves stayed synchronous. Used $used."
		return
	}
	if ($Local) {
		# The first status may already be rebuilding tracked entries
		# (10) before the blocked directory Begin can fail (11). Both
		# writable paths must use only this process's clean pages.
		if ($metrics['listings_ticket'] -or $metrics.ContainsKey('published') -or $metrics['fallback'] -notin 10, 11) {
			throw "Expected a clean local walk without a ticket. $($metrics | ConvertTo-Json -Compress)"
		}
		Write-Host "Local walk passed. Workers $($metrics.prefetch_workers), pipeline=$pipeline, used $used."
		return
	}
	# Depending on worker progress, the changes can also stop reads or
	# reject later pages before the foreground borrows its first one.
	$stage = if ($metrics.prefetch_skipped) { 1 }
		elseif ($metrics.prefetch_accepted -lt $metrics.prefetched) { 2 }
		else { 3 }
	if ($metrics.prefetch_expired -lt 1 -or $metrics.prefetch_invalidated -lt 1 -or
		$used -gt $pages / 2 -or $used -ne $metrics.prefetch_scoped_used -or
		$metrics.prefetch_stage -ne $stage) {
		throw "Expected expired pages and reusable siblings in one cold walk. $($metrics | ConvertTo-Json -Compress)"
	}
	Write-Host "Directory pipeline passed. Initial $($metrics.prefetch_initial), used $used, expired $($metrics.prefetch_expired)."
}

function Test-LocalPipeline {
	# A writable pathspec cannot get a listings ticket. Block just the
	# service's index reopen after tracked checks, without writing to it.
	$command = 'status', '-z', '-uall', '--ignored=matching', '--', '*.tmp'
	$exclude = "$repo/.git/info/exclude"
	[void][Directory]::CreateDirectory("$repo/.git/info")
	[File]::WriteAllText($exclude, "# local walk`n")
	# Make the reference walk the first enumeration of the new files.
	# Late notifications from bulk creation can otherwise revoke the
	# watch before this test gets to exercise the initial handoff.
	$expected = Invoke-Program $Git $command
	Assert-ListingIndex 'Git local directory pipeline'
	if ([Text.Encoding]::UTF8.GetString($expected.Stdout) -cne "!! r001/000/local.tmp`0") {
		throw 'Expected only the ignored path in the local walk'
	}
	[File]::WriteAllText($trace, '')
	$result = @{ handle = $null }
	[ListingGate]::Run($exclude, {
		param($reading, $lease)
		try {
			$result.actual = Invoke-Program $client $command -Environment @{ GIT_TRACE2_EVENT = $trace } -ExpectedExit -1 -OnStarted {
				try {
					if (!$reading.WaitOne(10000) -or ![File]::Exists("$index.lock")) {
						throw 'Expected a writable status at exclude setup'
					}
					$result.handle = [File]::Open($index, 'Open', 'Write', 'ReadWrite,Delete')
				} finally { $lease.Dispose() }
			}
		} finally { if ($result.handle) { $result.handle.Dispose() } }
	})
	Assert-ListingIndex 'FastGit local directory pipeline'
	Assert-ProgramEqual $result.actual $expected 'local directory pipeline'
	Assert-Pipeline -Local
}

$sandbox = New-TestSandbox
$repo = "$sandbox/tree"
$trace = "$sandbox/walk.jsonl".Replace('\', '/')
$index = "$repo/.git/index"
$query = '--no-optional-locks', 'ls-files', '-oz', '--exclude-standard'
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '--template=', '-b', 'main')
	[File]::AppendAllLines("$repo/.git/config", [string[]]@(
		'[core]', 'fscache = true', 'ignoreCase = true', 'preloadIndex = true', 'fsmonitor = false',
		'untrackedCache = false', 'autocrlf = false', '[gc]', 'auto = 0', '[maintenance]', 'auto = false'
	))
	[File]::WriteAllText("$repo/.gitignore", "/.gitignore`n*.tmp`n")
	# Two 4096-page blocks per worker with the usual ReFS grant of four.
	# Every block includes both changed and untouched top-level branches.
	$branches = 128
	$pages = $branches * 256
	$blob = Invoke-Program $Git @('hash-object', '-w', '--stdin')
	$oid = [Text.Encoding]::ASCII.GetString($blob.Stdout).Trim()
	$rows = [Text.StringBuilder]::new()
	$files = [Collections.Generic.List[string]]::new()
	$targets = foreach ($i in 0..($branches - 1)) {
		$branch = 'r{0:D3}' -f $i
		foreach ($j in 0..254) {
			$leaf = "$branch/" + $j.ToString('D3')
			[void][Directory]::CreateDirectory("$repo/$leaf")
			$files.Add("$repo/$leaf/tracked")
			[void]$rows.Append("100644 $oid`t$leaf/tracked`n")
		}
		if ($i % 2 -eq 0) { "$branch/000" }
	}
	$null = Invoke-Program $Git @('update-index', '--index-info') -StdinBytes ([Text.Encoding]::UTF8.GetBytes($rows.ToString()))
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)

	$names = @(Invoke-CheckedListing $query 'empty leaves')
	if ($names.Count) { throw 'Unexpected untracked files before populating leaves' }
	Assert-Pipeline -Empty
	# Stop the test service before the bulk writes so the next command
	# sees a cold tree without a burst of unrelated watch notifications.
	$null = Invoke-Program $Exe @('self', 'stop')
	foreach ($file in $files) { [File]::WriteAllText($file, '') }
	[File]::WriteAllText("$repo/r001/000/local.tmp", 'ignored')
	Initialize-ListingGate
	Test-LocalPipeline
	$null = Get-Stats -Wait
	[File]::AppendAllText("$repo/.git/info/exclude", "# monitored walk`n")
	[File]::WriteAllText($trace, '')

	# Hold Git at its first root rule, after the initial handoff but
	# before it visits a branch. Workers may already have read every page.
	$result = @{}
	[ListingGate]::Run("$repo/.gitignore", {
		param($reading, $lease)
		$result.actual = Invoke-Program $client $query -ExpectedExit -1 -Environment @{
			GIT_TEST_FSCACHE = '1'; GIT_TRACE2_EVENT = $trace
		} -OnStarted {
			try {
				if (!$reading.WaitOne(10000)) { throw 'No root rule read during the directory pipeline' }
				$reader = [StreamReader]::new([File]::Open($trace, 'Open', 'Read', 'ReadWrite,Delete'))
				try { $started = $reader.ReadToEnd() } finally { $reader.Dispose() }
				if (!$started.Contains('directory/prefetch_initial') -or $started.Contains('directory/prefetched')) {
					throw 'Expected the initial handoff before the root rule and final totals after the walk'
				}
				foreach ($target in $targets) {
					[File]::WriteAllText("$repo/$target/.gitignore", "/.gitignore`n/hidden`n")
					[File]::WriteAllText("$repo/$target/hidden", 'ignored')
					[File]::WriteAllText("$repo/$target/visible", 'new')
				}
			} finally { $lease.Dispose() }
		}
	})
	Assert-ListingIndex 'FastGit directory pipeline'
	$expected = Invoke-Program $Git $query -Environment @{ GIT_TEST_FSCACHE = '1' }
	Assert-ListingIndex 'Git directory pipeline'
	Assert-ProgramEqual $result.actual $expected 'directory pipeline'
	$visible = foreach ($target in $targets) { "$target/visible`0" }
	if ([Text.Encoding]::UTF8.GetString($expected.Stdout) -cne ($visible -join '')) {
		throw 'Expected only the newly visible name under each edited branch'
	}
	Assert-Pipeline
} finally {
	Remove-TestSandbox @($repo)
}
