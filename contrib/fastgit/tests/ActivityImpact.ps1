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
{"version":"0.5.35","kind":"foreground","command":"status","elapsedMs":10000,"directoryWalkMs":10000.002,"indexEntries":0,"preloadLstat":1,"preloadMs":"1","preloadRoute":"private","limitedScans":1.5}
{"version":"0.5.35","kind":"foreground","command":"status","elapsedMs":9999.999,"directoryWalkMs":5000,"indexEntries":2,"preloadLstat":1,"preloadMs":-1,"preloadRoute":"DIRECT","limitedScans":-1}
{"version":"0.5.35","kind":"foreground","command":"diff","preloadMs":0,"limitedScans":0}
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
		$s.preload.timed -ne 2 -or $s.preload.medianMs -ne 5000 -or $s.preload.p95Ms -ne 10000 -or
		$s.preload.maxMs -ne 10000 -or $s.limitedScans -ne 5 -or
		$s.directRoutes -ne 1 -or $s.fsCacheRoutes -ne 1 -or $s.mixedRoutes -ne 1) {
		throw 'Unexpected preload timing, route or scan counts.'
	}
} finally {
	[IO.File]::Delete($events)
	[IO.File]::Delete($raw)
	[IO.Directory]::Delete($temp.FullName)
}
