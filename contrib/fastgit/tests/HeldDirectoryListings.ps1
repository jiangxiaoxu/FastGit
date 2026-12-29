#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if ([DriveInfo]::new([Path]::GetTempPath()).DriveFormat -ne 'ReFS' -or [Environment]::ProcessorCount -lt 2) {
	Write-Output 'Skipping held directory listings. The test requires ReFS and at least two processors.'
	return
}
$client = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = (Get-Item -LiteralPath "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe").FullName
$Git = (Get-Item -LiteralPath $Git).FullName
if ($Git -eq $client) { throw 'Use official Git as the reference' }

if (!('ListingDirectoryReader' -as [type])) {
	Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class ListingDirectoryReader
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, int flags, IntPtr template);

    public static SafeFileHandle Open(string path)
    {
        const int backupSemantics = 0x02000000, listAndReadAttributes = 0x81;
        var handle = CreateFileW(path, listAndReadAttributes, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception();
        return handle;
    }

    public static bool CanProbe()
    {
        var kernel = NativeLibrary.Load("kernel32.dll");
        try { return NativeLibrary.TryGetExport(kernel, "GetFileInformationByName", out _); }
        finally { NativeLibrary.Free(kernel); }
    }
}
'@
}

function Initialize-ListingSource([string]$Origin, [string]$Step) {
	# Clear both exact views and any raw pages from the tracked warmup.
	[File]::AppendAllText("$repo/.git/info/exclude", "# $step`n")
	if ($Origin -eq 'raw') {
		# Skip speculative prefetch in this one seed. Status can
		# then capture even the mixed victim page from Git's FSCache.
		$null = Invoke-CheckedListing $status "seed $step"
		$saved = Get-FastGitTraceValue $trace 'directory/listings_saved'
		if ($saved -ne $pages -or (Get-FastGitTraceValue $trace 'directory/published') -ne 1 -or
			(Get-FastGitTraceValue $trace 'directory/prefetch_attempted')) {
			throw "$step expected all $pages mixed and pure pages, saved $saved"
		}
	}
}

function Test-SiblingChanges([string]$Origin) {
	$step = "$Origin changed siblings"
	Initialize-ListingSource $Origin $step
	$first = 'tree/Peer/10/fresh'
	$second = 'tree/Peer/11/late'
	$names = @(Invoke-CheckedListing $query $step {
		# Wake the stream on mixed pages. The next two pages were
		# purely tracked, so lending either old listing loses a name.
		[File]::AppendAllText("$repo/tree/Peer/1/changed", 'x')
		[File]::AppendAllText("$repo/tree/Right/1/control", 'x')
		[File]::WriteAllText("$repo/$first", 'first')
		[File]::WriteAllText("$repo/$second", 'second')
	} -Source $Origin)
	$local = Get-FastGitTraceValue $trace 'directory/prefetched'
	$raw = Get-FastGitTraceValue $trace 'directory/listings_available'
	$prefix = if ($Origin -eq 'raw') { 'directory/listings_' } else { 'directory/prefetch_' }
	$expired = Get-FastGitTraceValue $trace ($prefix + 'expired')
	$affected = Get-FastGitTraceValue $trace ($prefix + 'invalidated')
	# Both groups and their common root must see the edits. Even if a
	# parent change revokes all of Peer, Right keeps its 255 other leaves.
	if ($names -cnotcontains $first -or $names -cnotcontains $second -or
		$affected -lt 3 -or $expired -lt 2 -or $expired -gt 255 -or
		($Origin -eq 'raw' -and ($raw -ne $pages -or $local)) -or
		($Origin -eq 'local' -and ($local -ne $pages -or $raw))) {
		throw "$step local=$local shared=$raw affected=$affected expired=$expired"
	}
	[File]::Delete("$repo/$first")
	[File]::Delete("$repo/$second")
}

