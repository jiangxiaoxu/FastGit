#requires -Version 7.2
using namespace System.IO

param([Parameter(Mandatory)][string]$Root, [string]$Git)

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
$failures = [Collections.Generic.List[string]]::new()
$isolated = @{
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	LOCALAPPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
}

function Invoke-LfsGit([string[]]$Arguments, [hashtable]$Extra = @{},
	[string]$Program = $portable, [switch]$PassThru) {
	$cmd = [Path]::GetDirectoryName($Program)
	$envs = $isolated + $Extra
	$envs.PATH = "$cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	$result = Invoke-Program $Program $Arguments $repo $envs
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

function Assert-LfsPair($Sample, [string]$Action, [bool]$Clone, [switch]$BeforeAdd) {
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
	if ($changed -ceq $oid -or (Get-Digest $media) -cne $oid) {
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

function Test-Checkout([string]$Label, [bool]$Clone,
	[hashtable]$Extra = @{}, [string]$Program = $portable) {
	foreach ($sample in $samples) { [File]::Delete($sample.Work) }
	$null = Invoke-LfsGit $checkout $Extra $Program
	foreach ($sample in $samples) {
		$expected = $Clone -and $sample.Size -ge 64KB
		Assert-LfsPair $sample $Label $expected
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
			$extra.GIT_TRACE = "$sandbox/lfs-preview.log"
		}
		# SourceGit's preview can publish the new object before staging it.
		# Change the size so a stat check cannot clean the file first.
		$edit = New-LfsSample $base.Name ($base.Size + 137)
		$actual = Invoke-LfsGit $preview $extra -PassThru
		if ($mode -eq 'declined') {
			if (![File]::ReadAllText($extra.GIT_TRACE).Contains('fastgit-lfs: clean stream')) {
				throw 'Expected LFS to request the original diff bytes'
			}
			$extra.Remove('GIT_TRACE')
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
	$before = Get-Stats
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
	[void][Directory]::CreateDirectory("$repo/assets dir")
	$format = [DriveInfo]::new([Path]::GetPathRoot($repo)).DriveFormat
	$refs = $format -eq 'ReFS'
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
	$commit = '-c', 'user.name=Test', '-c', 'user.email=a@test.invalid',
		'commit', '-qm', 'Track LFS fixtures'
	$random = [Random]::new(218)
	Test-LfsInputs
	foreach ($enabled in $true, $false) {
		$mode = if ($enabled) { 'default' } else { 'FASTGIT_LFS_COW=0' }
		$extra = @{}
		if (!$enabled) { $extra.FASTGIT_LFS_COW = '0' }
		# File, stream, file on one process. The last file exercises
		# a tail outside either ReFS cluster size.
		$name = "assets dir/$([char]0x6570) $([char]0x636e).bin"
		$samples = @(
			New-LfsSample $name 64KB
			New-LfsSample 'middle.bin' (64KB - 1)
			New-LfsSample 'sample.bin' (4MB + 137)
		)
		$add = @('add', '--', '.gitattributes') + $samples.Name
		$checkout = @('checkout', '--') + $samples.Name
		$null = Invoke-LfsGit $add $extra
		foreach ($sample in $samples) {
			$clone = $enabled -and $sample.Size -ge 64KB
			Assert-LfsPair $sample "$mode add" $clone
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
			if ($Git) {
				Test-Checkout 'stock' $false @{} $Git
			}
			foreach ($sample in $samples) {
				[File]::Delete($sample.Work)
			}
			$skip = @{ GIT_LFS_SKIP_SMUDGE = '1' }
			$null = Invoke-LfsGit $checkout $skip
			foreach ($sample in $samples) {
				$ptr = [File]::ReadAllText($sample.Work)
				if ($ptr -cne $sample.Pointer) {
					throw 'Skip-smudge changed a pointer'
				}
			}
			$null = Invoke-LfsGit @('lfs', 'checkout')
			foreach ($sample in $samples) {
				Assert-LfsPair $sample 'lfs checkout' $true
			}
		}
		$fsck = 'lfs', 'fsck', '--objects', '--pointers', 'HEAD'
		$null = Invoke-LfsGit $fsck
		if (Invoke-LfsGit @('status', '--porcelain=v1')) {
			throw "$mode left a dirty tree"
		}
		if ($enabled) { Test-StatusClean }
	}
	Test-DiffClean
	$store = 'local store'
	$null = Invoke-LfsGit @('config', 'lfs.storage', $store)
	$custom = New-LfsSample 'sample.bin' (64KB + 19) $store
	$null = Invoke-LfsGit @('add', '--', $custom.Name)
	Assert-LfsPair $custom 'custom store add' $true
	[File]::Delete($custom.Work)
	$null = Invoke-LfsGit @('checkout', '--', $custom.Name)
	Assert-LfsPair $custom 'custom store checkout' $true
	if ($failures.Count) { throw ($failures -join '; ') }
	Write-Host "Portable LFS data and isolation checks passed on $format."
} finally {
	Remove-TestSandbox @($repo)
}
