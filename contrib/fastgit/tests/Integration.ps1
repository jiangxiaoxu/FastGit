#requires -Version 7.2
param(
    [string]$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe",
    [string]$Git,
    [switch]$Smoke
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$client = $Exe = (Get-Item -LiteralPath $Exe).FullName
$bundled = [IO.Path]::GetFileName($client) -eq 'git.exe'
if ($bundled) {
    if ($Smoke) { throw 'Use PortableSmoke.ps1 for bundled Git' }
    $root = Split-Path (Split-Path $client)
    $Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
}
if (!$Git) { $Git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source }
$Git = (Get-Item -LiteralPath $Git).FullName
$originalPath = $env:PATH
$utf8 = [Text.Encoding]::UTF8
$sandbox = New-TestSandbox
$repo = "$sandbox/主仓库 with spaces"
$linked = "$sandbox/linked worktree"
$readOnly = @('--no-optional-locks', 'status', '--porcelain=v2', '-z', '--untracked-files=all')
$comparisons = 0

function Assert-Parity {
    param(
        [string[]]$Arguments, [string]$Directory = $repo,
        [hashtable]$Environment, [byte[]]$StdinBytes, [switch]$ExpectFailure,
        [string]$Pattern
    )
    # Query the client first so a reference refresh cannot hide stale data.
    [void]$PSBoundParameters.Remove('ExpectFailure')
    [void]$PSBoundParameters.Remove('Pattern')
    $actual = Invoke-Program $client @PSBoundParameters -ExpectedExit -1
    $expected = Invoke-Program $Git @PSBoundParameters -ExpectedExit -1
    Assert-ProgramEqual $actual $expected "$Arguments in $Directory"
    if (($expected.ExitCode -ne 0) -ne $ExpectFailure.IsPresent) {
        throw "Unexpected Git exit $($expected.ExitCode) for $Arguments. $($utf8.GetString($expected.Stderr))"
    }
    if ($Pattern -and $utf8.GetString($expected.Stdout) -cnotmatch $Pattern) {
        throw "Unexpected Git fixture for $Arguments. Expected /$Pattern/"
    }
    $script:comparisons++
}

function Assert-ForwardedAdd([string[]]$Command) {
    # Both indexes start empty. Only the client writes the real index.
    $trace = "$sandbox/add.jsonl".Replace('\', '/')
    $copy = @{ GIT_INDEX_FILE = "$sandbox/reference.index" }
    $actual = Invoke-Program $client $Command -Environment @{
        GIT_TRACE2_EVENT = $trace
    }
    $expected = Invoke-Program $Git $Command -Environment $copy
    Assert-ProgramEqual $actual $expected "$Command"
    $events = [IO.File]::ReadLines($trace) | ConvertFrom-Json
    $calls = @($events | Where-Object event -CEQ 'cmd_name' |
        Where-Object name -CEQ 'add')
    $writes = @($events | Where-Object event -CEQ 'data' |
        Where-Object key -CEQ 'write/cache_nr')
    if ($calls.Count -ne 1 -or $writes.Count -ne 1 -or
        $writes[0].sid -cne $calls[0].sid -or
        [IO.File]::Exists("$repo/.git/index.lock")) {
        throw "Expected one add and one index write, got $($calls.Count) " +
            "and $($writes.Count). Check index.lock."
    }
    $stage = 'ls-files', '--stage', '-z'
    $entries = Invoke-Program $Git $stage
    $reference = Invoke-Program $Git $stage -Environment $copy
    Assert-ProgramEqual $entries $reference 'staged entries'
    $script:comparisons += 2
}

function Assert-Bypass([scriptblock]$Queries) {
    # Hits and misses are cumulative for the lifetime of this daemon.
    if ($bundled) { $before = Get-Stats }
    & $Queries
    if (!$bundled) { return }
    $after = Get-Stats
    if (!$after.running -or $after.pid -ne $before.pid -or
        $after.hits -ne $before.hits -or $after.misses -ne $before.misses) {
        throw "Unexpected cache interaction for $Queries"
    }
}

function Assert-DataReuse([hashtable[]]$Environments = @(@{}),
    [switch]$IndexOnly) {
    $query = if ($IndexOnly) { 'ls-files', '-z' } else { $readOnly }
    $hits = if ($IndexOnly) { 'indexHits' } else { 'directoryHits' }
    Invoke-MonitoredTrial {
        Assert-Parity $query
        if ($bundled) { $before = Get-Stats -Wait }
        foreach ($settings in $Environments) {
            if (!$bundled -and !$settings.Count) { continue }
            Assert-Parity $query -Environment $settings
            if (!$bundled) { continue }
            $after = Get-Stats
            $context = "$query [$($settings.Keys)]"
            Assert-ReadContinuity $before $after $context `
                -IndexOnly:$IndexOnly -DeferredDelete
            if (!$after.running -or !$after.watching -or
                $after.pid -ne $before.pid -or
                $after.overflows -ne $before.overflows -or
                $after.$hits -ne $before.$hits + 1 -or
                (!$IndexOnly -and $after.journal -and
                 $after.trackedHits -ne $before.trackedHits + 1)) {
                $data = @($before, $after) | Select-Object pid, journal,
                    trackedHits, directoryHits, indexHits, overflows,
                    lastGap | ConvertTo-Json -Compress
                throw "Expected warm data for $context. $data"
            }
            $before = $after
        }
    }
}

function Test-Management {
    $help = Invoke-Program $Exe @('self', '--help')
    if ($utf8.GetString($help.Stdout) -notmatch 'verify') { throw 'Missing verify in self help' }
    $explain = Invoke-Program $Exe @('self', 'explain', '--', 'branch', 'not-created')
    if ($utf8.GetString($explain.Stdout) -cnotmatch 'Native Git') { throw 'Expected native command handling' }
    $null = Invoke-Program $Git @('show-ref', '--verify', '--quiet', 'refs/heads/not-created') -ExpectedExit 1
    if ($bundled) {
        $null = Invoke-Program $Exe @('self', 'start')
        if (!(Get-Stats).running) { throw 'Daemon did not start' }
    } else {
        foreach ($argsList in @('start'), @('restart'), @('cache', 'rebuild')) {
            $errorResult = Invoke-Program $Exe (@('self') + $argsList) -ExpectedExit 1
            if ($errorResult.Stdout.Length -or $utf8.GetString($errorResult.Stderr) -cnotmatch 'FastGit-enabled Git') {
                throw "Missing stock Git diagnostic for self $argsList"
            }
        }
        $report = Invoke-Program $Exe @('self', 'doctor', '--json')
        $doctor = $utf8.GetString($report.Stdout) | ConvertFrom-Json
        if ($doctor.running -or (Get-Stats).running -or $doctor.git -ne $Git -or
            $doctor.indexPath -ne [IO.Path]::GetFullPath("$repo/.git/index")) {
            throw 'A standalone process reported the wrong Git, index or service state'
        }
    }
}

function Test-ServiceContext {
    $editors = @{
        GIT_EDITOR = 'base'
        GIT_SEQUENCE_EDITOR = 'sequence-editor'
    }
    Assert-DataReuse @(
        @{ CALLER_REQUEST_ID = 'another call' }
        $editors
        @{
            GIT_TERMINAL_PROMPT = '1'
            LC_ALL = 'POSIX'
            PATH = "$env:PATH;$sandbox"
        }
    )
    # Locale, display and configuration belong to the foreground Git.
    $language = @{ LC_ALL = 'fr_FR.UTF-8' }
    Assert-Parity @('status') -Environment $language
    foreach ($option in '--short', '-s', '-sb', '-bs') {
        Assert-Parity @('--no-optional-locks', 'status', $option, '-z') -Environment $language
    }
    [IO.File]::WriteAllText("$sandbox/other", "[status]`nshowUntrackedFiles = no`n")
    [IO.File]::WriteAllText("$repo/extra", 'untracked')
    $plain = '--no-optional-locks', 'status', '-z'
    Assert-Parity $plain -Pattern '^\?\? extra\0$'
    Assert-Parity $plain -Environment @{ GIT_CONFIG_GLOBAL = "$sandbox/other" } -Pattern '\A\z'
    Assert-Parity $plain -Pattern '^\?\? extra\0$'
    [IO.File]::Delete("$repo/extra")
    $policy = @{ GIT_ATTR_NOSYSTEM = '1' }
    Assert-Parity $readOnly -Environment $policy
    $null = Invoke-Program $Exe @('self', 'stop')
    Assert-Parity $readOnly -Environment $policy
    Assert-DataReuse
    Assert-DataReuse $editors -IndexOnly
    # Git only parses the attribute policy when it needs attributes.
    # A stat mismatch forces a content check even on a clean checkout.
    $tracked = "$repo/tracked.txt"
    $stamp = [IO.File]::GetLastWriteTimeUtc($tracked)
    [IO.File]::SetLastWriteTimeUtc($tracked, $stamp.AddMinutes(-5))
    Assert-Parity $readOnly -ExpectFailure -Environment @{
        GIT_ATTR_NOSYSTEM = 'invalid'
    }
    [IO.File]::SetLastWriteTimeUtc($tracked, $stamp)
    foreach ($name in 'GIT_CONFIG_KEY_0', 'GIT_CONFIG_VALUE_0') {
        Assert-Parity $readOnly -Environment @{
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
    Assert-Parity $readOnly
    Assert-Parity $readOnly -Environment $editors
    $local = @{ GIT_NO_LAZY_FETCH = '1' }
    $others = 'ls-files', '--others', '--exclude-standard'
    Assert-Parity $others -Environment $local
    $null = Invoke-Program $git @('update-index', '--force-remove', 'nested')

    # Use a complete local object store. No network access is needed.
    $key = 'remote.local.promisor'
    $null = Invoke-Program $git @('config', $key, 'true')
    Assert-Parity $readOnly
    Assert-Parity $readOnly -Environment $editors
    Assert-Parity $readOnly -Environment $local
    $null = Invoke-Program $git @('config', '--unset', $key)

    $attr = "$repo/.git/info/attributes"
    [IO.File]::WriteAllText($attr, "tracked.txt filter=custom`n")
    $clean = 'cat >/dev/null && printf %s "$GIT_EDITOR"'
    $key = 'filter.custom.clean'
    $null = Invoke-Program $git @('config', $key, $clean)
    [IO.File]::SetLastWriteTimeUtc(
        "$repo/tracked.txt", [DateTime]::UtcNow.AddHours(-1))
    # Do not let a clean result under one caller hide the next filter run.
    $dirty = '^1 \.M [^\0]+ tracked\.txt\0$'
    Assert-Parity $readOnly -Pattern $dirty
    Assert-Parity $readOnly -Environment $editors -Pattern '\A\z'
    Assert-Parity $readOnly -Environment @{ GIT_EDITOR = 'another caller' } -Pattern $dirty
    [IO.File]::Delete($attr)
    $null = Invoke-Program $git @('config', '--unset', $key)
    $key = 'lfs.extension.test.clean'
    $null = Invoke-Program $git @('config', $key, 'test-clean')
    Assert-Parity $readOnly
    Assert-Parity $readOnly -Environment @{ GIT_LFS_SKIP_SMUDGE = '1' }
    $null = Invoke-Program $git @('config', '--unset', $key)
    Assert-DataReuse $editors
}

try {
    if (!$bundled) { $env:PATH = "$(Split-Path $Git);$originalPath" }
    [void][IO.Directory]::CreateDirectory("$repo/Script")
    $null = Invoke-Program $git @('init', '-q', '-b', 'main')
    [IO.File]::AppendAllText("$repo/.git/config",
        "`n[user]`nname = FastGit Test`nemail = test@example.invalid`n")
    if ($bundled) {
        $official = $utf8.GetString((Invoke-Program $Git @('--version')).Stdout).TrimEnd()
        $tag = $utf8.GetString((Invoke-Program $Exe @('self', 'version')).Stdout).TrimEnd()
        $version = Invoke-Program $client @('--version')
        if ($version.Stderr.Length -or $utf8.GetString($version.Stdout).TrimEnd() -cne "$official ($tag)") {
            throw 'Unexpected bundled Git version'
        }
    } else {
        Assert-Parity @('--version')
    }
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
    # Keep regular clean entries outside the racy timestamp window.
    foreach ($name in 'tracked.txt', 'raw.bin', 'Script/脚本 [01].as') {
        [IO.File]::SetLastWriteTimeUtc("$repo/$name", [DateTime]::UtcNow.Date.AddDays(-1))
    }
    $add = @('--literal-pathspecs', 'add', '--', '.gitignore',
        'partial.txt', 'tracked.txt',
        'move me.txt', 'Script/脚本 [01].as', 'raw.bin')
    if ($bundled) {
        $null = Invoke-Program $Git $add
    } else {
        Assert-ForwardedAdd $add
        # Require an unquoted relative path from the caller's environment.
        Assert-Parity @('-C', 'Script', 'ls-files') -Environment @{
            GIT_CONFIG_COUNT = '1'
            GIT_CONFIG_KEY_0 = 'core.quotePath'
            GIT_CONFIG_VALUE_0 = 'false'
        } -Pattern '^[^\x00-\x7f]'
    }
    $null = Invoke-Program $git @('commit', '-qm', 'initial')
    Assert-Parity @('cat-file', 'blob', 'HEAD:raw.bin')
    Assert-Parity @('hash-object', '--stdin') -StdinBytes $binary
    Assert-Parity @('-c', 'alias.quick=status --short', 'quick')

    Test-Management
    if ($Smoke) {
        Write-Host "CLI smoke passed. $comparisons Git comparisons."
        return
    }
    Test-ServiceContext

    # Both snapshot and ordinary status must consult Git for fresh headers.
    $normal = @('--no-optional-locks', 'status', '--porcelain=v2', '-z')
    $null = Invoke-Program $git @('config', 'status.showStash', 'true')
    [IO.File]::AppendAllText("$repo/tracked.txt", 'save')
    $null = Invoke-Program $git @('stash', 'push', '-q')
    Assert-Parity $readOnly -Pattern '^# stash 1\0'
    Assert-ProgramEqual (Invoke-Program $Exe @('self', 'snapshot')) (Invoke-Program $Git $normal) 'stash'
    $null = Invoke-Program $Exe @('self', 'verify', '--full')
    if ($bundled) { $before = Get-Stats }
    [IO.File]::WriteAllText("$repo/partial.txt", 'staged with stash')
    $null = Invoke-Program $git @('add', 'partial.txt')
    Assert-Parity $readOnly -Pattern '^# stash 1\0[1] M\. [^\0]+ partial\.txt\0$'
    Assert-ProgramEqual (Invoke-Program $Exe @('self', 'snapshot')) (Invoke-Program $Git $normal) 'staged with stash'
    $null = Invoke-Program $Exe @('self', 'verify', '--full')
    if ($bundled) {
        $after = Get-Stats
        if (Test-ReadReset $before $after -DeferredDelete) {
            Assert-DataReuse
        } elseif ($after.pid -ne $before.pid -or $after.baselineStarts -ne $before.baselineStarts -or
            $after.indexTransitions -le $before.indexTransitions) {
            throw 'Stash header prevented a monitored index transition'
        }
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
    $others = @('ls-files', '--others', '--exclude-standard', '-z')
    # Both -uall and ls-files retain the trailing slash of a nested
    # repository. Alternating between them must leave the view intact.
    $child = 'nested repository'
    $null = Invoke-Program $git @('init', '-q', '-b', 'main', $child)
    Invoke-MonitoredTrial {
        Assert-Parity $readOnly -Pattern '\? nested repository/\0'
        if ($bundled) { $before = Get-Stats -Wait }
        Assert-Parity $others -Pattern '^nested repository/\0$'
        Assert-Parity @('ls-files', '--others', '--exclude-standard')
        Assert-Parity $readOnly
        if (!$bundled) { return }
        $after = Get-Stats
        Assert-ReadContinuity $before $after 'nested repository' -DeferredDelete
        if ($after.pid -ne $before.pid -or $after.overflows -ne $before.overflows -or
            $after.directoryHits -ne $before.directoryHits + 3) {
            throw 'Nested repository invalidated an all-files view'
        }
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
    Assert-DataReuse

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
    $scope = $readOnly + @('--renames', '--', 'Script/')
    $filesChanged = @('--no-optional-locks', 'diff', '--name-status', '--no-renames', '-z', '--')
    Invoke-MonitoredTrial {
        # Preload both views. The next pair must reuse tracked data
        # across commands while Git still computes each diff itself.
        if ($bundled) {
            Assert-Parity $scope
            Assert-Parity $filesChanged
            $before = Get-Stats -Wait
        }
        Assert-Parity $scope
        Assert-Parity $filesChanged
        if (!$bundled) { return }
        $after = Get-Stats
        Assert-ReadContinuity $before $after 'scoped status and diff' -DeferredDelete
        if ($after.pid -ne $before.pid -or $after.overflows -ne $before.overflows -or
            ($after.journal -and $after.trackedHits -ne $before.trackedHits + 2) -or
            $after.directoryHits -ne $before.directoryHits + 1) {
            throw 'Expected shared worktree data for scoped status and diff'
        }
    }
    Assert-Bypass {
        Assert-Parity @('diff', '--cached', '--name-only', '-z', '--')
        Assert-Parity @('diff-index', '--cached', 'HEAD', '--raw', '-z',
            '--no-renames', '--full-index', '--no-abbrev',
            '--diff-filter=ADMTU', '--ita-invisible-in-index')
    }
    Assert-Parity @('diff-files', '--name-only', '-z', '--')
    Assert-Parity @('--no-optional-locks', 'diff', '--quiet') -ExpectFailure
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
    Assert-Bypass {
        Assert-Parity $stage -Environment $alternate
        Assert-Parity $readOnly -Environment $alternate
        Assert-Parity $stage -Environment @{ GIT_DIR = "$repo/.git" }
        Assert-Parity $readOnly -Environment @{ GIT_WORK_TREE = $repo }
        Assert-Parity $readOnly -Environment @{ GIT_COMMON_DIR = "$repo/.git" }
        Assert-Parity $readOnly -Environment @{ FASTGIT_BYPASS = '1' }
    }
    $explain = 'self', 'explain', '--', 'status', '--porcelain=v2'
    $result = Invoke-Program $Exe $explain -Environment $alternate
    $route = $utf8.GetString($result.Stdout)
    if (!$route.Contains('Native Git') -or !$route.Contains('Environment override: GIT_INDEX_FILE') -or
        $route.Contains($sandbox) -or $result.Stderr.Length) {
        throw 'Expected native Git handling without disclosing the alternate index'
    }
    $blocked = Invoke-Program $Exe @('self', 'verify') -Environment $alternate -ExpectedExit 1
    $message = $utf8.GetString($blocked.Stderr)
    if (!$message.Contains('GIT_INDEX_FILE') -or $message.Contains($sandbox) -or $blocked.Stdout.Length) {
        throw 'Expected only the name of the blocked management override'
    }
    Assert-Parity @('ls-files') -Environment @{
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
    $null = Invoke-Program $Exe @('self', 'index', 'verify')
    Assert-Parity $readOnly $linked
    $null = Invoke-Program $Exe @('self', 'stop')
    if ((Get-Stats).running) { throw 'Daemon still running after self stop' }
    $side = Get-Stats $linked
    if ($side.running -ne $bundled) { throw 'Unexpected linked worktree service state' }

    # A move should release the watcher even without another request.
    $process = if ($bundled) { Get-Process -Id $side.pid }
    try {
        $move = 'worktree', 'move', $linked, "$sandbox/relocated"
        $null = Invoke-Program $git $move
        if ($process -and !$process.WaitForExit(10000)) {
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
        if ($process) { $process.Dispose() }
        $null = Invoke-Program $Exe @('-C', $linked, 'self', 'stop')
    }
    Write-Host "Integration passed. $comparisons Git comparisons."
} finally {
    try { Remove-TestSandbox @($linked, $repo, "$sandbox/relocated") }
    finally { $env:PATH = $originalPath }
}
