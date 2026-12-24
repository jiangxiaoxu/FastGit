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
if ([DriveInfo]::new([Path]::GetTempPath()).DriveFormat -ne 'NTFS' -or [Environment]::ProcessorCount -lt 2) {
	Write-Output 'Skipping scoped directory watches. The test requires NTFS and at least two processors.'
	return
}

function Assert-Watches([string]$Step) {
	$ready = Get-FastGitTraceValue $trace 'directory/prefetched'
	$accepted = Get-FastGitTraceValue $trace 'directory/prefetch_accepted'
	$stage = Get-FastGitTraceValue $trace 'directory/prefetch_stage'
	$unused = Get-FastGitTraceValue $trace 'directory/prefetch_unused'
	$raw = Get-FastGitTraceValue $trace 'directory/listings_reused'
	if ($ready -ne $pages -or $accepted -ne $ready -or $stage -ne 3 -or
		(Get-FastGitTraceValue $trace 'directory/listings_available') -ne $pages -or
		(Get-FastGitTraceValue $trace 'directory/prefetch_skipped') -ne 0 -or
		(Get-FastGitTraceValue $trace 'directory/prefetch_watch_error') -or
		(Get-FastGitTraceValue $trace 'directory/listings_watch_error') -or
		(Get-FastGitTraceValue $trace 'directory/listings_scope_failures') -or
		(Get-FastGitTraceValue $trace 'directory/prefetch_scope_failures')) {
		throw "$Step expected invalidation at borrow. Ready $ready, accepted $accepted, stage $stage"
	}
	foreach ($source in 'prefetch', 'listings') {
		$prefix = "directory/${source}_"
		$subgroups = Get-FastGitTraceValue $trace ($prefix + 'subscopes')
		$covered = Get-FastGitTraceValue $trace ($prefix + 'covered')
		$expired = Get-FastGitTraceValue $trace ($prefix + 'expired')
		$invalid = Get-FastGitTraceValue $trace ($prefix + 'invalidated')
		$scoped = Get-FastGitTraceValue $trace ($prefix + 'scoped_used')
		$used = if ($source -eq 'prefetch') { $ready - $unused } else { $raw }
		# Replacing Base/Axis can also notify a modification of Base.
		# In that case its children must all fall back, but Direct is safe.
		if ($subgroups -lt 4 -or $covered -lt 3 * $leaves + $direct -or $expired -lt 1 -or
			$invalid -lt 1 -or $scoped -ne $used -or
			($Step -eq 'leaf' -and $used -lt 2 * $leaves + $direct) -or
			($Step -eq 'cross' -and $used -lt $leaves + $direct) -or
			($Step -eq 'self' -and $used -lt 3 * $leaves) -or
			($Step -eq 'nested' -and $used -lt $direct) -or
			($Step -eq 'ancestor' -and $used -ne $direct + 1) -or
			($Step -eq 'top' -and $used -ne 0)) {
			throw "$Step $source subgroups=$subgroups covered=$covered expired=$expired invalid=$invalid scoped=$scoped used=$used"
		}
	}
	Write-Host "$Step reused $($ready - $unused)/$pages local and $raw/$pages shared pages."
}

