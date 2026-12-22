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

# Only emit known labels. Logs can come from other versions or untrusted files.
$commands = 'status','ls-files','diff','diff-index','diff-files','update-index','add','stage','rm',
	'mv','commit','checkout','switch','merge','reset','read-tree','restore','cherry-pick','rebase',
	'pull','am','revert','stash','apply','checkout-index','sparse-checkout','write-tree',
	'merge-recursive','merge-recursive-ours','merge-recursive-theirs','merge-subtree','check-ignore',
	'check-attr','lock','show','cat-file','rev-parse'
$triggers = 'cold start','cold cache','monitoring gap','stat settings changed','no clean entries',
	'manual','idle timeout','cache cleared','snapshot expired'
$details = 'ready','index only','empty','directory only','stop','invalidate','superseded','root changed',
	'worker timeout','owner timeout','launch','worker failed','no publication','validation','installation changed','error'
$rebuildReasons = 'queued','started','completed','failed','cancelled'
$linkedReasons = 'rebuild trigger','rebuild in progress','rebuild during command','after rebuild'
$foregroundReasons = $linkedReasons + @('slow command','other')

function Get-ActivityLabel($value, $allowed) {
	if ($value -is [string] -and $allowed.Contains($value)) { return $value }
}

function Get-ActivityTime($value) {
	if ($value -is [long] -and $value -ge 0) { return [decimal]$value }
	if ($value -is [double] -and $value -ge 0 -and $value -lt [long]::MaxValue) {
		# ConvertFrom-Json reads fractional milliseconds as doubles. Casting
		# directly to decimal exposes binary rounding noise in the JSON report.
		$culture = [Globalization.CultureInfo]::InvariantCulture
		return [decimal]::Parse($value.ToString('R', $culture), [Globalization.NumberStyles]::Float, $culture)
	}
}

function Add-RebuildEvent($summary, $event, $id) {
	$reason = Get-ActivityLabel $event.reason $rebuildReasons
	if (!$id -or !$reason -or $event.command -isnot [string] -or !$event.command.Equals('watch')) {
		$summary.unlinkedEvents++
		return
	}
	$task = $summary.tasks[$id] ??= @{}
	$trigger = Get-ActivityLabel $event.trigger $triggers
	if ($trigger) {
		$task.trigger = if ($task.trigger -and $task.trigger -ne $trigger) { 'other' } else { $trigger }
	}
	foreach ($field in 'startupMs','queueMs','workerMs','validationMs') {
		$task[$field] ??= Get-ActivityTime $event[$field]
	}
	if ($reason -in 'queued','started') {
		$task[$reason] = $true
		return
	}
	$detail = Get-ActivityLabel $event.rebuildDetail $details
	$elapsed = Get-ActivityTime $event.elapsedMs
	if (($task.reason -and $task.reason -ne $reason) -or
		($task.rebuildDetail -and $detail -and $task.rebuildDetail -ne $detail) -or
		($null -ne $task.elapsedMs -and $null -ne $elapsed -and $task.elapsedMs -ne $elapsed)) {
		$task.reason = 'conflicting ends'
		$task.rebuildDetail = $task.elapsedMs = $null
	} else {
		$task.reason = $reason
		$task.rebuildDetail ??= $detail
		$task.elapsedMs ??= $elapsed
	}
}

function Measure-ActivityTime($rows, $field) {
	$times = [Collections.Generic.List[decimal]]::new()
	foreach ($row in $rows) {
		if ($null -ne $row[$field]) { $times.Add($row[$field]) }
	}
	$times.Sort()
	$n = $times.Count
	[ordered]@{
		timed = $n
		medianMs = if ($n) { ($times[[math]::Floor(($n - 1) / 2)] + $times[[math]::Floor($n / 2)]) / 2 }
		p95Ms = if ($n) { $times[[math]::Ceiling(0.95 * $n) - 1] }
		maxMs = if ($n) { $times[-1] }
	}
}

function Complete-ActivityBuckets($buckets, $phases) {
	foreach ($bucket in $buckets.Values) {
		$rows = $bucket.rows
		$bucket.Remove('rows')
		$bucket += Measure-ActivityTime $rows elapsedMs
		foreach ($phase in $phases) { $bucket[$phase] = Measure-ActivityTime $rows "${phase}Ms" }
		[pscustomobject]$bucket
	}
}

