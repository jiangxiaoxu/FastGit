#requires -Version 7.2
param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git,
	[string]$Suite = 'smoke',
	[switch]$ListOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$exe = '-Exe', "$Root/cmd/git.exe", '-Git', $Git
$pair = '-Root', $Root, '-Git', $Git
$bundle = '-Root', $Root

# Keep the full run in its original order. Smoke is a short alternative.
$cases = [ordered]@{
	PortableSmoke       = 'smoke',   $pair
	Portable            = 'core',    $pair
	Integration         = 'core',    $exe
	Stats               = 'service', $exe
	Formats             = 'core',    $exe
	Discovery           = 'watch',   $exe
	Monitor             = 'watch',   $exe
	Refresh             = 'index',   $exe
	Lock                = 'locks',   $exe
	Stress              = 'stress',  $exe
	DeferredDeletes     = 'watch',   $pair
	HeldDirectoryListings = 'watch', $pair
	DeferredNtfsDeletes = 'watch',   $pair
	PortableTrackedLinks = 'watch',  $pair
	ClientReuse         = 'clients', $exe
	SubmoduleReuse      = 'clients', $exe
	CommitDiff          = 'diff',    $exe
	WorktreeDiff        = 'diff',    $exe
	LiteralDiffFiles    = 'diff',    $exe
	StatusOptions       = 'status',  $exe
	PathQueries         = 'status',  $exe
	Listings            = 'status',  $exe
	AdaptiveScans       = 'status',  $pair
	ScopedDirectoryWatch = 'status', $pair
	DirectoryFallback   = 'status',  $pair
	DirectoryPathspec   = 'status',  $pair
	DirectoryPipeline   = 'status',  $pair
	RebuildSharing      = 'service', $pair
	ScanSessions        = 'service', $pair
	WarmStatus          = 'status',  $exe
	PortableLockScope   = 'locks',   $pair
	PortableIndexQueue  = 'locks',   $pair
	PortableLogs        = 'service', $pair
	PortableIndex       = 'index',   $bundle
	PortableIndexLookup = 'index',   $pair
	CheckIgnore         = 'index',   $pair
	IndexChanges        = 'index',   $exe
	IndexRenewal        = 'index',   $exe
	PortableWriter      = 'write',   $pair
	PortableWriterRoutes = 'write',  $bundle
	PortableWriterModes = 'write',   $pair
	PortableFileCopy    = 'write',   $pair
	PortableSequencer   = 'write',   $bundle
	PortableLifetime    = 'service', $bundle
	PortablePriority    = 'service', $bundle
	PortableLfs         = 'lfs',     $bundle
	PortableLfsCow      = 'lfs',     $pair
	PortableLfsReuse    = 'lfs',     $bundle
	PortableLfsSparse   = 'lfs',     $bundle
	PortableLfsStore    = 'lfs',     $bundle
	PortableLfsDiff     = 'lfs',     $bundle
}
$groups = [ordered]@{}
foreach ($name in $cases.Keys) {
	$group = $cases[$name][0]
	$groups[$group] += @($name)
}
if ($Suite -eq 'list') {
	foreach ($group in $groups.Keys) {
		Write-Output ("{0,-9} {1}" -f $group, ($groups[$group] -join ', '))
	}
	Write-Output 'Use all for the full suite, or select groups and individual tests separated by commas.'
	return
}

# Validate everything before starting a child. Overlapping selectors run once.
$selected = @{}
foreach ($part in $Suite.Split(',')) {
	$key = $part.Trim() -replace '\.ps1$', ''
	if ($key -eq 'all') {
		$names = $cases.Keys | Where-Object { $_ -ne 'PortableSmoke' }
	} elseif ($groups.Contains($key)) {
		$names = $groups[$key]
	} elseif ($cases.Contains($key)) {
		$names = @($key)
	} else {
		throw "Unknown portable test '$part'. Run 'just test-portable list'."
	}
	foreach ($name in $names) { $selected[$name] = $true }
}

$total = [Diagnostics.Stopwatch]::StartNew()
$skipped = 0
foreach ($name in $cases.Keys) {
	if (!$selected.ContainsKey($name)) { continue }
	$arguments = $cases[$name][1]
	if ($ListOnly) {
		"{0}{1}{2}{1}{3}" -f $name, [char]9, $cases[$name][0], (ConvertTo-Json -Compress -InputObject $arguments)
		continue
	}
	$timer = [Diagnostics.Stopwatch]::StartNew()
	Write-Host "Running $name"
	& pwsh -NoProfile -File "$PSScriptRoot/$name.ps1" @arguments | ForEach-Object {
		if ($_ -like 'Skipping *') { $skipped++ }
		$_
	}
	$code = $LASTEXITCODE
	Write-Host "$name finished in $($timer.ElapsedMilliseconds) ms (exit $code)"
	if ($code) {
		[Console]::Error.WriteLine("Rerun with: just test-portable $name")
		exit $code
	}
}
if (!$ListOnly) {
	Write-Host "$($selected.Count) scripts, $skipped skipped, $($total.ElapsedMilliseconds) ms total."
}
