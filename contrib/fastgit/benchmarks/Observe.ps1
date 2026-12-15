#requires -Version 7.2
<#
.SYNOPSIS
    在真实工作树中只读观察 FastGit, 定期用同版 stock Git 复核.
.NOTES
    使用独立解压的 portable, 运行期间不要让其他客户端使用这份副本.
    每 CheckEvery 轮和末轮执行 FastGit A, stock B, FastGit C.
    首次稳定差异再执行 stock D, FastGit E. 只记录输出长度和 SHA-256.
    间隔从上一轮结束时起算. 对照本身也可能触发 LFS 事件和重扫.
#>
[CmdletBinding()]
param(
    [string] $Repository = $PWD.Path,
    [Parameter(Mandatory)] [string] $Exe,
    [Parameter(Mandatory)] [string] $ReferenceGit,
    [ValidateRange(1, 100000)] [int] $Iterations = 10,
    [ValidateRange(0, 86400)] [int] $IntervalSeconds = 60,
    [ValidateRange(1, 100000)] [int] $CheckEvery = 5,
    [string] $Output
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This observation requires Windows.' }
if ($env:GIT_DIR -or $env:GIT_COMMON_DIR -or $env:GIT_WORK_TREE -or $env:GIT_INDEX_FILE) {
    throw 'Run from a standard Git environment without worktree or index overrides.'
}
$root = (Get-Item -LiteralPath $Repository).FullName
$Exe = (Get-Item -LiteralPath $Exe).FullName
$ReferenceGit = (Get-Item -LiteralPath $ReferenceGit).FullName
$bundle = Split-Path (Split-Path $Exe)
if ($Exe -ne (Join-Path $bundle 'cmd/git.exe') -or $ReferenceGit -eq $Exe -or
        ![IO.File]::Exists("$bundle/README.portable") -or
        ![IO.File]::Exists("$bundle/ucrt64/bin/fastgit-client.dll") -or
        ![IO.File]::Exists("$bundle/ucrt64/libexec/fastgit/fastgit-daemon.exe")) {
    throw 'Use -Exe from a dedicated FastGit portable cmd/git.exe and -ReferenceGit from stock Git.'
}
if (!$Output) {
    $runId = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffffff')
    $Output = "$PSScriptRoot/../artifacts/observe-$runId.json"
}
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$state = "$Output.local"
if ([IO.Directory]::Exists($state) -or [IO.File]::Exists($Output)) {
    throw 'Choose a new -Output file with no existing .local log directory.'
}
if (-not ('FastGit.Benchmarks.CommandMeasurement' -as [type])) {
    Add-Type -Path "$PSScriptRoot/CommandMeasurement.cs"
}
$stdout = [IO.MemoryStream]::new()
$stderr = [IO.MemoryStream]::new()

function Get-Hash([IO.Stream] $Stream) {
    $Stream.Position = 0
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Stream))
}

function Invoke-Read([string] $Program, [string[]] $Arguments, [switch] $Text) {
    $start = [Diagnostics.ProcessStartInfo]::new($Program)
    $start.WorkingDirectory = $root
    $start.Environment['LOCALAPPDATA'] = $state
    $start.Environment['GIT_OPTIONAL_LOCKS'] = '0'
    $start.Environment['GIT_NO_LAZY_FETCH'] = '1'
    $start.Environment['GIT_TERMINAL_PROMPT'] = '0'
    [void] $start.Environment.Remove('FASTGIT_BYPASS')
    foreach ($key in @($start.Environment.Keys -like 'GIT_TRACE*')) {
        [void] $start.Environment.Remove($key)
    }
    $start.ArgumentList.Add('--no-optional-locks')
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    $stdout.SetLength(0)
    $stderr.SetLength(0)
    $run = [FastGit.Benchmarks.CommandMeasurement]::Run($start, $stdout, $stderr, $false)
    if ($Text) {
        if ($run.ExitCode -ne 0) { throw "Git $Arguments failed ($($run.ExitCode))." }
        return [Text.Encoding]::UTF8.GetString($stdout.GetBuffer(), 0, [int] $stdout.Length).TrimEnd("`r", "`n")
    }
    [ordered]@{
        exitCode = $run.ExitCode
        wallMs = [Math]::Round($run.WallMs, 2)
        stdoutBytes = $stdout.Length
        stdoutSha256 = Get-Hash $stdout
        stderrBytes = $stderr.Length
        stderrSha256 = Get-Hash $stderr
    }
}

function Read-Stats {
    Invoke-Read $Exe @('fastgit', 'stats', '--full', '--json') -Text | ConvertFrom-Json -AsHashtable
}

