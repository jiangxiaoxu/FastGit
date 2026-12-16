#requires -Version 7.2
# 调用方使用独立的 $sandbox, $repo 和 $Exe.
function New-TestSandbox {
    $path = Join-Path ([IO.Path]::GetTempPath()) "FastGit-test-$([guid]::NewGuid())"
    [void][IO.Directory]::CreateDirectory($path)
    [IO.File]::WriteAllText("$path/empty.config", '')
    $path
}

function Invoke-Program {
    param(
        [string]$Program, [string[]]$Arguments, [string]$Directory = $repo,
        [hashtable]$Environment = @{}, [byte[]]$StdinBytes = @(), [int]$ExpectedExit = 0,
        [scriptblock]$OnStarted, [int]$TimeoutMs = 30000
    )
    $start = [Diagnostics.ProcessStartInfo]::new($Program)
    $start.WorkingDirectory = $Directory
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }

    # 仅修改子进程的环境. 防止外部 GIT_DIR, GIT_INDEX_FILE 或 hooks 影响隔离仓库.
    foreach ($key in @($start.Environment.Keys)) {
        if ($key -match '^(FAST)?GIT_') { [void]$start.Environment.Remove($key) }
    }
    $start.Environment['HOME'] = $sandbox
    $start.Environment['LOCALAPPDATA'] = $sandbox
    $start.Environment['XDG_CONFIG_HOME'] = $sandbox
    $start.Environment['GIT_CONFIG_GLOBAL'] = "$sandbox/empty.config"
    $start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
    $start.Environment['GIT_TERMINAL_PROMPT'] = '0'
    $start.Environment['LC_ALL'] = 'C'
    foreach ($pair in $Environment.GetEnumerator()) { $start.Environment[$pair.Key] = $pair.Value }

    # 同时读取两个原始字节流. PowerShell 的文本管道会改写换行和二进制输出.
    $stdout = [IO.MemoryStream]::new()
    $stderr = [IO.MemoryStream]::new()
    $p = [Diagnostics.Process]::Start($start)
    try {
        $outTask = $p.StandardOutput.BaseStream.CopyToAsync($stdout)
        $errTask = $p.StandardError.BaseStream.CopyToAsync($stderr)
        if ($StdinBytes.Length) { $p.StandardInput.BaseStream.Write($StdinBytes, 0, $StdinBytes.Length) }
        $p.StandardInput.Close()
        if ($OnStarted) {
            try { $null = & $OnStarted $p }
            catch {
                if (!$p.HasExited) {
                    $p.Kill($true)
                    [void]$p.WaitForExit(5000)
                }
                throw
            }
        }
        if (!$p.WaitForExit($TimeoutMs)) {
            $p.Kill($true)
            throw "Timeout running $Program $Arguments"
        }
        if (![Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($outTask, $errTask), 5000)) {
            throw "Output stream still open after $Program $Arguments exited"
        }
        if ($ExpectedExit -ge 0 -and $p.ExitCode -ne $ExpectedExit) {
            throw "$Program $Arguments exited $($p.ExitCode) in $Directory. $([Text.Encoding]::UTF8.GetString($stderr.ToArray()))"
        }
        [pscustomobject]@{ ExitCode = $p.ExitCode; Stdout = $stdout.ToArray(); Stderr = $stderr.ToArray() }
    } finally {
        $p.Dispose()
        $stdout.Dispose()
        $stderr.Dispose()
    }
}

function Wait-IndexClient([Diagnostics.Process]$Waiter, [switch]$Observed) {
	$name = "Local\FastGit.index-wait.$($Waiter.Id)"
	$signal = $null
	$timer = [Diagnostics.Stopwatch]::StartNew()
	while (![Threading.EventWaitHandle]::TryOpenExisting(
		$name, [ref]$signal)) {
		if ($Waiter.WaitForExit(10) -or
			$timer.ElapsedMilliseconds -gt 5000) {
			throw "No waiting client for PID $($Waiter.Id)"
		}
	}
	try {
		# An open writer prevents sampling. Only a closed lock can
		# signal the event after the client records possible owners.
		if ($Observed -and !$signal.WaitOne(5000)) {
			throw 'Waiter did not observe the stale lock'
		}
	} finally {
		$signal.Dispose()
	}
}