$sandbox = New-TestSandbox
$repo = "$sandbox/tree"
$trace = "$sandbox/walk.jsonl".Replace('\', '/')
$index = "$repo/.git/index"
$roots = 'local', 'shared'
$leaves = 352
$direct = 64
$pages = 2 + 3 * (1 + $leaves) + 2 + (1 + $direct)
$query = '--no-optional-locks', 'ls-files', '-oz', '--exclude-standard'
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '--template=', '-b', 'main')
	[File]::AppendAllLines("$repo/.git/config", [string[]]@(
		'[core]', 'fscache = true', 'ignoreCase = true', 'preloadIndex = true', 'fsmonitor = false',
		'untrackedCache = false', 'autocrlf = false', '[gc]', 'auto = 0', '[maintenance]', 'auto = false'
	))
	[File]::WriteAllText("$repo/.gitignore", "# root`n")
	[void][Directory]::CreateDirectory("$repo/.git/info")
	[File]::WriteAllText("$repo/.git/info/exclude", "# initial`n")
	foreach ($branch in $roots) {
		# Prefixes sorting on either side of Axis/ must remain distinct,
		# including in the front-coded RAW1 stream. Tiny has no own watch.
		foreach ($name in 'Base/Axis-', 'Base/Axis', 'Base/Axis0', 'Base/Tiny', 'Direct') {
			$count = switch ($name) { 'Base/Tiny' { 1 } 'Direct' { $direct } default { $leaves } }
			foreach ($i in 1..$count) {
				$path = "$repo/$branch/$name/$i"
				[void][Directory]::CreateDirectory($path)
				[File]::WriteAllText("$path/tracked", "base`n")
			}
		}
	}
	# With the tracked root rule, local now has exactly one more entry
	# than all other paths combined. Both roots have the same page count.
	[File]::WriteAllText("$repo/local/Direct/2/extra-one", "one`n")
	[File]::WriteAllText("$repo/local/Direct/2/extra-two", "two`n")
	$null = Invoke-Program $Git @('add', '-A')
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')
	foreach ($branch in $roots) {
		[File]::WriteAllText("$repo/$branch/Base/Axis/1/old", 'before')
		[File]::WriteAllText("$repo/$branch/Base/Axis0/1/hide", 'before')
		[File]::WriteAllText("$repo/$branch/Base/Tiny/1/old", 'before')
		[File]::WriteAllText("$repo/$branch/Direct/1/old", 'before')
	}
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$null = Invoke-CheckedListing @('--no-optional-locks', '-c', 'core.fscache=false', 'status', '--porcelain=v1', '-z', '-uno') 'warm'
	$before = Get-Stats -Wait
	if (!$before.running -or !$before.watching -or $before.rebuilding -or $before.directoryMisses) {
		throw 'Expected tracked-only warmup before the first listing'
	}
	foreach ($step in 'leaf', 'cross', 'self', 'nested', 'ancestor', 'top') {
		# info/exclude invalidates every view. A local .gitignore edit
		# can leave unrelated raw pages and a partial exact view intact.
		[File]::AppendAllText("$repo/.git/info/exclude", "# $step`n")
		$null = Invoke-CheckedListing ($query + '-x', '/local/') "seed $step"
		$saved = Get-FastGitTraceValue $trace 'directory/listings_saved'
		$published = Get-FastGitTraceValue $trace 'directory/published'
		$missing = Get-FastGitTraceValue $trace 'directory/prefetch_missing_exclude'
		if ($saved -ne $pages -or $published -ne 1 -or $missing -lt 1) {
			$reused = Get-FastGitTraceValue $trace 'directory/listings_available'
			throw "Failed to seed $pages shared listings for $step. Saved $saved, published $published, available $reused, missing rules $missing"
		}
		$suffix = @{ self = '/Direct'; nested = '/Base/Axis'; ancestor = '/Base'; top = '' }[$step]
		$target = if ($step -eq 'self') { 'Direct/1' } else { 'Base/Axis/1' }
		$names = @(Invoke-CheckedListing $query $step {
			foreach ($branch in $roots) {
				$axis = "$repo/$branch/$target"
				if ($step -eq 'leaf') {
					[File]::WriteAllText("$axis/.gitignore", "old`n")
					[File]::Move("$repo/$branch/Base/Tiny/1/old", "$repo/$branch/Base/Tiny/1/new")
				} elseif ($step -eq 'cross') {
					# Complete the initial read in Axis. Both rename ends
					# and a later rule in Axis0 must still be observed.
					$next = "$repo/$branch/Base/Axis0/1"
					[File]::AppendAllText("$axis/old", 'changed')
					[File]::Move("$axis/old", "$next/crossed")
					[File]::WriteAllText("$next/.gitignore~", "hide`n")
					[File]::Move("$next/.gitignore~", "$next/.gitignore")
				} else {
					# Holding a directory handle below the target can itself
					# prevent this rename, even with FILE_SHARE_DELETE.
					[Directory]::Move("$repo/$branch$suffix", "$sandbox/parked-$branch")
					[void][Directory]::CreateDirectory($axis)
				}
				[File]::WriteAllText("$axis/fresh", 'after')
			}
		})
		Assert-Watches $step
		foreach ($branch in $roots) {
			$axis = "$branch/$target"
			if ($names -cnotcontains "$axis/fresh" -or $names -ccontains "$axis/old") {
				throw "Missing replacement or stale name in $step $branch"
			}
			if ($step -eq 'leaf') {
				[File]::Delete("$repo/$axis/.gitignore")
				[File]::Delete("$repo/$axis/fresh")
				[File]::Move("$repo/$branch/Base/Tiny/1/new", "$repo/$branch/Base/Tiny/1/old")
			} elseif ($step -eq 'cross') {
				$next = "$branch/Base/Axis0/1"
				if ($names -cnotcontains "$next/crossed" -or $names -ccontains "$next/hide") {
					throw "Missing rename or stale rule in $step $branch"
				}
				[File]::Delete("$repo/$axis/fresh")
				[File]::Delete("$repo/$next/.gitignore")
				[File]::Move("$repo/$next/crossed", "$repo/$axis/old")
			} else {
				[Directory]::Move("$repo/$branch$suffix", "$sandbox/replacement-$step-$branch")
				[Directory]::Move("$sandbox/parked-$branch", "$repo/$branch$suffix")
			}
		}
	}
	$null = Invoke-CheckedListing $query 'restored'

	# A clean Axis-/ page must not certify Axis/ or its descendants.
	# Changing the query key makes Git ask for shared pages again.
	[File]::AppendAllText("$repo/.git/info/exclude", "# prefixes`n")
	$shared = $query + '-x', '/local/'
	$null = Invoke-CheckedListing $shared 'seed shared prefixes'
	[File]::Move("$repo/shared/Base/Axis/1/old", "$repo/shared/Base/Axis/10/new")
	$names = @(Invoke-CheckedListing ($shared + '-x', '/unused/') 'shared prefixes')
	if ($names -ccontains 'shared/Base/Axis/1/old' -or $names -cnotcontains 'shared/Base/Axis/10/new' -or
		(Get-FastGitTraceValue $trace 'directory/listings_clean_descendants') -lt 1 -or
		(Get-FastGitTraceValue $trace 'directory/listings_available') -ne ($pages - 5)) {
		throw 'Expected clean sibling prefixes and a fresh lookup of both renamed paths'
	}
	# A plain root with no slash can still select most of the worktree.
	# Keep the narrow sibling out, then use a second key to borrow RAW1.
	[File]::AppendAllText("$repo/.git/info/exclude", "# literal roots`n")
	$literal = '--no-optional-locks', 'status', '--porcelain=v1', '-z', '--ignored=matching', '--'
	$minimum = 3 * $leaves + $direct + 3
	$null = Invoke-CheckedListing ($literal + 'local') 'majority root'
	if ((Get-FastGitTraceValue $trace 'directory/broad_literal_min') -ne $minimum -or
		(Get-FastGitTraceValue $trace 'directory/prefetch_attempted') -ne $pages -or
		(Get-FastGitTraceValue $trace 'directory/listings_saved') -ne $pages) {
		throw "Expected parallel enumeration of the majority root with $pages pages"
	}
	$null = Invoke-CheckedListing ($literal + 'shared') 'minority root'
	if ((Get-FastGitTraceValue $trace 'directory/broad_literal_min') -or
		(Get-FastGitTraceValue $trace 'directory/prefetch_attempted') -or
		(Get-FastGitTraceValue $trace 'directory/listings_available')) {
		throw 'A minority root triggered whole-tree listing work'
	}
	$null = Invoke-CheckedListing ($literal + 'local', 'absent') 'majority root with another name'
	if ((Get-FastGitTraceValue $trace 'directory/broad_literal_min') -ne $minimum -or
		(Get-FastGitTraceValue $trace 'directory/prefetch_attempted') -or
		(Get-FastGitTraceValue $trace 'directory/listings_reused') -ne $pages) {
		throw "Expected reuse of all $pages verified listings on the second key"
	}

	# A complete local listing can prove absence on disk only. Git must
	# still read the skipped rule from its index and decline publication.
	$rule = 'local/Direct/1/.gitignore'
	[File]::WriteAllText("$repo/$rule", "old`n")
	$null = Invoke-Program $Git @('add', '--', $rule)
	$null = Invoke-Program $Git @('update-index', '--skip-worktree', '--', $rule)
	[File]::Delete("$repo/$rule")
	[File]::AppendAllText("$repo/.git/info/exclude", "# index rule`n")
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$names = @(Invoke-CheckedListing $query 'index-only ignore rule')
	if ($names -ccontains 'local/Direct/1/old' -or $names -cnotcontains 'shared/Direct/1/old' -or
		(Get-FastGitTraceValue $trace 'directory/prefetch_missing_exclude') -lt 1 -or
		(Get-FastGitTraceValue $trace 'directory/published') -eq 1) {
		throw 'A missing worktree rule must still consult the index without publishing a directory view'
	}
	Write-Host 'Scoped directory listings, rule edits and directory replacements passed.'
} finally {
	Remove-TestSandbox @($repo)
}
