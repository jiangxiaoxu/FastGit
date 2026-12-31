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
$triggerLabels = @{
	trigger = $triggers
	triggerKind = 'tracked','seed','manual'
	triggerPlan = 'tracked only','normal','all','index only','configured'
	triggerCommand = 'status','ls-files','diff','diff-index','diff-files','update-index','show','rev-parse','cat-file','other'
}
$directoryLabels = [ordered]@{
	directoryDisplay = 'normal','all','ignored','matching','killed'
	directoryRestore = 'cold','restored','partial','scope','untracked','nested','invalid'
	directoryFallback = 'cold','dirty path','display flags','pathspec','prefix','borrowed','untracked',
		'nested','invalid','rebuild','unavailable','unsafe','unsupported'
	pathspecKind = 'none','plain','literal','glob','icase','exclude','other'
	prefetchDetail = 'changed','scoped change','watch error'
	prefetchStage = 'read','accept','borrow'
	listingsDetail = 'changed','scoped reuse','retry','scoped reuse and retry'
}
$directoryPhases = 'directoryWalk','directoryPrepare','directoryPrefetch','untrackedVerify',
	'directoryHooks','directoryEncode','untrackedEncode'
$directoryCounts = 'directoriesVisited','directoriesReused','listingsAvailable','listingsReused',
	'untrackedVerified','untrackedEncoded','untrackedCopied','prefetchUnused'
$prefetchCounts = 'prefetchCandidates','prefetchPlanned','prefetchAttempted','prefetched','prefetchAccepted',
	'prefetchSkipped','prefetchExpired','prefetchCovered','prefetchScopes','prefetchInvalidated'
$listingsCounts = 'listingsCovered','listingsScopes','listingsInvalidated','listingsExpired'
$supplementCounts = 'foregroundOffers','foregroundBatches','foregroundRejected','foregroundVerified','workerVerified'
$rejectReasons = 'capacity','transfer unavailable','no records','stale ticket','index unavailable',
	'root changed','watch unavailable','invalid records','rebuild ended'
$boundaryDetails = 'capture','scope','ancestry','attributes','sequence','exterior','parent','gone','live','root','suffix','time limit'
$deleteStages = 'capture','memory','replay','missing','window','read','mismatch','parent','suffix','timeout','verified',
	'link replay','link missing','link window','link mismatch','link read','link timeout','link identity','link verified',
	'index sampled','index named'
$deleteCounts = 'deleteFiles','deletePending','deleteReused','deleteAttempts'
$deleteBytes = 'deleteRetainedBytes','deleteLookbackBytes','deleteReadBytes'
$journalDetails = 'journal cursor unavailable','journal query failed','journal changed','journal overrun','journal cursor mismatch'
$gapDetails = 'directory casing','root deletion','mixed deletion','mixed parent count','mixed candidate','mixed origin',
	'mixed capture','mixed overlap','mixed staged','mixed sibling','mixed suffix','incomplete deletion','unmatched deletion',
	'unverified ignored root','relist unavailable','NTFS unlink unavailable','transient unsupported ID','transient mixed edits',
	'transient missing link close','transient link change','transient directory move','transient unsafe directory',
	'transient capture','transient boundary',
	'transient directory limit','transient deletion unconfirmed','transient input unavailable','transient history mismatch',
	'transient history window','transient time limit','transient suffix changed','late link history','late link parent',
	'late link identity','late link notifications','late write capture','late write history','late write identity',
	'late write confirmation','late write time limit','parentless directory','parentless data change','parentless link change',
	'unclassified parentless record','delete in Git metadata','delete history limit','delete file limit','delete parent limit',
	'delete history time limit','delete history span limit','delete history incomplete','delete history window exhausted',
	'delete history mismatch','delete history empty unlink','delete history parent changed','delete history directory rename',
	'delete history changed','delete parent in scope','delete parent unavailable'
$gapDetails += $journalDetails
$foregroundCounts = 'trackedHits','trackedChecked','preloadLstat','refreshLstat','limitedScans',
	'trackedLateHits','directoryOpenWarnings'
