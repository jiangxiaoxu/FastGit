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
	Write-Output 'Skipping directory fallback. The test requires NTFS or ReFS and at least two processors.'
	return
}

function Assert-Fallback([string]$Step, [int]$Reason, [string]$Source, [string]$Path = $trace) {
	$actual = Get-FastGitTraceValue $Path 'directory/fallback'
	$ticket = Get-FastGitTraceValue $Path 'directory/listings_ticket'
	$reused = Get-FastGitTraceValue $Path 'directory/listings_reused'
	$attempted = Get-FastGitTraceValue $Path 'directory/prefetch_attempted'
	$read = Get-FastGitTraceValue $Path 'directory/prefetched'
	$unused = Get-FastGitTraceValue $Path 'directory/prefetch_unused'
	$detail = "$Step fallback=$actual ticket=$ticket reused=$reused attempted=$attempted read=$read unused=$unused"
	Write-Verbose $detail
	if ($actual -ne $Reason -or (Get-FastGitTraceValue $Path 'directory/hit') -or
		$null -ne (Get-FastGitTraceValue $Path 'directory/published')) {
		throw "Expected a native walk without an exact directory view. $detail"
	}
	switch ($Source) {
		'cold' {
			if ($reused -or $read - $unused -lt 512 -or $null -eq $unused) {
				throw "Expected a cold parallel read. $detail"
			}
		}
		'shared' {
			if (!$ticket -or $reused -lt 512 -or $attempted) {
				throw "Expected borrowed pages to displace local reads. $detail"
			}
		}
		'native' {
			if ($ticket -or $attempted) { throw "Unexpected speculative reads. $detail" }
		}
	}
}

function Test-RebuildReaders {
	# A full FSMonitor response leaves Git's merged preload cache empty.
	# The first status can lend raw names to a different display mode.
	$direct = @('-c', 'core.fsmonitor=.git/full', '-c', 'core.fsmonitorHookVersion=2') + $status
	$names = @(Invoke-CheckedListing $direct cold)
	if (($names -join '|') -cne '?? tree/1/visible|?? tree/3/loose/') { throw "Cold names: $names" }
	Assert-Fallback cold 10 cold
	$null = Invoke-CheckedListing ($direct + '--', 'tree/1') narrow
	Assert-Fallback narrow 10 native
	$null = Invoke-CheckedListing (@('-c', 'core.untrackedCache=true') + $status) UNTR
	Assert-Fallback UNTR 10 native
	if ($null -eq (Get-FastGitTraceValue $trace 'directory/inline_leaves')) {
		throw 'Expected Git to retain its on-disk untracked cache'
	}

	# Wait until the new reader has the pages but has not opened them.
	# It must discover the local rule and both files on a formerly clean
	# page. Put them back before allowing the owner's native walk to run.
	$leaf = "$repo/tree/4"
	try {
		$names = @(Invoke-CheckedListing ($direct + '-uall') shared {
			[File]::WriteAllText("$leaf/.gitignore", "/.gitignore`n/hidden`n")
			[File]::WriteAllText("$leaf/hidden", 'ignored')
			[File]::WriteAllText("$leaf/late", 'visible')
		} -Source raw)
		if (($names -join '|') -cne '?? tree/1/visible|?? tree/3/loose/inside|?? tree/4/late') {
			throw "Unexpected expanded names $names"
		}
		Assert-Fallback shared 10 shared
	} finally {
		foreach ($name in 'late', 'hidden', '.gitignore') { [File]::Delete("$leaf/$name") }
	}
}

function Test-Unavailable([string]$Step) {
	# Git has finished its tracked checks by the first global ignore read.
	# A write handle without any writes prevents the service reopening
	# the index with FileShare.Read | FileShare.Delete for directory Begin.
	[File]::WriteAllText($trace, '')
	$result = @{ handle = $null }
	[ListingGate]::Run($exclude, {
		param($reading, $lease)
		try {
			$result.actual = Invoke-Program $client $status -Environment $options -ExpectedExit -1 -OnStarted {
				try {
					if (!$reading.WaitOne(5000)) { throw "No exclude read for $Step" }
					$result.handle = [File]::Open($index, 'Open', 'Write', 'ReadWrite,Delete')
				} finally { $lease.Dispose() }
			}
		} finally { if ($result.handle) { $result.handle.Dispose() } }
	})
	Assert-ListingIndex "FastGit $Step"
	$expected = Invoke-Program $Git $status -Environment @{ GIT_TEST_FSCACHE = '1' }
	Assert-ListingIndex "Git $Step"
	Assert-ProgramEqual $result.actual $expected $Step
	$source = if ($Step -eq 'borrow' -and (Get-FastGitTraceValue $trace 'directory/listings_ticket')) {
		'shared'
	} else { 'cold' }
	Assert-Fallback $Step 11 $source
}

