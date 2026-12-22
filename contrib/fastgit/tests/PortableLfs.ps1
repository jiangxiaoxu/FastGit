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
	$query = @('--no-optional-locks', 'status', '--porcelain=v1', '-z', '-uall')
	$result = Invoke-Program $git $query $clone $isolated
	$actual = [Text.Encoding]::UTF8.GetString($result.Stdout)
	if ($actual -cne $Expected -or $result.Stderr.Length) {
		$errorText = [Text.Encoding]::UTF8.GetString($result.Stderr)
		throw "Expected [$Expected], got [$actual] $errorText"
	}
}

function Test-ExplicitLfsPull {
	$skip = $isolated + @{ GIT_LFS_SKIP_SMUDGE = '1' }
	$object = "$clone/.git/$path"
	$stage = 'ls-files', '--stage', '-z'
	$before = Invoke-Program $git $stage $clone $isolated
	[IO.File]::Delete($file)
	[IO.File]::Move($object, "$sandbox/held-clone-object")
	$null = Invoke-Program $git @('checkout', '--', 'sample.bin') $clone (
		$skip + @{ FASTGIT_LFS_COW = '0' })
	if ([IO.File]::Exists($object) -or [IO.File]::ReadAllText($file) -cne $pointer) {
		throw 'Disabled CoW did not honor skip-smudge'
	}
	# Checkout is local only. An excluded pull must not download either.
	$miss = Invoke-Program $git @('lfs', 'checkout') $clone $skip
	if ([Text.Encoding]::UTF8.GetString($miss.Stderr) -cnotmatch
		'Skipped checkout for "sample\.bin", content not local') {
		throw 'Missing diagnostic for unavailable local LFS object'
	}
	$null = Invoke-Program $git @('lfs', 'pull', '--exclude=sample.bin', 'origin') $clone $skip
	if ([IO.File]::Exists($object) -or [IO.File]::ReadAllText($file) -cne $pointer) {
		throw 'Local checkout or excluded pull unexpectedly fetched sample.bin'
	}
	$pull = Invoke-Program $git @('lfs', 'pull', 'origin') $clone ($skip + @{ GIT_TRACE = '1' })
	$after = Invoke-Program $git $stage $clone $isolated
	Assert-ProgramEqual $after $before 'LFS pull index'
	$debug = Invoke-PortableGit @('ls-files', '--debug', '--', 'sample.bin') $clone
	if ($debug -cnotmatch "size: $($bytes.Length)\tflags:") {
		throw 'LFS pull left the pointer size in the index'
	}
	if ((Get-FileHash -LiteralPath $object).Hash -cne $hash.Hash -or
		(Get-FileHash -LiteralPath $file).Hash -cne $hash.Hash) {
		throw 'Explicit LFS pull did not download and expand sample.bin'
	}
	if ($drive.DriveFormat -eq 'ReFS') {
		if ([Text.Encoding]::UTF8.GetString($pull.Stderr) -cnotmatch
			'fastgit-lfs: checkout local=1 fallback=0 flushes=0\b') {
			throw 'Expected local expansion of the fetched LFS object'
		}
		if ([FastGit.Tests.LfsCowBlocks]::SharedBytes($object, $file, $cluster) -ne 64KB) {
			throw 'Explicit LFS pull did not share the complete data clusters'
		}
	}
}

