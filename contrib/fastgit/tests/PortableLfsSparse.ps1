#requires -Version 7.2
using namespace System.IO
param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$git = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$Exe = "$Root/ucrt64/libexec/fastgit/fastgit-daemon.exe"
$sandbox = New-TestSandbox
$repo = "$sandbox/selection"
$isolated = @{
	PATH = "$Root\cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
}

function Invoke-SelectionGit([string[]]$Arguments, [string]$Stdin = '') {
	$result = Invoke-Program $git $Arguments $repo $isolated ([Text.Encoding]::UTF8.GetBytes($Stdin))
	[Text.Encoding]::UTF8.GetString($result.Stdout)
}

function Assert-LfsFailure([string]$Command, [string]$Pattern) {
	$result = Invoke-Program $git @('lfs', $Command) $repo $isolated -ExpectedExit -1
	$message = [Text.Encoding]::UTF8.GetString($result.Stderr)
	if (!$result.ExitCode -or $message -notmatch $Pattern) {
		throw "Expected lfs $Command failure matching [$Pattern], got $($result.ExitCode) $message"
	}
}

function Invoke-TransferGate([string]$Pattern, [string]$Redirect = '', [switch]$SwapParent) {
	# The custom adapter owns the only missing object until after the index change.
	[File]::Delete($object)
	[File]::WriteAllText($live, $pointer)
	[File]::WriteAllText("$sandbox/$oid", $media)
	$gate = $isolated + @{
		GATE_SCRIPT = "$PSScriptRoot/LfsTransferGate.ps1"
		GATE_DATA = "$sandbox/$oid"
		GATE_BLOB = $blobs[0]
		GATE_GITFILE = "$repo/.git"
		GATE_REDIRECT = $Redirect
	}
	if ($SwapParent) { $gate.GIT_INDEX_FILE = "$sandbox/P/index" }
	$origin = [uri]::new([Path]::GetFullPath($store)).AbsoluteUri
	$pull = '-c', "remote.origin.url=$origin", '-c', 'lfs.standalonetransferagent=gate',
		'-c', 'lfs.customtransfer.gate.concurrent=false',
		'-c', "lfs.customtransfer.gate.path=$($PSHOME.Replace('\', '/'))/pwsh.exe",
		'-c', 'lfs.customtransfer.gate.args=-NoProfile -NonInteractive -File "$GATE_SCRIPT"',
		'lfs', 'pull', '--include=live.bin', 'origin'
	$result = Invoke-Program $git $pull $repo $gate -ExpectedExit -1
	$message = [Text.Encoding]::UTF8.GetString($result.Stderr)
	if (!$result.ExitCode -or $message -notmatch $Pattern -or
		[File]::ReadAllText($live) -cne $media) {
		throw "Expected pull to expand live.bin and report [$Pattern], got $($result.ExitCode) $message"
	}
}

