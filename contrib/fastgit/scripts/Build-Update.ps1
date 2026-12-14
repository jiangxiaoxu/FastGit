#Requires -Version 7.0
using namespace System.Diagnostics
using namespace System.IO
using namespace System.IO.Compression

[CmdletBinding()]
param(
	[Parameter(Mandatory)][string] $SetupRoot,
	[Parameter(Mandatory)][ValidateCount(16, 16)][string[]] $Files
)

$ErrorActionPreference = 'Stop'
$SetupRoot = [Path]::GetFullPath($SetupRoot, $PWD.ProviderPath)
$tree = Join-Path $SetupRoot 'tree'
$iss = Join-Path $SetupRoot 'installer'
$names = & "$PSScriptRoot/Get-PackageNames.ps1"
$tag = $names.Tag

# Match the PE metadata required by UpdatePackage on the next upgrade.
$bin = Join-Path $tree 'ucrt64/bin'
foreach ($path in "$tree/cmd/git.exe", "$bin/git.exe") {
	$git = [FileVersionInfo]::GetVersionInfo($path)
	if ($git.ProductName -cne 'Git' -or $git.ProductVersion -cne $names.GitVersion) {
		throw "Expected Git $($names.GitVersion) at $path"
	}
}
$lfs = [FileVersionInfo]::GetVersionInfo("$bin/git-lfs.exe")
if ($lfs.ProductName -cne 'Git Large File Storage (LFS)' -or
    $lfs.ProductVersion -cne '3.8.1') {
	throw "Expected Git LFS 3.8.1 at $bin/git-lfs.exe"
}
$client = [FileVersionInfo]::GetVersionInfo("$bin/fastgit-client.dll")
$daemon = [FileVersionInfo]::GetVersionInfo(
	"$tree/ucrt64/libexec/fastgit/fastgit-daemon.exe")
if ($client.ProductName -cne 'fastgit-client' -or $daemon.ProductName -cne 'FastGit' -or
    $client.FileVersion -cne "$tag.0" -or $daemon.FileVersion -cne "$tag.0" -or
    $client.ProductVersion -cne $daemon.ProductVersion -or
    $client.ProductVersion.Split('+')[0] -cne $tag) {
	throw "Unexpected component versions for FastGit $tag. " +
		"client $($client.ProductVersion), daemon $($daemon.ProductVersion)."
}

# Reuse the verified installer payload without shipping another Git base.
$payload = Join-Path $SetupRoot 'payload.zip'
$zip = [ZipFile]::Open($payload, 'Create')
try {
	foreach ($name in ($Files + 'ReleaseNotes.html')) {
		$base = if ($name -ceq 'ReleaseNotes.html') { $iss } else { $tree }
		$file = Get-Item -LiteralPath "$base/$name"
		if (!$file.Length -or $file.Length -ge 100MB) {
			throw "Invalid update entry size for $name"
		}
		[void][ZipFileExtensions]::CreateEntryFromFile(
			$zip, $file.FullName, $name)
	}
} finally {
	$zip.Dispose()
}
$digest = (Get-FileHash -LiteralPath $payload).Hash
$publish = Join-Path $SetupRoot 'update'
Push-Location -LiteralPath "$PSScriptRoot/.."
try {
	& dotnet publish src/FastGit.Update/FastGit.Update.csproj -c Release `
		-r win-x64 '-p:PublishAot=true' "-p:UpdatePayload=$payload" `
		"-p:UpdateDigest=$digest" "-p:UpdateGitVersion=$($names.GitVersion)" `
		--artifacts-path "$SetupRoot/managed" `
		-o $publish --nologo
	if ($LASTEXITCODE) { throw "Update publish failed ($LASTEXITCODE)" }
} finally {
	Pop-Location
}

$exe = Join-Path $publish 'fastgit-update.exe'
$label = & $exe --version
if ($LASTEXITCODE -or ($label -join "`n") -cne "FastGit Update $tag") {
	throw "Unexpected updater version. $label"
}
$verified = & $exe --verify
if ($LASTEXITCODE -or ($verified -join "`n") -cne
	"FastGit Update $tag`nPayload SHA256: $digest") {
	throw "Embedded update payload verification failed. $verified"
}
[File]::Copy($exe, "$iss/fastgit-update.exe")
