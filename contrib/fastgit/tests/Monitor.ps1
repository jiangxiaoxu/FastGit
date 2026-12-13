#requires -Version 7.2
param([string]$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe")

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Exe = (Get-Item -LiteralPath $Exe).FullName
$git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$sandbox = New-TestSandbox
$repo = "$sandbox/monitor"
$status = @('status', '--porcelain=v2', '-z', '--untracked-files=all')
$readOnly = @('--no-optional-locks') + $status
$scan = @('--no-optional-locks', '-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false', '-c', 'core.fscache=false')

try {
    [void][IO.Directory]::CreateDirectory("$repo/Content")
    $null = Invoke-Program $git @('init', '-q', '-b', 'main')
    [IO.File]::WriteAllText("$repo/Content/changed.uasset", 'before')
    [IO.File]::WriteAllText("$repo/Content/deleted.uasset", 'delete')
    $old = [DateTime]::UtcNow.AddMinutes(-10)
    [IO.File]::SetLastWriteTimeUtc("$repo/Content/changed.uasset", $old)
    [IO.File]::SetLastWriteTimeUtc("$repo/Content/deleted.uasset", $old)
    $null = Invoke-Program $git @('add', '-A')
    $null = Invoke-Program $git @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')

    # V2 hook 只回一个以 NUL 结尾的 token, 故意遗漏全部路径.
    $hook = @('#!/bin/sh', '[ "$1" = "2" ] || exit 1', "printf 'frozen\0'", '') -join "`n"
    [void][IO.Directory]::CreateDirectory("$repo/.git/hooks")
    [IO.File]::WriteAllText("$repo/.git/hooks/frozen", $hook)
    $null = Invoke-Program $git @('config', 'core.fsmonitor', '.git/hooks/frozen')
    $null = Invoke-Program $git @('config', 'core.fsmonitorHookVersion', '2')
    $null = Invoke-Program $git @('config', 'core.untrackedCache', 'true')
    $null = Invoke-Program $git @('config', 'core.fscache', 'true')
    # 先在干净树上让 Git 建立并复用 FSMN 与 UNTR.
    $null = Invoke-Program $git @('status', '--short')
    $null = Invoke-Program $git @('status', '--short')
    $null = Invoke-Program $git $status

    [IO.File]::Delete("$repo/Content/deleted.uasset")
    [IO.File]::WriteAllText("$repo/Content/changed.uasset", 'edited')
    [IO.File]::WriteAllText("$repo/Content/new.uasset", 'new')

    # 必须先证明原生 Git 真的漏报. -uall 仍可能列出新增, -unormal 还会复用旧目录缓存.
    $stale = Invoke-Program $git $readOnly
    if ([Text.Encoding]::UTF8.GetString($stale.Stdout) -match 'Content/(changed|deleted)\.uasset') {
        throw 'Frozen FSMonitor did not hide the tracked changes'
    }
    $short = Invoke-Program $git @('--no-optional-locks', 'status', '--short')
    if ($short.Stdout.Length) { throw 'Frozen untracked cache did not reproduce a false clean status' }

    $reference = Invoke-Program $git ($scan + $status)
    $records = [Text.Encoding]::UTF8.GetString($reference.Stdout).Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)
    if ($records.Count -ne 3 -or $records[0] -cnotmatch '^1 \.M .* Content/changed\.uasset$' -or
        $records[1] -cnotmatch '^1 \.D .* Content/deleted\.uasset$' -or $records[2] -cne '? Content/new.uasset') {
        throw "Uncached Git did not report the expected three changes. $records"
    }
    $normal = Invoke-Program $git ($scan + 'status')
    $index = [Convert]::ToBase64String([IO.File]::ReadAllBytes("$repo/.git/index"))
    Assert-ProgramEqual (Invoke-Program $Exe $readOnly) $reference 'read-only status with stale FSMonitor'
    $pathCheck = Invoke-Program $Exe @('self', 'check', '--', 'Content/deleted.uasset') -ExpectedExit 1
    $diagnostic = [Text.Encoding]::UTF8.GetString($pathCheck.Stdout)
    if ($diagnostic -notmatch 'Direct open: missing' -or $diagnostic -notmatch 'Directory listing: missing' -or
        $diagnostic -notmatch 'Uncached Git: .*deleted.uasset') { throw "Unexpected diagnosis: $diagnostic" }
    $verified = Invoke-Program $Exe @('self', 'verify', '--full')
    $report = [Text.Encoding]::UTF8.GetString($verified.Stdout)
    if ($report -notmatch 'Disk only: .*deleted\.uasset' -or $report -notmatch 'Disk only: .*changed\.uasset') {
        throw "Missing FSMonitor discrepancy in verification report: $report"
    }
    if ($index -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes("$repo/.git/index"))) {
        throw 'Read-only monitor checks changed the index'
    }
    Assert-ProgramEqual (Invoke-Program $Exe @('status')) $normal 'plain status with stale FSMonitor'
    Assert-ProgramEqual (Invoke-Program $Exe $status) $reference 'porcelain status with stale FSMonitor'
    Write-Host 'Monitor passed. Reproduced a false clean status and verified all three changes.'
} finally {
    Remove-TestSandbox @($repo)
}
