#requires -Version 7.2
param([string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if (!$Exe) {
	$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe"
}
$client = $Exe = (Get-Item -LiteralPath $Exe).FullName
$manage = 'self'
if ([IO.Path]::GetFileName($client) -eq 'git.exe') {
	$manage = 'fastgit'
	$root = Split-Path (Split-Path $client)
	$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
	if (!$Git) { $Git = $client }
}
if (!$Git) {
	$Git = (Get-Command git.exe -CommandType Application |
		Select-Object -First 1).Source
}
$Git = (Get-Item -LiteralPath $Git).FullName
$settings = @{}
if ($manage -eq 'self') { $settings.PATH = "$(Split-Path $Git);$env:PATH" }
$version = [IO.File]::ReadAllText("$PSScriptRoot/../VERSION").Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid VERSION: $version" }
$label = [regex]::Escape($version)
$summaryKeys = 'running', 'clientVersion', 'daemonVersion', 'pid', 'root',
	'startedAt', 'priorityClass', 'processorAffinity', 'efficiencyCoresOnly',
	'workingSetBytes', 'watching', 'journal', 'hits', 'misses', 'fullScans',
	'incrementalScans', 'overflows', 'forwarded'

function Read-Stats {
	$result = Invoke-Program $client (@($manage) + $args) -Environment $settings
	if ($result.Stderr.Length) { throw [Text.Encoding]::UTF8.GetString($result.Stderr) }
	$text = [Text.Encoding]::UTF8.GetString($result.Stdout)
	if ($args -notcontains '--json') { return $text }

	$data = $text | ConvertFrom-Json
	$daemon = if ($data.running) { $version }
	if ($data.running -isnot [bool] -or $data.clientVersion -cne $version -or
		$daemon -cne $data.daemonVersion -or
		$text -cnotmatch '(?m)^[ \t]+"clientVersion":' -or
		($data.running -and ($data.root -ne $repo -or !$text.Contains('工作树')))) {
		throw "Unexpected $args output: $text"
	}
	$data
}

function Test-Stopped {
	$text = Read-Stats stats
	if ($text -notmatch "^FastGit\s+$label\s+daemon\s+stopped\b") {
		throw "Unexpected stopped message: $text"
	}
	foreach ($view in (Read-Stats stats --json), (Read-Stats status --full --json)) {
		if ($view.running -or $view.PSObject.Properties.Name.Count -ne 3) {
			throw "Expected only the client version and stopped state: $view"
		}
	}
}

function Test-Running([bool]$Watching) {
	$before = Read-Stats stats --full --json
	if (!$before.running -or $before.pid -ne $daemonId -or $before.watching -ne $Watching -or
		[bool]$before.fullScans -ne $Watching -or !$before.git -or
		!$before.startedAt -or $before.workingSetBytes -le 0) {
		throw "Unexpected daemon state (watching=$Watching): $before"
	}
	$keys = $summaryKeys
	foreach ($key in 'lastGap', 'lastFallback') {
		if ($before.$key) { $keys += $key }
	}
	$summary = Read-Stats stats --json
	$alias = Read-Stats status --json
	foreach ($view in $summary, $alias) {
		if (Compare-Object $keys $view.PSObject.Properties.Name -CaseSensitive) {
			throw "Unexpected summary fields: $view"
		}
	}
	$text = Read-Stats stats
	$full = Read-Stats stats --full
	$header = "^FastGit\s+$label\s+daemon\s+$label\s+\(PID $($before.pid)\)"
	foreach ($view in $text, $full) {
		if (!$view.Contains($repo) -or $view -notmatch $header -or
			$view -notmatch '\d\d:\d\d:\d\d' -or $view -notmatch '\bMiB\b') {
			throw "Missing worktree, PID, time, memory or versions: $view"
		}
	}
	if ($text.Contains($before.git) -or !$full.Contains($before.git)) {
		throw "Expected Git path only in the detailed output: $full"
	}
	if ($before.failedDiscoveries -ne 0 -or $full.Contains('Candidate limit') -ne $Watching -or
		($Watching -and ($before.candidateLimit -ne 512 -or $before.metadataCandidateLimit -ne 4096)) -or
		(!$Watching -and ($null -ne $before.candidateLimit -or $null -ne $before.metadataCandidateLimit))) {
		throw "Unexpected scan budget or eager index read: $full"
	}

	$after = Read-Stats status --json --full
	foreach ($view in $summary, $alias, $after) {
		foreach ($key in 'pid', 'watching', 'hits', 'misses', 'fullScans',
			'incrementalScans', 'forwarded') {
			if ($view.$key -ne $before.$key) { throw "Query changed $key in $view" }
		}
	}
	foreach ($key in 'baselineStarts', 'statScans', 'gitCalls') {
		if ($after.$key -ne $before.$key) { throw "Query changed $key in $after" }
	}
}

$sandbox = New-TestSandbox
$repo = Join-Path $sandbox 'FastGit stats with a long path and spaces 工作树'
try {
	[void][IO.Directory]::CreateDirectory($repo)
	$native = @{ FASTGIT_BYPASS = '1' }
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main') -Environment $native
	[IO.File]::WriteAllText("$repo/file", 'tracked')
	$null = Invoke-Program $Git @('add', '--', 'file') -Environment $native
	$null = Invoke-Program $Git @('-c', 'user.name=Test', '-c',
		'user.email=test@example.invalid', 'commit', '-qm', 'base') -Environment $native

	foreach ($command in 'stats', 'status') {
		$help = Read-Stats $command --help
		if (!$help.Contains("$command [--full] [--json]")) {
			throw "Missing stats options in $help"
		}
	}
	foreach ($invalid in @('stats', '--full', '--full'), @('status', '--json', '--json'),
		@('stats', '--unknown'), @('status', '--short')) {
		$bad = Invoke-Program $client (@($manage) + $invalid) -ExpectedExit 2
		if ($bad.Stdout.Length -or !$bad.Stderr.Length) { throw "Bad error for $invalid" }
	}
	Test-Stopped
	$start = Invoke-Program $client @($manage, 'start') -Environment $settings
	if ([Text.Encoding]::UTF8.GetString($start.Stdout) -notmatch '\bPID (\d+)\b') {
		throw 'Missing PID after start'
	}
	$daemonId = [int]$Matches[1]
	Test-Running $false
	$null = Invoke-Program $client @('--no-optional-locks', 'status',
		'--porcelain=v2', '-z', '-uall') -Environment $settings
	Test-Running $true
	$null = Invoke-Program $client @($manage, 'stop') -Environment $settings
	Test-Stopped
	Write-Host "FastGit $version passive stats and status passed."
} finally {
	Remove-TestSandbox @($repo)
}
