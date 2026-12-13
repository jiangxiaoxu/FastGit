#requires -Version 7.2
[CmdletBinding()]
param(
    [string] $Exe = "$PSScriptRoot/../artifacts/publish/fastgit.exe",
    [ValidateRange(1, 1000000)][int] $Files = 20000,
    [ValidateRange(1, 1000)][int] $Iterations = 30,
    [string] $Output = "$PSScriptRoot/../artifacts/refresh.json"
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../tests/Commands.ps1"
$Exe = (Get-Item -LiteralPath $Exe).FullName
$git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Output))
$sandbox = New-TestSandbox
$repo = "$sandbox/refresh"
$reference = @{ GIT_INDEX_FILE = "$sandbox/other.index" }
$index = "$repo/.git/index"
$refresh = @('update-index', '--refresh')
$report = [ordered]@{
    startedUtc = [DateTime]::UtcNow.ToString('o')
    files = $Files
    iterations = $Iterations
    exe = $Exe
    ok = $false
    groups = [ordered]@{}
}
function Measure-Refresh([string] $Program, [hashtable] $Variables) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $result = Invoke-Program $Program $refresh -Environment $Variables
    $watch.Stop()
    if ($result.Stdout.Length -or $result.Stderr.Length) { throw 'Unexpected dirty file or diagnostic.' }
    [Math]::Round($watch.Elapsed.TotalMilliseconds, 4)
}
function Get-Summary([double[]] $Values) {
    $times = @($Values | Sort-Object)
    [ordered]@{
        p50Ms = $times[[Math]::Ceiling($times.Length * 0.5) - 1]
        p95Ms = $times[[Math]::Ceiling($times.Length * 0.95) - 1]
        maxMs = $times[-1]
    }
}
function Compare-Indexes {
    foreach ($format in '--stage', '--debug') {
        $query = @('--no-optional-locks', 'ls-files', $format, '-z')
        $actual = Invoke-Program $git $query
        $expected = Invoke-Program $git $query -Environment $reference
        if (![Security.Cryptography.CryptographicOperations]::FixedTimeEquals(
                [Security.Cryptography.SHA256]::HashData($actual.Stdout),
                [Security.Cryptography.SHA256]::HashData($expected.Stdout))) {
            throw "The $format index reports disagree"
        }
    }
}
try {
    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-Program $git @('init', '-q', '-b', 'main')
    foreach ($setting in 'core.autocrlf','core.filemode','core.fsmonitor','core.untrackedCache') {
        $null = Invoke-Program $git @('config', $setting, 'false')
    }
    $stamp = [DateTime]::UtcNow.AddDays(-1)
    for ($i = 0; $i -lt $Files; $i++) {
        if ($i % 100 -eq 0) { $folder = [IO.Directory]::CreateDirectory("$repo/Dir$i") }
        $path = "$($folder.FullName)/$i.txt"
        [IO.File]::WriteAllText($path, "contents of $i")
        [IO.File]::SetLastWriteTimeUtc($path, $stamp)
    }
    $null = Invoke-Program $git @('add', '-A') -TimeoutMs 600000
    $null = Invoke-Program $git @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'baseline') -TimeoutMs 600000
    $report.indexBytes = ([IO.FileInfo]$index).Length
    $report.initialMs = Measure-Refresh $Exe @{}
    foreach ($mode in 'unchanged','touch') {
        $samples = [Collections.Generic.List[object]]::new()
        $before = Get-Stats
        for ($i = 1; $i -le $Iterations; $i++) {
            if ($mode -eq 'touch') { [IO.File]::SetLastWriteTimeUtc("$repo/Dir0/0.txt", $stamp.AddSeconds($i)) }
            # 同一工作树, 两个独立的索引副本. 不把复制和结果复核计入耗时.
            [IO.File]::Copy($index, $reference.GIT_INDEX_FILE, $true)
            if ($i % 2) {
                $fast = Measure-Refresh $Exe @{}
                $native = Measure-Refresh $git $reference
            } else {
                $native = Measure-Refresh $git $reference
                $fast = Measure-Refresh $Exe @{}
            }
            $samples.Add(@{ fastgitMs = $fast; gitMs = $native })
            if ($i -eq 1 -or $i -eq $Iterations) { Compare-Indexes }
        }
        $after = Get-Stats
        $summary = [ordered]@{
            fastgit = Get-Summary $samples.fastgitMs
            git = Get-Summary $samples.gitMs
            writes = $after.indexWrites - $before.indexWrites
            gitCalls = $after.gitCalls - $before.gitCalls
            forwarded = $after.forwarded - $before.forwarded
        }
        $report.groups[$mode] = @{ summary = $summary; samples = $samples }
        Write-Host "$mode $($summary | ConvertTo-Json -Depth 4 -Compress)"
        if ($mode -eq 'touch' -and $summary.writes -ne $Iterations) {
            throw 'Not every touch used the independent index writer. See counters.'
        }
    }
    $report.ok = $true
} finally {
    try { Remove-TestSandbox @($repo) }
    finally {
        $report.finishedUtc = [DateTime]::UtcNow.ToString('o')
        [IO.File]::WriteAllText($Output, ($report | ConvertTo-Json -Depth 12))
    }
}
