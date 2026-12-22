#requires -Version 7.2
using namespace System.IO

param([Parameter(Mandatory)][string]$Root, [string]$Git, [string]$OtherTemp,
	[switch]$RestoreFailureOnly)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$portable = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
if ($Git) {
	$Git = (Get-Item -LiteralPath $Git).FullName
	if ($Git -eq $portable) { throw 'Use official Git as the reference' }
}
$sandbox = New-TestSandbox
$repo = "$sandbox/LFS with spaces"
$linked = [Collections.Generic.List[string]]::new()
$failures = [Collections.Generic.List[string]]::new()
$isolated = @{
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	LOCALAPPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
}

function Invoke-LfsGit([string[]]$Arguments, [hashtable]$Extra = @{},
	[string]$Program = $portable, [switch]$PassThru, [int]$ExpectedExit = 0) {
	$cmd = [Path]::GetDirectoryName($Program)
	$envs = $isolated + $Extra
	$envs.PATH = "$cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	$result = Invoke-Program $Program $Arguments $repo $envs -ExpectedExit $ExpectedExit
	if ($PassThru) { return $result }
	[Text.Encoding]::UTF8.GetString($result.Stdout)
}

function Get-Digest([string]$Path) {
	(Get-FileHash -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Switch-Bit([string]$Path, [int]$Offset) {
	$file = [File]::Open($Path, 'Open', 'ReadWrite', 'None')
	try {
		$file.Position = $Offset
		$byte = $file.ReadByte()
		if ($byte -lt 0) { throw "Offset outside $Path" }
		$file.Position = $Offset
		$file.WriteByte($byte -bxor 1)
		$file.Flush($true)
	} finally {
		$file.Dispose()
	}
}

function New-LfsSample([string]$Name, [int]$Size, [string]$Store = 'lfs') {
	$bytes = [byte[]]::new($Size)
	$random.NextBytes($bytes)
	([byte[]](0, 13, 10, 10, 26, 255)).CopyTo($bytes, 0)
	$work = "$repo/$Name"
	[File]::WriteAllBytes($work, $bytes)
	$oid = Get-Digest $work
	$aa = $oid.Substring(0, 2)
	$bb = $oid.Substring(2, 2)
	$media = "$repo/.git/$Store/objects/$aa/$bb/$oid"
	if ([File]::Exists($media)) { throw "Cached object for $Name" }
	[pscustomobject]@{
		Name = $Name
		Size = $Size
		Work = $work
		Media = $media
		Oid = $oid
		Pointer = "version https://git-lfs.github.com/spec/v1`n" +
			"oid sha256:$oid`nsize $Size`n"
	}
}

function Assert-LfsPair($Sample, [string]$Action, [bool]$Clone, [switch]$BeforeAdd,
	[string]$Peer) {
	$work = $Sample.Work
	$media = $Sample.Media
	$oid = $Sample.Oid
	$label = "$Action $($Sample.Name)"
	if ((Get-Digest $work) -cne $oid -or (Get-Digest $media) -cne $oid) {
		throw "$label returned incorrect worktree or LFS object bytes"
	}
	if ($refs) {
		$shared = [FastGit.Tests.LfsCowBlocks]::SharedBytes(
			$work, $media, $cluster)
		$expected = if ($Clone) {
			$Sample.Size - $Sample.Size % $cluster
		} else { 0 }
		Write-Host "$label shared $shared bytes"
		if ($shared -ne $expected) {
			$failures.Add("$label shared $shared of $expected")
		}
	}

	# Defer writes until after add so they do not split the shared blocks.
	if ($BeforeAdd) { return }

	# Change each file in place. Restore both original hashes before Git
	# sees the disposable object again, including in the non-ReFS tests.
	$middle = [int]($Sample.Size / 2)
	Switch-Bit $work 0
	$changed = Get-Digest $work
	if ($changed -ceq $oid -or (Get-Digest $media) -cne $oid -or
		($Peer -and (Get-Digest $Peer) -cne $oid)) {
		throw "$label did not isolate worktree writes"
	}
	Switch-Bit $media $middle
	if ((Get-Digest $media) -ceq $oid -or
		(Get-Digest $work) -cne $changed) {
		throw "$label did not isolate LFS object writes"
	}
	Switch-Bit $work 0
	Switch-Bit $media $middle
	if ((Get-Digest $work) -cne $oid -or (Get-Digest $media) -cne $oid) {
		throw "$label failed to restore the test files"
	}
}

function Assert-LfsBatch([string]$Trace, [int]$Local, [int]$Offered = 0) {
	$queued = $Local + $Offered
	$log = [File]::ReadAllText($Trace)
	$pattern = 'fastgit-lfs: worktree local=(\d+) queued=(\d+) [^\r\n]*offered=(\d+)\b'
	$rows = [regex]::Matches($log, $pattern)
	if (!$queued -and !$log.Contains('fastgit-lfs: worktree local=')) { return }
	if ($rows.Count -ne 1 -or [int]$rows[0].Groups[1].Value -ne $Local -or
		[int]$rows[0].Groups[2].Value -ne $queued -or [int]$rows[0].Groups[3].Value -ne $Offered) {
		throw "Expected local=$Local queued=$queued offered=$Offered in $Trace. Got $($rows -join ', ')"
	}
}

function Test-Checkout([string]$Label, [bool]$Clone,
	[hashtable]$Extra = @{}, [string]$Program = $portable) {
	foreach ($sample in $samples) { [File]::Delete($sample.Work) }
	if ($refs -and $Clone) {
		$trace = "$sandbox/$Label.log"
		$Extra = $Extra + @{ GIT_TRACE = $trace }
	}
	$null = Invoke-LfsGit $checkout $Extra $Program
	# Include the sub-cluster file even though it cannot share a whole cluster.
	if ($refs -and $Clone) { Assert-LfsBatch $trace $samples.Count }
	foreach ($sample in $samples) {
		Assert-LfsPair $sample $Label $Clone
	}
}

function Test-CrossVolumeSkip {
	$base = [Path]::TrimEndingDirectorySeparator((Get-Item -LiteralPath $OtherTemp).FullName)
	if ([Path]::GetPathRoot($base) -eq [Path]::GetPathRoot($repo)) {
		throw 'OtherTemp must be on a separate volume'
	}
	$store = [Path]::Combine($base, "FastGit-lfs-$([guid]::NewGuid())")
	$sample = $samples | Where-Object Name -eq 'one-cluster.bin'
	$object = [Path]::Combine($store, [Path]::GetRelativePath("$repo/.git/lfs", $sample.Media))
	try {
		[void][Directory]::CreateDirectory([Path]::GetDirectoryName($object))
		[File]::Copy($sample.Media, $object)
		[File]::Delete($sample.Work)
		$cmd = '-c', "lfs.storage=$store", 'checkout', '--', $sample.Name
		$null = Invoke-LfsGit $cmd @{ GIT_LFS_SKIP_SMUDGE = '1' }
		if ([File]::ReadAllText($sample.Work) -cne $sample.Pointer) {
			throw 'Cross-volume checkout ignored skip-smudge'
		}
	} finally {
		if ([Path]::GetDirectoryName($store) -eq $base -and [Directory]::Exists($store)) {
			[Directory]::Delete($store, $true)
		}
	}
}

function Assert-LfsIndexTrace([string]$Trace, [int]$Lines, [int]$Verified, [long]$Bytes) {
	$events = Get-Content -LiteralPath $Trace | ConvertFrom-Json
	$updates = @($events | Where-Object {
		$_.event -eq 'start' -and ($_.argv -join ' ') -cmatch '(^| )update-index --fastgit-lfs-index-v2=[0-9a-f]{64}$'
	})
	if ($updates.Count -ne 1) { throw "Expected one LFS update-index, got $($updates.Count)" }
	$data = @($events | Where-Object {
		$_.sid -eq $updates[0].sid -and $_.event -eq 'data' -and $_.category -eq 'fastgit'
	})
	$expected = @{ index_lines = $Lines; index_verified = $Verified; index_bytes = $Bytes }
	foreach ($name in $expected.Keys) {
		$values = @($data | Where-Object key -ceq "lfs/$name")
		if ($values.Count -ne 1 -or [long]$values[0].value -ne $expected[$name]) {
			throw "Expected lfs/$name=$($expected[$name]) in $Trace"
		}
	}
}

function Test-PartialLfsCheckout([string]$Dir) {
	$skip = @{ GIT_LFS_SKIP_SMUDGE = '1' }
	$tiny = $samples | Where-Object Name -eq 'tiny.bin'
	$asset = $samples | Where-Object Name -like 'assets dir/*'
	$select = '-C', $Dir, 'lfs', 'checkout', 'tiny.bin'
	if ($Git) {
		$stock = Invoke-LfsGit $select $skip $Git -PassThru
		if ((Get-Digest "$Dir/tiny.bin") -cne $tiny.Oid) {
			throw 'Reference checkout did not expand tiny.bin'
		}
		[File]::WriteAllText("$Dir/tiny.bin", $tiny.Pointer)
	}
	$selected = Invoke-LfsGit $select $skip -PassThru
	if ($Git) { Assert-ProgramEqual $selected $stock 'Filtered LFS checkout' }
	foreach ($sample in $samples) {
		$path = "$Dir/$($sample.Name)"
		if ($sample.Name -eq 'tiny.bin') {
			if ((Get-Digest $path) -cne $tiny.Oid) { throw 'Missing selected LFS content' }
		} elseif ([File]::ReadAllText($path) -cne $sample.Pointer) {
			throw "Path filter unexpectedly expanded $path"
		}
	}

	# Leave just one matching pointer. The other paths must not be rewritten.
	$null = Invoke-LfsGit @('-C', $Dir, 'rm', '-q', '-f', '--', 'middle.bin')
	[File]::WriteAllText("$Dir/sample.bin", 'local edit')
	[File]::WriteAllText("$Dir/one-cluster.bin", $tiny.Pointer)
	[File]::WriteAllText("$Dir/untracked.bin", $asset.Pointer)
	$stage = '-C', $Dir, 'ls-files', '--stage', '-z'
	$before = Invoke-LfsGit $stage -PassThru
	if ($refs) {
		# The only remaining pointer needs Git's ident conversion. Its LFS
		# payload is eligible for CoW but cannot bypass the clean filter.
		[File]::AppendAllText("$Dir/.gitattributes", "*.bin ident`n")
		$skip.GIT_TRACE2_EVENT = "$sandbox/partial-index.jsonl"
	}
	$null = Invoke-LfsGit @('-C', $Dir, 'lfs', 'checkout') $skip
	if ($refs) { Assert-LfsIndexTrace $skip.GIT_TRACE2_EVENT 1 0 0 }
	$after = Invoke-LfsGit $stage -PassThru
	Assert-ProgramEqual $after $before 'Partial LFS checkout index'
	if ([File]::Exists("$Dir/middle.bin") -or
		[File]::ReadAllText("$Dir/sample.bin") -cne 'local edit' -or
		[File]::ReadAllText("$Dir/one-cluster.bin") -cne $tiny.Pointer -or
		[File]::ReadAllText("$Dir/untracked.bin") -cne $asset.Pointer -or
		(Get-Digest "$Dir/tiny.bin") -cne $tiny.Oid) {
		throw 'LFS checkout overwrote a protected path'
	}
	$copy = $asset.PSObject.Copy()
	$copy.Work = "$Dir/$($asset.Name)"
	Assert-LfsPair $copy 'Partial LFS checkout' $true -Peer $asset.Work
}

function Test-LfsIgnoreStat {
	# A zero-size stat entry refreshes to the same blob. Git preserves a
	# cleared assume-unchanged bit in this case even with core.ignoreStat.
	$sample = $samples | Where-Object Name -eq 'one-cluster.bin'
	$name = $sample.Name
	$blob = (Invoke-LfsGit @('rev-parse', ":$name")).Trim()
	[File]::WriteAllText($sample.Work, $sample.Pointer)
	$null = Invoke-LfsGit @('update-index', '--cacheinfo', "100644,$blob,$name")
	$null = Invoke-LfsGit @('-c', 'core.ignoreStat=true', 'lfs', 'checkout', $name)
	$entry = Invoke-LfsGit @('ls-files', '-v', '--stage', '--', $name)
	if ($entry.TrimEnd() -cne "H 100644 $blob 0`t$name" -or
		(Get-Digest $sample.Work) -cne $sample.Oid) {
		throw "LFS checkout changed the assume-unchanged bit or content for $name"
	}
}

function Test-LfsWorktree {
	$stage = 'ls-files', '--stage', '-z'
	$index = Invoke-LfsGit $stage -PassThru
	foreach ($case in 'default', 'writer', 'disabled', 'skip', 'skip-disabled', 'exclude') {
		if ($case -eq 'writer' -and !$refs) { continue }
		$dir = "$sandbox/linked $case"
		$linked.Add($dir)
		$trace = "$sandbox/worktree-$case.log"
		$extra = @{ GIT_TRACE = $trace }
		$command = @('worktree', 'add', '--detach', $dir)
		$writer = $null
		$expected = 0
		switch ($case) {
			'default' { if ($refs) { $expected = $samples.Count } }
			'writer' {
				# sample.check follows sample.bin in index order. Its filter must
				# see the completed file even with local writes still queued.
				$command = @('-c', 'filter.previous.smudge=cat >/dev/null && cat sample.bin') + $command
				# The local reader denies writers. Ordinary smudge can still read.
				$busy = $samples | Where-Object Name -eq 'middle.bin'
				$writer = [File]::Open($busy.Media, 'Open', 'Write', 'ReadWrite, Delete')
				$expected = $samples.Count - 1
			}
			'disabled' { $extra.FASTGIT_LFS_COW = '0' }
			'skip' {
				$extra.GIT_LFS_SKIP_SMUDGE = '1'
				if ($refs) { $expected = $samples.Count }
			}
			'skip-disabled' {
				$extra.GIT_LFS_SKIP_SMUDGE = '1'
				$extra.FASTGIT_LFS_COW = '0'
			}
			'exclude' {
				if ($refs) { $extra.GIT_LFS_SKIP_SMUDGE = '1' }
				$command = @('-c', 'lfs.fetchexclude=middle.bin') + $command
			}
		}
		try {
			$null = Invoke-LfsGit $command $extra
		} finally {
			if ($writer) { $writer.Dispose() }
		}
		$offered = if ($refs -and $case -eq 'exclude') { $samples.Count - 1 } else { 0 }
		Assert-LfsBatch $trace $expected $offered
		if ($case -eq 'writer' -and
			(Get-Digest "$dir/sample.check") -cne (Get-Digest "$repo/sample.bin")) {
			throw 'Custom smudge did not see the completed LFS file'
		}
		$actual = Invoke-LfsGit (@('-C', $dir) + $stage) -PassThru
		Assert-ProgramEqual $actual $index "$case worktree index"
		foreach ($sample in $samples) {
			$copy = $sample.PSObject.Copy()
			$copy.Work = "$dir/$($sample.Name)"
			$middle = $sample.Name -eq 'middle.bin'
			if ($case -eq 'skip-disabled' -or ($case -eq 'skip' -and !$refs) -or
				($case -eq 'exclude' -and $middle)) {
				if ([File]::ReadAllText($copy.Work) -cne $sample.Pointer) {
					throw "$case worktree add changed the pointer for $($sample.Name)"
				}
				continue
			}
			$clone = $case -ne 'disabled' -and !($case -eq 'writer' -and $middle)
			Assert-LfsPair $copy "$case worktree add" $clone -Peer $sample.Work
		}
		if ($case -eq 'skip-disabled') { Test-PartialLfsCheckout $dir }
	}
}

function Test-DailyLfs {
	# The detached worktree still has the first commit. The second changes
	# every pointer, adds a path and changes the probe sorted after sample.bin.
	$dir = "$sandbox/linked default"
	$at = '-C', $dir
	$stage = 'ls-files', '--stage', '-z'
	$before = Invoke-LfsGit ($at + $stage) -PassThru
	$target = Invoke-LfsGit $stage -PassThru
	$change = $at + @('switch', '--detach', 'main')
	[File]::WriteAllText("$dir/sample.bin", 'local edit')
	$blocked = Invoke-LfsGit $change -PassThru -ExpectedExit -1
	if (!$blocked.ExitCode -or [File]::ReadAllText("$dir/sample.bin") -cne 'local edit' -or
		[File]::Exists("$dir/added.bin")) {
		throw 'Switch did not protect the local LFS edit'
	}
	Assert-ProgramEqual (Invoke-LfsGit ($at + $stage) -PassThru) $before 'Blocked switch index'
	$null = Invoke-LfsGit ($at + @('restore', '--', 'sample.bin'))
	$trace = "$sandbox/switch.log"
	$probe = '-c', 'filter.previous.smudge=cat >/dev/null && cat sample.bin'
	$null = Invoke-LfsGit ($probe + $change) @{ GIT_TRACE = $trace }
	Assert-LfsBatch $trace $samples.Count
	Assert-ProgramEqual (Invoke-LfsGit ($at + $stage) -PassThru) $target 'Switch index'
	if ((Get-Digest "$dir/sample.check") -cne (Get-Digest "$repo/sample.bin")) {
		throw 'Switch exposed unfinished LFS data to the next smudge filter'
	}
	foreach ($sample in $samples) {
		$copy = $sample.PSObject.Copy()
		$copy.Work = "$dir/$($copy.Name)"
		Assert-LfsPair $copy 'switch' $true -BeforeAdd
	}

	$middle = $samples | Where-Object Name -eq 'middle.bin'
	$busy = $samples | Where-Object Name -eq 'sample.bin'
	[File]::WriteAllText("$dir/sample.bin", 'keep')
	[File]::WriteAllText("$dir/middle.bin", 'replace')
	[File]::Delete("$dir/one-cluster.bin")
	$trace = "$sandbox/restore.log"
	$restore = $at + @('-c', 'lfs.fetchexclude=middle.bin', 'restore', '--', 'middle.bin', 'one-cluster.bin')
	$null = Invoke-LfsGit $restore @{ GIT_TRACE = $trace }
	Assert-LfsBatch $trace 0 1
	if ([File]::ReadAllText("$dir/sample.bin") -cne 'keep' -or
		[File]::ReadAllText("$dir/middle.bin") -cne $middle.Pointer -or
		(Get-Digest "$dir/one-cluster.bin") -cne (Get-Digest "$repo/one-cluster.bin")) {
		throw 'Restore ignored path selection or LFS exclusion'
	}

	# The deleted file is queued normally. The open writer forces just the
	# overwritten file through the ordinary filter stream.
	[File]::Delete("$dir/middle.bin")
	$trace = "$sandbox/reset.log"
	$writer = [File]::Open($busy.Media, 'Open', 'Write', 'ReadWrite, Delete')
	try {
		$null = Invoke-LfsGit ($at + @('reset', '--hard', 'HEAD')) @{ GIT_TRACE = $trace }
	} finally {
		$writer.Dispose()
	}
	Assert-LfsBatch $trace 1
	Assert-ProgramEqual (Invoke-LfsGit ($at + $stage) -PassThru) $target 'Reset index'
	foreach ($sample in $middle, $busy) {
		$copy = $sample.PSObject.Copy()
		$copy.Work = "$dir/$($copy.Name)"
		Assert-LfsPair $copy 'reset --hard' ($copy.Name -eq $middle.Name) -Peer $sample.Work
	}
}

function Test-RestoreFailure([string]$Label, [string]$Program) {
	$repo = "$sandbox/restore $Label"
	$linked.Add($repo)
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-LfsGit @('init', '-q', '-b', 'main') -Program $Program
	$null = Invoke-LfsGit @('lfs', 'install', '--local') -Program $Program
	[File]::WriteAllText("$repo/.gitattributes", "*.bin filter=lfs diff=lfs merge=lfs -text`n")
	[File]::WriteAllText("$repo/stable.txt", 'unchanged')
	$random = [Random]::new(341)
	$a = New-LfsSample 'a.bin' 32KB
	$b = New-LfsSample 'b.bin' (32KB + 1)
	[void][Directory]::CreateDirectory("$repo/b")
	$x = New-LfsSample 'b/x.bin' (32KB + 2)
	# Do not let a racy timestamp force an unrelated early queue drain.
	foreach ($file in $a.Work, $b.Work, $x.Work, "$repo/stable.txt") {
		[File]::SetLastWriteTimeUtc($file, [DateTime]::UnixEpoch.AddYears(51))
	}
	$null = Invoke-LfsGit @('add', '--', '.gitattributes', 'stable.txt', 'a.bin', 'b.bin', 'b/x.bin') -Program $Program
	$null = Invoke-LfsGit @('-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm', 'Required LFS fixtures') -Program $Program
	$stage = 'ls-files', '--stage', '-z'
	$before = Invoke-LfsGit $stage -Program $Program -PassThru
	# An unchanged path must return before Git parses conversion attributes.
	[void][Directory]::CreateDirectory("$repo/.git/info")
	[File]::WriteAllText("$repo/.git/info/attributes", "stable.txt working-tree-encoding`n")
	$null = Invoke-LfsGit @('restore', '--', 'stable.txt') -Program $Program
	if ([File]::ReadAllText("$repo/stable.txt") -cne 'unchanged') {
		throw "$Label rewrote an unchanged restore target"
	}
	function Assert-FailedRestore([string]$Second, [string]$Protected, [switch]$Absent) {
		# Non-empty but truncated media fails immediately instead of delaying a fetch.
		[File]::WriteAllBytes($a.Media, [byte[]]@(1))
		$failed = Invoke-LfsGit @('restore', '--', 'a.bin', $Second) -Program $Program -PassThru -ExpectedExit -1
		if (!$failed.ExitCode -or [Text.Encoding]::UTF8.GetString($failed.Stderr) -cnotmatch 'a\.bin') {
			throw "$Label expected restore to fail on a.bin before $Second"
		}
		if ($Absent) {
			if (Test-Path -LiteralPath $Protected) { throw "$Label restore created $Protected after failure" }
		} elseif (![File]::Exists($Protected) -or [File]::ReadAllText($Protected) -cne 'local b edit') {
			throw "$Label failed restore did not protect $Protected"
		}
		Assert-ProgramEqual (Invoke-LfsGit $stage -Program $Program -PassThru) $before "$Label failed restore index"
		$failed.ExitCode
	}
	[File]::WriteAllText($a.Work, 'local a edit')
	[File]::WriteAllText($b.Work, 'local b edit')
	$overwrite = Assert-FailedRestore 'b.bin' $b.Work

	# Even when both leaves are absent, a failure must not create the second.
	[File]::Delete($a.Work)
	[File]::Delete($b.Work)
	$absent = Assert-FailedRestore 'b.bin' $b.Work -Absent

	# A failed creation must not replace a later obstructing file.
	[File]::Delete($a.Work)
	[File]::Delete($x.Work)
	[Directory]::Delete("$repo/b")
	[File]::WriteAllText("$repo/b", 'local b edit')
	$create = Assert-FailedRestore 'b/x.bin' "$repo/b"

	# With an unborn index, a bad first source must not let later writes start.
	[File]::Delete("$repo/.git/info/attributes")
	[File]::Delete("$repo/b")
	[File]::Delete($a.Work)
	[File]::WriteAllBytes($a.Media, [byte[]]@(1))
	[File]::WriteAllText("$repo/stable.txt", 'keep this edit')
	$index = "$repo/.git/initial-index"
	$reset = Invoke-LfsGit @('reset', '--hard', 'HEAD') @{ GIT_INDEX_FILE = $index } $Program -PassThru -ExpectedExit -1
	if (!$reset.ExitCode -or [Text.Encoding]::UTF8.GetString($reset.Stderr) -cnotmatch 'a\.bin' -or
		[File]::Exists($b.Work) -or [File]::Exists($x.Work) -or
		[File]::Exists($index) -or [File]::Exists("$index.lock") -or
		[File]::ReadAllText("$repo/stable.txt") -cne 'keep this edit') {
		throw "$Label initial reset passed a failed required LFS filter"
	}
	"$overwrite/$absent/$create/$($reset.ExitCode)"
}

function Test-LfsCaseAliases {
	# Build both spellings without creating aliases in the source worktree.
	$dir = "$sandbox/linked aliases"
	$linked.Add($dir)
	$temp = @{ GIT_INDEX_FILE = "$sandbox/alias.index" }
	$attrs, $first, $last = (Invoke-LfsGit @('rev-parse', ':.gitattributes',
		':middle.bin', ':one-cluster.bin')).TrimEnd().Split("`n")
	$upper = 'Ä.bin'
	$lower = 'ä.bin'
	$config = '-c', 'core.ignorecase=false'
	$null = Invoke-LfsGit ($config + @('update-index', '--add',
		'--cacheinfo', "100644,$attrs,.gitattributes",
		'--cacheinfo', "100644,$first,$upper",
		'--cacheinfo', "100644,$last,$lower")) $temp
	$tree = (Invoke-LfsGit @('write-tree') $temp).Trim()
	$commitId = (Invoke-LfsGit @('-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit-tree', $tree, '-m', 'Case aliases')).Trim()
	$null = Invoke-LfsGit ($config + @('worktree', 'add', '--detach', $dir, $commitId))
	$stage = 'ls-files', '--stage', '-z'
	$expected = Invoke-LfsGit ($config + $stage) $temp -PassThru
	$actual = Invoke-LfsGit ($config + @('-C', $dir) + $stage) -PassThru
	Assert-ProgramEqual $actual $expected 'Case alias index'

	# Probe this directory: case sensitivity can differ on the same volume.
	[File]::WriteAllText("$dir/$upper.probe", '')
	$alias = [File]::Exists("$dir/$lower.probe")
	$winner = Get-Digest "$repo/one-cluster.bin"
	$earlier = if ($alias) { $winner } else { Get-Digest "$repo/middle.bin" }
	if ((Get-Digest "$dir/$lower") -cne $winner -or
		(Get-Digest "$dir/$upper") -cne $earlier) {
		throw 'LFS checkout did not preserve index order for Unicode case aliases'
	}
}

function Test-LfsInputs {
	# --path selects attributes. It does not select the input bytes.
	$source = New-LfsSample 'path.bin' 64KB
	$other = New-LfsSample 'other.dat' 64KB
	$hash = 'hash-object', '--path=path.bin'
	$reference = @{ FASTGIT_LFS_COW = '0' }
	$want = Invoke-LfsGit ($hash + 'other.dat') $reference
	$first = Invoke-LfsGit ($hash + 'path.bin') $reference
	$batch = $hash + ('path.bin', 'other.dat', 'path.bin')
	if ($first -ceq $want -or (Invoke-LfsGit $batch) -cne
		($first + $want + $first)) {
		throw 'The filter confused the attribute path with its input'
	}
	if ($refs) {
		# A named stream and its host have the same file ID.
		[File]::WriteAllBytes("$($source.Work):probe",
			[File]::ReadAllBytes($other.Work))
		$ads = @('-c', 'core.protectNTFS=false') +
			$hash + 'path.bin:probe'
		if ((Invoke-LfsGit $ads) -cne $want) {
			throw 'The filter did not read the named stream'
		}
	}
	# A redirected stdin can share its offset with the calling shell.
	$system = [Environment]::SystemDirectory
	$envs = $isolated + @{ PATH = "$Root\cmd;$Root\usr\bin;$system" }
	$program = 'set -e; exec 8<path.bin; ' +
		'git hash-object --stdin --path=path.bin <&8; wc -c <&8'
	$opts = '--noprofile', '--norc', '-c', $program
	$reply = Invoke-Program "$Root/usr/bin/bash.exe" $opts $repo $envs
	$text = [Text.Encoding]::UTF8.GetString($reply.Stdout)
	if ($text.TrimEnd() -cne ($first + '0')) {
		throw 'Redirected stdin was not consumed exactly once'
	}
	[File]::Delete($source.Work)
	[File]::Delete($other.Work)
}

function Test-LfsTargets($Sample) {
	# Reuse the staged addition. No checkout hook may rewrite the results.
	$name = $Sample.Name
	$patch = "$sandbox/new.patch"
	$data = Invoke-LfsGit @('diff', '--cached', '--full-index', '--', $name) -PassThru
	[File]::WriteAllBytes($patch, $data.Stdout)
	[File]::WriteAllText("$sandbox/no-hooks", '')
	foreach ($mode in 'default', 'disabled', 'stock') {
		if ($mode -eq 'stock' -and !$Git) { continue }
		$program = if ($mode -eq 'stock') { $Git } else { $portable }
		$clone = $mode -eq 'default'
		$extra = @{
			TMPDIR = $sandbox
			GIT_CONFIG_COUNT = '1'
			GIT_CONFIG_KEY_0 = 'core.hooksPath'
			GIT_CONFIG_VALUE_0 = "$sandbox/no-hooks"
		}
		if ($mode -eq 'disabled') { $extra.FASTGIT_LFS_COW = '0' }
		$null = Invoke-LfsGit @('restore', '--staged', '--', $name)
		[File]::Delete($Sample.Work)
		$apply = 'apply', '--ignore-whitespace', '--3way', $patch
		$null = Invoke-LfsGit $apply $extra $program
		Assert-LfsPair $Sample "$mode apply" $clone
		if ((Invoke-LfsGit @('cat-file', 'blob', ":$name")) -cne $Sample.Pointer) {
			throw "$mode apply staged the wrong pointer"
		}

		$checkout = 'checkout-index', '--temp', '--', $name
		$record = Invoke-LfsGit $checkout $extra $program
		if ($record.TrimEnd() -cnotmatch '^(\.merge_file_[a-zA-Z0-9]{6})\t(.+)$' -or
			$Matches[2] -cne $name) {
			throw "Unexpected checkout-index result: $record"
		}
		$temp = $Sample.PSObject.Copy()
		$temp.Work = "$repo/$($Matches[1])"
		Assert-LfsPair $temp "$mode checkout-index --temp" $clone
		[File]::Delete($temp.Work)

		# Force a fresh temporary blob. Retain its file ID across Git's cleanup.
		[File]::Delete($Sample.Work)
		$tool = '-c', 'difftool.capture.cmd=ln -- "$REMOTE" "$MERGED"',
			'difftool', '--tool=capture', '--no-prompt', '--trust-exit-code',
			'--cached', '--', $name
		$null = Invoke-LfsGit $tool $extra $program
		Assert-LfsPair $Sample "$mode difftool" $clone
	}
}

function Assert-DiffCleanTrace([string]$Log, [int]$Size, [int]$ExpectedReuse, [string]$Label) {
	$clean = [regex]::Matches($Log, 'fastgit-lfs: clean (?:cloned|copy)=(\d+)')
	$reuse = [regex]::Matches($Log, 'fastgit-lfs: diff reused\b').Count
	if ($clean.Count -ne 1 -or [long]$clean[0].Groups[1].Value -ne $Size -or
		$reuse -ne $ExpectedReuse -or $Log.Contains('fastgit-lfs: clean stream')) {
		throw "Diff $Label expected one clean and $ExpectedReuse reuses, got $($clean.Count) and $reuse"
	}
}

function Test-DiffVariants($Edit) {
	$common = 'diff', '--no-color', '--no-ext-diff', '--full-index'
	$cases = @(
		@{ Name = 'stat'; Args = $common + @('--stat', '-p'); Reuse = 3 }
		@{ Name = 'no-refresh'; Args = @('-c', 'diff.autoRefreshIndex=false') + $common + '-p'; Reuse = 1 }
		@{ Name = 'names'; Args = $common + '--name-only'; Reuse = 0 }
	)
	foreach ($case in $cases) {
		$trace = "$sandbox/diff-$($case.Name).log"
		$command = $case.Args + @('--', $Edit.Name)
		$actual = Invoke-LfsGit $command @{ GIT_TRACE = $trace } -PassThru
		Assert-DiffCleanTrace ([File]::ReadAllText($trace)) $Edit.Size $case.Reuse $case.Name
		if ($Git) {
			$expected = Invoke-LfsGit $command @{} $Git -PassThru
			Assert-ProgramEqual $actual $expected "LFS diff $($case.Name)"
		}
	}
}

function Test-DiffClean {
	$random = [Random]::new(219)
	$base = New-LfsSample 'preview.bin' 64KB
	$add = 'add', '--', $base.Name
	$blob = 'cat-file', 'blob', ":$($base.Name)"
	$diff = 'diff', '--no-color', '--no-ext-diff', '--full-index', '--patch',
		'--ignore-cr-at-eol', '--unified=4', '--', $base.Name
	$null = Invoke-LfsGit $add
	$modes = 'default', 'disabled'
	if ($refs) { $modes += 'declined' }
	foreach ($mode in $modes) {
		$extra = @{}
		$preview = $diff
		$clone = $mode -eq 'default'
		if ($mode -eq 'disabled') { $extra.FASTGIT_LFS_COW = '0' }
		if ($mode -eq 'declined') {
			# An identity extension makes LFS decline the file offer.
			$preview = @('-c', 'lfs.extension.identity.clean=cat') + $diff
		}
		# SourceGit's preview can publish the new object before staging it.
		# Change the size so a stat check cannot clean the file first.
		$edit = New-LfsSample $base.Name ($base.Size + 137)
		$trace = "$sandbox/lfs-preview-$mode.log"
		$actual = Invoke-LfsGit $preview ($extra + @{ GIT_TRACE = $trace }) -PassThru
		$log = [File]::ReadAllText($trace)
		if ($refs -and $clone) {
			Assert-DiffCleanTrace $log $edit.Size 1 $mode
		} elseif ($log.Contains('fastgit-lfs: diff reused')) {
			throw "Unexpected clean reuse for $mode on $format"
		}
		if ($mode -eq 'declined' -and !$log.Contains('fastgit-lfs: clean stream')) {
			throw 'Expected LFS to request the original diff bytes'
		}
		Assert-LfsPair $edit "$mode diff" $clone -BeforeAdd
		$patch = [Text.Encoding]::UTF8.GetString($actual.Stdout)
		if (!$patch.Contains("-oid sha256:$($base.Oid)") -or
			!$patch.Contains("+oid sha256:$($edit.Oid)")) {
			throw 'Diff did not show the changed LFS pointer'
		}
		if ($Git) {
			$expected = Invoke-LfsGit $preview @{} $Git -PassThru
			Assert-ProgramEqual $actual $expected "LFS diff ($mode)"
		}
		if ($refs -and $clone) { Test-DiffVariants $edit }
		if ((Invoke-LfsGit $blob) -cne $base.Pointer) {
			throw 'Diff replaced the staged pointer'
		}
		$null = Invoke-LfsGit $add $extra
		Assert-LfsPair $edit "$mode add after diff" $clone
		if ((Invoke-LfsGit $blob) -cne $edit.Pointer) {
			throw 'Add after diff staged the wrong pointer'
		}
		$base = $edit
	}
	Test-LfsTargets $base
	$null = Invoke-LfsGit @('restore', '--staged', '--', $base.Name)
	[File]::Delete($base.Work)
}

function Test-StatusClean {
	# A fresh same-sized edit forces Git to run the clean filter.
	# Inspect the new LFS object before any other command can create it.
	$status = '--no-optional-locks', 'status', '--porcelain=v1', '-z', '-uall'
	[File]::SetLastWriteTimeUtc("$repo/.gitattributes", [DateTime]::UnixEpoch.AddYears(51))
	$null = Invoke-LfsGit @('update-index', '--refresh')
	if (Invoke-LfsGit $status) { throw 'Expected a clean tree' }
	$before = Get-Stats -Wait
	if (!$before.running -or !$before.watching) {
		throw "No active cache after the clean LFS status. $($before | ConvertTo-Json -Compress)"
	}
	$index = "$repo/.git/index"
	$digest = Get-Digest $index
	$mtime = [File]::GetLastWriteTimeUtc($index)
	$path = 'sample.bin'
	$oid = Invoke-LfsGit @('rev-parse', ":$path")
	foreach ($enabled in $true, $false) {
		$edit = New-LfsSample $path (4MB + 137)
		$stamp = [DateTime]::UtcNow.AddHours(-2)
		[File]::SetLastWriteTimeUtc($edit.Work, $stamp)
		$extra = @{}
		if (!$enabled) { $extra.FASTGIT_LFS_COW = '0' }
		$trace = "$sandbox/lfs-clean-$enabled.jsonl"
		$actual = Invoke-LfsGit $status ($extra + @{ GIT_TRACE2_EVENT = $trace }) -PassThru
		if ([Text.Encoding]::UTF8.GetString($actual.Stdout) -cne " M $path`0") {
			throw 'Missing dirty LFS file'
		}
		Assert-LfsPair $edit 'status' $enabled
		$events = Get-Content -LiteralPath $trace | ConvertFrom-Json
		$commands = @($events | Where-Object { $_.event -eq 'cmd_name' -and $_.name -eq 'status' })
		if ($commands.Count -ne 1) { throw 'Expected a single Git status' }
		$filters = @($events | Where-Object {
			$_.sid -eq $commands[0].sid -and $_.event -eq 'child_start' -and
				($_.argv -join ' ') -ceq 'git-lfs filter-process'
		})
		if ($filters.Count -ne 1) { throw 'Expected status to start its own LFS filter once' }
		$after = Get-Stats
		if (!$after.running -or !$after.watching -or $after.pid -ne $before.pid -or
			($after.journal -and (Get-FastGitTraceValue $trace 'tracked/checked') -lt 1)) {
			throw "Status did not recheck the changed LFS file. $($after | ConvertTo-Json -Compress)"
		}
		[File]::SetLastWriteTimeUtc($edit.Work, $stamp)
		$expected = Invoke-LfsGit $status ($extra + @{ FASTGIT_BYPASS = '1' }) -PassThru
		Assert-ProgramEqual $actual $expected "LFS status with CoW enabled=$enabled"
		if ((Get-Digest $index) -cne $digest -or [File]::GetLastWriteTimeUtc($index) -ne $mtime) {
			throw 'Read-only LFS status wrote the index'
		}
		$before = $after
	}
	if ((Invoke-LfsGit @('rev-parse', ":$path")) -cne $oid) {
		throw 'Status replaced the staged pointer'
	}
	$null = Invoke-LfsGit @('checkout', '--', $path)
}

try {
	$format = [DriveInfo]::new([Path]::GetPathRoot($repo)).DriveFormat
	$refs = $format -eq 'ReFS'
	if ($refs -or $RestoreFailureOnly) {
		$code = Test-RestoreFailure 'FastGit' $portable
		if ($Git -and (Test-RestoreFailure 'stock' $Git) -ne $code) {
			throw 'Required LFS failure returned a different exit code from Git'
		}
		Write-Host "Required LFS restore failure checks passed on $format ($code)."
		if ($RestoreFailureOnly) { return }
	}
	[void][Directory]::CreateDirectory("$repo/assets dir")
	if ($refs) {
		Add-Type -Path "$PSScriptRoot/LfsCowBlocks.cs"
		$cluster = [FastGit.Tests.LfsCowBlocks]::ClusterSize($repo)
	}
	$null = Invoke-LfsGit @('init', '-q', '-b', 'main')
	# Exercise the file transfer even with a deeply nested TEMP. Git
	# otherwise falls back to a stream for the 64-hex object path.
	if ("$repo/.git/local store/objects/aa/bb/".Length + 64 -ge 260) {
		$null = Invoke-LfsGit @('config', 'core.longpaths', 'true')
	}
	$null = Invoke-LfsGit @('lfs', 'install', '--local')
	$null = Invoke-LfsGit @('lfs', 'track', '*.bin')
	if ($refs) {
		[File]::AppendAllText("$repo/.gitattributes", "sample.check filter=previous`n")
		[File]::WriteAllText("$repo/sample.check", 'probe')
	}
	$commit = '-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm', 'Track LFS fixtures'
	$random = [Random]::new(218)
	Test-LfsInputs
	foreach ($enabled in $true, $false) {
		$mode = if ($enabled) { 'default' } else { 'FASTGIT_LFS_COW=0' }
		$extra = @{}
		if (!$enabled) { $extra.FASTGIT_LFS_COW = '0' }
		# Exercise pointer-sized data, both ReFS cluster sizes and a partial tail.
		$name = "assets dir/$([char]0x6570) $([char]0x636e).bin"
		$samples = @(
			New-LfsSample $name 64KB
			New-LfsSample 'tiny.bin' 1001
			New-LfsSample 'one-cluster.bin' 4097
			New-LfsSample 'middle.bin' (64KB - 1)
			New-LfsSample 'sample.bin' (4MB + 137)
			if ($refs -and !$enabled) { New-LfsSample 'added.bin' 8193 }
		)
		if ($refs -and !$enabled) { [File]::WriteAllText("$repo/sample.check", 'next') }
		$add = @('add', '--', '.gitattributes') + $samples.Name
		if ($refs) { $add += 'sample.check' }
		$checkout = @('checkout', '--') + $samples.Name
		$null = Invoke-LfsGit $add $extra
		foreach ($sample in $samples) {
			Assert-LfsPair $sample "$mode add" $enabled
		}
		$null = Invoke-LfsGit $commit $extra
		foreach ($sample in $samples) {
			$argsBlob = 'cat-file', 'blob', "HEAD:$($sample.Name)"
			if ((Invoke-LfsGit $argsBlob) -cne $sample.Pointer) {
				throw "Bad pointer for $($sample.Name)"
			}
		}
		Test-Checkout "$mode checkout" $enabled $extra
		if ($enabled) {
			Test-LfsWorktree
			if ($refs) { Test-LfsCaseAliases }
			$skip = @{ GIT_LFS_SKIP_SMUDGE = '1' }
			if ($refs) {
				Test-Checkout 'skip checkout' $true $skip
				if ($OtherTemp) { Test-CrossVolumeSkip }
			}
			if ($Git) {
				Test-Checkout 'stock' $false @{} $Git
			}
			foreach ($sample in $samples) {
				[File]::Delete($sample.Work)
			}
			# Explicit --skip still wins on ReFS. Elsewhere env skip suffices.
			$cmd = $checkout
			if ($refs) {
				$cmd = @('-c', 'filter.lfs.process=git-lfs filter-process --skip') + $cmd
			}
			$null = Invoke-LfsGit $cmd $skip
			foreach ($sample in $samples) {
				$ptr = [File]::ReadAllText($sample.Work)
				if ($ptr -cne $sample.Pointer) {
					throw 'Expected skip-smudge to preserve the pointer'
				}
			}
			# Force clean to see the pointer itself, even if the stat cache matches.
			$null = Invoke-LfsGit (@('add', '--renormalize', '--') + $samples.Name)
			$null = Invoke-LfsGit @('diff', '--cached', '--exit-code', 'HEAD')
			$trace = "$sandbox/checkout-index.jsonl"
			$traced = $skip + @{ GIT_TRACE = '1'; GIT_TRACE2_EVENT = $trace }
			$expand = Invoke-LfsGit @('lfs', 'checkout') $traced -PassThru
			if ($refs -and [Text.Encoding]::UTF8.GetString($expand.Stderr) -cnotmatch
				"fastgit-lfs: checkout local=$($samples.Count) fallback=0 flushes=0\b") {
				throw 'Expected local LFS checkout for every matching pointer'
			}
			if ($refs) {
				$verifiedBytes = ($samples | Measure-Object -Property Size -Sum).Sum
				Assert-LfsIndexTrace $trace $samples.Count $samples.Count $verifiedBytes
			}
			$debug = Invoke-LfsGit (@('ls-files', '--debug', '-z', '--') + $samples.Name)
			foreach ($sample in $samples) {
				$entry = '(?m)^' + [regex]::Escape($sample.Name) + '\x00[^\x00]*'
				if ($debug -cnotmatch ($entry + "size: $($sample.Size)\tflags:")) {
					throw "LFS checkout left stale index size for $($sample.Name)"
				}
				Assert-LfsPair $sample 'lfs checkout' $true
			}
			if ($refs) { Test-LfsIgnoreStat }
		}
		$fsck = 'lfs', 'fsck', '--objects', '--pointers', 'HEAD'
		$null = Invoke-LfsGit $fsck
		if (Invoke-LfsGit @('status', '--porcelain=v1')) {
			throw "$mode left a dirty tree"
		}
		if ($enabled) { Test-StatusClean }
	}
	if ($refs) { Test-DailyLfs }
	Test-DiffClean
	$store = 'local store'
	$null = Invoke-LfsGit @('config', 'lfs.storage', $store)
	$custom = New-LfsSample 'sample.bin' (64KB + 19) $store
	$null = Invoke-LfsGit @('add', '--', $custom.Name)
	Assert-LfsPair $custom 'custom store add' $true
	[File]::Delete($custom.Work)
	$trace = "$sandbox/custom-store.log"
	$null = Invoke-LfsGit @('checkout', '--', $custom.Name) @{ GIT_TRACE = $trace }
	if ($refs) { Assert-LfsBatch $trace 0 1 }
	Assert-LfsPair $custom 'custom store checkout' $true
	if ($refs) {
		[File]::WriteAllText($custom.Work, $custom.Pointer)
		$trace = "$sandbox/custom-index.jsonl"
		$null = Invoke-LfsGit @('lfs', 'checkout', $custom.Name) @{ GIT_TRACE2_EVENT = $trace }
		Assert-LfsIndexTrace $trace 1 1 $custom.Size
		Assert-LfsPair $custom 'custom store lfs checkout' $true
	}
	if ($failures.Count) { throw ($failures -join '; ') }
	Write-Host "Portable LFS data and isolation checks passed on $format."
} finally {
	Remove-TestSandbox (@($repo) + $linked.ToArray())
}
