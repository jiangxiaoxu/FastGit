#requires -Version 7.2
param([Parameter(Mandatory)][string]$Path)

$ErrorActionPreference = 'Stop'
Add-Type -Path "$PSScriptRoot/FastGit.Tests/TraceAudit.cs"
try {
	$audit = [FastGit.TraceAudit]::Read([IO.File]::ReadLines((Get-Item -LiteralPath $Path).FullName))
} catch {
	[Console]::Error.WriteLine('Cannot read the Trace2 event file.')
	exit 2
}
$audit | ConvertTo-Json -Compress
exit $audit.ExitCode