function Complete-ActivityGroup($group) {
	# Git exits and the daemon can log out of order. Only join by a positive
	# rebuild ID within this worktree/version, never by proximity or PID.
	$r = $group.rebuilds
	$buckets = @{}
	foreach ($sample in $group.foreground) {
		$task = $r.tasks[$sample.id]
		$trigger = $sample.trigger ?? $task.trigger
		$key = "$($sample.reason)/$($sample.command)/$trigger"
		$b = $buckets[$key] ??= [ordered]@{
			reason = $sample.reason; command = $sample.command; trigger = $trigger
			samples = 0; slow = 0; over10s = 0; reused = 0; reuseSamples = 0; unlinked = 0
			rows = [Collections.Generic.List[object]]::new()
		}
		$b.rows.Add($sample)
		$b.samples++
		if ($sample.elapsedMs -ge 500) { $b.slow++ }
		if ($sample.elapsedMs -ge 10000) { $b.over10s++ }
		if ($sample.reused) { $b.reused++ }
		if ($sample.reuseObserved) { $b.reuseSamples++ }
		if (!$task -and $sample.reason -in $linkedReasons) { $b.unlinked++ }
	}
	$group.foreground = @(Complete-ActivityBuckets $buckets cacheBegin,cachePublish |
		Sort-Object { $foregroundReasons.IndexOf($_.reason) },command,trigger)

	$buckets = @{}
	foreach ($task in $r.tasks.Values) {
		if ($task.queued) { $r.queued++ } else { $r.missingQueue++ }
		if ($task.started) { $r.started++ } else { $r.missingStart++ }
		$reason = $task.reason ?? 'missing end'
		switch ($reason) {
			'missing end' { $r.missingEnd++ }
			'conflicting ends' { $r.conflictingEnds++ }
			default { $r[$reason]++ }
		}
		$key = "$($task.trigger)/$reason/$($task.rebuildDetail)"
		$b = $buckets[$key] ??= [ordered]@{
			trigger = $task.trigger; reason = $reason; rebuildDetail = $task.rebuildDetail
			tasks = 0; rows = [Collections.Generic.List[object]]::new()
		}
		$b.rows.Add($task)
		$b.tasks++
	}
	$r.tasks = $r.tasks.Count
	$r.outcomes = @(Complete-ActivityBuckets $buckets startup,queue,worker,validation | Sort-Object trigger,reason,rebuildDetail)
}

