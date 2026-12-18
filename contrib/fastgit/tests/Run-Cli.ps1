#requires -Version 7.2
param(
	[Parameter(Mandatory)][string]$Selector,
	[Parameter(Mandatory, ParameterSetName='Run')][string]$Exe,
	[Parameter(Mandatory, ParameterSetName='Check')][switch]$CheckOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$all = 'Integration', 'Formats', 'PathQueries', 'CommitDiff',
	'StatusOptions', 'WorktreeDiff', 'Listings', 'Refresh'

# Reject mistakes before building, especially before publishing NativeAOT.
if ($Selector -eq 'all') {
	$tests = $all
} elseif ($Selector -ne 'smoke') {
	$tests = @($Selector.Split(',').Trim())
	$seen = @{}
	foreach ($name in $tests) {
		if ($name -notin $all) {
			throw "Unknown CLI test '$name'. Choose smoke, $($all -join ', ') or all."
		}
		if ($seen.ContainsKey($name)) { throw "Duplicate CLI test '$name'." }
		$seen[$name] = $true
	}
}
if ($CheckOnly) { return }

$Exe = (Get-Item -LiteralPath $Exe).FullName
$names = & "$PSScriptRoot/../scripts/Get-PackageNames.ps1"
$stock = "$PSScriptRoot/../../../artifacts/portable-base/Portable$($names.SourceRoot)/cmd/git.exe"
$git = if (Test-Path -LiteralPath $stock) {
	(Get-Item -LiteralPath $stock).FullName
} else {
	(Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
}
if ($Selector -eq 'smoke') {
	& "$PSScriptRoot/Integration.ps1" -Exe $Exe -Git $git -Smoke
	if (!$?) { exit $LASTEXITCODE }
	exit 0
}

# Each script owns its process environment and sandbox. Stop dispatching on
# failure, but let the other process finish cleaning up before returning.
$results = [hashtable]::Synchronized(@{ failed = $false })
$directory = $PSScriptRoot
$tests | ForEach-Object -Parallel {
	$state = $using:results
	if ($state.failed) { return }
	$name = $_
	$timer = [Diagnostics.Stopwatch]::StartNew()
	$ErrorActionPreference = 'Stop'
	$PSNativeCommandUseErrorActionPreference = $false
	Write-Host "Running $name"
	& pwsh -NoProfile -File "$using:directory/$name.ps1" -Exe $using:Exe -Git $using:git
	$state[$name] = $LASTEXITCODE
	if ($LASTEXITCODE) { $state.failed = $true }
	Write-Host "$name finished in $($timer.ElapsedMilliseconds) ms (exit $LASTEXITCODE)"
} -ThrottleLimit 2

foreach ($name in $tests) {
	if ($results[$name]) {
		[Console]::Error.WriteLine("CLI test $name failed.")
		exit $results[$name]
	}
}
if ($results.Count -ne $tests.Count + 1) { throw 'Incomplete CLI test run' }
exit 0
