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
    if ($start.Environment['GIT_TRACE2_EVENT'] -and !$start.Environment['GIT_TRACE2_EVENT_NESTING']) {
        $start.Environment['GIT_TRACE2_EVENT_NESTING'] = '16'
    }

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

# Compare only the top-level process. Submodules can run their own Git.
function Get-FastGitTraceValue([string]$Path, [string]$Key) {
    $sid = $null
    $value = $null
    foreach ($line in [IO.File]::ReadLines($Path)) {
        if (!$sid) {
            $sid = ($line | ConvertFrom-Json).sid
        }
        if (!$line.Contains('"fastgit"') -or !$line.Contains($Key)) { continue }
        $event = $line | ConvertFrom-Json
        if ($event.sid -ceq $sid -and $event.event -ceq 'data' -and
            $event.category -ceq 'fastgit' -and $event.key -ceq $Key) {
            $value = [long]$event.value
        }
    }
    $value
}

function Test-JournalFallback($Before, $After) {
    $Before.running -and $After.running -and $Before.pid -eq $After.pid -and
        $Before.journal -and !$After.journal -and $After.watching -and
        $After.overflows -gt $Before.overflows
}

# Allow one observed, verified loss of the USN baseline. A new watch
# can have a journal even when the previous parent could not be opened.
function Test-ReadReset($Before, $After, [switch]$DeferredDelete) {
    $Before.running -and $Before.journal -and $After.running -and
        $Before.pid -eq $After.pid -and
        $After.overflows -eq $Before.overflows + 1 -and
        $After.lastGap -eq $After.lastInvalidation -and
        ($After.lastGap -in 'USN parent open failed: 87', 'USN parent open failed: 5',
            'USN parent limit', 'USN time limit' -or
         ($DeferredDelete -and $After.lastGap -eq 'USN missing parent' -and
            $After.lastGapDetail -in 'delete history mismatch',
                'delete history directory rename', 'delete history parent changed',
                'delete history empty unlink'))
}

# Call only after confirming output and index invariants. The exception
# permits a single full retry of a read trial, never a Git writer.
function Assert-ReadContinuity($Before, $After, [string]$Context,
    [switch]$IndexOnly, [switch]$Others, [switch]$DeferredDelete) {
    if (!(Test-ReadReset $Before $After -DeferredDelete:$DeferredDelete)) { return }
    if ($After.watching -and $After.baselineStarts -ne $Before.baselineStarts + 1 -or
        $After.watching -and $IndexOnly -and $After.indexMisses -le $Before.indexMisses -or
        $After.watching -and $Others -and $After.directoryMisses -le $Before.directoryMisses) {
        throw "$Context did not establish a new baseline after $($After.lastGap)"
    }
    $gap = [InvalidOperationException]::new(
        "$Context lost its watch after $($After.lastGap)")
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

# Check reuse of actual data. A status can hit the directory cache with
# no certifiable tracked entries, or on a volume with no usable journal.
function Get-HotReadStats([scriptblock]$Sample) {
    $cold = & $Sample
    if (!$cold.running) { throw "No daemon after $Sample" }
    $hot = & $Sample
    if ((Test-ReadReset $cold $hot -DeferredDelete) -or (Test-JournalFallback $cold $hot)) {
        Write-Host "Checking reuse after $($hot.lastGap)"
        $cold = $hot
        $hot = & $Sample
    }
    if (!$hot.running -or !$hot.watching -or $hot.pid -ne $cold.pid -or
        $hot.hits -le $cold.hits -or $hot.overflows -ne $cold.overflows -or
        ($hot.PSObject.Properties['directoryMisses'] -and
            ($hot.directoryMisses -ne $cold.directoryMisses -or
             $hot.indexMisses -ne $cold.indexMisses -or
             $cold.cleanEntries -gt 0 -and $hot.trackedMisses -ne $cold.trackedMisses))) {
        $stats = @($cold, $hot) | ConvertTo-Json -Compress
        throw "No cache hit for $Sample. $stats"
    }
    $hot
}

function Assert-StatusAfterListing($Prior, [scriptblock]$ReadStatus) {
    $listed = Get-Stats
    if (!$Prior.running -or !$listed.running -or !$listed.watching -or
        $listed.pid -ne $Prior.pid) {
        throw 'Expected the listing to use the same monitored worktree'
    }
    if ($listed.baselineStarts -eq $Prior.baselineStarts) { return }
    $expired = !$Prior.journal -and $listed.lastInvalidation -eq 'snapshot expired' -and
        $listed.overflows -eq $Prior.overflows
    if ((!$expired -and !(Test-ReadReset $Prior $listed -DeferredDelete)) -or
        $listed.baselineStarts -ne $Prior.baselineStarts + 1 -or
        $listed.indexMisses -le $Prior.indexMisses) {
        throw "Unexpected loss of worktree cache during ls-files. $($listed | ConvertTo-Json -Compress)"
    }
    $restored = Get-HotReadStats {
        & $ReadStatus
        Get-Stats
    }
    if ($restored.pid -ne $Prior.pid -or !$restored.observedAt -or
        $restored.baselineStarts -ne $listed.baselineStarts -or
        $restored.overflows -ne $listed.overflows) {
        throw 'Failed to restore the cache after ls-files'
    }
}

# Validate the snapshot we already have, without issuing another request.
function Assert-CacheCounters($Stats) {
    if ($Stats.hits -ne $Stats.trackedHits + $Stats.directoryHits + $Stats.indexHits -or
        $Stats.misses -ne $Stats.trackedMisses + $Stats.directoryMisses + $Stats.indexMisses -or
        $Stats.directoryRefreshes -gt $Stats.directoryHits -or
        $Stats.cleanEntries -gt $Stats.indexEntries -or
        $Stats.generation -ne $Stats.baselineStarts + $Stats.indexTransitions) {
        throw "Inconsistent cache counters for daemon $($Stats.pid)"
    }
}

# Benchmarks can target older builds where --json already returned all counters.
$statsQueries = @{}
function Get-Stats([string]$Directory = $repo, [string]$Program = $Exe) {
    if (!$statsQueries.ContainsKey($Program)) {
        $command = if ([IO.Path]::GetFileName($Program) -eq 'git.exe') { 'fastgit' } else { 'self' }
        $query = $command, 'stats'
        # cmd/git.exe carries Git's version, e.g. 2.56.1.windows.2.
        if ($command -eq 'fastgit' -or
            [version][Diagnostics.FileVersionInfo]::GetVersionInfo($Program).FileVersion -ge [version]'0.5.8') {
            $query += '--full'
        }
        $statsQueries[$Program] = $query + '--json'
    }
    $result = Invoke-Program $Program $statsQueries[$Program] $Directory
    $stats = [Text.Encoding]::UTF8.GetString($result.Stdout) | ConvertFrom-Json
    if ($stats.running -and $stats.PSObject.Properties['directoryRefreshes'] -and
        $stats.PSObject.Properties['indexTransitions']) {
        Assert-CacheCounters $stats
    }
    $stats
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
                if ((Get-Stats $dir).running) {
                    $null = Invoke-Program $Exe @($statsQueries[$Exe][0], 'stop') $dir
                }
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
