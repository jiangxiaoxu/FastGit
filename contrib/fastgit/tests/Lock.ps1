#requires -Version 7.2
param([string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if (!$Exe -or !$Git) { throw 'Pass -Exe <FastGit>/cmd/git.exe -Git <stock>/cmd/git.exe' }
$launcher = (Get-Item -LiteralPath $Exe).FullName
$Git = (Get-Item -LiteralPath $Git).FullName
$root = Split-Path (Split-Path $launcher)
if (!$launcher.EndsWith('\cmd\git.exe', [StringComparison]::OrdinalIgnoreCase) -or
    ![IO.File]::Exists("$root/ucrt64/bin/fastgit-client.dll") -or $launcher -eq $Git) {
    throw 'Lock tests require the FastGit portable launcher and a separate stock Git.'
}
# The native process owns the wait marker, not the cmd launcher.
$client = "$root/ucrt64/bin/git.exe"
$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
$status = @('status', '--porcelain=v2', '-z')
$wait = @('fastgit', 'lock', 'wait')
$bounded = @{ FASTGIT_LOCK_TIMEOUT_MS = '20000' }
$marker = [byte[]](0, 255, 65, 10, 13, 0, 128)
$backupPattern = 'index.fastgit-stale-*.bak'

function Assert-LockState([string]$State) {
    $out = Invoke-Program $client @('fastgit', 'lock', 'status')
    if ([Text.Encoding]::UTF8.GetString($out.Stdout) -notmatch "^$State\b") {
        throw "Expected $State lock, got $([Text.Encoding]::UTF8.GetString($out.Stdout))"
    }
}

function Assert-Timeout([string[]]$Command, [int]$Milliseconds) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $result = Invoke-Program $client $Command -ExpectedExit 75 -Environment @{ FASTGIT_LOCK_TIMEOUT_MS = "$Milliseconds" }
    if ($timer.ElapsedMilliseconds -lt $Milliseconds -or $result.Stdout.Length -ne 0 -or
        [Text.Encoding]::UTF8.GetString($result.Stderr) -cnotmatch
        '^fastgit: timed out waiting for .+index\.lock after \d+ ms\. No index changes were made\.\r?\n$') {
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
        $originalTime = [IO.File]::GetLastWriteTimeUtc($index)
        $before = Get-Stats
        $run = Invoke-Program $client $Command -Environment $bounded -OnStarted {
            param($pending)
            Wait-IndexClient $pending -Observed:$Replace
            if ($Replace) {
                # 在稳定观察期内用一个仍有人写入的新文件替换同名, 同长, 同内容的候选.
                [IO.File]::Move($path, $lock, $true)
            }
            Assert-LockState occupied
            if ($Command[0] -eq 'update-index') {
                # Git must finish even ordinary status while the explicit writer waits.
                $short = @{ FASTGIT_LOCK_TIMEOUT_MS = '350' }
                foreach ($query in $status, (@('--no-optional-locks') + $status), @('ls-files', '--stage', '-z')) {
                    $actual = Invoke-Program $client $query -Environment $short -TimeoutMs 5000
                    Assert-ProgramEqual $actual (Invoke-Program $Git $query) "locked $query"
                }
                $short['GIT_OPTIONAL_LOCKS'] = '0'
                $actual = Invoke-Program $client $status -Environment $short -TimeoutMs 5000
                Assert-ProgramEqual $actual (Invoke-Program $Git $status -Environment $short) 'GIT_OPTIONAL_LOCKS=0'
                Assert-Timeout @('add', '--', 'tracked.txt') 450
            }
            if ($pending.WaitForExit(1300)) { throw "$Command did not wait for the writer to release index.lock" }
            Assert-LockState occupied
            Assert-FileBytes $index $original
            if ([IO.File]::GetLastWriteTimeUtc($index) -ne $originalTime -or
                (Get-Stats).writerChecks -ne $before.writerChecks) {
                throw "Index write or premature writer check while waiting for $Command"
            }
            $writer.Dispose()
            Assert-FileBytes $lock $marker
            [IO.File]::Delete($lock)
        }
    } finally {
        $writer.Dispose()
    }
    $after = Get-Stats
    if ($run.Stdout.Length -or $run.Stderr.Length -or !$before.watching -or
        $after.pid -ne $before.pid -or $after.writerChecks -ne ($before.writerChecks + 1)) {
        throw "Expected one silent writer check after releasing $Command"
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
$second = "$sandbox/other"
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
    $readOnly = @('--no-optional-locks') + $status
    Assert-ProgramEqual (Invoke-Program $client $readOnly) (Invoke-Program $Git $readOnly) 'initial status'
    Assert-LockState absent
    [void][IO.Directory]::CreateDirectory($second)
    $null = Invoke-Program $git @('init', '-q', '-b', 'main') $second
    [IO.File]::WriteAllBytes($lock, $marker)
    try {
        [IO.File]::WriteAllText("$second/other.txt", 'other')
        $quick = @{ FASTGIT_LOCK_TIMEOUT_MS = '250' }
        $null = Invoke-Program $launcher @('--no-pager', '-C', $second, 'add', '--', 'other.txt') -Environment $quick
        $null = Invoke-Program $Git @('ls-files', '--error-unmatch', '--', 'other.txt') $second
        $null = Invoke-Program $launcher @('--no-pager', '--no-optional-locks', 'status', '--porcelain') -Environment $quick
        Assert-FileBytes $lock $marker
    } finally { [IO.File]::Delete($lock) }
    $ready = Invoke-Program $client $wait
    if ([Text.Encoding]::UTF8.GetString($ready.Stdout).Trim() -ne 'ready') { throw 'Expected ready' }

    foreach ($command in @('update-index', '--refresh'), $status) {
        $time = $time.AddMinutes(1)
        [IO.File]::SetLastWriteTimeUtc("$repo/tracked.txt", $time.UtcDateTime)
        if ($command[0] -eq 'update-index') {
            Invoke-AfterRelease $command
        } else {
            Assert-ProgramEqual (Invoke-Program $client $status) (Invoke-Program $Git $readOnly) 'unlocked status'
        }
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

    # Optional writes must leave even an abandoned lock for an explicit writer.
    $original = [IO.File]::ReadAllBytes($index)
    $actual = Invoke-Program $client $status -TimeoutMs 5000
    Assert-ProgramEqual $actual (Invoke-Program $Git $status) 'unclaimed lock during status'
    Assert-FileBytes $index $original
    Assert-FileBytes $lock $marker
    if ([IO.Directory]::GetFiles($gitDir, $backupPattern).Length) { throw 'Status recovered an abandoned lock' }

    # 同一锁已无人占用. 自动恢复后透传 add, 备份须保留原始二进制内容.
    [IO.File]::WriteAllText("$repo/added.txt", 'after recovery')
    $null = Invoke-Program $client @('add', '--', 'added.txt') -Environment $bounded
    $blob = Invoke-Program $git @('cat-file', 'blob', ':added.txt')
    if ([Text.Encoding]::UTF8.GetString($blob.Stdout) -cne 'after recovery') { throw 'add did not resume' }
    Assert-LockState absent
    $backups = [IO.Directory]::GetFiles($gitDir, $backupPattern)
    if ($backups.Length -ne 1) { throw 'Expected exactly one stale lock backup' }
    Assert-FileBytes $backups[0] $marker

    [IO.File]::WriteAllBytes($lock, [byte[]]@())
    $result = Invoke-Program $client $wait -Environment $bounded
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
    Remove-TestSandbox @($repo, $second)
}