$sandbox = New-TestSandbox
$repo = "$sandbox/tree"
$index = "$repo/.git/index"
$exclude = "$repo/.git/info/exclude"
$status = '--no-optional-locks', 'status', '--porcelain=v1', '-z'
$trace = "$sandbox/reader.jsonl".Replace('\', '/')
$options = @{ GIT_TEST_FSCACHE = '1'; GIT_TRACE2_EVENT = $trace }
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '--template=', '-b', 'main')
	[File]::AppendAllLines("$repo/.git/config", [string[]]@(
		'[core]', 'fscache = true', 'ignoreCase = true', 'preloadIndex = true', 'fsmonitor = false',
		'untrackedCache = false', 'autocrlf = false', '[gc]', 'auto = 0', '[maintenance]', 'auto = false'
	))
	[void][Directory]::CreateDirectory("$repo/.git/info")
	[File]::WriteAllText($exclude, "/.gitignore`n")
	[File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
	[File]::WriteAllText("$repo/.git/full", "#!/bin/sh`nprintf 'token\0/\0'`n")
	$old = [DateTime]::UtcNow.AddMinutes(-10)
	# Leave one unaffected branch even if the entire edited branch expires.
	foreach ($branch in 'tree', 'peer') {
		for ($i = 0; $i -lt 512; $i++) {
			[void][Directory]::CreateDirectory("$repo/$branch/$i")
			[File]::WriteAllText("$repo/$branch/$i/tracked", 'base')
			[File]::SetLastWriteTimeUtc("$repo/$branch/$i/tracked", $old)
		}
	}
	$null = Invoke-Program $Git @('add', '--', 'tree', 'peer')
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')
	[File]::WriteAllText("$repo/tree/1/visible", 'new')
	[File]::WriteAllText("$repo/tree/2/hidden.tmp", 'ignored')
	[void][Directory]::CreateDirectory("$repo/tree/3/loose")
	[File]::WriteAllText("$repo/tree/3/loose/inside", 'nested')
	$null = Invoke-Program $Git @('-c', 'core.untrackedCache=true', 'status', '--porcelain=v1', '-z')
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$null = Invoke-CheckedListing @('ls-files', '--stage', '-z') seed
	$seed = Get-Stats -Wait
	if (!$seed.journal) {
		Write-Output 'Skipping directory fallback. A live journal is required.'
		return
	}

	# Pause only the owner between preload and traversal. Its private
	# exclude file leaves the other readers free to walk the same tree.
	Initialize-ListingGate
	$rule = "$sandbox/owner.exclude".Replace('\', '/')
	[File]::WriteAllText($rule, "# owner`n")
	$owner = @('-c', "core.excludesFile=$rule") + $status
	$ownerTrace = "$sandbox/owner.jsonl".Replace('\', '/')
	$result = @{}
	[ListingGate]::Run($rule, {
		param($reading, $lease)
		$result.actual = Invoke-Program $client $owner -Environment @{
			GIT_TEST_FSCACHE = '1'; GIT_TRACE2_EVENT = $ownerTrace
		} -OnStarted {
			try {
				if (!$reading.WaitOne(5000)) { throw 'No owner rule read' }
				Test-RebuildReaders
			} finally { $lease.Dispose() }
		}
	})
	Assert-ListingIndex 'FastGit owner'
	Assert-ProgramEqual $result.actual (Invoke-Program $Git $owner -Environment @{ GIT_TEST_FSCACHE = '1' }) owner
	Assert-ListingIndex 'Git owner'
	Assert-Fallback owner 10 native $ownerTrace
	if (!(Get-FastGitTraceValue $ownerTrace 'tracked/fscache')) { throw 'Expected a native preload' }
	$done = Get-Stats -Wait
	if ($done.pid -ne $seed.pid -or $done.cleanEntries -ne 1024) {
		throw "Expected a completed tracked rebuild. $($done | ConvertTo-Json -Compress)"
	}

	Test-Unavailable borrow
	[File]::AppendAllText($exclude, "/tree/1/visible`n")
	[File]::WriteAllText("$repo/tree/2/late", 'added')
	Test-Unavailable changed
	Write-Host 'Read-only status directory fallbacks passed.'
} finally {
	Remove-TestSandbox @($repo)
}
