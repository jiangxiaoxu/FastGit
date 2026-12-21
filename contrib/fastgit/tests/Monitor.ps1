#requires -Version 7.2
param([string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if (!$Exe -or [IO.Path]::GetFileName($Exe) -ne 'git.exe') {
    throw 'Use -Exe <FastGit>/cmd/git.exe and -Git <stock>/cmd/git.exe'
}
$client = (Get-Item -LiteralPath $Exe).FullName
$Exe = "$(Split-Path (Split-Path $client))/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if (![IO.File]::Exists($Exe)) { throw "Missing bundled daemon at $Exe" }
$Git = if ($Git) { (Get-Item -LiteralPath $Git).FullName } else { $client }
$sandbox = New-TestSandbox
$repo = "$sandbox/monitor"
$trace = "$sandbox/monitor.jsonl".Replace('\', '/')
$utf8 = [Text.Encoding]::UTF8
$status = @('status', '--porcelain=v2', '-z', '--untracked-files=all')
$readOnly = @('--no-optional-locks') + $status
$scan = @('--no-optional-locks', '-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false', '-c', 'core.fscache=false')

function Invoke-Native([string[]]$Command) {
    Invoke-Program $Git $Command -Environment @{ FASTGIT_BYPASS = '1' }
}

function Read-MonitoredStatus([string]$Step, $Expected) {
    [IO.File]::WriteAllText($trace, '')
    $actual = Invoke-Program $client $readOnly -Environment @{ GIT_TRACE2_EVENT = $trace }
    Assert-ProgramEqual $actual $Expected $Step
    $stats = Get-Stats
    if (!$stats.running -or !$stats.watching -or $stats.indexEntries -ne 4) {
        throw "Missing monitored index after $Step. $($stats | ConvertTo-Json -Compress)"
    }
    $stats
}

function Test-ShortDirectory([string]$Repo) {
    # Exercise the ambiguous spelling even on volumes without 8.3 generation.
    [void][IO.Directory]::CreateDirectory("$repo/A/LONGDI~1")
    $null = Invoke-Native @('init', '-q', '-b', 'main')
    foreach ($path in 'A/LONGDI~1/child', 'anchor') {
        [IO.File]::WriteAllText("$repo/$path", 'base')
        [IO.File]::SetLastWriteTimeUtc("$repo/$path", $old)
    }
    $null = Invoke-Native @('add', '--', 'A', 'anchor')
    $query = 'ls-files', '-dz'
    $warm = Get-HotReadStats {
        [IO.File]::WriteAllText($trace, '')
        $actual = Invoke-Program $client $query -Environment @{ GIT_TRACE2_EVENT = $trace }
        Assert-ProgramEqual $actual (Invoke-Native $query) 'short directory spelling'
        Get-Stats
    }
    if ($warm.journal -and ((Get-FastGitTraceValue $trace 'tracked/checked') -ne 1 -or
        (Get-FastGitTraceValue $trace 'tracked/hits') -ne 1)) {
        throw 'Expected only anchor to be reusable beside a possible directory alias'
    }
    [IO.Directory]::Move("$repo/A/LONGDI~1", "$repo/A/renamed")
    $expected = Invoke-Native $query
    Assert-ProgramEqual (Invoke-Program $client $query) $expected 'renamed short directory'
    if ($utf8.GetString($expected.Stdout) -cne "A/LONGDI~1/child`0") {
        throw 'Missing deleted path after moving a short directory'
    }
    $null = Invoke-Program $client @('fastgit', 'stop')
}

function Test-DistributedCloses([string]$Repo, [string[]]$Query) {
    $before = Get-Stats
    if (!$before.journal) { return }

    function Assert-Modified([int]$Count) {
        [IO.File]::WriteAllText($trace, '')
        $actual = Invoke-Program $client $query -Environment @{ GIT_TRACE2_EVENT = $trace }
        Assert-ProgramEqual $actual (Invoke-Native ($scan + $status + '-uno')) "distributed edits ($Count)"
        if ($utf8.GetString($actual.Stdout).Split([char]0).Length -ne $Count + 1 -or
            (Get-FastGitTraceValue $trace 'tracked/checked') -ne $Count -or
            (Get-FastGitTraceValue $trace 'tracked/hits') -ne 1026 - $Count) {
            throw "Expected only $Count modified files to be checked"
        }
    }

    # Drain the two notifications before closing the handles. ReFS can
    # report their CLOSE records with no new notification in the next batch.
    $paths = foreach ($n in 2..132) { "$repo/Assets/Models/Group-$n/edited.uasset" }
    $writers = @()
    try {
        foreach ($path in $paths[0, 1]) {
            $writer = [IO.FileStream]::new($path, 'Open', 'Write', 'ReadWrite,Delete', 1)
            $writers += $writer
            $writer.Position = $writer.Length
            $writer.WriteByte(43)
            $writer.Flush($true)
        }
        Assert-Modified 2
    } finally {
        foreach ($writer in $writers) { $writer.Dispose() }
    }
    # Cross the 128-event shortcut threshold with independent parents.
    foreach ($path in $paths[2..130]) { [IO.File]::WriteAllText($path, 'new data') }
    Assert-Modified 131
    $after = Get-Stats
    if ($after.pid -ne $before.pid -or $after.overflows -ne $before.overflows -or $after.cleanEntries -ne 895) {
        throw "Lost clean siblings after delayed closes. $($after | ConvertTo-Json -Compress)"
    }
    foreach ($path in $paths) {
        [IO.File]::WriteAllText($path, 'base')
        [IO.File]::SetLastWriteTimeUtc($path, $old)
    }
    Write-Host "ReFS delayed closes and 129 edits retained $($after.cleanEntries) clean entries."
}

function Test-DirectoryPrefetch([string]$Repo, [switch]$Shared) {
    $query = @('-c', 'core.fscache=true') + $readOnly
    $index = "$repo/.git/index"
    $initial = [IO.File]::ReadAllBytes($index)
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $extra = "$repo/Assets/Models/Group-1/new.uasset"
    $edited = "$repo/Assets/Models/Group-1/edited.uasset"
    if (!$Shared) {
        # Warm only tracked entries so the first directory read still
        # exercises the independent prefetch path.
        $tracked = $query + '-uno'
        Assert-ProgramEqual (Invoke-Program $client $tracked) (Invoke-Native $tracked) 'tracked-only preload'
    }
    foreach ($step in 'cold', 'partial', 'hot') {
        if ($step -eq 'partial') {
            [IO.File]::WriteAllText($extra, 'new')
            if ($Shared) { [IO.File]::WriteAllText($edited, 'new data') }
        }
        $want = if ($Shared) { Invoke-Native $query } else { Invoke-Native ($scan + $status) }
        [IO.File]::WriteAllText($trace, '')
        $got = Invoke-Program $client $query -Environment @{ GIT_TRACE2_EVENT = $trace }
        Assert-ProgramEqual $got $want "directory prefetch $step"
        if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
            ![Linq.Enumerable]::SequenceEqual($initial, [IO.File]::ReadAllBytes($index))) {
            throw "Index changed during $step directory check"
        }
        # The tracked preload needs a journal before it can lend Git's
        # listings to a directory fill in the same command.
        if ($Shared -and $step -eq 'cold') {
            $journal = (Get-Stats).journal
            $count = Get-FastGitTraceValue $trace 'tracked/fscache'
            $workers = Get-FastGitTraceValue $trace 'tracked/workers'
            $handoff = Get-FastGitTraceValue $trace 'directory/preload_fscache'
            Write-Host "Shared preload. Journal=$journal, workers=$workers, tracked=$count, directory=$handoff."
        }
        if ($Shared -and !$journal) { continue }
        $attempted = Get-FastGitTraceValue $trace 'directory/prefetch_attempted'
        if ($Shared -and $step -eq 'cold') {
            if ($workers -notin 1, 2 -or $count -ne 1026 -or $handoff -ne 1 -or $null -ne $attempted -or
                (Get-FastGitTraceValue $trace 'directory/published') -ne 1) {
                throw "Expected one shared preload. Tracked $count, prefetched $attempted"
            }
            foreach ($kind in 'tracked', 'directory') {
                if ((Get-FastGitTraceValue $trace "$kind/git_us") -le 0 -or
                    (Get-FastGitTraceValue $trace "$kind/fastgit_client_us") -le 0) {
                    throw "Missing $kind traversal or client timing on a shared preload"
                }
            }
        } elseif ($step -eq 'cold') {
            # The leaf with a tracked .gitignore must be read by Git.
            # The parent listing may need more than one buffer.
            $ready = Get-FastGitTraceValue $trace 'directory/prefetched'
            $unused = Get-FastGitTraceValue $trace 'directory/prefetch_unused'
            if ($attempted -ne 514 -or $null -eq $unused -or
                $ready - $unused -lt 512 -or
                (Get-FastGitTraceValue $trace 'directory/published') -ne 1) {
                throw "Incomplete prefetch. Tried $attempted, ready $ready, unused $unused"
            }
        } elseif ($Shared -and ((Get-FastGitTraceValue $trace 'tracked/checked') -ne 1 -or
            (Get-FastGitTraceValue $trace 'tracked/hits') -ne 1025)) {
            throw "Expected only the edited tracked file to be checked during $step"
        } elseif ($null -ne $attempted -or
            ($step -eq 'partial' -and (Get-FastGitTraceValue $trace 'directory/reused') -lt 1) -or
            ($step -eq 'hot' -and (Get-FastGitTraceValue $trace 'directory/hit') -ne 1)) {
            throw "Expected $step directory reuse without prefetch"
        }
    }
    if (!$Shared -and [IO.DriveInfo]::new($repo).DriveFormat -eq 'ReFS') {
        Test-DistributedCloses $repo $tracked
        if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
            ![Linq.Enumerable]::SequenceEqual($initial, [IO.File]::ReadAllBytes($index))) {
            throw 'Distributed closes changed the index'
        }
    }
    if ($Shared) {
        [IO.File]::Delete($extra)
        [IO.File]::WriteAllText($edited, 'base')
        [IO.File]::SetLastWriteTimeUtc($edited, $old)
    } else {
        # Switching modes forces Git to rebuild UNTR even when the
        # daemon already has a (now dirty) view for the requested mode.
        $reference = @{ GIT_INDEX_FILE = "$sandbox/switch.index"; FASTGIT_BYPASS = '1' }
        [IO.File]::Copy($index, $reference.GIT_INDEX_FILE)
        foreach ($mode in 'normal', 'all', 'normal') {
            if ($mode -eq 'all') {
                [IO.File]::Delete($extra)
                [IO.Directory]::SetLastWriteTimeUtc([IO.Path]::GetDirectoryName($extra), $old.AddMinutes(1))
            }
            $switch = '-c', 'core.fscache=true', '-c', 'core.untrackedCache=true',
                '-c', "status.showUntrackedFiles=$mode", 'status', '--porcelain=v2', '-z', "-u$mode"
            $expected = Invoke-Program $Git $switch -Environment $reference
            [IO.File]::WriteAllText($trace, '')
            $actual = Invoke-Program $client $switch -Environment @{ GIT_TRACE2_EVENT = $trace }
            Assert-ProgramEqual $actual $expected "rebuild UNTR for $mode"
            if (![Linq.Enumerable]::SequenceEqual([IO.File]::ReadAllBytes($index),
                    [IO.File]::ReadAllBytes($reference.GIT_INDEX_FILE))) {
                throw "Index differs from stock Git after switching to $mode"
            }
            $attempted = Get-FastGitTraceValue $trace 'directory/prefetch_attempted'
            $ready = Get-FastGitTraceValue $trace 'directory/prefetched'
            $unused = Get-FastGitTraceValue $trace 'directory/prefetch_unused'
            if ($attempted -ne 514 -or $null -eq $unused -or $ready - $unused -lt 512) {
                throw "Unexpected UNTR prefetch for $mode. Tried $attempted, ready $ready, unused $unused"
            }
        }
    }
    $null = Invoke-Program $client @('fastgit', 'stop')
}

function Test-CaseOnlyRename([string]$Repo) {
    # Git's FSCache compares the spelling even when Windows can open either name.
    $query = @('-c', 'core.ignoreCase=false', '-c', 'core.fscache=true',
        '-c', 'core.preloadIndex=true', '-c', 'core.fsmonitor=false',
        '-c', 'core.untrackedCache=true', '-c', 'status.showUntrackedFiles=all') + $readOnly
    $index = "$repo/.git/index"
    $initial = [IO.File]::ReadAllBytes($index)
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $dir = "$repo/Assets/Models/Group-1"
    $original = "$dir/clean.uasset"
    $renamed = "$dir/CLEAN.uasset"
    [IO.File]::Move($original, "$original.tmp")
    try {
        [IO.File]::Move("$original.tmp", $renamed)
        $want = Invoke-Native $query
        foreach ($step in 'cold', 'hot') {
            Assert-ProgramEqual (Invoke-Program $client $query) $want "case-only rename $step"
            if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
                ![Linq.Enumerable]::SequenceEqual($initial, [IO.File]::ReadAllBytes($index))) {
                throw "Index changed during $step case-only rename check"
            }
        }
    } finally {
        if ([IO.File]::Exists($renamed)) { [IO.File]::Move($renamed, "$original.tmp") }
        [IO.File]::Move("$original.tmp", $original)
        $null = Invoke-Program $client @('fastgit', 'stop')
    }
}

