#requires -Version 7.2
# Download adapter and FSMonitor hook for PortableLfsSparse.ps1.
param([switch]$Scan)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Switch-IndexParent([string]$Sandbox) {
	[IO.Directory]::Move("$Sandbox/P", "$Sandbox/Pold")
	[IO.Directory]::Move("$Sandbox/Q", "$Sandbox/P")
}

if ($Scan) {
	Switch-IndexParent $env:GATE_SANDBOX
	[Console]::Write("frozen`0")
	exit 0
}

$init = [Console]::ReadLine() | ConvertFrom-Json
if ($init.event -cne 'init' -or $init.operation -cne 'download') { throw 'Expected LFS download init' }
[Console]::WriteLine('{}')

$request = [Console]::ReadLine() | ConvertFrom-Json
$data = Get-Item -LiteralPath $env:GATE_DATA
if ($request.event -cne 'download' -or $request.oid -cne $data.Name -or $request.size -ne $data.Length) {
	throw 'Unexpected LFS download request'
}

# Selection has finished for this path, but LFS cannot yet have expanded it.
if ($env:GATE_REDIRECT) {
	[IO.File]::WriteAllText($env:GATE_GITFILE, "gitdir: $env:GATE_REDIRECT`n")
} elseif ($env:GIT_INDEX_FILE) {
	Switch-IndexParent $data.DirectoryName
} else {
	git.exe update-index --cacheinfo "100644,$env:GATE_BLOB,live.bin"
	if ($LASTEXITCODE) { throw 'Could not restage live.bin during download' }
}
$reply = @{ event = 'complete'; oid = $request.oid; path = $data.FullName }
[Console]::WriteLine(($reply | ConvertTo-Json -Compress))
$end = [Console]::ReadLine() | ConvertFrom-Json
if ($end.event -cne 'terminate') { throw 'Expected end of LFS download' }
