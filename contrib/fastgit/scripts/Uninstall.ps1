#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $BinDirectory = (Join-Path $env:LOCALAPPDATA 'FastGit\bin'),
    [switch] $NoPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\Install.Common.ps1"

$installation = Get-FastGitInstallation $BinDirectory
if (-not [IO.File]::Exists($installation.Manifest)) {
    Write-Host "FastGit is not installed in $BinDirectory"
    return
}
$ownsPath = $installation.Record.pathState -ne 'None'
if ($ownsPath -and $NoPath) {
    throw 'This installation added a user PATH entry. Run Uninstall.ps1 without -NoPath to remove it.'
}
if ($installation.Installed) {
    try {
        [IO.File]::Delete($installation.Exe)
    } catch {
        throw "Cannot remove $($installation.Exe). If in use, run 'fastgit self stop' in each active worktree and retry. $_"
    }
}
if ($ownsPath) { Update-FastGitUserPath $installation -Remove }
[IO.File]::Delete($installation.Manifest)
Write-Host "Uninstalled $($installation.Exe)"
