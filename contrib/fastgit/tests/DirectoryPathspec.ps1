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
if ([DriveInfo]::new([Path]::GetTempPath()).DriveFormat -notin 'NTFS', 'ReFS' -or [Environment]::ProcessorCount -lt 2) {
	Write-Output 'Skipping directory pathspecs. The test requires NTFS or ReFS and at least two processors.'
	return
}

function Assert-Range([string]$Step, [string]$Kind, [int]$Reason = 1) {
	$literal = Get-FastGitTraceValue $trace 'directory/broad_literal_min'
	$glob = Get-FastGitTraceValue $trace 'directory/broad_glob_min'
	$attempted = Get-FastGitTraceValue $trace 'directory/prefetch_attempted'
	$fallback = Get-FastGitTraceValue $trace 'directory/fallback'
	$published = Get-FastGitTraceValue $trace 'directory/published'
	$detail = "$Step literal=$literal glob=$glob attempted=$attempted fallback=$fallback published=$published"
	if ($fallback -ne $Reason -or (Get-FastGitTraceValue $trace 'directory/hit') -or
		(Get-FastGitTraceValue $trace 'directory/listings_ticket') -or
		(Get-FastGitTraceValue $trace 'directory/listings_available') -or
		($Reason -eq 1 -and $published -ne 1) -or ($Reason -eq 11 -and $null -ne $published)) {
		throw "Expected a cold writable walk. $detail"
	}
	if (!$Kind) {
		if ($literal -or $glob -or $attempted -or (Get-FastGitTraceValue $trace 'directory/listings_saved')) {
			throw "Unexpected speculative work. $detail"
		}
		return
	}
	$read = Get-FastGitTraceValue $trace 'directory/prefetched'
	$unused = Get-FastGitTraceValue $trace 'directory/prefetch_unused'
	# The two similar roots may pass Git's early pruning. The unrelated
	# q subtree must never be predicted for either broad query.
	if (($Kind -eq 'literal' -and ($literal -ne 521 -or $glob)) -or
		($Kind -eq 'glob' -and ($glob -ne 521 -or $literal)) -or
		$attempted -gt 530 -or $attempted -lt 512 -or $null -eq $unused -or $read - $unused -lt 512) {
		throw "Expected parallel reads of the selected roots. $detail read=$read unused=$unused"
	}
}

function Test-Range([string]$Step, [string[]]$Paths, [string]$Kind) {
	# Retire previous views and raw pages before measuring a new plan.
	[File]::AppendAllText($exclude, "# $Step`n")
	$names = @(Invoke-CheckedListing ($status + $Paths) $Step)
	Assert-Range $Step $Kind
	if ($Kind -and ($names -join '|') -cne '?? p00/1/visible|?? p14/Leaf/visible') {
		throw "Unexpected names for $Step. $names"
	}
}

function Test-Unavailable([string[]]$Paths) {
	# As in DirectoryFallback, deny the service a new index read only
	# after tracked checks. Use core.fscache without a test override.
	$command = $status + $Paths
	[File]::WriteAllText($trace, '')
	Initialize-ListingGate
	$result = @{ handle = $null }
	[ListingGate]::Run($exclude, {
		param($reading, $lease)
		try {
			$result.actual = Invoke-Program $client $command -Environment @{ GIT_TRACE2_EVENT = $trace } -ExpectedExit -1 -OnStarted {
				try {
					if (!$reading.WaitOne(5000) -or ![File]::Exists("$index.lock")) { throw 'Expected a writable status at exclude setup' }
					$result.handle = [File]::Open($index, 'Open', 'Write', 'ReadWrite,Delete')
				} finally { $lease.Dispose() }
			}
		} finally { if ($result.handle) { $result.handle.Dispose() } }
	})
	Assert-ListingIndex 'FastGit unavailable'
	$expected = Invoke-Program $Git $command
	Assert-ListingIndex 'Git unavailable'
	Assert-ProgramEqual $result.actual $expected unavailable
	Assert-Range unavailable glob 11
}

$sandbox = New-TestSandbox
$repo = "$sandbox/tree"
$index = "$repo/.git/index"
$exclude = "$repo/.git/info/exclude"
$trace = "$sandbox/status.jsonl".Replace('\', '/')
$status = 'status', '-z', '-uall', '--'
$half = 'p00', 'p01', 'p02', 'p13'
$broad = $half + 'p14'
$patterns = 'p0[0-2]/*', 'p1[34]/*'
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '--template=', '-b', 'main')
	[File]::AppendAllLines("$repo/.git/config", [string[]]@(
		'[core]', 'fscache = true', 'ignoreCase = true', 'preloadIndex = true', 'fsmonitor = false',
		'untrackedCache = false', 'autocrlf = false', '[gc]', 'auto = 0', '[maintenance]', 'auto = false'
	))
	[void][Directory]::CreateDirectory("$repo/.git/info")
	[File]::WriteAllText($exclude, "*.tmp`n")
	$old = [DateTime]::UtcNow.AddMinutes(-10)
	# Four roots cover exactly 520 of 1040 entries. p13- and p130 sort
	# on either side of p13/. Even q alone clears the 512-page minimum.
	foreach ($branch in $broad + 'p13-', 'p130', 'q') {
		$count = if ($branch -in $half) { 130 } elseif ($branch -eq 'q') { 517 } else { 1 }
		for ($i = 1; $i -le $count; $i++) {
			$path = if ($branch -eq 'p14') { "$repo/p14/Leaf" } else { "$repo/$branch/$i" }
			[void][Directory]::CreateDirectory($path)
			[File]::WriteAllText("$path/tracked", 'base')
			[File]::SetLastWriteTimeUtc("$path/tracked", $old)
		}
	}
	$null = Invoke-Program $Git @('add', '-A')
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')
	foreach ($leaf in 'p00/1', 'p14/Leaf', 'p130/1', 'q/1') { [File]::WriteAllText("$repo/$leaf/visible", 'new') }
	[File]::WriteAllText("$repo/p13/1/hidden.tmp", 'ignored')
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$null = Invoke-CheckedListing @('--no-optional-locks', 'status', '-z', '-uno') warm
	$before = Get-Stats -Wait
	if (!$before.running -or !$before.watching -or $before.directoryMisses) { throw 'Expected tracked-only warmup' }

	Test-Range 'five roots' $broad literal
	Test-Range 'two glob prefixes' $patterns glob
	Test-Unavailable $patterns
	Test-Range 'exact half and similar names' $half
	Test-Range 'duplicate root' @('q', 'q')
	Test-Range 'single narrow glob' @('q*')
	Test-Range 'overlapping glob prefixes' @('q*', 'q[0-9]*')
	Test-Range 'excluded root' ($broad + ':(exclude)p14')
	# The top-level spelling still agrees, but the last indexed
	# descendant cannot establish a majority for either nested path.
	[Directory]::Move("$repo/p14/Leaf", "$sandbox/nested")
	[Directory]::Move("$sandbox/nested", "$repo/p14/LEAF")
	Test-Range 'nested case-only rename' ($half + 'p14/Leaf')
	Test-Range 'nested glob prefix' ($half + 'p14/Leaf/*')
	[Directory]::Move("$repo/p14", "$sandbox/parked")
	[Directory]::Move("$sandbox/parked", "$repo/P14")
	Test-Range 'case-only rename' $broad
	Write-Host 'Writable status directory pathspecs and local fallback passed.'
} finally {
	Remove-TestSandbox @($repo)
}
