#requires -Version 7.2
param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$git = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$sandbox = New-TestSandbox
$repo = "$sandbox/source with spaces"
$clone = "$sandbox/fresh clone"
$seed = "$sandbox/linked source"
$linked = "$sandbox/linked"
$bare = Join-Path $sandbox 'remote.git'
$isolated = @{
	PATH = "$Root\cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	LOCALAPPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
}
$native = $isolated + @{ FASTGIT_BYPASS = '1' }
$read = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
$disk = '-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false',
	'-c', 'core.fscache=false'

function Invoke-PortableGit([string[]]$Arguments, [string]$Directory = $repo) {
	$result = Invoke-Program $git $Arguments $Directory $isolated
	[Text.Encoding]::UTF8.GetString($result.Stdout)
}

function Assert-CloneStatus([string]$Expected) {
	$query = @('--no-optional-locks', 'status', '--porcelain=v1', '-z')
	$result = Invoke-Program $git $query $clone $isolated
	$actual = [Text.Encoding]::UTF8.GetString($result.Stdout)
	if ($actual -cne $Expected -or $result.Stderr.Length) {
		$errorText = [Text.Encoding]::UTF8.GetString($result.Stderr)
		throw "Expected [$Expected], got [$actual] $errorText"
	}
}

function Get-PortableStats([string]$Directory) {
	$query = @('fastgit', 'stats', '--full', '--json')
	$stats = Invoke-PortableGit $query $Directory | ConvertFrom-Json
	if (!$stats.running) { throw 'No daemon after status' }
	$relative = [IO.Path]::GetRelativePath($Root, $stats.git)
	if ([IO.Path]::IsPathRooted($relative) -or $relative -like '..\*') {
		throw "Unexpected daemon Git path: $($stats.git)"
	}
	$stats
}

function New-LfsFixture([string]$Tree, [string]$Index) {
	$sample = "$Tree/sample.bin"
	if ((Get-FileHash -LiteralPath $sample).Hash -cne $hash.Hash) {
		throw "Missing LFS content in $Tree"
	}
	$stamp = [DateTime]::UnixEpoch.AddYears(51)
	# Make every entry non-racy before touching only the LFS mtime.
	foreach ($path in [IO.Directory]::EnumerateFiles("$Tree/ordinary")) {
		[IO.File]::SetLastWriteTimeUtc($path, $stamp)
	}
	[IO.File]::SetLastWriteTimeUtc("$Tree/.gitattributes", $stamp)
	[IO.File]::SetLastWriteTimeUtc($sample, $stamp)
	$null = Invoke-Program $git @('update-index', '--refresh') $Tree $native
	[IO.File]::SetLastWriteTimeUtc($sample, $stamp.AddDays(1))
	$mtime = [IO.File]::GetLastWriteTimeUtc($Index)
	$digest = (Get-FileHash -LiteralPath $Index).Hash
	# The reference itself creates an LFS temp file.
	$expected = Invoke-Program $git ($disk + $read) $Tree $native
	if ($expected.Stdout.Length) { throw "Dirty LFS fixture in $Tree" }
	$null = Invoke-PortableGit @('fastgit', 'stop') $Tree
	[pscustomobject]@{
		Tree = $Tree
		Index = $Index
		Mtime = $mtime
		Digest = $digest
		Expected = $expected
	}
}