function Assert-ProgramEqual($actual, $expected, [string]$Context) {
    foreach ($stream in 'Stdout', 'Stderr') {
        if ([Convert]::ToBase64String($actual.$stream) -cne [Convert]::ToBase64String($expected.$stream)) {
            $want = [Text.Encoding]::UTF8.GetString($expected.$stream).Replace("`0", '<NUL>')
            $got = [Text.Encoding]::UTF8.GetString($actual.$stream).Replace("`0", '<NUL>')
            throw "$stream differs for $Context. Git [$want] FastGit [$got]"
        }
    }
    if ($actual.ExitCode -ne $expected.ExitCode) {
        throw "Exit code differs for $Context. Git $($expected.ExitCode) FastGit $($actual.ExitCode)"
    }
}

function Test-JournalFallback($Before, $After) {
	$After.running -and $Before.pid -eq $After.pid -and
		$Before.journal -and !$After.journal -and $After.watching -and
		$After.overflows -gt $Before.overflows
}

# If a vanished parent could not be resolved, the new watch can still
# have a journal. Never apply this exception to worktree mismatches.
function Test-ReadReset($Before, $After, [switch]$DeferredDelete) {
	$Before.journal -and $After.running -and $After.watching -and
		$Before.pid -eq $After.pid -and
		$After.overflows -eq $Before.overflows + 1 -and
		$After.lastGap -eq $After.lastInvalidation -and
		($After.lastGap -eq 'USN parent open failed: 87' -or
		 ($DeferredDelete -and $After.lastGap -eq 'USN missing parent' -and
			$After.lastGapDetail -eq 'delete history mismatch' -and
			$After.hits -eq $Before.hits -and $After.gitCalls -gt $Before.gitCalls) -or
		 (!$After.journal -and $After.lastGap -in
			'USN parent open failed: 5', 'USN parent limit',
			'USN time limit'))
}

# Call only after confirming the output and index invariants.
function Assert-ReadContinuity($Before, $After, [string]$Context,
	[switch]$IndexOnly, [switch]$Others, [switch]$DeferredDelete) {
	if (!(Test-ReadReset $Before $After -DeferredDelete:$DeferredDelete)) { return }
	$reused = $IndexOnly -and $After.hits -eq $Before.hits + 1 -and
		$After.misses -eq $Before.misses -and $After.cachedReplies -gt 0
	if ($After.baselineStarts -ne $Before.baselineStarts + 1 -or
		$After.forwarded -ne $Before.forwarded -or
		(!$reused -and $After.misses -ne $Before.misses + 1) -or
		(($IndexOnly -or $Others) -and ($After.observedAt -or
		 $After.fullScans -ne $Before.fullScans -or
		 $After.statScans -ne $Before.statScans)) -or
		($Others -and $After.untrackedScans -ne $Before.untrackedScans + 1) -or
		(!$IndexOnly -and !$Others -and (!$After.observedAt -or
		 $After.fullScans -ne $Before.fullScans + 1))) {
		throw "$Context did not rebuild safely after $($After.lastGap)"
	}
	$gap = [InvalidOperationException]::new(
		"$Context reopened its watch after $($After.lastGap)")
	$gap.Data['FastGitReadGap'] = $true
	$gap.Data['FastGitPid'] = $After.pid
	throw $gap
}

# Repeat the complete read sequence once, retaining the same daemon.
# The caller restores only its test files. Never wrap a Git writer.
function Invoke-MonitoredTrial([scriptblock]$Trial) {
	try { & $Trial $false }
	catch [InvalidOperationException] {
		if (!$_.Exception.Data['FastGitReadGap']) { throw }
		$original = $_.Exception.Data['FastGitPid']
		Write-Host "$($_.Exception.Message). Rechecking the entire case."
		& $Trial $true
		if ((Get-Stats).pid -ne $original) {
			throw 'Daemon changed during the recovery check'
		}
	}
}

# Each sample checks the read result and returns its daemon stats.
# Never run a writer in this block.
function Get-HotReadStats([scriptblock]$Sample) {
	$cold = & $Sample
	if (!$cold.running -or !$cold.watching) {
		throw "No active watch after $Sample. $($cold | ConvertTo-Json -Compress)"
	}
	$hot = & $Sample
	if (Test-JournalFallback $cold $hot) {
		# A hit can be invalidated during the final event drain.
		Write-Host "Checking reuse after $($hot.lastGap)"
		$cold = $hot
		$hot = & $Sample
	}
	if (!$hot.running -or !$hot.watching -or $hot.pid -ne $cold.pid -or
		$hot.hits -le $cold.hits -or $hot.misses -ne $cold.misses -or
		$hot.forwarded -ne $cold.forwarded -or
		$hot.overflows -ne $cold.overflows) {
		$stats = @($cold, $hot) | ConvertTo-Json -Compress
		throw "No cache hit for $Sample. $stats"
	}
	$hot
}

