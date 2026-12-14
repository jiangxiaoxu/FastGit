#requires -Version 7.2
using namespace System.Diagnostics
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[string]$CacheRoot = "$PSScriptRoot/../../../artifacts/gfw-installer"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$CacheRoot = (Get-Item -LiteralPath $CacheRoot).FullName

function Build-ProcessProbe {
	# Use the same pinned compiler as Prepare-Setup.ps1. Do not extract
	# install.iss or run a release installer, even with a custom /DIR.
	$commit = 'a648f79df5fca59d713df85a89a2620f62ee3ff3'
	$archive = Join-Path $CacheRoot "build-extra-$commit.tar.gz"
	$sha =
	'5DA18D01B5BB896349D7F7EBCA4D245989B82D4467162F06044D879A4B28B624'
	if ((Get-FileHash -LiteralPath $archive).Hash -ne $sha) {
		throw "Bad SHA256 for $archive"
	}
	$short = $commit.Substring(0, 7)
	$prefix = "git-for-windows-build-extra-$short/installer"
	$entries = "$prefix/InnoSetup", "$prefix/helpers.inc.iss",
		"$prefix/modules.inc.iss"
	& "$env:SystemRoot/System32/tar.exe" -xzf $archive -C $sandbox `
		--strip-components=2 @entries
	$code = $LASTEXITCODE
	if ($code) { throw "Compiler extraction failed ($code)" }
	foreach ($name in 'Processes.iss', 'StopFSMonitor.iss') {
		[File]::Copy("$PSScriptRoot/../setup/$name", "$sandbox/$name")
	}
	$script = 'SetupProcesses.iss'
	[File]::Copy("$PSScriptRoot/$script", "$sandbox/$script")
	$compiler = "$sandbox/InnoSetup/ISCC.exe"
	$flags = '/Q', "/O$sandbox", $script
	$null = Invoke-Program $compiler $flags $sandbox $isolated

	# Replace the registry, UI and elevation calls in a private copy. The
	# real extraction and child process run only against our own probe.
	$script = 'SetupHotUpdate.iss'
	[File]::Copy("$PSScriptRoot/$script", "$sandbox/$script")
	$code = [File]::ReadAllText("$PSScriptRoot/../setup/HotUpdate.iss").
		Replace('RegQueryStringValue(', 'ProbeQuery(').
		Replace('ShellExec(', 'ProbeElevate(').
		Replace('TaskDialogMsgBox(', 'ProbeDialog(').
		Replace('MsgBox(', 'ProbeMessage(').
		Replace('IsAdmin', 'ProbeAdmin').
		Replace('IsUninstaller', 'ProbeUninstaller').
		Replace('UninstallSilent()', 'ProbeSilent()').
		Replace('WizardSilent()', 'ProbeSilent()')
	[File]::WriteAllText("$sandbox/HotUpdate.iss", $code)
	$flags = '/Q', "/O$sandbox", $script
	$null = Invoke-Program $compiler (@('/DPROBE_HELPER') + $flags) $sandbox $isolated
	$null = Invoke-Program $compiler $flags $sandbox $isolated
}

function Test-HotUpdateRoute([string]$Scenario, [int]$Exit,
		[string]$Action = '', [string[]]$Options = @(),
		[string]$Directory = $other.App) {
	$marker = Join-Path $sandbox ([Path]::GetRandomFileName())
	$log = "$marker.log"
	$folded = $Directory -creplace '[a-z]', { $_.Value.ToUpperInvariant() }
	$rootBytes = [Text.Encoding]::Unicode.GetBytes($folded)
	$id = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($rootBytes))
	$envs = $isolated + @{
		FASTGIT_PROBE_ROOT = $Directory
		FASTGIT_PROBE_CASE = $Scenario
		FASTGIT_PROBE_MARKER = $marker
		FASTGIT_PROBE_MUTEX = "Global\FastGit.full-setup.$id"
	}
	$flags = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
		"/LOG=$log") + $Options
	$probe = Join-Path $sandbox 'SetupHotUpdate.exe'
	$result = Invoke-Program $probe $flags $sandbox $envs -ExpectedExit (-1)
	$actual = if ([File]::Exists($marker)) { [File]::ReadAllText($marker) } else { '' }
	if ($result.ExitCode -ne $Exit -or $actual -cne $Action -or
		($Scenario -eq 'failure' -and
		 ![File]::ReadAllText($log).Contains('FastGit update failed (42)'))) {
		throw "Setup $Scenario $Options returned $($result.ExitCode) with '$actual'"
	}
}

function Test-HotUpdateRoutes {
	# 20 means the original full setup path, 1 means aborted setup.
	$dir = "/DIR=$($other.App)"
	$elevated = '/HOTUPDATE', '/HOTUPDATEMACHINE', $dir
	Test-HotUpdateRoute ui-apply 0 --user
	Test-HotUpdateRoute ui-full 20
	Test-HotUpdateRoute ui-cancel 1
	Test-HotUpdateRoute ui-elevate 0 runas
	Test-HotUpdateRoute ui-decline 1 runas
	Test-HotUpdateRoute ui-child-error 1 runas
	Test-HotUpdateRoute same 20
	Test-HotUpdateRoute silent 20
	Test-HotUpdateRoute uninstall 20
	$unicode = [Directory]::CreateDirectory("$sandbox/Git `u{e9}`u{6d4b}`u{b5}").FullName
	Test-HotUpdateRoute unicode 20 -Directory $unicode
	Test-HotUpdateRoute user 0 --user @('/hotupdate', $dir)
	Test-HotUpdateRoute same 0 --user '/HOTUPDATE'
	Test-HotUpdateRoute machine 0 --machine $elevated
	Test-HotUpdateRoute changed-scope 1 '' $elevated
	Test-HotUpdateRoute unprivileged 1 '' '/HOTUPDATE'
	Test-HotUpdateRoute unprivileged 1 '' $elevated
	Test-HotUpdateRoute failure 1 --user '/HOTUPDATE'
	foreach ($case in 'missing', 'stock', 'newer', 'base', 'both') {
		Test-HotUpdateRoute $case 1 '' '/HOTUPDATE'
	}
	foreach ($arg in '/SKIPIFINUSE', '/VSNOTICE', '/o:PathOption=Cmd',
		'/COMPONENTS=gitlfs', "/DIR=$($target.App)") {
		Test-HotUpdateRoute ui-apply 20 '' $arg
		Test-HotUpdateRoute user 1 '' @('/HOTUPDATE', $arg)
	}
	$state = [Directory]::CreateDirectory("$($other.App)/.fastgit-update").FullName
	foreach ($name in 'lock', 'pending') {
		# Hold a real updater-style lock, including delete-on-close.
		$lock = $null
		if ($name -eq 'lock') {
			$lock = [FileStream]::new("$state/lock", 'CreateNew', 'Write',
				'None', 1, [FileOptions]::DeleteOnClose)
		} else {
			[File]::WriteAllText("$state/pending", 'probe')
		}
		try {
			Test-HotUpdateRoute silent 1
			Test-HotUpdateRoute late 1
			Test-HotUpdateRoute uninstall 1
			Test-HotUpdateRoute base 1
			Test-HotUpdateRoute missing 20
			Test-HotUpdateRoute stock 20
			Test-HotUpdateRoute silent 0 '' '/SKIPIFINUSE'
			Test-HotUpdateRoute silent 0 '' '/VSNOTICE'
			Test-HotUpdateRoute silent 0 '' '/SKIPIFINUSE=1'
			Test-HotUpdateRoute silent 0 '' '/VSNOTICE=1'
			Test-HotUpdateRoute silent 1 '' '/SKIPIFINUSE=0'
			if ($name -eq 'pending') {
				Test-HotUpdateRoute interrupted 0 --user '/HOTUPDATE'
				Test-HotUpdateRoute ui-recover 0 --user
				Test-HotUpdateRoute ui-recover-cancel 1
				Test-HotUpdateRoute ui-recover-machine 0 runas
			} else {
				Test-HotUpdateRoute ui-full 1
			}
		} finally {
			if ($lock) { $lock.Dispose() }
			else { [File]::Delete("$state/pending") }
		}
	}
	[Directory]::Delete($state)
	Write-Output 'Setup hot update routing, scope and failure handling passed.'
}

