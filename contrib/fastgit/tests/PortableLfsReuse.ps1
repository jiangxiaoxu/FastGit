#requires -Version 7.2
using namespace System.IO
using namespace System.Text

param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
if ([DriveInfo]::new([Path]::GetPathRoot([Path]::GetTempPath())).DriveFormat -ne 'ReFS') {
	Write-Output 'Skipping LFS clean reuse: the test directory requires ReFS.'
	return
}
$Root = (Get-Item -LiteralPath $Root).FullName
$Exe = "$Root/cmd/git.exe"
Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
public static class ReplaceLfsFile {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool MoveFileEx(string source, string target, uint flags);
}
'@
$sandbox = New-TestSandbox
$repo = "$sandbox/LFS clean"
$isolated = @{
	PATH = "$Root\cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
}
$traced = $isolated + @{ GIT_TRACE = '1' }

function Get-MediaPath([string]$Oid) {
	"$repo/.git/lfs/objects/$($Oid.Substring(0, 2))/$($Oid.Substring(2, 2))/$Oid"
}

function Assert-CleanTrace([string]$Log, [string]$Event, [int]$Size, [int]$Expected) {
	$count = [regex]::Matches($Log, "fastgit-lfs: clean ($Event)=$Size\b").Count
	if ($count -ne $Expected) {
		throw "Expected $Expected $Event for $Size bytes, got $count"
	}
}

