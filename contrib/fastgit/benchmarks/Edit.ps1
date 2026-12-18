#requires -Version 7.2
<#
.SYNOPSIS
    在一次性仓库中连续编辑文件, 写完立即查询 FastGit, 再与 Git 逐字节比较.
.EXAMPLE
    ./benchmarks/Edit.ps1 -Exe D:\FastGit\cmd\git.exe -ReferenceGit D:\PortableGit\cmd\git.exe -Files 2000 -Iterations 30
.NOTES
    首次干净查询包含 daemon 启动. 每组分别统计修改及还原, 不计写文件和校验耗时.
    每组共用同一 daemon. 计数器增量包含该组两种操作, 不含外部对照 Git.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Exe,
    [Parameter(Mandatory)] [string] $ReferenceGit,
    [ValidateRange(1, 100000)] [int] $Iterations = 30,
    [ValidateRange(100, 1000000)] [int] $Files = 2000,
    [string] $Output = "$PSScriptRoot/../artifacts/edit.json"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This benchmark requires Windows.' }
. "$PSScriptRoot/Benchmark.ps1"
$client = (Get-Item -LiteralPath $Exe).FullName
$git = (Get-Item -LiteralPath $ReferenceGit).FullName
$Exe = Get-BenchmarkDaemon $client
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Output))
. "$PSScriptRoot/../tests/Commands.ps1"
if (-not ('FastGit.Benchmarks.CommandMeasurement' -as [type])) {
    Add-Type -Path "$PSScriptRoot/CommandMeasurement.cs"
}

$report = [ordered]@{
    schemaVersion = 2
    startedUtc = [DateTime]::UtcNow.ToString('o')
    seed = 20261213
    files = $Files
    iterations = $Iterations
    arguments = @('--no-optional-locks', 'status', '--porcelain=v2', '-z', '--untracked-files=all')
    fastgit = $client
    git = $git
    cases = [ordered]@{}
    comparisons = 0
    ok = $false
}
$random = [Random]::new($report.seed)
$sandbox = New-TestSandbox
$repo = "$sandbox/edit"

function Measure-Status([string] $Action, [int] $Round, [int] $Records) {
    $start.FileName = $client
    $fast = [FastGit.Benchmarks.CommandMeasurement]::Run($start, $fastOut, $fastErr, $false)
    $start.FileName = $git
    $native = [FastGit.Benchmarks.CommandMeasurement]::Run($start, $gitOut, $gitErr, $false)
    $report.comparisons++
    $where = "$Action round $Round, seed $($report.seed)"
    $count = [Text.Encoding]::UTF8.GetString($gitOut.ToArray()).Split([char]0).Length - 1
    foreach ($channel in 'stdout', 'stderr') {
        if ($channel -eq 'stdout') { $a = $fastOut.ToArray(); $b = $gitOut.ToArray() }
        else { $a = $fastErr.ToArray(); $b = $gitErr.ToArray() }
        if ([Convert]::ToBase64String($a) -cne [Convert]::ToBase64String($b)) {
            $i = 0
            while ($i -lt $a.Length -and $i -lt $b.Length -and $a[$i] -eq $b[$i]) { $i++ }
            $report.difference = [ordered]@{
                channel = $channel; byteOffset = $i
                fastgit = [Text.Encoding]::UTF8.GetString($a)
                git = [Text.Encoding]::UTF8.GetString($b)
            }
            throw "$where. $channel differs at byte $i. See $Output."
        }
    }
    if ($fast.ExitCode -ne 0 -or $native.ExitCode -ne 0 -or $count -ne $Records) {
        throw "$where. FastGit exit $($fast.ExitCode), Git exit $($native.ExitCode), $count records, expected $Records. $([Text.Encoding]::UTF8.GetString($gitErr.ToArray()))"
    }
    foreach ($stream in $streams) { $stream.SetLength(0) }
    [pscustomobject]@{
        action = $Action; round = $Round; records = $count
        fastgitMs = [math]::Round($fast.WallMs, 4); gitMs = [math]::Round($native.WallMs, 4)
    }
}

function Get-Timings([double[]] $Values) {
    $times = @($Values | Sort-Object)
    [ordered]@{
        firstMs = $Values[0]; p50Ms = $times[[math]::Ceiling($times.Count * 0.50) - 1]
        p95Ms = $times[[math]::Ceiling($times.Count * 0.95) - 1]; maxMs = $times[-1]
    }
}

function Measure-Changes([string] $Name, [scriptblock] $Change) {
    $before = Get-Stats
    if (!$before.running) { throw "No daemon before $Name." }
    $case = [ordered]@{
        before = $before
        summary = [ordered]@{}
        samples = [Collections.Generic.List[object]]::new()
    }
    $report.cases[$Name] = $case
    for ($n = 1; $n -le $Iterations; $n++) {
        foreach ($sample in (& $Change $n)) { $case.samples.Add($sample) }
    }
    $case.after = Get-Stats
    $case.delta = Get-DaemonDelta $before $case.after
    if (!$case.delta) { throw "Daemon changed during $Name." }
    if (!$case.delta.hits -and !$case.delta.misses) {
        throw "No cache requests during $Name."
    }
    foreach ($action in ($case.samples | Group-Object action)) {
        $case.summary[$action.Name] = [ordered]@{
            fastgit = Get-Timings $action.Group.fastgitMs
            git = Get-Timings $action.Group.gitMs
        }
    }
    Write-Host "$Name $($case.summary | ConvertTo-Json -Depth 4 -Compress)"
}

