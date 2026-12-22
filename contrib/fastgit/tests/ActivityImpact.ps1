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
} finally {
	[IO.File]::Delete($events)
	[IO.File]::Delete($raw)
	[IO.Directory]::Delete($temp.FullName)
}