function Test-SparseLfs {
	# The first path for the shared OID sorts outside the selection.
	[void][IO.Directory]::CreateDirectory("$clone/away")
	[void][IO.Directory]::CreateDirectory("$clone/inside")
	[IO.File]::Copy($file, "$clone/away/shared.bin")
	[IO.File]::WriteAllText("$clone/away/unique.bin", 'outside only')
	[IO.File]::Copy($file, "$clone/inside/edit.bin")
	$id = (Get-FileHash -LiteralPath "$clone/away/unique.bin").Hash.ToLowerInvariant()
	$unique = "lfs/objects/$($id.Substring(0, 2))/$($id.Substring(2, 2))/$id"
	$null = Invoke-PortableGit @('add', '--', 'away', 'inside') $clone
	$commit = '-c', 'user.name=Test', '-c', 'user.email=a@test.invalid', 'commit', '-qm', 'Sparse LFS'
	$null = Invoke-PortableGit $commit $clone
	$null = Invoke-PortableGit @('push', '-q', 'origin', 'main') $clone
	if ((Get-FileHash -LiteralPath "$bare/$unique").Hash -ine $id) {
		throw 'Missing excluded object in file remote'
	}

	$stage = 'ls-files', '-t', '--stage'
	function Assert-SparseLfs([string]$Command) {
		if ([IO.File]::Exists("$clone/away/shared.bin") -or
			[IO.File]::Exists("$clone/away/unique.bin") -or
			[IO.File]::ReadAllText("$clone/inside/edit.bin") -cne 'local edit' -or
			(Get-FileHash -LiteralPath $file).Hash -cne $hash.Hash -or
			(Get-FileHash -LiteralPath "$clone/.git/$path").Hash -cne $hash.Hash -or
			(Invoke-PortableGit $stage $clone) -cne $before) {
			throw "Sparse LFS $Command changed the selection, index or working data"
		}
	}

	$sparse = 'sparse-checkout', 'set', '--no-cone', '--no-sparse-index',
		'/.gitattributes', '/sample.bin', '/inside/'
	$null = Invoke-PortableGit $sparse $clone
	$before = Invoke-PortableGit $stage $clone
	if ($before -cnotmatch '(?m)^S .*\taway/shared\.bin$' -or
		$before -cnotmatch '(?m)^S .*\taway/unique\.bin$' -or
		[IO.File]::Exists("$clone/away/shared.bin") -or
		[IO.File]::Exists("$clone/away/unique.bin")) {
		throw "Unexpected sparse LFS baseline: $before"
	}
	[IO.File]::WriteAllText("$clone/inside/edit.bin", 'local edit')
	[IO.File]::WriteAllText($file, $pointer)
	[IO.File]::Delete("$clone/.git/$path")
	[IO.File]::Delete("$clone/.git/$unique")
	$null = Invoke-PortableGit @('lfs', 'pull') $clone
	if ([IO.File]::Exists("$clone/.git/$unique")) {
		throw 'Sparse LFS pull downloaded an excluded object'
	}
	Assert-SparseLfs 'pull'

	$null = Invoke-PortableGit @('sparse-checkout', 'set', '--cone', '--no-sparse-index', 'inside') $clone
	$null = Invoke-PortableGit @('lfs', 'pull', '--include=away/**') $clone
	if ([IO.File]::Exists("$clone/.git/$unique")) {
		throw 'Explicit LFS include overrode skip-worktree'
	}
	Assert-SparseLfs 'pull --include'

	# Prefetch is independent of checkout scope. Both objects are now local.
	$null = Invoke-PortableGit @('lfs', 'fetch', '--all', 'origin') $clone
	$null = Invoke-PortableGit @('lfs', 'checkout', 'away/unique.bin') $clone
	Assert-SparseLfs 'checkout path'
	$null = Invoke-PortableGit @('sparse-checkout', 'reapply', '--sparse-index') $clone
	$entries = Invoke-PortableGit @('ls-files', '--sparse', '-t') $clone
	if ($entries -cnotmatch '(?m)^S away/$' -or
		(Get-FileHash -LiteralPath "$clone/.git/$unique").Hash -ine $id) {
		throw "Expected a collapsed directory with prefetched media: $entries"
	}
	[IO.File]::WriteAllText($file, $pointer)
	$null = Invoke-PortableGit @('lfs', 'checkout') $clone
	Assert-SparseLfs 'checkout'
}

