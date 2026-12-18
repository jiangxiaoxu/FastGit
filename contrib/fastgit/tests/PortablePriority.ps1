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

# Derive the expected mask from CPU sets independently of Git's core query.
Add-Type -Namespace FastGit -Name TestCpuSets -MemberDefinition @'
[DllImport("kernel32.dll")]
public static extern ushort GetActiveProcessorGroupCount();

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool GetSystemCpuSetInformation(
	[Out] byte[] data, int length, out int size, IntPtr process, int flags);

[StructLayout(LayoutKind.Explicit)]
struct CpuSet {
	[FieldOffset(0)] public int Size;
	[FieldOffset(4)] public int Type;
	[FieldOffset(14)] public byte LogicalProcessorIndex;
	[FieldOffset(18)] public byte EfficiencyClass;
}

public static long EfficiencyMask()
{
	GetSystemCpuSetInformation(null, 0, out int size, IntPtr.Zero, 0);
	var data = new byte[size];
	if (!GetSystemCpuSetInformation(data, size, out size, IntPtr.Zero, 0))
		throw new System.ComponentModel.Win32Exception();

	var classes = new long[256];
	for (int i = 0; i < size; ) {
		var cpu = MemoryMarshal.Read<CpuSet>(data.AsSpan(i));
		if (cpu.Type == 0) // CpuSetInformation
			classes[cpu.EfficiencyClass] |=
				1L << cpu.LogicalProcessorIndex;
		i += cpu.Size;
	}
	var present = Array.FindAll(classes, bits => bits != 0);
	return present.Length < 2 ? 0 : present[0];
}
'@

function Assert-Scheduling([Process]$Process, $Name, $Expected, $Mask) {
	$actual = $Process.PriorityClass.ToString()
	if ($actual -cne $Expected) {
		throw "$Name priority $actual, expected $Expected"
	}
	if ($null -ne $Mask) {
		$actual = '0x{0:X}' -f $Process.ProcessorAffinity.ToInt64()
		if ($actual -cne $Mask) {
			throw "$Name affinity $actual, expected $Mask"
		}
	}
}

function Test-GitPriority([string]$Binary, [string]$Expected, $Mask) {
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
		Assert-Scheduling $p $Binary $Expected $Mask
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

function Test-Settings($Priority, $Affinity, $Expected, $Mask,
	[switch]$Bypass) {
	$system = [Environment]::SystemDirectory
	$settings = @{
		PATH = "$Root\cmd;$system;$env:SystemRoot"
		USERPROFILE = $sandbox
		LOCALAPPDATA = $sandbox
		APPDATA = $sandbox
		TEMP = $sandbox
		TMP = $sandbox
	}
	if ($null -ne $Priority) { $settings.FASTGIT_PRIORITY = $Priority }
	if ($Affinity) { $settings.FASTGIT_AFFINITY = $Affinity }
	if ($Bypass) { $settings.FASTGIT_BYPASS = '1' }
	$label = $Priority ?? '<unset>'
	Write-Host "Priority='$label' ($Expected) affinity=$Affinity mask=$Mask" `
		"bypass=$Bypass"
	Test-GitPriority 'ucrt64/bin/git.exe' $Expected $Mask
	Test-GitPriority 'ucrt64/libexec/git-core/git.exe' $Expected $Mask
	if ($Bypass) { return }

	$null = Invoke-Program $git @('fastgit', 'restart') $repo $settings
	$started = Get-Stats
	# Exercise the process selected by a real data request, even when
	# an explicit start has not initialized a worktree watch yet.
	$list = Invoke-Program $git @('ls-files', '-z') $repo $settings
	$stats = Get-Stats
	if (!$started.running -or !$stats.running -or $stats.pid -ne $started.pid -or
		$stats.indexEntries -ne 1 -or
		$stats.indexHits + $stats.indexMisses -ne $started.indexHits + $started.indexMisses + 1 -or
		$list.Stderr.Length -or [Text.Encoding]::UTF8.GetString($list.Stdout) -cne "seed`0") {
		throw 'The scheduled daemon did not serve this index request'
	}
	$only = $null
	if ($systemEfficiency) {
		$bits = [Convert]::ToInt64($Mask, 16)
		$only = ($bits -band $systemEfficiency) -eq $bits
	}
	if ($stats.priorityClass -cne $Expected -or
		![object]::Equals($stats.processorAffinity, $Mask) -or
		![object]::Equals($stats.efficiencyCoresOnly, $only)) {
		$got = "$($stats.priorityClass) $($stats.processorAffinity)"
		$got += " $($stats.efficiencyCoresOnly)"
		throw "Daemon reports $got, expected $Expected $Mask $only"
	}
	$process = [Process]::GetProcessById($stats.pid)
	try { Assert-Scheduling $process daemon $Expected $Mask }
	finally { $process.Dispose() }
}

$inherited = $efficient = $null
$systemEfficiency = 0
$parent = [Process]::GetCurrentProcess()
try {
	# With no priority flags Windows inherits only Idle and BelowNormal.
	$default = $parent.PriorityClass.ToString()
	if ($default -notin 'Idle', 'BelowNormal') { $default = 'Normal' }
	if ([FastGit.TestCpuSets]::GetActiveProcessorGroupCount() -eq 1) {
		$allowed = $parent.ProcessorAffinity.ToInt64()
		$inherited = '0x{0:X}' -f $allowed
		$systemEfficiency = [FastGit.TestCpuSets]::EfficiencyMask()
		$limit = $systemEfficiency -band $allowed
		$efficient = if ($limit) { '0x{0:X}' -f $limit } else { $inherited }
	}
} finally { $parent.Dispose() }

$sandbox = New-TestSandbox
$repo = "$sandbox/repo"
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $git @('init', '-q', '-b', 'main')
	[File]::WriteAllText("$repo/seed", 'data')
	[File]::SetLastWriteTimeUtc("$repo/seed", [DateTime]::UnixEpoch.AddYears(50))
	$null = Invoke-Program $git @('add', '--', 'seed') -Environment @{ FASTGIT_BYPASS = '1' }
	Test-Settings $null '' $default $inherited
	Test-Settings '' '' $default $inherited
	Test-Settings normal '' Normal $inherited
	Test-Settings HIGH '' High $inherited
	Test-Settings above-normal '' AboveNormal $inherited
	Test-Settings invalid '' $default $inherited
	Test-Settings HIGH efficiency-extra High $inherited
	Test-Settings $null efficiency $default $efficient
	Test-Settings above-normal efficiency AboveNormal $efficient
	Test-Settings HIGH EfFiCiEnCy High $efficient
	Test-Settings HIGH efficiency High $efficient -Bypass
	Test-Settings $null efficiency $default $efficient -Bypass
} finally {
	Remove-TestSandbox @($repo)
}