function Read-OwnedStats {
    $s = Read-Stats
    if (!$s.running -or $s.pid -ne $report.daemonPid -or [datetime] $s.startedAt -lt $report.startedUtc -or
            ($report.daemonStartedAt -and $s.startedAt -ne $report.daemonStartedAt) -or
            $s.clientVersion -cne $version -or $s.daemonVersion -cne $version -or
            ![IO.Path]::IsPathFullyQualified($s.git) -or [IO.Path]::GetFullPath($s.git) -ne $Exe -or
            ![IO.Path]::IsPathFullyQualified($s.root) -or [IO.Path]::GetFullPath($s.root) -ne $root) {
        throw 'Cannot confirm the dedicated daemon. Refusing to query or stop it.'
    }
    $report.daemonStartedAt = $s.startedAt
    return $s
}

function Get-Counters {
    $s = Read-OwnedStats
    if ($s.indexWrites -ne 0) { throw 'Unexpected index write by the dedicated daemon.' }
    # 不保存路径, lastFallback 等可能包含原始异常文本的字段. 原因统计使用脱敏的 report.
    $counters = [ordered]@{}
    foreach ($key in 'hits', 'misses', 'forwarded', 'generation', 'indexWrites', 'fullScans', 'nativeScans',
            'incrementalScans', 'abortedScans', 'baselineStarts', 'overflows', 'recoveredDeletes',
            'cachedOutsideParents', 'outsideParentHits', 'transientDirectories', 'ntfsUnlinks',
            'ntfsUnlinksFromHistory', 'journalPagesPrefetched', 'journalPagesReused',
            'watching', 'journal', 'renewalBlocker', 'renewalDetail', 'lastRenewalBlocker',
            'lastRenewalDetail', 'idleEvictions', 'privateBytes') {
        $counters[$key] = $s[$key]
    }
    return $counters
}

function Get-IndexStamp([bool] $Compare) {
    if ([IO.File]::Exists("$index.lock")) { return $null }
    try {
        $file = [IO.File]::Open($index, 'Open', 'Read', ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
        try {
            $stamp = "$([IO.File]::GetLastWriteTimeUtc($index).Ticks)/$($file.Length)"
            if ($Compare) { $stamp += '/' + (Get-Hash $file) }
            if (![IO.File]::Exists("$index.lock")) { return $stamp }
        }
        finally { $file.Dispose() }
    }
    catch [IO.IOException] { return $null }
}

function Test-Equivalent($Left, $Right) {
    return $Left.exitCode -eq $Right.exitCode -and $Left.stdoutSha256 -ceq $Right.stdoutSha256 -and
        $Left.stderrSha256 -ceq $Right.stderrSha256
}

function Save-Report {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($report | ConvertTo-Json -Depth 10 -Compress))
    $outputFile.Position = 0
    $outputFile.Write($bytes, 0, $bytes.Length)
    $outputFile.SetLength($outputFile.Position)
    $outputFile.Flush()
}

function Measure-Sample($Row) {
    $stamp = Get-IndexStamp $Row.compare
    if (!$stamp) { $Row.reason = 'index unavailable or locked'; return 'inconclusive' }
    foreach ($step in 'A', 'B', 'C', 'D', 'E') {
        if ($step -in 'B', 'D') {
            $Row[$step] = Invoke-Read $ReferenceGit $disk
        } else {
            # 长间隔或 stock 扫描期间服务可能已停止. 不让下一次 status 启动另一个进程.
            $before = Get-Counters
            $Row[$step] = Invoke-Read $Exe $status
            $after = Get-Counters
            $Row[$step].stats = $after
            $Row[$step].served = $before.forwarded -eq $after.forwarded -and
                ($after.hits -gt $before.hits -or $after.misses -gt $before.misses)
            if ($step -ne 'A') {
                # 只按对照窗口归类. 其间也可能有用户操作.
                $prior = if ($step -eq 'C') { $Row.A.stats } else { $Row.C.stats }
                $Row[$step].controlWindow = [ordered]@{
                    generationChanged = $after.generation -ne $prior.generation
                    blockerChanged = $after.renewalBlocker -ne $prior.renewalBlocker
                    fullScans = $after.fullScans - $prior.fullScans
                    overflows = $after.overflows - $prior.overflows
                }
            }
        }
        if ($stamp -cne (Get-IndexStamp $Row.compare)) {
            $Row.reason = 'index changed or locked'
            return 'inconclusive'
        }
        if ($Row[$step].exitCode -ne 0) { $Row.reason = "command $step failed"; return 'failed' }
        if ($step -eq 'A' -and !$Row.compare) { return 'observed' }
        # A native fallback on both sides cannot verify a cached reply.
        if ($step -in 'A', 'C', 'E' -and !$Row[$step].served) {
            $Row.reason = 'status delegated to Git'
            return 'inconclusive'
        }
        if ($step -notin 'C', 'E') { continue }

        if (!(Test-Equivalent $Row.A $Row[$step])) {
            $Row.reason = 'FastGit changed'
            return 'inconclusive'
        }
        if ($step -eq 'C' -and (Test-Equivalent $Row.A $Row.B)) { return 'matched' }
        if ($Row.A.stats.generation -ne $Row[$step].stats.generation) {
            $Row.reason = 'generation changed'
            return 'inconclusive'
        }
        if ($step -eq 'C') {
            # 保留第一次分歧, 即使复核被中断或随后工作树又发生了变化.
            $Row.firstDifference = $true
            Save-Report
        } elseif (!(Test-Equivalent $Row.B $Row.D)) {
            $Row.reason = 'stock Git changed'
            return 'inconclusive'
        }
    }
    return 'mismatch'
}

