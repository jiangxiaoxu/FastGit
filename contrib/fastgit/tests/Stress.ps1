#requires -Version 7.2
param(
    [string]$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe",
    [int]$Seed = 20261213,
    [ValidateRange(1, [int]::MaxValue)][int]$Steps = 60
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$helpers = "$PSScriptRoot/Commands.ps1"
. $helpers
$Exe = (Get-Item -LiteralPath $Exe).FullName
$git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$random = [Random]::new($Seed)
$status = @('--no-optional-locks', 'status', '--porcelain=v2', '-z')
$comparisons = 0
$step = 0
$action = 'setup'

function Assert-ParallelStatus([hashtable]$Expected) {
    if ($Expected.all.Stdout.Length -le 128KB -or $Expected.normal.Stdout.Length -ge 128KB) {
        throw 'Expected both large and small status responses'
    }
    $before = Get-Stats
    $clients = 8
    $gate = [Threading.Barrier]::new($clients)
    try {
        # 所有 runspace 就绪后同时启动 CLI. 每个进程仍用相同的隔离环境和原始字节读取器.
        $results = @(1..$clients | ForEach-Object -ThrottleLimit $clients -Parallel {
            $ErrorActionPreference = 'Stop'
            $sandbox = $using:sandbox
            $repo = $using:repo
            $helpers = $using:helpers
            . $helpers
            $mode = if ($_ % 2) { 'all' } else { 'normal' }
            $arguments = $using:status + @("--untracked-files=$mode")
            $gate = $using:gate
            if (!$gate.SignalAndWait(15000)) { throw 'Parallel client barrier timed out' }
            $actual = Invoke-Program $using:Exe $arguments -ExpectedExit -1
            [pscustomobject]@{ Client = $_; Mode = $mode; Actual = $actual }
        })
    } finally {
        $gate.Dispose()
    }
    if ($results.Count -ne $clients) { throw "Only $($results.Count) of $clients clients completed" }
    foreach ($result in $results) {
        Assert-ProgramEqual $result.Actual $Expected[$result.Mode] "client $($result.Client) $($result.Mode)"
        $script:comparisons++
    }
    $after = Get-Stats
    if ($after.pid -ne $before.pid -or $after.hits -lt $before.hits + $clients) {
        throw "Expected $clients concurrent hits, saw $($after.hits - $before.hits)"
    }
}

function Assert-Status([switch]$Concurrent) {
    $indexBytes = [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $expected = @{}
    # 两种模式轮流先查. 修改后不 sleep, 不轮询等结果收敛, 不让 Git 预先刷新索引.
    $modes = if ($step % 2) { 'normal', 'all' } else { 'all', 'normal' }
    foreach ($mode in $modes) {
        $arguments = $status + @("--untracked-files=$mode")
        $actual = Invoke-Program $Exe $arguments -ExpectedExit -1
        $expected[$mode] = Invoke-Program $git $arguments -ExpectedExit -1
        Assert-ProgramEqual $actual $expected[$mode] "$action $mode"
        if ($expected[$mode].ExitCode -ne 0) { throw "Git status failed for $mode" }
        $script:comparisons++
    }
    if ($Concurrent) { Assert-ParallelStatus $expected }
    if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
        $indexBytes -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))) {
        throw 'Read-only status modified the index'
    }
}