function Copy-ProbeGit($app) {
	# Copy the real binaries and their DLLs into two disjoint installations.
	$dirs = 'cmd', 'ucrt64/bin', 'ucrt64/libexec/git-core',
		'ucrt64/libexec/fastgit'
	$images = '^(git\.exe|.*\.dll|fastgit-daemon\.(exe|build))$'
	foreach ($dir in $dirs) {
		$dest = [Directory]::CreateDirectory("$app/$dir").FullName
		$files = Get-ChildItem -LiteralPath "$Root/$dir" -File |
			Where-Object Name -Match $images
		foreach ($file in $files) {
			[File]::Copy($file.FullName, "$dest/$($file.Name)")
		}
	}

}

function Start-ProbeDaemons($Fixture) {
	$app = $Fixture.App
	$git = $Fixture.Git
	$null = Invoke-Program @git -Arguments 'fastgit', 'start'
	$stats = Invoke-Program @git -Arguments 'fastgit', 'stats', '--json'
	$json = [Text.Encoding]::UTF8.GetString($stats.Stdout)
	$info = $json | ConvertFrom-Json
	$Fixture.Daemon = Get-Process -Id $info.pid

	$paths = $git.Program, "$app\ucrt64\libexec\git-core\git.exe"
	$prior = @(Get-Process -Name git -ErrorAction SilentlyContinue |
		Where-Object Path -in $paths | ForEach-Object Id)
	$null = Invoke-Program @git -Arguments 'fsmonitor--daemon', 'start'
	$null = Invoke-Program @git -Arguments 'fsmonitor--daemon', 'status'
	$found = @(Get-Process -Name git | Where-Object Path -in $paths |
		Where-Object Id -notin $prior)
	if ($found.Count -ne 1) { throw "Expected one FSMonitor in $app" }
	$Fixture.Monitor = $found[0]
}