# An index-only request can reopen monitoring after a journal gap or
# expiry without running status. Require exactly one verified reset,
# then check both a fresh status and a hit before the next writer.
function Assert-StatusAfterListing($Prior, [scriptblock]$ReadStatus) {
	$listed = Get-Stats
	if (!$Prior.running -or !$Prior.observedAt -or !$listed.running -or
		!$listed.watching -or $listed.pid -ne $Prior.pid -or
		$listed.forwarded -ne $Prior.forwarded) {
		throw 'Expected a monitored status and an accelerated listing'
	}
	if ($listed.observedAt) { return }
	$reason = $listed.lastInvalidation
	$expired = !$Prior.journal -and $reason -eq 'snapshot expired' -and
		$listed.lastGap -eq $Prior.lastGap -and
		$listed.overflows -eq $Prior.overflows
	$gap = Test-ReadReset $Prior $listed
	$reused = $gap -and $listed.hits -eq $Prior.hits + 1 -and
		$listed.misses -eq $Prior.misses -and $listed.cachedReplies -gt 0
	if ((!$expired -and !$gap) -or
		$listed.baselineStarts -ne $Prior.baselineStarts + 1 -or
		$listed.generation -ne $Prior.generation + 1 -or
		$listed.indexTransitions -ne $Prior.indexTransitions -or
		$listed.fullScans -ne $Prior.fullScans -or
		(!$reused -and $listed.misses -ne $Prior.misses + 1) -or
		$listed.indexWrites -ne $Prior.indexWrites) {
		$data = @($Prior, $listed) | ConvertTo-Json -Compress
		throw "Unexpected loss of status during ls-files. $data"
	}
	Write-Host "Restoring status after ls-files reported $reason"
	$restored = Get-HotReadStats {
		& $ReadStatus
		Get-Stats
	}
	if ($restored.pid -ne $Prior.pid -or !$restored.observedAt -or
		$restored.baselineStarts -ne $listed.baselineStarts -or
		$restored.fullScans -ne $listed.fullScans + 1 -or
		$restored.indexWrites -ne $listed.indexWrites -or
		$restored.overflows -ne $listed.overflows -or
		$restored.forwarded -ne $listed.forwarded) {
		throw 'Failed to restore the status snapshot after ls-files'
	}
}

# Benchmarks can target older builds where --json already returned all counters.
$statsQueries = @{}
function Get-Stats([string]$Directory = $repo) {
    if (!$statsQueries.ContainsKey($Exe)) {
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Exe)
        $query = 'self', 'stats'
        if ([version]$info.FileVersion -ge [version]'0.5.8') { $query += '--full' }
        $statsQueries[$Exe] = $query + '--json'
    }
    $result = Invoke-Program $Exe $statsQueries[$Exe] $Directory
    [Text.Encoding]::UTF8.GetString($result.Stdout) | ConvertFrom-Json
}

function Remove-TestSandbox([string[]]$Directories) {
    $path = [IO.Path]::GetFullPath($sandbox)
    $temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())
    if ([IO.Path]::GetDirectoryName($path) -ne $temp -or [IO.Path]::GetFileName($path) -notmatch '^FastGit-test-[a-f0-9-]{36}$') {
        throw "Unexpected test directory $path"
    }
    foreach ($dir in $Directories) {
        if (Test-Path -LiteralPath "$dir/.git") {
            try {
                if ((Get-Stats $dir).running) { $null = Invoke-Program $Exe @('self', 'stop') $dir }
            } catch { Write-Warning "Failed to stop test daemon in $dir. $_" }
        }
    }
    # Windows 上的 Git 对象文件可能只读. 仅清理本次创建的目录.
    foreach ($file in [IO.Directory]::EnumerateFiles($path, '*', [IO.SearchOption]::AllDirectories)) {
        if ([IO.File]::GetAttributes($file) -band [IO.FileAttributes]::ReadOnly) {
            [IO.File]::SetAttributes($file, [IO.FileAttributes]::Normal)
        }
    }
    # Windows can briefly retain the last directory handle even after
    # the test processes exit. Retry only sharing violations on the
    # verified sandbox, never access denial or a different target.
    for ($attempt = 0; ; $attempt++) {
        try {
            [IO.Directory]::Delete($path, $true)
            break
        } catch [IO.IOException] {
            $code = $_.Exception.GetBaseException().HResult -band 0xffff
            if ($attempt -ge 5 -or $code -ne 32) { throw }
            [Threading.Thread]::Sleep(50 * ($attempt + 1))
        }
    }
}
