#requires -Version 7.2
param([string] $Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe")
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Exe = (Get-Item -LiteralPath $Exe).FullName
$git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$sandbox = New-TestSandbox
$repo = "$sandbox/formats"
$status = @('--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall')
$staged = @('ls-files', '--stage', '-z')
$time = [DateTime]::UtcNow.AddHours(-4)

function Compare-Command([string[]] $Command, [hashtable] $Variables = @{}) {
    $actual = Invoke-Program $Exe $Command -Environment $Variables -ExpectedExit -1
    $expected = Invoke-Program $git $Command -Environment $Variables
    Assert-ProgramEqual $actual $expected "$Command"
}

function Assert-LayoutStatus([bool]$Dirty) {
    $disk = @('-c', 'core.fsmonitor=false') + $status
    $expected = Invoke-Program $git $disk -Environment $client
    if (($expected.Stdout.Length -ne 0) -ne $Dirty) {
        throw "Unexpected reference status for dirty=$Dirty"
    }
    $hot = Get-HotReadStats {
        $actual = Invoke-Program $Exe $status -Environment $client
        Assert-ProgramEqual $actual $expected "layout dirty=$Dirty"
        Get-Stats
    }
    if ($hot.forwarded) { throw 'Config caused a status passthrough' }
    $hot
}

function Test-ConfigOptions {
    $repo = "$sandbox/layout"
    $client = @{ TEST_LAYOUT_CLIENT = 'another session' }
    $file = "$repo/sample.txt"
    $include = "$sandbox/layout options"
    $options = "[core]`n autocrlf = InPuT`n fsmonitor"
    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-Program $git @('init', '-q', '-b', 'main')
    $null = Invoke-Program $git @('config', 'core.filemode', 'false')
    $null = Invoke-Program $git @('config', 'core.autocrlf', 'false')
    $null = Invoke-Program $git @('config', 'include.path', '~/layout options')

    # Stage LF, keep CRLF on disk. A raw content check would report dirty.
    [IO.File]::WriteAllText($file, "first`r`n")
    [IO.File]::SetLastWriteTimeUtc($file, $time)
    $null = Invoke-Program $git @(
        '-c', 'core.autocrlf=input', 'add', '--', 'sample.txt'
    )
    $null = Invoke-Program $git @(
        '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
        'commit', '-qm', 'base'
    )
    [IO.File]::SetLastWriteTimeUtc($file, $time.AddMinutes(1))
    $null = Invoke-Program $Exe @('self', 'start')
    $null = Assert-LayoutStatus $true
    [IO.File]::WriteAllText($include, "$options = oFf`n")
    $before = Assert-LayoutStatus $false
    [IO.File]::WriteAllText($file, "other`r`n")
    [IO.File]::SetLastWriteTimeUtc($file, $time.AddMinutes(2))
    $edited = Assert-LayoutStatus $true
    [IO.File]::WriteAllText($file, "first`r`n")
    [IO.File]::SetLastWriteTimeUtc($file, $time.AddMinutes(3))
    $clean = Assert-LayoutStatus $false
    if ($edited.incrementalScans -le $before.incrementalScans -or
        $clean.incrementalScans -le $edited.incrementalScans -or
        $clean.fullScans -ne $before.fullScans -or
        $clean.pid -ne $before.pid) {
        throw 'Expected incremental checks with core.autocrlf=input'
    }
    [IO.File]::WriteAllText($include, "[core]`n autocrlf = false`n")
    $null = Assert-LayoutStatus $true
    [IO.File]::WriteAllText($include, "$options = yEs`n")
    $null = Assert-LayoutStatus $false
    [IO.File]::Delete($include)
    $before = Assert-LayoutStatus $true

    # A bare key is true, an explicit empty value is false.
    $stamp = $time.AddMinutes(4)
    foreach ($alias in '= On', '= oFf', '= yEs', '= No', '= 0', '= 1',
        '', '=') {
        [IO.File]::WriteAllText($include, "$options$alias`n")
        [IO.File]::SetLastWriteTimeUtc($include, $stamp)
        [IO.File]::SetLastWriteTimeUtc($file, $stamp)
        $null = Invoke-Program $Exe @('update-index', '--refresh') `
            -Environment $client
        $after = Get-Stats
        if ($after.pid -ne $before.pid -or $after.forwarded -or
            $after.indexWrites -ne ($before.indexWrites + 1)) {
            $stats = @($before, $after) | ConvertTo-Json -Compress
            throw "Expected a FastGit stat update for fsmonitor$alias. $stats"
        }
        $before = $after
        $stamp = $stamp.AddMinutes(1)
    }

    # An empty XDG_CONFIG_HOME lets each Windows default appear after a hit.
    [IO.File]::Delete($include)
    [IO.File]::SetLastWriteTimeUtc($file, $stamp)
    $client = @{ APPDATA = "$sandbox/roaming"; XDG_CONFIG_HOME = ''; GIT_ATTR_NOSYSTEM = '1' }
    $rules = "$sandbox/roaming/Git"
    [void][IO.Directory]::CreateDirectory($rules)
    $null = Invoke-Program $git @('config', 'core.excludesFile',
        ':(optional)~/optional-ignore') -Environment $client
    $null = Invoke-Program $Exe @('self', 'restart') -Environment $client
    $null = Assert-LayoutStatus $true
    [IO.File]::WriteAllText("$rules/attributes", "*.txt text`n")
    $null = Assert-LayoutStatus $false
    [IO.File]::WriteAllText("$repo/loose", 'contents')
    $null = Assert-LayoutStatus $true
    [IO.File]::WriteAllText("$rules/ignore", "loose`n")
    $null = Assert-LayoutStatus $false
    [IO.File]::WriteAllText("$sandbox/optional-ignore", "other`n")
    $null = Assert-LayoutStatus $true
    [IO.File]::Delete("$sandbox/optional-ignore")
    $null = Assert-LayoutStatus $false

    $other = $client.Clone()
    $other.APPDATA = "$sandbox/elsewhere"
    Compare-Command $status $other
    # Both defaults exist. Preserve Git's warning and its choice of file.
    [void][IO.Directory]::CreateDirectory("$sandbox/.config/git")
    [IO.File]::WriteAllText("$sandbox/.config/git/ignore", "other`n")
    Compare-Command $status $client
}

try {
    Test-ConfigOptions
    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-Program $git @('init', '-q', '--object-format=sha256', '-b', 'main')
    foreach ($pair in @{
        'core.autocrlf'='false'; 'core.filemode'='false'; 'core.longpaths'='true'
        'user.name'='Test'; 'user.email'='test@example.invalid'; 'index.version'='4'
    }.GetEnumerator()) {
        $null = Invoke-Program $git @('config', $pair.Key, $pair.Value)
    }

    # 覆盖超过 MAX_PATH 的路径, 以及单独的大小写变化.
    $sub = (1..6 | ForEach-Object { 'long-folder-' + 'x' * 36 }) -join '/'
    [void][IO.Directory]::CreateDirectory("$repo/$sub")
    $long = "$repo/$sub/地图 [01].umap"
    [IO.File]::WriteAllText($long, 'original')
    [IO.File]::WriteAllText("$repo/-Case.txt", "first`r`n")
    [IO.File]::SetLastWriteTimeUtc($long, $time)
    [IO.File]::SetLastWriteTimeUtc("$repo/-Case.txt", $time)
    $null = Invoke-Program $git @('add', '-A')
    $null = Invoke-Program $git @('commit', '-qm', 'base')
    $inspect = Invoke-Program $Exe @('self', 'index', 'inspect', '--json')
    $info = [Text.Encoding]::UTF8.GetString($inspect.Stdout) | ConvertFrom-Json
    if ($info.hash -ne 'sha256' -or $info.version -ne 4) { throw 'Unexpected index format' }
    Compare-Command $staged
    Compare-Command $status
    [IO.File]::SetLastWriteTimeUtc($long, $time.AddMinutes(10))
    $null = Invoke-Program $Exe @('update-index', '--refresh')
    if ((Get-Stats).indexWrites -ne 1) { throw 'SHA-256 index was not refreshed by FastGit' }
    $null = Invoke-Program $Exe @('self', 'verify', '--full')
    [IO.File]::WriteAllText($long, 'modified')
    Compare-Command $status
    $null = Invoke-Program $git @('mv', '--', '-Case.txt', 'temp.txt')
    $null = Invoke-Program $git @('mv', '--', 'temp.txt', '-case.txt')
    Compare-Command $status

    # 已在索引中的 CRLF 文本可能影响自动换行判断. 原生 Git 用同一工作区和独立基线复核.
    $null = Invoke-Program $git @('config', 'core.autocrlf', 'true')
    [IO.File]::SetLastWriteTimeUtc("$repo/-case.txt", $time.AddMinutes(11))
    Compare-Command $status
    Compare-Command @('status', '-s', '-z', '-uall')
    Compare-Command $staged
    $null = Invoke-Program $Exe @('self', 'verify', '--full')

    # 修改外部 ignore 文件后, 新快照应能看到原来被忽略的文件, 并遵守新排除规则.
    $global = "$sandbox/excludes"
    [IO.File]::WriteAllText($global, "temp-a`n")
    $null = Invoke-Program $git @('config', 'core.excludesFile', $global.Replace('\','/'))
    [IO.File]::WriteAllText("$repo/temp-a", '1')
    [IO.File]::WriteAllText("$repo/temp-b", '2')
    Compare-Command $status
    [IO.File]::WriteAllText($global, "temp-b`n")
    [IO.File]::SetLastWriteTimeUtc($global, $time)
    Compare-Command $status

    # clean filter 依赖客户端环境时, 不可用已有进程中的旧值更新 stat.
    [IO.File]::WriteAllText("$repo/.gitattributes", "*.custom filter=local`n")
    $null = Invoke-Program $git @('config', 'filter.local.clean', 'cat >/dev/null && printf %s "$TEST_FILTER_VALUE"')
    [IO.File]::WriteAllText("$repo/a.custom", 'raw1')
    [IO.File]::SetLastWriteTimeUtc("$repo/a.custom", $time)
    $one = @{ TEST_FILTER_VALUE='A' }
    $two = @{ TEST_FILTER_VALUE='B' }
    $null = Invoke-Program $git @('add', '--', '.gitattributes', 'a.custom') -Environment $one
    $null = Invoke-Program $Exe @('self', 'restart') -Environment $one
    Compare-Command $status $one
    [IO.File]::WriteAllText("$repo/a.custom", 'raw2')
    [IO.File]::SetLastWriteTimeUtc("$repo/a.custom", $time.AddMinutes(5))
    Compare-Command $status $two
    Compare-Command @('status', '--porcelain=v2', '-z') $two
    $check = Invoke-Program $git $status -Environment $two
    if (![Text.Encoding]::UTF8.GetString($check.Stdout).Contains('1 AM N...')) {
        throw 'Filter change was not reported as an unstaged edit'
    }

    # split index 由 Git 处理. 变更真实共享索引后复核透传字节.
    $null = Invoke-Program $git @('update-index', '--split-index')
    Compare-Command $staged $one
    Compare-Command $status $one
    Write-Host 'Format tests passed (SHA-256, v4, long path, case, CRLF, excludes, clean filter, split index).'
} finally {
    Remove-TestSandbox @($repo, "$sandbox/layout")
}
