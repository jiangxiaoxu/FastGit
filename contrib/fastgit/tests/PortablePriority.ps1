#requires -Version 7.2
using namespace System.Diagnostics
using namespace System.IO

param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$git = "$Root/cmd/git.exe"
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
$sandbox = New-TestSandbox
$repo = "$sandbox/repo"

function Test-GitPriority([string]$Binary, [string]$Expected) {
	# Keep a real Git builtin alive until it has processed a request.
	# This avoids sampling the launcher's priority or racing startup.
	$start = [ProcessStartInfo]::new("$Root/$Binary", 'cat-file --batch')
	$start.WorkingDirectory = $repo
	$start.UseShellExecute = $false
	$start.CreateNoWindow = $true
	$start.RedirectStandardInput = $true
	$start.RedirectStandardOutput = $true
	$start.RedirectStandardError = $true
	$start.Environment.Clear()
	foreach ($key in $settings.Keys) {
		$start.Environment[$key] = $settings[$key]
	}
	$start.Environment['SystemRoot'] = $env:SystemRoot
	$start.Environment['HOME'] = $sandbox
	$start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
	$start.Environment['GIT_CONFIG_GLOBAL'] = "$sandbox/empty.config"
	$p = [Process]::Start($start)
	try {
		$p.StandardInput.Write("HEAD`n")
		$p.StandardInput.Flush()
		$line = $p.StandardOutput.ReadLineAsync()
		if (!$line.Wait(10000) -or $line.Result -cne 'HEAD missing') {
			throw "No batch response from $Binary"
		}
		$p.Refresh()
		if ($p.PriorityClass.ToString() -cne $Expected) {
			throw "Expected $Expected for $Binary"
		}
		$p.StandardInput.Close()
		if (!$p.WaitForExit(5000) -or $p.ExitCode -or
			$p.StandardError.ReadToEnd()) {
			throw "Unexpected exit or diagnostic from $Binary"
		}
	} finally {
		if (!$p.HasExited) { $p.Kill($true) }
		$p.Dispose()
	}
}

try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $git @('init', '-q', '-b', 'main')
	$system = [Environment]::SystemDirectory
	$settings = @{
		PATH = "$Root\cmd;$system;$env:SystemRoot"
		USERPROFILE = $sandbox
		LOCALAPPDATA = $sandbox
		APPDATA = $sandbox
		TEMP = $sandbox
		TMP = $sandbox
	}
	$cases = [ordered]@{
		'' = 'AboveNormal'
		'normal' = 'Normal'
		'HIGH' = 'High'
		'above-normal' = 'AboveNormal'
		'invalid' = 'AboveNormal'
	}
	foreach ($key in $cases.Keys) {
		if ($key) { $settings.FASTGIT_PRIORITY = $key }
		$want = $cases[$key]
		Test-GitPriority 'ucrt64/bin/git.exe' $want
		Test-GitPriority 'ucrt64/libexec/git-core/git.exe' $want
		$restart = 'fastgit', 'restart'
		$null = Invoke-Program $git $restart $repo $settings
		$stats = Get-Stats
		$process = [Process]::GetProcessById($stats.pid)
		try {
			if ($stats.priorityClass -cne $want -or
				$process.PriorityClass.ToString() -cne $want) {
				throw "Expected $want for daemon '$key'"
			}
		} finally { $process.Dispose() }
		Write-Host "FASTGIT_PRIORITY='$key' Git and daemon $want."
	}
} finally {
	Remove-TestSandbox @($repo)
}