$streams = 1..4 | ForEach-Object { [IO.MemoryStream]::new() }
$fastOut, $fastErr, $gitOut, $gitErr = $streams
try {
    # 仅改变计时子进程的环境, 与 Commands.ps1 使用同一套隔离配置.
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.WorkingDirectory = $repo
    foreach ($arg in $report.arguments) { $start.ArgumentList.Add($arg) }
    foreach ($key in @($start.Environment.Keys)) {
        if ($key -match '^(FAST)?GIT_') { [void]$start.Environment.Remove($key) }
    }
    $start.Environment['HOME'] = $start.Environment['XDG_CONFIG_HOME'] = $sandbox
    $start.Environment['LOCALAPPDATA'] = $sandbox
    $start.Environment['GIT_CONFIG_GLOBAL'] = "$sandbox/empty.config"
    $start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
    $start.Environment['GIT_TERMINAL_PROMPT'] = '0'
    $start.Environment['LC_ALL'] = 'C'
    [void][IO.Directory]::CreateDirectory("$repo/Content")
    $report.fileSystem = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($repo)).DriveFormat
    $report.gitVersion = [Text.Encoding]::UTF8.GetString((Invoke-Program $git @('--version')).Stdout).TrimEnd()
    $report.clientVersion = [Text.Encoding]::UTF8.GetString((Invoke-Program $client @('--version')).Stdout).TrimEnd()
    Assert-BenchmarkGit $report.gitVersion $report.clientVersion
    $null = Invoke-Program $git @('init', '-q', '-b', 'main')
    foreach ($setting in 'core.fsmonitor', 'core.untrackedCache', 'core.fscache') {
        $null = Invoke-Program $git @('config', $setting, 'false')
    }
    $original = [Text.Encoding]::UTF8.GetBytes("int Revision = 0;`n")
    $edited = [Text.Encoding]::UTF8.GetBytes("int Revision = 1;`n")
    $paths = [string[]]::new($Files)
    $old = [DateTime]::UtcNow.AddMinutes(-5)
    for ($j = 0; $j -lt $Files; $j++) {
        if ($j % 100 -eq 0) { $folder = [IO.Directory]::CreateDirectory("$repo/Script/Group$j") }
        $paths[$j] = "$($folder.FullName)/File$j.as"
        [IO.File]::WriteAllBytes($paths[$j], $original)
        # 避免初始化和计时在同一秒, 混入 racy Git 的额外内容检查.
        [IO.File]::SetLastWriteTimeUtc($paths[$j], $old)
    }
    $null = Invoke-Program $git @('add', '--', 'Script/') -TimeoutMs 600000
    $null = Invoke-Program $git @('-c', 'user.name=FastGit', '-c', 'user.email=bench@example.invalid', 'commit', '-qm', 'initial') -TimeoutMs 600000
    $index = "$repo/.git/index"
    $hash = (Get-FileHash -LiteralPath $index).Hash
    $stamp = [IO.File]::GetLastWriteTimeUtc($index)
    $report.first = Measure-Status 'initial' 0 0
    foreach ($size in 1, 100) {
        Measure-Changes "tracked$size" {
            param($round)
            $offset = $random.Next($Files - $size + 1)
            $batch = $paths[$offset..($offset + $size - 1)]
            foreach ($path in $batch) { [IO.File]::WriteAllBytes($path, $edited) }
            Measure-Status "edit$size" $round $size
            foreach ($path in $batch) { [IO.File]::WriteAllBytes($path, $original) }
            Measure-Status "restore$size" $round 0
        }
    }
    $asset = [byte[]]@(0, 1, 2, 3)
    Measure-Changes 'newFiles' {
        param($round)
        $base = "$repo/Content/Asset $round"
        [IO.File]::WriteAllBytes("$base.uasset", $asset)
        [IO.File]::WriteAllBytes("$base.umap", $asset)
        Measure-Status 'add' $round 2
        [IO.File]::Delete("$base.uasset")
        [IO.File]::Delete("$base.umap")
        Measure-Status 'delete' $round 0
    }
    [void][IO.Directory]::CreateDirectory("$sandbox/import/Maps")
    [IO.File]::WriteAllBytes("$sandbox/import/Maps/地图.umap", $asset)
    [IO.File]::WriteAllBytes("$sandbox/import/New Asset.uasset", $asset)
    Measure-Changes 'newDirectory' {
        param($round)
        $target = "$repo/Content/Import $round"
        [IO.Directory]::Move("$sandbox/import", $target)
        Measure-Status 'moveIn' $round 2
        [IO.Directory]::Move($target, "$sandbox/import")
        Measure-Status 'moveOut' $round 0
    }
    $report.indexUnchanged = $hash -eq (Get-FileHash -LiteralPath $index).Hash -and
        $stamp -eq [IO.File]::GetLastWriteTimeUtc($index)
    if (!$report.indexUnchanged) { throw 'Read-only benchmark changed the index.' }
    $report.ok = $true
} catch {
    $report.error = $_.Exception.Message
    throw
} finally {
    foreach ($stream in $streams) { $stream.Dispose() }
    try { Remove-TestSandbox @($repo) }
    finally {
        $report.finishedUtc = [DateTime]::UtcNow.ToString('o')
        [IO.File]::WriteAllText($Output, ($report | ConvertTo-Json -Depth 10))
        Write-Host "Report saved to $Output"
    }
}
