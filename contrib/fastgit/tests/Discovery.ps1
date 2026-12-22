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
$native = @{ FASTGIT_BYPASS = '1' }
$sandbox = New-TestSandbox
$repo = "$sandbox/discovery"
$trace = "$sandbox/discovery.jsonl".Replace('\', '/')
$priorTrace = @()
$stamp = [DateTime]::UnixEpoch.AddYears(51)
$deep = 'Content/地图 [01]/World/Level'
$newFolder = 'Content/Maps/Group-3/New Assets'
$scan = @('--no-optional-locks', '-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false', '-c', 'core.fscache=false')

function Invoke-Native([string[]]$Command) {
    Invoke-Program $Git $Command -Environment $native
}

function Read-Status([string[]]$Command) {
    $index = "$repo/.git/index"
    $timestamp = [IO.File]::GetLastWriteTimeUtc($index)
    $bytes = [IO.File]::ReadAllBytes($index)
    # Keep just the preceding sample in memory. The sandbox is removed
    # on failure and the trace file belongs to the current command.
    if ([IO.File]::Exists($trace)) { $script:priorTrace = [IO.File]::ReadAllLines($trace) }
    [IO.File]::WriteAllText($trace, '')
    $actual = Invoke-Program $client (@('--no-optional-locks') + $Command) -Environment @{ GIT_TRACE2_EVENT = $trace }
    if ($timestamp -ne [IO.File]::GetLastWriteTimeUtc($index) -or
        ![Linq.Enumerable]::SequenceEqual($bytes, [IO.File]::ReadAllBytes($index))) {
        throw "Read-only $Command changed the index"
    }
    $actual
}

function Get-DiscoveryTrace([string[]]$Lines) {
    $values = [ordered]@{}
    if (!$Lines) { return $values }
    $sid = ($Lines[0] | ConvertFrom-Json).sid
    foreach ($line in $Lines) {
        if (!$line.Contains('"event":"data"') -or
            $line -notmatch '"category":"(fastgit|read_directory|index)"') { continue }
        $event = $line | ConvertFrom-Json
        if ($event.sid -cne $sid) { continue }
        if ($event.category -in 'fastgit', 'read_directory' -or
            ($event.category -eq 'index' -and $event.key -match '/(cache_nr|sum_lstat|sum_scan)$')) {
            $values["$($event.category)/$($event.key)"] = $event.value
        }
    }
    $values
}

function Get-DiscoveryDetails($Before, $After) {
    $delta = [ordered]@{}
    foreach ($field in 'baselineStarts', 'overflows', 'indexTransitions', 'generation',
        'backgroundBatches', 'coalescedEvents', 'trackedHits', 'trackedMisses', 'trackedPublishes',
        'directoryHits', 'directoryMisses', 'directoryRefreshes', 'directoryPublishes', 'rejectedPublishes') {
        if ($Before.running -and $After.running) { $delta[$field] = $After.$field - $Before.$field }
    }
    $fields = 'pid', 'watching', 'journal', 'indexEntries', 'cleanEntries', 'directoryViews',
        'directoryBytes', 'observedAt', 'lastGap', 'lastGapDetail', 'lastInvalidation'
    $current = Get-DiscoveryTrace ([IO.File]::ReadAllLines($trace))
    $outcome = if (!$After.running -or !$After.watching) { 'inactive' }
        elseif (!$Before.running -or $After.pid -ne $Before.pid) { 'started' }
        elseif ($delta.baselineStarts -and $After.lastInvalidation -eq 'snapshot expired') { 'expired' }
        elseif ($delta.baselineStarts -or $delta.overflows) { 'watch reset' }
        elseif ($delta.directoryMisses) { 'directory miss' }
        elseif ($delta.directoryRefreshes) { 'partial directory hit' }
        elseif ($current['fastgit/directory/hit']) { 'complete directory hit' }
        elseif ($delta.directoryHits) { 'directory returned but not restored' }
        else { 'no directory request' }
    [ordered]@{
        outcome = $outcome
        before = $Before | Select-Object $fields
        after = $After | Select-Object $fields
        delta = $delta
        previousTrace = Get-DiscoveryTrace $priorTrace
        trace = $current
    } | ConvertTo-Json -Depth 4 -Compress
}

function Assert-Reuse($Before, $After, [string]$Context, [switch]$Partial, [switch]$TrackedOnly,
    [switch]$DirectoryOnly) {
    try { Assert-ReadContinuity $Before $After $Context -DeferredDelete }
    catch {
        Write-Host "$Context. $(Get-DiscoveryDetails $Before $After)"
        throw
    }
    if (!$After.running -or !$After.watching -or $After.pid -ne $Before.pid -or
        $After.baselineStarts -ne $Before.baselineStarts -or $After.overflows -ne $Before.overflows) {
        throw "Lost monitoring for $Context. $(Get-DiscoveryDetails $Before $After)"
    }
    if ($DirectoryOnly) {
        if ($After.trackedHits -ne $Before.trackedHits -or $After.trackedMisses -ne $Before.trackedMisses -or
            $null -ne (Get-FastGitTraceValue $trace 'tracked/hits')) {
            throw "Unexpected direct lookup for $Context. $(Get-DiscoveryDetails $Before $After)"
        }
    } elseif ($Before.journal -and (!$After.journal -or $After.trackedHits -le $Before.trackedHits -or
        (Get-FastGitTraceValue $trace 'tracked/hits') -lt 1)) {
        throw "Clean tracked files were not reused for $Context. $(Get-DiscoveryDetails $Before $After)"
    }
    if ($TrackedOnly) {
        if ($After.directoryHits -ne $Before.directoryHits -or $After.directoryMisses -ne $Before.directoryMisses) {
            throw "Unexpected directory walk for $Context. $(Get-DiscoveryDetails $Before $After)"
        }
    } elseif ($Partial) {
        if ($After.directoryRefreshes -le $Before.directoryRefreshes -or
            $After.directoryPublishes -le $Before.directoryPublishes -or
            (Get-FastGitTraceValue $trace 'directory/reused') -lt 1) {
            throw "No unaffected subtree reused for $Context. $(Get-DiscoveryDetails $Before $After)"
        }
    } elseif ($After.directoryHits -le $Before.directoryHits -or
        (Get-FastGitTraceValue $trace 'directory/hit') -ne 1) {
        throw "No complete directory hit for $Context. $(Get-DiscoveryDetails $Before $After)"
    }
}

function Set-FixtureFiles([hashtable]$Files) {
    foreach ($item in $Files.GetEnumerator()) {
        $path = "$repo/$($item.Key)"
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
        [IO.File]::WriteAllText($path, $item.Value)
        [IO.File]::SetLastWriteTimeUtc($path, $stamp)
    }
}

function Assert-Discovery([string]$Mode, [switch]$Cold) {
    $status = @('status', '--porcelain=v2', '-z', "--untracked-files=$Mode")
    if ($Cold) {
        # The first enumeration of the new output-*/cache trees can
        # deliver delayed directory metadata changes on NTFS. Finish
        # that enumeration before testing a quiescent cold/warm pair.
        $expected = Invoke-Native ($scan + $status)
        $null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
        $before = Get-Stats
    }
    $actual = Read-Status $status
    if (!$Cold) { $expected = Invoke-Native ($scan + $status) }
    Assert-ProgramEqual $actual $expected "discovery $Mode, cold=$Cold"
    if (!$Cold) { return }

    $first = Get-Stats -Wait
    Assert-RebuildTrace $trace
    if (!$first.watching -or $first.indexEntries -lt 4608 -or
        ($first.journal -and ($first.trackedPublishes -le $before.trackedPublishes -or
            $first.cleanEntries -lt 4606)) -or
        ($Mode -ne 'no' -and $first.directoryPublishes -le $before.directoryPublishes) -or
        ($Mode -eq 'no' -and $first.directoryMisses -ne $before.directoryMisses)) {
        throw "Missing native $Mode baseline. $(Get-DiscoveryDetails $before $first)"
    }
    Assert-ProgramEqual (Read-Status $status) $expected "warm $Mode status"
    $previous = Get-Stats
    Assert-Reuse $first $previous "warm $Mode" -TrackedOnly:($Mode -eq 'no')
    if ($previous.journal -and (Get-FastGitTraceValue $trace 'tracked/checked') -ne 2) {
        throw "Expected two stat checks for $Mode. $(Get-DiscoveryDetails $first $previous)"
    }
    foreach ($display in 'default','-sb','--branch') {
        $options = @('status', "--untracked-files=$Mode")
        if ($display -ne 'default') { $options += $display }
        $human = Read-Status $options
        Assert-ProgramEqual $human (Invoke-Native ($scan + $options)) "render $display $Mode"
        $after = Get-Stats
        Assert-Reuse $previous $after "render $display $Mode" -TrackedOnly:($Mode -eq 'no')
        $previous = $after
    }

    # 验证样本确实覆盖同长改写, 删除, 以及新目录展开和折叠的差异.
    $text = [Text.Encoding]::UTF8.GetString($expected.Stdout)
    if ($text -cnotmatch '1 \.M [^\x00]+ Script/Group-1/file-1\.dat\0' -or
        $text -cnotmatch '1 \.D [^\x00]+ Content/Maps/Group-2/file-2\.dat\0') {
        throw "Missing tracked changes for $Mode"
    }
    if (($Mode -eq 'all' -and !$text.Contains("? $newFolder/地图 [02].uasset`0")) -or
        ($Mode -eq 'normal' -and !$text.Contains("? $newFolder/`0")) -or
        ($Mode -eq 'no' -and $text.Contains('? '))) { throw "Unexpected untracked fixture for $Mode" }
}

function Assert-ToolsStatus([string]$Step, [string]$Marker, $Before) {
    # Query first so the reference cannot mask a late notification.
    $actual = Read-Status @('status')
    $expected = Invoke-Native ($scan + 'status')
    $context = "Tools $Step, core.fsmonitor=$monitor"
    Assert-ProgramEqual $actual $expected $context
    if (![Text.Encoding]::UTF8.GetString($expected.Stdout).Contains($Marker)) {
        throw "Missing $Marker for $context"
    }
    $after = Get-Stats
    if ($Before) { Assert-Reuse $Before $after $context -Partial }
    $after
}

function Assert-GeneratedStatus([string[]]$Options = @(), [switch]$Direct) {
    $status = @('status', '-uall', '--porcelain=v2', '-z') + $Options
    $actual = if ($Direct) {
        Read-Status ($scan[1..($scan.Length - 1)] + $status)
    } else { Read-Status $status }
    $expected = Invoke-Native ($scan + $status)
    Assert-ProgramEqual $actual $expected "generated files $Options"
    [Text.Encoding]::UTF8.GetString($expected.Stdout)
}

function Test-IgnoredWrites {
    $path = 'Generated/Cache/active.db-wal'
    $full = "$repo/$path"
    Invoke-MonitoredTrial {
        $null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
        $before = Get-HotReadStats {
            $null = Assert-GeneratedStatus
            Get-Stats
        }
        # A verified data-only write keeps the names. A directory
        # notification on the same append can require a partial walk.
        foreach ($step in 'first', 'second') {
            [IO.File]::AppendAllText($full, $step)
            $null = Assert-GeneratedStatus
            $after = Get-Stats
            Assert-Reuse $before $after "$step ignored data write" `
                -Partial:($after.directoryRefreshes -gt $before.directoryRefreshes)
            $before = $after
        }
    }
    $shown = Assert-GeneratedStatus @('--ignored')
    if (!$shown.Contains("! $path`0")) { throw 'Missing ignored file' }
    $sibling = 'Generated/Cache/created.tmp'
    Set-FixtureFiles @{ $sibling = 'new' }
    if ((Assert-GeneratedStatus).Contains($sibling) -or
        !(Assert-GeneratedStatus @('--ignored')).Contains("! $sibling`0")) {
        throw 'An ignored addition was not reflected in the correct view'
    }
    [IO.File]::Delete("$repo/$sibling")
    if ((Assert-GeneratedStatus @('--ignored')).Contains($sibling)) {
        throw 'A deleted name survived in the ignored view'
    }
    $rules = [IO.File]::ReadAllText("$repo/.gitignore")
    Set-FixtureFiles @{ '.gitignore' = $rules.Replace('Generated', 'Other') }
    [IO.File]::AppendAllText($full, 'unhidden')
    if (!(Assert-GeneratedStatus).Contains("? $path`0")) {
        throw 'Rule change did not expose the generated file'
    }
    Set-FixtureFiles @{ '.gitignore' = $rules }
    $null = Assert-GeneratedStatus
    $null = Invoke-Native @('add', '-f', '--', $path)
    $null = Assert-GeneratedStatus
    [IO.File]::AppendAllText($full, 'tracked')
    if ((Assert-GeneratedStatus) -cnotmatch "1 AM [^\x00]+ $([regex]::Escape($path))\0") {
        throw 'Missed a tracked edit inside an ignored directory'
    }
    $null = Invoke-Native @('rm', '--cached', '-qf', '--', $path)
    $null = Assert-GeneratedStatus
}

function Test-LinkedWrites {
    $format = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($repo)).DriveFormat
    if ($format -notin 'NTFS', 'ReFS') { return }
    $path = 'Script/Group-2/file-5.dat'
    $alias = "$repo/Generated/Cache/second.dat"
    # NTFS can leave the original directory entry stale. Give both
    # FSCache readers a fresh alias write before either opens that name.
    $cached = @('-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=true',
        '-c', 'core.fscache=true', '-c', 'status.showUntrackedFiles=all',
        'status', '-uall', '--porcelain=v2', '-z')
    $null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
    foreach ($reader in 'FastGit', 'Git') {
        $null = New-Item -ItemType HardLink -Path $alias -Target "$repo/$path"
        [IO.File]::AppendAllText($alias, 'cold update')
        if ($reader -eq 'FastGit') {
            $actual = Read-Status $cached
            $null = Get-Stats -Wait
        }
        else { $expected = Invoke-Native (@('--no-optional-locks') + $cached) }
        [IO.File]::Delete($alias)
        Set-FixtureFiles @{ $path = 'shared' }
    }
    Assert-ProgramEqual $actual $expected 'Cold hard-link write with FSCache'

    # Direct stat must see every write and avoid certifying aliases.
    $null = New-Item -ItemType HardLink -Path $alias -Target "$repo/$path"
    $null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
    # Query before the reference. Opening the original name can
    # refresh stale metadata in its directory entry on NTFS.
    [IO.File]::AppendAllText($alias, 'cold update')
    if (!(Assert-GeneratedStatus -Direct).Contains(" $path`0")) {
        throw 'Cold scan missed a write through another link'
    }
    $null = Get-Stats -Wait
    Set-FixtureFiles @{ 'Generated/Cache/second.dat' = 'shared' }
    if ((Assert-GeneratedStatus -Direct).Contains(" $path`0")) {
        throw 'Restoring content through a second link left the path dirty'
    }
    $restored = Get-Stats
    if ($restored.journal -and ((Get-FastGitTraceValue $trace 'tracked/checked') -lt 1 -or
        $restored.cleanEntries -ge $restored.indexEntries)) {
        throw 'A file with multiple names must not be certified clean'
    }
    [IO.File]::AppendAllText($alias, 'warm update')
    if (!(Assert-GeneratedStatus -Direct).Contains(" $path`0")) {
        throw 'Warm status missed a write through another link'
    }
    [IO.File]::WriteAllText($alias, 'shared')
    [IO.File]::Delete($alias)
    if ((Assert-GeneratedStatus -Direct).Contains(" $path`0")) {
        throw 'Removing the alias hid a restore'
    }
    $null = New-Item -ItemType HardLink -Path $alias -Target "$repo/$path"
    [IO.File]::AppendAllText($alias, 'short-lived link')
    [IO.File]::Delete($alias)
    if (!(Assert-GeneratedStatus -Direct).Contains(" $path`0")) {
        throw 'Missed a write through a short-lived link'
    }
    Set-FixtureFiles @{ $path = 'shared' }
    $null = Assert-GeneratedStatus -Direct
}

function Assert-ColdUntrackedRead([string[]]$Command, $Expected, [switch]$Writable, [switch]$Override) {
    $mode = if ($Override) { $Command[1] } else { "writable=$Writable" }
    if ((Get-Stats).running) { throw "Expected a cold UNTR read for $mode" }
    if ($Writable) {
        [IO.File]::WriteAllText($trace, '')
        $actual = Invoke-Program $client $Command -Environment @{ GIT_TRACE2_EVENT = $trace }
    } else {
        $actual = Read-Status $Command
    }
    try { Assert-ProgramEqual $actual $Expected "cold UNTR $mode" }
    catch {
        if (!$Writable) {
            # The read-only index is still the original stock UNTR fixture.
            # Separate a stale native result from a FastGit-only discrepancy.
            $stock = Invoke-Native (@('--no-optional-locks') + $Command)
            Assert-ProgramEqual $actual $stock "cold UNTR $mode with identical Git settings"
            Write-Host "Stock Git with the same options also disagreed with the uncached walk for $mode."
        }
        throw
    }
    $cold = Get-Stats -Wait
    # In this small index Git does not preload. Its exact-spelling
    # FSCache lookup cannot be replaced by a case-insensitive direct stat.
    $directoryOnly = $Override -and $Command[1] -eq 'core.ignoreCase=false'
    if ($directoryOnly) {
        if (!$cold.watching -or $cold.rebuildsStarted -or $cold.trackedPublishes -or
            $null -ne (Get-FastGitTraceValue $trace 'tracked/hits')) {
            throw "Expected native tracked checks for $mode. $cold"
        }
    } else { Assert-InitialRebuild $cold $trace }
    $supported = $cold.running -and $cold.journal -and
        [IO.DriveInfo]::new($repo).DriveFormat -in 'NTFS', 'ReFS'
    $leaves = Get-FastGitTraceValue $trace 'directory/untracked_cache'
    Assert-ProgramEqual (Read-Status $Command) $Expected "repeat UNTR $mode"
    if ($supported) { Assert-Reuse $cold (Get-Stats) "hot UNTR $mode" -DirectoryOnly:$directoryOnly }
    if ($null -ne (Get-FastGitTraceValue $trace 'directory/prefetch_attempted')) {
        throw "Unexpected directory prefetch during hot UNTR $mode"
    }
    $null = Invoke-Program $Exe @('self', 'stop')
    if ($supported -and !$directoryOnly) {
        # Only the worker sees the cold directory ticket. Stop flushes
        # its activity records before checking the original UNTR evidence.
        $result = Invoke-Program $Exe @('self', 'logs', '--json')
        $events = [Text.Encoding]::UTF8.GetString($result.Stdout) | ConvertFrom-Json
        $fills = @($events | Where-Object {
            $_.kind -eq 'cache' -and $_.reason -eq 'cold fill' -and $_.command -eq 'directory' -and
                $_.pid -eq $cold.pid -and $_.generation -eq $cold.generation
        })
        if ($fills.Count -ne 1) { throw "Expected one cold UNTR directory fill for $mode" }
        if ($fills[0].PSObject.Properties['untrackedHits']) { $leaves = $fills[0].untrackedHits }
    }
    if ($Override) {
        if ($null -ne $leaves) { throw "Used the old UNTR rules for $mode" }
    } elseif (($supported -or $null -ne $leaves) -and [int]$leaves -lt 1) {
        throw "No clean UNTR leaf reused for $mode"
    }
    if ($null -eq $leaves) { $leaves = 'bypassed' }
    Write-Host "Cold UNTR $mode, reused leaves=$leaves."
}

function Test-ColdUntrackedCache([string]$Repo) {
    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-Native @('init', '-q', '-b', 'main')
    $null = Invoke-Native @('config', 'core.autocrlf', 'false')
    $null = Invoke-Native @('config', 'core.ignoreCase', 'true')
    $null = Invoke-Native @('config', 'core.fsmonitor', 'false')
    $null = Invoke-Native @('config', 'core.fscache', 'true')
    $null = Invoke-Native @('config', 'core.untrackedCache', 'true')
    $null = Invoke-Native @('config', 'status.showUntrackedFiles', 'all')
    $store = "$sandbox/nested-store"
    $null = Invoke-Native @('init', '-q', '--template=', '--separate-git-dir', $store, 'nested')
    $head = [IO.File]::ReadAllText("$store/HEAD")
    [IO.File]::WriteAllText("$store/HEAD", "invalid`n")
    Set-FixtureFiles @{
        '.gitignore' = "*.scratch`n"
        'stable/one/anchor' = 'base'
        'stable/two/anchor' = 'base'
        'restored/anchor' = 'base'
        'rules/.gitignore' = '*.tmp'
        'rules/leaf/anchor' = 'base'
        'rules/leaf/hidden.tmp' = 'hidden'
        'nested/child' = 'visible'
    }
    # Let the natural directory timestamps precede the index by a clock tick.
    Start-Sleep -Seconds 1
    $null = Invoke-Native @('add', '--', '.gitignore', 'stable', 'restored', 'rules')
    $null = Invoke-Native @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')
    $command = 'status', '--porcelain=v2', '-z', '-uall'
    foreach ($pass in 1, 2) {
        $seed = Invoke-Native $command
        if ([Text.Encoding]::UTF8.GetString($seed.Stdout) -cne "? nested/child`0") {
            throw "Unexpected stock Git status while priming UNTR (pass $pass)"
        }
    }
    $index = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes("$repo/.git/index"))
    if (!$index.Contains('UNTR') -or !$index.Contains("child`0")) { throw 'Missing stock UNTR fixture' }

    # All three changes precede the first watch. No tracked path changes size.
    $mtime = [IO.Directory]::GetLastWriteTimeUtc("$repo/restored")
    Set-FixtureFiles @{ 'restored/new' = 'added'; 'rules/.gitignore' = '*.bak' }
    [IO.Directory]::SetLastWriteTimeUtc("$repo/restored", $mtime)
    [IO.File]::WriteAllText("$store/HEAD", $head)
    $expected = Invoke-Native ($scan + $command)
    $text = [Text.Encoding]::UTF8.GetString($expected.Stdout)
    foreach ($name in 'nested/', 'restored/new', 'rules/leaf/hidden.tmp') {
        if (!$text.Contains("? $name`0")) { throw "Uncached Git missed $name" }
    }
    Assert-ColdUntrackedRead $command $expected
    Assert-ColdUntrackedRead $command $expected -Writable
    Assert-ProgramEqual (Invoke-Native (@('--no-optional-locks') + $command)) $expected 'Git after UNTR refresh'

    # Only the per-command case policy changes after Git has hidden the file.
    $name = "? rules/leaf/hidden.tmp`0"
    foreach ($local in $true, $false) {
        $rules = if ($local) { "*.TMP`n" } else { "*.tmp`n!*.TMP`n" }
        $null = Invoke-Native @('config', 'core.ignoreCase', "$local")
        Set-FixtureFiles @{ 'rules/.gitignore' = $rules }
        $null = Invoke-Native @('-c', 'core.untrackedCache=false', 'add', '--', 'rules/.gitignore')
        foreach ($pass in 1, 2) {
            $seed = Invoke-Native $command
            if ([Text.Encoding]::UTF8.GetString($seed.Stdout).Contains($name)) {
                throw "Git did not hide the file with core.ignoreCase=$local"
            }
        }
        $query = @('-c', "core.ignoreCase=$(!$local)") + $command
        $expected = Invoke-Native ($scan + $query)
        if (![Text.Encoding]::UTF8.GetString($expected.Stdout).Contains($name)) {
            throw "The override did not expose the file with $($query[1])"
        }
        Assert-ColdUntrackedRead $query $expected -Override
    }
}

try {
    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-Native @('init', '-q', '-b', 'main')
    $null = Invoke-Native @('config', 'core.fscache', 'true')
    $null = Invoke-Native @('config', 'advice.statusUoption', 'false')
    # 4608 个普通文件横跨 96 个叶子目录, 共享 blob, mtime 早于索引.
    foreach ($tree in 'Script', 'Source/Systems', 'Content/Maps') {
        for ($group = 0; $group -lt 32; $group++) {
            $dir = "$repo/$tree/Group-$group"
            [void][IO.Directory]::CreateDirectory($dir)
            for ($i = 0; $i -lt 48; $i++) {
                $path = "$dir/file-$i.dat"
                [IO.File]::WriteAllText($path, 'shared')
                [IO.File]::SetLastWriteTimeUtc($path, $stamp)
            }
        }
    }
    Set-FixtureFiles @{
        '.gitignore' = "*.tmp`n!keep.tmp`n/Generated/`n"
        'Generated/Cache/active.db-wal' = 'initial'
        'Content/.gitignore' = "Cache/`n"
        "$deep/.gitignore" = "*.uasset`n!selected.uasset`ndiscard/`n"
        "$deep/empty.bin" = ''
        'Script/empty.as' = ''
        'Script/old.as' = 'rename me'
    }
    $null = Invoke-Native @('add', '--', '.gitignore', 'Script', 'Content', 'Source')
    $null = Invoke-Native @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')

    # 路径级输出不能把干净工作树渲染成 pathspec 诊断.
    foreach ($options in @('status', '-sb'), @('status', '-uall')) {
        $clean = Read-Status $options
        Assert-ProgramEqual $clean (Invoke-Native ($scan + $options)) "render clean $options"
    }

    Test-IgnoredWrites
    Test-LinkedWrites
    $changed = "$repo/Script/Group-1/file-1.dat"
    [IO.File]::WriteAllText($changed, 'edited')
    [IO.File]::SetLastWriteTimeUtc($changed, $stamp.AddMinutes(1))
    [IO.File]::Delete("$repo/Content/Maps/Group-2/file-2.dat")
    [void][IO.Directory]::CreateDirectory("$repo/Source/Systems/Group-0/empty")
    Set-FixtureFiles @{
        'new.txt' = 'new'
        'Script/Group-4/新 [脚本].as' = 'example'
        'Content/Maps/Group-3/keep.tmp' = 'included'
        'Content/Maps/Group-3/hidden.tmp' = 'ignored'
        'Content/Cache/ignored.uasset' = 'ignored'
        'Source/Systems/Group-0/hidden-only/drop.tmp' = 'ignored'
        "$newFolder/地图 [02].uasset" = 'asset'
        "$newFolder/sub/other.uasset" = 'asset'
        "$newFolder/sub/ignored.tmp" = 'ignored'
        "$deep/selected.uasset" = 'included'
        "$deep/child/selected.uasset" = 'included'
        "$deep/child/hidden.uasset" = 'ignored'
        "$deep/discard/hidden.bin" = 'ignored'
    }

    # Each root contains only ignored leaves. None may leak into a
    # full or folded view when a sibling becomes visible later.
    for ($i = 0; $i -lt 130; $i++) {
        Set-FixtureFiles @{ "output-$i/cache/hidden.tmp" = '' }
    }

    foreach ($mode in 'all', 'normal', 'no') {
        Invoke-MonitoredTrial { Assert-Discovery $mode -Cold }
    }
    # 外部暂存重命名后不手工失效. 可以交给 Git 重算, 结果必须与直接扫描一致.
    $null = Invoke-Native @('mv', 'Script/old.as', 'Script/改名 [01].as')
    foreach ($mode in 'all', 'normal', 'no') { Assert-Discovery $mode }

    # Mix empty blobs, ignored files and trees with ignored leaves.
    $null = Invoke-Program $Exe @('self', 'stop')
    for ($i = 0; $i -lt 283; $i++) {
        Set-FixtureFiles @{ "Script/empty-$i.as" = '' }
    }
    $null = Invoke-Native @('add', '--', 'Script', 'Content', 'Source', 'new.txt')
    $null = Invoke-Native @(
        '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
        'commit', '-qm', 'large'
    )
    for ($i = 0; $i -lt 8200; $i++) {
        [IO.File]::WriteAllText("$repo/Script/cache-$i.tmp", '')
    }
    for ($i = 0; $i -lt 130; $i++) {
        Set-FixtureFiles @{ "Script/build-$i/drop.tmp" = '' }
    }
    [void][IO.Directory]::CreateDirectory("$repo/Tools")
    $null = Invoke-Native @('config', 'core.untrackedCache', 'true')
    foreach ($monitor in 'true', 'false') {
        $null = Invoke-Native @('config', 'core.fsmonitor', $monitor)
        $null = Invoke-Native @('status')
        Invoke-MonitoredTrial {
            param($retry)
            if ($retry) {
                [IO.File]::Delete("$repo/Tools/new.txt")
                [IO.File]::Delete("$repo/Script/build-129/keep.tmp")
                Set-FixtureFiles @{ 'Script/empty-282.as' = '' }
            }
            $null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
            $before = Get-Stats
            $warm = Get-HotReadStats {
                Assert-ToolsStatus 'warm' 'working tree clean'
            }
            if ($warm.directoryPublishes -le $before.directoryPublishes -or
                $warm.directoryHits -le $before.directoryHits -or
                (Get-FastGitTraceValue $trace 'directory/hit') -ne 1 -or
                ($warm.journal -and (Get-FastGitTraceValue $trace 'tracked/hits') -lt 1)) {
                $stats = @($before, $warm) | ConvertTo-Json -Compress
                throw "Large ignored tree was not reused. $stats"
            }
            Set-FixtureFiles @{ 'Tools/new.txt' = 'new' }
            $added = Assert-ToolsStatus 'add' 'Tools/' $warm
            Set-FixtureFiles @{
                'Tools/new.txt' = 'changed'
                'Script/empty-282.as' = 'changed'
                'Script/build-129/keep.tmp' = 'visible'
            }
            $edited = Assert-ToolsStatus 'edit' 'Script/empty-282.as' $added
            [IO.File]::Delete("$repo/Script/build-129/keep.tmp")
            Set-FixtureFiles @{ 'Script/empty-282.as' = '' }
            $restored = Assert-ToolsStatus 'restore' 'Tools/' $edited
            [IO.File]::Delete("$repo/Tools/new.txt")
            $null = Assert-ToolsStatus 'delete' 'working tree clean' $restored
        }
        # Native Git also owns optional UNTR and FSMN writes.
        Assert-ProgramEqual (Invoke-Program $client @('status')) (Invoke-Native ($scan + 'status')) `
            "optional status, core.fsmonitor=$monitor"
    }
    Test-ColdUntrackedCache "$sandbox/cold"
    Write-Host 'Discovery and incremental Tools edits matched uncached Git.'
} finally {
    try {
        if (Test-Path -LiteralPath "$repo/.git") {
            $null = Invoke-Program $Git @(
                'fsmonitor--daemon', 'stop'
            ) -Environment $native -ExpectedExit -1
        }
    } finally {
        Remove-TestSandbox @($repo, "$sandbox/cold")
    }
}
