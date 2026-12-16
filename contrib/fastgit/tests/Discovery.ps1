#requires -Version 7.2
param([string]$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe")

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Exe = (Get-Item -LiteralPath $Exe).FullName
$git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$sandbox = New-TestSandbox
$repo = "$sandbox/discovery"
$stamp = [DateTime]::UnixEpoch.AddYears(51)
$deep = 'Content/地图 [01]/World/Level'
$newFolder = 'Content/Maps/Group-3/New Assets'
$scan = @('--no-optional-locks', '-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false', '-c', 'core.fscache=false')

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
    $request = @('--no-optional-locks') + $status
    if ($Cold) {
        $null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
        $before = Get-Stats
    }
    $actual = Invoke-Program $Exe $request
    $expected = Invoke-Program $git ($scan + $status)
    Assert-ProgramEqual $actual $expected "discovery $Mode, cold=$Cold"
    if (!$Cold) { return }

    $first = Get-Stats
    if ($first.untrackedScans -ne $before.untrackedScans) {
        $stats = @($before, $first) | ConvertTo-Json -Compress
        throw "Unexpected full untracked listing for $Mode. $stats"
    }
    if ($first.nativeScans -le $before.nativeScans) {
        throw "No native $Mode scan. Fallback $($first.scanFallback) / $($first.lastFallback). Stats $($first | ConvertTo-Json -Compress)"
    }
    Assert-ProgramEqual (Invoke-Program $Exe $request) $expected "warm $Mode status"
    foreach ($display in 'default','-sb','--branch') {
        $options = @('status', "--untracked-files=$Mode")
        if ($display -ne 'default') { $options += $display }
        $human = Invoke-Program $Exe (@('--no-optional-locks') + $options)
        Assert-ProgramEqual $human (Invoke-Program $git ($scan + $options)) "render $display $Mode"
    }
    $after = Get-Stats
    if ($after.hits -le $first.hits) {
        throw "No warm cache hit for $Mode. Before $($first | ConvertTo-Json -Compress), after $($after | ConvertTo-Json -Compress)"
    }

    # 验证样本确实覆盖同长改写, 删除, 以及新目录展开和折叠的差异.
    $text = [Text.Encoding]::UTF8.GetString($expected.Stdout)
    if (!$text.Contains('1 .M ') -or !$text.Contains('1 .D ')) { throw "Missing tracked changes for $Mode" }
    if (($Mode -eq 'all' -and !$text.Contains("? $newFolder/地图 [02].uasset`0")) -or
        ($Mode -eq 'normal' -and !$text.Contains("? $newFolder/`0")) -or
        ($Mode -eq 'no' -and $text.Contains('? '))) { throw "Unexpected untracked fixture for $Mode" }
}

function Assert-ToolsStatus([string]$Step, [string]$Marker, $Before) {
    # Query first so the reference cannot mask a late notification.
    $actual = Invoke-Program $Exe @('status')
    $expected = Invoke-Program $git ($scan + 'status') -Environment $native
    $context = "Tools $Step, core.fsmonitor=$monitor"
    Assert-ProgramEqual $actual $expected $context
    if (![Text.Encoding]::UTF8.GetString($expected.Stdout).Contains($Marker)) {
        throw "Missing $Marker for $context"
    }
    $after = Get-Stats
    if ($Before) { Assert-ReadContinuity $Before $after $context }
    if ($Before -and (!$after.watching -or $after.pid -ne $Before.pid -or
        $after.fullScans -ne $Before.fullScans -or
        $after.forwarded -ne $Before.forwarded -or
        $after.incrementalScans -le $Before.incrementalScans)) {
        $stats = @($Before, $after) | ConvertTo-Json -Compress
        throw "Expected incremental status for $context. $stats"
    }
    $after
}

function Assert-GeneratedStatus([string[]]$Options = @()) {
    $status = @('status', '-uall', '--porcelain=v2', '-z') + $Options
    $actual = Invoke-Program $Exe (@('--no-optional-locks') + $status)
    $expected = Invoke-Program $git ($scan + $status)
    Assert-ProgramEqual $actual $expected "generated files $Options"
    [Text.Encoding]::UTF8.GetString($expected.Stdout)
}

