#requires -Version 7.2
param([string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if (!$Exe) {
    $Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe"
}
$client = $Exe = (Get-Item -LiteralPath $Exe).FullName
if ([IO.Path]::GetFileName($client) -eq 'git.exe') {
    $root = Split-Path (Split-Path $client)
    $Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
    if (!$Git) { $Git = $client }
}
if (!$Git) {
    $Git = (Get-Command git.exe -CommandType Application |
        Select-Object -First 1).Source
}
$Git = (Get-Item -LiteralPath $Git).FullName
$stamp = [DateTimeOffset]::FromUnixTimeSeconds(1600000000).UtcDateTime
$status = @('status', '--porcelain=v2', '-z', '-uall')
$read = @('--no-optional-locks') + $status
$disk = @('-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false',
    '-c', 'core.fscache=false') + $read
$stage = @('ls-files', '--stage', '-z')

function Invoke-Native([string[]]$Arguments) {
    Invoke-Program $Git $Arguments -Environment @{ FASTGIT_BYPASS = '1' }
}

function Read-Status($Expected) {
    $bytes = [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $actual = Invoke-Program $client $read
    Assert-ProgramEqual $actual $Expected 'read-only status'
    if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
        $bytes -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))) {
        throw 'A read-only status changed the index'
    }
    $stats = Get-Stats
    if ($stats.overflows) {
        if ($stats.lastGap -notin 'USN missing parent', 'USN time limit',
            'USN parent limit', 'USN parent open failed: 5',
            'USN parent open failed: 87') {
            throw "Unexpected monitoring gap: $($stats.lastGap)"
        }
        $gap = [InvalidOperationException]::new("Monitoring gap: $($stats.lastGap)")
        $gap.Data['RenewalGap'] = $true
        throw $gap
    }
    if (!$stats.running -or !$stats.watching -or
        (!$stats.journal -and $stats.renewalBlocker -cne 'watch-only')) {
        throw 'No active watch or missing watch-only expiry'
    }
    $stats
}

