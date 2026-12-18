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
$bundled = [Path]::GetFileName($client) -eq 'git.exe'
if ($bundled) {
	$root = Split-Path (Split-Path $client)
	$Exe = "$root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
	if (!$Git) { $Git = $client }
}
if (!$Git) { $Git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source }
$Git = (Get-Item -LiteralPath $Git).FullName
$utf8 = [Text.Encoding]::UTF8

function Invoke-Native([string[]]$Command, [int]$Exit = 0, [byte[]]$StdinBytes = @(),
	[hashtable]$Environment = @{}) {
	Invoke-Program $Git $Command -Environment ($Environment + @{ FASTGIT_BYPASS = '1' }) `
		-ExpectedExit $Exit -StdinBytes $StdinBytes
}

function Assert-PathQuery([string[]]$Command, [int]$Exit = 0, [byte[]]$StdinBytes = @(),
	[hashtable]$Environment = @{}) {
	$bytes = [File]::ReadAllBytes($index)
	$time = [File]::GetLastWriteTimeUtc($index)
	$expected = Invoke-Native $Command $Exit $StdinBytes $Environment
	# The interactive probes cover untraced calls. Inspect each remaining
	# invocation in place instead of issuing it again to collect a trace.
	[File]::WriteAllText($trace, '')
	$tracing = @{ GIT_TRACE2_EVENT = $trace; GIT_TRACE2_EVENT_NESTING = '8' }
	$actual = Invoke-Program $client $Command -ExpectedExit -1 -StdinBytes $StdinBytes `
		-Environment ($Environment + $tracing)
	Assert-ProgramEqual $actual $expected "$Command"
	if ([File]::Exists("$index.lock") -or $time -ne [File]::GetLastWriteTimeUtc($index) -or
		![Linq.Enumerable]::SequenceEqual($bytes, [File]::ReadAllBytes($index))) {
		throw "Read changed the index for $Command"
	}
	$events = Get-Content -LiteralPath $trace | ConvertFrom-Json
	$names = @($events | Where-Object event -eq cmd_name)
	$starts = @($events | Where-Object event -eq start)
	$name = if ($Command[0] -eq '--no-optional-locks') { $Command[1] } else { $Command[0] }
	if ($names.Count -ne 1 -or $names[0].name -cne $name -or $starts.Count -ne 1 -or
		$starts[0].argv.Count -ne $Command.Count + 1 -or
		![Linq.Enumerable]::SequenceEqual([string[]]$starts[0].argv[1..$Command.Count], $Command)) {
		throw "Expected one native Git invocation for $Command"
	}
	if ($Exit -le 1 -and $Command -notcontains '--no-index' -and
		!($events | Where-Object { $_.event -eq 'data' -and $_.key -eq 'read/cache_nr' })) {
		throw "Git skipped reading the index for $Command"
	}
	if ($events | Where-Object { $_.event -eq 'data' -and $_.category -eq 'fastgit' }) {
		throw "Unexpected FastGit cache access for $Command"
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
$trace = "$sandbox/path-query.jsonl".Replace('\', '/')
$savedPath = $env:PATH
try {
	if (!$bundled) { $env:PATH = "$(Split-Path $Git);$savedPath" }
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

	# Interactive reads must finish each line without starting a service.
	Test-Interactive @('check-ignore', '--stdin')
	Test-Interactive @('check-attr', '--cached', '--stdin', 'tag')
	if ((Get-Stats).running) { throw 'Interactive reads started a daemon' }
	$stdin = $utf8.GetBytes("src/一 file.txt`0ignored.tmp`0")
	Assert-PathQuery @('check-ignore', '--stdin', '-z', '-vn') 0 $stdin
	Assert-PathQuery @('check-attr', '--cached', '--stdin', '-z', 'tag') 0 $stdin
	Assert-PathQuery @('check-ignore', '--no-index', 'tracked.tmp')
	Assert-PathQuery @('check-ignore', '-z', 'ignored.tmp') 128
	Assert-PathQuery @('check-ignore', '-q', 'a', 'b') 128
	Assert-PathQuery @('check-attr', '--cached', '--') 129
	Assert-PathQuery @('check-attr', 'tag', '--', 'file.txt')
	Assert-PathQuery @('check-attr', '--cached', '--source=HEAD', 'tag', '--', 'file.txt')

	$ignore = 'check-ignore', '--verbose', '--non-matching', '--', 'src/一 file.tmp', 'tracked.tmp', '--stdin'
	$attr = 'check-attr', '--cached', '-z', 'tag', 'external', 'builtin_objectmode', '--', 'src/一 file.txt', '--stdin'
	Assert-PathQuery $ignore
	Assert-PathQuery @('check-ignore', '-q', 'ignored.tmp')
	Assert-PathQuery @('check-ignore', '--quiet', 'tracked.tmp') 1
	Assert-PathQuery @('check-ignore', '-vn', '--', 'tracked.tmp') 1
	Assert-PathQuery @('check-ignore', '--', '--stdin') 1
	Assert-PathQuery $attr
	Assert-PathQuery @('check-attr', '--cached', '-az', '--', 'src/一 file.txt')
	Assert-PathQuery @('--no-optional-locks', 'check-attr', '--cached', 'tag', 'file.txt')

	# Same argv, new rule file or changed index. A worktree-only edit of
	# .gitattributes must not replace the staged attributes.
	[File]::WriteAllText("$repo/src/.gitignore", "!*.tmp`n")
	Assert-PathQuery $ignore
	$null = Invoke-Native @('rm', '-q', '--cached', '--', 'tracked.tmp')
	Assert-PathQuery @('check-ignore', '--quiet', 'tracked.tmp')
	[File]::WriteAllText("$repo/.gitattributes", "*.txt tag=new -text`n")
	Assert-PathQuery $attr
	$worktree = 'check-attr', 'tag', '--', 'file.txt'
	Assert-PathQuery $worktree
	Assert-PathQuery $worktree -Environment @{ GIT_ATTR_SOURCE = 'HEAD' }
	Assert-PathQuery $worktree
	$null = Invoke-Native @('add', '--', '.gitattributes')
	Assert-PathQuery $attr
	# A missing attribute blob silently changes the result to unspecified.
	# The index itself is identical across both object store transitions.
	$oid = $utf8.GetString((Invoke-Native @('rev-parse', ':.gitattributes')).Stdout).Trim()
	$object = "$repo/.git/objects/$($oid.Substring(0, 2))/$($oid.Substring(2))"
	[File]::Move($object, "$sandbox/object")
	try { Assert-PathQuery $attr }
	finally { [File]::Move("$sandbox/object", $object) }
	Assert-PathQuery $attr

	# Newly created external rules and same-size edits with restored mtimes.
	Assert-PathQuery @('check-ignore', '-v', 'a.x01') 1
	[File]::WriteAllText("$sandbox/global.ignore", "*.x01`n")
	[File]::WriteAllText("$sandbox/global.attrs", "*.txt external=one`n")
	Assert-PathQuery @('check-ignore', '-v', 'a.x01')
	Assert-PathQuery $attr
	$stamp = [File]::GetLastWriteTimeUtc("$sandbox/global.ignore")
	[File]::WriteAllText("$sandbox/global.ignore", "*.x02`n")
	[File]::SetLastWriteTimeUtc("$sandbox/global.ignore", $stamp)
	$stamp = [File]::GetLastWriteTimeUtc("$sandbox/global.attrs")
	[File]::WriteAllText("$sandbox/global.attrs", "*.txt external=two`n")
	[File]::SetLastWriteTimeUtc("$sandbox/global.attrs", $stamp)
	$external = 'check-ignore', '-v', 'a.x01'
	Assert-PathQuery $external 1
	[File]::WriteAllText("$sandbox/override", "*.x01`n")
	Assert-PathQuery $external -Environment @{
		GIT_CONFIG_COUNT = '1'; GIT_CONFIG_KEY_0 = 'core.excludesFile'
		GIT_CONFIG_VALUE_0 = "$sandbox/override"
	}
	Assert-PathQuery $external 1
	Assert-PathQuery $attr
	[File]::WriteAllText("$repo/.git/info/attributes", "*.txt tag=local`n")
	Assert-PathQuery $attr
	[File]::WriteAllText("$repo/.git/info/attributes", "*.txt bad+name`n")
	Assert-PathQuery $attr
	[File]::Delete("$repo/.git/info/attributes")
	Assert-PathQuery $attr

	if ([DriveInfo]::new($repo).DriveFormat -in 'NTFS', 'ReFS') {
		$null = New-Item -ItemType HardLink -Path "$sandbox/alias" -Target "$sandbox/global.attrs"
		Assert-PathQuery $attr
		[File]::WriteAllText("$sandbox/alias", "*.txt external=via-link`n")
		Assert-PathQuery $attr
		[File]::Delete("$sandbox/alias")
		$null = New-Item -ItemType HardLink -Path "$sandbox/alias" -Target "$repo/.gitignore"
		Assert-PathQuery $ignore
		[File]::WriteAllText("$sandbox/alias", "*.log`n")
		Assert-PathQuery @('check-ignore', '-q', 'ignored.tmp') 1
		[File]::WriteAllText("$sandbox/alias", "*.tmp`n")
		Assert-PathQuery @('check-ignore', '-q', 'ignored.tmp')
		[File]::Delete("$sandbox/alias")
	}
	[File]::WriteAllText("$repo/.git/objects/info/alternates", '')
	Assert-PathQuery $attr
	Assert-PathQuery $ignore
	[File]::Delete("$repo/.git/objects/info/alternates")
	foreach ($setting in @(@('attr.tree', 'HEAD'), @('remote.test.promisor', 'true'), @('filter.test.clean', 'cat'))) {
		$null = Invoke-Native (@('config') + $setting)
		Assert-PathQuery $attr
		Assert-PathQuery $ignore
		$null = Invoke-Native @('config', '--unset', $setting[0])
	}
	Assert-PathQuery $ignore
	$head = $utf8.GetString((Invoke-Native @('rev-parse', 'HEAD')).Stdout).Trim()
	$null = Invoke-Native @('update-index', '--add', '--cacheinfo', "160000,$head,sub")
	Assert-PathQuery $ignore
	Assert-PathQuery @('check-ignore', 'sub/file') 128
	if ((Get-Stats).running) { throw 'Path queries started a daemon' }
	Write-Host 'Native path queries, streaming stdin, rule changes and index safety passed.'
} finally {
	try { Remove-TestSandbox @($repo) }
	finally { $env:PATH = $savedPath }
}
