#requires -Version 7.2
param(
    [string]$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$Exe = (Get-Item -LiteralPath $Exe).FullName
$git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
. "$PSScriptRoot/Commands.ps1"
$sandbox = New-TestSandbox
$repo = "$sandbox/主仓库 with spaces"
$linked = "$sandbox/linked worktree"
$readOnly = @('--no-optional-locks', 'status', '--porcelain=v2', '-z', '--untracked-files=all')
$comparisons = 0

function Assert-Parity {
    param(
        [string[]]$Arguments, [string]$Directory = $repo,
        [hashtable]$Environment, [byte[]]$StdinBytes, [switch]$ExpectFailure
    )
    # 写文件后先调用 FastGit, 避免 Git 刷新索引掩盖通知延迟.
    [void]$PSBoundParameters.Remove('ExpectFailure')
    $actual = Invoke-Program $Exe @PSBoundParameters -ExpectedExit -1
    $expected = Invoke-Program $git @PSBoundParameters -ExpectedExit -1
    Assert-ProgramEqual $actual $expected "$Arguments in $Directory"
    if (($expected.ExitCode -ne 0) -ne $ExpectFailure.IsPresent) {
        throw "Unexpected Git exit $($expected.ExitCode) for $Arguments. $([Text.Encoding]::UTF8.GetString($expected.Stderr))"
    }
    $script:comparisons++
}

try {
    [void][IO.Directory]::CreateDirectory("$repo/Script")
    $null = Invoke-Program $git @('init', '-q', '-b', 'main')
    $null = Invoke-Program $git @('config', 'user.name', 'FastGit Test')
    $null = Invoke-Program $git @('config', 'user.email', 'test@example.invalid')
    Assert-Parity @('--version')
    Assert-Parity @('rev-parse', '--sq-quote', '', 'a "b"', 'two words\', '中文')
    Assert-Parity @('status', '--unknown-fastgit-option') -ExpectFailure
    $branchStatus = @('--no-optional-locks', 'status', '--porcelain=v2', '--branch', '-z')
    Assert-Parity $branchStatus

    [IO.File]::WriteAllText("$repo/.gitignore", "*.tmp`n!keep.tmp`nout/`n")
    [IO.File]::WriteAllText("$repo/partial.txt", 'initial')
    [IO.File]::WriteAllText("$repo/tracked.txt", 'base')
    [IO.File]::WriteAllText("$repo/move me.txt", 'rename')
    [IO.File]::WriteAllText("$repo/Script/脚本 [01].as", 'example')
    $binary = [byte[]](0, 255, 10, 13, 10, 128, 0, 26)
    [IO.File]::WriteAllBytes("$repo/raw.bin", $binary)
    $null = Invoke-Program $git @('add', '-A')
    $null = Invoke-Program $git @('commit', '-qm', 'initial')
    Assert-Parity @('cat-file', 'blob', 'HEAD:raw.bin')
    Assert-Parity @('hash-object', '--stdin') -StdinBytes $binary
    Assert-Parity @('-c', 'alias.quick=status --short', 'quick')

    $help = Invoke-Program $Exe @('self', '--help')
    if ([Text.Encoding]::UTF8.GetString($help.Stdout) -notmatch 'verify') { throw 'Missing verify in self help' }
    $null = Invoke-Program $Exe @('self', 'explain', '--', 'branch', 'not-created')
    $null = Invoke-Program $git @('show-ref', '--verify', '--quiet', 'refs/heads/not-created') -ExpectedExit 1
    $null = Invoke-Program $Exe @('self', 'start')
    $before = Get-Stats
    if (!$before.running) { throw 'Daemon did not start' }
    Assert-Parity $readOnly
    Assert-Parity $readOnly
    $after = Get-Stats
    if (!$after.running -or $after.hits -le $before.hits) {
        $samples = @($before, $after) | ConvertTo-Json -Compress
        throw "No status cache hit. $samples"
    }
    Assert-Parity $readOnly -Environment @{ CALLER_REQUEST_ID = 'another call' }
    if ((Get-Stats).hits -le $after.hits) { throw 'Unrelated request ID prevented cache reuse' }

    # 内容相同但时间戳变化, 可写查询有机会刷新 stat. 两种只读形式都必须保留原索引.
    $index = "$repo/.git/index"
    $bytes = [IO.File]::ReadAllBytes($index)
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    [IO.File]::SetLastWriteTimeUtc("$repo/tracked.txt", $mtime.AddMinutes(-5))
    Assert-Parity $readOnly
    Assert-Parity @('status', '--porcelain=v2', '-z', '-uall') -Environment @{ GIT_OPTIONAL_LOCKS = '0' }
    if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
        [Convert]::ToBase64String($bytes) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))) {
        throw 'Read-only status changed the index'
    }

    [IO.File]::WriteAllText("$repo/partial.txt", 'staged')
    $null = Invoke-Program $git @('add', 'partial.txt')
    Assert-Parity $readOnly

    # A tracked file can be absent while its name is a directory.
    # Compare Git's own folding and ignore rules in each mode.
    $bytes = [IO.File]::ReadAllBytes($index)
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $normal = @('--no-optional-locks', 'status', '--porcelain=v2', '-z')
    $others = @('ls-files', '--others', '--exclude-standard', '-z')
    [IO.File]::Delete("$repo/tracked.txt")
    [void][IO.Directory]::CreateDirectory("$repo/tracked.txt")
    [IO.File]::WriteAllText("$repo/tracked.txt/child", 'child')
    [IO.File]::WriteAllText("$repo/tracked.txt/ignored.tmp", 'ignored')
    Assert-Parity $normal
    Assert-Parity $readOnly
    Assert-Parity ($normal + '-uno')
    Assert-Parity $others
    $null = Invoke-Program $Exe @('self', 'verify', '--full')
    $null = Invoke-Program $Exe @('self', 'check', '--', 'tracked.txt')
    $null = Get-HotReadStats { Assert-Parity $readOnly; Get-Stats }

    # Moving the whole directory may not notify its individual children.
    [IO.Directory]::Move("$repo/tracked.txt", "$sandbox/was-directory")
    [IO.File]::WriteAllText("$repo/tracked.txt", 'base')
    Assert-Parity $readOnly
    Assert-Parity $others

    [IO.Directory]::Move("$repo/Script", "$sandbox/was-script")
    [IO.File]::WriteAllText("$repo/Script", 'file')
    Assert-Parity $normal
    Assert-Parity $readOnly
    Assert-Parity ($normal + '-uno')
    Assert-Parity $others
    $null = Invoke-Program $Exe @('self', 'verify', '--full')
    [IO.File]::Delete("$repo/Script")
    [IO.Directory]::Move("$sandbox/was-script", "$repo/Script")
    Assert-Parity $readOnly
    if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
        [Convert]::ToBase64String($bytes) -cne
        [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))) {
        throw 'File/directory status changed the staged index'
    }

    [IO.File]::WriteAllText("$repo/partial.txt", 'unstaged')
    Assert-Parity $readOnly
    $null = Invoke-Program $git @('mv', 'move me.txt', 'Script/改名 文件.as')
    $stage = @('ls-files', '--stage', '-z')
    $staged = (Invoke-Program $git $stage).Stdout
    [IO.File]::Delete("$repo/tracked.txt")
    Assert-Parity $readOnly
    [void][IO.Directory]::CreateDirectory("$sandbox/import/nested")
    [IO.File]::WriteAllText("$sandbox/import/nested/new 🌍.txt", 'new')
    [IO.File]::WriteAllText("$sandbox/import/ignore.tmp", 'ignored')
    [IO.File]::WriteAllText("$sandbox/import/local.log", 'local')
    [IO.File]::WriteAllText("$sandbox/import/keep.tmp", 'visible')
    [IO.Directory]::Move("$sandbox/import", "$repo/Script/batch")
    Assert-Parity $readOnly
    [IO.File]::WriteAllText("$repo/Script/.gitignore", "batch/nested/`n")
    Assert-Parity $readOnly
    [IO.File]::WriteAllText("$repo/.git/info/exclude", "Script/batch/local.log`n")
    Assert-Parity $readOnly
    [IO.File]::Delete("$repo/Script/.gitignore")
    Assert-Parity $readOnly

    Assert-Parity @('status')
    Assert-Parity @('status', '-sb')
    Assert-Parity @('status', '--porcelain=v1', '-z', '-uno')
    Assert-Parity @('status', '--porcelain=v2', '-z', '--branch', '-uall')
    Assert-Parity @('status', '--short', '--ignored=matching', '--no-renames', '-unormal')
    Assert-Parity ($readOnly + @('--renames', '--', 'Script/'))
    $queryStart = Get-Stats
    Assert-Parity ($readOnly + @('--renames', '--', 'Script/'))
    $filesChanged = @('--no-optional-locks', 'diff', '--name-status', '--no-renames', '-z', '--')
    Assert-Parity $filesChanged
    Assert-Parity $filesChanged
    Assert-Parity @('diff', '--cached', '--name-only', '-z', '--')
    Assert-Parity @('diff-index', '--cached', 'HEAD', '--raw', '-z', '--no-renames', '--full-index', '--no-abbrev', '--diff-filter=ADMTU', '--ita-invisible-in-index')
    Assert-Parity @('diff-files', '--name-only', '-z', '--')
    Assert-Parity @('--no-optional-locks', 'diff', '--quiet') -ExpectFailure
    $queryEnd = Get-Stats
    if ($queryEnd.hits -lt $queryStart.hits + 2 -and
        $queryEnd.overflows -gt $queryStart.overflows) {
        # A volume gap must evict both entries. Check reuse again on
        # the replacement baseline, without relaxing output parity.
        $scope = $readOnly + @('--renames', '--', 'Script/')
        Assert-Parity $scope
        Assert-Parity $filesChanged
        $queryStart = Get-Stats
        Assert-Parity $scope
        Assert-Parity $filesChanged
        $queryEnd = Get-Stats
    }
    if ($queryEnd.hits -lt $queryStart.hits + 2) {
        $samples = @($queryStart, $queryEnd) | ConvertTo-Json -Compress
        throw "No cache reuse for scoped status and diff. $samples"
    }
    Assert-Parity @('-C', 'Script', 'status', '--short', '--', '.')
    Assert-Parity @('diff', '--quiet') -ExpectFailure
    Assert-Parity @('ls-files')
    Assert-Parity $stage
    Assert-Parity @('ls-files', '-s', '-t', '--cached', '--', 'Script/')
    Assert-Parity @('ls-files', '-v', '-z', '--full-name') "$repo/Script"
    Assert-Parity @('ls-files', '--others', '--exclude-standard', '-z')
    Assert-Parity @('ls-files', '--error-unmatch', '--', 'missing') -ExpectFailure
    Assert-Parity @('ls-files', '--', ':(icase)*.AS')
    Assert-Parity @('-c', 'core.quotePath=false', 'ls-files')
    Assert-Parity $stage -Environment @{ GIT_INDEX_FILE = "$sandbox/alternate-index" }
    Assert-Parity $readOnly -Environment @{ GIT_INDEX_FILE = "$sandbox/alternate-index" }
    Assert-Parity @('ls-files') -Environment @{
        GIT_CONFIG_COUNT = '1'; GIT_CONFIG_KEY_0 = 'core.quotePath'; GIT_CONFIG_VALUE_0 = 'false'
    }
    $null = Invoke-Program $Exe @('self', 'verify')
    if ([Convert]::ToBase64String($staged) -cne [Convert]::ToBase64String((Invoke-Program $git $stage).Stdout)) {
        throw 'Staged entries changed during status or inspection'
    }

    # 两个 worktree 同时活动, 通过原生 Git 修改索引, refs 和合并状态.
    $null = Invoke-Program $git @('reset', '--hard', '-q', 'HEAD')
    Assert-Parity $readOnly
    Assert-Parity $branchStatus
    $null = Invoke-Program $git @('switch', '-q', '-c', 'other')
    Assert-Parity $branchStatus
    $null = Invoke-Program $git @('switch', '-q', 'main')
    Assert-Parity $branchStatus
    $null = Invoke-Program $git @('worktree', 'add', '-q', '-b', 'side', $linked, 'HEAD')
    Assert-Parity $readOnly $linked
    [IO.File]::WriteAllText("$linked/tracked.txt", 'side')
    Assert-Parity $readOnly $linked
    Assert-Parity $readOnly
    $null = Invoke-Program $git @('commit', '-qam', 'side') $linked
    Assert-Parity @('status', '--porcelain=v2', '--branch', '-z') $linked
    [IO.File]::WriteAllText("$repo/tracked.txt", 'main')
    $null = Invoke-Program $git @('commit', '-qam', 'main')
    $null = Invoke-Program $git @('merge', '--no-edit', 'side') -ExpectedExit 1
    Assert-Parity $readOnly
    Assert-Parity @('status', '--short', '--branch')
    Assert-Parity @('ls-files', '-u', '-z')
    Assert-Parity $stage
    Assert-Parity $readOnly $linked
    $null = Invoke-Program $Exe @('self', 'stop')
    if ((Get-Stats).running) { throw 'Daemon still running after self stop' }
    $side = Get-Stats $linked
    if (!$side.running) { throw 'Linked worktree daemon unavailable' }

    # A move should release the watcher even without another request.
    $process = Get-Process -Id $side.pid
    try {
        $move = 'worktree', 'move', $linked, "$sandbox/relocated"
        $null = Invoke-Program $git $move
        if (!$process.WaitForExit(10000)) {
            throw 'Moved worktree daemon did not retire'
        }
        Assert-Parity @('-C', $linked, 'status') -ExpectFailure
        $check = '-C', $linked, 'self', 'status', '--json'
        $result = Invoke-Program $Exe $check
        $json = [Text.Encoding]::UTF8.GetString($result.Stdout)
        if (($json | ConvertFrom-Json).running) {
            throw 'Passive status revived a moved worktree'
        }
    } finally {
        $process.Dispose()
        $null = Invoke-Program $Exe @('-C', $linked, 'self', 'stop')
    }
    Write-Host "Integration passed. $comparisons Git comparisons."
} finally {
    Remove-TestSandbox @($linked, $repo)
}
