#requires -Version 7.2
param(
    [string]$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Exe = (Get-Item -LiteralPath $Exe).FullName
$git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$status = @('status', '--porcelain=v2', '-z', '--untracked-files=all')
$readOnly = @('--no-optional-locks') + $status
$uncached = @('--no-optional-locks', '-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false')
$refresh = @('update-index', '--refresh')
$stage = @('ls-files', '--stage', '-z')
$debugEntries = @('-c', 'core.fsmonitor=false', 'ls-files', '--debug')
# 整秒且早于 index 写入, 不依赖 Sleep 跨越文件系统的时间精度.
$baseTime = [DateTimeOffset]::FromUnixTimeSeconds([DateTimeOffset]::UtcNow.AddHours(-1).ToUnixTimeSeconds()).UtcDateTime

function Write-FixtureFile([string]$Name, [string]$Content, [int]$Minute = 0) {
    [IO.File]::WriteAllText("$repo/$Name", $Content)
    [IO.File]::SetLastWriteTimeUtc("$repo/$Name", $baseTime.AddMinutes($Minute))
}

function Assert-NoWrite([string[]]$Arguments, [int]$ExitCode = 0, [hashtable]$Environment = @{}) {
    $original = [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $before = Get-Stats
    $actual = Invoke-Program $Exe $Arguments -ExpectedExit $ExitCode -Environment $Environment
    $after = Get-Stats
    if ($before.pid -ne $after.pid -or $before.indexWrites -ne $after.indexWrites -or
        $mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
        $original -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))) {
        throw "Unexpected index write or daemon restart for $Arguments"
    }
    $expected = Invoke-Program $git $Arguments -ExpectedExit $ExitCode
    Assert-ProgramEqual $actual $expected "$variant $Arguments"
}

function Assert-Refresh([string[]]$Arguments, [int]$ExitCode = 0, [switch]$RequireWriter,
    [switch]$RequireNative, [switch]$RewriteOnly) {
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

    $before = Get-Stats
    $actual = Invoke-Program $Exe $Arguments -ExpectedExit $ExitCode
    $after = Get-Stats
    $context = "$variant $Arguments"
    Assert-ProgramEqual $actual $expected $context
    if ($RequireWriter -and ($before.pid -ne $after.pid -or $after.forwarded -ne $before.forwarded -or
        $after.indexWrites -ne ($before.indexWrites + 1))) {
        throw "Expected one autonomous index write for $context, got $($before.indexWrites) -> $($after.indexWrites)"
    }
    if ($RequireNative -and ($before.pid -ne $after.pid -or $after.indexWrites -ne $before.indexWrites -or
        $after.forwarded -ne $before.forwarded + 1)) {
        throw "Expected native fallback before writing for $context"
    }
    if ($RewriteOnly -and $mtime -eq [IO.File]::GetLastWriteTimeUtc($index)) {
        throw "Expected forced index rewrite for $context"
    }
    if ([IO.File]::Exists("$index.lock")) { throw "Leaked index.lock after $context" }
    # Git 自己回读每项 stat, 暂存 OID 和工作区状态. 不要求 Git 重建的扩展逐字节相同.
    Assert-ProgramEqual (Invoke-Program $git $debugEntries) $expectedEntries "$context stat"
    Assert-ProgramEqual (Invoke-Program $git $stage) $staged "$context staged entries"
    Assert-ProgramEqual (Invoke-Program $git $readOnly) $expectedStatus "$context worktree"
    $null = Invoke-Program $Exe @('self', 'index', 'verify')
}

