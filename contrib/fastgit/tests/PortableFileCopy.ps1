#requires -Version 7.2
using namespace System.IO

param(
	[Parameter(Mandatory)][string]$Root,
	[Parameter(Mandatory)][string]$Git
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
Add-Type -Path "$PSScriptRoot/LfsCowBlocks.cs"
$Git = (Get-Item -LiteralPath $Git).FullName
$portable = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
$utf8 = [Text.Encoding]::UTF8
$sandbox = New-TestSandbox
$repo = "$sandbox/pack source"
$stage = 'ls-files', '--stage', '-v', '-z'

function Get-FileIdentity([string]$Path) {
	$stream = [File]::OpenRead($Path)
	try { [Convert]::ToHexString([FastGit.Tests.LfsCowBlocks]::FileId($stream)) }
	finally { $stream.Dispose() }
}

function Assert-CopyTrace([string]$Trace, [long]$Size, [bool]$Clone) {
	# Only one large source. Small files and hard links must not try CoW.
	$data = @([File]::ReadLines($Trace) | Where-Object { $_.Contains('"cow/') } |
		ConvertFrom-Json | Where-Object {
			$_.event -eq 'data' -and $_.category -eq 'fastgit' -and !$_.sid.Contains('/')
		})
	if (!$Size -and !$data.Count) { return }
	if (!$Size -or $data.Count -ne 2 -or $data[0].key -cne 'cow/bytes' -or
		[long]$data[0].value -ne $Size -or $data[1].key -cne 'cow/cloned') {
		throw "Unexpected whole-file copy events in $Trace ($Size bytes)"
	}
	$cloned = [long]$data[1].value
	$whole = if ($Clone) { $Size - $Size % $cluster } else { 0 }
	if ($cloned -lt $whole -or $cloned -gt $Size -or (!$Clone -and $cloned)) {
		throw "Expected $whole complete bytes shared in $Trace, got $cloned"
	}
}

function Test-Clone([string]$Case, [hashtable]$Extra = @{}) {
	$dir = "$sandbox/$Case"
	[void][Directory]::CreateDirectory($dir)
	$linked = $Case -eq 'linked'
	$command = 'clone', '--local'
	if (!$linked) { $command += '--no-hardlinks' }
	$command += '--no-checkout', '../pack source', 'dst'
	if ($Case -eq 'stock') { return Invoke-Program $Git $command $dir }
	$trace = "$dir/clone.jsonl"
	$writer = $null
	try {
		if ($Case -eq 'busy') {
			$writer = [File]::Open($pack.FullName, 'Open', 'Write', 'ReadWrite, Delete')
		}
		$result = Invoke-Program $portable $command $dir ($Extra + @{ GIT_TRACE2_EVENT = $trace })
	} finally {
		if ($writer) { $writer.Dispose() }
	}
	Assert-ProgramEqual $result $stock "$Case clone"
	$bytes = if ($Case -in 'copy', 'busy') { $pack.Length } else { 0 }
	$clone = $refs -and $Case -eq 'copy'
	Assert-CopyTrace $trace $bytes $clone
	$admin = "$dir/dst/.git"
	$reference = "$sandbox/stock/dst/.git"
	foreach ($path in $admin, $reference) {
		if ([File]::Exists("$path/index") -or [File]::Exists("$path/index.lock") -or
			[File]::Exists("$path/../item")) { throw "Unexpected checkout in $path" }
	}
	foreach ($name in 'HEAD', 'refs/heads/main', "objects/pack/$($pack.Name)",
		"objects/pack/$($idx.Name)") {
		$target = "$admin/$name"
		if ((Get-FileHash -LiteralPath $target).Hash -cne (Get-FileHash -LiteralPath "$reference/$name").Hash) {
			throw "$Case clone differs from Git for $name"
		}
		if (!$name.StartsWith('objects/')) { continue }
		$source = "$repo/.git/$name"
		if (((Get-FileIdentity $source) -ceq (Get-FileIdentity $target)) -ne $linked) {
			throw "Unexpected hard link state for $Case $name"
		}
		if (!$linked -and [File]::GetLastWriteTimeUtc($target) -ne [File]::GetLastWriteTimeUtc("$reference/$name")) {
			throw "$Case clone changed the timestamp of $name"
		}
	}
	if ($refs -and !$linked) {
		# Flush the read-only source only after testing Git's normal pack mode.
		$pack.IsReadOnly = $false
		$shared = [FastGit.Tests.LfsCowBlocks]::SharedBytes($pack.FullName,
			"$admin/objects/pack/$($pack.Name)", $cluster)
		$expected = if ($clone) { $pack.Length - $pack.Length % $cluster } else { 0 }
		if ($shared -ne $expected) { throw "$Case shared $shared of $expected bytes" }
	}
}

try {
	[void][Directory]::CreateDirectory($repo)
	$format = [DriveInfo]::new([Path]::GetPathRoot($sandbox)).DriveFormat
	$refs = $format -eq 'ReFS'
	$cluster = [FastGit.Tests.LfsCowBlocks]::ClusterSize($sandbox)
	[File]::WriteAllText("$sandbox/empty.config", @'
[user]
	name = Test
	email = a@test.invalid
[core]
	autocrlf = false
[pack]
	compression = 0
'@)
	$null = Invoke-Program $Git @('init', '-q', '-b', 'main')
	# Pad the index without materializing a thousand worktree files.
	[File]::WriteAllText("$repo/item", 'base')
	$oid = $utf8.GetString((Invoke-Program $Git @('hash-object', '-w', 'item')).Stdout).Trim()
	$names = foreach ($i in 0..1023) { "pad/$($i.ToString('D4'))" }
	$entries = foreach ($name in @('item') + $names) { "100644 $oid`t$name`n" }
	$null = Invoke-Program $Git @('update-index', '--index-info') -StdinBytes $utf8.GetBytes(($entries -join ''))
	$null = Invoke-Program $Git @('update-index', '--skip-worktree', '--stdin') -StdinBytes $utf8.GetBytes(($names -join "`n"))
	$null = Invoke-Program $Git @('commit', '-qm', 'base')
	$base = [File]::ReadAllBytes("$repo/.git/index")
	if ($base.Length -lt 64KB) { throw 'Stash index too small for CoW' }

	[File]::WriteAllText("$repo/item", 'staged')
	$null = Invoke-Program $Git @('add', 'item')
	$payload = [byte[]]::new(128KB + 137)
	[Random]::new(533).NextBytes($payload)
	$payload[0] = 0
	[File]::WriteAllBytes("$repo/item", $payload)
	$stash = $utf8.GetString((Invoke-Program $Git @('stash', 'create')).Stdout).Trim()
	$null = Invoke-Program $Git @('update-ref', 'refs/stash', $stash)
	$null = Invoke-Program $Git @('repack', '-adq')
	$pack = Get-ChildItem -LiteralPath "$repo/.git/objects/pack" -Filter '*.pack'
	$idx = Get-Item -LiteralPath ([Path]::ChangeExtension($pack.FullName, 'idx'))
	if ($pack.Length -lt 64KB -or !($pack.Length % $cluster) -or $idx.Length -ge 64KB) {
		throw 'Expected one non-aligned pack and a small pack index'
	}
	$indexHash = (Get-FileHash -LiteralPath "$repo/.git/index").Hash
	$packHash = (Get-FileHash -LiteralPath $pack.FullName).Hash
	$stock = Test-Clone stock
	Test-Clone linked
	Test-Clone copy
	Test-Clone disabled @{ FASTGIT_COW = '0' }
	if ($refs) {
		Test-Clone busy
		Test-Clone bypass @{ FASTGIT_BYPASS = '1' }
	}

	# Start from identical indexes and apply to each fresh clone exactly once.
	$expected = Invoke-Program $Git $stage
	$command = 'stash', 'apply', '--index', '-q', $stash
	foreach ($case in 'stock', 'copy') {
		$dir = "$sandbox/$case/dst"
		[File]::WriteAllText("$dir/item", 'base')
		[File]::WriteAllBytes("$dir/.git/index", $base)
		if ($case -eq 'stock') {
			$want = Invoke-Program $Git $command $dir
		} else {
			$trace = "$sandbox/stash.jsonl"
			$got = Invoke-Program $portable $command $dir @{ GIT_TRACE2_EVENT = $trace }
			Assert-ProgramEqual $got $want "$command"
			Assert-CopyTrace $trace $base.Length $refs
		}
		Assert-ProgramEqual (Invoke-Program $Git $stage $dir) $expected "$case stash index"
		if ([File]::Exists("$dir/.git/index.lock") -or [Directory]::GetFiles("$dir/.git", 'index.stash.*').Length -or
			(Get-FileHash -LiteralPath "$dir/item").Hash -cne (Get-FileHash -LiteralPath "$repo/item").Hash) {
			throw "$case stash did not restore the unstaged bytes or left temporary index files"
		}
	}
	$copy = "$sandbox/copy/dst/.git/objects/pack/$($pack.Name)"
	$stream = [File]::OpenWrite($copy)
	try { $stream.WriteByte(0) } finally { $stream.Dispose() }
	if ((Get-FileHash -LiteralPath $copy).Hash -ceq $packHash -or
		(Get-FileHash -LiteralPath $pack.FullName).Hash -cne $packHash -or
		(Get-FileHash -LiteralPath "$repo/.git/index").Hash -cne $indexHash -or [File]::Exists("$repo/.git/index.lock")) {
		throw 'The clone did not isolate writes or the source index changed'
	}
	Write-Host "Whole-file clone and stash checks passed on $format ($($pack.Length) byte pack)."
} finally {
	Remove-TestSandbox @("$sandbox/copy/dst")
}
