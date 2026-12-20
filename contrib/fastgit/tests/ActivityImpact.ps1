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
} finally {
	[IO.File]::Delete($events)
	[IO.File]::Delete($raw)
	[IO.Directory]::Delete($temp.FullName)
}
