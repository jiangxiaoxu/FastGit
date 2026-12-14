#requires -Version 7.2
param(
    [string]$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$Exe = (Get-Item -LiteralPath $Exe).FullName
$git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
. "$PSScriptRoot/Commands.ps1"
$sandbox = New-TestSandbox
$repo = "$sandbox/主仓库 with spaces"
$linked = "$sandbox/linked worktree"
$readOnly = @('--no-optional-locks', 'status', '--porcelain=v2', '-z', '--untracked-files=all')
$comparisons = 0

function Assert-Parity {
    param(
        [string[]]$Arguments, [string]$Directory = $repo,
        [hashtable]$Environment, [byte[]]$StdinBytes, [switch]$ExpectFailure,
        [switch]$Bypass
    )
    # 写文件后先调用 FastGit, 避免 Git 刷新索引掩盖通知延迟.
    [void]$PSBoundParameters.Remove('ExpectFailure')
    [void]$PSBoundParameters.Remove('Bypass')
    if ($Bypass) { $before = Get-Stats }
    $actual = Invoke-Program $Exe @PSBoundParameters -ExpectedExit -1
    $expected = Invoke-Program $git @PSBoundParameters -ExpectedExit -1
    Assert-ProgramEqual $actual $expected "$Arguments in $Directory"
    if (($expected.ExitCode -ne 0) -ne $ExpectFailure.IsPresent) {
        throw "Unexpected Git exit $($expected.ExitCode) for $Arguments. $([Text.Encoding]::UTF8.GetString($expected.Stderr))"
    }
    if ($Bypass) {
        $after = Get-Stats
        if (!$after.running -or $after.pid -ne $before.pid -or
            $after.hits -ne $before.hits -or
            $after.misses -ne $before.misses -or
            $after.forwarded -ne $before.forwarded) {
            throw "Expected native bypass for $($Environment.Keys)"
        }
    }
    $script:comparisons++
}

function Assert-EnvironmentFallback {
    param(
        [hashtable]$Environment,
        [string]$Reason = 'Git environment changed',
        [string[]]$Arguments = $readOnly
    )
    $before = Get-Stats
    Assert-Parity $Arguments -Environment $Environment
    # Inspect from the client whose request the daemon just declined.
    $stats = 'self', 'stats', '--json'
    $result = Invoke-Program $Exe $stats -Environment $Environment
    $after = [Text.Encoding]::UTF8.GetString($result.Stdout) | ConvertFrom-Json
    if ($after.pid -ne $before.pid -or $after.hits -ne $before.hits -or
        $after.forwarded -ne $before.forwarded + 1 -or
        !$after.lastFallback.StartsWith($Reason) -or
        $after.lastFallback.Contains($sandbox)) {
        throw "Expected one visible delegation for $Reason"
    }
}

function Test-ServiceContext {
    $editors = @{
        GIT_EDITOR = 'base'
        GIT_SEQUENCE_EDITOR = 'sequence-editor'
    }
    $null = Get-HotReadStats {
        Assert-Parity $readOnly -Environment $editors
        Get-Stats
    }
    $null = Get-HotReadStats {
        Assert-Parity $readOnly -Environment @{
            GIT_TERMINAL_PROMPT = '1'
            LC_ALL = 'POSIX'
            PATH = "$env:PATH;$sandbox"
        }
        Get-Stats
    }
    # Unrecognized display settings require the original environment.
    $language = @{ LC_ALL = 'fr_FR.UTF-8' }
    Assert-EnvironmentFallback $language -Arguments @('status')
    foreach ($option in '--short', '-s', '-sb', '-bs') {
        Assert-EnvironmentFallback $language -Arguments @(
            '--no-optional-locks', 'status', $option, '-z')
    }
    Assert-EnvironmentFallback @{ GIT_CONFIG_GLOBAL = "$sandbox/other" }
    $policy = @{ GIT_ATTR_NOSYSTEM = '1' }
    Assert-EnvironmentFallback $policy
    $null = Invoke-Program $Exe @('self', 'stop')
    $null = Get-HotReadStats {
        Assert-Parity $readOnly -Environment $policy
        Get-Stats
    }
    Assert-EnvironmentFallback @{}
    $null = Invoke-Program $Exe @('self', 'stop')
    Assert-Parity $readOnly
    $null = Get-HotReadStats {
        Assert-Parity @('ls-files', '-z') -Environment $editors
        Get-Stats
    }
    # Git only parses the attribute policy when it needs attributes.
    # A stat mismatch forces a content check even on a clean checkout.
    $tracked = "$repo/tracked.txt"
    $stamp = [IO.File]::GetLastWriteTimeUtc($tracked)
    [IO.File]::SetLastWriteTimeUtc($tracked, $stamp.AddMinutes(-5))
    Assert-Parity $readOnly -Bypass -ExpectFailure -Environment @{
        GIT_ATTR_NOSYSTEM = 'invalid'
    }
    [IO.File]::SetLastWriteTimeUtc($tracked, $stamp)
    foreach ($name in 'GIT_CONFIG_KEY_0', 'GIT_CONFIG_VALUE_0') {
        Assert-Parity $readOnly -Bypass -Environment @{
            GIT_CONFIG_COUNT = '0'
            $name = 'test'
        }
    }

    # A gitlink may run Git with its own clean filters, even if the
    # superproject has no .gitmodules or external commands configured.
    $id = Invoke-Program $git @('rev-parse', 'HEAD')
    $head = [Text.Encoding]::UTF8.GetString($id.Stdout).Trim()
    $null = Invoke-Program $git @(
        'update-index', '--add', '--cacheinfo', "160000,$head,nested"
    )
    $null = Get-HotReadStats {
        Assert-Parity $readOnly
        Get-Stats
    }
    Assert-EnvironmentFallback $editors 'status requires'
    $local = @{ GIT_NO_LAZY_FETCH = '1' }
    $others = 'ls-files', '--others', '--exclude-standard'
    Assert-EnvironmentFallback $local 'status requires' $others
    $null = Invoke-Program $git @('update-index', '--force-remove', 'nested')

    # Use a complete local object store. No network access is needed.
    $key = 'remote.local.promisor'
    $null = Invoke-Program $git @('config', $key, 'true')
    Assert-Parity $readOnly
    Assert-EnvironmentFallback $editors 'status requires'
    Assert-EnvironmentFallback $local 'status requires'
    $null = Invoke-Program $git @('config', '--unset', $key)

    $attr = "$repo/.git/info/attributes"
    [IO.File]::WriteAllText($attr, "tracked.txt filter=custom`n")
    $clean = 'cat >/dev/null && printf %s "$GIT_EDITOR"'
    $key = 'filter.custom.clean'
    $null = Invoke-Program $git @('config', $key, $clean)
    [IO.File]::SetLastWriteTimeUtc(
        "$repo/tracked.txt", [DateTime]::UtcNow.AddHours(-1))
    Assert-Parity $readOnly
    Assert-EnvironmentFallback $editors 'external filter environment changed'
    [IO.File]::Delete($attr)
    $null = Invoke-Program $git @('config', '--unset', $key)
    $key = 'lfs.extension.test.clean'
    $null = Invoke-Program $git @('config', $key, 'test-clean')
    Assert-Parity $readOnly
    Assert-EnvironmentFallback @{ GIT_LFS_SKIP_SMUDGE = '1' } `
        'external filter environment changed'
    $null = Invoke-Program $git @('config', '--unset', $key)
    $null = Get-HotReadStats {
        Assert-Parity $readOnly -Environment $editors
        Get-Stats
    }
}

try {
    [void][IO.Directory]::CreateDirectory("$repo/Script")
    $null = Invoke-Program $git @('init', '-q', '-b', 'main')
    $null = Invoke-Program $git @('config', 'user.name', 'FastGit Test')
    $null = Invoke-Program $git @('config', 'user.email', 'test@example.invalid')
    Assert-Parity @('--version')
    Assert-Parity @('rev-parse', '--sq-quote', '', 'a "b"', 'two words\', '中文')
    Assert-Parity @('status', '--unknown-fastgit-option') -ExpectFailure
    $branchStatus = @('--no-optional-locks', 'status', '--porcelain=v2', '--branch', '-z')
    Assert-Parity $branchStatus

    [IO.File]::WriteAllText("$repo/.gitignore", "*.tmp`n!keep.tmp`nout/`n")
    [IO.File]::WriteAllText("$repo/partial.txt", 'initial')
    [IO.File]::WriteAllText("$repo/tracked.txt", 'base')
    [IO.File]::WriteAllText("$repo/move me.txt", 'rename')
    [IO.File]::WriteAllText("$repo/Script/脚本 [01].as", 'example')
    $binary = [byte[]](0, 255, 10, 13, 10, 128, 0, 26)
    [IO.File]::WriteAllBytes("$repo/raw.bin", $binary)
    $null = Invoke-Program $git @('add', '-A')
    $null = Invoke-Program $git @('commit', '-qm', 'initial')
    Assert-Parity @('cat-file', 'blob', 'HEAD:raw.bin')
    Assert-Parity @('hash-object', '--stdin') -StdinBytes $binary
    Assert-Parity @('-c', 'alias.quick=status --short', 'quick')

    $help = Invoke-Program $Exe @('self', '--help')
    if ([Text.Encoding]::UTF8.GetString($help.Stdout) -notmatch 'verify') { throw 'Missing verify in self help' }
    $null = Invoke-Program $Exe @('self', 'explain', '--', 'branch', 'not-created')
    $null = Invoke-Program $git @('show-ref', '--verify', '--quiet', 'refs/heads/not-created') -ExpectedExit 1
    $null = Invoke-Program $Exe @('self', 'start')
    $before = Get-Stats
    if (!$before.running) { throw 'Daemon did not start' }
    Assert-Parity $readOnly
    Assert-Parity $readOnly
    $after = Get-Stats
    if (!$after.running -or $after.hits -le $before.hits) {
        $samples = @($before, $after) | ConvertTo-Json -Compress
        throw "No status cache hit. $samples"
    }
    Assert-Parity $readOnly -Environment @{ CALLER_REQUEST_ID = 'another call' }
    if ((Get-Stats).hits -le $after.hits) { throw 'Unrelated request ID prevented cache reuse' }
    Test-ServiceContext

    # Stash headers belong to user output, never the internal records.
    $null = Invoke-Program $git @('config', 'status.showStash', 'true')
    [IO.File]::AppendAllText("$repo/tracked.txt", 'save')
    $null = Invoke-Program $git @('stash', 'push', '-q')
    Assert-Parity $readOnly
    $null = Invoke-Program $Exe @('self', 'verify', '--full')
    $before = Get-Stats
    [IO.File]::WriteAllText("$repo/partial.txt", 'staged with stash')
    $null = Invoke-Program $git @('add', 'partial.txt')
    Assert-Parity $readOnly
    $null = Invoke-Program $Exe @('self', 'verify', '--full')
    $after = Get-Stats
    if ($after.forwarded -ne $before.forwarded -or
        $after.baselineStarts -ne $before.baselineStarts -and
        !(Test-JournalFallback $before $after)) {
        throw 'Stash header prevented an index transition'
    }
    $null = Invoke-Program $git @(
        'restore', '--staged', '--worktree', '--', 'partial.txt')
    $null = Invoke-Program $git @('stash', 'drop', '-q')
    $null = Invoke-Program $git @('config', '--unset', 'status.showStash')
    Assert-Parity $readOnly

    # 内容相同但时间戳变化, 可写查询有机会刷新 stat. 两种只读形式都必须保留原索引.
    $index = "$repo/.git/index"
    $bytes = [IO.File]::ReadAllBytes($index)
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    [IO.File]::SetLastWriteTimeUtc("$repo/tracked.txt", $mtime.AddMinutes(-5))
    Assert-Parity $readOnly
    Assert-Parity @('status', '--porcelain=v2', '-z', '-uall') -Environment @{ GIT_OPTIONAL_LOCKS = '0' }
    if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
        [Convert]::ToBase64String($bytes) -cne [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))) {
        throw 'Read-only status changed the index'
    }

    [IO.File]::WriteAllText("$repo/partial.txt", 'staged')
    $null = Invoke-Program $git @('add', 'partial.txt')
    Assert-Parity $readOnly

    # A tracked file can be absent while its name is a directory.
    # Compare Git's own folding and ignore rules in each mode.
    $bytes = [IO.File]::ReadAllBytes($index)
    $mtime = [IO.File]::GetLastWriteTimeUtc($index)
    $normal = @('--no-optional-locks', 'status', '--porcelain=v2', '-z')
    $others = @('ls-files', '--others', '--exclude-standard', '-z')
    # Both -uall and ls-files retain the trailing slash of a nested
    # repository. Alternating between them must leave the view intact.
    $child = 'nested repository'
    $null = Invoke-Program $git @('init', '-q', '-b', 'main', $child)
    $null = Get-HotReadStats { Assert-Parity $readOnly; Get-Stats }
    $before = Get-Stats
    Assert-Parity $others
    Assert-Parity @('ls-files', '--others', '--exclude-standard')
    Assert-Parity $readOnly
    $after = Get-Stats
    if ($after.forwarded -ne $before.forwarded -or
        ($after.hits -lt $before.hits + 3 -and
        !(Test-JournalFallback $before $after))) {
        throw 'Nested repository invalidated an all-files view'
    }
    [IO.Directory]::Move("$repo/$child", "$sandbox/nested")
    [IO.File]::Delete("$repo/tracked.txt")
    [void][IO.Directory]::CreateDirectory("$repo/tracked.txt")
    [IO.File]::WriteAllText("$repo/tracked.txt/child", 'child')
    [IO.File]::WriteAllText("$repo/tracked.txt/ignored.tmp", 'ignored')
    Assert-Parity $normal
    Assert-Parity $readOnly
    Assert-Parity ($normal + '-uno')
    Assert-Parity $others
    $null = Invoke-Program $Exe @('self', 'verify', '--full')
    $null = Invoke-Program $Exe @('self', 'check', '--', 'tracked.txt')
    $null = Get-HotReadStats { Assert-Parity $readOnly; Get-Stats }

    # Moving the whole directory may not notify its individual children.
    [IO.Directory]::Move("$repo/tracked.txt", "$sandbox/was-directory")
    [IO.File]::WriteAllText("$repo/tracked.txt", 'base')
    Assert-Parity $readOnly
    Assert-Parity $others

    [IO.Directory]::Move("$repo/Script", "$sandbox/was-script")
    [IO.File]::WriteAllText("$repo/Script", 'file')
    Assert-Parity $normal
    Assert-Parity $readOnly
    Assert-Parity ($normal + '-uno')
    Assert-Parity $others
    $null = Invoke-Program $Exe @('self', 'verify', '--full')
    [IO.File]::Delete("$repo/Script")
    [IO.Directory]::Move("$sandbox/was-script", "$repo/Script")
    Assert-Parity $readOnly
    if ($mtime -ne [IO.File]::GetLastWriteTimeUtc($index) -or
        [Convert]::ToBase64String($bytes) -cne
        [Convert]::ToBase64String([IO.File]::ReadAllBytes($index))) {
        throw 'File/directory status changed the staged index'
    }

    [IO.File]::WriteAllText("$repo/partial.txt", 'unstaged')
    Assert-Parity $readOnly
    $null = Invoke-Program $git @('mv', 'move me.txt', 'Script/改名 文件.as')
    $stage = @('ls-files', '--stage', '-z')
    $staged = (Invoke-Program $git $stage).Stdout
    [IO.File]::Delete("$repo/tracked.txt")
    Assert-Parity $readOnly
    [void][IO.Directory]::CreateDirectory("$sandbox/import/nested")
    [IO.File]::WriteAllText("$sandbox/import/nested/new 🌍.txt", 'new')
    [IO.File]::WriteAllText("$sandbox/import/ignore.tmp", 'ignored')
    [IO.File]::WriteAllText("$sandbox/import/local.log", 'local')
    [IO.File]::WriteAllText("$sandbox/import/keep.tmp", 'visible')
    [IO.Directory]::Move("$sandbox/import", "$repo/Script/batch")
    Assert-Parity $readOnly
    [IO.File]::WriteAllText("$repo/Script/.gitignore", "batch/nested/`n")
    Assert-Parity $readOnly
    [IO.File]::WriteAllText("$repo/.git/info/exclude", "Script/batch/local.log`n")
    Assert-Parity $readOnly
    [IO.File]::Delete("$repo/Script/.gitignore")
    Assert-Parity $readOnly

    Assert-Parity @('status')
    Assert-Parity @('status', '-sb')
    Assert-Parity @('status', '--porcelain=v1', '-z', '-uno')
    Assert-Parity @('status', '--porcelain=v2', '-z', '--branch', '-uall')
    Assert-Parity @('status', '--short', '--ignored=matching', '--no-renames', '-unormal')
    Assert-Parity ($readOnly + @('--renames', '--', 'Script/'))
    $queryStart = Get-Stats
    Assert-Parity ($readOnly + @('--renames', '--', 'Script/'))
    $filesChanged = @('--no-optional-locks', 'diff', '--name-status', '--no-renames', '-z', '--')
    Assert-Parity $filesChanged
    Assert-Parity $filesChanged
    Assert-Parity @('diff', '--cached', '--name-only', '-z', '--')
    Assert-Parity @('diff-index', '--cached', 'HEAD', '--raw', '-z', '--no-renames', '--full-index', '--no-abbrev', '--diff-filter=ADMTU', '--ita-invisible-in-index')
    Assert-Parity @('diff-files', '--name-only', '-z', '--')
    Assert-Parity @('--no-optional-locks', 'diff', '--quiet') -ExpectFailure
    $queryEnd = Get-Stats
    if ($queryEnd.hits -lt $queryStart.hits + 2 -and
        $queryEnd.overflows -gt $queryStart.overflows) {
        # A volume gap must evict both entries. Check reuse again on
        # the replacement baseline, without relaxing output parity.
        $scope = $readOnly + @('--renames', '--', 'Script/')
        Assert-Parity $scope
        Assert-Parity $filesChanged
        $queryStart = Get-Stats
        Assert-Parity $scope
        Assert-Parity $filesChanged
        $queryEnd = Get-Stats
    }
    if ($queryEnd.hits -lt $queryStart.hits + 2) {
        $samples = @($queryStart, $queryEnd) | ConvertTo-Json -Compress
        throw "No cache reuse for scoped status and diff. $samples"
    }
    Assert-Parity @('-C', 'Script', 'status', '--short', '--', '.')
    Assert-Parity @('diff', '--quiet') -ExpectFailure
    Assert-Parity @('ls-files')
    Assert-Parity $stage
    Assert-Parity @('ls-files', '-s', '-t', '--cached', '--', 'Script/')
    Assert-Parity @('ls-files', '-v', '-z', '--full-name') "$repo/Script"
    Assert-Parity @('ls-files', '--others', '--exclude-standard', '-z')
    Assert-Parity @('ls-files', '--error-unmatch', '--', 'missing') -ExpectFailure
    Assert-Parity @('ls-files', '--', ':(icase)*.AS')
    Assert-Parity @('-c', 'core.quotePath=false', 'ls-files')
    $alternate = @{ GIT_INDEX_FILE = "$sandbox/alternate-index" }
    Assert-Parity $stage -Bypass -Environment $alternate
    Assert-Parity $readOnly -Bypass -Environment $alternate
    Assert-Parity $stage -Bypass -Environment @{ GIT_DIR = "$repo/.git" }
    $explain = 'self', 'explain', '--', 'status', '--porcelain=v2'
    $result = Invoke-Program $Exe $explain -Environment $alternate
    $route = [Text.Encoding]::UTF8.GetString($result.Stdout)
    if (!$route.Contains('Environment override: GIT_INDEX_FILE') -or
        $route.Contains($sandbox) -or $result.Stderr.Length) {
        throw 'Expected only the name of the blocked environment override'
    }
    Assert-Parity @('ls-files') -Bypass -Environment @{
        GIT_CONFIG_COUNT = '1'; GIT_CONFIG_KEY_0 = 'core.quotePath'; GIT_CONFIG_VALUE_0 = 'false'
    }
    $null = Invoke-Program $Exe @('self', 'verify')
    if ([Convert]::ToBase64String($staged) -cne [Convert]::ToBase64String((Invoke-Program $git $stage).Stdout)) {
        throw 'Staged entries changed during status or inspection'
    }

    # 两个 worktree 同时活动, 通过原生 Git 修改索引, refs 和合并状态.
    $null = Invoke-Program $git @('reset', '--hard', '-q', 'HEAD')
    Assert-Parity $readOnly
    Assert-Parity $branchStatus
    $null = Invoke-Program $git @('switch', '-q', '-c', 'other')
    Assert-Parity $branchStatus
    $null = Invoke-Program $git @('switch', '-q', 'main')
    Assert-Parity $branchStatus
    $null = Invoke-Program $git @('worktree', 'add', '-q', '-b', 'side', $linked, 'HEAD')
    Assert-Parity $readOnly $linked
    [IO.File]::WriteAllText("$linked/tracked.txt", 'side')
    Assert-Parity $readOnly $linked
    Assert-Parity $readOnly
    $null = Invoke-Program $git @('commit', '-qam', 'side') $linked
    Assert-Parity @('status', '--porcelain=v2', '--branch', '-z') $linked
    [IO.File]::WriteAllText("$repo/tracked.txt", 'main')
    $null = Invoke-Program $git @('commit', '-qam', 'main')
    $null = Invoke-Program $git @('merge', '--no-edit', 'side') -ExpectedExit 1
    Assert-Parity $readOnly
    Assert-Parity @('status', '--short', '--branch')
    Assert-Parity @('ls-files', '-u', '-z')
    Assert-Parity $stage
    Assert-Parity $readOnly $linked
    $null = Invoke-Program $Exe @('self', 'stop')
    if ((Get-Stats).running) { throw 'Daemon still running after self stop' }
    $side = Get-Stats $linked
    if (!$side.running) { throw 'Linked worktree daemon unavailable' }

    # A move should release the watcher even without another request.
    $process = Get-Process -Id $side.pid
    try {
        $move = 'worktree', 'move', $linked, "$sandbox/relocated"
        $null = Invoke-Program $git $move
        if (!$process.WaitForExit(10000)) {
            throw 'Moved worktree daemon did not retire'
        }
        Assert-Parity @('-C', $linked, 'status') -ExpectFailure
        $check = '-C', $linked, 'self', 'status', '--json'
        $result = Invoke-Program $Exe $check
        $json = [Text.Encoding]::UTF8.GetString($result.Stdout)
        if (($json | ConvertFrom-Json).running) {
            throw 'Passive status revived a moved worktree'
        }
    } finally {
        $process.Dispose()
        $null = Invoke-Program $Exe @('-C', $linked, 'self', 'stop')
    }
    Write-Host "Integration passed. $comparisons Git comparisons."
} finally {
    Remove-TestSandbox @($linked, $repo)
}