$maxNanosecondsMs = 18446744073709.552D
$details = 'ready','index only','empty','directory only','stop','invalidate','superseded','root changed',
	'worker timeout','owner timeout','launch','worker failed','no publication','validation','installation changed',
	'index unavailable','ticket invalidated','error'
$rebuildReasons = 'queued','started','completed','failed','cancelled'
$linkedReasons = 'rebuild trigger','rebuild in progress','rebuild during command','after rebuild'
$foregroundReasons = $linkedReasons + @('slow command','other')

function Get-ActivityLabel($value, $allowed) {
	if ($value -is [string] -and $allowed.Contains($value)) { return $value }
}

function Get-ActivityCounter($value) {
	if ($value -is [long] -and $value -ge 0 -and $value -le [int]::MaxValue) { return $value }
}

# The new counters are emitted in sets. Never combine partial records to
# manufacture a valid set or infer a zero from an older log.
function Get-ActivityCounts($event, $fields, $bytes = @()) {
	if ($null -eq $event[$fields[0]]) { return }
	$counts = [ordered]@{}
	foreach ($field in $fields) {
		$value = Get-ActivityCounter $event[$field]
		if ($null -eq $value) { return }
		$counts[$field] = $value
	}
	foreach ($field in $bytes) {
		$value = $event[$field]
		if ($value -isnot [long] -or $value -lt 0) { return }
		# Multiple valid byte counts can sum to more than Int64.MaxValue.
		$counts[$field] = [decimal]$value
	}
	return $counts
}

function Add-ActivityTotals($bucket, $counts) {
	foreach ($field in $counts.Keys) { $bucket[$field] += $counts[$field] }
}