function Test-Unlink([string]$Origin, [bool]$Peer, [switch]$Tree) {
	$step = "$Origin peer=$Peer tree=$Tree"
	$path = if ($Tree) { 'tree/Target/2/unit/victim' } else { 'tree/Target/1/victim' }
	if ($Tree) {
		# Keep the indexed prefix, but leave only the untracked victim
		# on disk. Its parent is the sole child directory of Target/2.
		[void][Directory]::CreateDirectory($unit)
		[File]::Delete("$unit/anchor")
	}
	[File]::WriteAllText("$repo/$path", 'held')
	Initialize-ListingSource $Origin $step
	$before = Invoke-Program $Git $query -Environment $options
	Assert-ListingIndex "before $step"
	if ([Text.Encoding]::UTF8.GetString($before.Stdout).Split([char]0) -cnotcontains $path) {
		throw "Expected a visible name before $step"
	}
	$dirReader = if ($Tree) { [ListingDirectoryReader]::Open($unit) }
	$held = $null
	try {
		$held = [File]::OpenHandle("$repo/$path", [FileMode]::Open, [FileAccess]::Read, [FileShare]'ReadWrite,Delete')
		$names = @(Invoke-CheckedListing $query "held $step" {
			# ReFS may release the name before the last close. Looking up
			# the path or enumerating its parent can itself wake the watch.
			[File]::Delete("$repo/$path")
			# Reusing the stale parent could make Git open unit/ again
			# and emit an extra "could not open directory" on stderr.
			if ($Tree) { [Directory]::Delete($unit) }
			if ($Peer) { [File]::AppendAllText("$repo/tree/Peer/1/changed", 'x') }
		} -Source $Origin)
		if ($names -ccontains $path -or [RandomAccess]::GetLength($held) -ne 4) {
			throw "Expected an unlinked file with an open reader for $step"
		}
	} finally {
		if ($held) { $held.Dispose() }
		if ($dirReader) { $dirReader.Dispose() }
	}
	$local = Get-FastGitTraceValue $trace 'directory/prefetched'
	$raw = Get-FastGitTraceValue $trace 'directory/listings_available'
	if ($Origin -eq 'raw') {
		$used = Get-FastGitTraceValue $trace 'directory/listings_reused'
		$rechecked = Get-FastGitTraceValue $trace 'directory/listings_rechecked'
		$probes = Get-FastGitTraceValue $trace 'directory/listings_child_probes'
	} else {
		$used = $local - (Get-FastGitTraceValue $trace 'directory/prefetch_unused')
		$rechecked = Get-FastGitTraceValue $trace 'directory/prefetch_rechecked'
		$probes = Get-FastGitTraceValue $trace 'directory/prefetch_child_probes'
	}
	# A missing page or an alternate source could conceal a stale name.
	# Allow the entire held branch to be lost, even with a peer edit.
	if (($Origin -eq 'raw' -and ($raw -ne $pages -or $local)) -or
		($Origin -eq 'local' -and ($local -ne $pages -or $raw)) -or
		$used -lt 256 -or ($Peer -and $used -lt 3 * 256 - 2) -or
		$rechecked -lt 1 -or $probes -ne [int][ListingDirectoryReader]::CanProbe()) {
		throw "$step local=$local shared=$raw used=$used rechecked=$rechecked child probes=$probes"
	}
	# Each borrowed leaf supplies exactly one tracked anchor. Only Target/2
	# can lend a single directory without an anchor. A mixed or expired
	# page must not certify the subsequent ordinary directory stream.
	$reused = Get-FastGitTraceValue $trace 'directory/tracked_lookups_reused'
	if ($reused -lt ($used - 1) -or $reused -gt $used) {
		throw "$step reused $reused tracked lookups from $used borrowed listings"
	}
	Write-Host "$step used $used/$pages, reused $reused tracked lookups and rechecked $rechecked listings with $probes child probes."
	$null = Invoke-CheckedListing $query "closed $step"
}

function Test-UntrackedRecheck {
	# Git wrote UNTR before the tracked warmup. Populate RAW1 with an
	# independent query, leaving both UNTR keys cold.
	$read = @('--no-optional-locks') + $untracked
	$null = Invoke-CheckedListing $status 'seed UNTR recheck'
	$null = Invoke-CheckedListing $read 'read-only UNTR recheck'
	$local = Get-FastGitTraceValue $trace 'directory/reopen_local'
	$rechecked = Get-FastGitTraceValue $trace 'directory/listings_rechecked'
	$hits = Get-FastGitTraceValue $trace 'directory/untracked_cache'
	if ($local -ne 5 -or $local -gt $rechecked -or $hits -lt 1000) {
		throw "Expected fresh rule lookups for all multi-child parents, got $local/$rechecked, hits=$hits"
	}
	$null = Invoke-CheckedListing $untracked 'writable UNTR recheck'
	if ((Get-FastGitTraceValue $trace 'directory/reopen_local') -ne $local -or
		(Get-FastGitTraceValue $trace 'directory/untracked_encoded') -ne ($pages + 1) -or
		(Get-FastGitTraceValue $trace 'directory/published') -ne 1) {
		throw 'Expected unchanged UNTR and a complete writable view'
	}
	$null = Invoke-CheckedListing $untracked 'repeat writable UNTR'
	if ((Get-FastGitTraceValue $trace 'directory/hit') -ne 1 -or
		(Get-FastGitTraceValue $trace 'directory/untracked_verified') -ne ($pages + 1)) {
		throw 'Expected the next writer to reuse the verified UNTR view'
	}

	# Retire both keys without changing the exclude bytes stored in UNTR.
	# Restore the parent's timestamp so the new .gitignore, not an
	# obvious stat change, invalidates its 256 leaves. Give one child
	# a distinct time so stock Git can also find the visible name.
	[File]::SetLastWriteTimeUtc("$repo/.git/info/exclude", $old)
	$null = Invoke-CheckedListing $status 'seed changed UNTR parent'
	$parent = "$repo/tree/Left"
	$before = [Directory]::GetLastWriteTimeUtc($parent)
	$names = @(Invoke-CheckedListing $read 'new local ignore file' {
		[File]::WriteAllText("$parent/.gitignore", "/hidden`n")
		[File]::WriteAllText("$parent/hidden", 'hidden')
		[File]::WriteAllText("$parent/1/visible", 'visible')
		[Directory]::SetLastWriteTimeUtc("$parent/1", $old)
		[Directory]::SetLastWriteTimeUtc($parent, $before)
	} -Source raw)
	if ($names -cnotcontains '?? tree/Left/1/visible' -or $names -ccontains '?? tree/Left/hidden' -or
		(Get-FastGitTraceValue $trace 'directory/reopen_local') -ne ($local - 1) -or
		(Get-FastGitTraceValue $trace 'directory/untracked_cache') -ne (3 * 256) -or
		(Get-FastGitTraceValue $trace 'directory/published') -ne 0) {
		throw "Expected fresh rules for the changed parent and local reads for its siblings. $names"
	}
	foreach ($name in '.gitignore', 'hidden', '1/visible') { [File]::Delete("$parent/$name") }
	Write-Host "Reused $local new ReFS rule lookups in both UNTR walks and rejected the changed parent."
}

