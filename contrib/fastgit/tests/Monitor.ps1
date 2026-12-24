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

function Test-MonitorGap([string]$Repo) {
    $dir = "$repo/dir/sub"
    $peer = "$repo/dir/peer"
    $timed = "$repo/dir/stamp"
    $index = "$repo/.git/index"
    $requests = "$repo/.git/queries"
    function Read-GapStatus([string[]]$Query, [string]$Stage) {
        $initial = [IO.File]::ReadAllBytes($index)
        $stamp = [IO.File]::GetLastWriteTimeUtc($index)
        $cached = Invoke-Native (@('--no-optional-locks') + $Query)
        Assert-ListingIndex "cached $Stage read"
        $calls = [IO.File]::ReadAllLines($requests)
        if ($calls.Count -ne 2 -or $calls[0] -cne "${Stage}:before" -or $calls[1] -cnotlike 'read:*' -or
            ($Stage -in 'all','nested','cone','rule-add','rule-gap' -and $calls[1] -cne 'read:after')) {
            throw "Missing monitor gap or subsequent empty reply. $calls"
        }
        $disk = Invoke-Native ($scan + $Query)
        Assert-ListingIndex "uncached $Stage read"
        Assert-ProgramEqual $cached $disk "stock Git after $Stage monitor gap"
        $disk
    }

    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-Native @('init', '-q', '-b', 'main')
    foreach ($parent in $dir, $peer, $timed) {
        [void][IO.Directory]::CreateDirectory($parent)
        [IO.File]::WriteAllText("$parent/tracked", 'base')
        [IO.File]::SetLastWriteTimeUtc("$parent/tracked", $old)
    }
    $null = Invoke-Native @('add', '--', 'dir')
    [IO.File]::AppendAllLines("$repo/.git/config", [string[]]@('[core]', 'fsmonitor = .git/gap',
        'fsmonitorHookVersion = 2', 'untrackedCache = true', 'fscache = true'))
    $hook = @'
#!/bin/sh
test "$1" = 2 || exit 2
printf '%s:%s\n' "${FASTGIT_TEST_GAP:-read}" "$2" >>.git/queries || exit 3
case "$FASTGIT_TEST_GAP" in
  all|nested|rule-gap) printf 'after\0/\0' ;;
  cone) printf 'after\0outside/\0dir/ALIAS/\0dir/Blocked\0wasfile/\0dir/peer/embedded/.git\0dir/stamp/project/.git/HEAD\0cone-marker\0' ;;
  rule-add) printf 'after\0.gitignore\0marker\0' ;;
  normal) exit 1 ;;
  handoff)
    test "$2" = before || exit 4
    printf 'source\0'
    printf 'new' >dir/sub/probe-late || exit 5 ;;
  *) printf 'before\0' ;;