try {
	foreach ($line in [IO.File]::ReadLines((Get-Item -LiteralPath $Path).FullName)) {
		try { $e = ConvertFrom-Json -InputObject $line -AsHashtable -NoEnumerate }
		catch { $e = $null }
		# No raw worktree identifiers may reach the report.
		if ($e -isnot [System.Collections.IDictionary] -or
			$e.version -isnot [string] -or $e.version -notmatch '\A[0-9]{1,5}(\.[0-9]{1,5}){2}\z' -or
			($e.Contains('file') -and ($e.file -isnot [string] -or $e.file -notmatch '\A[0-9a-fA-F]{8,64}\z')) -or
			$e.kind -isnot [string] -or $e.kind -cnotin 'cache','gap','invalidate','reject','bypass','lock','foreground','rebuild') {
			$skipped++
			$runs.Clear()
			continue
		}
		if ($e.kind -eq 'lock') { continue } # A Git process writes these, not the daemon.
		$file = $e.file ?? 'single'
		$key = "$file/$($e.version)"
		if (!$groups.ContainsKey($key)) {
			$groups[$key] = [pscustomobject]@{
				file = $file; version = $e.version; runs = 0; missingIdentity = 0; queueDrops = 0D; sampleDrops = 0D
				gaps = 0; zeroLossGaps = 0; unknownLossGaps = 0; largeGaps = 0
				invalidatedEntries = 0; droppedViews = 0
				unmatchedUsnGaps = 0; unmatchedUsnLargeGaps = 0
				fills = 0; slowFills = 0; slowColdFills = 0; slowPartialFills = 0
				nextFills = 0; nextSlowFills = 0; nextSlowGenerations = 0; unmatchedUsnNextSlowFills = 0
				workerFills = 0; workerFillMs = 0D; slowWorkerFills = 0; foregroundEvents = 0; rebuildEvents = 0
				foreground = [Collections.Generic.List[object]]::new()
				rebuilds = [ordered]@{
					tasks = @{}; queued = 0; started = 0; completed = 0; failed = 0; cancelled = 0
					missingQueue = 0; missingStart = 0; missingEnd = 0; conflictingEnds = 0; unlinkedEvents = 0
				}
			}
		}
		$g = $groups[$key]
		if ($e.queueDrops -is [long] -and $e.queueDrops -gt 0) {
			$g.queueDrops += $e.queueDrops
			$runs.Remove($file)
		}
		if ($e.sampleDrops -is [long] -and $e.sampleDrops -gt 0) {
			$g.sampleDrops += $e.sampleDrops
			# A standalone foreground loss notice has no cache generation.
			if ($e.kind -eq 'bypass' -and $e.command -is [string] -and $e.command -ceq 'watch' -and
				$e.reason -is [string] -and $e.reason -ceq 'activity queue full') { continue }
		}
		$id = if ($e.rebuildId -is [long] -and $e.rebuildId -gt 0) { $e.rebuildId } else { 0 }
		if ($e.kind -eq 'rebuild') {
			$g.rebuildEvents++
			Add-RebuildEvent $g.rebuilds $e $id
			continue
		}
		if ($e.kind -eq 'foreground') {
			$g.foregroundEvents++
			$tracked = $e.trackedHits -is [long] -and $e.trackedHits -ge 0 -and $e.trackedHits -le [int]::MaxValue
			$directory = $e.directoryHit -is [bool]
			$g.foreground.Add(@{
				id = $id; trigger = Get-ActivityLabel $e.trigger $triggers
				command = (Get-ActivityLabel $e.command $commands) ?? 'other'
				reason = (Get-ActivityLabel $e.reason $foregroundReasons) ?? 'other'
				elapsedMs = Get-ActivityTime $e.elapsedMs
				cacheBeginMs = Get-ActivityTime $e.cacheBeginMs
				cachePublishMs = Get-ActivityTime $e.cachePublishMs
				reuseObserved = $tracked -or $directory
				reused = ($tracked -and $e.trackedHits -gt 0) -or ($directory -and $e.directoryHit)
			})
			continue
		}
		# Keep just the current and preceding generation in input order.
		$run = $runs[$file]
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
			$worker = $e.workerPid -is [long] -and $e.workerPid -gt 0 -and $e.workerPid -le [int]::MaxValue
			if ($worker) {
				$g.workerFills++
				$g.workerFillMs += (Get-ActivityTime $e.elapsedMs) ?? 0D
			}
			if ($run.previousGap) { $g.nextFills++ }
			if (($e.elapsedMs -isnot [long] -and $e.elapsedMs -isnot [double]) -or
				![double]::IsFinite($e.elapsedMs) -or $e.elapsedMs -lt $SlowMs) { continue }
			$g.slowFills++
			if ($worker) { $g.slowWorkerFills++ }
			if ($e.reason -eq 'cold fill') { $g.slowColdFills++ } else { $g.slowPartialFills++ }
			if ($run.previousGap) {
				$g.nextSlowFills++
				if ($run.previousUsn) { $g.unmatchedUsnNextSlowFills++ }
				if (!$run.counted) { $g.nextSlowGenerations++; $run.counted = $true }
			}
		}
	}
	foreach ($group in $groups.Values) { Complete-ActivityGroup $group }
} catch {
	throw 'Cannot process the activity JSONL file.'
}

[ordered]@{
	slowMs = $SlowMs; largeEntries = $LargeEntries; skippedLines = $skipped
	note = 'Next counts fills in generation N+1 after a gap in N within one daemon PID run, including worker fills. Foreground measures sampled Git time only (slow >=500 ms), with cache calls included. Reused requires tracked hits or a directory hit. Rebuild time excludes startup. Missing events describe this input only. Logs cannot establish causation or hit rate.'
	groups = @($groups.Values | Sort-Object -Property @{ Expression = 'nextSlowFills'; Descending = $true }, file, version)
} | ConvertTo-Json -Depth 8
