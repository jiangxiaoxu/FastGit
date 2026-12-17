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
if ([Path]::GetFileName($client) -eq 'git.exe') {
	$root = Split-Path (Split-Path $client)
	$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
	if (!$Git) { $Git = $client }
}
if (!$Git) { $Git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source }
$Git = (Get-Item -LiteralPath $Git).FullName
$utf8 = [Text.Encoding]::UTF8

function Invoke-Native([string[]]$Command, [int]$Exit = 0, [byte[]]$StdinBytes = @()) {
	Invoke-Program $Git $Command -Environment @{ FASTGIT_BYPASS = '1' } `
		-ExpectedExit $Exit -StdinBytes $StdinBytes
}

function Read-PathQuery([string[]]$Command, [int]$Exit = 0, [byte[]]$StdinBytes = @()) {
	$bytes = [File]::ReadAllBytes($index)
	$time = [File]::GetLastWriteTimeUtc($index)
	$actual = Invoke-Program $client $Command -ExpectedExit -1 -StdinBytes $StdinBytes
	$expected = Invoke-Native $Command $Exit $StdinBytes
	Assert-ProgramEqual $actual $expected "$Command"
	if ([File]::Exists("$index.lock") -or $time -ne [File]::GetLastWriteTimeUtc($index) -or
		![Linq.Enumerable]::SequenceEqual($bytes, [File]::ReadAllBytes($index))) {
		throw "Read changed the index for $Command"
	}
	Get-Stats
}

function Assert-Warm([string[]]$Command, [int]$Exit = 0) {
	$before = Read-PathQuery $Command $Exit
	if (!$before.running -or !$before.watching) { throw "No watch for $Command" }
	$after = Read-PathQuery $Command $Exit
	if (Test-ReadReset $before $after -DeferredDelete) {
		$before = $after
		$after = Read-PathQuery $Command $Exit
	}
	if (!$after.running -or !$after.watching -or $before.pid -ne $after.pid -or
		$after.hits -ne $before.hits + 1 -or $after.misses -ne $before.misses -or
		$after.gitCalls -ne $before.gitCalls -or $after.forwarded -ne $before.forwarded -or
		$after.fullScans -or $after.untrackedScans -or $after.statScans -or
		$after.indexWrites -or $after.observedAt) {
		$data = @($before, $after) | ConvertTo-Json -Compress
		throw "Expected a cached path query without a status or listing for $Command. $data"
	}
}

function Assert-Uncached([string[]]$Command, [int]$Exit = 0) {
	$before = Get-Stats
	$null = Read-PathQuery $Command $Exit
	$after = Read-PathQuery $Command $Exit
	if (!$after.running -or $after.pid -ne $before.pid -or $after.hits -ne $before.hits) {
		throw "Unexpected cached reply for $Command"
	}
}

# Require a reply to each line before closing stdin. A bulk reader would
# deadlock a caller waiting before sending the next path.
function Test-Interactive([string[]]$Command) {
	$start = [Diagnostics.ProcessStartInfo]::new($client)
	$start.WorkingDirectory = $repo
	$start.UseShellExecute = $false
	$start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
	foreach ($key in @($start.Environment.Keys)) {
		if ($key -match '^(FAST)?GIT_') { [void]$start.Environment.Remove($key) }
	}
	$start.Environment['HOME'] = $start.Environment['XDG_CONFIG_HOME'] = $sandbox
	$start.Environment['LOCALAPPDATA'] = $sandbox
	$start.Environment['GIT_CONFIG_GLOBAL'] = "$sandbox/empty.config"
	$start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
	$start.Environment['LC_ALL'] = 'C'
	foreach ($arg in $Command) { $start.ArgumentList.Add($arg) }
	$p = [Diagnostics.Process]::Start($start)
	try {
		$p.StandardInput.NewLine = "`n"
		foreach ($name in 'first.tmp', 'second.tmp') {
			$expected = Invoke-Native $Command -StdinBytes $utf8.GetBytes("$name`n")
			$p.StandardInput.WriteLine($name)
			$p.StandardInput.Flush()
			$line = $p.StandardOutput.ReadLineAsync()
			if (!$line.Wait(5000) -or "$($line.Result)`n" -cne $utf8.GetString($expected.Stdout)) {
				throw "Expected a streaming reply for $Command and $name"
			}
		}
		$p.StandardInput.Close()
		if (!$p.WaitForExit(5000) -or $p.ExitCode -ne 0 -or
			$p.StandardError.ReadToEnd() -or $p.StandardOutput.ReadToEnd()) {
			throw "Unexpected exit or trailing output for $Command"
		}
	} finally {
		if (!$p.HasExited) { $p.Kill($true) }
		$p.Dispose()
	}
}

