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

function Test-LfsRenewal([string]$Tree, [string]$Index, [string]$Common) {
	$native = $isolated + @{ FASTGIT_BYPASS = '1' }
	$ntfs = $drive.DriveFormat -eq 'NTFS'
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
	$read = '--no-optional-locks', 'status', '--porcelain=v2', '-z', '-uall'
	$disk = '-c', 'core.fsmonitor=false', '-c', 'core.untrackedCache=false',
		'-c', 'core.fscache=false'
	# The reference itself creates an unmarked LFS temp file.
	$expected = Invoke-Program $git ($disk + $read) $Tree $native
	if ($expected.Stdout.Length) { throw "Dirty LFS fixture in $Tree" }
	$null = Invoke-PortableGit @('fastgit', 'stop') $Tree

	function Read-LfsStatus($Before) {
		$actual = Invoke-Program $git $read $Tree $isolated
		Assert-ProgramEqual $actual $expected "LFS renewal in $Tree"
		if ([IO.File]::GetLastWriteTimeUtc($Index) -ne $mtime -or
			(Get-FileHash -LiteralPath $Index).Hash -cne $digest) {
			throw "Read-only LFS status changed $Index"
		}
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
		if (!$stats.watching -or $stats.forwarded -or $stats.indexWrites -or
			$stats.incrementalScans -or $stats.scannedDirectories -lt 2 -or
			$stats.fullScans -ne $scans -or $stats.nativeScans -ne $scans -or
			$stats.baselineStarts -ne $scans -or $stats.misses -ne $scans) {
			throw "Expected $scans native LFS scans. $($stats | ConvertTo-Json -Compress)"
		}
		if ((!$Before -and $stats.hits) -or
			($Before -and ($stats.pid -ne $Before.pid -or
				$stats.hits -ne $Before.hits + 1 -or
				$stats.journal -ne $Before.journal -or
				$stats.overflows -ne $Before.overflows))) {
			throw "Unexpected LFS cache reuse. $($stats | ConvertTo-Json -Compress)"
		}
		$stats
	}

	$tmp = "$Common/lfs/tmp"
	function Read-LfsSnapshot([scriptblock]$Check) {
		$watch = [IO.FileSystemWatcher]::new($tmp)
		$id = [guid]::NewGuid().ToString()
		try {
			Register-ObjectEvent $watch Created -SourceIdentifier $id
			$watch.EnableRaisingEvents = $true
			$result = & $Check
			$created = Wait-Event -SourceIdentifier $id -Timeout 2
			if (!$created) { throw "No LFS content check in $Tree" }
			[pscustomobject]@{ Name = $created.SourceEventArgs.Name; Result = $result }
		} finally {
			$watch.Dispose()
			Unregister-Event -SourceIdentifier $id
			Remove-Event -SourceIdentifier $id -ErrorAction SilentlyContinue
		}
	}
	$marked = Read-LfsSnapshot { Read-LfsStatus }
	$cold = $marked.Result
	$name = $marked.Name
	$hot = Read-LfsStatus $cold
	if ($hot.renewalBlocker -cne $cold.renewalBlocker) {
		throw "LFS renewal eligibility changed on a cache hit in $Tree"
	}
	if (!$cold.journal) {
		if ($cold.renewalBlocker -cne 'watch-only') {
			throw 'Missing watch-only expiry'
		}
		Write-Host "LFS watch-only in $Tree. $($cold.lastGap ?? 'USN unavailable')."
		return
	}
	if ($name -cnotmatch '^fastgit-[0-9a-f]{32}-[0-9]+$' -or
		[IO.File]::Exists("$tmp/$name")) {
		throw "Expected a disposable LFS snapshot marker in $Tree"
	}
	if ($ntfs -and $cold.renewalBlocker -ceq 'lfs') {
		Write-Host "LFS renewal blocked on NTFS in $Tree. Unconfirmed unlink."
		return
	}
	if ($null -ne $cold.renewalBlocker) {
		throw "LFS renewal blocked in $Tree. $($cold | ConvertTo-Json -Compress)"
	}
	# Interleave an ordinary, unmarked clean filter with daemon cache
	# hits. NTFS can move the file to an inaccessible parent on unlink.
	if ($drive.DriveFormat -eq 'ReFS') {
		$plain = Read-LfsSnapshot { Invoke-Program $git ($disk + $read) $Tree $native }
		Assert-ProgramEqual $plain.Result $expected "Unmarked LFS status in $Tree"
		if ($plain.Name -cnotmatch '^[0-9]+$' -or [IO.File]::Exists("$tmp/$($plain.Name)")) {
			throw "Expected a disposable unmarked LFS snapshot in $Tree"
		}
		# An unrelated link on the same volume cannot change the
		# verified temporary file. Keep both names until cleanup.
		$other = "$sandbox/$($plain.Name)-$([IO.Path]::GetFileName($Tree))"
		[IO.File]::WriteAllText($other, 'unrelated')
		$null = New-Item -ItemType HardLink -Path "$other-link" -Target $other
		$hot = Read-LfsStatus $hot
		if ((Get-FileHash -LiteralPath "$Common/lfs/objects/$prefix/$oid").Hash -cne $hash.Hash) {
			throw "Unmarked LFS status changed the object in $Tree"
		}
		if ($null -ne $hot.renewalBlocker) {
			throw "Unmarked LFS status blocked renewal in $Tree. $($hot.renewalBlocker)"
		}
	}
	# Replay the expired name only on an eligible baseline. On NTFS,
	# defer deletion so its own move cannot obscure the replay result.
	try {
		[IO.File]::WriteAllBytes("$tmp/$name", $bytes)
		if (!$ntfs) { [IO.File]::Delete("$tmp/$name") }
		$after = Read-LfsStatus $hot
	} finally {
		if ($ntfs) { [IO.File]::Delete("$tmp/$name") }
	}
	if ($after.renewalBlocker -cne 'lfs') {
		throw "External LFS write failed to block renewal in $Tree"
	}
	Write-Host "LFS renewal and expired name replay passed in $Tree."
}

try {
	[void][IO.Directory]::CreateDirectory($repo)
	$version = (Invoke-PortableGit @('lfs', 'version')).Trim()
	$tag = (& "$PSScriptRoot/../scripts/Get-PackageNames.ps1").Tag
	if (!$version.StartsWith("git-lfs/3.8.1 (FastGit/$tag; ")) {
		throw "Unexpected Git LFS version: $version"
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
		$prefix = "$($oid.Substring(0, 2))/$($oid.Substring(2, 2))"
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

	$null = Get-HotReadStats {
		Assert-CloneStatus ''
		Get-PortableStats $clone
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
	Test-LfsRenewal $linked "$seed/.git/worktrees/linked/index" "$seed/.git"
	if ([IO.FileInfo]::new("$sandbox/empty.config").Length) {
		throw 'Local LFS installation changed the global config'
	}
	Write-Host "Portable LFS passed. $version"
} finally {
	# Use the same isolated PATH for shutdown as for status.
	foreach ($dir in $clone, $repo, $linked, $seed) {
		if (!(Test-Path -LiteralPath "$dir/.git")) { continue }
		try {
			$null = Invoke-PortableGit @('fastgit', 'stop') $dir
		} catch {
			Write-Warning "Failed to stop daemon in $dir. $_"
		}
	}
	Remove-TestSandbox @()
}