$sandbox = New-TestSandbox
$repo = "$sandbox/tree"
$unit = "$repo/tree/Target/2/unit"
$index = "$repo/.git/index"
$trace = "$sandbox/held.jsonl".Replace('\', '/')
$options = @{ GIT_TEST_FSCACHE = '1' }
# A separate exact key forces the second query to consume RAW1.
$query = '--no-optional-locks', 'ls-files', '-oz', '--exclude-standard', '-x', '/unused/'
$status = '--no-optional-locks', '-c', 'core.preloadIndex=false', 'status', '--porcelain=v1', '-z', '-uall'
$untracked = '-c', 'core.untrackedCache=true', '-c', 'status.showUntrackedFiles=all', 'status', '-z', '-uall'
$pages = 1 + 4 * (1 + 256) + 1
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '--template=', '-b', 'main')
	[File]::AppendAllLines("$repo/.git/config", [string[]]@(
		'[core]', 'fscache = true', 'ignoreCase = true', 'preloadIndex = true', 'fsmonitor = false',
		'untrackedCache = false', 'autocrlf = false', '[gc]', 'auto = 0', '[maintenance]', 'auto = false'
	))
	[File]::WriteAllText("$repo/.gitignore", "# gate`n")
	# Avoid an empty clean baseline and a second rebuild when the
	# fixture and the index are created within the same timestamp tick.
	$old = [DateTime]::UnixEpoch.AddYears(50)
	[File]::SetLastWriteTimeUtc("$repo/.gitignore", $old)
	[File]::SetLastWriteTimeUtc("$repo/.git/config", $old)
	[void][Directory]::CreateDirectory("$repo/.git/info")
	[File]::WriteAllText("$repo/.git/info/exclude", "/tree/Left/.gitignore`n")
	# A single top reaches both the directory and index-sampling thresholds.
	foreach ($group in 'Left', 'Peer', 'Right', 'Target') {
		foreach ($i in 1..256) {
			$leaf = "$repo/tree/$group/$i"
			if ($group -eq 'Target' -and $i -eq 2) { $leaf = $unit }
			[void][Directory]::CreateDirectory($leaf)
			[File]::WriteAllText("$leaf/anchor", "base`n")
			[File]::SetLastWriteTimeUtc("$leaf/anchor", $old)
		}
	}
	$null = Invoke-Program $Git @('add', '-A')
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')
	$null = Invoke-Program $Git $untracked -Environment $options
	# Move the index past Git's racy second without changing any ReFS
	# directory's write time relative to its change time.
	[File]::SetLastWriteTimeUtc($index, [File]::GetLastWriteTimeUtc($index).AddSeconds(2))
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$null = Invoke-CheckedListing @('--no-optional-locks', '-c', 'core.fscache=false', 'status', '--porcelain=v1', '-z', '-uno') 'warm'
	$ready = Get-Stats -Wait
	if (!$ready.running -or !$ready.watching -or $ready.rebuilding -or $ready.indexEntries -ne 1025) {
		throw 'Missing tracked-only warmup'
	}
	if ($ready.journal) { Test-UntrackedRecheck }
	[File]::WriteAllText("$repo/tree/Peer/1/changed", 'initial')
	[File]::WriteAllText("$repo/tree/Right/1/control", 'visible')
	foreach ($branch in 'local', 'raw') { Test-SiblingChanges $branch }
	foreach ($peer in $true, $false) {
		foreach ($branch in 'local', 'raw') { Test-Unlink $branch $peer }
	}
	# A deferred close of both names can force a service rebuild.
	# Finish the case that requires a published snapshot first.
	Test-Unlink 'raw' $false -Tree
	$null = Get-Stats -Wait
	Test-Unlink 'local' $false -Tree
	Write-Host 'Held ReFS unlinks during local and shared directory reads passed.'
} finally {
	Remove-TestSandbox @($repo)
}
