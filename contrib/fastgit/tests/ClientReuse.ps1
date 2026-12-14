#requires -Version 7.2
using namespace System.IO

param([string]$Exe, [string]$Git)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if (!$Exe) {
	$Exe = "$PSScriptRoot/../src/FastGit/bin/Release/net10.0/fastgit.exe"
}
$client = $Exe = (Get-Item -LiteralPath $Exe).FullName
$manage = 'self'
if ([Path]::GetFileName($client) -eq 'git.exe') {
	$manage = 'fastgit'
	# Commands.ps1 expects the independent manager for cleanup.
	$root = Split-Path (Split-Path $client)
	$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
	if (!$Git) { $Git = $client }
}
if (!$Git) {
	$Git = (Get-Command git.exe -CommandType Application |
		Select-Object -First 1).Source
}
$Git = (Get-Item -LiteralPath $Git).FullName
$bin = Split-Path $Git
$lfs = Join-Path (Split-Path $bin) 'ucrt64/bin'
$path = "$bin;$lfs;$([Environment]::SystemDirectory);$env:SystemRoot"
$utf8 = [Text.Encoding]::UTF8
$porcelain = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
$editor = 'status', '-z', '-uall'
$short = 'status', '--short', '-uall'
$normal = 'status', '--short', '-unormal'
$long = @('status')
$branch = @(
	'-c', 'safe.bareRepository=explicit',
	'-c', 'core.hooksPath=NUL',
	'-c', 'core.fsmonitor=false',
	'--no-optional-locks', 'status', '--porcelain=v2', '--branch',
	'--no-ahead-behind', '--ignore-submodules=dirty'
)
$others = 'ls-files', '--others', '--exclude-standard'
$tracked = 'ls-files', '-z'

function Invoke-Reference([string[]]$Command, [hashtable]$Settings = $shell) {
	$native = $Settings + @{ FASTGIT_BYPASS = '1' }
	Invoke-Program $Git $Command -Environment $native
}

