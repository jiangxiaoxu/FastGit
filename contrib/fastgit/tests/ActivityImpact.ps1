#requires -Version 7.2
param([string]$Root = [IO.Path]::GetTempPath())

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$measure = "$PSScriptRoot/../scripts/Measure-ActivityImpact.ps1"
$temp = New-Item -ItemType Directory -Path (Join-Path $Root ([IO.Path]::GetRandomFileName()))
$events = Join-Path $temp.FullName 'events.jsonl'
$raw = Join-Path $temp.FullName 'activity.jsonl'
try {
	@'
{"file":"1234ABCD","version":"0.5.24","pid":1,"generation":1,"kind":"gap","invalidatedEntries":0,"droppedViews":0}
{"file":"1234ABCD","version":"0.5.24","pid":1,"generation":2,"kind":"gap","invalidatedEntries":0}
{"file":"1234ABCD","version":"0.5.24","pid":1,"generation":3,"kind":"gap","gap":"USN directory without matching notifications","invalidatedEntries":500000,"droppedViews":2}
{"file":"1234ABCD","version":"0.5.24","pid":1,"generation":4,"kind":"cache","reason":"cold fill","elapsedMs":10000,"command":"private"}
{"file":"1234ABCD","version":"0.5.24","pid":1,"generation":4,"kind":"cache","reason":"partial fill","elapsedMs":11000}
{"file":"1234ABCD","version":"0.5.24","pid":1,"generation":4,"kind":"cache","reason":"slow request","elapsedMs":20000}
{"file":"1234ABCD","version":"0.5.24","pid":1,"generation":5,"kind":"gap","gap":"private"}
{"file":"1234ABCD","version":"0.5.24","pid":2,"generation":6,"kind":"cache","reason":"cold fill","elapsedMs":12000}
{"file":"1234ABCD","version":"0.5.24","pid":2,"generation":7,"kind":"gap"}
{"file":"1234ABCD","version":"0.5.24","pid":2,"generation":1,"kind":"cache","reason":"cold fill","elapsedMs":9999}
{"file":"1234ABCD","version":"0.5.24","pid":2,"generation":8,"kind":"cache","reason":"cold fill","elapsedMs":12000}
{"file":"private/path","version":"0.5.24","pid":1,"generation":1,"kind":"gap"}
{"file":"1234ABCD","version":"private","pid":1,"generation":1,"kind":"gap"}
'@ | Set-Content -LiteralPath $events

	$json = & $measure -Path $events
	if ($json -match 'private') { throw 'Report leaked an unfiltered field.' }
	$report = $json | ConvertFrom-Json
	if ($report.skippedLines -ne 2 -or $report.groups.Count -ne 1 -or $report.groups[0].file -ne '1234ABCD') {
		throw "Unexpected input filtering: $json"
	}
	$group = $report.groups[0]
	if ($group.version -ne '0.5.24' -or $group.gaps -ne 5 -or $group.zeroLossGaps -ne 1 -or
		$group.unknownLossGaps -ne 3 -or
		$group.largeGaps -ne 1 -or $group.invalidatedEntries -ne 500000 -or $group.droppedViews -ne 2) {
		throw "Unexpected gap counts: $json"
	}
	if ($group.slowFills -ne 4 -or $group.nextSlowFills -ne 2 -or
		$group.nextSlowGenerations -ne 1 -or $group.unmatchedUsnNextSlowFills -ne 2) {
		throw "Unexpected fill attribution: $json"
	}

	@'
{"version":"0.5.24","pid":1,"generation":1,"kind":"gap","invalidatedEntries":9,"droppedViews":0}
{"version":"0.5.24","pid":1,"generation":2,"kind":"cache","reason":"cold fill","elapsedMs":5}
'@ | Set-Content -LiteralPath $raw
	$report = & $measure -Path $raw -SlowMs 5 -LargeEntries 9 | ConvertFrom-Json
	if ($report.groups.Count -ne 1 -or $report.groups[0].file -ne 'single' -or
		$report.groups[0].largeGaps -ne 1 -or $report.groups[0].nextSlowFills -ne 1) {
		throw 'Unexpected single-tree report with custom thresholds.'
	}

	@'
{"version":"0.5.37","kind":"cache","command":"tracked","reason":"cold fill","workerPid":9,"trackedMode":"direct","trackedSkipped":3}
{"version":"0.5.38","kind":"cache","command":"tracked","reason":"partial fill","workerPid":9,"trackedMode":"fscache","trackedChecked":9,"trackedVerifySkipped":7,"trackedSkipped":4}
{"version":"0.5.38","kind":"cache","command":"tracked","reason":"partial fill","workerPid":9,"trackedMode":"fscache","trackedChecked":5,"trackedVerifySkipped":6}
{"version":"0.5.38","kind":"cache","command":"tracked","reason":"partial fill","trackedMode":"direct","trackedSkipped":10}
'@ | Set-Content -LiteralPath $raw
	$old, $new = (& $measure -Path $raw | ConvertFrom-Json).groups | Sort-Object version
	if ($old.trackedSkipped -ne 3 -or $old.trackedVerifySkipped -or
		$new.trackedSkipped -or $new.trackedVerifySkipped -ne 7) {
		throw 'Unexpected worker verification or skipped-lookup count.'
	}

	# Samples and terminal records can arrive before the queue record.
	# Interleaved worktrees and versions must not share a rebuild ID.
	@'
{"file":"1234ABCD","version":"0.5.29","kind":"gap","pid":1,"generation":7}
{"file":"1234ABCD","version":"0.5.29","kind":"foreground","command":"status","reason":"rebuild trigger","rebuildId":9007199254740993,"elapsedMs":74.586,"cacheBeginMs":22.903,"sampleDrops":2}
{"file":"1234ABCD","version":"0.5.29","kind":"rebuild","command":"watch","reason":"completed","rebuildId":9007199254740993,"rebuildDetail":"ready","elapsedMs":2801.81,"workerMs":2800.77,"validationMs":0.43}
{"file":"1234ABCD","version":"0.5.28","kind":"foreground","command":"status","reason":"after rebuild","rebuildId":9007199254740993,"directoryHit":true}
{"file":"1234ABCD","version":"0.5.29","kind":"rebuild","command":"watch","reason":"queued","rebuildId":9007199254740993,"trigger":"monitoring gap","startupMs":111.6,"elapsedMs":0}
{"file":"1234ABCD","version":"0.5.29","kind":"rebuild","command":"watch","reason":"started","rebuildId":9007199254740993,"queueMs":0}
{"file":"1234ABCD","version":"0.5.29","kind":"bypass","command":"watch","reason":"activity queue full","sampleDrops":1}
{"file":"1234ABCD","version":"0.5.29","kind":"foreground","command":"status","reason":"rebuild in progress","rebuildId":9007199254740993,"elapsedMs":47.553,"cacheBeginMs":0}
{"file":"1234ABCD","version":"0.5.29","kind":"foreground","command":"status","reason":"rebuild in progress","rebuildId":9007199254740993,"elapsedMs":500}
{"file":"1234ABCD","version":"0.5.29","kind":"foreground","command":"status","reason":"rebuild during command","rebuildId":9007199254740993,"elapsedMs":501.25,"cachePublishMs":1.125}
{"file":"ABCDEF12","version":"0.5.29","kind":"foreground","command":"status","reason":"after rebuild","rebuildId":9007199254740993,"trackedHits":0,"directoryHit":false}
{"file":"1234ABCD","version":"0.5.29","kind":"cache","command":"tracked","reason":"cold fill","workerPid":2,"rebuildId":9007199254740993,"pid":1,"generation":8,"elapsedMs":2910}
{"file":"1234ABCD","version":"0.5.29","kind":"foreground","command":"status","reason":"after rebuild","rebuildId":9007199254740993,"elapsedMs":57.4,"trackedHits":23,"directoryHit":true,"cachePublishMs":0.2}
{"file":"1234ABCD","version":"0.5.29","kind":"gap","pid":1,"generation":9}
{"file":"1234ABCD","version":"0.5.29","kind":"rebuild","command":"watch","reason":"failed","rebuildId":9007199254740992,"rebuildDetail":"worker timeout","queueDrops":3,"sampleDrops":4}
{"file":"1234ABCD","version":"0.5.29","kind":"cache","reason":"partial fill","pid":1,"generation":10,"elapsedMs":1000}
{"file":"1234ABCD","version":"0.5.29","kind":"foreground","command":"show","reason":"slow command","elapsedMs":10000}
'@ | Set-Content -LiteralPath $events
	$json = & $measure -Path $events -SlowMs 1000
	# A JSON round trip through double would hide a long fractional tail.
	# Three-decimal inputs need at most one extra digit for the median.
	if ($json -match '"(medianMs|p95Ms|maxMs)"\s*:\s*\d+\.\d{5,}') {
		throw 'Unexpected rounding noise in activity timing JSON.'
	}
	$report = $json | ConvertFrom-Json
	if ($json -match '900719925474099' -or $report.skippedLines -or $report.groups.Count -ne 3) {
		throw 'Unexpected event filtering or exposed task ID.'
	}
	$g = $report.groups[0]
	if ($g.runs -ne 2 -or $g.missingIdentity -or $g.queueDrops -ne 3 -or $g.sampleDrops -ne 7 -or
		$g.fills -ne 2 -or $g.slowFills -ne 2 -or $g.workerFills -ne 1 -or $g.workerFillMs -ne 2910 -or
		$g.slowWorkerFills -ne 1 -or
		$g.nextSlowGenerations -ne 1 -or $g.nextSlowFills -ne 1) {
		throw 'Unexpected generation or worker attribution.'
	}
	$trigger, $during, $midCommand, $after, $slow = $g.foreground
	if ($g.foregroundEvents -ne 6 -or $g.foreground.Count -ne 5 -or $trigger.unlinked -or
		$trigger.reason -ne 'rebuild trigger' -or $trigger.trigger -ne 'monitoring gap' -or
		$trigger.medianMs -ne 74.586 -or $trigger.cacheBegin.maxMs -ne 22.903 -or $trigger.cachePublish.timed -or
		$during.samples -ne 2 -or $during.timed -ne 2 -or $during.slow -ne 1 -or $during.medianMs -ne 273.7765 -or
		$during.p95Ms -ne 500 -or $during.cacheBegin.timed -ne 1 -or $during.cacheBegin.maxMs -ne 0 -or
		$midCommand.reason -ne 'rebuild during command' -or $midCommand.unlinked -or
		$midCommand.trigger -ne 'monitoring gap' -or $midCommand.slow -ne 1 -or $midCommand.cachePublish.maxMs -ne 1.125 -or
		$after.reused -ne 1 -or $after.reuseSamples -ne 1 -or $after.cachePublish.medianMs -ne 0.2 -or
		$slow.command -ne 'show' -or $slow.over10s -ne 1 -or $slow.unlinked) {
		throw 'Unexpected foreground timing or reuse.'
	}
	$r = $g.rebuilds
	$ready = $r.outcomes | Where-Object rebuildDetail -EQ 'ready'
	if ($g.rebuildEvents -ne 4 -or $r.tasks -ne 2 -or $r.completed -ne 1 -or $r.failed -ne 1 -or
		$r.missingQueue -ne 1 -or $r.missingStart -ne 1 -or $r.missingEnd -or $ready.medianMs -ne 2801.81 -or
		$ready.startup.maxMs -ne 111.6 -or $ready.queue.timed -ne 1 -or $ready.queue.maxMs -ne 0 -or
		$ready.worker.maxMs -ne 2800.77 -or $ready.validation.maxMs -ne 0.43) {
		throw 'Unexpected rebuild timing or outcome.'
	}
	$otherVersion, $otherFile = $report.groups[1,2].foreground
	if ($otherVersion.unlinked -ne 1 -or $otherFile.unlinked -ne 1 -or $otherFile.reused -or
		$otherVersion.reused -ne 1 -or $otherVersion.trigger -or $otherFile.trigger) {
		throw 'Unexpected cross-worktree or cross-version association.'
	}

	@'
{"version":"0.5.29","kind":"rebuild","command":"watch","reason":"cancelled","rebuildId":1,"trigger":"private","rebuildDetail":"private"}
{"version":"0.5.29","kind":"rebuild","command":"watch","reason":"cancelled","rebuildId":1,"elapsedMs":12}
{"version":"0.5.29","kind":"rebuild","command":"watch","reason":"started","rebuildId":2,"elapsedMs":32}
{"version":"0.5.29","kind":"rebuild","command":"watch","reason":"completed","rebuildId":3,"elapsedMs":42}
{"version":"0.5.29","kind":"rebuild","command":"watch","reason":"failed","rebuildId":3}
{"version":"0.5.29","kind":"rebuild","command":"watch","reason":"private","rebuildId":4}
{"version":"0.5.29","kind":"rebuild","command":"watch","reason":"queued","rebuildId":0}
{"version":"0.5.29","kind":"foreground","command":"private","reason":"rebuild during command","trigger":"private","directoryHit":"true","trackedHits":"1","elapsedMs":-1,"cacheBeginMs":"private","sampleDrops":4294967296}
{"version":"0.5.29","kind":"foreground","command":"cat-file","reason":"private","rebuildId":"private","elapsedMs":"1"}
'@ | Set-Content -LiteralPath $raw
	$json = & $measure -Path $raw
	if ($json -match 'private') { throw 'Exposed unsafe activity labels.' }
	$g = ($json | ConvertFrom-Json).groups[0]
	$r = $g.rebuilds
	$cancelled = $r.outcomes | Where-Object reason -EQ 'cancelled'
	$sample = $g.foreground[0]
	if ($r.tasks -ne 3 -or $r.cancelled -ne 1 -or $cancelled.medianMs -ne 12 -or $r.unlinkedEvents -ne 2 -or
		$r.conflictingEnds -ne 1 -or $r.missingEnd -ne 1 -or ($r.outcomes | Where-Object maxMs -GT 12) -or
		$sample.unlinked -ne 1 -or $sample.command -ne 'other' -or $sample.reused -or $sample.reuseSamples -or
		$sample.timed -or $null -ne $sample.maxMs -or $null -ne $sample.cacheBegin.p95Ms -or $g.sampleDrops -ne 4294967296) {
		throw 'Unexpected handling of missing, duplicated or malformed observations.'
	}

	# The same PID and rebuild ID can appear in other versions. A fill is
	# not an additional foreground sample, even if its query fields match.
	@'
{"version":"0.5.29","kind":"foreground","reason":"rebuild in progress","rebuildId":1,"command":"status","elapsedMs":600,"directoriesVisited":100}
{"version":"0.5.30","kind":"gap","pid":4,"generation":1}
{"version":"0.5.30","kind":"service","command":"watch","pid":4,"reason":"started","serviceDetail":"cold start","rebuildId":1,"serviceId":111,"jobObject":"kill on close"}
{"version":"0.5.30","kind":"service","command":"watch","pid":4,"reason":"started","serviceDetail":"cold start","rebuildId":3,"serviceId":222,"jobObject":"private"}
{"version":"0.5.30","kind":"cache","command":"directory","pid":4,"generation":2,"workerPid":5,"reason":"cold fill","elapsedMs":10000,"directoryQuery":"status","directoryWalkMs":9999}
{"version":"0.5.30","kind":"foreground","reason":"rebuild in progress","rebuildId":1,"command":"status","elapsedMs":501,"trackedHits":30,"trackedChecked":3,"preloadLstat":2,"refreshLstat":0,"directoryQuery":"status","directoryDisplay":"normal","directoryFallback":"dirty path","pathspecKind":"glob","directoryRestore":"partial","directoryWritable":true,"directoryPrefix":false,"directoryUntracked":true,"directoryWalkMs":100,"directoryPrepareMs":40,"untrackedVerifyMs":37.5,"directoryHooksMs":10,"directoryEncodeMs":50,"untrackedEncodeMs":45,"directoriesVisited":1,"directoriesReused":20,"untrackedVerified":70,"untrackedEncoded":75}
{"version":"0.5.30","kind":"foreground","reason":"rebuild in progress","rebuildId":1,"command":"status","elapsedMs":701,"trackedHits":0,"trackedChecked":5,"directoryHit":true,"directoryQuery":"status","directoryDisplay":"normal","directoryFallback":"dirty path","pathspecKind":"glob","directoryRestore":"partial","directoryWritable":true,"directoryPrefix":false,"directoryUntracked":true,"directoryWalkMs":0,"directoryPrepareMs":-1,"directoryEncodeMs":"private","directoriesVisited":0,"directoriesReused":2,"untrackedVerified":2147483648}
{"version":"0.5.30","kind":"foreground","reason":"slow command","command":"ls-files","elapsedMs":502,"directoryQuery":"ls-files","directoryFallback":"pathspec","pathspecKind":"exclude","directoryRestore":"scope","directoryDisplay":"private","directoryPrefix":"private","directoryUntracked":false}
{"version":"0.5.30","kind":"foreground","reason":"slow command","command":"status","directoryQuery":"private","directoryWalkMs":1234}
{"version":"0.5.30","kind":"rebuild","command":"watch","reason":"completed","rebuildId":1,"progressBatches":2,"firstVerifiedMs":180,"workerExitCode":0,"ownerExitCode":-1,"elapsedMs":321,"handoffEntries":5000}
{"version":"0.5.30","kind":"rebuild","command":"watch","reason":"completed","rebuildId":1,"progressBatches":2,"firstVerifiedMs":180,"workerExitCode":0,"ownerExitCode":-1,"elapsedMs":321,"handoffEntries":5000}
{"version":"0.5.30","kind":"rebuild","command":"watch","reason":"queued","rebuildId":1,"trigger":"cold start","triggerKind":"tracked","triggerCommand":"status","triggerPlan":"normal","progressBatches":0}
{"version":"0.5.30","kind":"rebuild","command":"watch","reason":"queued","rebuildId":2,"triggerKind":"private","triggerCommand":"private","triggerPlan":"private","progressBatches":0,"workerExitCode":2147483648}
'@ | Set-Content -LiteralPath $raw
	$json = & $measure -Path $raw
	$report = $json | ConvertFrom-Json
	$old, $g = $report.groups
	if ($json -match 'private' -or $report.skippedLines -or $old.foregroundDirectories.Count -or
		$old.foreground[0].unlinked -ne 1 -or $g.foregroundDirectories.Count -ne 2 -or
		$g.service[0].serviceDetail -ne 'cold start' -or $g.service[0].events -ne 2 -or
		$g.service[0].earlierStartsWithoutStop -ne 1 -or $g.service[0].killOnClose -ne 1 -or
		$g.service[0].withRebuildId -ne 2 -or $g.service[0].unlinked -ne 1 -or $g.rebuilds.queuedOnly -ne 1 -or
		$g.nextFills -or $g.missingIdentity -or $g.workerFills -ne 1) {
		throw 'Unexpected classification, service boundary or exposure of private labels.'
	}
	$hot, $bypass = $g.foregroundDirectories
	if ($hot.samples -ne 2 -or $hot.medianMs -ne 601 -or $hot.p95Ms -ne 701 -or $hot.pathspecKind -ne 'glob' -or
		$hot.directoryFallback -ne 'dirty path' -or $hot.directoryRestore -ne 'partial' -or
		!$hot.directoryWritable -or $hot.directoryPrefix -ne $false -or !$hot.directoryUntracked -or
		$hot.directoryWalk.timed -ne 2 -or $hot.directoryWalk.medianMs -ne 50 -or $hot.directoryWalk.p95Ms -ne 100 -or
		$hot.directoryPrepare.timed -ne 1 -or $hot.directoryPrepare.maxMs -ne 40 -or $hot.untrackedVerify.medianMs -ne 37.5 -or
		$hot.directoryHooks.p95Ms -ne 10 -or $hot.directoryEncode.p95Ms -ne 50 -or $hot.untrackedEncode.p95Ms -ne 45 -or
		$hot.directoriesVisited -ne 1 -or $hot.directoriesReused -ne 22 -or $hot.untrackedVerified -ne 70 -or
		$hot.untrackedEncoded -ne 75 -or $bypass.command -ne 'ls-files' -or $bypass.pathspecKind -ne 'exclude' -or
		$bypass.directoryWalk.timed -or $null -ne $bypass.directoriesVisited -or $null -ne $bypass.directoryPrefix) {
		throw 'Unexpected command and directory timing or work counts.'
	}
	$s = $g.foreground[0]
	$done = $g.rebuilds.outcomes | Where-Object reason -EQ completed
	$missing = $g.rebuilds.outcomes | Where-Object reason -EQ 'missing end'
	if ($s.trackedSamples -ne 2 -or $s.trackedReused -ne 1 -or $s.reused -ne 2 -or $s.trackedHits -ne 30 -or
		$s.trackedChecked -ne 8 -or $s.preloadLstat -ne 2 -or $s.refreshLstat -ne 0 -or $s.trigger -ne 'cold start' -or
		$done.triggerKind -ne 'tracked' -or $done.triggerCommand -ne 'status' -or $done.triggerPlan -ne 'normal' -or
		$done.progressBatches -ne 2 -or $done.firstVerified.timed -ne 1 -or $done.firstVerified.p95Ms -ne 180 -or
		$done.handoffEntries -ne 5000 -or $null -ne $missing.handoffEntries -or
		$done.ownerExitCode -ne -1 -or $done.workerExitCode -ne 0 -or $missing.progressBatches -ne 0 -or
		$null -ne $missing.workerExitCode -or $missing.firstVerified.timed) {
		throw 'Unexpected concurrent tracked reuse, progress or outcome attribution.'
	}

	@'
{"version":"0.5.30","kind":"foreground","command":"ls-files","directoryQuery":"ls-files","directoryPrepareMs":10,"directoryPrefetchMs":2,"prefetched":10,"prefetchUnused":4,"untrackedEncoded":15,"untrackedCopied":9,"listingsAvailable":9,"listingsReused":11}
{"version":"0.5.30","kind":"foreground","command":"ls-files","directoryQuery":"ls-files","directoryPrefetchMs":0,"prefetched":9,"prefetchUnused":0,"untrackedEncoded":0,"untrackedCopied":0}
{"version":"0.5.30","kind":"foreground","command":"ls-files","directoryQuery":"ls-files","prefetched":44,"prefetchUsed":1000,"untrackedEncoded":1,"untrackedCopied":2}
{"version":"0.5.30","kind":"foreground","command":"ls-files","directoryQuery":"ls-files","prefetched":7,"prefetchUnused":9,"untrackedCopied":3}
{"version":"0.5.30","kind":"foreground","command":"ls-files","directoryQuery":"ls-files","directoryDisplay":"all","prefetched":4,"prefetchUsed":4,"untrackedEncoded":4}
{"version":"0.5.30","kind":"rebuild","command":"watch","reason":"cancelled","rebuildId":1,"rebuildDetail":"index unavailable"}
{"version":"0.5.30","kind":"rebuild","command":"watch","reason":"cancelled","rebuildId":2,"rebuildDetail":"ticket invalidated"}
'@ | Set-Content -LiteralPath $raw
	$g = (& $measure -Path $raw | ConvertFrom-Json).groups[0]
	$hot, $old = $g.foregroundDirectories
	if ($hot.directoryPrefetch.timed -ne 2 -or $hot.directoryPrefetch.medianMs -ne 1 -or
		$hot.directoryPrepare.p95Ms -ne 10 -or $hot.prefetchUsed -ne 15 -or $hot.prefetchUnused -ne 4 -or
		$hot.listingsAvailable -ne 9 -or $hot.listingsReused -ne 11 -or
		$hot.untrackedEncoded -ne 16 -or $hot.untrackedCopied -ne 9 -or
		$null -ne $old.prefetchUsed -or $null -ne $old.prefetchUnused -or $null -ne $old.untrackedCopied -or
		$g.rebuilds.outcomes.rebuildDetail -notcontains 'index unavailable' -or
		$g.rebuilds.outcomes.rebuildDetail -notcontains 'ticket invalidated') {
		throw 'Unexpected prefetch use, copied nodes or cancellation details.'
	}

	@'
{"version":"0.5.31","kind":"foreground","command":"ls-files","directoryQuery":"ls-files","directoryFallback":"rebuild","prefetchDetail":"changed","prefetched":8,"prefetchUnused":8}
{"version":"0.5.31","kind":"foreground","command":"ls-files","directoryQuery":"ls-files","directoryFallback":"rebuild","prefetchDetail":"scoped change","listingsDetail":"scoped reuse and retry","prefetched":8,"prefetchUnused":3}
{"version":"0.5.31","kind":"foreground","command":"ls-files","directoryQuery":"ls-files","directoryFallback":"rebuild","prefetchDetail":"watch error"}
{"version":"0.5.31","kind":"foreground","command":"ls-files","directoryQuery":"ls-files","directoryFallback":"rebuild","prefetched":8,"prefetchUnused":0}
{"version":"0.5.31","kind":"foreground","command":"ls-files","directoryQuery":"ls-files","directoryFallback":"rebuild","prefetchDetail":"private","listingsDetail":"private"}
'@ | Set-Content -LiteralPath $raw
	$groups = (& $measure -Path $raw | ConvertFrom-Json).groups[0].foregroundDirectories
	$plain, $changed, $scoped, $failed = $groups
	if ($groups.Count -ne 4 -or $null -ne $plain.prefetchDetail -or $plain.samples -ne 2 -or $plain.prefetchUsed -ne 8 -or
		$changed.prefetchDetail -ne 'changed' -or $changed.prefetchUsed -ne 0 -or
		$scoped.prefetchDetail -ne 'scoped change' -or $scoped.prefetchUsed -ne 5 -or
		$scoped.listingsDetail -ne 'scoped reuse and retry' -or $null -ne $plain.listingsDetail -or
		$failed.prefetchDetail -ne 'watch error' -or $null -ne $failed.prefetchUnused) {
		throw 'Unexpected prefetch watch classification or usage totals.'
	}

	@'
{"version":"0.5.34","kind":"foreground","command":"status","elapsedMs":10000,"directoryPrefetchMs":5000,"indexEntries":6,"preloadLstat":3}
{"version":"0.5.35","kind":"foreground","command":"status","elapsedMs":10000,"directoryWalkMs":3000,"directoryPrefetchMs":2000,"indexEntries":5,"preloadLstat":2,"preloadMs":0,"preloadRoute":"direct","limitedScans":2}
{"version":"0.5.35","kind":"foreground","command":"status","elapsedMs":10000,"directoryWalkMs":4999.999,"indexEntries":5,"preloadLstat":3,"preloadMs":10000.001,"preloadRoute":"fscache","limitedScans":3}
{"version":"0.5.35","kind":"foreground","command":"status","elapsedMs":10000,"directoryWalkMs":10000.001,"preloadMs":10000,"preloadRoute":"mixed"}
{"version":"0.5.35","kind":"foreground","command":"status","elapsedMs":10000,"directoryWalkMs":10000.002,"indexEntries":0,"preloadLstat":1,"preloadMs":"1","preloadRoute":"private","limitedScans":1.5,"trackedHits":1,"trackedLateHits":1}
{"version":"0.5.35","kind":"foreground","command":"status","elapsedMs":9999.999,"directoryWalkMs":5000,"indexEntries":2,"preloadLstat":1,"preloadMs":-1,"preloadRoute":"DIRECT","limitedScans":-1}
{"version":"0.5.35","kind":"foreground","command":"diff","preloadMs":0,"limitedScans":0,"trackedHits":1,"trackedLateHits":1}
'@ | Set-Content -LiteralPath $raw
	$json = & $measure -Path $raw -SlowMs 5
	$old, $g = ($json | ConvertFrom-Json).groups
	$legacy = $old.foreground[0]
	$missing, $s = $g.foreground
	if ($legacy.longDirectory -ne 1 -or $legacy.longPreload -ne 1 -or $legacy.longBoth -ne 1 -or
		$legacy.preload.timed -or $null -ne $legacy.preload.medianMs -or $null -ne $legacy.limitedScans -or
		$g.foreground.Count -ne 2 -or $s.samples -ne 5 -or $s.over10s -ne 4 -or
		$s.longDirectory -ne 2 -or $s.longPreload -ne 1 -or $s.longBoth) {
		throw 'Unexpected long foreground sample counts or overlap.'
	}
	if ($json -match 'private' -or $missing.preload.timed -or $null -ne $missing.limitedScans -or
		$null -ne $missing.trackedLateHits -or $null -ne $s.trackedLateHits -or
		$s.preload.timed -ne 2 -or $s.preload.medianMs -ne 5000 -or $s.preload.p95Ms -ne 10000 -or
		$s.preload.maxMs -ne 10000 -or $s.limitedScans -ne 5 -or
		$s.directRoutes -ne 1 -or $s.fsCacheRoutes -ne 1 -or $s.mixedRoutes -ne 1) {
		throw 'Unexpected preload timing, route or scan counts.'
	}

	# Match RebuildReportTests on zero, missing, and inconsistent measurements.
	# Only queue loss or invalid events break the gap sequence across USN state.
	@'
{"version":"0.5.38","kind":"foreground","command":"status","elapsedMs":1200,"trackedHits":4}
{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":500,"mainThreadCpuMs":500.002,"directoryQuery":"status","directoryWalkMs":10,"directoryOpenWarnings":2,"directoryWarningMs":100.125,"preloadRoute":"direct","trackedHits":7,"trackedLateHits":3}
{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":600,"mainThreadCpuMs":0,"directoryWalkMs":5,"directoryOpenWarnings":0,"directoryWarningMs":1,"preloadRoute":"mixed","trackedHits":0,"trackedLateHits":0}
{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":500,"mainThreadCpuMs":"private","directoryOpenWarnings":1,"directoryWarningMs":0,"preloadRoute":"direct","trackedLateHits":1}
{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":499.999,"mainThreadCpuMs":8,"directoryOpenWarnings":4,"directoryWarningMs":500,"preloadRoute":"direct","trackedHits":2,"trackedLateHits":3}
{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":20000000000000,"mainThreadCpuMs":18446744073710,"directoryOpenWarnings":3,"directoryWarningMs":18446744073710,"preloadRoute":"fscache","trackedHits":5,"trackedLateHits":5}
{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":"private","mainThreadCpuMs":4,"directoryOpenWarnings":2147483648,"directoryWarningMs":2,"trackedLateHits":true}
{"version":"0.5.39","kind":"foreground","command":"diff-files","pathspecItems":3,"pathspecKind":"literal","preloadRoute":"fscache","trackedHits":0,"trackedLateHits":0}
{"version":"0.5.39","kind":"cache","command":"tracked","elapsedMs":700,"mainThreadCpuMs":8,"directoryOpenWarnings":1,"directoryWarningMs":1,"preloadRoute":"fscache","trackedHits":2,"trackedLateHits":1,"pid":7,"generation":10}
{"version":"0.5.39","kind":"gap","command":"watch","pid":7,"generation":10,"deleteStage":"index named"}
{"version":"0.5.39","kind":"usn","command":"watch","reason":"requesting"}
{"version":"0.5.39","kind":"usn","command":"watch","reason":"ready","sampleDrops":9,"generation":99}
{"version":"0.5.39","kind":"usn","command":"watch","reason":"denied","pid":8}
{"version":"0.5.39","kind":"usn","command":"watch","reason":"failed","detail":"private"}
{"version":"0.5.39","kind":"usn","command":"watch","reason":"proven","deleteStage":"index sampled"}
{"version":"0.5.39","kind":"cache","command":"tracked","reason":"cold fill","pid":7,"generation":11,"elapsedMs":12000}
{"version":"0.5.39","kind":"invalidate","command":"watch","pid":7,"generation":11,"deleteStage":"index named"}
{"version":"0.5.39","kind":"invalidate","command":"watch","pid":7,"generation":11,"deleteStage":"index sampled"}
{"version":"0.5.39","kind":"gap","command":"watch","pid":7,"generation":11}
{"version":"0.5.39","kind":"usn","command":"watch","reason":"proven","queueDrops":3}
{"version":"0.5.39","kind":"cache","command":"tracked","reason":"cold fill","pid":7,"generation":12,"elapsedMs":12000}
{"version":"0.5.39","kind":"gap","command":"watch","pid":7,"generation":12}
{"version":"0.5.39","kind":"usn","command":"status","reason":"ready"}
{"version":"0.5.39","kind":"usn","command":"watch","reason":"private"}
{"version":"0.5.39","kind":"cache","command":"tracked","reason":"cold fill","pid":7,"generation":13,"elapsedMs":12000}
'@ | Set-Content -LiteralPath $raw
	$json = & $measure -Path $raw
	$report = $json | ConvertFrom-Json
	$old, $g = $report.groups | Sort-Object version
	$legacy = $old.foreground[0]
	$diff, $s = $g.foreground
	if ($json -match 'private' -or $null -ne $legacy.trackedLateHits -or $null -ne $legacy.directoryOpenWarnings -or
		$legacy.mainThreadCpu.timed -or $legacy.directoryWarning.timed -or $g.foreground.Count -ne 2 -or
		$diff.command -ne 'diff-files' -or $diff.trackedLateSamples -ne 1 -or $diff.trackedLateHits -ne 0 -or
		$g.foregroundDirectories.Count -ne 1 -or $g.foregroundDirectories[0].directoryWalk.maxMs -ne 10) {
		throw 'Unexpected missing observations or extra directory query.'
	}
	if ($s.samples -ne 6 -or $s.trackedHits -ne 14 -or $s.trackedReused -ne 3 -or
		$s.trackedLateHits -ne 8 -or $s.trackedLateSamples -ne 3 -or
		$s.directoryOpenWarnings -ne 10 -or $s.directoryWarningSamples -ne 4 -or
		$s.mainThreadCpu.timed -ne 2 -or $s.mainThreadCpu.medianMs -ne 250.001 -or $s.mainThreadCpu.p95Ms -ne 500.002 -or
		$s.directoryWarning.timed -ne 2 -or $s.directoryWarning.medianMs -ne 50.0625 -or $s.directoryWarning.maxMs -ne 100.125) {
		throw 'Unexpected late tracked hits, main thread CPU, or directory warnings.'
	}
	if ($report.skippedLines -ne 2 -or $g.missingIdentity -or $g.runs -ne 3 -or $g.queueDrops -ne 3 -or
		$g.sampleDrops -or $g.nextFills -ne 1 -or $g.nextSlowFills -ne 1 -or $g.gaps -ne 3 -or $g.service.Count) {
		throw 'USN helper events affected the wrong generation or drop counts.'
	}
	$stages = $g.monitoring | ForEach-Object { "$($_.kind)/$($_.deleteStage)" }
	if ($stages.Count -ne 3 -or 'gap/index named' -notin $stages -or 'invalidate/index named' -notin $stages -or
		'invalidate/index sampled' -notin $stages) {
		throw 'Index history stages did not stay grouped by event kind.'
	}

	# Refused opens can repeat. A malformed subset must not erase the
	# original prefetch pair, or be balanced against a second command.
	@'
{"version":"0.5.36","kind":"foreground","command":"status","directoryQuery":"status","prefetchStage":"read","prefetched":8,"prefetchUnused":2,"prefetchCandidates":12,"prefetchPlanned":10,"prefetchAttempted":9,"prefetchSkipped":1,"prefetchAccepted":7,"prefetchCovered":6,"prefetchScopes":3,"prefetchInvalidated":2,"prefetchExpired":9,"listingsAvailable":8,"listingsReused":11,"listingsCovered":6,"listingsScopes":1,"listingsInvalidated":1,"listingsExpired":16,"prefetchRechecked":15,"listingsRechecked":23}
{"version":"0.5.36","kind":"foreground","command":"status","directoryQuery":"status","prefetchStage":"read","prefetched":1,"prefetchUnused":0,"prefetchCandidates":2,"prefetchPlanned":2,"prefetchAttempted":1,"prefetchSkipped":0,"prefetchAccepted":0,"prefetchCovered":2,"prefetchScopes":1,"prefetchInvalidated":0,"prefetchExpired":0,"listingsAvailable":8,"listingsReused":0,"listingsCovered":9,"listingsScopes":1,"listingsInvalidated":0,"listingsExpired":0,"prefetchRechecked":55,"listingsRechecked":66}
{"version":"0.5.36","kind":"foreground","command":"status","directoryQuery":"status","prefetchStage":"accept","prefetched":1,"prefetchUnused":1,"prefetchCandidates":2,"prefetchPlanned":2,"prefetchAttempted":1,"prefetchSkipped":1,"prefetchAccepted":0,"prefetchCovered":0,"prefetchScopes":0,"prefetchInvalidated":0,"prefetchExpired":0,"prefetchRechecked":0,"listingsRechecked":7}
{"version":"0.5.36","kind":"foreground","command":"status","directoryQuery":"status","prefetchStage":"borrow","prefetchCandidates":1,"prefetchRechecked":5,"listingsAvailable":1,"listingsReused":0,"listingsCovered":0,"listingsScopes":0,"listingsInvalidated":0,"listingsExpired":0,"listingsRechecked":0}
{"version":"0.5.36","kind":"foreground","command":"status","directoryQuery":"status","prefetchStage":"private","listingsAvailable":1,"listingsReused":1,"listingsScopes":1,"listingsInvalidated":2,"listingsCovered":1,"listingsExpired":0}
{"version":"0.5.36","kind":"foreground","command":"status","directoryQuery":"status","prefetchStage":"accept","prefetched":0,"prefetchUnused":0,"prefetchCandidates":1,"prefetchPlanned":1,"prefetchAttempted":0,"prefetchSkipped":1,"prefetchAccepted":0,"prefetchCovered":0,"prefetchScopes":0,"prefetchInvalidated":0,"prefetchExpired":0,"prefetchRechecked":-1}
{"version":"0.5.36","kind":"foreground","command":"status","directoryQuery":"status","prefetchStage":"read","prefetched":1,"prefetchUnused":0,"prefetchCandidates":1,"prefetchPlanned":1,"prefetchAttempted":1,"prefetchSkipped":0,"prefetchAccepted":1,"prefetchCovered":0,"prefetchScopes":0,"prefetchInvalidated":0,"prefetchExpired":0,"prefetchRechecked":"1","listingsAvailable":1,"listingsReused":0,"listingsCovered":0,"listingsScopes":0,"listingsInvalidated":0,"listingsExpired":0,"listingsRechecked":2147483648}
{"version":"0.5.36","kind":"foreground","command":"status","directoryQuery":"status","prefetchStage":"borrow","prefetched":1,"prefetchUnused":1,"prefetchCandidates":1,"prefetchPlanned":1,"prefetchAttempted":1,"prefetchSkipped":0,"prefetchAccepted":0,"prefetchCovered":0,"prefetchScopes":0,"prefetchInvalidated":0,"prefetchExpired":0}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"completed","rebuildId":61,"foregroundOffers":3,"foregroundBatches":2,"foregroundRejected":1,"foregroundVerified":23,"workerVerified":41,"foregroundRejectReason":"stale ticket"}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"queued","rebuildId":61,"foregroundOffers":1,"foregroundBatches":1,"foregroundRejected":0,"foregroundVerified":99,"workerVerified":42}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"completed","rebuildId":61,"foregroundOffers":3,"foregroundBatches":2,"foregroundRejected":1,"foregroundVerified":23,"workerVerified":41,"foregroundRejectReason":"stale ticket"}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"cancelled","rebuildId":62,"foregroundOffers":0,"foregroundBatches":0,"foregroundRejected":0,"foregroundVerified":0,"workerVerified":0,"foregroundRejectReason":"capacity"}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"completed","rebuildId":63,"foregroundOffers":1,"foregroundBatches":1,"foregroundRejected":0,"foregroundVerified":1,"workerVerified":20}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"completed","rebuildId":63,"foregroundOffers":1,"foregroundBatches":1,"foregroundRejected":0,"foregroundVerified":1,"workerVerified":21}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"failed","rebuildId":64,"foregroundOffers":1,"foregroundBatches":0,"foregroundRejected":1,"foregroundVerified":9,"workerVerified":0,"foregroundRejectReason":"private"}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"completed","rebuildId":65,"foregroundOffers":0,"foregroundBatches":0,"foregroundRejected":0,"foregroundVerified":0,"workerVerified":0}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"completed","rebuildId":65,"foregroundRejected":1,"foregroundRejectReason":"capacity"}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"completed","rebuildId":66,"foregroundRejected":1,"foregroundRejectReason":"capacity"}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"completed","rebuildId":66,"foregroundOffers":0,"foregroundBatches":0,"foregroundRejected":0,"foregroundVerified":0,"workerVerified":0}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"completed","rebuildId":67,"foregroundRejected":1,"foregroundRejectReason":"capacity","ForegroundRejected":0,"elapsedMs":"2026-12-24T01:00:00Z","extra":{"foregroundRejected":0}}
{"version":"0.5.36","kind":"rebuild","command":"watch","reason":"completed","rebuildId":68,"rebuild\u0049d":69}
{"version":"0.5.36","kind":"gap","pid":1,"generation":1}
{"version":"0.5.36","kind":"foreground","command":"status","directoryQuery":"status","prefetchStage":"read","prefetchStage":"borrow"}
{"version":"0.5.36","kind":"cache","reason":"cold fill","pid":1,"generation":2}
'@ | Set-Content -LiteralPath $raw
	$json = & $measure -Path $raw
	$report = $json | ConvertFrom-Json
	$g = $report.groups[0]
	if ($report.skippedLines -ne 2 -or $g.runs -ne 2 -or $g.nextFills -or $g.foregroundEvents -ne 8) {
		throw 'Repeated JSON names must break attribution without discarding unrelated rows.'
	}
	$read = $g.foregroundDirectories | Where-Object prefetchStage -EQ 'read'
	$accept = $g.foregroundDirectories | Where-Object prefetchStage -EQ 'accept'
	$borrow = $g.foregroundDirectories | Where-Object prefetchStage -EQ 'borrow'
	$unknown = $g.foregroundDirectories | Where-Object { $null -eq $_.prefetchStage }
	if ($json -match 'private' -or $g.foregroundDirectories.Count -ne 4 -or $read.samples -ne 2 -or
		$read.prefetchSamples -ne 1 -or $read.prefetchCandidates -ne 12 -or $read.prefetchPlanned -ne 10 -or
		$read.prefetchAttempted -ne 9 -or $read.prefetched -ne 8 -or $read.prefetchAccepted -ne 7 -or
		$read.prefetchSkipped -ne 1 -or $read.prefetchExpired -ne 9 -or $read.prefetchCovered -ne 6 -or
		$read.prefetchScopes -ne 3 -or $read.prefetchInvalidated -ne 2 -or $read.prefetchUsed -ne 7 -or
		$read.listingsSamples -ne 1 -or $read.listingsCovered -ne 6 -or $read.listingsScopes -ne 1 -or
		$read.listingsInvalidated -ne 1 -or $read.listingsExpired -ne 16 -or $read.listingsReused -ne 11 -or
		$accept.prefetchSamples -ne 1 -or $accept.prefetchAccepted -ne 0 -or $borrow.prefetchSamples -or
		$borrow.PSObject.Properties['prefetchAccepted'] -or $unknown.samples -ne 4 -or
		$unknown.prefetchSamples -ne 3 -or $unknown.prefetchAccepted -ne 1 -or $unknown.listingsSamples -ne 1) {
		throw 'Unexpected prefetch stage, scope loss or handling of partial command observations.'
	}
	if ($read.prefetchRechecked -ne 15 -or $read.listingsRechecked -ne 23 -or
		$accept.prefetchRechecked -ne 0 -or $accept.PSObject.Properties['listingsRechecked'] -or
		$borrow.listingsRechecked -ne 0 -or $borrow.PSObject.Properties['prefetchRechecked'] -or
		$unknown.PSObject.Properties['prefetchRechecked'] -or $unknown.PSObject.Properties['listingsRechecked']) {
		throw 'Policy rechecks require complete counters for the same source and may exceed unique pages.'
	}
	$r = $g.rebuilds
	$done = $r.outcomes | Where-Object foregroundRejectReason -EQ 'stale ticket'
	$partial = $r.outcomes | Where-Object foregroundRejectReason -EQ 'capacity'
	$cancelled = $r.outcomes | Where-Object reason -EQ cancelled
	$failed = $r.outcomes | Where-Object reason -EQ failed
	$conflict = $r.outcomes | Where-Object reason -EQ 'conflicting ends'
	if ($r.tasks -ne 7 -or $r.conflictingEnds -ne 3 -or $done.supplementTasks -ne 1 -or
		$partial.tasks -ne 1 -or $partial.timed -or $partial.supplementTasks -or $conflict.foregroundRejectReason -or
		$done.foregroundOffers -ne 3 -or $done.foregroundBatches -ne 2 -or $done.foregroundRejected -ne 1 -or
		$done.foregroundVerified -ne 23 -or $done.workerVerified -ne 41 -or $done.foregroundRejectReason -ne 'stale ticket' -or
		$cancelled.supplementTasks -ne 1 -or $cancelled.foregroundRejectReason -or $cancelled.foregroundVerified -ne 0 -or
		$failed.supplementTasks -or $conflict.supplementTasks -or $conflict.PSObject.Properties['workerVerified']) {
		throw 'Unexpected cumulative foreground progress or conflicting terminal records.'
	}

	# Gaps can share a delete stage with successful invalidations. Only
	# service IDs identify matching stops when the same PID starts again.
	@'
{"version":"0.5.36","kind":"service","command":"watch","reason":"started","serviceDetail":"cold start","serviceId":111,"pid":8,"indexEntries":999}
{"version":"0.5.36","kind":"gap","command":"watch","pid":8,"generation":1,"gapDetail":"mixed sibling","boundaryDetail":"attributes","deleteStage":"window","invalidatedEntries":10,"deleteFiles":4,"deletePending":2,"deleteReused":3,"deleteAttempts":1,"deleteRetainedBytes":9223372036854775807,"deleteLookbackBytes":4294967296,"deleteReadBytes":0}
{"version":"0.5.36","kind":"service","command":"watch","reason":"stopped","serviceDetail":"temporary idle","serviceId":111,"pid":8,"indexEntries":0}
{"version":"0.5.36","kind":"service","command":"watch","reason":"started","serviceDetail":"cold start","serviceId":222,"pid":8}
{"version":"0.5.36","kind":"cache","command":"tracked","pid":8,"generation":2,"reason":"cold fill","elapsedMs":12000,"deleteStage":"window"}
{"version":"0.5.36","kind":"gap","command":"publish","pid":8,"generation":2,"gapDetail":"mixed sibling","boundaryDetail":"attributes","deleteStage":"window","invalidatedEntries":0,"deleteFiles":2,"deletePending":0,"deleteReused":2,"deleteAttempts":0,"deleteRetainedBytes":9223372036854775807,"deleteLookbackBytes":0,"deleteReadBytes":1024}
{"version":"0.5.36","kind":"invalidate","command":"watch","pid":8,"generation":2,"gapDetail":"mixed sibling","boundaryDetail":"attributes","deleteStage":"link verified","invalidatedEntries":10,"deleteFiles":1,"deletePending":0,"deleteReused":0,"deleteAttempts":0,"deleteRetainedBytes":0,"deleteLookbackBytes":0,"deleteReadBytes":0}
{"version":"0.5.36","kind":"gap","command":"watch","pid":8,"generation":3,"gapDetail":"private","boundaryDetail":"private","deleteStage":"link missing","deleteFiles":4,"deletePending":0,"deleteReused":"0","deleteAttempts":0,"deleteRetainedBytes":0,"deleteLookbackBytes":0,"deleteReadBytes":0}
{"version":"0.5.36","kind":"gap","command":"watch","pid":8,"generation":3,"deleteStage":"link missing","deleteFiles":4,"deletePending":0,"deleteReused":5,"deleteAttempts":0,"deleteRetainedBytes":0,"deleteLookbackBytes":0,"deleteReadBytes":0}
{"version":"0.5.36","kind":"gap","command":"watch","pid":8,"generation":4,"deleteStage":"private","deleteFiles":4,"deletePending":0,"deleteReused":0,"deleteAttempts":0,"deleteRetainedBytes":0,"deleteLookbackBytes":0,"deleteReadBytes":-1}
{"version":"0.5.36","kind":"service","command":"watch","reason":"stopped","serviceDetail":"temporary idle","serviceId":222,"pid":8,"indexEntries":2}
{"version":"0.5.36","kind":"service","command":"watch","reason":"stopped","serviceDetail":"temporary idle","indexEntries":2147483648}
'@ | Set-Content -LiteralPath $raw
	$json = & $measure -Path $raw -LargeEntries 10
	$g = ($json | ConvertFrom-Json).groups[0]
	$loss = $g.monitoring | Where-Object deleteStage -EQ window
	$verified = $g.monitoring | Where-Object deleteStage -EQ 'link verified'
	$missing = $g.monitoring | Where-Object deleteStage -EQ 'link missing'
	if ($json -match 'private' -or $json -notmatch '"deleteRetainedBytes"\s*:\s*18446744073709551614\b' -or
		$g.monitoring.Count -ne 3 -or $loss.kind -ne 'gap' -or $loss.gapDetail -ne 'mixed sibling' -or
		$loss.boundaryDetail -ne 'attributes' -or $loss.events -ne 2 -or $loss.invalidatedEntries -ne 10 -or
		$loss.largeGaps -ne 1 -or $loss.deleteSamples -ne 2 -or $loss.deleteFiles -ne 6 -or
		$loss.deletePending -ne 2 -or $loss.deleteReused -ne 5 -or $loss.deleteAttempts -ne 1 -or
		$loss.deleteLookbackBytes -ne 4294967296 -or $loss.deleteReadBytes -ne 1024 -or
		$verified.kind -ne 'invalidate' -or $verified.largeGaps -or $verified.gapDetail -or $verified.boundaryDetail -or
		$verified.deleteSamples -ne 1 -or $verified.deleteReadBytes -ne 0 -or
		$missing.deleteSamples -or $null -ne $missing.invalidatedEntries -or $missing.PSObject.Properties['deleteFiles']) {
		throw 'Unexpected boundary, deletion or invalidation diagnostics.'
	}
	$started, $stopped = $g.service
	if ($g.runs -ne 2 -or $g.nextFills -or $started.earlierStartsWithoutStop -or $started.indexSamples -or
		$stopped.serviceDetail -ne 'temporary idle' -or $stopped.events -ne 3 -or
		$stopped.indexSamples -ne 2 -or $stopped.indexEntriesMax -ne 2) {
		throw 'Unexpected service boundary or temporary checkout size.'
	}

	# A discontinuity can have other causes even when the old cursor is
	# numerically below the current window. Peaks need not occur together.
	@'
{"version":"0.5.35","kind":"gap","command":"watch","gapDetail":"mixed sibling","usnStart":1,"usnEnd":20}
{"version":"0.5.36","kind":"gap","command":"watch","gapDetail":"journal overrun","usnStart":4,"usnFirst":4294967300,"usnEnd":4294967300,"usnCursorAgeMs":0,"queuedWorktreePaths":7,"queuedIndexPaths":1}
{"version":"0.5.36","kind":"gap","command":"publish","gapDetail":"journal overrun","usnStart":9007199254740993,"usnFirst":9007199254741003,"usnEnd":9007199254741010,"usnCursorAgeMs":4294967297,"queuedWorktreePaths":5,"queuedIndexPaths":9}
{"version":"0.5.36","kind":"gap","command":"watch","gapDetail":"journal overrun","usnStart":0,"usnFirst":5000000000,"queuedWorktreePaths":2147483648,"queuedIndexPaths":9.1,"usnCursorAgeMs":"5000000000"}
{"version":"0.5.36","kind":"gap","command":"watch","gapDetail":"journal overrun","usnStart":0,"usnFirst":6000000000,"usnEnd":5999999999,"usnCursorAgeMs":9223372036854775808}
{"version":"0.5.36","kind":"gap","command":"watch","gapDetail":"journal overrun","usnStart":-1,"usnFirst":9223372036854775807,"usnEnd":9223372036854775807}
{"version":"0.5.36","kind":"gap","command":"watch","gapDetail":"journal changed","usnStart":0,"usnFirst":10,"usnEnd":12,"usnMissingBytesMax":10,"invalidatedEntries":2147483648,"droppedViews":2147483648}
{"version":"0.5.36","kind":"gap","command":"watch","gapDetail":"journal cursor mismatch","usnCursorAgeMs":-1,"queuedWorktreePaths":"5","queuedIndexPaths":-1}
{"version":"0.5.36","kind":"gap","command":"watch","gapDetail":"journal query failed"}
{"version":"0.5.36","kind":"gap","command":"watch","gapDetail":"journal cursor unavailable"}
{"version":"0.5.36","kind":"gap","command":"watch","gapDetail":"mixed sibling","usnCursorAgeMs":0,"queuedWorktreePaths":0}
{"version":"0.5.36","kind":"gap","command":"watch","gapDetail":"private","queuedIndexPaths":0}
{"version":"0.5.36","kind":"invalidate","command":"watch","gapDetail":"journal overrun","deleteStage":"memory","usnStart":0,"usnFirst":3,"usnEnd":8,"usnCursorAgeMs":25,"queuedWorktreePaths":2,"queuedIndexPaths":1}
{"version":"0.5.36","kind":"gap","command":"watch","gapDetail":"Journal overrun","usnStart":0,"usnFirst":3,"usnEnd":8}
'@ | Set-Content -LiteralPath $raw
	$transient = 'transient mixed edits','transient missing link close','transient link change',
		'transient directory move','transient unsafe directory','transient capture','transient boundary'
	$transient | ForEach-Object {
		@{ version = '0.5.43'; kind = 'gap'; command = 'watch'; gapDetail = $_; usnCursorAgeMs = 0 } | ConvertTo-Json -Compress
	} | Add-Content -LiteralPath $raw
	$json = & $measure -Path $raw
	$old, $g, $recent = ($json | ConvertFrom-Json).groups
	if (Compare-Object $transient $recent.monitoring.gapDetail -CaseSensitive) {
		throw 'Missing or unrecognized transient directory details.'
	}
	$overrun = $g.monitoring | Where-Object gapDetail -EQ 'journal overrun'
	$other = $g.monitoring | Where-Object gapDetail -NE 'journal overrun'
	$mixed = $other | Where-Object gapDetail -EQ 'mixed sibling'
	$unknown = $other | Where-Object { $_.kind -eq 'gap' -and $null -eq $_.gapDetail }
	if ($json -match 'private|"(usnStart|usnFirst|usnEnd)"' -or $old.monitoring.Count -or
		$g.largeGaps -or $g.invalidatedEntries -or $g.droppedViews -or
		$g.monitoring.Count -ne 8 -or $overrun.events -ne 5 -or $overrun.usnMissingBytesMax -ne 4294967296 -or
		$overrun.usnCursorAgeMsMax -ne 4294967297 -or $overrun.queuedWorktreePathsMax -ne 7 -or
		$overrun.queuedIndexPathsMax -ne 9 -or ($other | Where-Object { $null -ne $_.usnMissingBytesMax }) -or
		$mixed.usnCursorAgeMsMax -ne 0 -or $mixed.queuedWorktreePathsMax -ne 0 -or $null -ne $mixed.queuedIndexPathsMax -or
		$unknown.queuedIndexPathsMax -ne 0 -or $null -ne $unknown.queuedWorktreePathsMax -or
		($other | Where-Object { ($_.gapDetail -like 'journal *' -or $_.kind -eq 'invalidate') -and
			($null -ne $_.usnCursorAgeMsMax -or $null -ne $_.queuedWorktreePathsMax -or $null -ne $_.queuedIndexPathsMax) })) {
		throw 'Unexpected journal discontinuity, missing byte count or queued notification peaks.'
	}
} finally {
	[IO.File]::Delete($events)
	[IO.File]::Delete($raw)
	[IO.Directory]::Delete($temp.FullName)
}
