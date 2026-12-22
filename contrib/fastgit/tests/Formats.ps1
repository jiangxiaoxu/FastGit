#requires -Version 7.2
param([string]$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe", [string]$Git)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$client = $Exe = (Get-Item -LiteralPath $Exe).FullName
$bundled = [IO.Path]::GetFileName($client) -eq 'git.exe'
if ($bundled) {
    $root = Split-Path (Split-Path $client)
    $Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
    if (!$Git) { $Git = $client }
}
if (!$Git) { $Git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source }
$Git = (Get-Item -LiteralPath $Git).FullName
$savedPath = $env:PATH
$sandbox = New-TestSandbox
$repo = "$sandbox/formats"
$status = @('--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall')
$staged = @('ls-files', '--stage', '-z')
$time = [DateTime]::UtcNow.AddHours(-4)

function Invoke-Reference([string[]]$Command, [hashtable]$Environment = @{}) {
    Invoke-Program $Git $Command -Environment ($Environment + @{ FASTGIT_BYPASS = '1' })
}

function Invoke-Checked([string[]]$Command, [hashtable]$Variables) {
    $name = if ($Command[0] -eq '--no-optional-locks') { $Command[1] } else { $Command[0] }
    $index = "$repo/.git/index"
    $readOnly = $name -eq 'ls-files' -or $Command[0] -eq '--no-optional-locks'
    if ($readOnly) {
        $bytes = [IO.File]::ReadAllBytes($index)
        $stamp = [IO.File]::GetLastWriteTimeUtc($index)
    }
    # Git's own FSMonitor may start a child. Give each invocation its
    # own trace and identify the foreground command by session ID.
    $trace = "$sandbox/$([guid]::NewGuid()).jsonl".Replace('\', '/')
    [IO.File]::WriteAllText("$trace.config", "[trace2]`n eventTarget = `"$trace`"`n eventNesting = 8`n")
    $actual = Invoke-Program $client $Command -ExpectedExit -1 `
        -Environment ($Variables + @{ GIT_CONFIG_GLOBAL = "$trace.config" })
    $events = Get-Content -LiteralPath $trace | ConvertFrom-Json
    $calls = @($events | Where-Object { $_.event -eq 'cmd_name' -and $_.name -ceq $name })
    if ($calls.Count -ne 1) { throw "Expected one native $name for $Command" }
    if ($name -eq 'status') {
        $prints = @($events | Where-Object {
            $_.sid -eq $calls[0].sid -and $_.event -eq 'region_enter' -and
            $_.category -eq 'status' -and $_.label -eq 'print'
        })
        if ($prints.Count -ne 1) { throw "Git did not render $Command exactly once" }
        if ($bundled -and ($events | Where-Object {
            $_.sid -ceq $calls[0].sid -and $_.event -ceq 'data' -and
            $_.category -ceq 'fastgit' -and $_.key -ceq 'rebuild_bypass'
        })) {
            Assert-RebuildTrace $trace
            $null = Get-Stats -Wait
        }
    } elseif ($name -eq 'update-index') {
        $writes = @($events | Where-Object {
            $_.sid -eq $calls[0].sid -and $_.event -eq 'data' -and $_.key -eq 'write/cache_nr'
        })
        if ($writes.Count -ne 1) { throw "Git did not write the index exactly once for $Command" }
    }
    if ([IO.File]::Exists("$index.lock") -or ($readOnly -and (
        $stamp -ne [IO.File]::GetLastWriteTimeUtc($index) -or
        ![Linq.Enumerable]::SequenceEqual($bytes, [IO.File]::ReadAllBytes($index))))) {
        throw "Unexpected index change or lock for $Command"
    }
    $actual
}

function Compare-Command([string[]]$Command, [hashtable]$Variables = @{}) {
    $actual = Invoke-Checked $Command $Variables
    $expected = Invoke-Reference $Command $Variables
    Assert-ProgramEqual $actual $expected "$Command"
}

function Assert-LayoutStatus([bool]$Dirty, [switch]$GitMonitor) {
    $disk = @('-c', 'core.fsmonitor=false') + $status
    $expected = Invoke-Reference $disk $environment
    if (($expected.Stdout.Length -ne 0) -ne $Dirty) {
        throw "Unexpected reference status for dirty=$Dirty"
    }
    # Standalone forwarding has no warm read unless Git's FSMonitor is enabled.
    $attempts = if ($bundled -or $GitMonitor) { 2 } else { 1 }
    foreach ($attempt in 1..$attempts) {
        $actual = Invoke-Checked $status $environment
        Assert-ProgramEqual $actual $expected "layout dirty=$Dirty attempt=$attempt"
    }
}

function Assert-Refresh($Entries, [hashtable]$Variables = @{}) {
    # Compare Git's actual stat update against an independent copy of the
    # same index. FSMonitor tokens in the two files can legitimately differ.
    $index = "$repo/.git/index"
    $copy = "$sandbox/reference.index"
    [IO.File]::Copy($index, $copy, $true)
    $reference = $Variables + @{ GIT_INDEX_FILE = $copy }
    $debug = '-c', 'core.fsmonitor=false', 'ls-files', '--debug'
    $before = Invoke-Reference $debug $Variables
    $refresh = 'update-index', '--refresh'
    $expected = Invoke-Reference $refresh $reference
    $updated = Invoke-Reference $debug $reference
    if ([Linq.Enumerable]::SequenceEqual($before.Stdout, $updated.Stdout)) {
        throw 'Reference update-index did not refresh any stat data'
    }
    Assert-ProgramEqual (Invoke-Checked $refresh $Variables) $expected 'update-index --refresh'
    Assert-ProgramEqual (Invoke-Reference $debug $Variables) $updated 'refreshed stat data'
    Assert-ProgramEqual (Invoke-Reference $staged $Variables) $Entries 'unchanged staged objects'
}

function Test-ConfigOptions {
    $repo = "$sandbox/layout"
    $environment = @{ TEST_LAYOUT_CLIENT = 'another session' }
    $file = "$repo/sample.txt"
    $include = "$sandbox/layout options"
    $options = "[core]`n autocrlf = InPuT`n fsmonitor"
    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-Reference @('init', '-q', '-b', 'main')
    [IO.File]::AppendAllText("$repo/.git/config",
        "`n[core]`nfilemode=false`nautocrlf=false`n[include]`npath=~/layout options`n")

    # Stage LF, keep CRLF on disk. A raw content check would report dirty.
    [IO.File]::WriteAllText($file, "first`r`n")
    [IO.File]::SetLastWriteTimeUtc($file, $time)
    [IO.File]::WriteAllText("$repo/anchor", 'clean')
    [IO.File]::SetLastWriteTimeUtc("$repo/anchor", $time)
    $null = Invoke-Reference @(
        '-c', 'core.autocrlf=input', 'add', '--', 'sample.txt', 'anchor'
    )
    $null = Invoke-Reference @(
        '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
        'commit', '-qm', 'base'
    )
    [IO.File]::SetLastWriteTimeUtc($file, $time.AddMinutes(1))
    Assert-LayoutStatus $true
    $seen = Get-Stats
    if ($seen.running -ne $bundled) { throw 'Unexpected daemon state after status' }
    if ($bundled -and $seen.journal -and !$seen.trackedHits) {
        throw 'Expected the second native status to reuse the clean anchor'
    }
    [IO.File]::WriteAllText($include, "$options = oFf`n")
    Assert-LayoutStatus $false
    [IO.File]::WriteAllText($file, "other`r`n")
    [IO.File]::SetLastWriteTimeUtc($file, $time.AddMinutes(2))
    Assert-LayoutStatus $true
    [IO.File]::WriteAllText($file, "first`r`n")
    [IO.File]::SetLastWriteTimeUtc($file, $time.AddMinutes(3))
    Assert-LayoutStatus $false
    [IO.File]::WriteAllText($include, "[core]`n autocrlf = false`n")
    Assert-LayoutStatus $true
    [IO.File]::WriteAllText($include, "$options = yEs`n")
    Assert-LayoutStatus $false -GitMonitor
    [IO.File]::Delete($include)
    Assert-LayoutStatus $true

    # A bare key is true, an explicit empty value is false.
    # Each refresh must preserve the same staged objects.
    $entries = Invoke-Reference $staged $environment
    $stamp = $time.AddMinutes(4)
    foreach ($alias in '= On', '= oFf', '= yEs', '= No', '= 0', '= 1',
        '', '=') {
        [IO.File]::WriteAllText($include, "$options$alias`n")
        [IO.File]::SetLastWriteTimeUtc($include, $stamp)
        [IO.File]::SetLastWriteTimeUtc($file, $stamp)
        Assert-Refresh $entries $environment
        $stamp = $stamp.AddMinutes(1)
    }

    # An empty XDG_CONFIG_HOME lets each Windows default appear between reads.
    [IO.File]::Delete($include)
    [IO.File]::SetLastWriteTimeUtc($file, $stamp)
    $environment = @{ APPDATA = "$sandbox/roaming"; XDG_CONFIG_HOME = ''; GIT_ATTR_NOSYSTEM = '1' }
    $rules = "$sandbox/roaming/Git"
    [void][IO.Directory]::CreateDirectory($rules)
    $null = Invoke-Reference @('config', 'core.excludesFile',
        ':(optional)~/optional-ignore') -Environment $environment
    Assert-LayoutStatus $true
    [IO.File]::WriteAllText("$rules/attributes", "*.txt text`n")
    Assert-LayoutStatus $false
    [IO.File]::WriteAllText("$repo/loose", 'contents')
    Assert-LayoutStatus $true
    [IO.File]::WriteAllText("$rules/ignore", "loose`n")
    Assert-LayoutStatus $false
    [IO.File]::WriteAllText("$sandbox/optional-ignore", "other`n")
    Assert-LayoutStatus $true
    [IO.File]::Delete("$sandbox/optional-ignore")
    Assert-LayoutStatus $false

    $other = $environment.Clone()
    $other.APPDATA = "$sandbox/elsewhere"
    Compare-Command $status $other
    # Both defaults exist. Preserve Git's warning and its choice of file.
    [void][IO.Directory]::CreateDirectory("$sandbox/.config/git")
    [IO.File]::WriteAllText("$sandbox/.config/git/ignore", "other`n")
    Compare-Command $status $environment
}

try {
    if (!$bundled) { $env:PATH = "$(Split-Path $Git);$savedPath" }
    Test-ConfigOptions
    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-Reference @('init', '-q', '--object-format=sha256', '-b', 'main')
    [IO.File]::AppendAllText("$repo/.git/config",
        "`n[core]`nautocrlf=false`nfilemode=false`nlongpaths=true`n" +
        "[user]`nname=Test`nemail=test@example.invalid`n[index]`nversion=4`n")

    # 覆盖超过 MAX_PATH 的路径, 以及单独的大小写变化.
    $sub = (1..6 | ForEach-Object { 'long-folder-' + 'x' * 36 }) -join '/'
    [void][IO.Directory]::CreateDirectory("$repo/$sub")
    $long = "$repo/$sub/地图 [01].umap"
    [IO.File]::WriteAllText($long, 'original')
    [IO.File]::WriteAllText("$repo/-Case.txt", "first`r`n")
    [IO.File]::SetLastWriteTimeUtc($long, $time)
    [IO.File]::SetLastWriteTimeUtc("$repo/-Case.txt", $time)
    $null = Invoke-Reference @('add', '--', '-Case.txt', $sub)
    $null = Invoke-Reference @('commit', '-qm', 'base')
    $inspect = Invoke-Program $Exe @('self', 'index', 'inspect', '--json')
    $info = [Text.Encoding]::UTF8.GetString($inspect.Stdout) | ConvertFrom-Json
    if ($info.hash -ne 'sha256' -or $info.version -ne 4) { throw 'Unexpected index format' }
    Compare-Command $staged
    Compare-Command $status
    [IO.File]::SetLastWriteTimeUtc($long, $time.AddMinutes(10))
    Assert-Refresh (Invoke-Reference $staged)
    $null = Invoke-Program $Exe @('self', 'verify', '--full')
    [IO.File]::WriteAllText($long, 'modified')
    Compare-Command $status
    $null = Invoke-Reference @('mv', '--', '-Case.txt', 'temp.txt')
    $null = Invoke-Reference @('mv', '--', 'temp.txt', '-case.txt')
    Compare-Command $status

    # 已在索引中的 CRLF 文本可能影响自动换行判断. 原生 Git 用同一工作区和独立基线复核.
    $null = Invoke-Reference @('config', 'core.autocrlf', 'true')
    [IO.File]::SetLastWriteTimeUtc("$repo/-case.txt", $time.AddMinutes(11))
    Compare-Command $status
    Compare-Command @('status', '-s', '-z', '-uall')
    Compare-Command $staged
    $null = Invoke-Program $Exe @('self', 'verify', '--full')

    # 修改外部 ignore 文件后, 新快照应能看到原来被忽略的文件, 并遵守新排除规则.
    $global = "$sandbox/excludes"
    [IO.File]::WriteAllText($global, "temp-a`n")
    $null = Invoke-Reference @('config', 'core.excludesFile', $global.Replace('\','/'))
    [IO.File]::WriteAllText("$repo/temp-a", '1')
    [IO.File]::WriteAllText("$repo/temp-b", '2')
    Compare-Command $status
    [IO.File]::WriteAllText($global, "temp-b`n")
    [IO.File]::SetLastWriteTimeUtc($global, $time)
    Compare-Command $status

    # clean filter 依赖客户端环境时, 不可用已有进程中的旧值更新 stat.
    [IO.File]::WriteAllText("$repo/.gitattributes", "*.custom filter=local`n")
    $null = Invoke-Reference @('config', 'filter.local.clean', 'cat >/dev/null && printf %s "$TEST_FILTER_VALUE"')
    [IO.File]::WriteAllText("$repo/a.custom", 'raw1')
    [IO.File]::SetLastWriteTimeUtc("$repo/a.custom", $time)
    $one = @{ TEST_FILTER_VALUE='A' }
    $two = @{ TEST_FILTER_VALUE='B' }
    $null = Invoke-Reference @('add', '--', '.gitattributes', 'a.custom') -Environment $one
    Compare-Command $status $one
    [IO.File]::WriteAllText("$repo/a.custom", 'raw2')
    [IO.File]::SetLastWriteTimeUtc("$repo/a.custom", $time.AddMinutes(5))
    Compare-Command $status $two
    # Identical argv and worktree, different clean filter environment.
    Compare-Command $status $one
    Compare-Command $status $two
    Compare-Command @('status', '--porcelain=v2', '-z') $two
    $check = Invoke-Reference $status -Environment $two
    if (![Text.Encoding]::UTF8.GetString($check.Stdout).Contains('1 AM N...')) {
        throw 'Filter change was not reported as an unstaged edit'
    }

    # split index 由 Git 处理. 变更真实共享索引后复核透传字节.
    $null = Invoke-Reference @('update-index', '--split-index')
    Compare-Command $staged $one
    Compare-Command $status $one
    if (!$bundled -and (Get-Stats).running) { throw 'Standalone reads started a daemon' }
    Write-Host 'Format tests passed (SHA-256, v4, long path, case, CRLF, excludes, clean filter, split index).'
} finally {
    try {
        if ([IO.Directory]::Exists("$sandbox/layout/.git")) {
            $null = Invoke-Program $Git @('fsmonitor--daemon', 'stop') "$sandbox/layout" `
                -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit -1
        }
    } finally {
        try { Remove-TestSandbox @($repo, "$sandbox/layout") }
        finally { $env:PATH = $savedPath }
    }
}
