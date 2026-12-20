#requires -Version 7.2
param(
	[Parameter(Mandatory)][string]$Path,
	[ValidateRange(0, 2147483647)][int]$SlowMs = 10000,
	[ValidateRange(1, 2147483647)][int]$LargeEntries = 500000
)

$ErrorActionPreference = 'Stop'
# Absent fields in older events and partial run state read as null.
Set-StrictMode -Version 1.0
$groups = @{}
$runs = @{}
$skipped = 0

try {
	foreach ($line in [IO.File]::ReadLines((Get-Item -LiteralPath $Path).FullName)) {
		try { $e = ConvertFrom-Json -InputObject $line -AsHashtable -NoEnumerate }
		catch { $e = $null }
		# Only a version and an optional worktree digest may reach the report.
		if ($e -isnot [System.Collections.IDictionary] -or
			$e.version -isnot [string] -or $e.version -notmatch '\A[0-9]{1,5}(\.[0-9]{1,5}){2}\z' -or
			($e.Contains('file') -and ($e.file -isnot [string] -or $e.file -notmatch '\A[0-9a-fA-F]{8,64}\z')) -or
			$e.kind -isnot [string] -or $e.kind -cnotin 'cache','gap','invalidate','reject','bypass','lock') {
			$skipped++
			$runs.Clear()
			continue
		}
		if ($e.kind -eq 'lock') { continue } # A Git process writes these, not the daemon.
		$file = $e.file ?? 'single'
		$key = "$file/$($e.version)"
		if (!$groups.ContainsKey($key)) {
			$groups[$key] = [pscustomobject]@{
				file = $file; version = $e.version; runs = 0; missingIdentity = 0; queueDrops = 0
				gaps = 0; zeroLossGaps = 0; unknownLossGaps = 0; largeGaps = 0
				invalidatedEntries = 0; droppedViews = 0
				unmatchedUsnGaps = 0; unmatchedUsnLargeGaps = 0
				fills = 0; slowFills = 0; slowColdFills = 0; slowPartialFills = 0
				nextFills = 0; nextSlowFills = 0; nextSlowGenerations = 0; unmatchedUsnNextSlowFills = 0
			}
		}
		$g = $groups[$key]
		$run = $runs[$file]
		if ($e.queueDrops -is [long] -and $e.queueDrops -gt 0) {
			$g.queueDrops += $e.queueDrops
			$run = $null
		}
		# Keep just the current and preceding generation in input order.
		$gen = $e.generation
		if ($e.pid -isnot [long] -or $e.pid -le 0 -or $gen -isnot [long] -or $gen -lt 0) {
			$g.missingIdentity++
			$runs.Remove($file)
			$run = $null
		} elseif (!$run -or $run.version -ne $e.version -or $run.pid -ne $e.pid -or $gen -lt $run.gen) {
			$g.runs++
			$run = $runs[$file] = @{ version = $e.version; pid = $e.pid; gen = $gen }
		} elseif ($gen -gt $run.gen) {
			$run.previousGap = $gen - 1 -eq $run.gen -and $run.gap
			$run.previousUsn = $run.usn
			$run.gap = $run.usn = $run.counted = $false
			$run.gen = $gen
		}

		if ($e.kind -eq 'gap') {
			$g.gaps++
			$reason = $e.gap ?? $e.reason
			$usn = $reason -is [string] -and $reason -ceq 'USN directory without matching notifications'
			if ($usn) { $g.unmatchedUsnGaps++ }
			if ($run) {
				$run.gap = $true
				if ($usn) { $run.usn = $true }
			}
			$entries = $e.invalidatedEntries
			$views = $e.droppedViews
			$hasEntries = $entries -is [long] -and $entries -ge 0
			$hasViews = $views -is [long] -and $views -ge 0
			if ($hasEntries) { $g.invalidatedEntries += $entries }
			if ($hasViews) { $g.droppedViews += $views }
			if (!$hasEntries -or !$hasViews) { $g.unknownLossGaps++ }
			elseif (!$entries -and !$views) { $g.zeroLossGaps++ }
			if ($hasEntries -and $entries -ge $LargeEntries) {
				$g.largeGaps++
				if ($usn) { $g.unmatchedUsnLargeGaps++ }
			}
		} elseif ($e.kind -eq 'cache' -and $e.reason -is [string] -and $e.reason -cin 'cold fill','partial fill') {
			$g.fills++
			if ($run.previousGap) { $g.nextFills++ }
			if (($e.elapsedMs -isnot [long] -and $e.elapsedMs -isnot [double]) -or
				![double]::IsFinite($e.elapsedMs) -or $e.elapsedMs -lt $SlowMs) { continue }
			$g.slowFills++
			if ($e.reason -eq 'cold fill') { $g.slowColdFills++ } else { $g.slowPartialFills++ }
			if ($run.previousGap) {
				$g.nextSlowFills++
				if ($run.previousUsn) { $g.unmatchedUsnNextSlowFills++ }
				if (!$run.counted) { $g.nextSlowGenerations++; $run.counted = $true }
			}
		}
	}
} catch {
	throw 'Cannot process the activity JSONL file.'
}

[ordered]@{
	slowMs = $SlowMs; largeEntries = $LargeEntries; skippedLines = $skipped
	note = 'Next counts fills in generation N+1 after a gap in N within one daemon PID run. This is correlation only. Logs can be incomplete and fills can overlap. Neither hit rate nor command latency is measured.'
	groups = @($groups.Values | Sort-Object -Property @{ Expression = 'nextSlowFills'; Descending = $true }, file, version)
} | ConvertTo-Json -Depth 3
