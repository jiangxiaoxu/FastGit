#requires -Version 7.2
param(
    [string]$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe",
    [string]$Git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$client = $Exe = (Get-Item -LiteralPath $Exe).FullName
$Git = (Get-Item -LiteralPath $Git).FullName
$bundled = [IO.Path]::GetFileName($client) -eq 'git.exe'
$settings = @{}
if ($bundled) {
    $root = Split-Path (Split-Path $client)
    $Exe = (Get-Item -LiteralPath "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe").FullName
} else {
    $settings.PATH = "$(Split-Path $Git);$env:PATH"
}
$status = @('status', '--porcelain=v2', '-z', '--untracked-files=all')
$readOnly = @('--no-optional-locks') + $status
$uncached = @('--no-optional-locks', '-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false',
    '-c', 'core.fscache=false')
$refresh = @('update-index', '--refresh')
$stage = @('ls-files', '--stage', '-z')
$debugEntries = @('-c', 'core.fsmonitor=false', 'ls-files', '--debug')
# 整秒且早于 index 写入, 不依赖 Sleep 跨越文件系统的时间精度.
$baseTime = [DateTimeOffset]::FromUnixTimeSeconds([DateTimeOffset]::UtcNow.AddHours(-1).ToUnixTimeSeconds()).UtcDateTime

function Write-FixtureFile([string]$Name, [string]$Content, [int]$Minute = 0) {
    [IO.File]::WriteAllText("$repo/$Name", $Content)
    [IO.File]::SetLastWriteTimeUtc("$repo/$Name", $baseTime.AddMinutes($Minute))
}

function Invoke-RefreshGit([string[]]$Arguments, [int]$ExitCode, [int]$Writes, [hashtable]$Environment = @{},
    [switch]$DirectoryHit, [switch]$AfterRebuild, [int]$MaxVisits) {
    [IO.File]::WriteAllText($trace, '')
    $envs = $settings + $Environment + @{ GIT_TRACE2_EVENT = $trace }
    if ($bundled) { $before = Get-Stats }
    $result = Invoke-Program $client $Arguments -ExpectedExit $ExitCode -Environment $envs
    $command = if ($Arguments -contains 'update-index') { 'update-index' } else { 'status' }
    $events = Get-Content -LiteralPath $trace | ConvertFrom-Json
    $calls = @($events | Where-Object { $_.event -eq 'cmd_name' -and $_.name -eq $command })
    if ($calls.Count -ne 1) { throw "Expected one Git $command, found $($calls.Count) for $Arguments" }
    $written = @($events | Where-Object {
        $_.sid -eq $calls[0].sid -and $_.event -eq 'data' -and $_.key -eq 'write/cache_nr'
    })
    if ($written.Count -ne $Writes) {
        throw "Expected $Writes Git index writes for $Arguments, found $($written.Count)"
    }
    if ($bundled) {
        $after = Wait-ReadRebuild (Get-Stats)
        if (!$after.running -or $before.pid -ne $after.pid) { throw "Daemon restarted during $Arguments" }
        if (!$after.journal -and ($after.cleanEntries -or
            $null -ne (Get-FastGitTraceValue $trace 'tracked/checked') -or
            $null -ne (Get-FastGitTraceValue $trace 'tracked/hits'))) {
            throw "Unexpected tracked data without USN for $Arguments"
        }
        if ($command -eq 'status' -and $after.writerChecks -ne $before.writerChecks) {
            throw "Optional status requested writer hints for $Arguments"
        }
        if ($before.journal -and $after.journal -and $before.overflows -eq $after.overflows) {
            if ($DirectoryHit -and (Get-FastGitTraceValue $trace 'directory/hit') -ne 1) {
                throw "Expected a hot directory read for $Arguments"
            }
            if ($AfterRebuild -and ((Get-FastGitTraceValue $trace 'directory/published') -ne 1 -or
                ($after.directoryMisses -eq $before.directoryMisses -and
                    ($after.directoryRefreshes -ne $before.directoryRefreshes + 1 -or
                     (Get-FastGitTraceValue $trace 'directory/reused') -lt 1)))) {
                throw "Expected the first writable walk to fill or refresh the UNTR view for $Arguments"
            }
            if ($MaxVisits) {
                $visits = @($events | Where-Object {
                    $_.sid -eq $calls[0].sid -and $_.event -eq 'data' -and $_.key -eq 'directories-visited'
                } | ForEach-Object { [int]$_.value })
                if ($visits.Count -ne 1 -or $visits[0] -notin 1..$MaxVisits) {
                    throw "Expected 1..$MaxVisits directory visits for $Arguments, got [$visits]"
                }
                if ((Get-FastGitTraceValue $trace 'directory/checks') -lt 1) {
                    throw "No cached sibling checks reused for $Arguments"
                }
            }
        }
    }
    $result
}

function Assert-NoWrite([string[]]$Arguments, [int]$ExitCode = 0, [hashtable]$Environment = @{}) {
    $original = [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $actual = Invoke-RefreshGit $Arguments $ExitCode 0 $Environment
    if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
        $original -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))) {
        throw "Unexpected index write for $Arguments"
    }
    $expected = Invoke-Program $git $Arguments -ExpectedExit $ExitCode
    Assert-ProgramEqual $actual $expected "$variant $Arguments"
}