function Test-LfsRenewal([string]$Tree, [string]$Index, [string]$Common,
	[string]$Main) {
	$ntfs = $drive.DriveFormat -eq 'NTFS'
	$refs = $drive.DriveFormat -eq 'ReFS'
	$fixture = New-LfsFixture $Tree $Index
	$peer = $null
	if ($refs -and $Main) {
		# Finish both index refreshes before watching the shared .git.
		$null = Invoke-Program $git @('checkout-index', '--all') $Main $native
		$peer = New-LfsFixture $Main "$Common/index"
	}

	function Assert-LfsRead($State, $Actual) {
		Assert-ProgramEqual $Actual $State.Expected "LFS renewal in $($State.Tree)"
		$Index = $State.Index
		if ([IO.File]::GetLastWriteTimeUtc($Index) -ne $State.Mtime -or
			(Get-FileHash -LiteralPath $Index).Hash -cne $State.Digest) {
			throw "Read-only LFS status changed $Index"
		}
		if ((Get-FileHash -LiteralPath "$Common/lfs/objects/$prefix/$oid").Hash -cne $hash.Hash) {
			throw "LFS status changed the object in $($State.Tree)"
		}
	}

	function Read-LfsStatus($State, $Before) {
		$Tree = $State.Tree
		$actual = Invoke-Program $git $read $Tree $isolated
		Assert-LfsRead $State $actual
		$stats = Get-PortableStats $Tree
		$scans = 1
		if ($stats.overflows -or $stats.lastGap) {
			# NTFS can move an unlinked file under an inaccessible parent.
			# Only the cold read may have restarted once without USN.
			$gap = 'USN parent open failed: 5'
			if (!$ntfs -or $stats.overflows -ne 1 -or $stats.journal -or
				$stats.renewalBlocker -cne 'watch-only' -or $stats.lastGap -cne $gap -or
				$stats.lastInvalidation -cne "working tree changed during query: $gap") {
				throw "Unexpected LFS monitoring gap. $($stats | ConvertTo-Json -Compress)"
			}
			$scans++
		}
		$baselines = $scans
		$rescan = $refs -and !$stats.journal
		if ($rescan -and $Before) { $scans++ }
		if (!$stats.watching -or $stats.forwarded -or $stats.indexWrites -or
			$stats.incrementalScans -or $stats.scannedDirectories -lt 2 -or
			$stats.fullScans -ne $scans -or $stats.nativeScans -ne $scans -or
			$stats.baselineStarts -ne $baselines -or $stats.misses -ne $scans -or
			($rescan -and $stats.observedAt)) {
			throw "Expected $scans native LFS scans. $($stats | ConvertTo-Json -Compress)"
		}
		if ((!$Before -and $stats.hits) -or
			($Before -and ($stats.pid -ne $Before.pid -or
				$stats.hits -ne $Before.hits + [int](!$rescan) -or
				$stats.journal -ne $Before.journal -or
				$stats.overflows -ne $Before.overflows))) {
			throw "Unexpected LFS cache reuse. $($stats | ConvertTo-Json -Compress)"
		}
		$stats
	}

	$tmp = "$Common/lfs/tmp"
	function Read-LfsSnapshot([string]$Directory, [scriptblock]$Check) {
		$watch = [IO.FileSystemWatcher]::new($tmp)
		$id = [guid]::NewGuid().ToString()
		try {
			Register-ObjectEvent $watch Created -SourceIdentifier $id
			$watch.EnableRaisingEvents = $true
			$result = & $Check
			$created = Wait-Event -SourceIdentifier $id -Timeout 2
			if (!$created) { throw "No LFS content check in $Directory" }
			$name = $created.SourceEventArgs.Name
			if ($name -cnotmatch '^(0|[1-9][0-9]{0,9})$' -or
				[long]$name -gt [uint32]::MaxValue -or [IO.File]::Exists("$tmp/$name")) {
				throw "Expected a disposable decimal LFS file in $Directory. Got $name"
			}
			[pscustomobject]@{ Name = $name; Result = $result }
		} finally {
			$watch.Dispose()
			Unregister-Event -SourceIdentifier $id
			Remove-Event -SourceIdentifier $id -ErrorAction SilentlyContinue
		}
	}
	$snapshot = Read-LfsSnapshot $Tree { Read-LfsStatus $fixture }
	$cold = $snapshot.Result
	$hot = Read-LfsStatus $fixture $cold
	if ($hot.renewalBlocker -cne $cold.renewalBlocker -or
		$hot.renewalDetail -cne $cold.renewalDetail) {
		throw "LFS renewal eligibility changed on a cache hit in $Tree"
	}
	if (!$cold.journal) {
		if ($cold.renewalBlocker -cne 'watch-only') {
			throw 'Missing watch-only expiry'
		}
		Write-Host "LFS watch-only in $Tree. $($cold.lastGap ?? 'USN unavailable')."
		return
	}
	if ($ntfs -and $cold.renewalBlocker -ceq 'lfs' -and
		$cold.renewalDetail -cin 'temporary journal', 'temporary link',
			'temporary notifications', 'incomplete temporary file') {
		Write-Host "Unconfirmed LFS unlink on NTFS in $Tree. $($cold.renewalDetail)."
		return
	}
	if ($null -ne $cold.renewalBlocker) {
		throw "LFS renewal blocked in $Tree. $($cold | ConvertTo-Json -Compress)"
	}
	# Let both daemons see a stock clean. The linked worktree must
	# also accept the main daemon's clean in the same batch.
	if ($refs) {
		if ($peer) {
			$mainCold = (Read-LfsSnapshot $Main { Read-LfsStatus $peer }).Result
			if ($mainCold.pid -eq $hot.pid -or !$mainCold.journal -or
				$null -ne $mainCold.renewalBlocker) {
				throw "Expected an independent, renewable main snapshot. $($mainCold | ConvertTo-Json -Compress)"
			}
		}
		$plain = Read-LfsSnapshot $Tree { Invoke-Program $git ($disk + $read) $Tree $native }
		Assert-LfsRead $fixture $plain.Result
		# An unrelated link on the same volume cannot change the
		# verified temporary file. Keep both names until cleanup.
		$other = "$sandbox/$($plain.Name)-$([IO.Path]::GetFileName($Tree))"
		[IO.File]::WriteAllText($other, 'unrelated')
		$null = New-Item -ItemType HardLink -Path "$other-link" -Target $other
		$hot = Read-LfsStatus $fixture $hot
		if ($null -ne $hot.renewalBlocker) {
			throw "External LFS clean blocked renewal in $Tree. $($hot | ConvertTo-Json -Compress)"
		}
		if ($peer) {
			$mainHot = Read-LfsStatus $peer $mainCold
			if ($null -ne $mainHot.renewalBlocker) {
				throw "Stock LFS clean blocked renewal in $Main. $($mainHot | ConvertTo-Json -Compress)"
			}
			$null = Invoke-PortableGit @('fastgit', 'stop') $Main
			Write-Host 'Shared LFS clean passed in both worktrees.'
		}

		# Replay a real decimal name without deleting it. Leave this
		# file until sandbox cleanup so a delayed unlink cannot enter
		# the independent baseline for the legacy marker below.
		$path = "$tmp/$($snapshot.Name)"
		$stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
		try {
			$stream.Write($bytes, 0, $bytes.Length)
		} finally {
			$stream.Dispose()
		}
		$after = Read-LfsStatus $fixture $hot
		if ($after.renewalBlocker -cne 'lfs' -or
			$after.renewalDetail -cne 'incomplete temporary file') {
			throw "Unexpected retained LFS file result in $Tree. $($after | ConvertTo-Json -Compress)"
		}
		$null = Invoke-PortableGit @('fastgit', 'stop') $Tree
		$snapshot = Read-LfsSnapshot $Tree { Read-LfsStatus $fixture }
		$hot = Read-LfsStatus $fixture $snapshot.Result
		if (!$hot.journal -or $null -ne $snapshot.Result.renewalBlocker -or
			$null -ne $hot.renewalBlocker) {
			throw "Expected a renewable snapshot in $Tree. $($hot | ConvertTo-Json -Compress)"
		}
	}
	# Replay a legacy marker only on an eligible baseline. On NTFS,
	# defer deletion so its own move cannot obscure the replay result.
	$name = "fastgit-$([guid]::NewGuid().ToString('N'))-$($snapshot.Name)"
	try {
		[IO.File]::WriteAllBytes("$tmp/$name", $bytes)
		if (!$ntfs) { [IO.File]::Delete("$tmp/$name") }
		$after = Read-LfsStatus $fixture $hot
	} finally {
		if ($ntfs) { [IO.File]::Delete("$tmp/$name") }
	}
	if ($after.renewalBlocker -cne 'lfs' -or $after.renewalDetail -cne 'temporary name') {
		throw "Unexpected legacy LFS marker result in $Tree. $($after | ConvertTo-Json -Compress)"
	}
	Write-Host "LFS renewal and name replay passed in $Tree."
}

