#requires -Version 7.2
<#
.SYNOPSIS
    只读对比 Git 和 FastGit 的原始输出及 CLI 端到端耗时.
.EXAMPLE
    ./benchmarks/Measure.ps1 -Repository D:\repo -Exe D:\FastGit\cmd\git.exe -ReferenceGit D:\PortableGit\cmd\git.exe -Iterations 30 -Trace
.EXAMPLE
    ./benchmarks/Measure.ps1 -Repository D:\repo -Mode normal,all -BaselineOnly -Output ./artifacts/baseline.json
.NOTES
    从工作树根执行. 首次查询单列, 不重启已有 daemon, 不清空系统文件缓存.
    预热和正式测量每轮交替执行顺序. Trace2 在全部计时完成后单独运行.
    正式计时通过 Windows Job Object 统计命令及子进程的 CPU. daemon 计数器单列.
    独立版 fastgit.exe 转发给选定的 stock Git, 不启动 daemon.
    若存在未退出的子进程, 该轮进程树 CPU 和该模式 CPU 总量记为 null.
    -DiskReference 以关缓存 Git 的前后两次对照验收 status. 保留同参数差异数, 结果不同时不计算加速比.
#>
[CmdletBinding()]
param(
    [string] $Repository = $PWD.Path,
    [string] $ReferenceGit,
    [string] $Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe",
    [ValidateRange(1, 100000)] [int] $Iterations = 30,
    [string] $Output,
    [switch] $BaselineOnly,
    [switch] $DiskReference,
    [switch] $Trace,
    [Alias('Modes')] [string[]] $Mode = @('normal', 'all', 'no', 'ls-files'),
    [ValidateRange(0, 1000)] [int] $Warmups = 3,
    [ValidateRange(0, 86400)] [int] $IdleSeconds = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This benchmark requires Windows.' }
. "$PSScriptRoot/Benchmark.ps1"

$project = [IO.Path]::GetFullPath("$PSScriptRoot/..")
$artifacts = [IO.Path]::Combine($project, 'artifacts')
$runId = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffffff')
if (-not $Output) { $Output = [IO.Path]::Combine($artifacts, "benchmark-$runId.json") }
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$root = (Get-Item -LiteralPath $Repository).FullName
$git = Resolve-BenchmarkGit $ReferenceGit
$standalone = $false
if (-not $BaselineOnly) {
    $Exe = (Get-Item -LiteralPath $Exe).FullName
    if ($Exe -eq $git) { throw 'Select the stock Git using -ReferenceGit.' }
    $standalone = [IO.Path]::GetFileName($Exe) -ne 'git.exe'
    $management = if ($standalone) { 'self' } else { 'fastgit' }
    $statsQuery = $management, 'stats', '--full', '--json'
}
$cases = @($Mode -split ',' | ForEach-Object { $_.Trim().ToLowerInvariant() } | Select-Object -Unique)
foreach ($name in $cases) {
    if ($name -notin 'normal', 'all', 'no', 'ls-files') { throw "Unknown benchmark mode '$name'." }
}
if (-not ('FastGit.Benchmarks.CommandMeasurement' -as [type])) {
    Add-Type -Path "$PSScriptRoot/CommandMeasurement.cs"
}

# 顺序复用缓冲区, 避免大仓库每次 ls-files 都分配一份完整结果副本.
$stdout = [IO.MemoryStream]::new()
$stderr = [IO.MemoryStream]::new()

function Get-StreamHash([IO.Stream] $Stream) {
    $Stream.Position = 0
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [Convert]::ToHexString($sha.ComputeHash($Stream)) }
    finally { $sha.Dispose() }
}