function Assert-Refresh([string[]]$Arguments, [int]$ExitCode = 0, [switch]$RewriteOnly) {
    # 在同一工作树中给原生 Git 一份保留原 mtime 的独立索引, 确保 racy 判定也用同一基线.
    $reference = @{ GIT_INDEX_FILE = "$sandbox/reference.index" }
    [IO.File]::Copy($index, $reference.GIT_INDEX_FILE, $true)
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $beforeEntries = Invoke-Program $git $debugEntries
    $expected = Invoke-Program $git $Arguments -Environment $reference -ExpectedExit $ExitCode
    $expectedEntries = Invoke-Program $git $debugEntries -Environment $reference
    $expectedStatus = Invoke-Program $git ($uncached + $status) -Environment $reference
    if ($RewriteOnly) {
        Assert-ProgramEqual $beforeEntries $expectedEntries 'stat unchanged after forced rewrite'
        if ($mtime -eq [IO.File]::GetLastWriteTimeUtc($reference.GIT_INDEX_FILE)) {
            throw "Git did not rewrite the index for $Arguments"
        }
    } elseif ([Convert]::ToBase64String($beforeEntries.Stdout) -ceq [Convert]::ToBase64String($expectedEntries.Stdout)) {
        throw "Invalid $variant fixture, Git did not refresh any entry for $Arguments"
    }

    $actual = Invoke-RefreshGit $Arguments $ExitCode 1
    $context = "$variant $Arguments"
    Assert-ProgramEqual $actual $expected $context
    if ($RewriteOnly -and $mtime -eq [IO.File]::GetLastWriteTimeUtc($index)) {
        throw "Expected forced index rewrite for $context"
    }
    if ([IO.File]::Exists("$index.lock")) { throw "Leaked index.lock after $context" }
    # Git 自己回读每项 stat, 暂存 OID 和工作区状态. 不要求 Git 重建的扩展逐字节相同.
    Assert-ProgramEqual (Invoke-Program $git $debugEntries) $expectedEntries "$context stat"
    Assert-ProgramEqual (Invoke-Program $git $stage) $staged "$context staged entries"
    Assert-ProgramEqual (Invoke-Program $git $readOnly) $expectedStatus "$context worktree"
    $null = Invoke-Program $Exe @('self', 'index', 'verify') -Environment $settings
}

function Test-CleanRefresh {
    # Use repository settings so both commands enter the native writer.
    # A normal refresh may reuse the matching stat without setting CE_VALID.
    Assert-NoWrite $refresh
    if ($bundled) {
        $cold = Get-Stats
        Assert-InitialRebuild $cold $trace
        if (!$cold.journal) { Assert-RebuildTrace $trace }
        if ($cold.trackedMisses -ne 1 -or $cold.rebuildsCompleted -ne 1 -or
            ($cold.journal -and ($cold.cleanEntries -ne 1 -or $cold.trackedPublishes -ne 1))) {
            throw "Expected one cold stat check during refresh. $cold"
        }
    }
    Assert-NoWrite $refresh
    if ($bundled) {
        $hot = Get-Stats
        if ($cold.journal -and ($hot.trackedHits -ne ($cold.trackedHits + 1) -or
            $hot.trackedMisses -ne $cold.trackedMisses -or
            (Get-FastGitTraceValue $trace 'tracked/hits') -ne 1 -or
            (Get-FastGitTraceValue $trace 'tracked/checked') -ne 0)) {
            throw "Expected Git to reuse the clean stat on the second refresh. $hot"
        }
        if (!$cold.journal -and ($hot.trackedMisses -ne $cold.trackedMisses + 1 -or $hot.trackedHits -or
            $hot.rebuildsStarted -ne $cold.rebuildsStarted -or
            $null -ne (Get-FastGitTraceValue $trace 'rebuild_bypass'))) {
            throw "Expected native refresh without a second rebuild when USN is unavailable. $hot"
        }
    }
    $flags = @('ls-files', '-v', '--', 'refresh.txt')
    if ([Text.Encoding]::UTF8.GetString((Invoke-Program $Git $flags).Stdout) -cne "H refresh.txt`n") {
        throw 'Normal refresh unexpectedly set CE_VALID'
    }
    # Without preload, Git must visit even a clean entry to restore CE_VALID.
    Assert-Refresh @('update-index', '--really-refresh')
    if ([Text.Encoding]::UTF8.GetString((Invoke-Program $Git $flags).Stdout) -cne "h refresh.txt`n") {
        throw 'Really-refresh did not restore CE_VALID with core.ignoreStat=true'
    }
    if ($bundled) {
        $after = Get-Stats
        if ($after.trackedHits -ne $hot.trackedHits -or $after.trackedMisses -ne $hot.trackedMisses -or
            $after.writerChecks -ne ($hot.writerChecks + 1)) {
            throw 'Really-refresh must preserve native scheduling and writer coordination'
        }
    }
}

function Test-PreloadedAssumeValid {
    # Git's normal preload marks an existing CE_VALID file uptodate
    # before --really-refresh considers clearing the bit. Force two
    # workers on the small fixture, with core.ignoreStat disabled.
    $null = Invoke-Program $Git @('update-index', '--assume-unchanged', '--', 'dirty.txt')
    Write-FixtureFile dirty.txt 'different size' 2
    $reference = "$sandbox/reference.index"
    [IO.File]::Copy($index, $reference, $true)
    $parallel = @{ GIT_TEST_PRELOAD_INDEX = '1' }
    $command = '-c', 'core.fscache=false', 'update-index', '--really-refresh'
    $expected = Invoke-Program $Git $command -Environment ($parallel + @{ GIT_INDEX_FILE = $reference })
    $actual = Invoke-RefreshGit $command 0 0 $parallel
    Assert-ProgramEqual $actual $expected 'preloaded --really-refresh'
    $preload = [IO.File]::ReadLines($trace) | Where-Object {
        $_.Contains('"preload/sum_lstat"')
    } | ConvertFrom-Json
    $flags = Invoke-Program $Git @('ls-files', '-v', '--', 'dirty.txt')
    if ($preload.value -ne 3 -or [Text.Encoding]::UTF8.GetString($flags.Stdout).Trim() -cne 'h dirty.txt' -or
        ![Linq.Enumerable]::SequenceEqual([IO.File]::ReadAllBytes($index), [IO.File]::ReadAllBytes($reference))) {
        throw 'Preloaded --really-refresh did not preserve Git''s assume-valid entry'
    }
    $null = Invoke-Program $Git @('update-index', '--no-assume-unchanged', '--', 'dirty.txt')
}