function Initialize-ProbeFixture($Fixture) {
	$git = $Fixture.Git
	[void][Directory]::CreateDirectory($git.Directory)
	$null = Invoke-Program @git -Arguments 'init', '-q', '--template='
	Start-ProbeDaemons $Fixture
	# Leave stdin open to model a user command that must not be stopped
	# automatically. Use the builtin directly to retain the exact PID.
	$start = [ProcessStartInfo]::new($git.Program, 'hash-object --stdin')
	$start.WorkingDirectory = $git.Directory
	$start.UseShellExecute = $false
	$start.RedirectStandardInput = $start.RedirectStandardOutput = $true
	$start.Environment.Clear()
	foreach ($pair in $git.Environment.GetEnumerator()) {
		$start.Environment[$pair.Key] = $pair.Value
	}
	$Fixture.Blocker = [Process]::Start($start)
}

$sandbox = New-TestSandbox
$isolated = @{
	SystemRoot = $env:SystemRoot
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	LOCALAPPDATA = $sandbox
	PATH = "$([Environment]::SystemDirectory);$env:SystemRoot"
	TEMP = $sandbox
	TMP = $sandbox
	GIT_CONFIG_GLOBAL = "$sandbox/empty.config"
	GIT_CONFIG_NOSYSTEM = '1'
}
$fixtures = foreach ($name in 'Git', 'Git second', 'Git copy') {
	$app = Join-Path $sandbox ($name -eq 'Git copy' ? $name : 'Git')
	$child = $isolated.Clone()
	$child.PATH = "$app\ucrt64\bin;$($isolated.PATH)"
	@{
		App = $app
		Git = @{
			Program = Join-Path $app 'ucrt64\bin\git.exe'
			Directory = Join-Path $sandbox "$name worktree"
			Environment = $child
		}
		Blocker = $null
		Monitor = $null
		Daemon = $null
	}
}
try {
	Build-ProcessProbe
	$target, $second, $other = $fixtures
	Copy-ProbeGit $target.App
	Copy-ProbeGit $other.App
	Test-HotUpdateRoutes
	foreach ($fixture in $fixtures) { Initialize-ProbeFixture $fixture }
	$probe = Join-Path $sandbox 'SetupProcesses.exe'
	$status = 'fsmonitor--daemon', 'status'
	foreach ($action in 'stale', 'stop', 'end') {
		$flags = '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
			"/Blocker=$($target.Blocker.Id)", "/Action=$action",
			"/FastGit=$($target.Daemon.Id)",
			"/Monitor=$($target.Monitor.Id)"
		$null = Invoke-Program $probe $flags $sandbox $isolated
		if ($other.Blocker.HasExited -or $other.Monitor.HasExited -or
			$other.Daemon.HasExited) {
			throw "Other installation affected ($action)"
		}
		foreach ($f in $target, $second) {
			if ($action -ne 'end' -and $f.Blocker.HasExited) {
				throw "Active git.exe exited ($action)"
			}
			if ($action -eq 'stale') {
				if ($f.Daemon.HasExited -or
					$f.Monitor.HasExited) {
					throw 'Stale PID stopped'
				}
				continue
			}
			if (!$f.Daemon.WaitForExit(5000) -or
				!$f.Monitor.WaitForExit(5000) -or
				$f.Daemon.ExitCode -eq 3 -or
				$f.Monitor.ExitCode -eq 3) {
				throw "Daemon shutdown failed ($action)"
			}
			$git = $f.Git
			$null = Invoke-Program @git -Arguments $status `
				-ExpectedExit 1
			if ($action -eq 'stop') {
				$f.Daemon.Dispose()
				$f.Monitor.Dispose()
				Start-ProbeDaemons $f
			} elseif (!$f.Blocker.WaitForExit(5000) -or
				$f.Blocker.ExitCode -ne 3) {
				throw 'A Git command survived the batch'
			}
		}
	}
	$git = $other.Git
	$null = Invoke-Program @git -Arguments $status
	Write-Output 'Setup batch shutdown, stale PID and isolation passed.'
} finally {
	foreach ($fixture in $fixtures) {
		$git = $fixture.Git
		if ($fixture.Blocker -and !$fixture.Blocker.HasExited) {
			$fixture.Blocker.StandardInput.Close()
		}
		if ([Directory]::Exists("$($git.Directory)/.git")) {
			$git.ExpectedExit = -1
			foreach ($command in 'fsmonitor--daemon', 'fastgit') {
				$git.Arguments = $command, 'stop'
				try {
					$null = Invoke-Program @git
				} catch { Write-Warning $_ }
			}
		}
		$owned = $fixture.Blocker, $fixture.Monitor, $fixture.Daemon
		foreach ($p in $owned) {
			if (!$p) { continue }
			if (!$p.WaitForExit(5000)) {
				Write-Warning "Still running: $($p.Id)"
			}
			$p.Dispose()
		}
	}
	Remove-TestSandbox @()
}
