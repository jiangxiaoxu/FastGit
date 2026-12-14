#Requires -Version 7.0
# Keep the root git.exe for debugging. Only strip the distribution copy.
[CmdletBinding()]
param(
	[string] $SdkRoot,
	[string] $PortableRoot,
	[ValidateRange('Positive')][int] $Jobs =
		[Math]::Min(15, [Environment]::ProcessorCount),
	[switch] $NoStrip
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Use PowerShell 7 on Windows.' }
$root = [IO.Path]::GetFullPath("$PSScriptRoot/../../..")
$artifacts = "$root/artifacts"
$names = & "$PSScriptRoot/Get-PackageNames.ps1"
$version = $names.GitVersion
if (!$SdkRoot) {
	$SdkRoot = "$artifacts/sdk/git-sdk-x86_64-minimal"
}
if (!$PortableRoot) {
	$PortableRoot = "$artifacts/portable-base/Portable$($names.SourceRoot)"
}
$sdk = [IO.Path]::GetFullPath($SdkRoot, $PWD.Path)
$base = [IO.Path]::GetFullPath($PortableRoot, $PWD.Path)
$bin = Join-Path $sdk 'ucrt64/bin'
$usr = Join-Path $sdk 'usr/bin'
$bash = Join-Path $usr 'bash.exe'
$reference = "$base/ucrt64/bin/git.exe"
if (![IO.File]::Exists($bash) -or ![IO.File]::Exists($reference)) {
	throw 'Run Prepare-Portable.ps1 or check -SdkRoot and -PortableRoot.'
}
if ([Diagnostics.FileVersionInfo]::GetVersionInfo($reference).ProductVersion -ne
	$version) {
	throw "Expected PortableGit $version at $base"
}

# The minimal SDK omits objdump. Read PE imports without loading the DLLs.
function Get-PeImports([string] $Image) {
	$pe = [Reflection.PortableExecutable.PEReader]::new(
		[IO.File]::OpenRead($Image))
	try {
		$table = $pe.PEHeaders.PEHeader.ImportTableDirectory
		if (!$table.Size) { return }
		$rva = $table.RelativeVirtualAddress
		$entries = $pe.GetSectionData($rva).GetReader()
		# Name is the fourth DWORD in IMAGE_IMPORT_DESCRIPTOR.
		for ($i = 12; $i -lt $table.Size; $i += 20) {
			$entries.Offset = $i
			$name = $entries.ReadInt32()
			if (!$name) { break }
			$reader = $pe.GetSectionData($name).GetReader()
			while ($reader.ReadByte()) {}
			$length = $reader.Offset - 1
			$reader.Offset = 0
			$reader.ReadUTF8($length)
		}
	} finally {
		$pe.Dispose()
	}
}

function Assert-Runtime([string] $Image, [string] $Dir, [hashtable] $Seen) {
	$system = [Environment]::SystemDirectory
	foreach ($dll in Get-PeImports $Image) {
		if ($Seen[$dll] -or $dll -match '^(api|ext)-ms-win-') {
			continue
		}
		$Seen[$dll] = $true
		$path = Join-Path $Dir $dll
		if ([IO.File]::Exists($path)) {
			Assert-Runtime $path $Dir $Seen
		} elseif (![IO.File]::Exists("$system/$dll")) {
			throw "PortableGit lacks $path required by $Image"
		}
	}
}

$start = [Diagnostics.ProcessStartInfo]::new($bash)
$start.WorkingDirectory = $root
$start.UseShellExecute = $false
$start.Environment['MSYSTEM'] = 'UCRT64'
# Keep build-machine paths out of portable version and prefix strings.
$start.Environment['MSYS2_ARG_CONV_EXCL'] =
	'-DSHELL_PATH=;-DFALLBACK_RUNTIME_PREFIX='
$start.Environment['PATH'] = "$bin;$usr;$env:PATH"
$start.ArgumentList.Add('-c')
$start.ArgumentList.Add(
	# A fixed GIT_VERSION does not by itself refresh the source commit.
	"make -j$Jobs -W version-def.h.in NO_RUST=1 " +
	"FASTGIT=1 GIT_VERSION=$version git.exe git-merge-one-file")
$process = [Diagnostics.Process]::Start($start)
try {
	$process.WaitForExit()
	if ($process.ExitCode) { throw "make failed ($($process.ExitCode))" }
} finally {
	$process.Dispose()
}

$git = Join-Path $root 'git.exe'
$native = [IO.Directory]::CreateDirectory("$artifacts/native").FullName
$output = Join-Path $native 'git.exe'
$temp = "$output.$([guid]::NewGuid()).tmp"
try {
	if ($NoStrip) {
		[IO.File]::Copy($git, $temp)
	} else {
		& "$bin/strip.exe" -o $temp $git
		$code = $LASTEXITCODE
		if ($code) { throw "strip failed ($code)" }
	}
	foreach ($dir in 'bin', 'libexec/git-core') {
		Assert-Runtime $temp "$base/ucrt64/$dir" @{}
	}
	[IO.File]::Move($temp, $output, $true)
	Write-Host "Built $output"
} finally {
	[IO.File]::Delete($temp)
}
