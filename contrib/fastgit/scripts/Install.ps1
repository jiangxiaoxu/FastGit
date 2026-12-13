#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $SourceDirectory = (Join-Path $PSScriptRoot '..\artifacts\publish'),
    [string] $BinDirectory = (Join-Path $env:LOCALAPPDATA 'FastGit\bin'),
    [switch] $NoPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot\Install.Common.ps1"

$source = Join-Path $SourceDirectory 'fastgit.exe'
if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
    throw "Missing $source. Run 'just publish' first."
}
if (-not $NoPath -and $BinDirectory.Contains(';')) { throw 'A PATH directory cannot contain a semicolon.' }
$installation = Get-FastGitInstallation $BinDirectory
$exe = $installation.Exe
[void][IO.Directory]::CreateDirectory($installation.Record.directory)

# 在同一目录准备新版本. 写入安装记录失败时恢复旧程序.
$temp = "$exe.$([guid]::NewGuid()).tmp"
$backup = "$temp.bak"
try {
    [IO.File]::Copy((Get-Item -LiteralPath $source).FullName, $temp)
    $hash = (Get-FileHash -LiteralPath $temp -Algorithm SHA256).Hash
    if (-not $installation.Installed -or $hash -ne $installation.Record.sha256) {
        try {
            if ($installation.Installed) {
                [IO.File]::Replace($temp, $exe, $backup)
            } else {
                [IO.File]::Move($temp, $exe)
            }
        } catch {
            throw "Cannot install $exe. If in use, run 'fastgit self stop' in each active worktree and retry. $_"
        }
        try {
            $installation.Record.sha256 = $hash
            Save-FastGitInstallation $installation
        } catch {
            if ($installation.Installed) { [IO.File]::Move($backup, $exe, $true) } else { [IO.File]::Delete($exe) }
            throw
        }
        if ($installation.Installed) { [IO.File]::Delete($backup) }
    }
} finally {
    [IO.File]::Delete($temp)
}
if (-not $NoPath) { Update-FastGitUserPath $installation }
Write-Host "Installed $exe"