$passed = $false
try {
	[void][IO.Directory]::CreateDirectory($repo)
	$trace = "$sandbox/lfs-version.jsonl"
	$traced = $isolated + @{ GIT_TRACE2_EVENT = $trace }
	$result = Invoke-Program $git @('lfs', 'version') $repo $traced
	$events = Get-Content -LiteralPath $trace | ConvertFrom-Json
	$starts = @($events | Where-Object event -eq start)
	if ($starts.Count -ne 1 -or $starts[0].argv.Count -ne 3 -or
		$starts[0].argv[1] -cne 'lfs' -or $starts[0].argv[2] -cne 'version') {
		throw "Expected only the outer Git process for lfs version. $($starts | ConvertTo-Json -Compress)"
	}
	$version = [Text.Encoding]::UTF8.GetString($result.Stdout).Trim()
	$tag = (& "$PSScriptRoot/../scripts/Get-PackageNames.ps1").Tag
	if (!$version.StartsWith("git-lfs/3.8.1 (FastGit/$tag; ")) {
		throw "Unexpected Git LFS version: $version"
	}
	$child = @($events | Where-Object event -eq child_exit)
	if ($result.Stderr.Length -or $child.Count -ne 1 -or $child[0].code) {
		throw 'Expected one successful LFS version child and no diagnostics'
	}
	$log = "$sandbox/FastGit/Logs/lfs-version.json"
	# Allow for clock granularity near the 500 ms boundary.
	if ($child[0].t_rel -lt 0.45 -and [IO.File]::Exists($log)) {
		throw 'A fast LFS version query produced a slow event'
	}
	foreach ($arg in 'version', '--version', '-v') {
		$direct = Invoke-Program "$Root/ucrt64/bin/git-lfs.exe" @($arg) $repo $isolated
		Assert-ProgramEqual $direct $result "direct git-lfs $arg"
	}

	$probe = '-NoProfile', '-File', "$PSScriptRoot/../scripts/Measure-LfsVersion.ps1",
		'-Git', $git, '-ThresholdMs'
	$quiet = Invoke-Program "$PSHOME/pwsh.exe" ($probe + '60000') $repo $isolated
	if ($quiet.Stdout.Length -or $quiet.Stderr.Length) { throw 'Unexpected fast probe output' }
	$sample = Invoke-Program "$PSHOME/pwsh.exe" ($probe + '0') $repo $isolated
	$row = [Text.Encoding]::UTF8.GetString($sample.Stdout) | ConvertFrom-Json -AsHashtable
	$sum = ($row.parts.Values | Measure-Object -Sum).Sum
	if ($sample.Stderr.Length -or $row.exitCode -or $row.elapsedMs -le 0 -or
		!$row.parts.Contains('outsideTraceMs') -or !$row.parts.Contains('gitSetupMs') -or
		!$row.parts.Contains('gitOtherMs') -or
		!($row.parts.Contains('lfsChildMs') -or $row.parts.Contains('lfsLaunchAndExitMs')) -or
		[Math]::Abs($row.elapsedMs - $sum) -gt 0.001) {
		throw 'Missing or overlapping LFS version timings'
	}
	$null = Invoke-PortableGit @('init', '-q', '-b', 'main')
	$null = Invoke-PortableGit @('config', 'user.name', 'FastGit Test')
	$null = Invoke-PortableGit @('config', 'user.email', 'a@test.invalid')
	$null = Invoke-PortableGit @('lfs', 'install', '--local')
	$null = Invoke-PortableGit @('lfs', 'track', '*.bin')

	$bytes = [byte[]]::new(65537)
	[Random]::new(73).NextBytes($bytes)
	$bytes[0] = 0
	[IO.File]::WriteAllBytes("$repo/sample.bin", $bytes)
	$hash = Get-FileHash -LiteralPath "$repo/sample.bin" -Algorithm SHA256
	$oid = $hash.Hash.ToLowerInvariant()
	$prefix = "$($oid.Substring(0, 2))/$($oid.Substring(2, 2))"
	$null = Invoke-PortableGit @('add', '.gitattributes', 'sample.bin')
	$null = Invoke-PortableGit @('commit', '-qm', 'Track LFS data')
	$pointer = "version https://git-lfs.github.com/spec/v1`n" +
		"oid sha256:$oid`nsize $($bytes.Length)`n"
	$blob = Invoke-PortableGit @('cat-file', 'blob', 'HEAD:sample.bin')
	if ($blob -cne $pointer) { throw 'Incorrect committed LFS pointer' }

	# Exercise the pre-push hook and the standalone file transfer adapter.
	$remote = [uri]::new($bare).AbsoluteUri
	$null = Invoke-PortableGit @('init', '--bare', '-b', 'main', $bare)
	$null = Invoke-PortableGit @('remote', 'add', 'origin', $remote)
	$null = Invoke-PortableGit @('push', '-q', 'origin', 'main')
	$argsClone = @('clone', '-q', '--no-checkout', $remote, $clone)
	$null = Invoke-PortableGit $argsClone $sandbox
	$null = Invoke-PortableGit @('lfs', 'install', '--local') $clone
	$null = Invoke-PortableGit @('checkout', '-q', '-f', 'main') $clone
	$file = "$clone/sample.bin"
	if ((Get-FileHash -LiteralPath $file).Hash -cne $hash.Hash) {
		throw 'LFS smudge did not restore the original bytes'
	}
	$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($repo))
	if ($drive.DriveFormat -eq 'ReFS') {
		Add-Type -Path "$PSScriptRoot/LfsCowBlocks.cs"
		$cluster = [FastGit.Tests.LfsCowBlocks]::ClusterSize($repo)
		$path = "lfs/objects/$prefix/$oid"
		$from = "$repo/.git/$path"
		# Local push, fetch, then a delayed checkout after download.
		foreach ($to in "$bare/$path", "$clone/.git/$path", $file) {
			$shared = [FastGit.Tests.LfsCowBlocks]::SharedBytes(
				$from, $to, $cluster)
			if ($shared -ne 64KB) {
				throw "Shared $shared of 65536 bytes at $to"
			}
			$from = $to
		}
	}

	Assert-CloneStatus ''
	$first = Get-PortableStats $clone
	if ($drive.DriveFormat -eq 'ReFS' -and !$first.journal) {
		Assert-CloneStatus ''
		$second = Get-PortableStats $clone
		if (!$second.watching -or $second.journal -or $second.pid -ne $first.pid -or
			$first.observedAt -or $second.observedAt -or $second.hits -ne $first.hits -or
			$second.misses -ne $first.misses + 1 -or $second.fullScans -ne $first.fullScans + 1 -or
			$second.forwarded -or $second.overflows) {
			throw 'Expected a fresh clone status on ReFS without USN'
		}
	} else {
		$null = Get-HotReadStats {
			Assert-CloneStatus ''
			Get-PortableStats $clone
		}
	}
	[IO.File]::AppendAllText($file, 'changed')
	Assert-CloneStatus " M sample.bin`0"
	$null = Invoke-PortableGit @('checkout', '--', 'sample.bin') $clone
	Assert-CloneStatus ''
	if ((Get-FileHash -LiteralPath $file).Hash -cne $hash.Hash) {
		throw 'Checkout did not restore the original bytes'
	}

	# Cross the native tree scan threshold with one existing LFS object.
	$null = Invoke-PortableGit @('config', 'core.trustctime', 'false')
	[void][IO.Directory]::CreateDirectory("$repo/ordinary")
	for ($i = 0; $i -lt 4097; ++$i) {
		[IO.File]::WriteAllText("$repo/ordinary/$i", 'base')
	}
	$null = Invoke-PortableGit @('add', '--', 'ordinary')
	$null = Invoke-PortableGit @('commit', '-qm', 'Exercise native status')
	# A delayed close of the first test's replayed marker must not
	# invalidate the second test's shared Git directory.
	[void][IO.Directory]::CreateDirectory($seed)
	Copy-Item -LiteralPath "$repo/.git" -Destination "$seed/.git" -Recurse -Force
	$null = Invoke-PortableGit @('worktree', 'add', '-q', '--detach', $linked) $seed
	Test-LfsRenewal $repo "$repo/.git/index" "$repo/.git"
	Test-LfsRenewal $linked "$seed/.git/worktrees/linked/index" "$seed/.git" $seed
	if ([IO.FileInfo]::new("$sandbox/empty.config").Length) {
		throw 'Local LFS installation changed the global config'
	}
	$passed = $true
} finally {
	# Use the same isolated PATH for shutdown as for status.
	$stopError = $null
	foreach ($dir in $clone, $repo, $linked, $seed) {
		if (!(Test-Path -LiteralPath "$dir/.git")) { continue }
		try {
			$null = Invoke-PortableGit @('fastgit', 'stop') $dir
			$stats = Invoke-PortableGit @('fastgit', 'stats', '--json') $dir | ConvertFrom-Json
			if ($stats.running) { throw "Daemon still running in $dir" }
		} catch {
			$stopError = $_
			Write-Warning "Failed to stop daemon in $dir. $_"
		}
	}
	Remove-TestSandbox @()
	if ($passed -and $stopError) { throw $stopError }
}
Write-Host "Portable LFS passed. $version"