$sandbox = New-TestSandbox
$repo = "$sandbox/压力 test"
$index = "$repo/.git/index"
$hot = "$repo/Script/连续.as"
$mesh = "$repo/Content/mesh.uasset"
$baseTime = [DateTime]::UnixEpoch.AddYears(50)
$asset = [byte[]]::new(4096)
try {
    foreach ($dir in 'Script', 'Content/Maps', 'Content/Loose') {
        [void][IO.Directory]::CreateDirectory("$repo/$dir")
    }
    $null = Invoke-Program $git @('init', '-q', '-b', 'main')
    foreach ($setting in 'core.autocrlf', 'core.filemode', 'core.fsmonitor', 'core.untrackedCache') {
        $null = Invoke-Program $git @('config', $setting, 'false')
    }
    [IO.File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
    [IO.File]::WriteAllText($hot, 'value-000')
    [IO.File]::SetLastWriteTimeUtc($hot, $baseTime)
    [IO.File]::WriteAllText("$repo/Script/stage.as", 'base')
    [IO.File]::WriteAllText("$repo/Script/old.as", 'move')
    [IO.File]::WriteAllBytes($mesh, $asset)
    [IO.File]::WriteAllBytes("$repo/Content/Maps/original.umap", [byte[]](0, 255, 42))
    $null = Invoke-Program $git @('add', '-A')
    $null = Invoke-Program $git @('-c', 'user.name=Stress', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')
    [IO.File]::WriteAllBytes("$repo/Content/Loose/new.umap", $asset)
    [IO.File]::WriteAllBytes("$repo/Content/Loose/保留.uasset", $asset)

    $action = 'warm cache'
    $null = Invoke-Program $Exe @('self', 'start')
    Assert-Status
    $cold = Get-Stats
    if ($cold.overflows -gt 0) {
        # A volume journal gap between the cold queries discards mode one.
        # Establish both snapshots again before measuring the hot pair.
        Assert-Status
        $cold = Get-Stats
    }
    Assert-Status
    $warm = Get-Stats
    if ($warm.pid -ne $cold.pid -or $warm.hits -lt $cold.hits + 2) { throw "Missing warm status hits. Cold $($cold | ConvertTo-Json -Compress) Warm $($warm | ConvertTo-Json -Compress)" }

    # 最终内容和上次检查同长且 mtime 相同, 但与 index 时间不同, Git 必须重新核对内容.
    $action = 'same-size burst'
    for ($i = 1; $i -le 16; $i++) { [IO.File]::WriteAllText($hot, ('value-{0:d3}' -f $i)) }
    [IO.File]::SetLastWriteTimeUtc($hot, $baseTime.AddSeconds(1))
    Assert-Status
    $action = 'truncate, grow and restore'
    [IO.File]::WriteAllText($hot, '')
    [IO.File]::WriteAllText($hot, ('x' * 8192))
    [IO.File]::WriteAllText($hot, 'value-000')
    [IO.File]::SetLastWriteTimeUtc($hot, $baseTime.AddSeconds(1))
    Assert-Status
    $changed = Get-Stats
    if ($changed.pid -ne $warm.pid -or $changed.incrementalScans -le $warm.incrementalScans) {
        throw "Tracked edits never took the incremental path. Stats $($changed | ConvertTo-Json -Compress)"
    }

    # 每轮无放回抽取, 同一 seed 的短跑可复现长跑前缀.
    $actions = [string[]]@('rewrite', 'resize', 'replace', 'move', 'git mv', 'ignore', 'stage', 'restore', 'import')
    $pending = [Collections.Generic.List[string]]::new()
    while ($step -lt $Steps) {
        $step++
        if (!$pending.Count) { $pending.AddRange($actions) }
        $slot = $random.Next($pending.Count)
        $action = $pending[$slot]
        $pending.RemoveAt($slot)
        switch ($action) {
            'rewrite' {
                for ($i = 0; $i -lt 12; $i++) {
                    [IO.File]::WriteAllText($hot, ('value-{0:d3}' -f $random.Next(1, 1000)))
                }
            }
            'resize' {
                [IO.File]::WriteAllText($hot, ('x' * $random.Next(100, 65536)))
                Assert-Status
                [IO.File]::WriteAllText($hot, 'value-000')
            }
            'replace' {
                $random.NextBytes($asset)
                [IO.File]::WriteAllBytes("$repo/Content/save.tmp", $asset)
                [IO.File]::Move("$repo/Content/save.tmp", $mesh, $true)
            }
            'move' {
                $from, $to = "$repo/Script/old.as", "$repo/Script/新 文件.as"
                if ([IO.File]::Exists($to)) { $from, $to = $to, $from }
                [IO.File]::Move($from, $to)
            }
            'git mv' {
                $from, $to = 'Content/Maps/original.umap', 'Content/Maps/新 地图.umap'
                if ([IO.File]::Exists("$repo/$to")) { $from, $to = $to, $from }
                $null = Invoke-Program $git @('mv', '--', $from, $to)
            }
            'ignore' {
                $ignore = "$repo/Content/.gitignore"
                if ([IO.File]::Exists($ignore)) { [IO.File]::Delete($ignore) }
                else { [IO.File]::WriteAllText($ignore, "Loose/*`n!Loose/保留.uasset`n") }
            }
            'stage' {
                [IO.File]::WriteAllText("$repo/Script/stage.as", "staged-$step")
                $null = Invoke-Program $git @('add', '--', 'Script/stage.as')
                [IO.File]::WriteAllText("$repo/Script/stage.as", "unstaged-$step")
                Assert-Status
                $null = Invoke-Program $git @('restore', '--staged', '--', 'Script/stage.as')
            }
            'restore' {
                [IO.File]::WriteAllText("$repo/Script/stage.as", "discard-$step")
                Assert-Status
                $null = Invoke-Program $git @('restore', '--worktree', '--', 'Script/stage.as')
            }
            'import' {
                $batch = "$repo/Content/Imported"
                if ([IO.Directory]::Exists($batch)) {
                    [IO.Directory]::Move($batch, "$sandbox/export-$step")
                } else {
                    [void][IO.Directory]::CreateDirectory("$sandbox/import/nested")
                    [IO.File]::WriteAllBytes("$sandbox/import/nested/场景.umap", $asset)
                    [IO.File]::WriteAllBytes("$sandbox/import/hidden.tmp", $asset)
                    [IO.Directory]::Move("$sandbox/import", $batch)
                }
            }
        }
        Assert-Status
    }

    $action = 'overflow and concurrent clients'
    $before = Get-Stats
    # 不在中间发起请求. 仅文件名通知已超过 64 KiB, all 模式输出也会超过单次管道缓冲区.
    $burst = "$repo/Content/Burst"
    [void][IO.Directory]::CreateDirectory($burst)
    $padding = 'b' * 72
    for ($i = 0; $i -lt 1536; $i++) {
        [IO.File]::WriteAllText("$burst/$padding-$i.uasset", '')
    }
    [IO.File]::WriteAllText($hot, 'after overflow')
    Assert-Status -Concurrent
    $after = Get-Stats
    if ($after.pid -ne $before.pid -or $after.overflows -le $before.overflows -or $after.fullScans -le $before.fullScans) {
        throw "Missing recovery. Gaps $($before.overflows) -> $($after.overflows), scans $($before.fullScans) -> $($after.fullScans)"
    }
    $action = 'watch after overflow'
    [IO.Directory]::Move($burst, "$sandbox/burst")
    Assert-Status
    $action = 'restart'
    $null = Invoke-Program $Exe @('self', 'restart')
    Assert-Status
    Assert-Status
    $restarted = Get-Stats
    if (!$restarted.running -or $restarted.pid -eq $after.pid -or !$restarted.hits) {
        throw 'Restart did not produce a new daemon with working cache'
    }
    Write-Host "Stress passed. Seed=$Seed steps=$Steps comparisons=$comparisons hits=$($after.hits) incremental=$($after.incrementalScans) gaps=$($after.overflows)"
} catch {
    throw "Stress failed. Seed=$Seed steps=$Steps step=$step action=$action. $($_.Exception.Message)"
} finally {
    Remove-TestSandbox @($repo)
}