function Get-ActivityTime($value) {
	if ($value -is [long] -and $value -ge 0) { return [decimal]$value }
	if ($value -is [double] -and $value -ge 0 -and $value -lt [long]::MaxValue) {
		# The JSON reader returns fractional milliseconds as doubles. Casting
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
	foreach ($field in $triggerLabels.Keys) {
		$value = Get-ActivityLabel $event[$field] $triggerLabels[$field]
		if ($value) {
			$task[$field] = if ($task[$field] -and $task[$field] -ne $value) { 'other' } else { $value }
		}
	}
	foreach ($field in 'startupMs','queueMs','workerMs','validationMs','firstVerifiedMs') {
		$task[$field] ??= Get-ActivityTime $event[$field]
	}
	foreach ($field in 'progressBatches','handoffEntries') {
		$value = Get-ActivityCounter $event[$field]
		if ($null -ne $value -and $value -gt $task[$field]) { $task[$field] = $value }
	}
	$conflict = $false
	foreach ($field in 'workerExitCode','ownerExitCode') {
		$code = $event[$field]
		if ($code -is [long] -and $code -ge [int]::MinValue -and $code -le [int]::MaxValue) {
			if ($task.reason -eq 'conflicting ends') { continue }
			$task[$field] ??= $code
			if ($task[$field] -ne $code) { $conflict = $true }
		}
	}
	if ($reason -in 'queued','started') {
		$task[$reason] = $true
		return
	}
	# Terminal counters are cumulative for one rebuild. A duplicate end is
	# not another contribution, and two disagreeing ends have no winner.
	$counts = Get-ActivityCounts $event $supplementCounts
	if ($counts -and $counts.foregroundOffers -eq ($counts.foregroundBatches + $counts.foregroundRejected) -and
		(!$counts.foregroundVerified -or $counts.foregroundBatches)) {
		if ($task.supplement) {
			foreach ($field in $supplementCounts) {
				if ($task.supplement[$field] -ne $counts[$field]) { $conflict = $true }
			}
		} else { $task.supplement = $counts }
	}
	# A partial terminal record can still contradict the rejection count
	# of a complete one. Compare it whichever record arrived first.
	$rejected = Get-ActivityCounter $event.foregroundRejected
	if ($null -ne $rejected) {
		$task.rejected ??= $rejected
		if ($task.rejected -ne $rejected) { $conflict = $true }
	}
	if ($rejected -gt 0) {
		$reject = Get-ActivityLabel $event.foregroundRejectReason $rejectReasons
		if ($reject -and $task.foregroundRejectReason -and $task.foregroundRejectReason -ne $reject) { $conflict = $true }
		$task.foregroundRejectReason ??= $reject
	}
	$detail = Get-ActivityLabel $event.rebuildDetail $details
	$elapsed = Get-ActivityTime $event.elapsedMs
	if (($task.reason -and ($task.reason -ne $reason -or $conflict)) -or
		($task.rebuildDetail -and $detail -and $task.rebuildDetail -ne $detail) -or
		($null -ne $task.elapsedMs -and $null -ne $elapsed -and $task.elapsedMs -ne $elapsed)) {
		$task.reason = 'conflicting ends'
		$task.rebuildDetail = $task.elapsedMs = $null
		$task.workerExitCode = $task.ownerExitCode = $null
		$task.supplement = $task.rejected = $task.foregroundRejectReason = $null
	} else {
		$task.reason = $reason
		$task.rebuildDetail ??= $detail
		$task.elapsedMs ??= $elapsed
	}
}

function Add-ForegroundDirectory($group, $event, $sample) {
	# Only the foreground row ties the query to the entire command.
	# A fill can be a worker event or an overlapping part of this sample.
	$query = Get-ActivityLabel $event.directoryQuery 'status','ls-files'
	if (!$query) { return }
	$labels = [ordered]@{ version = $group.version; command = $sample.command; directoryQuery = $query }
	foreach ($field in $directoryLabels.Keys) {
		$labels[$field] = Get-ActivityLabel $event[$field] $directoryLabels[$field]
	}
	foreach ($field in 'directoryPrefix','directoryWritable','directoryUntracked') {
		$labels[$field] = if ($event[$field] -is [bool]) { $event[$field] }
	}
	$row = @{ elapsedMs = $sample.elapsedMs }
	foreach ($phase in $directoryPhases) { $row["${phase}Ms"] = Get-ActivityTime $event["${phase}Ms"] }
	foreach ($field in $directoryCounts) { $row[$field] = Get-ActivityCounter $event[$field] }
	# Subsets must have a measured, matching total in the same row.
	if ($null -eq $row.untrackedEncoded -or $row.untrackedCopied -gt $row.untrackedEncoded) {
		$row.untrackedCopied = $null
	}
	$prefetched = Get-ActivityCounter $event.prefetched
	$complete = $false
	if ($null -ne $prefetched -and $null -ne $row.prefetchUnused -and $row.prefetchUnused -le $prefetched) {
		$row.prefetchUsed = $prefetched - $row.prefetchUnused
		$p = Get-ActivityCounts $event $prefetchCounts
		$complete = $p -and $p.prefetchCandidates -ge $p.prefetchPlanned -and $p.prefetchPlanned -gt 0 -and
			$p.prefetchPlanned -ge ($p.prefetchAttempted + $p.prefetchSkipped) -and
			$p.prefetchAttempted -ge $prefetched -and $prefetched -ge $p.prefetchAccepted -and
			$p.prefetchAccepted -ge $row.prefetchUsed -and $p.prefetchCovered -le $p.prefetchPlanned -and
			$p.prefetchInvalidated -le $p.prefetchScopes
	} else { $row.prefetchUnused = $null }
	# A retry can skip reads after the first acceptance failed. A borrow
	# can fail during an ignore check without expiring an open request.
	if ($complete -and (
		($labels.prefetchStage -eq 'read' -and !$p.prefetchSkipped) -or
		($labels.prefetchStage -eq 'accept' -and $prefetched -eq $p.prefetchAccepted) -or
		($labels.prefetchStage -eq 'borrow' -and ($p.prefetchSkipped -or $prefetched -ne $p.prefetchAccepted)))) {
		$labels.prefetchStage = $null
	}
	$key = $labels.Values -join '/'
	$bucket = $group.foregroundDirectories[$key] ??= $labels + [ordered]@{
		samples = 0; prefetchSamples = 0; listingsSamples = 0; rows = [Collections.Generic.List[object]]::new()
	}
	if ($complete) {
		$bucket.prefetchSamples++
		Add-ActivityTotals $bucket $p
		# Policy rechecks are optional and independent of watch failures.
		$rechecked = Get-ActivityCounter $event.prefetchRechecked
		if ($null -ne $rechecked) { $bucket.prefetchRechecked += $rechecked }
	}
	# A listing can be opened or refused more than once in one walk.
	if ($row.listingsAvailable -gt 0 -and $null -ne $row.listingsReused) {
		$l = Get-ActivityCounts $event $listingsCounts
		if ($l -and $l.listingsCovered -le $row.listingsAvailable -and $l.listingsInvalidated -le $l.listingsScopes) {
			$bucket.listingsSamples++
			Add-ActivityTotals $bucket $l
			$rechecked = Get-ActivityCounter $event.listingsRechecked
			if ($null -ne $rechecked) { $bucket.listingsRechecked += $rechecked }
		}
	}
	$bucket.rows.Add($row)
	$bucket.samples++
}

function Add-MonitoringEvent($group, $event) {
	$gap = $event.kind -eq 'gap'
	$detail = $boundary = $age = $worktree = $index = $missing = $null
	if ($gap) {
		$detail = Get-ActivityLabel $event.gapDetail $gapDetails
		$boundary = Get-ActivityLabel $event.boundaryDetail $boundaryDetails
		if ($event.usnCursorAgeMs -is [long] -and $event.usnCursorAgeMs -ge 0) { $age = $event.usnCursorAgeMs }
		$worktree = Get-ActivityCounter $event.queuedWorktreePaths
		$index = Get-ActivityCounter $event.queuedIndexPaths
		# Only a confirmed overrun relates these positions to the same
		# journal. Never subtract cursors from separate observations.
		if ($detail -eq 'journal overrun' -and $event.usnStart -is [long] -and
			$event.usnFirst -is [long] -and $event.usnEnd -is [long] -and
			$event.usnStart -ge 0 -and $event.usnStart -lt $event.usnFirst -and $event.usnFirst -le $event.usnEnd) {
			$missing = $event.usnFirst - $event.usnStart
		}
	}
	$stage = Get-ActivityLabel $event.deleteStage $deleteStages
	$counts = Get-ActivityCounts $event $deleteCounts $deleteBytes
	if ($counts -and $counts.deleteReused -gt $counts.deleteFiles) { $counts = $null }
	if (!$boundary -and !$stage -and !$counts -and $detail -notin $journalDetails -and
		$null -eq $age -and $null -eq $worktree -and $null -eq $index) { return }
	$labels = [ordered]@{
		version = $group.version; kind = $event.kind; gapDetail = $detail
		boundaryDetail = $boundary; deleteStage = $stage
	}
	$key = $labels.Values -join '/'
	$bucket = $group.monitoring[$key] ??= $labels + [ordered]@{
		events = 0; invalidatedEntries = $null; largeGaps = 0; deleteSamples = 0
	}
	$bucket.events++
	$entries = Get-ActivityCounter $event.invalidatedEntries
	if ($null -ne $entries) { $bucket.invalidatedEntries += $entries }
	if ($gap -and $entries -ge $LargeEntries) { $bucket.largeGaps++ }
	$peaks = [ordered]@{
		usnMissingBytesMax = $missing; usnCursorAgeMsMax = $age
		queuedWorktreePathsMax = $worktree; queuedIndexPathsMax = $index
	}
	foreach ($field in $peaks.Keys) {
		if ($null -eq $bucket[$field] -or $peaks[$field] -gt $bucket[$field]) { $bucket[$field] = $peaks[$field] }
	}
	if ($counts) {
		$bucket.deleteSamples++
		Add-ActivityTotals $bucket $counts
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

function Complete-ActivityBuckets($buckets, $phases, $counts) {
	foreach ($bucket in $buckets.Values) {
		$rows = $bucket.rows
		$bucket.Remove('rows')
		$bucket += Measure-ActivityTime $rows elapsedMs
		foreach ($phase in $phases) { $bucket[$phase] = Measure-ActivityTime $rows "${phase}Ms" }
		foreach ($field in $counts) {
			$total = $null
			foreach ($row in $rows) {
				if ($null -ne $row[$field]) { $total += $row[$field] }
			}
			$bucket[$field] = $total
		}
		[pscustomobject]$bucket
	}
}

function Complete-ActivityGroup($group) {
	# Git exits and the daemon can log out of order. Only join by a positive
	# rebuild ID within this worktree/version, never by proximity or PID.
	$r = $group.rebuilds
	foreach ($s in $group.service.Values) {
		$s.withRebuildId = $s.ids.Count
		foreach ($id in $s.ids) {
			if (!$r.tasks.ContainsKey($id)) { $s.unlinked++ }
		}
		foreach ($run in $s.starts) {
			if ($run -ne $group.lastStart -and !$group.stops.Contains($run)) { $s.earlierStartsWithoutStop++ }
		}
		$s.Remove('starts')
		$s.Remove('ids')
	}
	$group.PSObject.Properties.Remove('lastStart')
	$group.PSObject.Properties.Remove('stops')
	$group.service = @($group.service.Values | ForEach-Object { [pscustomobject]$_ } | Sort-Object reason,serviceDetail)
	$group.monitoring = @($group.monitoring.Values | ForEach-Object { [pscustomobject]$_ } |
		Sort-Object @{ Expression = 'invalidatedEntries'; Descending = $true }, @{ Expression = 'events'; Descending = $true },
			kind,gapDetail,boundaryDetail,deleteStage)
	$group.foregroundDirectories = @(Complete-ActivityBuckets $group.foregroundDirectories $directoryPhases ($directoryCounts + 'prefetchUsed') |
		Sort-Object @{ Expression = 'p95Ms'; Descending = $true }, @{ Expression = 'samples'; Descending = $true },
			command,directoryFallback,pathspecKind,directoryQuery,directoryDisplay,directoryRestore,prefetchDetail,
			prefetchStage,listingsDetail,directoryPrefix,directoryWritable,directoryUntracked)
	$buckets = @{}
	foreach ($sample in $group.foreground) {
		$task = $r.tasks[$sample.id]
		$trigger = $sample.trigger ?? $task.trigger
		$key = "$($sample.reason)/$($sample.command)/$trigger"
		$b = $buckets[$key] ??= [ordered]@{
			version = $group.version; reason = $sample.reason; command = $sample.command; trigger = $trigger
			samples = 0; slow = 0; over10s = 0; reused = 0; reuseSamples = 0; unlinked = 0
			trackedSamples = 0; trackedReused = 0; trackedLateSamples = 0; directoryWarningSamples = 0
			directRoutes = 0; fsCacheRoutes = 0; mixedRoutes = 0
			longDirectory = 0; longPreload = 0; longBoth = 0
			rows = [Collections.Generic.List[object]]::new()
		}
		$b.rows.Add($sample)
		$b.samples++
		if ($sample.elapsedMs -ge 500) { $b.slow++ }
		if ($sample.elapsedMs -ge 10000) {
			$b.over10s++
			if ($sample.longDirectory) { $b.longDirectory++ }
			if ($sample.longPreload) { $b.longPreload++ }
			if ($sample.longDirectory -and $sample.longPreload) { $b.longBoth++ }
		}
		switch ($sample.preloadRoute) {
			'direct' { $b.directRoutes++ }
			'fscache' { $b.fsCacheRoutes++ }
			'mixed' { $b.mixedRoutes++ }
		}
		if ($sample.reused) { $b.reused++ }
		if ($sample.reuseObserved) { $b.reuseSamples++ }
		if ($null -ne $sample.trackedHits) { $b.trackedSamples++ }
		if ($sample.trackedHits -gt 0) { $b.trackedReused++ }
		if ($null -ne $sample.trackedLateHits) { $b.trackedLateSamples++ }
		if ($sample.directoryOpenWarnings -gt 0) { $b.directoryWarningSamples++ }
		if (!$task -and $sample.reason -in $linkedReasons) { $b.unlinked++ }
	}
	$group.foreground = @(Complete-ActivityBuckets $buckets cacheBegin,cachePublish,preload,mainThreadCpu,directoryWarning $foregroundCounts |
		Sort-Object { $foregroundReasons.IndexOf($_.reason) },command,trigger)

	$buckets = @{}
	foreach ($task in $r.tasks.Values) {
		if ($task.queued) { $r.queued++ } else { $r.missingQueue++ }
		if ($task.started) { $r.started++ } else { $r.missingStart++ }
		$reason = $task.reason ?? 'missing end'
		switch ($reason) {
			'missing end' {
				$r.missingEnd++
				if ($task.queued -and !$task.started) { $r.queuedOnly++ }
			}
			'conflicting ends' { $r.conflictingEnds++ }
			default { $r[$reason]++ }
		}
		$labels = [ordered]@{
			version = $group.version
			trigger = $task.trigger; reason = $reason; rebuildDetail = $task.rebuildDetail
			triggerKind = $task.triggerKind; triggerPlan = $task.triggerPlan; triggerCommand = $task.triggerCommand
			workerExitCode = $task.workerExitCode; ownerExitCode = $task.ownerExitCode
			foregroundRejectReason = $task.foregroundRejectReason
		}
		$key = $labels.Values -join '/'
		$b = $buckets[$key] ??= $labels + [ordered]@{
			tasks = 0; supplementTasks = 0; rows = [Collections.Generic.List[object]]::new()
		}
		if ($task.supplement) {
			$b.supplementTasks++
			Add-ActivityTotals $b $task.supplement
		}
		$b.rows.Add($task)
		$b.tasks++
	}
	$r.tasks = $r.tasks.Count
	$r.outcomes = @(Complete-ActivityBuckets $buckets startup,queue,worker,validation,firstVerified progressBatches,handoffEntries |
		Sort-Object trigger,reason,rebuildDetail,triggerKind,triggerPlan,triggerCommand,workerExitCode,ownerExitCode,foregroundRejectReason)
}

# Use PowerShell's bundled JSON reader directly. ConvertFrom-Json keeps
# only the last value of a repeated name, including escaped spellings.
$reader = [Newtonsoft.Json.Linq.JsonLoadSettings]::new()
$reader.DuplicatePropertyNameHandling = [Newtonsoft.Json.Linq.DuplicatePropertyNameHandling]::Error
try {
	foreach ($line in [IO.File]::ReadLines((Get-Item -LiteralPath $Path).FullName)) {
		try { $e = [Newtonsoft.Json.Linq.JObject]::Parse($line, $reader).ToObject([hashtable]) }
		catch { $e = $null }
		# No raw worktree identifiers may reach the report.
		if ($e -isnot [System.Collections.IDictionary] -or
			$e.version -isnot [string] -or $e.version -notmatch '\A[0-9]{1,5}(\.[0-9]{1,5}){2}\z' -or
			($e.Contains('file') -and ($e.file -isnot [string] -or $e.file -notmatch '\A[0-9a-fA-F]{8,64}\z')) -or
			$e.kind -isnot [string] -or $e.kind -cnotin 'cache','gap','invalidate','reject','bypass','lock','foreground','rebuild','service','usn') {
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
				trackedSkipped = 0L; trackedVerifySkipped = 0L
				foreground = [Collections.Generic.List[object]]::new()
				foregroundDirectories = @{}; service = @{}; monitoring = @{}
				lastStart = 0; stops = [Collections.Generic.HashSet[long]]::new()
				rebuilds = [ordered]@{
					tasks = @{}; queued = 0; started = 0; completed = 0; failed = 0; cancelled = 0
					missingQueue = 0; missingStart = 0; missingEnd = 0; queuedOnly = 0; conflictingEnds = 0; unlinkedEvents = 0
				}
			}
		}
		$g = $groups[$key]
		if ($e.queueDrops -is [long] -and $e.queueDrops -gt 0) {
			$g.queueDrops += $e.queueDrops
			$runs.Remove($file)
		}
		if ($e.kind -eq 'usn') {
			# Helper state has no cache generation. Only queue loss or an
			# unrecognized event breaks this worktree's sequence.
			if ($e.command -isnot [string] -or $e.command -cne 'watch' -or $e.reason -isnot [string] -or
				$e.reason -cnotin 'requesting','ready','denied','failed','proven') {
				$skipped++
				$runs.Remove($file)
			}
			continue
		}
		if ($e.sampleDrops -is [long] -and $e.sampleDrops -gt 0) {
			$g.sampleDrops += $e.sampleDrops
			# A standalone foreground loss notice has no cache generation.
			if ($e.kind -eq 'bypass' -and $e.command -is [string] -and $e.command -ceq 'watch' -and
				$e.reason -is [string] -and $e.reason -ceq 'activity queue full') { continue }
		}
		$id = if ($e.rebuildId -is [long] -and $e.rebuildId -gt 0) { $e.rebuildId } else { 0 }
		if ($e.kind -eq 'service') {
			# A service boundary also breaks the gap sequence if the PID is recycled.
			$runs.Remove($file)
			$reason = Get-ActivityLabel $e.reason 'started','stopped'
			if ($reason -and $e.command -is [string] -and $e.command -ceq 'watch') {
				$detail = Get-ActivityLabel $e.serviceDetail 'cold start','start','stop','detached','retire','error','temporary idle'
				if ($reason -ne 'stopped' -and $detail -eq 'temporary idle') { $detail = $null }
				$s = $g.service["$reason/$detail"] ??= [ordered]@{
					version = $g.version; reason = $reason; serviceDetail = $detail; events = 0
					indexSamples = 0; indexEntriesMax = $null
					ids = [Collections.Generic.List[long]]::new(); unlinked = 0
					starts = [Collections.Generic.List[long]]::new(); earlierStartsWithoutStop = 0; killOnClose = 0
				}
				if ($detail -eq 'temporary idle') {
					$entries = Get-ActivityCounter $e.indexEntries
					if ($null -ne $entries) {
						$s.indexSamples++
						if ($null -eq $s.indexEntriesMax -or $entries -gt $s.indexEntriesMax) { $s.indexEntriesMax = $entries }
					}
				}
				if ($reason -eq 'started' -and $id) { $s.ids.Add($id) }
				if ($e.serviceId -is [long] -and $e.serviceId -gt 0) {
					if ($reason -eq 'started') {
						$g.lastStart = $e.serviceId
						$s.starts.Add($e.serviceId)
					} else { [void]$g.stops.Add($e.serviceId) }
				}
				if ($reason -eq 'started' -and $e.jobObject -is [string] -and $e.jobObject -ceq 'kill on close') {
					$s.killOnClose++
				}
				$s.events++
			}
			continue
		}
		if ($e.kind -eq 'rebuild') {
			$g.rebuildEvents++
			Add-RebuildEvent $g.rebuilds $e $id
			continue
		}
		if ($e.kind -eq 'foreground') {
			$g.foregroundEvents++
			$directory = $e.directoryHit -is [bool]
			$sample = @{
				id = $id; trigger = Get-ActivityLabel $e.trigger $triggers
				command = (Get-ActivityLabel $e.command $commands) ?? 'other'
				reason = (Get-ActivityLabel $e.reason $foregroundReasons) ?? 'other'
				elapsedMs = Get-ActivityTime $e.elapsedMs
				cacheBeginMs = Get-ActivityTime $e.cacheBeginMs
				cachePublishMs = Get-ActivityTime $e.cachePublishMs
				preloadMs = Get-ActivityTime $e.preloadMs
				preloadRoute = Get-ActivityLabel $e.preloadRoute 'direct','fscache','mixed'
			}
			foreach ($field in $foregroundCounts) { $sample[$field] = Get-ActivityCounter $e[$field] }
			if ($sample.limitedScans -eq 0) { $sample.limitedScans = $null }
			if ($null -eq $sample.elapsedMs -or $sample.preloadMs -gt $sample.elapsedMs) { $sample.preloadMs = $null }
			if ($null -eq $sample.preloadRoute -or $null -eq $sample.trackedHits -or
				$sample.trackedLateHits -gt $sample.trackedHits) { $sample.trackedLateHits = $null }
			if ($sample.elapsedMs -ge 500) {
				$cpu = Get-ActivityTime $e.mainThreadCpuMs
				if ($cpu -le $maxNanosecondsMs) { $sample.mainThreadCpuMs = $cpu }
			}
			if ($sample.directoryOpenWarnings -gt 0 -and $null -ne $sample.elapsedMs) {
				$warning = Get-ActivityTime $e.directoryWarningMs
				if ($warning -le $maxNanosecondsMs -and $warning -le $sample.elapsedMs) {
					$sample.directoryWarningMs = $warning
				}
			}
			if ($sample.elapsedMs -ge 10000) {
				# Older rows can lack preload timing or a classified directory query.
				$entries = Get-ActivityCounter $e.indexEntries
				$sample.longPreload = $entries -gt 0 -and $null -ne $sample.preloadLstat -and
					$sample.preloadLstat * 2 -ge $entries
				$directoryMs = ((Get-ActivityTime $e.directoryWalkMs) ?? 0D) +
					((Get-ActivityTime $e.directoryPrefetchMs) ?? 0D)
				$sample.longDirectory = $directoryMs * 2 -ge $sample.elapsedMs -and
					$directoryMs -le $sample.elapsedMs + 0.001D
			}
			$sample.reuseObserved = $null -ne $sample.trackedHits -or $directory
			$sample.reused = $sample.trackedHits -gt 0 -or ($directory -and $e.directoryHit)
			$g.foreground.Add($sample)
			Add-ForegroundDirectory $g $e $sample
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

		if ($e.kind -eq 'invalidate' -or ($e.kind -eq 'gap' -and $e.command -is [string] -and
			$e.command -cin 'watch','directory','publish','index','tracked')) {
			Add-MonitoringEvent $g $e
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
			$entries = Get-ActivityCounter $e.invalidatedEntries
			$views = Get-ActivityCounter $e.droppedViews
			$hasEntries = $null -ne $entries
			$hasViews = $null -ne $views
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
				if ($e.command -is [string] -and $e.command -ceq 'tracked' -and $e.trackedMode -is [string]) {
					if ($e.trackedMode -ceq 'direct') {
						$g.trackedSkipped += (Get-ActivityCounter $e.trackedSkipped) ?? 0L
					} elseif ($e.trackedMode -ceq 'fscache') {
						$omitted = Get-ActivityCounter $e.trackedVerifySkipped
						if ($null -ne $omitted -and $omitted -le (Get-ActivityCounter $e.trackedChecked)) {
							$g.trackedVerifySkipped += $omitted
						}
					}
				}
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
	note = 'Next counts fills in generation N+1 after a gap in N within one daemon PID run, including worker fills. Foreground measures sampled Git time (slow >=500 ms), including cache calls. For samples >=10 s, longDirectory counts those where walk and prefetch took at least half the elapsed time. LongPreload counts those where preload lstat calls reached at least half the number of index entries. LongBoth counts their overlap. Reused requires tracked hits or a directory hit. Late hits are part of tracked hits. TrackedLateSamples includes zero-hit probes. DirectoryWarningSamples counts commands with warnings. CPU and warning times are separate measurements and can overlap other phases. ForegroundDirectories includes only classified foreground samples. Prepare includes prefetch and UNTR verify. Encode includes UNTR encode. Copied nodes are a subset of encoded nodes. Prefetch used and unused require paired counts. PrefetchStage is the first observed refusal. PrefetchSamples, listingsSamples, supplementTasks and deleteSamples count complete sets of counters. ForegroundRejectReason is the last rejection per task. Monitoring covers boundary, delete and journal diagnostics. Its maxima are independent. Missing bytes require a confirmed journal overrun. Queued paths count collected notifications before verification. Rebuild time excludes startup. FirstVerified includes queue time. Missing events describe this input only. A service may still be running. Logs cannot establish causation or hit rate.'
	groups = @($groups.Values | Sort-Object -Property @{ Expression = 'nextSlowFills'; Descending = $true }, file, version)
} | ConvertTo-Json -Depth 8