function Assert-Extensions([switch]$WithMonitor) {
    $result = Invoke-Program $Exe @('self', 'index', 'inspect', '--json')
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

function Get-UntrackedCache {
    # Latin1 让每个字节对应一个字符, 用 ordinal 比较包含 NUL 的完整扩展.
    $raw = [IO.File]::ReadAllBytes($index)
    $bytes = [Text.Encoding]::Latin1.GetString($raw)
    $offset = $bytes.IndexOf('UNTR', [StringComparison]::Ordinal)
    if ($offset -lt 0) { throw 'Missing index extension UNTR' }
    $length = [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($raw, $offset + 4))
    $bytes.Substring($offset + 8, $length)
}

$sandbox = New-TestSandbox
$directories = @()
try {
    foreach ($variant in 'plain', 'extensions', 'untracked', 'lfs') {
        $repo = "$sandbox/$variant"
        $index = "$repo/.git/index"
        $directories += $repo
        [void][IO.Directory]::CreateDirectory($repo)
        $null = Invoke-Program $git @('init', '-q', '--object-format=sha1', '-b', 'main')
        $config = @{
            'user.name' = 'FastGit Test'
            'user.email' = 'test@example.invalid'
            'core.autocrlf' = 'false'
            'core.filemode' = 'false'
            'core.fsmonitor' = 'false'
            'core.untrackedCache' = 'false'
        }
        if ($variant -eq 'extensions') {
            $config['index.version'] = '4'
            $config['index.skipHash'] = 'true'
            $config['index.threads'] = '2'
            $config['index.recordEndOfIndexEntries'] = 'true'
            $config['core.untrackedCache'] = 'true'
            $config['core.fsmonitor'] = 'true'
        } elseif ($variant -eq 'untracked') {
            $config['core.untrackedCache'] = 'true'
            $config['status.showUntrackedFiles'] = 'all'
            [void][IO.Directory]::CreateDirectory("$repo/.git/info")
            [void][IO.Directory]::CreateDirectory("$repo/sub")
            Write-FixtureFile .git/info/exclude '*.ignored'
            Write-FixtureFile sub/.gitignore '*.tmp'
        }
        foreach ($item in $config.GetEnumerator()) {
            $null = Invoke-Program $git @('config', $item.Key, $item.Value)
        }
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
        Write-FixtureFile dirty.txt clean
        Write-FixtureFile partial.txt base1
        $null = Invoke-Program $git @('add', '-A')
        $null = Invoke-Program $git @('commit', '-qm', 'initial')
        Write-FixtureFile partial.txt stage 1
        $null = Invoke-Program $git @('add', '--', 'partial.txt')
        $staged = Invoke-Program $git $stage
        $null = Invoke-Program $Exe @('self', 'start')
        if ($variant -eq 'extensions') {
            $null = Invoke-Program $git @('status', '--porcelain=v2', '-unormal')
            Assert-Extensions -WithMonitor
        }
        Write-FixtureFile partial.txt dirty 2
        Write-FixtureFile dirty.txt dirty 2
        Write-FixtureFile untracked.txt new 2
        [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(2))

        if ($variant -eq 'plain') {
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
            Assert-Refresh $status -RequireWriter
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(3))
            Assert-Refresh $refresh -ExitCode 1 -RequireWriter
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(4))
            Assert-Refresh @('update-index', '-q', '--refresh') -RequireWriter

            # Git rewrites even unchanged index bytes on EINVAL with --really-refresh.
            Assert-Refresh @('update-index', '-qq', '--really-refresh', '--') -RewriteOnly -RequireNative

            # 显式刷新不受 --no-optional-locks 抑制. --really-refresh 还会清除已改文件的 assume-valid.
            $null = Invoke-Program $git @('update-index', '--assume-unchanged', '--', 'dirty.txt')
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(5))
            Assert-Refresh (@('--no-optional-locks') + $refresh) -ExitCode 1 -RequireNative
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(6))
            Assert-Refresh @('update-index', '--really-refresh') -ExitCode 1 -RequireNative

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
                '--refresh', '-q', '--no-ignore-missing', '--') -ExitCode 1 -RequireWriter
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(9))
            Assert-Refresh @('update-index', '--ignore-missing', '--no-ignore-missing', '--no-unmerged',
                '--no-ignore-submodules', '--really-refresh', '--ignore-missing', '--') -ExitCode 1 -RequireWriter
            [IO.File]::Delete("$repo/dirty.txt")
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(10))
            Assert-Refresh @('update-index', '--ignore-missing', '--refresh', '--') -RequireWriter

            # 同一缺失路径超过 MAX_PATH 时, Git 只在 core.longpaths 启用后忽略它.
            $longName = 'x' * 220 + '.txt'
            Write-FixtureFile $longName clean
            $null = Invoke-Program $git @('-c', 'core.longpaths=true', 'add', '--', $longName)
            $staged = Invoke-Program $git $stage
            [IO.File]::Delete("$repo/$longName")
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(11))
            Assert-Refresh @('update-index', '--ignore-missing', '--refresh') -ExitCode 1 -RequireNative
            $null = Invoke-Program $git @('config', 'core.longpaths', 'true')
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(12))
            Assert-Refresh @('update-index', '--ignore-missing', '--refresh') -RequireWriter

            # 由 Git 按回调当时的标记处理被普通文件替换的 gitlink.
            $head = [Text.Encoding]::UTF8.GetString((Invoke-Program $git @('rev-parse', 'HEAD')).Stdout).Trim()
            $null = Invoke-Program $git @('update-index', '--add', '--cacheinfo', "160000,$head,link")
            Write-FixtureFile .gitmodules "[submodule `"link`"]`npath = link`nurl = ./link`n"
            $null = Invoke-Program $git @('config', 'submodule.link.ignore', 'all')
            Write-FixtureFile link blocked
            $staged = Invoke-Program $git $stage
            $gitlinkScans = (Get-Stats).statScans
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(13))
            Assert-Refresh @('update-index', '--ignore-missing', '--ignore-submodules', '--refresh') -RequireNative
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(14))
            Assert-Refresh @('update-index', '--ignore-missing', '--no-ignore-submodules',
                '--refresh', '--ignore-submodules') -ExitCode 1 -RequireNative
            if ((Get-Stats).statScans -ne $gitlinkScans) { throw 'Scanned before native gitlink refresh' }
            $null = Invoke-Program $git @('update-index', '--force-remove', '--', 'link')

            # Git reports ENOTDIR when a file has replaced a tracked path's parent.
            [void][IO.Directory]::CreateDirectory("$repo/parent")
            Write-FixtureFile parent/child.txt clean
            $null = Invoke-Program $git @('add', '--', 'parent/child.txt')
            $staged = Invoke-Program $git $stage
            [IO.File]::Delete("$repo/parent/child.txt")
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(15))
            Assert-Refresh @('update-index', '--ignore-missing', '--really-refresh') -RequireWriter
            [IO.Directory]::Delete("$repo/parent")
            Write-FixtureFile parent blocked
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(16))
            Assert-Refresh @('update-index', '--ignore-missing', '--refresh') -ExitCode 1 -RequireNative

            # -q 不屏蔽未合并项. --unmerged 也只对后续刷新生效.
            $oid = [Text.Encoding]::UTF8.GetString((Invoke-Program $git @('rev-parse', ':dirty.txt')).Stdout).Trim()
            $stages = foreach ($n in 1..3) { "100644 $oid $n`tconflict`n" }
            $null = Invoke-Program $git @('update-index', '--index-info') `
                -StdinBytes ([Text.Encoding]::UTF8.GetBytes((-join $stages)))
            $staged = Invoke-Program $git $stage
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(17))
            Assert-Refresh @('update-index', '-zq', '--refresh', '--unmerged') -ExitCode 1 -RequireNative
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(18))
            Assert-Refresh @('update-index', '-q', '--unmerged', '--refresh') -RequireNative
        } elseif ($variant -eq 'extensions') {
            Assert-Refresh $status
            Assert-Extensions
            # 写入器可令 FSMN 失效. 后续原生 Git 重建时应能看见新目录, 也应丢掉已删除的路径.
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
            Assert-Refresh $status -RequireWriter
            if (!$cache.Equals((Get-UntrackedCache))) { throw 'Safe UNTR changed during refresh' }

            # 仅子目录与旧 index 同秒. 新文件不改变缓存的目录时间, 推进 index 后仍须可见.
            [IO.File]::SetLastWriteTimeUtc($index, $subTime)
            Write-FixtureFile sub/added.txt new 4
            [IO.Directory]::SetLastWriteTimeUtc("$repo/sub", $subTime)
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(4))
            Assert-Refresh $status -RequireWriter
            if (!(Get-UntrackedCache).EndsWith(".gitignore`0`0", [StringComparison]::Ordinal)) {
                throw 'Expected an empty UNTR tree after a racy directory refresh'
            }

            # 显式刷新不应依赖 status 的显示选项解析.
            $null = Invoke-Program $git @('config', 'status.showUntrackedFiles', 'yes')
            [IO.File]::SetLastWriteTimeUtc("$repo/refresh.txt", $baseTime.AddMinutes(6))
            Assert-Refresh $refresh -ExitCode 1 -RequireWriter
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
        Write-Host "Refresh passed ($variant). Daemon index writes: $((Get-Stats).indexWrites)"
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
