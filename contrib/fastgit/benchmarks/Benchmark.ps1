#requires -Version 7.2
# These count data requests and publications, not Git invocations.
$cacheCounters = @(
    'hits', 'misses', 'trackedHits', 'trackedMisses', 'trackedPublishes',
    'directoryHits', 'directoryMisses', 'directoryRefreshes', 'directoryPublishes',
    'indexHits', 'indexMisses', 'rejectedPublishes', 'indexTransitions',
    'writerChecks', 'indexPrefetches', 'baselineStarts', 'overflows', 'matchedWriteParents'
)

function Get-DaemonDelta($Before, $After) {
    if (!$Before -or !$After -or !$Before.running -or !$After.running -or
            $Before.pid -ne $After.pid -or $Before.startedAt -ne $After.startedAt) {
        return $null
    }
    $delta = [ordered]@{}
    foreach ($key in $cacheCounters + @('generation', 'daemonCpuSeconds', 'allocatedBytes',
            'workingSetBytes', 'privateBytes')) {
        $delta[$key] = $After.$key - $Before.$key
    }
    return $delta
}

function Resolve-BenchmarkGit([string] $Path) {
    if (!$Path) {
        $names = & "$PSScriptRoot/../scripts/Get-PackageNames.ps1"
        $Path = "$PSScriptRoot/../../../artifacts/portable-base/Portable$($names.SourceRoot)/cmd/git.exe"
        if (![IO.File]::Exists($Path)) {
            $Path = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
        }
    }
    return (Get-Item -LiteralPath $Path).FullName
}

function Get-BenchmarkDaemon([string] $Client) {
    $bundle = Split-Path (Split-Path $Client)
    $daemon = "$bundle/ucrt64/libexec/fastgit/fastgit-daemon.exe"
    if ($Client -ne (Join-Path $bundle 'cmd/git.exe') -or ![IO.File]::Exists($daemon) -or
            ![IO.File]::Exists("$bundle/ucrt64/bin/fastgit-client.dll")) {
        throw 'Use -Exe from a FastGit bundle (cmd/git.exe).'
    }
    return $daemon
}

function Assert-BenchmarkGit([string] $Stock, [string] $Client, [switch] $Standalone) {
    if ($Stock -cnotmatch '^git version [0-9.]+windows\.\d+$') {
        throw 'Use -ReferenceGit to select stock Git for Windows.'
    }
    if ($Standalone) {
        if ($Client -cne $Stock) { throw 'The standalone client did not forward to the selected Git version.' }
    } elseif ($Client -cnotmatch ('^' + [regex]::Escape($Stock) + ' \(FastGit (\d+\.\d+\.\d+)\)$')) {
        throw 'Expected -Exe from a FastGit bundle and -ReferenceGit from the matching stock Git for Windows.'
    }
}