try {
	[void][Directory]::CreateDirectory($repo)
	$null = Invoke-Program $Exe @('init', '-q', '-b', 'main') $repo $isolated
	$null = Invoke-Program $Exe @('lfs', 'install', '--local') $repo $isolated
	[File]::WriteAllText("$repo/.gitattributes", "*.bin filter=lfs diff=lfs merge=lfs -text`n")
	$names = 'unchanged.bin', 'edited.bin', 'replaced.bin', 'missing.bin', 'renamed.bin'
	foreach ($name in $names) { [File]::WriteAllText("$repo/$name", 'base') }
	# A direct add only consumes existing observations. It must not start
	# the service just to record a file that has already been staged.
	$initialSize = 1MB + $names.Count
	[File]::WriteAllBytes("$repo/$($names[0])", [byte[]]::new($initialSize))
	$initial = Invoke-Program $Exe (@('add', '--', '.gitattributes') + $names) $repo $traced
	$log = [Encoding]::UTF8.GetString($initial.Stderr)
	if ($log.Contains('trace git-lfs: exec: git rev-parse --is-bare-repository')) {
		throw 'The LFS filter repeated worktree discovery'
	}
	Assert-CleanTrace $log 'cloned|copy' $initialSize 1
	Assert-CleanTrace $log 'cached|reused' $initialSize 0
	if ((Get-Stats $repo $Exe).running) { throw 'Direct add started the clean service' }

	# Distinct lengths identify each path in a single pair of traced commands.
	$random = [Random]::new(610)
	$files = for ($i = 0; $i -lt $names.Count; $i++) {
		$name = $names[$i]
		$data = [byte[]]::new(1MB + $i)
		$random.NextBytes($data)
		$work = "$repo/$name"
		[File]::WriteAllBytes($work, $data)
		[pscustomobject]@{
			Name = $name
			Work = $work
			Size = $data.Length
			Mtime = [File]::GetLastWriteTimeUtc($work)
			Oid = (Get-FileHash -LiteralPath $work).Hash.ToLowerInvariant()
		}
	}
	$preview = 'diff', '--no-color', '--no-ext-diff', '--full-index', '--patch',
		'--ignore-cr-at-eol', '--unified=4', '--'
	# A preview that triggers a worktree rebuild cannot obtain a clean
	# lease. It must still produce the correct pointer through Git LFS.
	$trace = "$sandbox/cold.jsonl".Replace('\', '/')
	$cold = Invoke-Program $Exe ($preview + $names[0]) $repo ($traced + @{ GIT_TRACE2_EVENT = $trace })
	Assert-RebuildTrace $trace
	Assert-CleanTrace ([Encoding]::UTF8.GetString($cold.Stderr)) 'cached|reused' $files[0].Size 0
	if (![Encoding]::UTF8.GetString($cold.Stdout).Contains("+oid sha256:$($files[0].Oid)")) {
		throw 'The native cold preview returned the wrong LFS pointer'
	}
	Assert-InitialRebuild (Get-Stats $repo $Exe -Wait -Environment $isolated)
	$diff = Invoke-Program $Exe ($preview + $names) $repo $traced
	$log = [Encoding]::UTF8.GetString($diff.Stderr)
	$patch = [Encoding]::UTF8.GetString($diff.Stdout)
	if ($log.Contains('fastgit-lfs: clean stream')) { throw 'Unexpected stream during preview' }
	foreach ($item in $files) {
		Assert-CleanTrace $log 'cloned|copy' $item.Size 1
		Assert-CleanTrace $log 'cached' $item.Size 1
		if (!$patch.Contains("+oid sha256:$($item.Oid)")) { throw "Wrong preview for $($item.Name)" }
	}

	# A read lease must neither block exclusive writers nor prevent deletion.
	$edit = $files[1]
	$handle = [File]::Open($edit.Work, 'Open', 'ReadWrite', 'None')
	try {
		$byte = $handle.ReadByte()
		$handle.Position = 0
		$handle.WriteByte($byte -bxor 1)
	} finally { $handle.Dispose() }
	$replace = $files[2]
	[File]::Delete($replace.Work)
	[File]::WriteAllBytes($replace.Work, [byte[]]::new($replace.Size))
	$rename = $files[4]
	$temp = "$repo/save.tmp"
	[File]::WriteAllBytes($temp, [byte[]]::new($rename.Size))
	[File]::SetLastWriteTimeUtc($temp, $rename.Mtime)
	# MOVEFILE_REPLACE_EXISTING must succeed while the old file is watched.
	if (![ReplaceLfsFile]::MoveFileEx($temp, $rename.Work, 1)) {
		throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
	}
	foreach ($item in $edit, $replace, $rename) {
		if ($item -ne $rename) { [File]::SetLastWriteTimeUtc($item.Work, $item.Mtime) }
		$oid = (Get-FileHash -LiteralPath $item.Work).Hash.ToLowerInvariant()
		if ($oid -ceq $item.Oid -or [File]::GetLastWriteTimeUtc($item.Work) -ne $item.Mtime) {
			throw "Could not prepare same-length edit for $($item.Name)"
		}
		$item.Oid = $oid
	}
	$missing = Get-MediaPath $files[3].Oid
	if (![File]::Exists($missing)) { throw 'Diff did not publish the LFS object' }
	# Break only the media lease. The source, both IDs, lengths and times
	# still match, but staging must not accept the damaged object.
	$index = (Get-FileHash -LiteralPath "$repo/.git/index").Hash
	$stamp = [File]::GetLastWriteTimeUtc($missing)
	$handle = [File]::Open($missing, 'Open', 'ReadWrite', 'None')
	try {
		$byte = $handle.ReadByte()
		$handle.Position = 0
		$handle.WriteByte($byte -bxor 1)
	} finally { $handle.Dispose() }
	[File]::SetLastWriteTimeUtc($missing, $stamp)
	$bad = Invoke-Program $Exe @('add', '--', $files[3].Name) $repo $traced -ExpectedExit 128
	$log = [Encoding]::UTF8.GetString($bad.Stderr)
	Assert-CleanTrace $log 'reused' $files[3].Size 0
	if (!$log.Contains($files[3].Oid) -or !$log.Contains('has SHA-256') -or
		(Get-FileHash -LiteralPath "$repo/.git/index").Hash -cne $index -or
		(Get-FileHash -LiteralPath $files[3].Work).Hash -ine $files[3].Oid) {
		throw 'Damaged LFS media was not rejected cleanly'
	}
	[File]::Delete($missing)

	$add = Invoke-Program $Exe (@('add', '--') + $names) $repo $traced
	$log = [Encoding]::UTF8.GetString($add.Stderr)
	if (!$log.Contains("fastgit-lfs: media reused=$($files[0].Size)")) {
		throw 'Unchanged source and media were not reused together'
	}
	$queries = ($names | ForEach-Object { ":$_`n" }) -join ''
	$batch = Invoke-Program $Exe @('cat-file', '--batch') $repo $isolated ([Encoding]::UTF8.GetBytes($queries))
	$blobs = [Encoding]::UTF8.GetString($batch.Stdout)
	foreach ($item in $files) {
		$hit = $item.Name -eq 'unchanged.bin'
		Assert-CleanTrace $log 'reused' $item.Size ([int]$hit)
		Assert-CleanTrace $log 'cached' $item.Size 0
		Assert-CleanTrace $log 'cloned|copy' $item.Size ([int](!$hit))
		$pointer = "version https://git-lfs.github.com/spec/v1`noid sha256:$($item.Oid)`nsize $($item.Size)`n"
		$pattern = '\A[0-9a-f]+ blob ' + $pointer.Length + "\n" + [regex]::Escape($pointer) + "\n"
		$entry = [regex]::Match($blobs, $pattern)
		if (!$entry.Success -or
			(Get-FileHash -LiteralPath $item.Work).Hash -ine $item.Oid -or
			(Get-FileHash -LiteralPath (Get-MediaPath $item.Oid)).Hash -ine $item.Oid) {
			throw "Incorrect staged pointer, working data or media for $($item.Name)"
		}
		$blobs = $blobs.Substring($entry.Length)
	}
	if ($blobs.Length) { throw 'Unexpected extra batch output' }
	Write-Host 'LFS diff-to-add reuse and invalidation passed on ReFS.'
} finally {
	Remove-TestSandbox @($repo)
}