esac
'@
    [IO.File]::WriteAllText("$repo/.git/gap", $hook.Replace("`r", '') + "`n")
    foreach ($mode in 'all', 'normal') {
        # Match the configured display mode so both readers can use the saved UNTR.
        $query = '-c', "status.showUntrackedFiles=$mode", 'status', '--porcelain=v1', '-z'
        $leaf, $name, $shown = if ($mode -eq 'all') {
            $dir, 'probe-old', 'dir/sub/probe-old'
        } else {
            "$dir/fold/deep", 'probe-last', 'dir/sub/fold/'
        }
        [void][IO.Directory]::CreateDirectory($leaf)
        [IO.File]::WriteAllText("$leaf/$name", 'untracked')
        [IO.Directory]::SetLastWriteTimeUtc($leaf, $old)
        $warm = Invoke-Native $query
        if (!$utf8.GetString($warm.Stdout).Contains("?? $shown`0") -or
            ![Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($index)).Contains("$name`0")) {
            throw "Git did not cache $shown in $mode mode"
        }

        # Adding a root file invalidates the root but leaves cached descendants.
        if ($mode -eq 'all') { [IO.File]::Move("$leaf/$name", "$leaf/probe-new") }
        else { [IO.File]::Delete("$leaf/$name") }
        [IO.Directory]::SetLastWriteTimeUtc($leaf, $old.AddMinutes(1))
        [IO.File]::WriteAllText("$repo/other-$mode", 'stage')
        [IO.File]::WriteAllText($requests, '')
        $null = Invoke-Program $client @('add', '--', "other-$mode") -Environment @{ FASTGIT_TEST_GAP = $mode }
        $disk = Read-GapStatus $query $mode
        $records = $utf8.GetString($disk.Stdout)
        if (!$records.Contains("A  other-$mode`0") -or !$records.Contains("?? dir/sub/probe-new`0") -or
            $records.Contains("?? $shown`0")) { throw "Unexpected $mode status after add. $records" }
    }

    # Moving .git affects two decisions below unchanged parents. The receiving
    # directory is empty, with no previously reported name to force a reread.
    $query = '-c','status.showUntrackedFiles=all','status','--porcelain=v1','-z'
    $null = Invoke-Native @('init','-q','--template=','-b','main','dir/sub/fold')
    [IO.File]::WriteAllText("$dir/fold/item", 'item')
    [void][IO.Directory]::CreateDirectory("$peer/embedded")
    $leftTime = [IO.Directory]::GetLastWriteTimeUtc($dir)
    $rightTime = [IO.Directory]::GetLastWriteTimeUtc($peer)
    [IO.Directory]::SetLastWriteTimeUtc($timed, $old)
    $warm = Invoke-Native $query
    $saved = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($index))
    $untracked = $saved.IndexOf('UNTR', [StringComparison]::Ordinal)
    if (!$utf8.GetString($warm.Stdout).Contains("?? dir/sub/fold/`0") -or
        !$saved.Contains("fold/`0") -or !$saved.Contains("embedded`0") -or
        $untracked -lt 0 -or !$saved.Substring($untracked).Contains("stamp`0")) {
        throw 'Expected a nested repository and both empty leaves in UNTR'
    }
    # Keep the parents outside Git's same-second racy window without waiting
    # or changing their native LastWriteTime and ChangeTime.
    [IO.File]::SetLastWriteTimeUtc($index, [IO.File]::GetLastWriteTimeUtc($index).AddSeconds(2))
    [IO.Directory]::Move("$dir/fold/.git", "$peer/embedded/.git")
    if ([IO.Directory]::GetLastWriteTimeUtc($dir) -ne $leftTime -or
        [IO.Directory]::GetLastWriteTimeUtc($peer) -ne $rightTime) {
        throw 'Moving .git changed a parent timestamp'
    }
    # A separate, previously empty UNTR leaf gains a child but keeps the
    # same LastWriteTime and CreationTime as its index record.
    [IO.File]::WriteAllText("$timed/appeared", 'new')
    if ([IO.Directory]::GetLastWriteTimeUtc($timed) -eq $old) { throw 'Expected a directory time change' }
    [IO.Directory]::SetLastWriteTimeUtc($timed, $old)
    if ([IO.Directory]::GetLastWriteTimeUtc($timed) -ne $old) { throw 'Could not restore directory time' }
    [IO.File]::WriteAllText($requests, '')
    $walk = Invoke-Program $client $query -Environment @{ FASTGIT_BYPASS = '1'; FASTGIT_TEST_GAP = 'nested' }
    $disk = Read-GapStatus $query 'nested'
    Assert-ProgramEqual $walk $disk 'nested repository move and restored directory time during monitor gap'
    $records = $utf8.GetString($disk.Stdout)
    if (!$records.Contains("?? dir/sub/fold/item`0") -or !$records.Contains("?? dir/peer/embedded/`0") -or
        $records.Contains("?? dir/sub/fold/`0") -or !$records.Contains("?? dir/stamp/appeared`0")) {
        throw "Unexpected status after nested move and restored time. $records"
    }

    # A tracked rule changes without changing the file size or the times
    # Git compares. First advance the token with an unrelated add, then
    # repeat with a full monitor reset and an actual directory walk.
    $setup = '-c','core.fsmonitor=false','-c','core.untrackedCache=false',
        '-c','user.name=Test','-c','user.email=test@example.invalid'
    [void][IO.Directory]::CreateDirectory("$repo/outside")
    [IO.File]::WriteAllText("$repo/outside/hidden", 'base')
    [IO.File]::WriteAllText("$repo/outside/masked", 'untracked')
    # No tracked path can supply the spelling of this directory. Give
    # it enough siblings to exercise the wide-directory lookup as well.
    foreach ($name in @('alias') + (1..13)) {
        [void][IO.Directory]::CreateDirectory("$repo/dir/$name")
    }
    [IO.File]::WriteAllText("$repo/dir/alias/old-alias", 'untracked')
    [void][IO.Directory]::CreateDirectory("$timed/project")
    [IO.File]::WriteAllText("$timed/project/draft", 'untracked')
    $blocked = "$repo/dir/Blocked"
    [IO.File]::WriteAllText($blocked, 'tracked')
    $replaced = "$repo/WasFile"
    [IO.File]::WriteAllText($replaced, 'tracked')
    [IO.File]::SetLastWriteTimeUtc($replaced, $old)
    [IO.File]::AppendAllLines("$repo/.git/config", [string[]]@('[core]', 'autocrlf = false', 'ignoreCase = true'))
    $rules = "$repo/.gitignore"
    [IO.File]::WriteAllText($rules, "masked`n")
    [IO.File]::SetLastWriteTimeUtc($rules, $old)
    $null = Invoke-Native ($setup + @('add','--','.gitignore','outside/hidden','dir/Blocked','WasFile'))
    [IO.File]::Delete($blocked)
    [void][IO.Directory]::CreateDirectory($blocked)
    [IO.File]::WriteAllText("$blocked/old-child", 'untracked')
    foreach ($stage in 'cone','rule-add','rule-gap') {
        $warm = Invoke-Native $query
        $saved = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($index))
        $untracked = $saved.IndexOf('UNTR', [StringComparison]::Ordinal)
        if ($utf8.GetString($warm.Stdout).Contains("?? outside/masked`0") -or
            $untracked -lt 0 -or !$saved.Substring($untracked).Contains("outside`0")) {
            throw "Expected a cached empty directory under the old rule before $stage"
        }
        [IO.File]::SetLastWriteTimeUtc($index, [DateTime]::UtcNow.AddSeconds(2))
        [IO.File]::WriteAllText($requests, '')
        $options = @{ FASTGIT_BYPASS = '1'; FASTGIT_TEST_GAP = $stage }
        if ($stage -eq 'cone') {
            # The index still describes Blocked as a file. Only nested
            # metadata changed below stamp/project. Keep dir/sub/ intact.
            foreach ($cached in 'old-alias','old-child','draft') {
                if (!$saved.Substring($untracked).Contains("$cached`0")) { throw "Missing cached $cached" }
            }
            # Only a directory notification covers this clean file's deletion.
            if (!$utf8.GetString($warm.Stdout).Contains("A  WasFile`0")) { throw 'Expected clean WasFile' }
            [IO.File]::Delete($replaced)
            [void][IO.Directory]::CreateDirectory($replaced)
            [IO.File]::WriteAllText("$replaced/member", 'new')
            [IO.File]::Move("$repo/dir/alias/old-alias", "$repo/dir/alias/new-alias")
            [IO.File]::Move("$blocked/old-child", "$blocked/new-child")
            [IO.Directory]::Move("$peer/embedded/.git", "$timed/project/.git")
            [IO.File]::WriteAllText("$repo/outside/appeared", 'new')
            [IO.File]::WriteAllText("$repo/cone-marker", 'stage')
            $null = Invoke-Program $client @('add','--','cone-marker') -Environment $options
            $saved = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($index))
            $untracked = $saved.IndexOf('UNTR', [StringComparison]::Ordinal)
            $disk = Read-GapStatus $query $stage
            $records = $utf8.GetString($disk.Stdout)
            if ($untracked -lt 0 -or !$saved.Substring($untracked).Contains("probe-new`0") -or
                !$records.Contains("AD WasFile`0") -or !$records.Contains("?? WasFile/member`0") -or
                !$records.Contains("?? dir/Blocked/new-child`0") -or !$records.Contains("?? dir/stamp/project/`0") -or
                !$records.Contains("?? dir/alias/new-alias`0") -or !$records.Contains("?? outside/appeared`0")) {
                throw 'Expected a refreshed directory and cached siblings after a directory event'
            }
            [IO.File]::Delete("$replaced/member")
            [IO.Directory]::Delete($replaced)
            [IO.File]::WriteAllText($replaced, 'tracked')
            [IO.File]::Delete("$blocked/new-child")
            [IO.Directory]::Delete($blocked)
            [IO.File]::WriteAllText($blocked, 'tracked')
            [IO.File]::Delete("$repo/outside/appeared")
            continue
        }
        [IO.File]::WriteAllText($rules, "unused`n")
        [IO.File]::SetLastWriteTimeUtc($rules, $old)
        if ($stage -eq 'rule-add') {
            [IO.File]::WriteAllText("$repo/marker", 'stage')
            $null = Invoke-Program $client @('add','--','marker') -Environment $options
        } else {
            $walk = Invoke-Program $client $query -Environment $options
        }
        $disk = Read-GapStatus $query $stage
        if (!$utf8.GetString($disk.Stdout).Contains("?? outside/masked`0")) { throw "Missing rule change at $stage" }
        if ($stage -eq 'rule-gap') { Assert-ProgramEqual $walk $disk 'tracked rule with restored time' }
        [IO.File]::WriteAllText($rules, "masked`n")
        [IO.File]::SetLastWriteTimeUtc($rules, $old)
    }
    [IO.File]::Delete("$repo/outside/masked")

    # Expanding a sparse index drops the source token. Checkout of other-all
    # refreshes the result before it inherits UNTR. A conflict in other-normal
    # keeps the result expanded so writing a sparse index cannot remove FSMN.
    $null = Invoke-Native ($setup + @('commit','-qm','base'))
    [IO.File]::WriteAllText("$repo/other-all", 'remote')
    [IO.File]::WriteAllText("$repo/other-normal", 'remote')
    $null = Invoke-Native ($setup + @('commit','-qam','remote'))
    [IO.File]::WriteAllText("$repo/other-all", 'stage')
    [IO.File]::WriteAllText("$repo/other-normal", 'ours')
    $null = Invoke-Native ($setup + @('commit','-qam','ours'))
    $null = Invoke-Native ($setup + @('sparse-checkout','set','--cone','--sparse-index','dir'))
    $null = Invoke-Native $query
    $warm = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($index))
    if (!$warm.Contains('sdir') -or !$warm.Contains('FSMN') -or !$warm.Contains("probe-new`0")) {
        throw 'Missing sparse index, FSMonitor token or cached untracked name before checkout'
    }
    [IO.File]::WriteAllText($requests, '')
    $handoff = 'read-tree','--no-sparse-checkout','--reset','-u','HEAD~2','HEAD','HEAD~1'
    $null = Invoke-Program $client $handoff -Environment @{ FASTGIT_BYPASS = '1'; FASTGIT_TEST_GAP = 'handoff' }
    $saved = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($index))
    if ($saved.Contains('sdir') -or !$saved.Contains('FSMN') -or
        ($saved.Contains("probe-new`0") -and !$saved.Contains("probe-late`0"))) {
        throw 'Expected the expanded result to couple its monitor token with current UNTR records'
    }
    $query = @('-c','index.sparse=false') + $query
    $disk = Read-GapStatus $query 'handoff'
    $records = $utf8.GetString($disk.Stdout)
    if (!$records.Contains("UU other-normal`0") -or !$records.Contains("?? dir/sub/probe-late`0")) {
        throw "Expected a new file between monitor queries and an unmerged result. $records"
    }
}