function Test-DistributedEdits([string]$Repo, [string]$Hook) {
    $null = [IO.Directory]::CreateDirectory($repo)
    $null = Invoke-Native @('init', '-q', '-b', 'main')
    # One edit per parent, across both the old 512-path and 16 KiB
    # writer boundaries. Every other file should retain its clean bit.
    $folders = foreach ($n in 1..513) {
        $dir = "$repo/Assets/Models/Group-$n"
        $null = [IO.Directory]::CreateDirectory($dir)
        $clean = if ($n -eq 513) { '.gitignore' } else { 'clean.uasset' }
        foreach ($name in 'edited.uasset', $clean) {
            [IO.File]::WriteAllText("$dir/$name", 'base')
            [IO.File]::SetLastWriteTimeUtc("$dir/$name", $old)
        }
        $dir
    }
    $null = Invoke-Native @('add', '--', 'Assets')
    $null = Invoke-Native @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')
    Test-DirectoryPrefetch $repo -Shared
    Test-DirectoryPrefetch $repo
    Test-CaseOnlyRename $repo
    $null = [IO.Directory]::CreateDirectory("$repo/.git/hooks")
    [IO.File]::WriteAllText("$repo/.git/hooks/frozen", $Hook)
    $notify = $Hook + "printf 'Assets/Models/Group-%s/\0' 1 2 3 4`n"
    [IO.File]::WriteAllText("$repo/.git/hooks/notify", $notify)
    $null = Invoke-Native @('config', 'core.fsmonitor', '.git/hooks/frozen')
    $null = Invoke-Native @('config', 'core.fsmonitorHookVersion', '2')
    foreach ($pass in 1, 2) { $null = Invoke-Native @('status', '--short', '-uno') }
    $query = '--no-optional-locks', 'status', '--porcelain=v1', '-z', '-uno'
    $index = "$repo/.git/index"
    $initial = [IO.File]::ReadAllBytes($index)
    $null = Invoke-Program $client $query
    $before = Get-Stats
    if ($before.journal) {
        # Eight skipped entries cost 160 bytes as records, but only
        # 129 bytes as a bitmap over the full 1026-entry index.
        $limited = '-c', 'core.fsmonitor=.git/hooks/notify',
            '--no-optional-locks', 'ls-files', '-cmz', '--', 'Assets/Models/Group-5/'
        $tracing = @{ GIT_TRACE2_EVENT = $trace }
        [IO.File]::WriteAllText($trace, '')
        $actual = Invoke-Program $client $limited -Environment $tracing
        Assert-ProgramEqual $actual (Invoke-Native $limited) 'skipped groups'
        if ($before.cleanEntries -ne 1026 -or
            (Get-Stats).cleanEntries -ne 1018 -or
            (Get-FastGitTraceValue $trace 'tracked/hits') -ne 2 -or
            (Get-FastGitTraceValue $trace 'tracked/checked') -ne 0 -or
            (Get-FastGitTraceValue $trace 'tracked/published') -ne 8 -or
            (Get-FastGitTraceValue $trace 'tracked/revoked_bytes') -ne 129) {
            throw 'Expected a bitmap revoking only the four notified groups'
        }
        [IO.File]::WriteAllText($trace, '')
        $actual = Invoke-Program $client $query -Environment $tracing
        Assert-ProgramEqual $actual (Invoke-Native $query) 'refill groups'
        if ((Get-Stats).cleanEntries -ne 1026 -or
            (Get-FastGitTraceValue $trace 'tracked/hits') -ne 1018 -or
            (Get-FastGitTraceValue $trace 'tracked/checked') -ne 8 -or
            (Get-FastGitTraceValue $trace 'tracked/published') -ne 8 -or
            $null -ne (Get-FastGitTraceValue $trace 'tracked/revoked_bytes')) {
            throw 'Expected to refill only the eight revoked entries'
        }
    }
    foreach ($dir in $folders) { [IO.File]::WriteAllText("$dir/edited.uasset", 'new data') }
    [IO.File]::WriteAllText($trace, '')
    $actual = Invoke-Program $client $query -Environment @{ GIT_TRACE2_EVENT = $trace }
    $expected = Invoke-Native ($scan + $query)
    Assert-ProgramEqual $actual $expected 'edits in 513 directories'
    $after = Get-Stats
    if ((Invoke-Native $query).Stdout.Length -or
        $utf8.GetString($expected.Stdout).Split([char]0).Length -ne 514 -or
        ![Linq.Enumerable]::SequenceEqual($initial, [IO.File]::ReadAllBytes($index))) {
        throw 'Expected 513 hidden edits and an unchanged index'
    }
    if ($before.journal -and ($after.overflows -ne $before.overflows -or
        (Get-FastGitTraceValue $trace 'tracked/checked') -ne 513 -or
        (Get-FastGitTraceValue $trace 'tracked/hits') -ne 513)) {
        throw "Lost clean siblings after distributed writes. $($after | ConvertTo-Json -Compress)"
    }

    $reference = @{ FASTGIT_BYPASS = '1'; GIT_INDEX_FILE = "$sandbox/writer.index" }
    [IO.File]::Copy($index, $reference.GIT_INDEX_FILE)
    $writer = 'add', '-u', '-v'
    $want = Invoke-Program $Git ($scan + $writer) -Environment $reference
    [IO.File]::WriteAllText($trace, '')
    $got = Invoke-Program $client $writer -Environment @{ GIT_TRACE2_EVENT = $trace }
    Assert-ProgramEqual $got $want 'native add with 513 hints'
    $entries = 'ls-files', '--stage', '-z'
    Assert-ProgramEqual (Invoke-Native $entries) (Invoke-Program $Git $entries -Environment $reference) 'staged objects'
    $checks = foreach ($line in [IO.File]::ReadLines($trace)) {
        if ($line.Contains('preload/sum_lstat')) { [int]($line | ConvertFrom-Json).value }
    }
    if ($after.journal -and ($checks | Measure-Object -Maximum).Maximum -ne 513) {
        throw "Unexpected writer preload counts after 513 edits. $checks"
    }
    Write-Host 'Distributed edits preserved clean siblings and staged all 513 changes.'
}