$status = 'status', '--porcelain=v2', '-z', '-uall'
$disk = @('-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false', '-c', 'core.fscache=false') + $status
$outputFile = $null
try {
    $stock = Invoke-Read $ReferenceGit @('--version') -Text
    $fast = Invoke-Read $Exe @('--version') -Text
    if ($stock -cnotmatch '^git version [0-9.]+windows\.\d+$' -or
            $fast -cnotmatch ('^' + [regex]::Escape($stock) + ' \(FastGit (\d+\.\d+\.\d+)\)$')) {
        throw 'Expected FastGit and stock Git for Windows with the same Git version.'
    }
    $version = $Matches[1]
    $paths = (Invoke-Read $ReferenceGit @('rev-parse', '--path-format=absolute',
        '--show-toplevel', '--git-dir', '--git-common-dir', '--git-path', 'index') -Text) -split '\r?\n'
    if ($paths.Count -ne 4) { throw 'Unable to resolve the worktree and index.' }
    $root, $gitDir, $commonDir, $index = $paths | ForEach-Object { [IO.Path]::GetFullPath($_) }
    foreach ($dir in $root, $gitDir, $commonDir) {
        $relative = [IO.Path]::GetRelativePath($dir, $Output)
        if (![IO.Path]::IsPathRooted($relative) -and !$relative.StartsWith('..\')) {
            throw 'Choose -Output outside the observed worktree and its Git directories.'
        }
    }
    # LOCALAPPDATA 只隔离日志. 服务身份还依赖安装根, Windows 用户和工作树.
    $log = Invoke-Read $Exe @('fastgit', 'logs', '--path') -Text
    if ([IO.Path]::GetDirectoryName($log) -ne (Join-Path $state 'FastGit/Logs')) {
        throw 'Choose -Output on a local drive for isolated activity logs.'
    }
    if ((Read-Stats).running -ne $false) { throw 'This portable already has a daemon for the worktree.' }
    [void] [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Output))
    $outputFile = [IO.File]::Open($Output, 'CreateNew', 'Write', 'Read')
    $counts = [ordered]@{ observed = 0; matched = 0; inconclusive = 0; mismatch = 0; failed = 0 }
    $report = [ordered]@{
        startedUtc = [DateTime]::UtcNow
        gitVersion = $stock
        fastgitVersion = $version
        iterations = $Iterations
        intervalSeconds = $IntervalSeconds
        checkEvery = $CheckEvery
        counts = $counts
        statusChanges = 0
        daemonStartedAt = $null
        samples = [Collections.Generic.List[object]]::new()
        activity = $null
        stopped = $false
        ok = $false
    }
    $start = Invoke-Read $Exe @('fastgit', 'start') -Text
    if ($start -cnotmatch '^FastGit running \(PID (\d+)\)\.$') { throw 'Cannot identify the new daemon.' }
    $report.daemonPid = [int] $Matches[1]
    try {
        $last = $null
        for ($i = 1; $i -le $Iterations; $i++) {
            if ($i -gt 1 -and $IntervalSeconds) { Start-Sleep -Seconds $IntervalSeconds }
            $row = [ordered]@{
                iteration = $i
                startedUtc = [DateTime]::UtcNow
                compare = $i % $CheckEvery -eq 0 -or $i -eq $Iterations
                result = 'pending'
            }
            $report.samples.Add($row)
            $row.result = Measure-Sample $row
            $counts[$row.result]++
            if ($row['A'] -and $row.A.exitCode -eq 0) {
                if ($last -and $row.A.stdoutSha256 -cne $last) { $report.statusChanges++ }
                $last = $row.A.stdoutSha256
            }
            Write-Host "Observation $i/$Iterations $($row.result)"
            if ($row.result -in 'mismatch', 'failed') { break }
            if ($i -eq 1) { Save-Report }
        }
        $report.activity = Invoke-Read $Exe @('fastgit', 'report', '--json') -Text | ConvertFrom-Json
    }
    finally {
        $current = Read-OwnedStats
        $null = Invoke-Read $Exe @('fastgit', 'stop') -Text
        $report.stopped = (Read-Stats).running -eq $false
        if (!$report.stopped -or $current.indexWrites -ne 0) { throw 'Check daemon cleanup and index writes.' }
    }
    $report.ok = $counts.matched -gt 0 -and !$counts.mismatch -and !$counts.failed
}
finally {
    $stdout.Dispose()
    $stderr.Dispose()
    if ($outputFile) {
        try {
            $report.finishedUtc = [DateTime]::UtcNow
            Save-Report
        }
        finally { $outputFile.Dispose() }
        Write-Host "Report saved to $Output"
    }
}
if (!$report.ok) { throw 'No comparable samples or validation failed. Inspect the report.' }