function Assert-Extensions([switch]$WithMonitor) {
    $result = Invoke-Program $Exe @('self', 'index', 'inspect', '--json') -Environment $settings
    $info = [Text.Encoding]::UTF8.GetString($result.Stdout) | ConvertFrom-Json
    $raw = [IO.File]::ReadAllBytes($index)
    if ($info.version -ne 4 -or $info.hash -ne 'sha1' -or $info.checksumPresent -or
        [Convert]::ToHexString([byte[]]$raw[-20..-1]) -ne ('0' * 40)) {
        throw 'Expected a v4 SHA-1 index with index.skipHash=true'
    }
    $required = @('IEOT', 'TREE', 'UNTR', 'EOIE')
    if ($WithMonitor) { $required += 'FSMN' }
    foreach ($name in $required) {
        if ($name -cnotin $info.extensions) { throw "Missing index extension $name" }
    }
}

function Get-UntrackedCache([string]$Path = $index) {
    # Latin1 让每个字节对应一个字符, 用 ordinal 比较包含 NUL 的完整扩展.
    $raw = [IO.File]::ReadAllBytes($Path)
    $bytes = [Text.Encoding]::Latin1.GetString($raw)
    $offset = $bytes.IndexOf('UNTR', [StringComparison]::Ordinal)
    if ($offset -lt 0) { throw 'Missing index extension UNTR' }
    $length = [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($raw, $offset + 4))
    $bytes.Substring($offset + 8, $length)
}