$sandbox = New-TestSandbox
$repo = "$sandbox/query repo"
$index = "$repo/.git/index"
try {
	[void][Directory]::CreateDirectory("$repo/src")
	$null = Invoke-Native @('init', '-q', '-b', 'main')
	$null = Invoke-Native @('config', 'core.attributesFile', "$sandbox/global.attrs")
	$null = Invoke-Native @('config', 'core.excludesFile', "$sandbox/global.ignore")
	[File]::WriteAllText("$repo/.gitattributes", "*.txt tag=old -text`n")
	[File]::WriteAllText("$repo/.gitignore", "*.tmp`n")
	[File]::WriteAllText("$repo/src/一 file.txt", 'tracked')
	[File]::WriteAllText("$repo/tracked.tmp", 'tracked')
	$null = Invoke-Native @('add', '-f', '--', '.gitattributes', '.gitignore', 'src/一 file.txt', 'tracked.tmp')
	$null = Invoke-Native @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', 'commit', '-qm', 'base')

	# No daemon should start for interactive, malformed or unsupported calls.
	Test-Interactive @('check-ignore', '--stdin')
	Test-Interactive @('check-attr', '--cached', '--stdin', 'tag')
	$stdin = $utf8.GetBytes("src/一 file.txt`0ignored.tmp`0")
	$null = Read-PathQuery @('check-ignore', '--stdin', '-z', '-vn') 0 $stdin
	$null = Read-PathQuery @('check-attr', '--cached', '--stdin', '-z', 'tag') 0 $stdin
	$null = Read-PathQuery @('check-ignore', '--no-index', 'tracked.tmp')
	$null = Read-PathQuery @('check-ignore', '-z', 'ignored.tmp') 128
	$null = Read-PathQuery @('check-ignore', '-q', 'a', 'b') 128
	$null = Read-PathQuery @('check-attr', '--cached', '--') 129
	$null = Read-PathQuery @('check-attr', 'tag', '--', 'file.txt')
	$null = Read-PathQuery @('check-attr', '--cached', '--source=HEAD', 'tag', '--', 'file.txt')
	if ((Get-Stats).running) { throw 'Passthrough started a daemon' }

	$ignore = 'check-ignore', '--verbose', '--non-matching', '--', 'src/一 file.tmp', 'tracked.tmp', '--stdin'
	$attr = 'check-attr', '--cached', '-z', 'tag', 'external', 'builtin_objectmode', '--', 'src/一 file.txt', '--stdin'
	Assert-Warm $ignore
	Assert-Warm @('check-ignore', '-q', 'ignored.tmp')
	Assert-Warm @('check-ignore', '--quiet', 'tracked.tmp') 1
	Assert-Warm @('check-ignore', '-vn', '--', 'tracked.tmp') 1
	Assert-Warm @('check-ignore', '--', '--stdin') 1
	Assert-Warm $attr
	Assert-Warm @('check-attr', '--cached', '-az', '--', 'src/一 file.txt')
	Assert-Warm @('--no-optional-locks', 'check-attr', '--cached', 'tag', 'file.txt')

	# Same argv, new rule file or changed index. A worktree-only edit of
	# .gitattributes must not replace the staged attributes.
	[File]::WriteAllText("$repo/src/.gitignore", "!*.tmp`n")
	Assert-Warm $ignore
	$null = Invoke-Native @('rm', '-q', '--cached', '--', 'tracked.tmp')
	Assert-Warm @('check-ignore', '--quiet', 'tracked.tmp')
	[File]::WriteAllText("$repo/.gitattributes", "*.txt tag=new -text`n")
	Assert-Warm $attr
	$null = Invoke-Native @('add', '--', '.gitattributes')
	Assert-Warm $attr
	# A missing attribute blob silently changes the result to unspecified.
	# The index itself is identical across both object store transitions.
	$oid = $utf8.GetString((Invoke-Native @('rev-parse', ':.gitattributes')).Stdout).Trim()
	$object = "$repo/.git/objects/$($oid.Substring(0, 2))/$($oid.Substring(2))"
	[File]::Move($object, "$sandbox/object")
	try { Assert-Warm $attr }
	finally { [File]::Move("$sandbox/object", $object) }
	Assert-Warm $attr

	# Newly created external rules and same-size edits with restored mtimes.
	Assert-Warm @('check-ignore', '-v', 'a.x01') 1
	[File]::WriteAllText("$sandbox/global.ignore", "*.x01`n")
	[File]::WriteAllText("$sandbox/global.attrs", "*.txt external=one`n")
	Assert-Warm @('check-ignore', '-v', 'a.x01')
	Assert-Warm $attr
	$stamp = [File]::GetLastWriteTimeUtc("$sandbox/global.ignore")
	[File]::WriteAllText("$sandbox/global.ignore", "*.x02`n")
	[File]::SetLastWriteTimeUtc("$sandbox/global.ignore", $stamp)
	$stamp = [File]::GetLastWriteTimeUtc("$sandbox/global.attrs")
	[File]::WriteAllText("$sandbox/global.attrs", "*.txt external=two`n")
	[File]::SetLastWriteTimeUtc("$sandbox/global.attrs", $stamp)
	Assert-Warm @('check-ignore', '-v', 'a.x01') 1
	Assert-Warm $attr
	[File]::WriteAllText("$repo/.git/info/attributes", "*.txt tag=local`n")
	Assert-Warm $attr
	[File]::WriteAllText("$repo/.git/info/attributes", "*.txt bad+name`n")
	Assert-Uncached $attr
	[File]::Delete("$repo/.git/info/attributes")
	Assert-Warm $attr

	if ([DriveInfo]::new($repo).DriveFormat -in 'NTFS', 'ReFS') {
		$null = New-Item -ItemType HardLink -Path "$sandbox/alias" -Target "$sandbox/global.attrs"
		Assert-Uncached $attr
		[File]::Delete("$sandbox/alias")
		$null = New-Item -ItemType HardLink -Path "$sandbox/alias" -Target "$repo/.gitignore"
		Assert-Uncached $ignore
		[File]::Delete("$sandbox/alias")
	}
	[File]::WriteAllText("$repo/.git/objects/info/alternates", '')
	Assert-Uncached $attr
	Assert-Uncached $ignore
	[File]::Delete("$repo/.git/objects/info/alternates")
	foreach ($setting in @(@('attr.tree', 'HEAD'), @('remote.test.promisor', 'true'), @('filter.test.clean', 'cat'))) {
		$null = Invoke-Native (@('config') + $setting)
		Assert-Uncached $attr
		Assert-Uncached $ignore
		$null = Invoke-Native @('config', '--unset', $setting[0])
	}
	Assert-Warm $ignore
	$head = $utf8.GetString((Invoke-Native @('rev-parse', 'HEAD')).Stdout).Trim()
	$null = Invoke-Native @('update-index', '--add', '--cacheinfo', "160000,$head,sub")
	Assert-Uncached $ignore
	Assert-Uncached @('check-ignore', 'sub/file') 128
	Write-Host 'Path query stdin, exact replies, invalidation and passthrough passed.'
} finally {
	Remove-TestSandbox @($repo)
}
