#requires -Version 7.2
param([Parameter(Mandatory)][string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$client = (Get-Item -LiteralPath $Exe).FullName
$root = Split-Path (Split-Path $client)
$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if ([IO.Path]::GetFileName($client) -ne 'git.exe' -or ![IO.File]::Exists($Exe)) {
    throw 'Expected -Exe <FastGit>/cmd/git.exe'
}
if (!$Git) { $Git = $client }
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

function Read-IndexView([string[]]$Command, $Expected, [switch]$Write, [switch]$Reuse) {
    $bytes = [IO.File]::ReadAllBytes($index)
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $trace = "$sandbox/refresh.jsonl".Replace('\', '/')
    [IO.File]::WriteAllText($trace, '')
    $actual = Invoke-Program $client $Command -TimeoutMs 5000 -Environment @{
        GIT_TRACE2_EVENT = $trace
        FASTGIT_LOCK_TIMEOUT_MS = '100'
    }
    Assert-ProgramEqual $actual $Expected "index refresh ($Command)"
    $events = Get-Content -LiteralPath $trace | ConvertFrom-Json
    $builtins = @($events | Where-Object event -eq 'cmd_name')
    $writes = @($events | Where-Object event -eq 'data' |
        Where-Object category -eq 'index' | Where-Object key -eq 'write/cache_nr')
    $equal = [Linq.Enumerable]::SequenceEqual($bytes, [IO.File]::ReadAllBytes($index))
    if ($builtins.Count -ne 1 -or $Command -cnotcontains $builtins[0].name -or
        $writes.Count -ne [int]$Write.IsPresent -or ($Write -and [int]$writes[0].value -ne 2) -or
        ($Write -and $equal) -or
        (!$Write -and (!$equal -or $mtime -ne [IO.File]::GetLastWriteTimeUtc($index)))) {
        throw "Expected one native builtin, write=$Write for $Command"
    }
    $stats = Get-Stats -Wait:(!$Reuse)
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
    if (!$stats.running -or !$stats.watching -or $stats.indexEntries -ne 2 -or
        (!$stats.journal -and $stats.cleanEntries) -or
        ($Reuse -and $stats.journal -and [int](Get-FastGitTraceValue $trace 'tracked/hits') -lt 1)) {
        throw "Expected a bound index and reuse of the untouched anchor for $Command"
    }
    $stats
}

function Test-Refresh([string]$Index) {
    foreach ($path in 'file', 'anchor') {
        [IO.File]::SetLastWriteTimeUtc("$repo/$path", $stamp)
    }
    $null = Invoke-Native @('update-index', '--refresh')
    $staged = Invoke-Native $stage
    $expected = Invoke-Native $disk
    $before = Read-IndexView $read $expected
    $names = '--no-optional-locks', 'diff-files', '--name-only', '-z', '--'
    $diff = Read-IndexView $names (Invoke-Native $names) -Reuse
    if ($before.journal -and ($diff.trackedHits -ne $before.trackedHits + 1 -or
        $diff.cleanEntries -ne 2)) {
        throw 'diff-files did not reuse the previous status checks'
    }

    # Neither private editor files nor another worktree's index can
    # replace this worktree's table, even when all use a common Git dir.
    $editor = "$([IO.Path]::GetDirectoryName($Index))/tools/editor"
    [void][IO.Directory]::CreateDirectory($editor)
    [IO.File]::WriteAllText("$editor/state", 'initial')
    [IO.File]::WriteAllText("$main/.git/COMMIT_EDITMSG", 'draft')
    $null = Invoke-Native @('-C', "$sandbox/peer", 'update-index',
        '--force-remove', '--', 'file')
    $prior = $before
    $before = Read-IndexView $read $expected -Reuse
    if ($before.pid -ne $prior.pid -or
        $before.indexTransitions -ne $prior.indexTransitions -or
        $before.baselineStarts -ne $prior.baselineStarts -or
        ($before.journal -and $before.trackedHits -ne $diff.trackedHits + 1)) {
        throw 'Unrelated Git files disrupted the current index or worktree'
    }

    foreach ($step in 1, 2, 3) {
        [IO.File]::SetLastWriteTimeUtc("$repo/file", $stamp.AddDays($step))
        if ($step -eq 3) {
            # A foreign lock must not make an optional status wait,
            # recover a lock or write any part of the stat refresh.
            [IO.File]::WriteAllText("$editor/state", 'editing')
            [IO.File]::WriteAllText("$index.lock", 'external')
            try {
                $blocked = Read-IndexView $status $expected -Reuse
                if ([IO.File]::ReadAllText("$index.lock") -cne 'external' -or
                    $blocked.writerChecks -ne $before.writerChecks -or
                    $blocked.indexTransitions -ne $before.indexTransitions) {
                    throw 'Optional status claimed the foreign lock or replaced the index'
                }
            } finally {
                [IO.File]::Delete("$index.lock")
            }
            [IO.File]::WriteAllText("$editor/state", 'saved')
        }

        # Git refreshes an independent copy first. A successful native
        # write must preserve both blob IDs and every other index byte.
        $reference = "$sandbox/expected.index"
        [IO.File]::Copy($index, $reference, $true)
        $want = Invoke-Program $Git $status -Environment @{
            FASTGIT_BYPASS = '1'
            GIT_INDEX_FILE = $reference
        }
        $null = Read-IndexView $status $want -Write -Reuse
        if (![Linq.Enumerable]::SequenceEqual([IO.File]::ReadAllBytes($index),
            [IO.File]::ReadAllBytes($reference)) -or [IO.File]::Exists("$index.lock")) {
            throw "Git wrote a different index at step $step"
        }
        Assert-ProgramEqual (Invoke-Native $stage) $staged 'staged objects'
        $after = Read-IndexView $read (Invoke-Native $disk) -Reuse
        if ($after.pid -ne $before.pid -or
            $after.indexTransitions -ne $before.indexTransitions + 1 -or
            $after.writerChecks -ne $before.writerChecks -or
            $after.baselineStarts -ne $before.baselineStarts -or
            ($after.journal -and $after.cleanEntries -ne 2)) {
            $stats = @($before, $after) | ConvertTo-Json -Compress
            throw "Unexpected index transition after refresh $step. $stats"
        }
        $before = $after
    }
    Write-Host "Native index refresh passed ($([IO.Path]::GetFileName($repo)), journal=$($before.journal))."
}

function Test-Repository([bool]$Linked) {
    $sandbox = New-TestSandbox
    $main = $repo = "$sandbox/main"
    try {
        [void][IO.Directory]::CreateDirectory($main)
        $null = Invoke-Native @('init', '-q', '-b', 'main')
        $null = Invoke-Native @('config', 'core.trustctime', 'false')
        $null = Invoke-Native @('config', 'core.fsmonitor', 'false')
        $null = Invoke-Native @('config', 'core.untrackedCache', 'false')
        [IO.File]::WriteAllText("$main/file", 'clean')
        [IO.File]::WriteAllText("$main/anchor", 'unchanged')
        [IO.File]::SetLastWriteTimeUtc("$main/file", $stamp)
        [IO.File]::SetLastWriteTimeUtc("$main/anchor", $stamp)
        $null = Invoke-Native @('add', '--', 'file', 'anchor')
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