function Read-Client([string]$Caller, [string[]]$Command) {
	$settings = $clients[$Caller]
	$program = if ($Caller -eq 'Direct') { $direct } else { $client }
	$actual = Invoke-Program $program $Command -Environment $settings `
		-ExpectedExit -1
	$expected = Invoke-Reference $Command $settings
	Assert-ProgramEqual $actual $expected "$Caller $Command"
	$stats = 'self', 'stats', '--full', '--json'
	$result = Invoke-Program $Exe $stats -Environment $settings
	$utf8.GetString($result.Stdout) | ConvertFrom-Json
}

function Assert-Shared(
	[string]$Caller, [string[]]$Command, [switch]$NewView, [switch]$Edit
) {
	$before = $script:last
	$after = Read-Client $Caller $Command
	if (!$after.running -or !$after.watching -or
		$after.pid -ne $before.pid) {
		throw "$first -> $Caller lost PID $($before.pid) on $Command"
	}
	Assert-ReadContinuity $before $after "$first -> $Caller $Command" `
		-IndexOnly:($Command[0] -eq 'ls-files' -and
			$Command -notcontains '--others')
	# A native bypass can leave fullScans and forwarded unchanged.
	$hits = $after.hits - $before.hits
	$misses = $after.misses - $before.misses
	if ($after.fullScans -ne $before.fullScans -or
		$after.untrackedScans -ne $before.untrackedScans -or
		$after.forwarded -ne $before.forwarded -or
		$hits + $misses -lt 1 -or
		(!$NewView -and ($hits -lt 1 -or $misses)) -or
		(!$NewView -and !$Edit -and
		 $after.gitCalls -ne $before.gitCalls) -or
		($Edit -and
		 $after.incrementalScans -le $before.incrementalScans)) {
		$info = @($before, $after) | ConvertTo-Json -Compress
		throw "$first -> $Caller failed to reuse $Command. $info"
	}
	$script:last = $after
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
			$query = '-C', $repo, $manage, $op, '--full', '--json'
			$r = Invoke-Program $client $query $sandbox $settings
			$data = $utf8.GetString($r.Stdout) | ConvertFrom-Json
			if ($data.running -ne $running -or ($running -and
				($data.pid -ne $before.pid -or
				 $data.hits -ne $before.hits -or
				 $data.misses -ne $before.misses -or
				 $data.gitCalls -ne $before.gitCalls))) {
				throw "Unexpected passive $op ($running)"
			}
		}
		$stop = '-C', $repo, $manage, 'stop'
		$null = Invoke-Program $client $stop $sandbox $settings
	}
	$null = Invoke-Program $client @($manage, 'verify') $repo $settings `
		-ExpectedExit 1
	if ((Get-Stats).running) { throw 'Unexpected daemon restart' }
}

function Test-DisplayOverrides {
	foreach ($key in 'LANGUAGE', 'LC_MESSAGES') {
		$clients.Override = $shell + @{ $key = 'zh_CN' }
		$before = Get-Stats
		$after = Read-Client Override $long
		if ($after.pid -ne $before.pid -or
			$after.forwarded -ne $before.forwarded + 1 -or
			$after.hits -ne $before.hits) {
			throw "Expected native status for $key"
		}
	}
}

$sandbox = New-TestSandbox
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
	# Build one native baseline outside the racy timestamp window.
	$stamp = [DateTime]::UnixEpoch.AddYears(50)
	for ($i = 0; $i -lt 4096; ++$i) {
		$file = "$repo/base/$i.txt"
		[File]::WriteAllText($file, 'base')
		[File]::SetLastWriteTimeUtc($file, $stamp)
	}
	[File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
	[File]::SetLastWriteTimeUtc("$repo/.gitignore", $stamp)
	$null = Invoke-Reference @('add', '-A')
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
	$narrow = Invoke-Reference $long $clients.PowerShell
	$wide = Invoke-Reference $long $clients.IDE
	if ($utf8.GetString($narrow.Stdout) -ceq $utf8.GetString($wide.Stdout)) {
		throw 'Expected the stock Git column layouts to differ'
	}

	# Reverse who seeds the daemon. Every query uses redirected streams.
	$seeds = 'PowerShell', 'IDE', 'Codex', 'CnIDE'
	if ($manage -eq 'fastgit') {
		$direct = "$root/ucrt64/bin/git.exe"
		$clients.Direct = $shell
		$seeds += 'Direct'
	}
	foreach ($first in $seeds) {
		$seed = $porcelain
		if ($first -eq 'CnIDE') { $seed = $long }
		Invoke-MonitoredTrial {
			param($retry)
			if ($retry) {
				[File]::Delete($loose)
				$reset = 'self', 'cache', 'invalidate'
				$null = Invoke-Program $Exe $reset $repo $clients[$first]
			}
			$script:last = Get-HotReadStats {
				Read-Client $first $seed
			}
			if (!$last.nativeScans -or $last.forwarded) {
				throw "No native scan: $first. $($last.scanFallback)"
			}
			$warm = $last
			if ($manage -eq 'fastgit') {
				Assert-Shared Direct $porcelain
				Assert-Shared PowerShell $porcelain
			}
			Assert-Shared IDE $editor
			Assert-Shared PowerShell $short
			Assert-Shared Codex $branch -NewView
			Assert-Shared IDE $branch
			Assert-Shared PowerShell $tracked -NewView
			Assert-Shared Codex $tracked
			Assert-Shared IDE $others
			Assert-Shared PowerShell $normal -NewView
			# Different display environments share the same worktree
			# records. Each gets its own exact long-format reply.
			$views = 'PowerShell', 'Codex', 'IDE',
				'CnShell', 'CnIDE', 'TwShell'
			foreach ($caller in $views) {
				if ($caller -eq 'CnIDE' -and
					$first -eq 'CnIDE') {
					Assert-Shared $caller $long
					continue
				}
				$prior = $last
				Assert-Shared $caller $long -NewView
				if ($last.misses -le $prior.misses) {
					throw "Reused text for $caller"
				}
			}
			foreach ($caller in $views) {
				Assert-Shared $caller $long
			}

			[File]::WriteAllText($loose, 'new')
			$prior = $last
			Assert-Shared IDE $editor -Edit
			# A late notification can trigger one more verified pass.
			# Each pass must serve both views from a single listing.
			$passes = $last.incrementalScans - $prior.incrementalScans
			if ($passes -notin 1, 2 -or
				$last.hits -ne $prior.hits + $passes -or
				$last.gitCalls -ne $prior.gitCalls + $passes) {
				$info = @($prior, $last) | ConvertTo-Json -Compress
				throw "Expected one shared untracked listing. $info"
			}
			Assert-Shared Codex $normal
			Assert-Shared PowerShell $others
			Assert-Shared Codex $branch -NewView
			Assert-Shared PowerShell $short
			Assert-Shared Codex $porcelain

			[File]::Delete($loose)
			Assert-Shared Codex $others -Edit
			Assert-Shared IDE $normal
			Assert-Shared PowerShell $short
			Assert-Shared IDE $tracked
			if ($last.sharedReads -le $warm.sharedReads) {
				throw 'Missing cross-client reads in stats'
			}
			$other = if ($first -eq 'Codex') { 'IDE' } else { 'Codex' }
			$verify = Invoke-Program $client @($manage, 'verify', '--full') `
				-Environment $clients[$other]
			if (!$utf8.GetString($verify.Stdout).StartsWith(
				'Verified 4097 index entries and all status')) {
				throw "$first -> $other failed full verification"
			}
			$updates = $last.incrementalScans - $warm.incrementalScans
			Write-Host "$first seeded PID $($last.pid)," `
				"$($last.hits - $warm.hits) hits," `
				"$updates updates."
		}
		if ($first -eq 'PowerShell') {
			Test-DisplayOverrides
			Test-PassiveCommands
			continue
		}
		if ($first -eq 'Direct') {
			# A new HOME\bin takes priority only on a direct launch.
			# Its daemon must no longer answer the wrapper's reads.
			[void][Directory]::CreateDirectory("$sandbox/bin")
			$after = Read-Client PowerShell $porcelain
			if (!$after.running -or $after.pid -eq $last.pid) {
				throw 'Direct launch kept a stale PATH after bin appeared'
			}
			$next = Read-Client Direct $porcelain
			if ($next.forwarded -ne $after.forwarded + 1) {
				throw 'Direct launch ignored an existing HOME\bin'
			}
		}
		$null = Invoke-Program $Exe @('self', 'stop') $repo $shell
	}
} finally {
	Remove-TestSandbox @($repo)
}
