#requires -Version 7.2
param(
    [string]$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Exe = (Get-Item -LiteralPath $Exe).FullName
$git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$status = @('status', '--porcelain=v2', '-z')
$wait = @('self', 'lock', 'wait')
$bounded = @{ FASTGIT_LOCK_TIMEOUT_MS = '20000' }
$marker = [byte[]](0, 255, 65, 10, 13, 0, 128)
$backupPattern = 'index.fastgit-stale-*.bak'

function Assert-LockState([string]$State) {
    $out = Invoke-Program $Exe @('self', 'lock', 'status')
    if ([Text.Encoding]::UTF8.GetString($out.Stdout) -notmatch "^$State\b") {
        throw "Expected $State lock, got $([Text.Encoding]::UTF8.GetString($out.Stdout))"
    }
}

function Assert-Timeout([string[]]$Command, [int]$Milliseconds) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $result = Invoke-Program $Exe $Command -ExpectedExit 75 -Environment @{ FASTGIT_LOCK_TIMEOUT_MS = "$Milliseconds" }
    if ($timer.ElapsedMilliseconds -lt $Milliseconds -or $result.Stdout.Length -ne 0) {
        throw "Premature timeout or unexpected output for $Command after $($timer.ElapsedMilliseconds) ms"
    }
}

function Assert-FileBytes([string]$Path, [byte[]]$Expected) {
    if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) -cne [Convert]::ToBase64String($Expected)) {
        throw "Unexpected content in $Path"
    }
}

