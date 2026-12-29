#requires -Version 7.2
using namespace System.IO
using namespace System.Security.AccessControl
using namespace System.Threading

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$client = (Get-Item -LiteralPath "$Root/ucrt64/bin/git.exe").FullName
$Exe = (Get-Item -LiteralPath "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe").FullName
$Git = (Get-Item -LiteralPath $Git).FullName
if ($Git -eq $client) { throw 'Use official Git as the reference' }
$format = [DriveInfo]::new([Path]::GetPathRoot([Path]::GetTempPath())).DriveFormat
if ($format -ne 'NTFS' -or [Environment]::ProcessorCount -lt 2) {
	Write-Output 'Skipping scan sessions. The test requires NTFS and at least two processors.'
	return
}

Add-Type -Path "$PSScriptRoot/LfsCowBlocks.cs"
$sandbox = New-TestSandbox
$repo = "$sandbox/tree"
$index = "$repo/.git/index"
try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Git @('init', '-q', '--template=', '-b', 'main', '--object-format=sha1')
	[File]::AppendAllLines("$repo/.git/config", [string[]]@(
		'[core]', 'fscache = false', 'ignoreCase = true', 'preloadIndex = true', 'fsmonitor = false',
		'untrackedCache = false', '[status]', 'showUntrackedFiles = no'
	))
	# Keep one reusable entry. Missing files need three foreground workers
	# on machines with enough cores, without creating 1,500 real files.
	[File]::WriteAllText("$repo/clean", '')
	[File]::SetLastWriteTimeUtc("$repo/clean", [DateTime]::UtcNow.AddMinutes(-5))
	$null = Invoke-Program $Git @('add', 'clean')
	$empty = 'e69de29bb2d1d6434b8b29ae775ad8c2e48c5391'
	$rows = foreach ($i in 1..1500) { "100644 $empty`tmissing/$i`n" }
	$null = Invoke-Program $Git @('update-index', '--index-info') -StdinBytes ([Text.Encoding]::UTF8.GetBytes($rows -join ''))
	$initial = [File]::ReadAllBytes($index)
	$stamp = [File]::GetLastWriteTimeUtc($index)
	$diff = '--no-optional-locks', 'diff-files', '--name-only', '-z', '--'
	$expected = Invoke-Program $Git $diff
	Assert-ListingIndex 'Git diff-files'

	$stream = [File]::OpenRead($index)
	try { $volume = [BitConverter]::ToUInt64([FastGit.Tests.LfsCowBlocks]::FileId($stream), 0) }
	finally { $stream.Dispose() }
	$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
	try {
		$user = $identity.User
		$owner = if ($identity.Owner -eq $user) { 'u' }
			elseif ($identity.Owner.IsWellKnown('BuiltinAdministratorsSid')) { 'a' }
			else { throw "Unexpected token owner $($identity.Owner)" }
	} finally { $identity.Dispose() }
	$base = 'FastGit.scan.v2.{0:X16}.{1}.{2}' -f $volume, $user.Value, $owner
	$security = [EventWaitHandleSecurity]::new()
	$security.SetOwner($user)
	$security.AddAccessRule([EventWaitHandleAccessRule]::new($user, 'FullControl', 'Allow'))
	$trace = "$sandbox/reader.jsonl".Replace('\', '/')

	# Model peers in another session with global markers only. Identically
	# named local markers must stay untouched. Never reset a live peer.
	foreach ($role in 'b', 'f') {
		$slots = ".${role}0", ".${role}1"
		if ($role -eq 'b') { $slots += '' } # Foreground reader awaiting acknowledgement.
		$markers = @{}
		try {
			foreach ($scope in 'Local', 'Global') {
				foreach ($slot in $slots) {
					$name = "$scope\$base$slot"
					$created = $false
					$markers[$name] = [EventWaitHandleAcl]::Create($false, 'ManualReset', $name, [ref]$created, $security)
					if (!$created) { throw "Scan marker already in use. $name" }
				}
			}
			if ($role -eq 'b') {
				$null = Invoke-Program $Exe @('self', 'cache', 'rebuild')
				$done = Get-Stats -Wait
				if (!$done.running -or !$done.watching -or $done.rebuildsCompleted -ne 1 -or
					$done.rebuildsFailed -or $done.indexEntries -ne 1501) {
					throw "Expected one explicit rebuild. $($done | ConvertTo-Json -Compress)"
				}
				if (!$done.journal) { Write-Output 'Skipping scan sessions without a live journal.'; return }
				if ($done.cleanEntries -ne 1) { throw "Unexpected clean entries after rebuild. $($done.cleanEntries)" }
			} else {
				$actual = Invoke-Program $client $diff -Environment @{ GIT_TRACE2_EVENT = $trace } -ExpectedExit -1
			}
			foreach ($name in $markers.Keys) {
				if ($markers[$name].WaitOne(0) -ne $name.StartsWith('Global\')) { throw "Unexpected scan signal. $name" }
			}
		} finally {
			foreach ($marker in $markers.Values) { $marker.Dispose() }
		}
		Assert-ListingIndex "FastGit scan $role"
	}
	Assert-ProgramEqual $actual $expected 'required foreground preload'
	$requested = Get-FastGitTraceValue $trace 'scan/requested_workers'
	$granted = Get-FastGitTraceValue $trace 'scan/granted_workers'
	$workers = Get-FastGitTraceValue $trace 'tracked/workers'
	if ((Get-FastGitTraceValue $trace 'tracked/hits') -ne 1 -or
		(Get-FastGitTraceValue $trace 'tracked/checked') -ne 1500) {
		throw 'Expected one reused clean entry and 1,500 required checks'
	}
	if ($requested -notin 2, 3 -or $granted -ne $requested -or $workers -ne $granted -or
		(Get-FastGitTraceValue $trace 'scan/contention') -ne 0) {
		throw "Required preload lost workers. Requested $requested, granted $granted, ran $workers"
	}
	Write-Host 'Global scan markers, rebuild yield and required foreground workers passed.'
} finally {
	Remove-TestSandbox @($repo)
}
