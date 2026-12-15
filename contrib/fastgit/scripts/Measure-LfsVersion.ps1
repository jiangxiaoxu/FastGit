#requires -Version 7.2
# Capture Trace2 in memory. Emit only durations and the exit code.
param(
	[string]$Git = (Get-Command git.exe -CommandType Application).Path,
	[ValidateRange(0, [int]::MaxValue)][int]$ThresholdMs = 500
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-LfsPhases($Child, $Begin, $End) {
	$ms = $Child.t_rel * 1000
	$whole = @{ lfsChildMs = $ms }
	if ($ms -lt 500 -or $env:LOCALAPPDATA -notmatch '^[a-z]:[\\/]') {
		return $whole
	}
	try {
		$drive = [IO.DriveInfo]::new($env:LOCALAPPDATA.Substring(0, 3))
		if ($drive.DriveType -notin 'Fixed', 'Removable', 'Ram') { return $whole }
		$path = "$env:LOCALAPPDATA/FastGit/Logs/lfs-version.json"
		$file = [IO.FileInfo]::new($path)
		if (!$file.Exists -or $file.Length -gt 512) { return $whole }
		$row = [IO.File]::ReadAllText($path) | ConvertFrom-Json
		$when = [DateTimeOffset]$row.timeUtc
		if ($row.pid -ne $Child.pid -or $when -lt $Begin -or $when -gt $End) {
			return $whole
		}
		$parts = @{}
		foreach ($name in 'beforeMainMs', 'setupMs', 'versionMs', 'cleanupMs') {
			$value = [double]$row.$name
			if (![double]::IsFinite($value) -or $value -lt 0) { return $whole }
			$parts[$name] = $value
		}
		$sum = ($parts.Values | Measure-Object -Sum).Sum
		if ($sum -gt $ms -or [Math]::Abs($sum - $row.elapsedMs) -gt 0.001) {
			return $whole
		}
		# Trace2 spans both process launch and the wait after Cleanup.
		$parts.lfsLaunchAndExitMs = $ms - $sum
		return $parts
	} catch {
		# A missing or concurrently replaced record cannot explain this child.
		return $whole
	}
}

$start = [Diagnostics.ProcessStartInfo]::new($Git)
$start.WorkingDirectory = $PWD.ProviderPath
$start.UseShellExecute = $false
$start.RedirectStandardOutput = $start.RedirectStandardError = $true
$start.Environment['GIT_TRACE2_EVENT'] = '1'
$start.ArgumentList.Add('lfs')
$start.ArgumentList.Add('version')
$begin = [DateTimeOffset]::UtcNow
$timer = [Diagnostics.Stopwatch]::StartNew()
$process = [Diagnostics.Process]::Start($start)
try {
	$out = $process.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
	$err = $process.StandardError.ReadToEndAsync()
	$process.WaitForExit()
	$timer.Stop()
	$end = [DateTimeOffset]::UtcNow
	$code = $process.ExitCode
	$null = $out.GetAwaiter().GetResult()
	$trace = $err.GetAwaiter().GetResult()
} finally {
	$process.Dispose()
}

$elapsed = $timer.Elapsed.TotalMilliseconds
if (!$code -and $elapsed -lt $ThresholdMs) { exit 0 }
$parts = @{ unattributedMs = $elapsed }
try {
	$events = $trace -split "`n" |
		Where-Object { $_ -match '^\{"event":"(start|child_start|child_exit|atexit)"' } |
		ConvertFrom-Json
	$first = $events | Where-Object event -eq start | Select-Object -First 1
	$gitEvents = $events | Where-Object sid -eq $first.sid
	$launch = $gitEvents | Where-Object {
		$_.event -eq 'child_start' -and $_.child_class -eq 'dashed' -and
			$_.argv[0] -ceq 'git-lfs' -and $_.argv[1] -ceq 'version'
	} | Select-Object -First 1
	$child = $gitEvents | Where-Object {
		$_.event -eq 'child_exit' -and $_.child_id -eq $launch.child_id
	} | Select-Object -First 1
	$last = $gitEvents | Where-Object event -eq atexit | Select-Object -Last 1
	$gitMs = $last.t_abs * 1000
	$setupMs = $first.t_abs * 1000
	$otherMs = $gitMs - $setupMs - $child.t_rel * 1000
	if ($otherMs -ge 0 -and $elapsed -ge $gitMs) {
		$parts = Get-LfsPhases $child $begin $end
		$parts.gitSetupMs = $setupMs
		$parts.gitOtherMs = $otherMs
		# Includes cmd/git.exe and both sides of Git's Trace2 clock.
		$parts.outsideTraceMs = $elapsed - $gitMs
	}
} catch {
	# Keep the wall time if the executable did not emit a usable Trace2 pair.
}
[ordered]@{ elapsedMs = $elapsed; exitCode = $code; parts = $parts } |
	ConvertTo-Json -Compress
exit $code