function Test-IgnoredWrites {
    $path = 'Generated/Cache/active.db-wal'
    $full = "$repo/$path"
    Invoke-MonitoredTrial {
        param($retry)
        $null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
        $before = Get-HotReadStats {
            $null = Assert-GeneratedStatus
            Get-Stats
        }
        # NTFS may also notify the directory on the first append.
        # Confirm the relist before exercising a file-only update.
        [IO.File]::AppendAllText($full, 'first')
        $null = Assert-GeneratedStatus
        $ready = Get-Stats
        Assert-ReadContinuity $before $ready 'first ignored data write'
        if ($ready.forwarded -ne $before.forwarded -or
            $ready.fullScans -ne $before.fullScans) {
            throw 'Unexpected rebuild on first ignored write'
        }
        $before = $ready
        [IO.File]::AppendAllText($full, 'write')
        $null = Assert-GeneratedStatus
        $after = Get-Stats
        Assert-ReadContinuity $before $after 'ignored data write'
        if ($after.ignoredWrites -le $before.ignoredWrites -or
            $after.hits -le $before.hits -or
            $after.gitCalls -ne $before.gitCalls -or
            $after.forwarded -ne $before.forwarded -or
            $after.fullScans -ne $before.fullScans) {
            $stats = @($before, $after) | ConvertTo-Json -Compress
            throw "Expected a verified ignored write. $stats"
        }
    }
    $shown = Assert-GeneratedStatus @('--ignored')
    if (!$shown.Contains("! $path`0")) { throw 'Missing ignored file' }
    [IO.File]::AppendAllText($full, 'next')
    $null = Assert-GeneratedStatus
    $before = Get-Stats
    $null = Assert-GeneratedStatus @('--ignored')
    if ((Get-Stats).gitCalls -le $before.gitCalls) {
        throw 'Reused --ignored output across an ignored write'
    }
    $rules = [IO.File]::ReadAllText("$repo/.gitignore")
    Set-FixtureFiles @{ '.gitignore' = $rules.Replace('Generated', 'Other') }
    [IO.File]::AppendAllText($full, 'unhidden')
    if (!(Assert-GeneratedStatus).Contains("? $path`0")) {
        throw 'Rule change did not expose the generated file'
    }
    Set-FixtureFiles @{ '.gitignore' = $rules }
    $null = Assert-GeneratedStatus
    $null = Invoke-Program $git @('add', '-f', '--', $path)
    $null = Assert-GeneratedStatus
    [IO.File]::AppendAllText($full, 'tracked')
    if (!(Assert-GeneratedStatus).Contains('1 AM ')) {
        throw 'Missed a tracked edit inside an ignored directory'
    }
    $null = Invoke-Program $git @('rm', '--cached', '-qf', '--', $path)
    $null = Assert-GeneratedStatus
}

function Test-LinkedWrites {
    $format = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($repo)).DriveFormat
    if ($format -notin 'NTFS', 'ReFS') { return }
    $path = 'Script/Group-2/file-5.dat'
    $alias = "$repo/Generated/Cache/second.dat"
    $null = New-Item -ItemType HardLink -Path $alias -Target "$repo/$path"
    $null = Invoke-Program $Exe @('self', 'cache', 'invalidate')
    # Query before the reference. Opening the original name can
    # refresh stale metadata in its directory entry on NTFS.
    [IO.File]::AppendAllText($alias, 'cold update')
    if (!(Assert-GeneratedStatus).Contains(" $path`0")) {
        throw 'Cold scan missed a write through another link'
    }
    Set-FixtureFiles @{ 'Generated/Cache/second.dat' = 'shared' }
    if ((Assert-GeneratedStatus).Contains(" $path`0")) {
        throw 'Restoring content through a second link left the path dirty'
    }
    [IO.File]::AppendAllText($alias, 'warm update')
    if (!(Assert-GeneratedStatus).Contains(" $path`0")) {
        throw 'Warm status missed a write through another link'
    }
    [IO.File]::WriteAllText($alias, 'shared')
    [IO.File]::Delete($alias)
    if ((Assert-GeneratedStatus).Contains(" $path`0")) {
        throw 'Removing the alias hid a restore'
    }
    $null = New-Item -ItemType HardLink -Path $alias -Target "$repo/$path"
    [IO.File]::AppendAllText($alias, 'short-lived link')
    [IO.File]::Delete($alias)
    if (!(Assert-GeneratedStatus).Contains(" $path`0")) {
        throw 'Missed a write through a short-lived link'
    }
    Set-FixtureFiles @{ $path = 'shared' }
    $null = Assert-GeneratedStatus
}