function Test-Refresh([string]$Index) {
    [IO.File]::SetLastWriteTimeUtc("$repo/file", $stamp)
    $null = Invoke-Native @('update-index', '--refresh')
    $staged = Invoke-Native $stage
    $expected = Invoke-Native $disk
    $before = Read-Status $expected
    if ($before.journal -and $before.renewalBlocker) {
        throw "Baseline cannot renew: $($before.renewalBlocker)"
    }
    $rescan = !$before.journal -and [IO.DriveInfo]::new($repo).DriveFormat -eq 'ReFS'
    if ($rescan) {
        if ($before.observedAt) { throw 'ReFS retained a status without USN' }
        $null = Get-HotReadStats {
            Assert-ProgramEqual (Invoke-Program $client $stage) $staged 'watch-only index'
            Get-Stats
        }
        $before = Get-Stats
    }

    # Neither an editor's private files nor the main worktree's
    # commit message affect this status, even in a linked worktree.
    $editor = "$([IO.Path]::GetDirectoryName($Index))/tools/editor"
    [void][IO.Directory]::CreateDirectory($editor)
    [IO.File]::WriteAllText("$editor/state", 'initial')
    [IO.File]::WriteAllText("$main/.git/COMMIT_EDITMSG", 'draft')
    if ($rescan) {
        $plain = Read-Status $expected
        if ($plain.observedAt -or $plain.pid -ne $before.pid -or
            $plain.baselineStarts -ne $before.baselineStarts -or
            $plain.fullScans -ne $before.fullScans + 1 -or
            $plain.cachedReplies -ne $before.cachedReplies) {
            throw 'Ordinary scratch files disrupted the watch-only index'
        }
        $before = $plain
    }
    # A peer's atomic index replacement touches both the old and new
    # file IDs under the same directory as its private references.
    $null = Invoke-Native @('-C', "$sandbox/peer", 'update-index',
        '--force-remove', '--', 'file')
    $prior = $before
    $before = Read-Status $expected
    # A vanished peer index.lock cannot be checked for hard links
    # without a journal. Only that specific reset can reopen the watch.
    $reopen = $rescan -and $before.lastInvalidation -ceq 'unverified metadata link'
    if ($before.pid -ne $prior.pid -or $before.hits -ne $prior.hits + [int](!$rescan) -or
        $before.misses -ne $prior.misses + [int]$rescan -or
        $before.generation -ne $prior.generation + [int]$reopen -or
        $before.baselineStarts -ne $prior.baselineStarts + [int]$reopen -or
        $before.fullScans -ne $prior.fullScans + [int]$rescan -or
        ($rescan -and $before.observedAt) -or
        ($reopen -and $before.cachedReplies) -or
        $before.forwarded -ne $prior.forwarded -or
        $before.renewalBlocker -cne $prior.renewalBlocker) {
        $stats = @($prior, $before) | ConvertTo-Json -Compress
        throw "Unrelated Git files disrupted status reuse. $stats"
    }

    # Two replacements must advance the expected ID twice. The third
    # must preserve the blocker from a different index.lock owner.
    foreach ($step in 1, 2, 3) {
        if ($step -eq 3) {
            [IO.File]::WriteAllText("$editor/state", 'editing')
            [IO.File]::WriteAllText("$index.lock", 'external')
            [IO.File]::Delete("$index.lock")
            [IO.File]::WriteAllText("$editor/state", 'saved')
            $prior = $before
            $before = Read-Status $expected
            if ($before.pid -ne $prior.pid -or
                $before.baselineStarts -ne $prior.baselineStarts -or
                ($before.journal -and $before.renewalBlocker -cne 'index-lock')) {
                $stats = @($prior, $before) | ConvertTo-Json -Compress
                throw "A foreign index lock should only block renewal. $stats"
            }
        }
        [IO.File]::SetLastWriteTimeUtc("$repo/file", $stamp.AddDays($step))
        $actual = Invoke-Program $client $status
        $expected = Invoke-Native $disk
        Assert-ProgramEqual $actual $expected 'stat refresh'
        Assert-ProgramEqual (Invoke-Native $stage) $staged 'staged objects'
        $after = Read-Status $expected
        if ($after.pid -ne $before.pid -or
            $after.indexWrites -ne $before.indexWrites + 1 -or
            $after.forwarded -ne $before.forwarded -or
            $after.fullScans -ne $before.fullScans + 2 * [int]$rescan -or
            ($rescan -and $after.observedAt) -or
            $after.baselineStarts -ne $before.baselineStarts -or
            $after.renewalBlocker -cne $before.renewalBlocker) {
            $stats = @($before, $after) | ConvertTo-Json -Compress
            throw "Unexpected renewal after refresh $step. $stats"
        }
        $before = $after
    }
    Write-Host "Stat refresh renewal passed ($([IO.Path]::GetFileName($repo)), journal=$($before.journal))."
}

function Test-Repository([bool]$Linked) {
    $sandbox = New-TestSandbox
    $main = $repo = "$sandbox/main"
    try {
        [void][IO.Directory]::CreateDirectory($main)
        $null = Invoke-Native @('init', '-q', '-b', 'main')
        $null = Invoke-Native @('config', 'core.trustctime', 'false')
        $null = Invoke-Native @('config', 'core.fsmonitor', 'false')
        [IO.File]::WriteAllText("$main/file", 'clean')
        [IO.File]::SetLastWriteTimeUtc("$main/file", $stamp)
        $null = Invoke-Native @('add', '--', 'file')
        $null = Invoke-Native @('-c', 'user.name=Test', '-c',
            'user.email=test@example.invalid', 'commit', '-qm', 'initial')
        $null = Invoke-Native @('worktree', 'add', '-q', '--detach',
            "$sandbox/peer", 'HEAD')
        if ($Linked) {
            $null = Invoke-Native @('worktree', 'add', '-q', '--detach',
                "$sandbox/linked", 'HEAD')
            $repo = "$sandbox/linked"
            Test-Refresh "$main/.git/worktrees/linked/index"
        } else {
            Test-Refresh "$main/.git/index"
        }
    } finally {
        Remove-TestSandbox @($repo)
    }
}

# A gap on a busy volume invalidates the entire trial. Use a fresh
# repository for the next attempt and never replay a write.
foreach ($linked in $false, $true) {
    foreach ($attempt in 1, 2, 3) {
        try {
            Test-Repository $linked
            break
        } catch [InvalidOperationException] {
            if ($attempt -eq 3 -or !$_.Exception.Data['RenewalGap']) { throw }
            Write-Host "$($_.Exception.Message). Rechecking on a new repository."
        }
    }
}
