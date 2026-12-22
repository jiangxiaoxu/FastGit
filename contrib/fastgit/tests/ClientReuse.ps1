#requires -Version 7.2
using namespace System.IO

param([string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if (!$Exe -or [Path]::GetFileName($Exe) -ne 'git.exe') {
	throw 'Pass -Exe <FastGit>/cmd/git.exe and optionally -Git <stock>/cmd/git.exe.'
}
$client = (Get-Item -LiteralPath $Exe).FullName
$root = Split-Path (Split-Path $client)
$direct = "$root/ucrt64/bin/git.exe"
$Exe = (Get-Item -LiteralPath "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe").FullName
if (!$Git) { $Git = $client }
$Git = (Get-Item -LiteralPath $Git).FullName
$bin = Split-Path $Git
$lfs = Join-Path (Split-Path $bin) 'ucrt64/bin'
$path = "$bin;$lfs;$([Environment]::SystemDirectory);$env:SystemRoot"
$utf8 = [Text.Encoding]::UTF8
$porcelain = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
$editor = 'status', '-z', '-uall'
$short = '--no-optional-locks', 'status', '--short', '-uall'
$normal = '--no-optional-locks', 'status', '--short', '-unormal'
$long = '--no-optional-locks', 'status'
$expanded = '--no-optional-locks', 'status', '--long', '-uall'
$branch = @(
	'-c', 'safe.bareRepository=explicit',
	'-c', 'core.hooksPath=NUL',
	'-c', 'core.fsmonitor=false',
	'--no-optional-locks', 'status', '--porcelain=v2', '--branch',
	'--no-ahead-behind', '--ignore-submodules=dirty'
)
$others = 'ls-files', '--others', '--exclude-standard'
$tracked = 'ls-files', '-z'
$stage = 'ls-files', '--stage', '-z'
$filtered = 'ls-files', '-t', '--', 'base/0.txt', 'untracked-1.txt'

function Invoke-Reference(
	[string[]]$Command, [hashtable]$Settings = $shell, [int]$ExpectedExit = 0
) {
	$native = $Settings + @{ FASTGIT_BYPASS = '1' }
	Invoke-Program $Git $Command -Environment $native -ExpectedExit $ExpectedExit
}

function Read-Client([string]$Caller, [string[]]$Command, [int]$ExpectedExit = 0) {
	$settings = $clients[$Caller]
	$program = if ($Caller -eq 'Direct') { $direct } else { $client }
	[File]::Delete($trace)
	$traced = $settings + @{ GIT_TRACE2_EVENT = $trace }
	$actual = Invoke-Program $program $Command -Environment $traced -ExpectedExit -1
	$expected = Invoke-Reference $Command $settings $ExpectedExit
	Assert-ProgramEqual $actual $expected "$Caller $Command"
	if ($Command -contains 'status') {
		$prints = @([File]::ReadLines($trace) | Where-Object {
			$_ -match '"event":"region_enter"' -and $_ -match '"category":"status"' -and
				$_ -match '"label":"print"'
		})
		if ($prints.Count -ne 1) { throw "Expected one foreground status printer for $Caller $Command" }
	}
	Get-Stats -Program $direct
}

function Assert-Shared(
	[string]$Caller, [string[]]$Command, [switch]$NewDirectory, [switch]$Edit,
	[int]$ExpectedExit = 0
) {
	$before = $script:last
	$after = Read-Client $Caller $Command $ExpectedExit
	if (!$after.running -or !$after.watching -or
		$after.pid -ne $before.pid) {
		throw "$first -> $Caller lost PID $($before.pid) on $Command"
	}
	$othersOnly = $Command -contains '--others'
	$indexOnly = $Command -contains 'ls-files' -and !$othersOnly
	Assert-ReadContinuity $before $after "$first -> $Caller $Command" `
		-Others:$othersOnly -IndexOnly:$indexOnly -DeferredDelete
	$valid = $after.overflows -eq $before.overflows
	if ($indexOnly) {
		$valid = $valid -and $after.indexHits -gt $before.indexHits
	} elseif (!$othersOnly) {
		# Each caller still checks the dirty file. A different output
		# format or language does not invalidate the clean neighbors.
		$checked = Get-FastGitTraceValue $trace 'tracked/checked'
		$hits = Get-FastGitTraceValue $trace 'tracked/hits'
		if ($after.journal) {
			$valid = $valid -and $checked -gt 0 -and $hits -gt 0 -and
				$after.trackedHits -gt $before.trackedHits
		} else {
			$valid = $valid -and $null -eq $checked -and $null -eq $hits -and
				!$after.cleanEntries -and $after.trackedHits -eq $before.trackedHits
		}
	}
	if ($othersOnly -or $Command -contains 'status') {
		if ($NewDirectory) {
			$valid = $valid -and $after.directoryMisses -gt $before.directoryMisses -and
				$after.directoryPublishes -gt $before.directoryPublishes
		} else {
			$complete = (Get-FastGitTraceValue $trace 'directory/hit') -eq 1
			$partial = $Edit -and $after.directoryRefreshes -gt $before.directoryRefreshes -and
				(Get-FastGitTraceValue $trace 'directory/reused') -gt 0
			$valid = $valid -and $after.directoryHits -gt $before.directoryHits -and
				($complete -or $partial)
		}
	}
	if (!$valid) {
		$info = @($before, $after) | ConvertTo-Json -Compress
		throw "$first -> $Caller failed to reuse $Command. $info"
	}
	$script:last = $after
}

function Test-MixedReads {
	# Even the first use of a new diff or index format reuses data.
	$diff = '-c', 'diff.autoRefreshIndex=false', '--no-optional-locks', 'diff'
	$names = $diff + @('--name-status', '-z', '--exit-code')
	$raw = $diff + @('--raw', '--no-abbrev')
	foreach ($pass in 1, 2) {
		Assert-Shared IDE $branch
		Assert-Shared PowerShell $tracked
		Assert-Shared PowerShell $names -ExpectedExit 1
		Assert-Shared IDE $stage
		Assert-Shared PowerShell $raw
		Assert-Shared Codex $filtered
	}
}

function Test-PassiveCommands {
	# Only the explicit working directory selects a daemon. The
	# overrides must not redirect management or enable data queries.
	$settings = $shell + @{
		GIT_DIR = "$sandbox/other.git"
		GIT_TEST_UNKNOWN = 'example'
	}
	$before = Get-Stats
	foreach ($running in $true, $false) {
		foreach ($op in 'stats', 'status') {
			$query = '-C', $repo, 'fastgit', $op, '--full', '--json'
			$r = Invoke-Program $client $query $sandbox $settings
			$data = $utf8.GetString($r.Stdout) | ConvertFrom-Json
			if ($data.running -ne $running -or ($running -and
				($data.pid -ne $before.pid -or
				 $data.hits -ne $before.hits -or
				 $data.misses -ne $before.misses -or
				 $data.baselineStarts -ne $before.baselineStarts))) {
				throw "Unexpected passive $op ($running)"
			}
		}
		$stop = '-C', $repo, 'fastgit', 'stop'
		$null = Invoke-Program $client $stop $sandbox $settings
	}
	$null = Invoke-Program $client @('fastgit', 'verify') $repo $settings `
		-ExpectedExit 1
	if ((Get-Stats).running) { throw 'Unexpected daemon restart' }
}

function Test-DisplayOverrides {
	foreach ($key in 'LANGUAGE', 'LC_MESSAGES') {
		$clients.Override = $shell + @{ $key = 'zh_CN' }
		$clients.Override.LC_ALL = ''
		Assert-Shared Override $long
	}
	# The same argv can produce different bytes in each foreground Git.
	$clients.Override = $shell + @{
		GIT_CONFIG_COUNT = '1'
		GIT_CONFIG_KEY_0 = 'status.color'
		GIT_CONFIG_VALUE_0 = 'always'
	}
	if (!$utf8.GetString((Invoke-Reference $short $clients.Override).Stdout).Contains("`e[")) {
		throw 'Expected status.color=always to affect redirected short status'
	}
	Assert-Shared Override $short
	Assert-Shared PowerShell $short
}

$sandbox = New-TestSandbox
$trace = "$sandbox/client.jsonl"
$repo = "$sandbox/client reuse"
$ideDir = "$sandbox/IDE tools"
$codexDir = "$sandbox/Codex tools"
$common = @{
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	LOCALAPPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
	BASH_ENV = ''
}
$shell = $common + @{
	PATH = $path
	COLUMNS = '28'
	TERM = 'xterm-256color'
	LANG = 'en_US.UTF-8'
	LC_ALL = 'POSIX'
	NO_COLOR = ''
}
$clients = @{
	PowerShell = $shell
	IDE = $common + @{
		PATH = "$path;$ideDir"
		COLUMNS = '160'
		TERM = 'xterm'
		LANG = 'en_US.UTF-8'
		GIT_EDITOR = 'editor --wait'
		GIT_SEQUENCE_EDITOR = 'sequence-editor'
		GIT_ASKPASS = "$ideDir/askpass.exe"
		GIT_SSH = "$ideDir/ssh.exe"
		GIT_SSH_COMMAND = 'ide-ssh'
		GIT_SSH_VARIANT = 'ssh'
		GIT_CEILING_DIRECTORIES = $sandbox
		GIT_LFS_SKIP_SMUDGE = '1'
		GIT_PAGER = 'less'
		NO_COLOR = '1'
		GIT_OPTIONAL_LOCKS = '0'
	}
	Codex = $common + @{
		PATH = "$path;$codexDir"
		COLUMNS = '97'
		TERM = 'dumb'
		LANG = 'C.UTF-8'
		LC_ALL = 'C.UTF-8'
		LC_CTYPE = 'C.UTF-8'
		GIT_CONFIG_COUNT = '0'
		GIT_ALLOW_PROTOCOL = 'file'
		GIT_PROTOCOL_FROM_USER = '0'
		GIT_NO_LAZY_FETCH = '1'
		GIT_DISCOVERY_ACROSS_FILESYSTEM = '0'
		GIT_PAGER = 'cat'
		NO_COLOR = '1'
	}
}
$clients.CnShell = $shell.Clone()
$clients.CnShell.LC_ALL = 'zh_CN.UTF-8'
$clients.CnShell.TERM = 'screen-256color'
$clients.CnIDE = $clients.IDE.Clone()
$clients.CnIDE.LC_ALL = 'zh_CN.utf8'
$clients.CnIDE.TERM = 'tmux-256color'
$clients.TwShell = $shell.Clone()
$clients.TwShell.LANG = 'zh_TW.UTF-8'
$clients.TwShell.LC_ALL = 'zh_TW.UTF-8'
try {
	foreach ($dir in $ideDir, $codexDir, "$repo/base", "$repo/tools") {
		[void][Directory]::CreateDirectory($dir)
	}
	$version = Invoke-Program $client @('--version') -Environment $shell
	$native = Invoke-Reference @('--version')
	$suffix = ' \(FastGit [^)]+\)$'
	$have = $utf8.GetString($version.Stdout).Trim() -replace $suffix
	$want = $utf8.GetString($native.Stdout).Trim() -replace $suffix
	if ($have -cne $want) { throw "Git versions differ: $have, $want" }

	$null = Invoke-Reference @('init', '-q', '-b', 'main',
		'--object-format=sha1')
	$null = Invoke-Reference @('config', 'status.showUntrackedFiles', 'all')
	$null = Invoke-Reference @('config', 'core.autocrlf', 'false')
	$null = Invoke-Reference @('config', 'column.status', 'always')
	# Only ordinary, non-racy files can contribute clean stat records.
	$stamp = [DateTime]::UnixEpoch.AddYears(50)
	$files = 16
	for ($i = 0; $i -lt $files; ++$i) {
		$file = "$repo/base/$i.txt"
		[File]::WriteAllText($file, 'base')
		[File]::SetLastWriteTimeUtc($file, $stamp)
	}
	[File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
	[File]::SetLastWriteTimeUtc("$repo/.gitignore", $stamp)
	$null = Invoke-Reference @('add', '--', '.gitignore', 'base')
	$null = Invoke-Reference @('-c', 'user.name=Test',
		'-c', 'user.email=test@example.invalid',
		'commit', '-qm', 'base')
	# A tracked modification keeps the status formats distinguishable.
	[File]::WriteAllText("$repo/base/0.txt", 'local edit')
	[File]::WriteAllText("$repo/tools/ignored.tmp", 'ignored')
	$loose = "$repo/tools/$([char]0xe9) [new].txt"
	foreach ($i in 1..8) {
		[File]::WriteAllText("$repo/untracked-$i.txt", 'other')
	}
	# Give the column printer enough names to wrap at several widths.
	[void][Directory]::CreateDirectory("$repo/loose")
	foreach ($i in 1..130) {
		[File]::WriteAllText("$repo/loose/$i.txt", 'untracked')
	}
	$narrow = Invoke-Reference $long $clients.PowerShell
	$wide = Invoke-Reference $long $clients.IDE
	if ($utf8.GetString($narrow.Stdout) -ceq $utf8.GetString($wide.Stdout)) {
		throw 'Expected the stock Git column layouts to differ'
	}

	# Reverse who seeds the daemon. Every query uses redirected streams.
	$seeds = 'PowerShell', 'IDE', 'Codex', 'CnIDE', 'Direct'
	$clients.Direct = $shell
	$previous = $null
	foreach ($first in $seeds) {
		# Exercise every format once. Each seed must still share the same
		# data across locales and refresh it on creation and deletion.
		$full = $first -eq 'PowerShell'
		$seed = $porcelain
		if ($first -eq 'CnIDE') { $seed = $long }
		Invoke-MonitoredTrial {
			param($retry)
			if ($retry) {
				[File]::Delete($loose)
				# Match the seeding launcher's environment, including PATH.
				$program = if ($first -eq 'Direct') { $direct } else { $client }
				$reset = 'fastgit', 'cache', 'invalidate'
				$null = Invoke-Program $program $reset $repo $clients[$first]
			}
			$script:last = Get-HotReadStats {
				Read-Client $first $seed
			}
			if ($previous -and $last.pid -eq $previous.pid -and
				$last.startedAt -eq $previous.startedAt) {
				throw "$first reused the previous daemon instead of starting its own"
			}
			if (!$last.directoryHits -or !$last.directoryPublishes -or
				($last.journal -and (!$last.trackedHits -or !$last.trackedPublishes -or !$last.cleanEntries))) {
				throw "No warm data for $first. $($last | ConvertTo-Json -Compress)"
			}
			$warm = $last
			if ($first -ne 'Direct') { Assert-Shared Direct $porcelain }
			if ($full) {
				Assert-Shared PowerShell $porcelain
				Assert-Shared IDE $editor
				Assert-Shared PowerShell $short
				Assert-Shared Codex $branch
				Assert-Shared IDE $branch
				Assert-Shared PowerShell $tracked
				Assert-Shared Codex $tracked
				Assert-Shared IDE $others
				Assert-Shared PowerShell $normal -NewDirectory
			}
			# Git renders each locale and column width from the same data.
			$views = 'PowerShell', 'Codex', 'IDE',
				'CnShell', 'CnIDE', 'TwShell'
			foreach ($caller in $views) { Assert-Shared $caller $long }
			if ($full) {
				Test-MixedReads
				Test-DisplayOverrides
				Assert-Shared PowerShell $expanded
				[File]::WriteAllText("$repo/loose/1.txt", 'same name')
				Assert-Shared PowerShell $expanded -Edit
				foreach ($caller in $views) { Assert-Shared $caller $long }
			}

			[File]::WriteAllText($loose, 'new')
			Assert-Shared IDE $editor -Edit
			if ($full) {
				Assert-Shared Codex $normal -Edit
				Assert-Shared PowerShell $others
				Assert-Shared Codex $branch
				Assert-Shared PowerShell $short
				Assert-Shared Codex $porcelain
				Assert-Shared PowerShell $expanded
			}

			[File]::Delete($loose)
			Assert-Shared Codex $others -Edit
			if ($full) {
				Assert-Shared PowerShell $expanded
				Assert-Shared IDE $normal -Edit
				Assert-Shared PowerShell $short
				Assert-Shared IDE $tracked
			}
			$other = if ($first -eq 'Codex') { 'IDE' } else { 'Codex' }
			$verify = Invoke-Program $client @('fastgit', 'verify', '--full') `
				-Environment $clients[$other]
			if (!$utf8.GetString($verify.Stdout).StartsWith(
				"Verified $($files + 1) index entries and all status")) {
				throw "$first -> $other failed full verification"
			}
			Write-Host "$first seeded PID $($last.pid)," `
				"$($last.trackedHits - $warm.trackedHits) tracked hits," `
				"$($last.directoryHits - $warm.directoryHits) directory hits."
		}
		$previous = $last
		if ($full) {
			# The first listing binds the new index. The next two use its
			# identity even though different clients ask for different fields.
			$null = Invoke-Reference @('add', '--', 'untracked-1.txt')
			$prior = Get-Stats
			$script:last = Read-Client PowerShell $filtered
			if ($last.pid -ne $prior.pid -or $last.indexEntries -ne $files + 2 -or
				$last.indexMisses -le $prior.indexMisses -and
				$last.indexTransitions -le $prior.indexTransitions) {
				throw 'The new index was not observed after git add'
			}
			Assert-Shared IDE $stage
			Assert-Shared Codex $tracked
			$null = Invoke-Reference @('rm', '-q', '--cached', '--', 'untracked-1.txt')
			Test-PassiveCommands
			continue
		}
		if ($first -eq 'Direct') {
			# Git resolves PATH in each process. A new HOME\bin does not
			# affect the identity of clean files or directory records.
			[void][Directory]::CreateDirectory("$sandbox/bin")
			$script:last = Get-Stats
			Assert-Shared PowerShell $porcelain
			Assert-Shared Direct $porcelain
		}
		$null = Invoke-Program $Exe @('self', 'stop') $repo $shell
	}
} finally {
	Remove-TestSandbox @($repo)
}