function Invoke-AfterRelease([string[]]$Command, [switch]$Replace) {
    # 明确允许其他进程读取和改名, 仅持有写句柄. 检验是否真的识别了活跃写者.
    $path = if ($Replace) { "$gitDir/replacement" } else { $lock }
    $writer = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write,
        [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
    try {
        $writer.Write($marker, 0, $marker.Length)
        $writer.Flush()
        if ($Replace) { [IO.File]::WriteAllBytes($lock, $marker) }
        $original = [IO.File]::ReadAllBytes($index)
        $null = Invoke-Program $Exe $Command -OnStarted {
            param($pending)
            if ($Replace) {
                # 在稳定观察期内用一个仍有人写入的新文件替换同名, 同长, 同内容的候选.
                if ($pending.WaitForExit(350)) { throw 'Reclaimed the original lock too soon' }
                [IO.File]::Move($path, $lock, $true)
            }
            Assert-LockState occupied
            if ($Command[0] -eq 'status') {
                # 写调用等待时, 并发的只读请求仍应成功, 写请求应按自己的超时退出.
                $short = @{ FASTGIT_LOCK_TIMEOUT_MS = '350' }
                foreach ($query in (@('--no-optional-locks') + $status), @('ls-files', '--stage', '-z')) {
                    $actual = Invoke-Program $Exe $query -Environment $short
                    Assert-ProgramEqual $actual (Invoke-Program $git $query) "locked $query"
                }
                $short['GIT_OPTIONAL_LOCKS'] = '0'
                $actual = Invoke-Program $Exe $status -Environment $short
                Assert-ProgramEqual $actual (Invoke-Program $git $status -Environment $short) 'GIT_OPTIONAL_LOCKS=0'
                Assert-Timeout @('add', '--', 'tracked.txt') 450
            }
            if ($pending.WaitForExit(1300)) { throw "$Command did not wait for the writer to release index.lock" }
            Assert-LockState occupied
            Assert-FileBytes $index $original
            $writer.Dispose()
            Assert-FileBytes $lock $marker
            [IO.File]::Delete($lock)
        }
    } finally {
        $writer.Dispose()
    }
    Assert-LockState absent
}

function Assert-CommitProtected {
    # commit -a 在运行 pre-commit 时已关闭 index.lock 的写句柄, 但还要用它完成提交.
    [void][IO.Directory]::CreateDirectory("$gitDir/hooks")
    $hook = @'
#!/bin/sh
: > .git/hook-active
i=0
while test ! -f .git/hook-release; do
    i=$((i + 1))
    test "$i" -lt 200 || exit 1
    sleep 0.1
done
'@
    [IO.File]::WriteAllText("$gitDir/hooks/pre-commit", $hook.Replace([string][char]13, '') + [char]10)
    [IO.File]::WriteAllText("$repo/tracked.txt", 'from commit')
    $null = Invoke-Program $git @('-c', 'core.lockfilePid=false', 'commit', '-qam', 'held') -OnStarted {
        param($commit)
        try {
            $timer = [Diagnostics.Stopwatch]::StartNew()
            while (![IO.File]::Exists("$gitDir/hook-active")) {
                if ($commit.WaitForExit(50) -or $timer.ElapsedMilliseconds -gt 10000) {
                    throw 'git commit -a did not reach pre-commit'
                }
            }
            Assert-LockState unclaimed
            if ([IO.File]::Exists($owner)) { throw 'Hook fixture unexpectedly has a PID file' }
            $live = [IO.File]::ReadAllBytes($lock)
            Assert-Timeout $wait 4000
            Assert-FileBytes $lock $live
        } finally {
            [IO.File]::WriteAllText("$gitDir/hook-release", '')
        }
    }
    $blob = Invoke-Program $git @('cat-file', 'blob', 'HEAD:tracked.txt')
    if ([Text.Encoding]::UTF8.GetString($blob.Stdout) -cne 'from commit') { throw 'Commit did not finish intact' }
    Assert-LockState absent
}

$sandbox = New-TestSandbox
$repo = "$sandbox/lock test"
$gitDir = "$repo/.git"
$index = "$gitDir/index"
$lock = "$index.lock"
$owner = "$index~pid.lock"
try {
    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-Program $git @('init', '-q', '-b', 'main')
    $null = Invoke-Program $git @('config', 'user.name', 'FastGit Test')
    $null = Invoke-Program $git @('config', 'user.email', 'test@example.invalid')
    $null = Invoke-Program $git @('config', 'core.autocrlf', 'false')
    $time = [DateTimeOffset]::FromUnixTimeSeconds([DateTimeOffset]::UtcNow.AddHours(-1).ToUnixTimeSeconds())
    [IO.File]::WriteAllText("$repo/tracked.txt", 'base')
    [IO.File]::SetLastWriteTimeUtc("$repo/tracked.txt", $time.UtcDateTime)
    $null = Invoke-Program $git @('add', '--', 'tracked.txt')
    $null = Invoke-Program $git @('commit', '-qm', 'base')
    $null = Invoke-Program $Exe @('self', 'start')
    Assert-LockState absent
    $second = "$sandbox/other"
    [void][IO.Directory]::CreateDirectory($second)
    $null = Invoke-Program $git @('init', '-q', '-b', 'main') $second
    [IO.File]::WriteAllBytes($lock, $marker)
    try {
        [IO.File]::WriteAllText("$second/other.txt", 'other')
        $quick = @{ FASTGIT_LOCK_TIMEOUT_MS = '250' }
        $null = Invoke-Program $Exe @('--no-pager', '-C', $second, 'add', '--', 'other.txt') -Environment $quick
        $null = Invoke-Program $Exe @('--no-pager', '--no-optional-locks', 'status', '--porcelain') -Environment $quick
        Assert-FileBytes $lock $marker
    } finally { [IO.File]::Delete($lock) }
    $ready = Invoke-Program $Exe $wait
    if ([Text.Encoding]::UTF8.GetString($ready.Stdout).Trim() -ne 'ready') { throw 'Expected ready' }

    foreach ($command in $status, @('update-index', '--refresh')) {
        $time = $time.AddMinutes(1)
        [IO.File]::SetLastWriteTimeUtc("$repo/tracked.txt", $time.UtcDateTime)
        Invoke-AfterRelease $command
        $debug = Invoke-Program $git @('ls-files', '--debug', '--', 'tracked.txt')
        if ([Text.Encoding]::UTF8.GetString($debug.Stdout) -notmatch "mtime: $($time.ToUnixTimeSeconds()):0\b") {
            throw "$command failed to refresh after release"
        }
    }
    [IO.File]::WriteAllText("$repo/added.txt", 'after replacement')
    Invoke-AfterRelease @('add', '--', 'added.txt') -Replace
    $null = Invoke-Program $git @('ls-files', '--error-unmatch', '--', 'added.txt')
    Assert-CommitProtected

    # 文件长期稳定, 但有有效的 PID, 即使没有写句柄也不能自动回收.
    [IO.File]::WriteAllBytes($lock, $marker)
    [IO.File]::SetLastWriteTimeUtc($lock, $time.UtcDateTime)
    $ownerBytes = [Text.Encoding]::ASCII.GetBytes("pid $PID" + [char]10)
    [IO.File]::WriteAllBytes($owner, $ownerBytes)
    Assert-LockState unclaimed
    Assert-Timeout $wait 2300
    Assert-FileBytes $lock $marker
    Assert-FileBytes $owner $ownerBytes
    if ([IO.Directory]::GetFiles($gitDir, $backupPattern).Length) { throw 'Backed up an active lock' }
    [IO.File]::Delete($owner)

    # 同一锁已无人占用. 自动恢复后透传 add, 备份须保留原始二进制内容.
    [IO.File]::WriteAllText("$repo/added.txt", 'after recovery')
    $null = Invoke-Program $Exe @('add', '--', 'added.txt') -Environment $bounded
    $blob = Invoke-Program $git @('cat-file', 'blob', ':added.txt')
    if ([Text.Encoding]::UTF8.GetString($blob.Stdout) -cne 'after recovery') { throw 'add did not resume' }
    Assert-LockState absent
    $backups = [IO.Directory]::GetFiles($gitDir, $backupPattern)
    if ($backups.Length -ne 1) { throw 'Expected exactly one stale lock backup' }
    Assert-FileBytes $backups[0] $marker

    [IO.File]::WriteAllBytes($lock, [byte[]]@())
    $result = Invoke-Program $Exe $wait -Environment $bounded
    $report = [Text.Encoding]::UTF8.GetString($result.Stdout)
    $new = @([IO.Directory]::GetFiles($gitDir, $backupPattern) | Where-Object { $_ -notin $backups })
    if ($new.Count -ne 1 -or $report -notmatch '^recovered' -or !$report.Contains([IO.Path]::GetFileName($new[0]))) {
        throw "Unexpected recovery report: $report"
    }
    Assert-FileBytes $new[0] ([byte[]]@())
    Assert-FileBytes $backups[0] $marker
    Assert-LockState absent
    Write-Host 'Lock tests passed.'
} finally {
    Remove-TestSandbox @($repo)
}