try {
    [void][IO.Directory]::CreateDirectory("$repo/Content")
    [void][IO.Directory]::CreateDirectory("$repo/Other")
    $null = Invoke-Native @('init', '-q', '-b', 'main')
    $old = [DateTime]::UtcNow.AddMinutes(-10)
    foreach ($name in 'Content/changed.uasset', 'Content/deleted.uasset',
        'Content/next.uasset', 'Other/clean.uasset') {
        [IO.File]::WriteAllText("$repo/$name", 'before')
        [IO.File]::SetLastWriteTimeUtc("$repo/$name", $old)
    }
    $null = Invoke-Native @('add', '--', 'Content', 'Other')
    $null = Invoke-Native @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')

    # V2 hook 只回一个以 NUL 结尾的 token, 故意遗漏全部路径.
    $hook = @('#!/bin/sh', '[ "$1" = "2" ] || exit 1', "printf 'frozen\0'", '') -join "`n"
    [void][IO.Directory]::CreateDirectory("$repo/.git/hooks")
    [IO.File]::WriteAllText("$repo/.git/hooks/frozen", $hook)
    [void][IO.Directory]::CreateDirectory("$repo/.git/info")
    [IO.File]::WriteAllText("$repo/.git/info/attributes", "Content/changed.uasset probe -text`n")
    $null = Invoke-Native @('config', 'core.fsmonitor', '.git/hooks/frozen')
    $null = Invoke-Native @('config', 'core.fsmonitorHookVersion', '2')
    $null = Invoke-Native @('config', 'core.untrackedCache', 'true')
    $null = Invoke-Native @('config', 'core.fscache', 'true')
    # 先在干净树上让 Git 建立并复用 FSMN 与 UNTR.
    $null = Invoke-Native @('status', '--short')
    $null = Invoke-Native @('status', '--short')
    $null = Invoke-Native $status

    [IO.File]::Delete("$repo/Content/deleted.uasset")
    [IO.File]::WriteAllText("$repo/Content/changed.uasset", 'edited')
    [IO.File]::WriteAllText("$repo/Content/new.uasset", 'new')

    # 必须先证明原生 Git 真的漏报. -uall 仍可能列出新增, -unormal 还会复用旧目录缓存.
    $stale = Invoke-Native $readOnly
    if ([Text.Encoding]::UTF8.GetString($stale.Stdout) -match 'Content/(changed|deleted)\.uasset') {
        throw 'Frozen FSMonitor did not hide the tracked changes'
    }
    $short = Invoke-Native @('--no-optional-locks', 'status', '--short')
    if ($short.Stdout.Length) { throw 'Frozen untracked cache did not reproduce a false clean status' }

    $reference = Invoke-Native ($scan + $status)
    $records = [Text.Encoding]::UTF8.GetString($reference.Stdout).Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)
    if ($records.Count -ne 3 -or $records[0] -cnotmatch '^1 \.M .* Content/changed\.uasset$' -or
        $records[1] -cnotmatch '^1 \.D .* Content/deleted\.uasset$' -or $records[2] -cne '? Content/new.uasset') {
        throw "Uncached Git did not report the expected three changes. $records"
    }
    $index = [Convert]::ToBase64String([IO.File]::ReadAllBytes("$repo/.git/index"))
    $mtime = [IO.File]::GetLastWriteTimeUtc("$repo/.git/index")
    $cold = Read-MonitoredStatus 'cold read with stale FSMonitor' $reference
    $hot = Read-MonitoredStatus 'hot read with stale FSMonitor' $reference
    if ($hot.pid -ne $cold.pid -or $hot.directoryHits -le $cold.directoryHits -or
        (Get-FastGitTraceValue $trace 'directory/hit') -ne 1 -or
        ($hot.journal -and ($hot.trackedHits -le $cold.trackedHits -or
            (Get-FastGitTraceValue $trace 'tracked/hits') -ne 2 -or
            (Get-FastGitTraceValue $trace 'tracked/checked') -ne 2))) {
        throw "Expected two clean entries and both dirty paths rechecked. $($hot | ConvertTo-Json -Compress)"
    }
    $pathCheck = Invoke-Program $Exe @('self', 'check', '--', 'Content/deleted.uasset') -ExpectedExit 1
    $diagnostic = [Text.Encoding]::UTF8.GetString($pathCheck.Stdout)
    if ($diagnostic -notmatch 'Direct open: missing' -or $diagnostic -notmatch 'Directory listing: missing' -or
        $diagnostic -notmatch 'Uncached Git: .*deleted.uasset') { throw "Unexpected diagnosis: $diagnostic" }
    $verified = Invoke-Program $Exe @('self', 'verify', '--full')
    $report = [Text.Encoding]::UTF8.GetString($verified.Stdout)
    if ($report -notmatch 'Disk only: .*deleted\.uasset' -or $report -notmatch 'Disk only: .*changed\.uasset') {
        throw "Missing FSMonitor discrepancy in verification report: $report"
    }
    # Attribute pathspecs leave matching to Git. A stale FSMN bit must
    # not let diff read the worktree as the old blob as well as the new one.
    foreach ($form in @('--quiet'), @('--name-only', '--exit-code'), @('--exit-code', 'HEAD')) {
        $diff = @('-c', 'core.autocrlf=false', 'diff') + $form + @('--', ':(attr:probe)Content/changed.uasset')
        $want = Invoke-Program $Git ($scan + $diff) -Environment @{ FASTGIT_BYPASS = '1' } -ExpectedExit 1
        $got = Invoke-Program $client (@('--no-optional-locks') + $diff) -ExpectedExit -1
        Assert-ProgramEqual $got $want "stale FSMonitor with $diff"
    }
    # Change a previously certified file without changing its size. The
    # hook still reports no paths, including the new untracked sibling.
    $before = Get-Stats
    [IO.File]::WriteAllText("$repo/Content/next.uasset", 'second')
    [IO.File]::SetLastWriteTimeUtc("$repo/Content/next.uasset", $old.AddMinutes(1))
    [IO.File]::Move("$repo/Content/new.uasset", "$repo/Content/renamed.uasset")
    [IO.File]::WriteAllText($trace, '')
    $actual = Invoke-Program $client $readOnly -Environment @{ GIT_TRACE2_EVENT = $trace }
    $reference = Invoke-Native ($scan + $status)
    Assert-ProgramEqual $actual $reference 'edit after a frozen monitor cache hit'
    $changed = $utf8.GetString($actual.Stdout)
    if ($changed -cnotmatch '1 \.M [^\x00]+ Content/next\.uasset\0' -or
        !$changed.Contains("? Content/renamed.uasset`0") -or $changed.Contains('Content/new.uasset')) {
        throw "Missing second edit or stale name. $changed"
    }
    $after = Get-Stats
    if ($after.pid -ne $before.pid -or $after.directoryRefreshes -le $before.directoryRefreshes -or
        (Get-FastGitTraceValue $trace 'directory/reused') -lt 1 -or
        ($after.journal -and ((Get-FastGitTraceValue $trace 'tracked/hits') -ne 1 -or
            (Get-FastGitTraceValue $trace 'tracked/checked') -ne 3))) {
        throw "Expected only Other/ to stay clean. $($after | ConvertTo-Json -Compress)"
    }
    $settled = Read-MonitoredStatus 'reused after the second edit' $reference
    if ($settled.directoryHits -le $after.directoryHits -or
        (Get-FastGitTraceValue $trace 'directory/hit') -ne 1) {
        throw 'The updated directory view was not published'
    }
    if ($mtime -ne [IO.File]::GetLastWriteTimeUtc("$repo/.git/index") -or
        $index -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes("$repo/.git/index"))) {
        throw 'Read-only monitor checks changed the index'
    }
    $normal = Invoke-Native ($scan + 'status')
    Assert-ProgramEqual (Invoke-Program $client @('status')) $normal 'plain status with stale FSMonitor'
    Assert-ProgramEqual (Invoke-Program $client $status) $reference 'porcelain status with stale FSMonitor'
    Write-Host 'Frozen FSMonitor reproduced a false clean result. Cold, hot and edited status matched disk.'
    $null = Invoke-Program $client @('fastgit', 'stop')
    Test-ShortDirectory "$sandbox/short"
    Test-DistributedEdits "$sandbox/distributed" $hook
} finally {
    Remove-TestSandbox @($repo, "$sandbox/short", "$sandbox/distributed")
}