function Read-MonitoredStatus([string]$Step, $Expected, [switch]$Cold) {
    [IO.File]::WriteAllText($trace, '')
    $actual = Invoke-Program $client $readOnly -Environment @{ GIT_TRACE2_EVENT = $trace }
    Assert-ProgramEqual $actual $Expected $Step
    $stats = Get-Stats -Wait:$Cold
    if ($Cold) { Assert-InitialRebuild $stats $trace }
    if (!$stats.running -or !$stats.watching -or $stats.indexEntries -ne 4) {
        throw "Missing monitored index after $Step. $($stats | ConvertTo-Json -Compress)"
    }
    $stats
}

function Test-ShortDirectory([string]$Repo) {
    # Exercise the ambiguous spelling even on volumes without 8.3 generation.
    [void][IO.Directory]::CreateDirectory("$repo/A/LONGDI~1")
    $null = Invoke-Native @('init', '-q', '-b', 'main')
    foreach ($path in 'A/LONGDI~1/child', 'A/FILE~1.TXT', 'anchor') {
        [IO.File]::WriteAllText("$repo/$path", 'base')
        [IO.File]::SetLastWriteTimeUtc("$repo/$path", $old)
    }
    $null = Invoke-Native @('add', '--', 'A', 'anchor')
    $query = '-c', 'core.fscache=false', 'ls-files', '-dz'
    $warm = Get-HotReadStats {
        [IO.File]::WriteAllText($trace, '')
        $actual = Invoke-Program $client $query -Environment @{ GIT_TRACE2_EVENT = $trace }
        Assert-ProgramEqual $actual (Invoke-Native $query) 'short directory spelling'
        Get-Stats
    }
    if ($warm.journal -and ((Get-FastGitTraceValue $trace 'tracked/checked') -ne 1 -or
        (Get-FastGitTraceValue $trace 'tracked/hits') -ne 2)) {
        throw 'Expected Win32 matches for the leaf and anchor, but no directory alias'
    }
    $listing = '-c', 'core.fscache=true', 'ls-files', '-dz'
    [IO.File]::WriteAllText($trace, '')
    $actual = Invoke-Program $client $listing -Environment @{ GIT_TRACE2_EVENT = $trace }
    Assert-ProgramEqual $actual (Invoke-Native $listing) 'short leaf spelling'
    if ($warm.journal -and ((Get-FastGitTraceValue $trace 'tracked/checked') -ne 2 -or
        (Get-FastGitTraceValue $trace 'tracked/hits') -ne 1)) {
        throw 'A direct Win32 match cannot prove that Git enumerated the short leaf'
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
        $reported = $utf8.GetString($actual.Stdout).Split([char]0).Length - 1
        $checked = Get-FastGitTraceValue $trace 'tracked/checked'
        $hits = Get-FastGitTraceValue $trace 'tracked/hits'
        if ($reported -ne $Count -or $checked -ne $Count -or $hits -ne 1026 - $Count) {
            $detail = [ordered]@{
                reported = $reported; checked = $checked; hits = $hits
                handoff = Get-FastGitTraceValue $trace 'tracked/handoff'
                published = Get-FastGitTraceValue $trace 'tracked/published'
                before = $before | Select-Object pid, generation, baselineStarts, overflows, cleanEntries
                after = Get-Stats
            }
            $log = Invoke-Program $Exe @('self', 'logs', '--json') $repo -ExpectedExit -1
            if (!$log.ExitCode) {
                $detail.lastChange = $utf8.GetString($log.Stdout) | ConvertFrom-Json |
                    Where-Object { $_.kind -in 'gap','invalidate' -and $_.pid -eq $before.pid } |
                    Select-Object -Last 1
            }
            throw "Expected only $Count modified files to be checked. $($detail | ConvertTo-Json -Depth 5 -Compress)"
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

function Test-ListingChanges([string[]]$Listing) {
    Initialize-ListingGate
    $leaf = "$repo/Assets/Models/Group-2"
    foreach ($change in 'outside', 'root', 'inside') {
        $command = $Listing + '-x', "*.$change"
        [IO.File]::WriteAllText($trace, '')
        $result = @{}
        [ListingGate]::Run("$repo/.gitignore", {
            param($reading, $lease)
            $result.actual = Invoke-Program $client $command -Environment @{ GIT_TRACE2_EVENT = $trace } -OnStarted {
                try {
                    if (!$reading.WaitOne(5000)) { throw "No ignore read before the $change edit" }
                    switch ($change) {
                        outside { [IO.File]::AppendAllText("$repo/output.tmp/log", 'new') }
                        root { [IO.Directory]::Move("$repo/output.tmp", "$repo/moved.tmp") }
                        inside {
                            [IO.File]::WriteAllText("$leaf/.gitignore", "hidden`n")
                            [IO.File]::WriteAllText("$leaf/hidden", 'ignored')
                            [IO.File]::WriteAllText("$leaf/visible", 'new')
                        }
                    }
                } finally { $lease.Dispose() }
            }
        })
        Assert-ProgramEqual $result.actual (Invoke-Native $command) "listing after $change edit"
        $scoped = Get-FastGitTraceValue $trace 'directory/listings_scoped_used'
        $reused = Get-FastGitTraceValue $trace 'directory/listings_reused'
        if ((Get-FastGitTraceValue $trace 'directory/listings_available') -lt 511 -or
            (Get-FastGitTraceValue $trace 'directory/listings_scopes') -ne 1 -or
            (Get-FastGitTraceValue $trace 'directory/listings_changed') -ne 1 -or
            $scoped -ne $reused -or ($change -eq 'outside' -and $scoped -lt 511) -or
            ($change -ne 'outside' -and $scoped -ne 0)) {
            throw "Unexpected listings after $change edit. Reused $reused, scoped $scoped"
        }
    }
    foreach ($name in '.gitignore', 'visible', 'hidden') { [IO.File]::Delete("$leaf/$name") }
    # NTFS readers can see different mtimes immediately after these deletions.
    # Give both subsequent UNTR writers the same explicit directory timestamp.
    [IO.Directory]::SetLastWriteTimeUtc($leaf, $old.AddMinutes(2))
}

function Test-DirectoryPrefetch([string]$Repo, [switch]$Shared) {
    $query = @('-c', 'core.fscache=true') + $readOnly
    $index = "$repo/.git/index"
    $initial = [IO.File]::ReadAllBytes($index)
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $extra = "$repo/Assets/Models/Group-1/new.uasset"
    $edited = "$repo/Assets/Models/Group-1/edited.uasset"
    $changes = !$Shared -and [IO.DriveInfo]::new($repo).DriveFormat -eq 'NTFS'
    if ($changes) {
        [IO.File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
        [void][IO.Directory]::CreateDirectory("$repo/output.tmp")
        [IO.File]::WriteAllText("$repo/output.tmp/log", 'base')
    }
    if (!$Shared) {
        # A matching glob does not seed a directory view. The cold
        # command can still prefetch for its own traversal while the
        # service waits to rebuild the tracked entries.
        $tracked = $query + '-uno'
        $matching = $query + '--ignored=matching', '--', ':(glob)**/__fastgit_no_match__'
        [IO.File]::WriteAllText($trace, '')
        $actual = Invoke-Program $client $matching -Environment @{ GIT_TRACE2_EVENT = $trace }
        Assert-ProgramEqual $actual (Invoke-Native $matching) 'matching during rebuild'
        $before = Get-Stats -Wait
        Assert-InitialRebuild $before $trace
        if ($before.journal) {
            $ready = Get-FastGitTraceValue $trace 'directory/prefetched'
            $unused = Get-FastGitTraceValue $trace 'directory/prefetch_unused'
            # ReFS can deliver the preceding Group-1 timestamp change
            # during this cold walk. All predictions share Assets/.
            $changed = Get-FastGitTraceValue $trace 'directory/prefetch_changed'
            if ($null -eq $ready -or $null -eq $unused -or $unused -gt $ready -or
                ($null -eq $changed -and $ready - $unused -lt 512) -or
                ($null -ne $changed -and $changed -ne $unused) -or
                (Get-FastGitTraceValue $trace 'directory/prefetch_candidates') -ne 514 -or
                $null -ne (Get-FastGitTraceValue $trace 'directory/prefetch_watch_error') -or
                (Get-FastGitTraceValue $trace 'directory/prefetch_scopes') -ne 1) {
                throw "Unexpected cold prefetch: ready $ready, unused $unused, changed $changed"
            }
        }
        if ($before.directoryMisses -or $before.directoryPublishes -or $before.directoryViews) {
            throw 'The tracked-only rebuild walked untracked directories'
        }
    }
    foreach ($step in 'cold', 'partial', 'hot') {
        if ($step -eq 'partial') {
            [IO.File]::WriteAllText($extra, 'new')
            if ($Shared) { [IO.File]::WriteAllText($edited, 'new data') }
        }
        $want = if ($Shared) { Invoke-Native $query } else { Invoke-Native ($scan + $status) }
        $sharedCold = $Shared -and $step -eq 'cold'
        $events = if ($sharedCold) { "$sandbox/shared.jsonl" } else { $trace }
        [IO.File]::WriteAllText($events, '')
        $got = Invoke-Program $client $query -Environment @{ GIT_TRACE2_EVENT = $events }
        Assert-ProgramEqual $got $want "directory prefetch $step"
        if ($sharedCold) {
            $before = Get-Stats -Wait
            Assert-InitialRebuild $before $events
            $sharedTrace = $events
        }
        if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
            ![Linq.Enumerable]::SequenceEqual($initial, [IO.File]::ReadAllBytes($index))) {
            throw "Index changed during $step directory check"
        }
        if ($Shared -and !$before.journal) { continue }
        $attempted = Get-FastGitTraceValue $events 'directory/prefetch_attempted'
        if ($sharedCold) {
            if ($before.cleanEntries -ne 1026 -or $before.trackedPublishes -ne 1 -or
                $before.directoryPublishes -ne 1 -or $before.directoryViews -ne 1) {
                throw "Missing shared preload on the original watch. $before"
            }
        } elseif ($step -eq 'cold') {
            # The leaf with a tracked .gitignore must be read by Git.
            # The parent listing may need more than one buffer.
            $ready = Get-FastGitTraceValue $trace 'directory/prefetched'
            $unused = Get-FastGitTraceValue $trace 'directory/prefetch_unused'
            $saved = Get-FastGitTraceValue $trace 'directory/listings_saved'
            if ($attempted -ne 514 -or $null -eq $unused -or
                $ready - $unused -lt 512 -or $saved -lt 512 -or $saved -gt 514 -or
                (Get-FastGitTraceValue $trace 'directory/published') -ne 1) {
                throw "Incomplete prefetch. Tried $attempted, ready $ready, unused $unused, saved $saved"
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
    if (!$Shared) {
        # The listing has no tracked preload. Lend only the exact directory
        # pages Git chooses to open, keeping .gitignore on its normal path.
        # An extra exclusion gives the listing a distinct key from the
        # all-files status that has already populated this directory view.
        $listing = '-c', 'core.fscache=true', 'ls-files', '-o', '--exclude-standard', '-z', '-x', '*.tmp'
        $broad = $query + '--', ':(icase)aSSeTs*'
        foreach ($command in $listing, $broad, $matching, ($query + '--ignored=matching'),
            ($listing + '--', ':(icase)assets/models/group-1/*')) {
            $expected = Invoke-Native $command
            [IO.File]::WriteAllText($trace, '')
            $actual = Invoke-Program $client $command -Environment @{ GIT_TRACE2_EVENT = $trace }
            Assert-ProgramEqual $actual $expected "shared listings for $command"
            $attempted = Get-FastGitTraceValue $trace 'directory/prefetch_attempted'
            $available = Get-FastGitTraceValue $trace 'directory/listings_available'
            $reused = Get-FastGitTraceValue $trace 'directory/listings_reused'
            if ($command[-1] -eq ':(icase)assets/models/group-1/*') {
                if ($null -ne $attempted -or $null -ne $available) {
                    throw 'A narrow pathspec triggered broad prefetch or a full listing transfer'
                }
            } else {
                # Group-1 gained an untracked file after the initial
                # publication. Group-513 has a tracked ignore file. The
                # other 511 leaves need neither another scan nor a stat.
                if ($available -lt 511 -or $reused -lt 511 -or $null -ne $attempted -or
                    $null -ne (Get-FastGitTraceValue $trace 'directory/hit')) {
                    throw "Unexpected listings for $command. Available $available, reused $reused, tried $attempted"
                }
            }
        }
        # ls-files itself does not parse either preload option. Invalid
        # values can disable speculation, never change its exit status.
        $options = @('-c', 'core.preloadindex=bogus') + $listing + '-x', '*.skip'
        Assert-ProgramEqual (Invoke-Program $client $options) (Invoke-Native $options) 'listing preload option'
        $options = $listing + '-x', '*.disabled'
        $settings = @{ GIT_TEST_FSCACHE = 'bogus' }
        $expected = Invoke-Program $Git $options -Environment $settings
        Assert-ProgramEqual (Invoke-Program $client $options -Environment $settings) $expected 'listing FSCache option'
        if ($changes -and $before.journal) { Test-ListingChanges $listing }
        if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
            ![Linq.Enumerable]::SequenceEqual($initial, [IO.File]::ReadAllBytes($index))) {
            throw 'Directory queries changed the index'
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
            $reused = Get-FastGitTraceValue $trace 'directory/listings_reused'
            # An incompatible exact UNTR view still requires a fresh
            # walk. On ReFS the distributed-close case above also dirtied
            # 131 leaves, which the first reader must reopen itself.
            if (($attempted -ne 514 -or $null -eq $unused -or $ready - $unused -lt 512) -and
                ($null -ne $attempted -or $reused -lt 380)) {
                throw "Unexpected UNTR scan for $mode. Tried $attempted, ready $ready, unused $unused, reused $reused"
            }
        }
    }
    $null = Invoke-Program $client @('fastgit', 'stop')
    if ($changes) {
        [IO.File]::Delete("$repo/.gitignore")
        $output = if ($before.journal) { "$repo/moved.tmp" } else { "$repo/output.tmp" }
        [IO.File]::Delete("$output/log")
        [IO.Directory]::Delete($output)
    }
    if ($Shared -and $before.journal) { Assert-RebuildPreload $before $sharedTrace 1026 }
}

function Test-RestoredRootTimestamp([string]$Repo) {
    # The root is the one directory without a parent FSCache entry.
    # A matching UNTR timestamp alone cannot cover a new name here.
    $options = '-c', 'core.fscache=true', '-c', 'core.fsmonitor=false',
        '-c', 'core.untrackedCache=true', '-c', 'status.showUntrackedFiles=all'
    $path = "$repo/addition"
    $index = "$repo/.git/index"
    [IO.Directory]::SetLastWriteTimeUtc($repo, $old)
    $seed = Invoke-Native ($options + $status)
    if ($seed.Stdout.Length) { throw 'Expected an empty untracked list' }
    $initial = [IO.File]::ReadAllBytes($index)
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    try {
        [IO.File]::WriteAllText($path, 'new')
        [IO.Directory]::SetLastWriteTimeUtc($repo, $old)
        $want = Invoke-Native ($scan + $status)
        if ($utf8.GetString($want.Stdout) -cne "? addition`0") { throw 'Missing root addition' }
        foreach ($step in 'cold', 'hot') {
            [IO.File]::WriteAllText($trace, '')
            $actual = Invoke-Program $client ($options + $readOnly) -Environment @{ GIT_TRACE2_EVENT = $trace }
            Assert-ProgramEqual $actual $want "$step read after restoring root mtime"
            if ($step -eq 'cold') { Assert-InitialRebuild (Get-Stats -Wait) $trace }
            if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
                ![Linq.Enumerable]::SequenceEqual($initial, [IO.File]::ReadAllBytes($index))) {
                throw "Unexpected index write during $step read of restored root"
            }
        }
    } finally {
        [IO.File]::Delete($path)
        $null = Invoke-Program $client @('fastgit', 'stop')
    }
}

function Test-CaseOnlyRename([string]$Repo, [switch]$Unicode) {
    # Git's byte-oriented FSCache can distinguish non-ASCII case pairs
    # even when core.ignoreCase is true and Windows opens either name.
    $options = @('-c', "core.ignoreCase=$($Unicode.IsPresent)", '-c', 'core.fscache=true',
        '-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=true',
        '-c', 'status.showUntrackedFiles=all')
    $index = "$repo/.git/index"
    $initial = [IO.File]::ReadAllBytes($index)
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $folder, $from, $to = if ($Unicode) { 2, 'É', 'é' } else { 1, 'clean', 'CLEAN' }
    $relative = "Assets/Models/Group-$folder/$from.uasset"
    $original = "$repo/$relative"
    $renamed = "$repo/Assets/Models/Group-$folder/$to.uasset"
    [IO.File]::Move($original, "$original.tmp")
    try {
        [IO.File]::Move("$original.tmp", $renamed)
        [IO.File]::WriteAllText("$repo/.git/full", "#!/bin/sh`nprintf 'token\0/\0'`n")
        if ($Unicode) {
            # Windows can still open the original name. Its proof can
            # serve a direct lookup but must not mask a later FSCache miss.
            $plain = $options + @('-c', 'core.fscache=false') + $readOnly + '-uno'
            $want = Invoke-Native $plain
            if ($want.Stdout.Length) { throw 'Expected Win32 to resolve the original spelling' }
            [IO.File]::WriteAllText($trace, '')
            $actual = Invoke-Program $client $plain -Environment @{ GIT_TRACE2_EVENT = $trace }
            Assert-ProgramEqual $actual $want 'Win32 case-insensitive lookup'
            $raw = Get-Stats -Wait
            Assert-InitialRebuild $raw $trace
            if ($raw.journal -and $raw.cleanEntries -ne 1026) { throw 'Missing Win32 matches' }
        }
        $modes = 'parallel', 'serial'
        if (!$Unicode) { $modes += 'monitor', 'tracked' }
        foreach ($mode in $modes) {
            $query = $options + @('-c', "core.preloadIndex=$($mode -eq 'parallel')")
            if ($mode -eq 'monitor') {
                $query += '-c', 'core.fsmonitor=.git/full', '-c', 'core.fsmonitorHookVersion=2'
            }
            $query += $readOnly
            if ($mode -eq 'tracked') { $query[-1] = '-uno' }
            $want = Invoke-Native $query
            if (!$utf8.GetString($want.Stdout).Contains(" $relative`0")) {
                throw "Missing case-only deletion in the reference for $mode"
            }
            foreach ($step in 'cold', 'hot') {
                [IO.File]::WriteAllText($trace, '')
                $actual = Invoke-Program $client $query -Environment @{ GIT_TRACE2_EVENT = $trace }
                Assert-ProgramEqual $actual $want "case-only rename $relative $mode $step"
                if ($step -eq 'cold') {
                    $stats = Get-Stats -Wait
                    if ($mode -eq 'parallel' -and !$Unicode) { Assert-InitialRebuild $stats $trace }
                }
                if ($Unicode -and $mode -eq 'parallel' -and $raw.journal -and
                    ($stats.pid -ne $raw.pid -or $stats.rebuildsStarted -ne $raw.rebuildsStarted -or
                        (Get-FastGitTraceValue $trace 'tracked/hits') -ne 1025 -or
                        (Get-FastGitTraceValue $trace 'tracked/checked') -ne 1)) {
                    throw "Changing spelling rules should recheck only $relative in $step"
                }
                if (!$Unicode -and $mode -ne 'parallel' -and $null -ne (Get-FastGitTraceValue $trace 'tracked/hits')) {
                    throw "Direct stat cannot prove the exact spelling during $mode $step"
                }
                if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
                    ![Linq.Enumerable]::SequenceEqual($initial, [IO.File]::ReadAllBytes($index))) {
                    throw "Index changed during $mode $step case-only rename check"
                }
            }
            if ($mode -ne 'tracked') { $null = Invoke-Program $client @('fastgit', 'stop') }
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
        $clean = if ($n -eq 513) { '.gitignore' } elseif ($n -eq 2) { 'É.uasset' } else { 'clean.uasset' }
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
    Test-RestoredRootTimestamp $repo
    Test-CaseOnlyRename $repo
    Test-CaseOnlyRename $repo -Unicode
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
    $before = Get-Stats -Wait
    Assert-InitialRebuild $before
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

    # dirent_opendir checks the trailing slash as part of the path.
    # A prefetched directory key lacks that slash. Preserve the builtin's
    # warning and output at the last character before MAX_PATH - 2.
    $len = 257 - [IO.Path]::GetFullPath($repo).Length - 1
    if ($len -in 1..255) {
        $name = 'p' * $len
        $null = [IO.Directory]::CreateDirectory("$repo/$name")
        [IO.File]::WriteAllText("$repo/$name/t", 'base')
        [IO.File]::WriteAllText("$repo/$name/u", 'untracked')
        $null = Invoke-Native @('-c', 'core.longpaths=true', '-c', 'core.fsmonitor=false', 'add', '--', "$name/t")
        $listing = '-c', 'core.fscache=true', '-c', 'core.fsmonitor=false', '-c', 'core.longpaths=false',
            'ls-files', '-oz', '--exclude-standard', '-x', '*.boundary'
        $expected = Invoke-Native $listing
        $stamp = [IO.File]::ReadAllBytes($index)
        $actual = Invoke-Program $client $listing
        Assert-ProgramEqual $actual $expected 'directory listing at the long path boundary'
        if (![Linq.Enumerable]::SequenceEqual($stamp, [IO.File]::ReadAllBytes($index))) {
            throw 'Long path listing changed the index'
        }
    }
}

try {
    [void][IO.Directory]::CreateDirectory("$repo/Content")
    [void][IO.Directory]::CreateDirectory("$repo/Other")
    $null = Invoke-Native @('init', '-q', '-b', 'main')
    $old = [DateTime]::UtcNow.AddMinutes(-10)
    Test-MonitorGap "$sandbox/gap"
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
    $cold = Read-MonitoredStatus 'cold read with stale FSMonitor' $reference -Cold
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
    Remove-TestSandbox @($repo, "$sandbox/gap", "$sandbox/short", "$sandbox/distributed")
}
