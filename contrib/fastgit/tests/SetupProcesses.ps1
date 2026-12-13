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
}

function Initialize-ProbeFixture($Fixture) {
	# Copy the real binaries and their DLLs into two disjoint installations.
	$app = $Fixture.App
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

	$git = $Fixture.Git
	[void][Directory]::CreateDirectory($git.Directory)
	$null = Invoke-Program @git -Arguments 'init', '-q', '--template='
	$null = Invoke-Program @git -Arguments 'fastgit', 'start'
	$stats = Invoke-Program @git -Arguments 'fastgit', 'stats', '--json'
	$json = [Text.Encoding]::UTF8.GetString($stats.Stdout)
	$info = $json | ConvertFrom-Json
	$Fixture.Daemon = Get-Process -Id $info.pid

	$null = Invoke-Program @git -Arguments 'fsmonitor--daemon', 'start'
	$null = Invoke-Program @git -Arguments 'fsmonitor--daemon', 'status'
	$paths = $git.Program, "$app\ucrt64\libexec\git-core\git.exe"
	$found = @(Get-Process -Name git | Where-Object Path -in $paths)
	if ($found.Count -ne 1) { throw "Expected one FSMonitor in $app" }
	$Fixture.Monitor = $found[0]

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
$fixtures = foreach ($name in 'Git', 'Git copy') {
	$app = Join-Path $sandbox $name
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
	foreach ($fixture in $fixtures) { Initialize-ProbeFixture $fixture }
	$target, $other = $fixtures
	$probe = Join-Path $sandbox 'SetupProcesses.exe'
	$flags = '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
		"/Blocker=$($target.Blocker.Id)"
	$stop = $flags + '/Action=stop' + "/FastGit=$($target.Daemon.Id)" +
		"/Monitor=$($target.Monitor.Id)"
	$null = Invoke-Program $probe $stop $sandbox $isolated
	if (!$target.Daemon.WaitForExit(5000) -or
		!$target.Monitor.WaitForExit(5000) -or
		$target.Blocker.HasExited) {
		throw 'Expected only the two target daemons to stop'
	}
	$git = $target.Git
	$status = 'fsmonitor--daemon', 'status'
	$null = Invoke-Program @git -Arguments $status -ExpectedExit 1
	$end = $flags + '/Action=end'
	$null = Invoke-Program $probe $end $sandbox $isolated
	if (!$target.Blocker.WaitForExit(5000) -or
		$target.Blocker.ExitCode -ne 3) {
		throw 'The selected git.exe was not terminated'
	}
	if ($other.Blocker.HasExited -or $other.Monitor.HasExited -or
		$other.Daemon.HasExited) {
		throw 'Probe affected another Git installation'
	}
	$git = $other.Git
	$null = Invoke-Program @git -Arguments $status
	Write-Output 'Setup process isolation and termination passed.'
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
