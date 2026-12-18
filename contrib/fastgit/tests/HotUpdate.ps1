#requires -Version 7.2
using namespace System.Diagnostics
using namespace System.IO
using namespace System.IO.Compression

param(
	[Parameter(Mandatory)][string]$Dist,
	[string[]]$PreviousZip,
	[string]$Payload = "$PSScriptRoot/../../../artifacts/managed/update/payload.zip"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Dist = (Get-Item -LiteralPath $Dist).FullName
$Payload = (Get-Item -LiteralPath $Payload).FullName
$names = & "$PSScriptRoot/../scripts/Get-PackageNames.ps1"
$tag = $names.Tag
$update = Join-Path $Dist $names.Update
$portable = Join-Path $Dist $names.Portable
$sums = [File]::ReadAllLines("$Dist/$($names.Checksums)")
foreach ($file in $update, $portable) {
	$name = [Path]::GetFileName($file)
	$hash = (Get-FileHash -LiteralPath $file).Hash
	if ($sums -notcontains "$hash  $name") { throw "Invalid checksum for $name" }
}
if (!$PreviousZip) {
	$PreviousZip = @('')
} else {
	foreach ($archive in $PreviousZip) {
		if (![Path]::IsPathFullyQualified($archive)) {
			throw 'Use an absolute path to a trusted previous FastGit Portable ZIP.'
		}
		if (![File]::Exists($archive)) { throw "Missing previous FastGit ZIP: $archive" }
	}
}
$digest = (Get-FileHash -LiteralPath $Payload).Hash
$utf8 = [Text.Encoding]::UTF8
$links = @{
	'ucrt64/bin/git-upload-archive.exe' = 'ucrt64/bin/git.exe'
	'ucrt64/bin/git-upload-pack.exe' = 'ucrt64/bin/git.exe'
	'ucrt64/bin/git-receive-pack.exe' = 'ucrt64/bin/git.exe'
	'ucrt64/libexec/git-core/fastgit-client.dll' = 'ucrt64/bin/fastgit-client.dll'
}

function Invoke-Probe([string]$Action, [string]$Version, [string]$Failure) {
	$options = $Action, $Payload, $digest, $tag, $Version
	$code = $Failure ? 1 : 0
	$result = Invoke-Program $probe $options $sandbox $isolated -ExpectedExit $code
	if ($Failure) {
		$errorText = $utf8.GetString($result.Stderr)
		if ($errorText -notmatch $Failure) {
			throw "Unexpected failure for $Action. $errorText"
		}
	}
}

function New-Installation([string]$PreviousZip) {
	# Start with the shipping binaries. Model the Inno layout and hard
	# links without running an installer or reading the machine registry.
	[ZipFile]::ExtractToDirectory(($PreviousZip ? $PreviousZip : $portable), $root)
	foreach ($action in '--check', '--apply', '--recover', '--cleanup') {
		Invoke-Probe $action 'none' 'registration|registered'
	}
	Assert-Clean
	[File]::Copy($git, "$root/bin/git.exe", $true)
	[File]::Move("$root/README.portable", "$root/usr/share/fastgit/README.md")
	[File]::Delete("$root/ucrt64/libexec/git-core/dlls-copied.exe")
	foreach ($name in $links.Keys) {
		[File]::Delete("$root/$name")
		$null = New-Item -ItemType HardLink -Path "$root/$name" -Target "$root/$($links[$name])"
	}
	[File]::WriteAllText($custom, 'keep me')
	$zip = [ZipFile]::OpenRead($Payload)
	try {
		# Portable has no release notes. Give the old version its own
		# non-empty file and verify the actual new notes after the swap.
		if ($PreviousZip) {
			[File]::WriteAllText("$root/ReleaseNotes.html", '<p>Old release</p>')
		} else {
			$entry = $zip.GetEntry('ReleaseNotes.html')
			[ZipFileExtensions]::ExtractToFile($entry, "$root/ReleaseNotes.html")
		}
		$hashes = @{}
		foreach ($entry in $zip.Entries) {
			$stream = $entry.Open()
			try { $hashes[$entry.FullName] = (Get-FileHash -InputStream $stream).Hash }
			finally { $stream.Dispose() }
		}
	} finally { $zip.Dispose() }
	foreach ($name in $links.Keys) { $hashes[$name] = $hashes[$links[$name]] }
	$hashes['ucrt64/libexec/git-core/git.exe'] = $hashes['ucrt64/bin/git.exe']
	$hashes['cmd/git.exe'] = $hashes['bin/git.exe'] = (Get-FileHash -LiteralPath $git).Hash
	$hashes
}

function Assert-Installation($Hashes) {
	foreach ($name in $Hashes.Keys) {
		if ((Get-FileHash -LiteralPath "$root/$name").Hash -cne $Hashes[$name]) {
			throw "Wrong installed bytes at $name"
		}
	}
	if ([File]::ReadAllText($custom) -cne 'keep me') { throw 'Changed unrelated file' }
	if ([File]::Exists("$state/pending")) { throw 'Unexpected pending update' }
}

function Assert-Clean {
	if ([Directory]::Exists($state) -and [Directory]::GetFiles($state).Length) {
		throw "Update files still present in $state"
	}
}

function Test-Current {
	# A no-op must succeed without replacing the fingerprint.
	$hold = [File]::Open($build, 'Open', 'Read', 'ReadWrite')
	try { Invoke-Probe '--apply' $tag } finally { $hold.Dispose() }
	Invoke-Probe '--recover' $tag
	Invoke-Probe '--cleanup' $tag
	Assert-Clean
	foreach ($path in $build, "$root/usr/share/fastgit/README.md") {
		$old = [File]::ReadAllBytes($path)
		try {
			[File]::AppendAllText($path, 'local changes')
			$changed = (Get-FileHash -LiteralPath $path).Hash
			Invoke-Probe '--check' $tag 'differ|do not match'
			Invoke-Probe '--apply' $tag 'differ|do not match'
			if ((Get-FileHash -LiteralPath $path).Hash -ne $changed) {
				throw 'Refused update changed a local modification'
			}
		} finally { [File]::WriteAllBytes($path, $old) }
	}
	# The same bytes at an independent alias would otherwise stay stale.
	$alias = "$root/ucrt64/bin/git-upload-pack.exe"
	[File]::Delete($alias)
	[File]::Copy($direct, $alias)
	Invoke-Probe '--apply' $tag 'hard link'
	[File]::Delete($alias)
	$null = New-Item -ItemType HardLink -Path $alias -Target $direct
	Invoke-Probe '--check' $tag
	Assert-Installation $current
	Assert-Clean
	Write-Host "Verified registration, integrity and same-version handling for FastGit $tag."
}

function Invoke-GitText([string[]]$Arguments) {
	$result = Invoke-Program $git $Arguments $repo $isolated
	$utf8.GetString($result.Stdout).Trim()
}

function Get-BuildStats([string]$Version) {
	# Older clients already return every field and reject --full.
	$options = 'fastgit', 'stats', '--json'
	$hasFull = [version]$Version -ge [version]'0.5.8'
	if ($hasFull) { $options += '--full' }
	$stats = (Invoke-GitText $options) | ConvertFrom-Json
	if (!$stats.running -or $stats.root -ne $repo -or $stats.git -ne $git -or
		($hasFull -and ($stats.clientVersion -cne $Version -or $stats.daemonVersion -cne $Version))) {
		throw "Expected FastGit $Version after status in $root. $stats"
	}
	$stats
}

function Get-StatusStats([string]$Version = $tag) {
	$actual = Invoke-Program $git $query $repo $isolated
	Assert-ProgramEqual $actual $expected 'status around hot update'
	Get-BuildStats $Version
}

function Assert-StoppedStats($Stats) {
	if ($Stats.running -or $Stats.clientVersion -cne $tag -or
		$null -ne $Stats.daemonVersion -or $Stats.PSObject.Properties['pid']) {
		throw "A v3 client returned data from an incompatible daemon. $Stats"
	}
}

function Assert-UnchangedStats($Prior, $Stats) {
	if (!$Stats.running -or $Stats.pid -ne $Prior.pid -or $Stats.root -ne $repo -or
		$Stats.hits -ne $Prior.hits -or $Stats.misses -ne $Prior.misses) {
		throw "The previous daemon or its counters changed. $Stats"
	}
	# A v2 daemon is inspected only with its own restored client.
	$counters = if ($legacy) { 'fullScans', 'forwarded' }
		else { 'trackedHits', 'directoryHits', 'indexHits', 'generation' }
	foreach ($key in $counters) {
		if ($Stats.$key -ne $Prior.$key) { throw "Changed $key for daemon $($Prior.pid)" }
	}
}

function Assert-PreviousStats($Prior, [string]$Version) {
	$text = Invoke-GitText @('fastgit', 'stats')
	$summary = (Invoke-GitText @('fastgit', 'stats', '--json')) | ConvertFrom-Json
	$full = (Invoke-GitText @('fastgit', 'stats', '--full', '--json')) | ConvertFrom-Json
	if ($legacy) {
		# Passive v3 requests never start a service or send v2 commands.
		if ($text -cne "FastGit $tag   daemon stopped") { throw "Unexpected passive stats. $text" }
		Assert-StoppedStats $summary
		Assert-StoppedStats $full
		return
	}
	# A compatible client can still describe the old private image.
	if ($text -notmatch '^FastGit\s+(\S+)\s+daemon\s+(\S+)\s+\(PID\s+(\d+)\)' -or
		$Matches[1] -cne $tag -or $Matches[2] -cne $Version -or [int]$Matches[3] -ne $Prior.pid) {
		throw "Expected client $tag and daemon $Version (PID $($Prior.pid)). $text"
	}
	foreach ($stats in $summary, $full) {
		if (!$stats.running -or $stats.pid -ne $Prior.pid -or $stats.root -ne $repo -or
			$stats.clientVersion -cne $tag -or $stats.daemonVersion -cne $Version -or
			$stats.hits -ne $Prior.hits -or $stats.misses -ne $Prior.misses) {
			throw "Expected unchanged daemon $Version (PID $($Prior.pid)) before status. $stats"
		}
	}
	Assert-UnchangedStats $Prior $full
	# --full preserves the old service's own fields plus both versions.
	$fields = $Prior.PSObject.Properties.Name + @('clientVersion', 'daemonVersion') | Sort-Object -Unique
	$diff = Compare-Object $fields $full.PSObject.Properties.Name -CaseSensitive
	if ($diff) { throw "Unexpected field changes for daemon $Version. $($diff.InputObject -join ', ')" }
	if ($summary.PSObject.Properties['git'] -or $full.git -ne $git) {
		throw 'Expected only full stats to include the Git path'
	}
}

function New-TestStart([string]$Program) {
	$start = [ProcessStartInfo]::new($Program)
	$start.UseShellExecute = $false
	$start.RedirectStandardInput = $start.RedirectStandardOutput = $true
	$start.RedirectStandardError = $true
	$start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
	$start.Environment.Clear()
	foreach ($entry in $isolated.GetEnumerator()) {
		$start.Environment[$entry.Key] = $entry.Value
	}
	$start
}

function Start-Reader([string]$Command) {
	$start = New-TestStart $direct
	$start.WorkingDirectory = $repo
	$start.Arguments = $Command
	$p = [Process]::Start($start)
	$readers.Add($p)
	$p.StandardInput.NewLine = [char]10
	$p
}

function Assert-Readers {
	if ($batch.HasExited -or $apply.HasExited) { throw 'A live Git command exited' }
	$batch.StandardInput.WriteLine($oid)
	foreach ($line in "$oid blob 6", 'before') {
		$task = $batch.StandardOutput.ReadLineAsync()
		if ($task.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() -cne $line) {
			throw 'Old cat-file returned incorrect data'
		}
	}
}

function Complete-Readers {
	Assert-Readers
	$patch = 'diff --git a/probe b/probe', 'new file mode 100644',
		'--- /dev/null', '+++ b/probe', '@@ -0,0 +1 @@', '+probe', ''
	$apply.StandardInput.Write($patch -join [char]10)
	foreach ($p in $readers) {
		$p.StandardInput.Close()
		if (!$p.WaitForExit(10000) -or $p.ExitCode -or $p.StandardError.ReadToEnd()) {
			throw "Bad exit from original Git process $($p.Id)"
		}
	}
	if ($batch.StandardOutput.ReadToEnd() -or
		$apply.StandardOutput.ReadToEnd().TrimEnd() -cne ('1', '0', 'probe' -join [char]9)) {
		throw 'Unexpected output from the original Git processes'
	}
}

function Get-PassiveStats {
	# Do not forward through the installed Git while its client is pending.
	$result = Invoke-Program $manager @('self', 'stats', '--full', '--json') $repo $native
	$utf8.GetString($result.Stdout) | ConvertFrom-Json
}

function Get-StopEvent([Process]$Daemon) {
	# Match the installer's scoped control event without opening either pipe.
	$bytes = [Text.Encoding]::Unicode.GetBytes($root.ToUpperInvariant())
	$id = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
	$name = "Global\FastGit.stop.$id.$($Daemon.Id)"
	$signal = $null
	$timer = [Stopwatch]::StartNew()
	while (![Threading.EventWaitHandle]::TryOpenExisting($name, [ref]$signal)) {
		if ($Daemon.WaitForExit(10) -or $timer.ElapsedMilliseconds -gt 5000) {
			throw "Missing installation stop event for daemon $($Daemon.Id)"
		}
	}
	$signal
}

function Test-LateDaemon([switch]$Stop, [switch]$WhileRunning) {
	if ($WhileRunning) {
		$active = Get-PassiveStats
		if (!$active.running) { throw 'Expected an active v3 cache' }
	} else {
		$null = Invoke-GitText @('fastgit', 'stop')
	}
	# ServiceImage copied the previous executable before the upgrade,
	# but the process first reads the installation fingerprint after it.
	$start = New-TestStart $oldImage
	$start.WorkingDirectory = [Environment]::SystemDirectory
	foreach ($arg in 'self', '__serve', $repo, $root) { $start.ArgumentList.Add($arg) }
	$late = [Process]::Start($start)
	try {
		if ($WhileRunning) {
			if (!$late.WaitForExit(10000) -or $late.ExitCode) {
				throw 'The active cache did not retire a late v2 daemon'
			}
			$fresh = Get-PassiveStats
			if (!$fresh.running -or $fresh.pid -ne $active.pid -or
				$fresh.hits -ne $active.hits -or $fresh.misses -ne $active.misses) {
				throw 'Background retirement disturbed the active cache'
			}
			return
		}
		$signal = Get-StopEvent $late
		try {
			$ready = Get-PassiveStats
			if ($late.HasExited -or $signal.WaitOne(0)) { throw 'Passive stats retired the late daemon' }
		} finally { $signal.Dispose() }
		if ($legacy) {
			Assert-StoppedStats $ready
		} elseif (!$ready.running -or $ready.pid -ne $late.Id -or $ready.clientVersion -cne $tag -or
			$ready.daemonVersion -cne $old) {
			throw "Unexpected daemon before first status. $ready"
		}
		if ($Stop) {
			$null = Invoke-GitText @('fastgit', 'stop')
			if (!$late.WaitForExit(5000) -or $late.ExitCode -or (Get-PassiveStats).running) {
				throw 'Explicit stop did not retire the previous daemon'
			}
			return
		}
		$fresh = Get-StatusStats
		if ($fresh.pid -eq $late.Id -or !$fresh.watching -or
			!$late.WaitForExit(10000) -or $late.ExitCode) {
			throw 'First status did not replace the late daemon'
		}
		Write-Host "First status replaced late daemon $($late.Id) with $($fresh.pid)."
	} finally {
		if (!$late.HasExited) {
			$signal = Get-StopEvent $late
			try { [void]$signal.Set() } finally { $signal.Dispose() }
			if (!$late.WaitForExit(5000)) { throw 'Late test daemon did not stop' }
		}
		$late.Dispose()
	}
}

function Test-Live {
	[void][Directory]::CreateDirectory($repo)
	$oldImage = Join-Path $sandbox 'old-daemon.exe'
	[File]::Copy($manager, $oldImage)
	$old = (Invoke-GitText @('fastgit', 'version')) -replace '^FastGit ', ''
	if ([version]$old -ge [version]$tag) { throw "Expected an older release, found $old" }
	$before = @{}
	foreach ($name in $current.Keys) {
		$before[$name] = (Get-FileHash -LiteralPath "$root/$name").Hash
	}
	Invoke-Probe '--check' $old
	Assert-Installation $before

	$native = $isolated + @{ FASTGIT_BYPASS = '1' }
	$null = Invoke-Program $git @('init', '-q', '-b', 'main') $repo $native
	[File]::WriteAllText("$repo/tracked.txt", 'before')
	[File]::WriteAllText("$repo/clean.txt", 'clean')
	[File]::SetLastWriteTimeUtc("$repo/clean.txt", [DateTime]::UnixEpoch.AddYears(50))
	$null = Invoke-Program $git @('add', 'tracked.txt', 'clean.txt') $repo $native
	$commit = '-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm', 'base'
	$null = Invoke-Program $git $commit $repo $native
	[File]::WriteAllText("$repo/tracked.txt", 'after')
	$oid = Invoke-GitText @('rev-parse', 'HEAD:tracked.txt')
	$query = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
	$expected = Invoke-Program $git $query $repo $native
	$readers = [Collections.Generic.List[Process]]::new()
	$daemon = $null
	$stopEvent = $null
	try {
		$prior = Get-StatusStats $old
		if (!$prior.watching) { throw 'Expected the old daemon to monitor this worktree' }
		$legacy = !$prior.PSObject.Properties['directoryHits']
		$daemon = Get-Process -Id $prior.pid
		$stopEvent = Get-StopEvent $daemon
		$batch = Start-Reader 'cat-file --batch'
		# cat-file skips the client. apply --numstat loads it and then
		# waits for a patch without writing to the worktree or index.
		$apply = Start-Reader 'apply --numstat -'
		Assert-Readers
		$timer = [Stopwatch]::StartNew()
		do {
			$apply.Refresh()
			if ($apply.Modules | Where-Object FileName -eq $client) { break }
			if ($apply.WaitForExit(10) -or $timer.ElapsedMilliseconds -gt 5000) {
				throw 'git apply did not load the test client'
			}
		} while ($true)
		if ($batch.Path -ne $direct -or $apply.Path -ne $direct) {
			throw 'Expected the actual Git processes in the test installation'
		}

		# A denied final rename must leave the old release usable.
		$hold = [File]::Open($build, 'Open', 'Read', 'ReadWrite')
		try { Invoke-Probe '--apply' $old 'fastgit-daemon\.build' }
		finally { $hold.Dispose() }
		Assert-Installation $before
		Assert-Readers
		Invoke-Probe '--cleanup' $old
		Assert-Clean

		Invoke-Probe '--interrupt' $old
		if (![File]::Exists("$state/pending") -or
			(Get-FileHash -LiteralPath $direct).Hash -ne $current['ucrt64/bin/git.exe'] -or
			(Get-FileHash -LiteralPath $build).Hash -ne $before[$fingerprint]) {
			throw 'Expected a partial update before the final fingerprint'
		}
		$index = "$repo/.git/index"
		$checksum = (Get-FileHash -LiteralPath $index).Hash
		$modified = [File]::GetLastWriteTimeUtc($index)
		$pending = Invoke-Program $git $query $repo $isolated
		$disk = Invoke-Program $git $query $repo $native
		Assert-ProgramEqual $pending $disk 'status with an interrupted update'
		$after = Get-PassiveStats
		if ($legacy) { Assert-StoppedStats $after }
		else { Assert-UnchangedStats $prior $after }
		if ((Get-FileHash -LiteralPath $index).Hash -ne $checksum -or
			[File]::GetLastWriteTimeUtc($index) -ne $modified -or
			$daemon.HasExited -or $stopEvent.WaitOne(0)) {
			throw 'Pending status touched the index or the previous daemon'
		}
		Invoke-Probe '--check' $old 'recover'
		Invoke-Probe '--cleanup' $old 'recover'
		Invoke-Probe '--recover' $old
		Assert-Installation $before
		Assert-Clean
		Assert-UnchangedStats $prior (Get-BuildStats $old)
		Assert-Readers
		if ($daemon.HasExited) { throw 'Old daemon exited before the update' }

		# An ordinary retry must also recover before planning the upgrade.
		Invoke-Probe '--interrupt' $old
		Invoke-Probe '--apply' $old
		Assert-Installation $current
		Assert-Readers
		if ((Invoke-GitText @('--version')) -cne "git version $($names.GitVersion) (FastGit $tag)" -or
			(Invoke-GitText @('fastgit', 'version')) -cne "FastGit $tag") {
			throw 'New process did not find the new Git and client'
		}
		Assert-PreviousStats $prior $old
		if ($daemon.HasExited -or $stopEvent.WaitOne(0)) { throw 'Passive stats retired the previous daemon' }
		$next = Get-HotReadStats { Get-StatusStats }
		if ($next.pid -eq $prior.pid -or !$next.watching -or !$daemon.WaitForExit(10000)) {
			throw 'The previous daemon did not retire'
		}
		if (($legacy -and !$stopEvent.WaitOne(0)) -or $next.directoryHits -lt 1 -or
			$next.indexEntries -ne 2 -or
			($next.journal -and ($next.cleanEntries -ne 1 -or $next.trackedHits -lt 1))) {
			throw 'Expected graceful retirement and a fresh native cache after upgrade'
		}
		$null = Invoke-Program $git @('add', 'tracked.txt') $repo $isolated
		if ((Invoke-GitText @('show', ':tracked.txt')) -cne 'after') {
			throw 'Staging failed after hot update'
		}
		$expected = Invoke-Program $git $query $repo $native
		$null = Get-StatusStats

		Invoke-Probe '--cleanup' $tag
		$files = [Directory]::GetFiles($state, '*.old')
		if (!$files.Length) { throw 'Expected backups for the live commands' }
		$held = (Get-FileHash -LiteralPath $files).Hash
		foreach ($name in 'ucrt64/bin/git.exe', 'ucrt64/bin/fastgit-client.dll') {
			if ($held -notcontains $before[$name]) { throw "Lost a live backup for $name" }
		}
		Complete-Readers
		Invoke-Probe '--cleanup' $tag
		Assert-Clean
		Test-LateDaemon
		if ($legacy) {
			Test-LateDaemon -WhileRunning
			Test-LateDaemon -Stop
		}
		Write-Host "Live update $old -> $tag passed. Daemon $($prior.pid) -> $($next.pid)."
	} finally {
		foreach ($p in $readers) {
			if (!$p.HasExited) {
				$p.StandardInput.Close()
				[void]$p.WaitForExit(5000)
			}
			$p.Dispose()
		}
		if ($stopEvent) {
			if (!$daemon.HasExited) {
				[void]$stopEvent.Set()
				[void]$daemon.WaitForExit(5000)
			}
			$stopEvent.Dispose()
		}
		if ($daemon) { $daemon.Dispose() }
		if (![File]::Exists("$state/pending")) {
			$null = Invoke-Program $manager @('self', 'stop') $repo $isolated
		}
	}
}

function New-UpdateEnvironment {
	@{
		SystemRoot = $env:SystemRoot
		PATH = "$root\cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
		USERPROFILE = $sandbox
		APPDATA = $sandbox
		LOCALAPPDATA = $sandbox
		HOME = $sandbox
		TEMP = $sandbox
		TMP = $sandbox
		GIT_CONFIG_GLOBAL = "$sandbox/empty.config"
		GIT_CONFIG_NOSYSTEM = '1'
		GIT_TERMINAL_PROMPT = '0'
		BASH_ENV = ''
	}
}

function Test-HotUpdateArchive([string]$PreviousZip, [switch]$CheckSameVersion) {
	$sandbox = New-TestSandbox
	try {
		$root = Join-Path $sandbox 'Git under test'
		$repo = Join-Path $sandbox 'worktree'
		$state = Join-Path $root '.fastgit-update'
		$git = Join-Path $root 'cmd\git.exe'
		$direct = Join-Path $root 'ucrt64\bin\git.exe'
		$client = Join-Path $root 'ucrt64\bin\fastgit-client.dll'
		$fingerprint = 'ucrt64/libexec/fastgit/fastgit-daemon.build'
		$build = Join-Path $root $fingerprint
		$manager = [Path]::ChangeExtension($build, 'exe')
		$custom = Join-Path $root 'user-notes.txt'
		$isolated = New-UpdateEnvironment
		$current = New-Installation $PreviousZip
		if ($PreviousZip) { Test-Live }
		Assert-Installation $current
		Invoke-Probe '--check' $tag
		# Retry and tamper checks depend only on the resulting version.
		if ($CheckSameVersion) { Test-Current }
	} finally {
		Remove-TestSandbox @()
	}
}

# Share only the probe build. Each archive gets a fresh installation,
# working tree, home and registration, including during recovery.
$sandbox = New-TestSandbox
$root = Join-Path $sandbox 'Git under test'
$probe = Join-Path $sandbox 'probe\FastGit.Update.Probe.exe'
try {
	$isolated = New-UpdateEnvironment
	# This is the only invocation of the production updater. --verify
	# checks its embedded bytes without looking for a local installation.
	$result = Invoke-Program $update @('--verify') $sandbox $isolated
	$lines = $utf8.GetString($result.Stdout).TrimEnd() -split '\r?\n'
	if ($lines.Count -ne 2 -or $lines[0] -cne "FastGit Update $tag" -or
		$lines[1] -cne "Payload SHA256: $digest") {
		throw 'Expected the payload from this exact update executable'
	}
	# Exercise the same NativeAOT interop and journal serialization as
	# the shipping updater while keeping registry operations in memory.
	Push-Location -LiteralPath "$PSScriptRoot/.."
	try {
		& dotnet publish tests/HotUpdateProbe/HotUpdateProbe.csproj -c Release @(
			'-r', 'win-x64', '-p:PublishAot=true', '-p:InvariantGlobalization=true',
			'--artifacts-path', "$sandbox/build", '--output', "$sandbox/probe", '--nologo', '-v:q'
		)
		if ($LASTEXITCODE) { throw "HotUpdateProbe build failed ($LASTEXITCODE)" }
	} finally { Pop-Location }
	for ($i = 0; $i -lt $PreviousZip.Count; $i++) {
		$archive = $PreviousZip[$i]
		if ($archive) { Write-Host "Testing live update from $archive" }
		Test-HotUpdateArchive $archive -CheckSameVersion:($i -eq 0)
	}
} finally {
	Remove-TestSandbox @()
}