function Get-PortableStats([string]$Directory, [switch]$Wait) {
	$stats = Get-Stats $Directory $git -Environment $isolated -Wait:$Wait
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
	[IO.File]::SetLastWriteTimeUtc("$Tree/ordinary/base", $stamp)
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

function Test-LfsStatus {
	$common = "$repo/.git"
	$tmp = "$common/lfs/tmp"
	# Prepare both indexes before watching their shared object store.
	$main = New-LfsFixture $repo "$common/index"
	$other = New-LfsFixture $linked "$common/worktrees/linked/index"

	function Read-LfsClean($State, $Before, [switch]$Bypass, [switch]$Changed) {
		$tree = $State.Tree
		$id = [guid]::NewGuid().ToString()
		$trace = "$sandbox/status-$id.jsonl"
		$watch = [IO.FileSystemWatcher]::new($tmp)
		try {
			Register-ObjectEvent $watch Created -SourceIdentifier $id
			$watch.EnableRaisingEvents = $true
			$actual = if ($Bypass) {
				Invoke-Program $git ($disk + $read) $tree $native
			} else {
				Invoke-Program $git $read $tree ($isolated + @{ GIT_TRACE2_EVENT = $trace })
			}
			$created = Wait-Event -SourceIdentifier $id -Timeout 2
			if (!$created) { throw "No LFS content check in $tree" }
			$name = $created.SourceEventArgs.Name
			if ($name -cnotmatch '^(0|[1-9][0-9]{0,9})$' -or
				[long]$name -gt [uint32]::MaxValue -or [IO.File]::Exists("$tmp/$name")) {
				throw "Expected a disposable decimal LFS file in $tree. Got $name"
			}
		} finally {
			$watch.Dispose()
			Unregister-Event -SourceIdentifier $id
			Remove-Event -SourceIdentifier $id -ErrorAction SilentlyContinue
		}
		Assert-ProgramEqual $actual $State.Expected "LFS status in $tree"
		if ([IO.File]::GetLastWriteTimeUtc($State.Index) -ne $State.Mtime -or
			(Get-FileHash -LiteralPath $State.Index).Hash -cne $State.Digest) {
			throw "Read-only LFS status changed $($State.Index)"
		}
		if ((Get-FileHash -LiteralPath "$common/lfs/objects/$prefix/$oid").Hash -cne $hash.Hash) {
			throw "LFS status changed the object in $tree"
		}
		if ($Bypass) { return $name }

		# The touched LFS file must go through Git on every read, including
		# a hit for the other entries. Its stat never matches the disk index.
		$events = Get-Content -LiteralPath $trace | ConvertFrom-Json
		$prints = @($events | Where-Object {
			$_.event -eq 'region_enter' -and $_.category -eq 'status' -and $_.label -eq 'print'
		})
		$checked = Get-FastGitTraceValue $trace 'tracked/checked'
		$hits = Get-FastGitTraceValue $trace 'tracked/hits'
		$direct = 1 + [int]$Changed.IsPresent
		$rebuild = (Get-FastGitTraceValue $trace 'rebuild_bypass') -eq 1
		$stats = Get-PortableStats $tree -Wait:$rebuild
		if ($prints.Count -ne 1 -or (!$stats.journal -and
				($null -ne $checked -or $null -ne $hits -or $stats.cleanEntries)) -or
			($stats.journal -and !$rebuild -and
				($null -eq $hits -or $checked -lt $direct -or $checked + $hits -ne 3))) {
			throw "Unexpected LFS status in $tree. Checked $checked, reused $hits"
		}

		if ($rebuild) {
			Assert-RebuildTrace $trace
			if (!$stats.rebuildsCompleted -or $stats.rebuildsFailed -or
				($stats.journal -and $stats.cleanEntries -ne 3 - $direct) -or
				($Before -and ($stats.overflows -le $Before.overflows -or
					$stats.rebuildsCompleted -ne $Before.rebuildsCompleted + 1))) {
				throw "Unexpected LFS rebuild in $tree. $stats"
			}
		}
		if (!$stats.watching -or $stats.indexEntries -ne 3 -or
			($Before -and $Before.pid -ne $stats.pid) -or
			$stats.baselineStarts -ne 1 + $stats.overflows -or
			($stats.overflows -and ($drive.DriveFormat -ne 'NTFS' -or $stats.overflows -gt 2 -or
				$stats.lastGap -cne 'USN parent open failed: 5' -or
				$stats.lastInvalidation -cne $stats.lastGap))) {
			throw "Unexpected LFS monitoring state. $($stats | ConvertTo-Json -Compress)"
		}
		if (!$stats.journal -and $drive.DriveFormat -eq 'ReFS') {
			if ($hits -or $stats.cleanEntries -or $stats.directoryViews) {
				throw 'ReFS without a journal reused worktree data'
			}
		} elseif ($Before -and $stats.overflows -eq $Before.overflows) {
			# An NTFS unlink can force a fresh watch between the tracked
			# and directory requests. The next preload must refill it.
			$clean = 3 - $direct
			$reuse = if ($Before.overflows -and !$Before.cleanEntries) { 0 } else { $clean }
			if ($stats.baselineStarts -ne $Before.baselineStarts -or
				(!$Changed -and $stats.directoryHits -le $Before.directoryHits) -or
				($stats.journal -and ($stats.cleanEntries -ne $clean -or $hits -ne $reuse -or
					($reuse -and $stats.trackedHits -le $Before.trackedHits)))) {
				throw "Missing data reuse in $tree. $($stats | ConvertTo-Json -Compress)"
			}
		}
		$stats
	}

	$first = Read-LfsClean $main
	$second = Read-LfsClean $other
	if ($first.pid -eq $second.pid) { throw 'Linked worktrees shared a daemon' }
	$name = Read-LfsClean $main -Bypass
	if ($drive.DriveFormat -eq 'ReFS') {
		$unrelated = "$sandbox/$name"
		[IO.File]::WriteAllText($unrelated, 'unrelated')
		$null = New-Item -ItemType HardLink -Path "$unrelated-link" -Target $unrelated
	}
	$first = Read-LfsClean $main $first
	$second = Read-LfsClean $other $second

	# A retained decimal name or a legacy marker in the shared LFS store
	# must neither mask a worktree edit nor leak it to the other checkout.
	$legacy = "fastgit-$([guid]::NewGuid().ToString('N'))-$name"
	foreach ($marker in $name, $legacy) {
		[IO.File]::WriteAllBytes("$tmp/$marker", $bytes)
	}
	[IO.File]::WriteAllText("$linked/ordinary/base", 'edit')
	[IO.File]::SetLastWriteTimeUtc("$linked/ordinary/base", [DateTime]::UnixEpoch.AddYears(52))
	$other.Expected = Invoke-Program $git ($disk + $read) $linked $native
	if ([Text.Encoding]::UTF8.GetString($other.Expected.Stdout) -cnotlike '1 .M * ordinary/base*') {
		throw 'The reference did not report the linked worktree edit'
	}
	$null = Read-LfsClean $other $second -Changed
	$null = Read-LfsClean $main $first
	foreach ($marker in $name, $legacy) {
		if ((Get-FileHash -LiteralPath "$tmp/$marker").Hash -cne $hash.Hash) {
			throw "LFS status changed a retained file. $marker"
		}
	}
	Write-Host 'LFS content checks, cache reuse and linked worktree isolation passed.'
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
	$file = "$clone/sample.bin"
	$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($repo))
	$path = "lfs/objects/$prefix/$oid"
	$media = "$repo/.git/$path"
	$checkoutEnv = $isolated
	if ($drive.DriveFormat -eq 'ReFS') {
		$checkoutEnv = $isolated + @{ GIT_LFS_SKIP_SMUDGE = '1' }
		$exclude = '-c', 'lfs.fetchexclude=sample.bin', 'checkout', '-q', '-f', 'main'
		$null = Invoke-Program $git $exclude $clone $checkoutEnv
		if ([IO.File]::Exists("$clone/.git/$path") -or [IO.File]::ReadAllText($file) -cne $pointer) {
			throw 'Excluded LFS object was downloaded or expanded'
		}
		# Keep the attributes but remove sample.bin from the sparse selection.
		$sparse = 'sparse-checkout', 'set', '--no-cone', '/.gitattributes'
		$null = Invoke-Program $git $sparse $clone $checkoutEnv
	}
	$null = Invoke-Program $git @('checkout', '-q', '-f', 'main') $clone $checkoutEnv
	if ($drive.DriveFormat -eq 'ReFS') {
		$tag = 'ls-files', '-t', '--', 'sample.bin'
		if ((Invoke-PortableGit $tag $clone).TrimEnd() -cne 'S sample.bin' -or
			[IO.File]::Exists($file) -or [IO.File]::Exists("$clone/.git/$path")) {
			throw 'Sparse checkout materialized or downloaded the excluded LFS file'
		}
		# Re-inclusion allows the normal file:// download despite env skip.
		$null = Invoke-Program $git @('sparse-checkout', 'add', '/sample.bin') $clone $checkoutEnv
		if ((Invoke-PortableGit $tag $clone).TrimEnd() -cne 'H sample.bin' -or
			(Get-FileHash -LiteralPath "$clone/.git/$path").Hash -cne $hash.Hash) {
			throw 'Sparse checkout did not restore the selected LFS object'
		}
	}
	if ((Get-FileHash -LiteralPath $file).Hash -cne $hash.Hash) {
		throw 'LFS smudge did not restore the original bytes'
	}
	if ($drive.DriveFormat -eq 'ReFS') {
		Add-Type -Path "$PSScriptRoot/LfsCowBlocks.cs"
		$cluster = [FastGit.Tests.LfsCowBlocks]::ClusterSize($repo)
		$from = $media
		# Local push, fetch, then a delayed checkout after download.
		foreach ($to in "$bare/$path", "$clone/.git/$path", $file) {
			$shared = [FastGit.Tests.LfsCowBlocks]::SharedBytes(
				$from, $to, $cluster)
			if ($shared -ne 64KB) {
				throw "Shared $shared of 65536 bytes at $to"
			}
			$from = $to
		}
		$null = Invoke-Program $git @('sparse-checkout', 'disable') $clone $checkoutEnv
	}

	Assert-CloneStatus ''
	$first = Get-PortableStats $clone -Wait
	if ($drive.DriveFormat -eq 'ReFS' -and !$first.journal) {
		Assert-CloneStatus ''
		$second = Get-PortableStats $clone
		if (!$second.watching -or $second.journal -or $second.pid -ne $first.pid -or
			$second.cleanEntries -or $second.directoryViews -or
			$second.trackedHits -ne $first.trackedHits -or
			$second.directoryHits -ne $first.directoryHits -or $second.overflows) {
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
	Test-ExplicitLfsPull

	# One ordinary file suffices to test reuse alongside an LFS clean.
	$null = Invoke-PortableGit @('config', 'core.trustctime', 'false')
	[void][IO.Directory]::CreateDirectory("$repo/ordinary")
	[IO.File]::WriteAllText("$repo/ordinary/base", 'base')
	$null = Invoke-PortableGit @('add', '--', 'ordinary')
	$null = Invoke-PortableGit @('commit', '-qm', 'Exercise native status')
	# A missing source must reach LFS before any local write is queued.
	[IO.File]::Move($media, "$sandbox/held-object")
	$trace = "$sandbox/worktree-miss.log"
	$add = 'worktree', 'add', '-q', '--detach', $linked
	$null = Invoke-Program $git $add $repo ($checkoutEnv + @{ GIT_TRACE = $trace })
	if ([IO.File]::ReadAllText($trace) -cmatch 'fastgit-lfs: worktree .*queued=[1-9]') {
		throw 'Worktree add queued an unavailable LFS object'
	}
	if ((Get-FileHash -LiteralPath $media).Hash -cne $hash.Hash -or
		(Invoke-PortableGit @('cat-file', 'blob', ':sample.bin') $linked) -cne $pointer) {
		throw 'Worktree add failed to restore the LFS object or preserve its staged pointer'
	}
	Test-LfsStatus
	Test-SparseLfs
	if ([IO.FileInfo]::new("$sandbox/empty.config").Length) {
		throw 'Local LFS installation changed the global config'
	}
	$passed = $true
} finally {
	# Use the same isolated PATH for shutdown as for status.
	$stopError = $null
	foreach ($dir in $clone, $repo, $linked) {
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