try {
	[void][Directory]::CreateDirectory($repo)
	$store = "$sandbox/git-A".Replace('\', '/')
	$null = Invoke-SelectionGit @('init', '-q', '-b', 'main', '--separate-git-dir', $store)
	$null = Invoke-SelectionGit @('lfs', 'install', '--local')
	[File]::WriteAllText("$repo/.gitattributes", "*.bin filter=lfs -text`n")
	foreach ($stage in 1..3) {
		[File]::WriteAllText("$repo/$stage.bin", "content$stage-" * 520)
	}
	$null = Invoke-SelectionGit @('add', '--', '.gitattributes', '1.bin', '2.bin', '3.bin')
	$null = Invoke-SelectionGit @('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
		'commit', '-qm', 'LFS stages')
	$blobs = (Invoke-SelectionGit @('ls-files', '--format=%(objectname)', '--', '*.bin')).Trim() -split "`n"
	$pointer = Invoke-SelectionGit @('cat-file', 'blob', $blobs[2])
	$media = [File]::ReadAllText("$repo/3.bin")
	$live = "$repo/live.bin"

	# A new entry has no cached stat data. Allow reads but prevent the final index rename.
	$null = Invoke-SelectionGit @('update-index', '--index-info') "100644 $($blobs[2])`tlive.bin`n"
	$index = "$store/index"
	$before = (Get-FileHash -LiteralPath $index).Hash
	$held = [File]::Open($index, 'Open', 'Read', 'Read')
	try {
		Assert-LfsFailure checkout 'updating the Git index|update-index|write new index'
	} finally {
		$held.Dispose()
	}
	if ([File]::ReadAllText($live) -cne $media -or (Get-FileHash -LiteralPath $index).Hash -cne $before) {
		throw 'Expected checkout to expand live.bin and fail only at index publication'
	}

	# An old sender cannot identify the scanned index, even with a matching entry.
	$refresh = 'update-index', '-q', '--unmerged', '--refresh', '-z', '--stdin'
	$guard = $isolated + @{ FASTGIT_LFS_INDEX = '1' }
	$legacy = [Text.Encoding]::UTF8.GetBytes("100644,$($blobs[2]),live.bin`0")
	$result = Invoke-Program $git $refresh $repo $guard $legacy -ExpectedExit 128
	if ([Text.Encoding]::UTF8.GetString($result.Stderr) -notmatch 'incompatible Git LFS index protocol' -or
		(Get-FileHash -LiteralPath $index).Hash -cne $before) {
		throw 'Expected rejection of a legacy LFS index refresh without changing the index'
	}

	$entries = foreach ($stage in 1..3) {
		"100644 $($blobs[$stage - 1]) $stage`tchosen.bin`n"
	}
	$null = Invoke-SelectionGit @('update-index', '--index-info') ($entries -join '')
	$chosen = "$repo/chosen.bin"
	[File]::WriteAllText($chosen, $pointer)
	$stageQuery = 'ls-files', '--stage', '-z'
	$stages = Invoke-SelectionGit $stageQuery
	foreach ($command in 'checkout', 'pull', 'export') {
		if ($command -eq 'export') {
			$null = Invoke-SelectionGit @('lfs', 'checkout', '--to', 'out', '--theirs', 'chosen.bin')
			if ([File]::ReadAllText("$repo/out") -cne $media) { throw 'Incorrect stage 3 export' }
		} elseif ($command -eq 'checkout') {
			$null = Invoke-SelectionGit @('lfs', 'checkout', 'chosen.bin')
		} else {
			[File]::WriteAllText($live, $pointer)
			$null = Invoke-SelectionGit @('lfs', $command)
			if ([File]::ReadAllText($live) -cne $media) { throw "lfs $command skipped live.bin" }
		}
		if ([File]::ReadAllText($chosen) -cne $pointer -or (Invoke-SelectionGit $stageQuery) -cne $stages) {
			throw "LFS $command changed the conflict or staged entries"
		}
	}

	# A failed export must not replace an existing destination with a pointer.
	$oid = [regex]::Match($pointer, 'oid sha256:([0-9a-f]{64})').Groups[1].Value
	$object = "$store/lfs/objects/$($oid.Substring(0,2))/$($oid.Substring(2,2))/$oid"
	[File]::Delete($object)
	[File]::WriteAllText("$repo/out", 'previous export')
	$export = 'lfs', 'checkout', '--to', 'out', '--theirs', 'chosen.bin'
	$result = Invoke-Program $git $export $repo $isolated -ExpectedExit -1
	if (!$result.ExitCode -or !$result.Stderr.Length -or [File]::ReadAllText("$repo/out") -cne 'previous export' -or
		(Invoke-SelectionGit $stageQuery) -cne $stages) {
		throw 'Missing stage 3 media changed an existing export or the index'
	}

	# Identical entries cannot authorize a refresh of a different index.
	$other = "$sandbox/git-B".Replace('\', '/')
	Copy-Item -LiteralPath $store -Destination $other -Recurse -Force
	$before = (Get-FileHash -LiteralPath $index).Hash
	if ((Get-FileHash -LiteralPath "$other/index").Hash -cne $before) { throw 'Expected identical indexes' }
	[File]::SetAttributes("$repo/.git", [FileAttributes]::Normal)
	try {
		Invoke-TransferGate 'LFS index target changed' -Redirect $other
		if ([File]::ReadAllText("$repo/.git") -cne "gitdir: $other`n" -or
			(Get-FileHash -LiteralPath $index).Hash -cne $before -or
			(Get-FileHash -LiteralPath "$other/index").Hash -cne $before) {
			throw 'LFS pull changed the redirected gitfile or one of the indexes'
		}
	} finally {
		[File]::WriteAllText("$repo/.git", "gitdir: $store`n")
	}

	# The explicit index path stays the same while its parent directory changes.
	foreach ($dir in 'P', 'Q') {
		[void][Directory]::CreateDirectory("$sandbox/$dir")
		[File]::Copy($index, "$sandbox/$dir/index")
	}
	Invoke-TransferGate 'LFS index target changed' -SwapParent
	if ((Get-FileHash -LiteralPath "$sandbox/Pold/index").Hash -cne $before -or
		(Get-FileHash -LiteralPath "$sandbox/P/index").Hash -cne $before) {
		throw 'LFS pull changed an index after its parent directory was replaced'
	}

	# This time swap the same directories inside repo_read_index, before
	# ls-files has had a chance to advertise its target to the LFS scanner.
	[Directory]::Move("$sandbox/Pold", "$sandbox/Q")
	$scan = $isolated + @{
		GIT_INDEX_FILE = "$sandbox/P/index"
		FASTGIT_LFS_SPARSE = '1'
		FASTGIT_LFS_INDEX = '2'
		GATE_SANDBOX = $sandbox
		GATE_SCRIPT = "$PSScriptRoot/LfsTransferGate.ps1"
		GATE_PWSH = "$PSHOME/pwsh.exe"
	}
	$cmd = '-c', 'core.fsmonitor="$GATE_PWSH" -NoProfile -NonInteractive -File "$GATE_SCRIPT" -Scan',
		'-c', 'core.fsmonitorHookVersion=2', 'ls-files', '--cached', '--exclude-standard', '--sparse', '-z',
		"--format=%(objectmode) %(objecttype) %(objectname) %(objectsize)`t%(path)", ':(top,attr:filter=lfs)'
	$result = Invoke-Program $git $cmd $repo $scan -ExpectedExit 128
	if ($result.Stdout.Length -or ![File]::Exists("$sandbox/Pold/index") -or
		[Text.Encoding]::UTF8.GetString($result.Stderr) -notmatch 'LFS index target changed during scan') {
		throw 'The LFS scan failed to reject a parent replacement before publishing its header'
	}

	Invoke-TransferGate 'index entry changed.*live\.bin'
	$restaged = $stages.Replace("100644 $($blobs[2]) 0`tlive.bin`0", "100644 $($blobs[0]) 0`tlive.bin`0")
	if ($restaged -ceq $stages -or (Invoke-SelectionGit $stageQuery) -cne $restaged) {
		throw 'LFS pull failed to preserve the concurrent stage or changed unrelated entries'
	}

	$missing = '1' * $blobs[0].Length
	$null = Invoke-SelectionGit @('update-index', '--index-info') "100644 $missing`tzz-missing.bin`n"
	Assert-LfsFailure checkout 'git ls-files'
} finally {
	Remove-TestSandbox @($repo)
}
Write-Host 'Portable LFS selection and error checks passed.'