try {
    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-Program $git @('init', '-q', '-b', 'main')
    $null = Invoke-Program $git @('config', 'core.fscache', 'true')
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
    $null = Invoke-Program $git @('add', '-A')
    $null = Invoke-Program $git @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')

    # 路径级输出不能把干净工作树渲染成 pathspec 诊断.
    foreach ($options in @('status', '-sb'), @('status', '-uall')) {
        $clean = Invoke-Program $Exe (@('--no-optional-locks') + $options)
        Assert-ProgramEqual $clean (Invoke-Program $git ($scan + $options)) "render clean $options"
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

    # These disjoint roots cannot be compacted into one pathspec.
    # Both mixed and clean scans must rule them out without a full listing.
    for ($i = 0; $i -lt 130; $i++) {
        Set-FixtureFiles @{ "output-$i/cache/hidden.tmp" = '' }
    }

    $null = Invoke-Program $Exe @('self', 'start')
    foreach ($mode in 'all', 'normal', 'no') { Assert-Discovery $mode -Cold }
    # 外部暂存重命名后不手工失效. 可以交给 Git 重算, 结果必须与直接扫描一致.
    $null = Invoke-Program $git @('mv', 'Script/old.as', 'Script/改名 [01].as')
    foreach ($mode in 'all', 'normal', 'no') { Assert-Discovery $mode }

    # Mix empty blobs, ignored files and trees with ignored leaves.
    $native = @{ FASTGIT_BYPASS = '1' }
    $null = Invoke-Program $Exe @('self', 'stop')
    for ($i = 0; $i -lt 283; $i++) {
        Set-FixtureFiles @{ "Script/empty-$i.as" = '' }
    }
    $null = Invoke-Program $git @(
        'add', '--', 'Script', 'Content', 'Source', 'new.txt'
    ) -Environment $native
    $null = Invoke-Program $git @(
        '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
        'commit', '-qm', 'large'
    ) -Environment $native
    for ($i = 0; $i -lt 8200; $i++) {
        [IO.File]::WriteAllText("$repo/Script/cache-$i.tmp", '')
    }
    for ($i = 0; $i -lt 130; $i++) {
        Set-FixtureFiles @{ "Script/build-$i/drop.tmp" = '' }
    }
    [void][IO.Directory]::CreateDirectory("$repo/Tools")
    # Exclude timing-dependent advice from the byte comparison.
    $null = Invoke-Program $git @(
        'config', 'advice.statusUoption', 'false'
    ) -Environment $native
    $null = Invoke-Program $git @(
        'config', 'core.untrackedCache', 'true'
    ) -Environment $native
    foreach ($monitor in 'true', 'false') {
        $null = Invoke-Program $git @(
            'config', 'core.fsmonitor', $monitor
        ) -Environment $native
        $null = Invoke-Program $git @('status') -Environment $native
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
            if ($warm.nativeScans -le $before.nativeScans -or
                $warm.untrackedCandidates -lt 8200 -or
                $warm.untrackedScans -ne $before.untrackedScans) {
                $stats = @($before, $warm) | ConvertTo-Json -Compress
                throw "Expected bounded untracked discovery. $stats"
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
    }
    Write-Host 'Discovery and incremental Tools edits matched uncached Git.'
} finally {
    try {
        if (Test-Path -LiteralPath "$repo/.git") {
            $null = Invoke-Program $git @(
                'fsmonitor--daemon', 'stop'
            ) -ExpectedExit -1
        }
    } finally {
        Remove-TestSandbox @($repo)
    }
}