function Test-UntrackedTransitions {
    $command = 'status', '-sb', '-unormal'
    $null = Invoke-Program $git @('config', 'status.showUntrackedFiles', 'normal')
    [void][IO.Directory]::CreateDirectory("$repo/other/deep")
    Write-FixtureFile other/deep/anchor tracked
    $null = Invoke-Program $git @('add', '--', 'other/deep/anchor')
    foreach ($dir in 'other/deep', 'other', '.') {
        [IO.Directory]::SetLastWriteTimeUtc("$repo/$dir", $baseTime.AddMinutes(9))
    }

    # Advance stock Git's index independently, including across an external restore.
    $reference = @{ GIT_INDEX_FILE = "$sandbox/reference.index" }
    [IO.File]::Copy($index, $reference.GIT_INDEX_FILE, $true)
    function Assert-UntrackedStatus([string]$Context, [switch]$Hot, [switch]$Racy, [int]$MaxVisits) {
        $before = Get-UntrackedCache $reference.GIT_INDEX_FILE
        $stamp = [IO.File]::GetLastWriteTimeUtc($reference.GIT_INDEX_FILE)
        $expected = Invoke-Program $git $command -Environment $reference
        $updated = Get-UntrackedCache $reference.GIT_INDEX_FILE
        if (!$updated.Contains("untracked.txt`0") -or $before.Equals($updated) -ne ($Hot -or $Racy) -or
            ($Racy -and [IO.File]::GetLastWriteTimeUtc($reference.GIT_INDEX_FILE) -eq $stamp)) {
            throw "Unexpected stock UNTR transition for $Context"
        }
        # After a gap or a change of stat policy the previous command ran
        # natively. Its worker cannot publish the writable UNTR key.
        $rebuilt = $Hot -and $bundled -and (Get-FastGitTraceValue $trace 'rebuild_bypass') -eq 1
        $actual = Invoke-RefreshGit $command 0 ([int](!$Hot)) -DirectoryHit:($Hot -and !$rebuilt) `
            -AfterRebuild:$rebuilt -MaxVisits $MaxVisits
        Assert-ProgramEqual $actual $expected $Context
        if (!$updated.Equals((Get-UntrackedCache))) { throw "UNTR differs for $Context" }
    }

    if ($bundled) { $initialRebuilds = (Get-Stats).rebuildsStarted }
    Assert-UntrackedStatus 'Initial UNTR'
    Assert-UntrackedStatus 'Warm UNTR' -Hot
    # Restoring the same bytes with a racy timestamp still requires a write.
    foreach ($file in $index, $reference.GIT_INDEX_FILE) {
        [IO.File]::SetLastWriteTimeUtc($file, $baseTime.AddMinutes(9))
    }
    Assert-UntrackedStatus 'Racy UNTR' -Racy
    Assert-UntrackedStatus 'Settled UNTR' -Hot

    # A changed root needs a fresh record. Compare Git's exact serialized
    # UNTR after carrying forward the skipped children of the same root.
    Write-FixtureFile root-only.txt new
    [IO.Directory]::SetLastWriteTimeUtc($repo, $baseTime.AddMinutes(10))
    Assert-UntrackedStatus 'Root-only UNTR change'
    if ($bundled -and (Get-FastGitTraceValue $trace 'directory/untracked_verified') -gt 1 -and
        (Get-FastGitTraceValue $trace 'directory/untracked_copied') -lt 1) {
        throw 'Expected previously verified child records to survive a root-only change'
    }
    [IO.File]::Delete("$repo/root-only.txt")
    [IO.Directory]::SetLastWriteTimeUtc($repo, $baseTime.AddMinutes(11))
    Assert-UntrackedStatus 'Remove root-only change'

    # The first lock-free normal read can borrow the clean writable view.
    $reader = @('--no-optional-locks') + $command
    if ($bundled) { $beforeRead = Get-Stats }
    Assert-NoWrite $reader
    if ($bundled) {
        $afterRead = Get-Stats
        if ($beforeRead.overflows -eq $afterRead.overflows -and
            (($beforeRead.journal -and $afterRead.journal) -or [IO.DriveInfo]::new($repo).DriveFormat -eq 'NTFS')) {
            $events = Get-Content -LiteralPath $trace | ConvertFrom-Json
            $visits = @($events | Where-Object {
                $_.sid -eq $events[0].sid -and $_.event -eq 'data' -and $_.key -eq 'directories-visited'
            } | ForEach-Object { [int]$_.value })
            $hit = Get-FastGitTraceValue $trace 'directory/hit'
            $borrowed = Get-FastGitTraceValue $trace 'directory/borrowed'
            # A worker started during the preceding transitions may have
            # supplied a clean read-only view, which has priority.
            if ($hit -ne 1 -or $visits.Count -ne 1 -or $visits[0] -ne 0 -or
                ($beforeRead.rebuildsStarted -eq $initialRebuilds -and $borrowed -ne 1)) {
                throw "Expected a clean directory hit. Hit [$hit], borrowed [$borrowed], visits [$visits]"
            }
        }
    }

    $saved = "$sandbox/saved.index"
    foreach ($change in 'add', 'remove', 'nested') {
        [IO.File]::Copy($reference.GIT_INDEX_FILE, $saved, $true)
        $dir = if ($change -eq 'nested') { 'other/deep' } else { 'sub' }
        if ($change -eq 'remove') { [IO.File]::Delete("$repo/$dir/fresh.txt") }
        else { Write-FixtureFile "$dir/fresh.txt" fresh }
        [IO.Directory]::SetLastWriteTimeUtc("$repo/$dir", $baseTime.AddMinutes(10 + [int]($change -eq 'remove')))
        if ($change -ne 'nested') {
            Assert-NoWrite $reader
            if ($bundled -and (Get-FastGitTraceValue $trace 'directory/borrowed') -eq 1) {
                throw "Borrowed a dirty directory view after $change"
            }
        }
        Assert-UntrackedStatus "Publish $change"
        if ($change -ne 'nested' -and ![Linq.Enumerable]::SequenceEqual(
            [IO.File]::ReadAllBytes($index), [IO.File]::ReadAllBytes($reference.GIT_INDEX_FILE))) {
            throw "Index differs from Git after $change"
        }
        # Restore immediately after removal, before any read of the new index.
        if ($change -ne 'remove') { Assert-UntrackedStatus "Confirm $change" -Hot }
        [IO.File]::Copy($saved, $reference.GIT_INDEX_FILE, $true)
        [IO.File]::Copy($saved, "$index.lock")
        [IO.File]::Move("$index.lock", $index, $true)
        if ($change -eq 'nested') {
            Write-FixtureFile sub/sibling.txt sibling
            [IO.Directory]::SetLastWriteTimeUtc("$repo/sub", $baseTime.AddMinutes(12))
        }
        Assert-UntrackedStatus "Restore before $change"
        Assert-UntrackedStatus "Settled after $change" -Hot
    }

    # Git can stop at the first visible file but must retain later cached siblings.
    foreach ($group in 'g0', 'g1', 'g2') {
        foreach ($leaf in 'a', 'p1', 'Z') {
            $dir = "Build/$group/$leaf"
            [void][IO.Directory]::CreateDirectory("$repo/$dir")
            Write-FixtureFile "$dir/cache.ignored" ignored
            [IO.Directory]::SetLastWriteTimeUtc("$repo/$dir", $baseTime)
        }
        [IO.Directory]::SetLastWriteTimeUtc("$repo/Build/$group", $baseTime)
    }
    [IO.Directory]::SetLastWriteTimeUtc("$repo/Build", $baseTime)
    [IO.Directory]::SetLastWriteTimeUtc($repo, $baseTime.AddMinutes(13))
    Assert-UntrackedStatus 'Ignored tree'
    Assert-UntrackedStatus 'Warm ignored tree' -Hot

    # UNTR visits Z before a, unlike NTFS. Refresh Z before stopping at a.
    Write-FixtureFile Build/g1/Z/new.ignored ignored
    Write-FixtureFile Build/g1/a/output.txt visible
    foreach ($leaf in 'a', 'Z') {
        [IO.Directory]::SetLastWriteTimeUtc("$repo/Build/g1/$leaf", $baseTime.AddMinutes(14))
    }
    Assert-UntrackedStatus 'Visible file in ignored tree'
    Assert-UntrackedStatus 'Warm visible file' -Hot
    [IO.File]::Delete("$repo/Build/g1/a/output.txt")
    [IO.Directory]::SetLastWriteTimeUtc("$repo/Build/g1/a", $baseTime.AddMinutes(15))
    # Only the root, Build, g1 and a need a visit after the early stop.
    Assert-UntrackedStatus 'Removed visible file' -MaxVisits 4
    Assert-UntrackedStatus 'Warm ignored tree after removal' -Hot

    if (!$bundled) { return }
    foreach ($dir in 'loose/child', 'Build/a', 'Build/z') {
        [void][IO.Directory]::CreateDirectory("$repo/$dir")
    }
    Write-FixtureFile loose/child/visible visible
    foreach ($dir in 'loose/child', 'loose', 'Build/a', 'Build/z', 'Build', '.') {
        [IO.Directory]::SetLastWriteTimeUtc("$repo/$dir", $baseTime.AddMinutes(16))
    }
    Assert-UntrackedStatus 'Folded directory'
    if (!(Get-UntrackedCache).Contains("loose/`0")) { throw 'Missing folded loose/ in UNTR' }
    Assert-UntrackedStatus 'Warm folded directory' -Hot
    [IO.File]::Delete("$repo/loose/child/visible")
    [IO.Directory]::SetLastWriteTimeUtc("$repo/loose/child", $baseTime.AddMinutes(17))
    # Stock Git can trust a stale UNTR node. Compare both readers with the disk.
    function Assert-ReopenedStatus([string]$Context) {
        $expected = Invoke-Program $git ($uncached + $command)
        Assert-ProgramEqual (Invoke-RefreshGit $command 0 1) $expected $Context
        $reread = Invoke-Program $git (@('--no-optional-locks') + $command)
        Assert-ProgramEqual $reread $expected "Stock Git after $Context"
        if (!(Get-UntrackedCache).Contains("cached.txt`0")) { throw "Lost sub/ in UNTR after $Context" }
    }
    Assert-ReopenedStatus 'Removed last visible child'

    [IO.Directory]::Delete("$repo/loose/child")
    $stamp = [IO.Directory]::GetLastWriteTimeUtc("$repo/other/deep")
    foreach ($mode in 'normal', 'all') {
        $command = '-c', 'core.checkStat=minimal', '-c', "status.showUntrackedFiles=$mode",
            'status', '--porcelain=v1', '-z'
        # An empty directory disappears in normal mode. In all mode its
        # visible child must give way to the nested repository and back.
        if ($mode -eq 'all') { Write-FixtureFile loose/visible visible }
        [IO.Directory]::SetLastWriteTimeUtc("$repo/loose", $baseTime.AddMinutes(18))
        Assert-ReopenedStatus "Prepare $mode"
        $null = Invoke-Program $client $command
        $store = "$sandbox/nested-$mode"
        $null = Invoke-Program $git @('init', '-q', '--template=', '--separate-git-dir', $store, 'loose')
        [IO.Directory]::SetLastWriteTimeUtc("$repo/loose", $baseTime.AddMinutes(19))
        Assert-ReopenedStatus "$mode nested repository"

        # Only the external HEAD changes. The worktree watch sees no edit.
        $head = [IO.File]::ReadAllText("$store/HEAD")
        [IO.File]::WriteAllText("$store/HEAD", "invalid`n")
        Assert-ReopenedStatus "$mode invalid external HEAD"
        [IO.File]::WriteAllText("$store/HEAD", $head)
        Assert-ReopenedStatus "$mode restored external HEAD"
        [IO.File]::Delete("$repo/loose/.git")
        [IO.Directory]::SetLastWriteTimeUtc("$repo/loose", $baseTime.AddMinutes(20))
        Assert-ReopenedStatus "$mode ordinary directory"

        # Keep the cached stat of a directory containing a tracked anchor.
        Write-FixtureFile other/deep/visible visible
        [IO.Directory]::SetLastWriteTimeUtc("$repo/other/deep", $stamp)
        Assert-ReopenedStatus "$mode add with restored mtime"
        [IO.File]::Delete("$repo/other/deep/visible")
        [IO.Directory]::SetLastWriteTimeUtc("$repo/other/deep", $stamp)
        Assert-ReopenedStatus "$mode remove with restored mtime"

        if ($mode -eq 'normal') {
            # Both Git and NTFS order a before z. A stale entry for a
            # makes stock Git warn even though it still reports Build/.
            [IO.Directory]::Delete("$repo/Build/a")
            Write-FixtureFile Build/z/visible visible
            [IO.Directory]::SetLastWriteTimeUtc("$repo/Build/z", $baseTime.AddMinutes(21))
            [IO.Directory]::SetLastWriteTimeUtc("$repo/Build", $baseTime.AddMinutes(16))
            Assert-ReopenedStatus 'Deleted sibling before early stop'
        }
    }

    # Invalidate the earlier -uall view. Reopen the collapsed a/ path
    # and the directory replacing a tracked file, but retain sub/.
    [void][IO.Directory]::CreateDirectory("$repo/other/deep/a/child")
    Write-FixtureFile other/deep/a.txt sibling
    Write-FixtureFile other/deep/a/child/.gitignore '*.tmp'
    Write-FixtureFile other/deep/a/child/hidden.tmp hidden
    Write-FixtureFile other/deep/a/child/visible visible
    [IO.File]::Move("$repo/dirty.txt", "$repo/dirty.txt.bak")
    [void][IO.Directory]::CreateDirectory("$repo/dirty.txt")
    Write-FixtureFile dirty.txt/new visible
    foreach ($dir in 'other/deep/a/child', 'other/deep/a', 'other/deep', 'other', 'dirty.txt', '.') {
        [IO.Directory]::SetLastWriteTimeUtc("$repo/$dir", $baseTime.AddMinutes(22))
    }
    $command = 'status', '-sb', '-unormal'
    [IO.File]::Copy($index, $reference.GIT_INDEX_FILE, $true)
    Assert-UntrackedStatus 'Prepare normal view for -uall'
    if (!(Get-UntrackedCache).Contains("a/`0")) { throw 'Missing folded a/ in UNTR' }
    Assert-UntrackedStatus 'Warm normal view for -uall' -Hot
    $expanded = Invoke-Program $git ($uncached + $status)
    Assert-ProgramEqual (Invoke-Program $git $readOnly) $expanded 'Stock -uall without UNTR'
    $beforeRead = Get-Stats
    foreach ($pass in 1, 2) {
        Assert-NoWrite $readOnly
        $afterRead = Get-Stats
        if ($beforeRead.overflows -eq $afterRead.overflows -and
            (($beforeRead.journal -and $afterRead.journal) -or [IO.DriveInfo]::new($repo).DriveFormat -eq 'NTFS')) {
            $borrowed = Get-FastGitTraceValue $trace 'directory/borrowed'
            $reused = Get-FastGitTraceValue $trace 'directory/reused'
            if ($borrowed -ne 1 -or $reused -lt 1 -or
                $null -ne (Get-FastGitTraceValue $trace 'directory/hit') -or
                $null -ne (Get-FastGitTraceValue $trace 'directory/published') -or
                $null -ne (Get-FastGitTraceValue $trace 'directory/prefetched')) {
                throw "Expected read-only -uall reuse on pass $pass. Borrowed [$borrowed], reused [$reused]"
            }
        }
    }
    Assert-UntrackedStatus 'Writable normal view after -uall' -Hot
}

function Test-UntrackedWrite {
    # A read-only walk can see a change without publishing it to UNTR.
    # A later writable status must still let Git refresh that extension.
    foreach ($locked in $false, $true) {
        if ($locked) { [IO.File]::Delete("$repo/sub/fresh.txt") }
        else { Write-FixtureFile sub/fresh.txt fresh 7 }
        [IO.Directory]::SetLastWriteTimeUtc("$repo/sub", $baseTime.AddMinutes(7 + [int]$locked))
        $initial = Get-UntrackedCache
        $reference = @{ GIT_INDEX_FILE = "$sandbox/reference.index" }
        [IO.File]::Copy($index, $reference.GIT_INDEX_FILE, $true)
        $expected = Invoke-Program $git $status -Environment $reference
        $updated = Get-UntrackedCache $reference.GIT_INDEX_FILE
        if ($initial.Equals($updated) -or $updated.Contains("fresh.txt`0") -eq $locked) {
            throw 'Stock Git did not update the UNTR fixture'
        }
        if ($locked) {
            $gate = [IO.File]::Open("$index.lock", 'CreateNew', 'Write', 'ReadWrite, Delete')
            try { $warm = Invoke-RefreshGit $status 0 0 }
            finally {
                $gate.Dispose()
                [IO.File]::Delete("$index.lock")
            }
        } else {
            $warm = Invoke-RefreshGit $readOnly 0 0
        }
        Assert-ProgramEqual $warm $expected 'Read without an index lock'
        if (!$locked) {
            $keep = @('-c', 'feature.manyFiles=false', '-c', 'core.untrackedCache=keep') + $status
            Assert-ProgramEqual (Invoke-RefreshGit $keep 0 0) $expected 'Keep existing UNTR'
        }
        if (!$initial.Equals((Get-UntrackedCache))) { throw 'Read changed UNTR without a lock' }
        Assert-ProgramEqual (Invoke-RefreshGit $status 0 1) $expected 'Writable status after read'
        if (!$updated.Equals((Get-UntrackedCache))) { throw 'Writable status left UNTR stale' }
    }

    # Changing the configured mode replaces Git's UNTR tree even though
    # neither the tracked entries nor the worktree changed.
    foreach ($mode in 'normal', 'all', 'normal') {
        $command = '-c', "status.showUntrackedFiles=$mode", 'status', '--porcelain=v1', '-z'
        [IO.File]::Copy($index, $reference.GIT_INDEX_FILE, $true)
        $expected = Invoke-Program $git $command -Environment $reference
        $updated = Get-UntrackedCache $reference.GIT_INDEX_FILE
        Assert-ProgramEqual (Invoke-RefreshGit $command 0 1) $expected "UNTR switch to $mode"
        if (!$updated.Contains("cached.txt`0") -or !$updated.Equals((Get-UntrackedCache))) {
            throw "Switching to $mode did not rebuild the active UNTR tree"
        }
    }
}

$sandbox = New-TestSandbox
$directories = @()
try {
    $trace = "$sandbox/refresh.jsonl".Replace('\', '/')
    foreach ($variant in 'clean', 'plain', 'extensions', 'untracked', 'lfs') {
        $repo = "$sandbox/$variant"
        $index = "$repo/.git/index"
        if ($bundled) { $directories += $repo }
        [void][IO.Directory]::CreateDirectory($repo)
        $null = Invoke-Program $git @('init', '-q', '--object-format=sha1', '-b', 'main')
        # Replace the value written by init. The other settings are new.
        $null = Invoke-Program $git @('config', 'core.filemode', 'false')
        $config = @(
            '[user]', 'name=FastGit Test', 'email=test@example.invalid'
            '[core]', 'autocrlf=false'
            "fsmonitor=$($variant -eq 'extensions')"
            "untrackedCache=$($variant -in 'extensions', 'untracked')"
        )
        if ($variant -eq 'clean') {
            $config += 'ignoreStat=false', 'preloadIndex=false'
        } elseif ($variant -eq 'plain') {
            $config += 'ignoreStat=false', 'preloadIndex=true'
        } elseif ($variant -eq 'extensions') {
            $config += '[index]', 'version=4', 'skipHash=true', 'threads=2', 'recordEndOfIndexEntries=true'
        } elseif ($variant -eq 'untracked') {
            $config += '[status]', 'showUntrackedFiles=all'
            [void][IO.Directory]::CreateDirectory("$repo/.git/info")
            [void][IO.Directory]::CreateDirectory("$repo/sub")
            Write-FixtureFile .git/info/exclude '*.ignored'
            Write-FixtureFile sub/.gitignore '*.tmp'
        }
        [IO.File]::AppendAllText("$repo/.git/config", ($config -join "`n") + "`n")
        if ($variant -eq 'lfs') {
            if ((Invoke-Program $git @('lfs', 'version') -ExpectedExit -1).ExitCode -ne 0) {
                Write-Warning 'Git LFS not available, skipping LFS refresh checks.'
                continue
            }
            $null = Invoke-Program $git @('lfs', 'install', '--local', '--skip-repo')
            Write-FixtureFile .gitattributes '*.asset filter=lfs diff=lfs merge=lfs -text'
            Write-FixtureFile map.asset 'data-'
        }
        Write-FixtureFile refresh.txt clean
        if ($variant -eq 'clean') {
            $null = Invoke-Program $Git @('add', '--', 'refresh.txt')
            $null = Invoke-Program $Git @('config', 'core.ignoreStat', 'true')
        } else {
            Write-FixtureFile dirty.txt clean
            Write-FixtureFile partial.txt base1
            $null = Invoke-Program $git @('add', '-A')
            $null = Invoke-Program $git @('commit', '-qm', 'initial')
            Write-FixtureFile partial.txt stage 1
            $null = Invoke-Program $git @('add', '--', 'partial.txt')
        }
        $staged = Invoke-Program $git $stage
        if ($bundled) { $null = Invoke-Program $Exe @('self', 'start') }
        if ($bundled -and $variant -eq 'plain') { Test-PreloadedAssumeValid }
        if ($variant -eq 'extensions') {
            $null = Invoke-Program $git @('status', '--porcelain=v2', '-unormal')
            Assert-Extensions -WithMonitor
        }
        if ($variant -ne 'clean') {
            Write-FixtureFile partial.txt dirty 2
            Write-FixtureFile dirty.txt dirty 2
            Write-FixtureFile untracked.txt new 2
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(2))
        }

        if ($variant -eq 'clean') {
            Test-CleanRefresh
        } elseif ($variant -eq 'plain') {
            Assert-NoWrite $readOnly
            # Deny file creation only on this temporary .git directory.
            $dir = [IO.DirectoryInfo]::new("$repo/.git")
            $test = [IO.FileSystemAclExtensions]::GetAccessControl($dir)
            $access = [Security.AccessControl.AccessControlSections]::Access
            $saved = $test.GetSecurityDescriptorSddlForm($access)
            $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
            $rule = [Security.AccessControl.FileSystemAccessRule]::new(
                $sid, 'CreateFiles', 'None', 'None', 'Deny')
            $test.AddAccessRule($rule)
            try {
                [IO.FileSystemAclExtensions]::SetAccessControl($dir, $test)
                Assert-NoWrite $status
                Assert-NoWrite $refresh -ExitCode 128
            } finally {
                $test.SetSecurityDescriptorSddlForm($saved, $access)
                [IO.FileSystemAclExtensions]::SetAccessControl($dir, $test)
            }
            [IO.File]::WriteAllText("$index.lock", 'other writer')
            try {
                # 零超时保留原生 Git 的即时锁冲突行为. 默认等待与自动回收另见 Lock.ps1.
                $noWait = @{ FASTGIT_LOCK_TIMEOUT_MS = '0' }
                Assert-NoWrite $status -Environment $noWait
                Assert-NoWrite $refresh -ExitCode 128 -Environment $noWait
                Assert-NoWrite @('update-index', '--really-refresh', '-q') -ExitCode 128 -Environment $noWait
                if ([IO.File]::ReadAllText("$index.lock") -cne 'other writer') { throw 'External index.lock changed' }
            } finally {
                [IO.File]::Delete("$index.lock")
            }
            Assert-Refresh $status
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(3))
            if ($bundled) { $watch = Get-Stats }
            Assert-Refresh $refresh -ExitCode 1
            if ($bundled -and (!$watch.watching -or (Get-Stats).writerChecks -ne ($watch.writerChecks + 1))) {
                throw 'Expected one native writer check during explicit refresh'
            }
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(4))
            Assert-Refresh @('update-index', '-q', '--refresh')

            # Git rewrites even unchanged index bytes on EINVAL with --really-refresh.
            Assert-Refresh @('update-index', '-qq', '--really-refresh', '--') -RewriteOnly

            # 显式刷新不受 --no-optional-locks 抑制. --really-refresh 还会清除已改文件的 assume-valid.
            $null = Invoke-Program $git @('update-index', '--assume-unchanged', '--', 'dirty.txt')
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(5))
            Assert-Refresh (@('--no-optional-locks') + $refresh) -ExitCode 1
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(6))
            Assert-Refresh @('update-index', '--really-refresh') -ExitCode 1

            # 同长改写后, 令 dirty.txt 的时间同时匹配旧条目和 index. 刷新别的文件不能掩盖它.
            [IO.File]::SetLastWriteTimeUtc("$repo/dirty.txt", $baseTime)
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(7))
            [IO.File]::SetLastWriteTimeUtc($index, $baseTime)
            Assert-Refresh $status

            # 刷新回调只采纳此前的参数. 忽略已确认的缺失仍须报告内容变化.
            [IO.File]::Delete("$repo/partial.txt")
            Write-FixtureFile dirty.txt changed 8
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(8))
            Assert-Refresh @('update-index', '--ignore-missing', '--unmerged', '--ignore-submodules',
                '--refresh', '-q', '--no-ignore-missing', '--') -ExitCode 1
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(9))
            Assert-Refresh @('update-index', '--ignore-missing', '--no-ignore-missing', '--no-unmerged',
                '--no-ignore-submodules', '--really-refresh', '--ignore-missing', '--') -ExitCode 1
            [IO.File]::Delete("$repo/dirty.txt")
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(10))
            Assert-Refresh @('update-index', '--ignore-missing', '--refresh', '--')

            # 同一缺失路径超过 MAX_PATH 时, Git 只在 core.longpaths 启用后忽略它.
            $longName = 'x' * 220 + '.txt'
            Write-FixtureFile $longName clean
            $null = Invoke-Program $git @('-c', 'core.longpaths=true', 'add', '--', $longName)
            $staged = Invoke-Program $git $stage
            [IO.File]::Delete("$repo/$longName")
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(11))
            Assert-Refresh @('update-index', '--ignore-missing', '--refresh') -ExitCode 1
            $null = Invoke-Program $git @('config', 'core.longpaths', 'true')
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(12))
            Assert-Refresh @('update-index', '--ignore-missing', '--refresh')

            # 由 Git 按回调当时的标记处理被普通文件替换的 gitlink.
            $head = [Text.Encoding]::UTF8.GetString((Invoke-Program $git @('rev-parse', 'HEAD')).Stdout).Trim()
            $null = Invoke-Program $git @('update-index', '--add', '--cacheinfo', "160000,$head,link")
            Write-FixtureFile .gitmodules "[submodule `"link`"]`npath = link`nurl = ./link`n"
            $null = Invoke-Program $git @('config', 'submodule.link.ignore', 'all')
            Write-FixtureFile link blocked
            $staged = Invoke-Program $git $stage
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(13))
            Assert-Refresh @('update-index', '--ignore-missing', '--ignore-submodules', '--refresh')
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(14))
            Assert-Refresh @('update-index', '--ignore-missing', '--no-ignore-submodules',
                '--refresh', '--ignore-submodules') -ExitCode 1
            $null = Invoke-Program $git @('update-index', '--force-remove', '--', 'link')

            # Git reports ENOTDIR when a file has replaced a tracked path's parent.
            [void][IO.Directory]::CreateDirectory("$repo/parent")
            Write-FixtureFile parent/child.txt clean
            $null = Invoke-Program $git @('add', '--', 'parent/child.txt')
            $staged = Invoke-Program $git $stage
            [IO.File]::Delete("$repo/parent/child.txt")
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(15))
            Assert-Refresh @('update-index', '--ignore-missing', '--really-refresh')
            [IO.Directory]::Delete("$repo/parent")
            Write-FixtureFile parent blocked
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(16))
            Assert-Refresh @('update-index', '--ignore-missing', '--refresh') -ExitCode 1

            # -q 不屏蔽未合并项. --unmerged 也只对后续刷新生效.
            $oid = [Text.Encoding]::UTF8.GetString((Invoke-Program $git @('rev-parse', ':dirty.txt')).Stdout).Trim()
            $stages = foreach ($n in 1..3) { "100644 $oid $n`tconflict`n" }
            $null = Invoke-Program $git @('update-index', '--index-info') `
                -StdinBytes ([Text.Encoding]::UTF8.GetBytes((-join $stages)))
            $staged = Invoke-Program $git $stage
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(17))
            Assert-Refresh @('update-index', '-zq', '--refresh', '--unmerged') -ExitCode 1
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(18))
            Assert-Refresh @('update-index', '-q', '--unmerged', '--refresh')
        } elseif ($variant -eq 'extensions') {
            Assert-Refresh $status
            Assert-Extensions -WithMonitor
            # 原生 Git 回读 FSMN 和 UNTR 时, 应看见新目录并丢掉已删除的路径.
            [IO.File]::Delete("$repo/untracked.txt")
            [void][IO.Directory]::CreateDirectory("$repo/added")
            Write-FixtureFile added/new.txt new 3
            $normal = @('status', '--porcelain=v2', '-z', '-unormal')
            $expected = Invoke-Program $git ($uncached + $normal)
            Assert-ProgramEqual (Invoke-Program $git $normal) $expected 'Git rebuilding UNTR and FSMN'
            Assert-Extensions -WithMonitor
        } elseif ($variant -eq 'untracked') {
            $subTime = $baseTime.AddMinutes(5)
            Write-FixtureFile sub/cached.txt new 2
            [IO.Directory]::SetLastWriteTimeUtc("$repo/sub", $subTime)
            [IO.Directory]::SetLastWriteTimeUtc($repo, $baseTime)
            $null = Invoke-Program $git $status
            $cache = Get-UntrackedCache
            if (!$cache.Contains("cached.txt`0")) { throw 'Git did not populate the UNTR subtree' }
            [IO.File]::SetLastWriteTimeUtc($index, $subTime.AddSeconds(1))
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(3))
            Assert-Refresh $status
            if (!$cache.Equals((Get-UntrackedCache))) { throw 'Safe UNTR changed during refresh' }

            # 仅子目录与旧 index 同秒. 新文件不改变缓存的目录时间, 推进 index 后仍须可见.
            [IO.File]::SetLastWriteTimeUtc($index, $subTime)
            Write-FixtureFile sub/added.txt new 4
            [IO.Directory]::SetLastWriteTimeUtc("$repo/sub", $subTime)
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(4))
            Assert-Refresh $status
            $expectedCache = Get-UntrackedCache "$sandbox/reference.index"
            if (!$expectedCache.Contains("added.txt`0") -or !$expectedCache.Equals((Get-UntrackedCache))) {
                throw 'Racy UNTR subtree did not match the refreshed Git index'
            }
            Test-UntrackedWrite

            # 显式刷新不应依赖 status 的显示选项解析.
            $null = Invoke-Program $git @('config', 'status.showUntrackedFiles', 'yes')
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(6))
            Assert-Refresh $refresh -ExitCode 1
            Test-UntrackedTransitions
        } else {
            $blob = Invoke-Program $git @('cat-file', 'blob', ':map.asset')
            if (![Text.Encoding]::UTF8.GetString($blob.Stdout).StartsWith('version https://git-lfs.github.com/spec/v1')) {
                throw 'LFS fixture did not stage a pointer'
            }
            [IO.File]::SetLastWriteTimeUtc("$repo/map.asset", $baseTime.AddMinutes(2))
            Assert-Refresh $status
            Write-FixtureFile map.asset 'data+' 3
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(3))
            Assert-Refresh $status
            if ([IO.File]::ReadAllText("$repo/map.asset") -cne 'data+') { throw 'LFS worktree content changed' }
        }
        if (!$bundled) {
            $stats = Invoke-Program $Exe @('self', 'stats', '--json') -Environment $settings
            if (([Text.Encoding]::UTF8.GetString($stats.Stdout) | ConvertFrom-Json).running) {
                throw "Standalone refresh started a daemon for $variant"
            }
        }
        Write-Host "Native index refresh passed ($variant)."
    }
} finally {
    try {
        if (Test-Path -LiteralPath "$sandbox/extensions/.git") {
            $null = Invoke-Program $git @('fsmonitor--daemon', 'stop') "$sandbox/extensions" -ExpectedExit -1
        }
    } finally {
        Remove-TestSandbox $directories
    }
}