function Invoke-BenchProcess {
    param([string] $Program, [string[]] $Arguments, [string] $TraceFile, [string] $Directory = $root, [switch] $MeasureTree)

    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $Program
    [void] $start.Environment.Remove('FASTGIT_BYPASS')
    if ($standalone -and $Program -eq $Exe) {
        $start.Environment['PATH'] = "$([IO.Path]::GetDirectoryName($git));$env:PATH"
    }
    $start.Environment['GIT_NO_LAZY_FETCH'] = '1'
    $start.Environment['GIT_TERMINAL_PROMPT'] = '0'
    $start.WorkingDirectory = $Directory
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    foreach ($key in @($start.Environment.Keys -like 'GIT_TRACE*')) {
        [void] $start.Environment.Remove($key)
    }
    if ($TraceFile) { $start.Environment['GIT_TRACE2_PERF'] = $TraceFile.Replace('\', '/') }
    $stdout.SetLength(0)
    $stderr.SetLength(0)

    $result = [FastGit.Benchmarks.CommandMeasurement]::Run($start, $stdout, $stderr, $MeasureTree.IsPresent)
    return [ordered]@{
        exitCode = $result.ExitCode
        wallMs = [math]::Round($result.WallMs, 4)
        launcherCpuMs = $result.LauncherCpuMs
        cpuMs = $result.TreeCpuMs
        treeProcesses = $result.TreeProcesses
        activeProcesses = $result.ActiveProcesses
        stdoutBytes = $stdout.Length
        stdoutSha256 = Get-StreamHash $stdout
        stderrBytes = $stderr.Length
        stderrSha256 = Get-StreamHash $stderr
    }
}

function Read-BenchText {
    param([string] $Program, [string[]] $Arguments, [int] $MissingCode = -1, [string] $Directory = $root, [switch] $Optional)

    $result = Invoke-BenchProcess $Program $Arguments -Directory $Directory
    if ($result.exitCode -ne 0) {
        if ($Optional -or $result.exitCode -eq $MissingCode) { return $null }
        $message = [Text.Encoding]::UTF8.GetString($stderr.GetBuffer(), 0, [int] $stderr.Length)
        throw "$Program $Arguments failed ($($result.exitCode)). $message"
    }
    return [Text.Encoding]::UTF8.GetString($stdout.GetBuffer(), 0, [int] $stdout.Length).TrimEnd("`r", "`n")
}

function Test-OutputUnder([string] $Directory) {
    $relative = [IO.Path]::GetRelativePath($Directory, $Output)
    return -not [IO.Path]::IsPathRooted($relative) -and $relative -ne '..' -and -not $relative.StartsWith('..\')
}

function Get-IndexState {
    if (-not [IO.File]::Exists($indexPath)) { return $null }
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $file = [IO.File]::Open($indexPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
    try {
        $header = [byte[]]::new(12)
        if ($file.Read($header, 0, 12) -ne 12 -or [Text.Encoding]::ASCII.GetString($header, 0, 4) -ne 'DIRC') {
            throw "Invalid index header at $indexPath."
        }
        return [ordered]@{
            bytes = $file.Length
            lastWriteUtc = [IO.File]::GetLastWriteTimeUtc($indexPath).ToString('o')
            version = [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($header, 4))
            headerEntries = [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($header, 8))
            sha256 = Get-StreamHash $file
        }
    }
    finally { $file.Dispose() }
}

function Get-DaemonStats {
    if ($BaselineOnly) { return $null }
    Read-BenchText $Exe $statsQuery | ConvertFrom-Json -AsHashtable
}

function Get-TimingSummary($Samples, [string] $Engine) {
    $measurements = @($Samples | ForEach-Object { $_[$Engine] })
    $times = @($measurements.wallMs | Sort-Object)
    $cpuSamples = @($measurements | Where-Object { $null -ne $_.cpuMs }).Count
    return [ordered]@{
        p50Ms = $times[[math]::Ceiling($times.Count * 0.50) - 1]
        p95Ms = $times[[math]::Ceiling($times.Count * 0.95) - 1]
        maxMs = $times[-1]
        launcherCpuSeconds = ($measurements.launcherCpuMs | Measure-Object -Sum).Sum / 1000
        cpuSamples = $cpuSamples
        cpuSeconds = if ($cpuSamples -eq $measurements.Count) { ($measurements.cpuMs | Measure-Object -Sum).Sum / 1000 }
    }
}

function Measure-BenchCase([string] $Name) {
    $arguments = @('--no-optional-locks')
    if ($Name -eq 'ls-files') { $arguments += @('ls-files', '--stage', '-z') }
    else { $arguments += @('status', '--porcelain=v2', '-z', "--untracked-files=$Name") }
    # 目录缓存或 FSMonitor 已知可能漏报. 独立核验在计时区间外做, 同时保留默认 Git 的差异.
    $disk = $null
    $diskAfter = $null
    if ($DiskReference -and $Name -ne 'ls-files') {
        $control = @('--no-optional-locks', '-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false',
            '-c', 'core.fscache=false') + $arguments[1..($arguments.Count-1)]
        $disk = Invoke-BenchProcess $git $control
        if ($disk.exitCode -ne 0) { throw "Disk reference failed for $Name" }
    }
    $samples = [Collections.Generic.List[object]]::new()
    $daemon = [ordered]@{ before = Get-DaemonStats }
    $failures = 0
    $mismatches = 0
    $referenceFailures = 0
    foreach ($i in 0..($Warmups + $Iterations)) {
        $phase = if ($i -eq 0) { 'first' } elseif ($i -le $Warmups) { 'warmup' } else { 'timed' }
        $measureTree = $phase -eq 'timed'
        $sample = [ordered]@{ phase = $phase; sequence = $i; fastgitFirst = $false }
        if (-not $BaselineOnly -and $i % 2 -eq 1) {
            $sample.fastgitFirst = $true
            $sample.fastgit = Invoke-BenchProcess $Exe $arguments -MeasureTree:$measureTree
        }
        $sample.git = Invoke-BenchProcess $git $arguments -MeasureTree:$measureTree
        if ($sample.git.exitCode -ne 0) { $failures++ }
        if (-not $BaselineOnly) {
            if (-not $sample.fastgitFirst) {
                $sample.fastgit = Invoke-BenchProcess $Exe $arguments -MeasureTree:$measureTree
            }
            if ($sample.fastgit.exitCode -ne 0) { $failures++ }
            $sample.equivalent = $sample.git.exitCode -eq $sample.fastgit.exitCode -and
                $sample.git.stdoutSha256 -eq $sample.fastgit.stdoutSha256 -and
                $sample.git.stderrSha256 -eq $sample.fastgit.stderrSha256
            if (-not $sample.equivalent) { $mismatches++ }
            $reference = if ($disk) { $disk } else { $sample.git }
            $sample.matchesReference = $reference.exitCode -eq $sample.fastgit.exitCode -and
                $reference.stdoutSha256 -eq $sample.fastgit.stdoutSha256 -and
                $reference.stderrSha256 -eq $sample.fastgit.stderrSha256
            if (!$sample.matchesReference) { $referenceFailures++ }
        }
        $samples.Add($sample)
        if ($i -eq 0) { $daemon.afterFirst = Get-DaemonStats }
        if ($i -eq $Warmups) {
            $daemon.beforeTimed = if ($Warmups -eq 0) { $daemon.afterFirst } else { Get-DaemonStats }
        }
    }
    $daemon.afterTimed = Get-DaemonStats
    $daemon.timedDelta = Get-DaemonDelta $daemon.beforeTimed $daemon.afterTimed
    if ($disk) {
        $diskAfter = Invoke-BenchProcess $git $control
        if ($diskAfter.exitCode -ne 0 -or $diskAfter.stdoutSha256 -ne $disk.stdoutSha256 -or
            $diskAfter.stderrSha256 -ne $disk.stderrSha256) { $referenceFailures++ }
    }
    $timed = @($samples | Where-Object { $_.phase -eq 'timed' })
    $summary = [ordered]@{
        git = Get-TimingSummary $timed 'git'
        failedCommands = $failures
        nativeStdoutVariants = @($samples | ForEach-Object { $_.git.stdoutSha256 } | Sort-Object -Unique).Count
    }
    if (-not $BaselineOnly) {
        $summary.fastgit = Get-TimingSummary $timed 'fastgit'
        $summary.mismatchedPairs = $mismatches
        $summary.referenceFailures = $referenceFailures
        if (!$failures -and !$mismatches -and !$referenceFailures -and $summary.nativeStdoutVariants -eq 1) {
            $summary.p50Speedup = [math]::Round($summary.git.p50Ms / $summary.fastgit.p50Ms, 3)
        }
    }
    return [ordered]@{
        mode = $Name
        arguments = $arguments
        ok = $failures -eq 0 -and $referenceFailures -eq 0
        diskBefore = $disk
        diskAfter = $diskAfter
        summary = $summary
        daemon = $daemon
        samples = $samples
    }
}

try {
    $gitVersion = Read-BenchText $git @('--version')
    if (!$BaselineOnly) {
        $clientVersion = Read-BenchText $Exe @('--version')
        Assert-BenchmarkGit $gitVersion $clientVersion -Standalone:$standalone
    }
    $paths = (Read-BenchText $git @('--no-optional-locks', 'rev-parse', '--path-format=absolute',
        '--show-toplevel', '--git-dir', '--git-common-dir', '--git-path', 'index')) -split '\r?\n'
    if ($paths.Count -ne 4) { throw 'Unable to resolve Git worktree and index paths.' }
    $root, $gitDir, $commonDir, $indexPath = $paths | ForEach-Object { [IO.Path]::GetFullPath($_) }
    $ownArtifacts = $root -eq $project -and (Test-OutputUnder $artifacts)
    if ((Test-OutputUnder $gitDir) -or (Test-OutputUnder $commonDir) -or $Output -eq $indexPath -or
            ((Test-OutputUnder $root) -and -not $ownArtifacts)) {
        throw 'Choose an output file outside the measured worktree and its Git directories.'
    }

    $config = [ordered]@{}
    foreach ($key in 'core.fsmonitor', 'core.untrackedCache', 'core.fscache', 'core.preloadIndex',
            'core.ignoreCase', 'status.showUntrackedFiles') {
        $entry = Read-BenchText $git @('--no-optional-locks', 'config', '--show-origin', '--get', $key) -MissingCode 1
        $config[$key] = if ($null -ne $entry) {
            $origin, $value = $entry -split '\t', 2
            [ordered]@{ origin = $origin; value = $value }
        }
    }
    $dotnet = Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    $report = [ordered]@{
        schemaVersion = 4
        startedUtc = [DateTime]::UtcNow.ToString('o')
        repository = $root
        indexPath = $indexPath
        machine = [ordered]@{
            os = [Runtime.InteropServices.RuntimeInformation]::OSDescription
            fileSystem = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($root)).DriveFormat
            cpu = (Get-ItemPropertyValue 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0' ProcessorNameString).Trim()
            logicalProcessors = [Environment]::ProcessorCount
            powerShell = $PSVersionTable.PSVersion.ToString()
            dotnetSdk = if ($dotnet) { Read-BenchText $dotnet.Source @('--version') -Directory $project -Optional }
        }
        git = $git
        gitVersion = $gitVersion
        gitLfsVersion = Read-BenchText $git @('lfs', 'version') -Optional
        fastgit = if (-not $BaselineOnly) { $Exe }
        fastgitVersion = if (-not $BaselineOnly) { Read-BenchText $Exe @($management, 'version') }
        standalone = $standalone
        config = $config
        inheritedGitOptionalLocks = $env:GIT_OPTIONAL_LOCKS
        baselineOnly = $BaselineOnly.IsPresent
        diskReference = $DiskReference.IsPresent
        warmups = $Warmups
        iterations = $Iterations
        cpuScope = 'Timed CLI process tree (Windows job). Null if a descendant remains active. Launcher CPU is included. Existing services are excluded. Daemon CPU and cache requests are separate.'
        firstQuery = 'First per mode. Existing daemon and OS cache retained. Index hashed before measurements.'
        indexBefore = Get-IndexState
        cases = [Collections.Generic.List[object]]::new()
        ok = $true
    }
    foreach ($name in $cases) {
        Write-Host "Measuring $name ($Iterations timed queries per executable)..."
        $case = Measure-BenchCase $name
        $report.cases.Add($case)
        if (-not $case.ok) { $report.ok = $false }
        Write-Host ($case.summary | ConvertTo-Json -Depth 4 -Compress)
    }
    if ($IdleSeconds -gt 0 -and !$BaselineOnly) {
        $before = Get-DaemonStats
        if ($before.running) {
            Start-Sleep -Seconds $IdleSeconds
            $after = Get-DaemonStats
            $report.idle = [ordered]@{
                seconds = $IdleSeconds; before = $before; after = $after; delta = Get-DaemonDelta $before $after
            }
        } else {
            $report.idle = [ordered]@{ seconds = 0; reason = 'No running daemon.' }
        }
    }
    [void] [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Output))
    if ($Trace) {
        foreach ($case in $report.cases) {
            $traceFile = "$Output.$runId.$($case.mode).perf"
            $traceRun = Invoke-BenchProcess $git $case.arguments -TraceFile $traceFile
            $case.trace2 = [ordered]@{ file = $traceFile; git = $traceRun }
            if ($traceRun.exitCode -ne 0 -or -not [IO.File]::Exists($traceFile)) { $report.ok = $false }
            if (!$BaselineOnly) {
                $traceFile = "$Output.$runId.$($case.mode).fastgit.perf"
                $traceRun = Invoke-BenchProcess $Exe $case.arguments -TraceFile $traceFile
                $case.trace2.fastgitFile = $traceFile
                $case.trace2.fastgit = $traceRun
                if ($traceRun.exitCode -ne 0 -or ![IO.File]::Exists($traceFile)) { $report.ok = $false }
            }
        }
    }
    $report.indexAfter = Get-IndexState
    $report.indexUnchanged = ($report.indexBefore | ConvertTo-Json -Compress) -eq ($report.indexAfter | ConvertTo-Json -Compress)
    if (-not $report.indexUnchanged) { $report.ok = $false }
    $report.finishedUtc = [DateTime]::UtcNow.ToString('o')
    [IO.File]::WriteAllText($Output, ($report | ConvertTo-Json -Depth 16))
    Write-Host "Report saved to $Output"
    if (-not $report.ok) { throw 'Benchmark validation failed. Check command results, differences, traces and index state in the report.' }
}
finally {
    $stdout.Dispose()
    $stderr.Dispose()
}
