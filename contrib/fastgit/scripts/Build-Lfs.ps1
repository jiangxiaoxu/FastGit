#Requires -Version 7.0
using namespace System.IO

# Rebuild the bundled Git LFS from pinned archives and local patches.
[CmdletBinding()]
param(
	[string] $SdkRoot,
	[string] $PortableRoot,
	[switch] $Test,
	[switch] $Offline
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if (!$IsWindows) { throw 'Use PowerShell 7 on Windows.' }
$names = & "$PSScriptRoot/Get-PackageNames.ps1"
$artifacts = [Path]::GetFullPath("$PSScriptRoot/../../../artifacts")
if (!$SdkRoot) { $SdkRoot = "$artifacts/sdk/git-sdk-x86_64-minimal" }
if (!$PortableRoot) {
	$PortableRoot = "$artifacts/portable-base/Portable$($names.SourceRoot)"
}
$msgfmt = [Path]::GetFullPath("$SdkRoot/ucrt64/bin/msgfmt.exe", $PWD.Path)
$git = [Path]::GetFullPath("$PortableRoot/ucrt64/bin/git.exe", $PWD.Path)
if (![File]::Exists($msgfmt) -or ![File]::Exists($git)) {
	throw 'Run Prepare-Portable.ps1 or check -SdkRoot and -PortableRoot.'
}
$patchDir = "$PSScriptRoot/../lfs"
$patches = Get-ChildItem -LiteralPath $patchDir -File -Filter '*.patch' |
	Sort-Object Name
if (!$patches) { throw 'Missing Git LFS patches in contrib/fastgit/lfs.' }

$lfsTag = 'v3.8.1'
$goTag = 'go1.27.3'
$lfsSha = '8C25DF445C8CB818846D851CCEEF653333C90EB638F7F2AC4D5BA2DB70CD1830'
$goSha = 'F26081F438319757F8A1B46D7D0B2C5EC7583D4038E485E0AA725CFDE7885FFF'
$exeSha = '83B7BA66215E696414FA49462D0DB2DA4F4CF15C7BEBD42F0B189FA04866999D'
$infoSha = 'FBD5F0441B698EAB2541842CF43D7737804CC70F6D720A3AA9775947466430AE'
$rsrcSha = '4A1F17E289DEC94B49610F74B467C7E2053332E856A8766EC8C3E7C3D39AF04F'
$cache = [Directory]::CreateDirectory("$artifacts/lfs").FullName
$stage = Join-Path $cache ([Path]::GetRandomFileName())
# Go on Windows treats brackets in //go:embed paths as glob syntax.
$sourceRoot = $stage
if ($cache.IndexOfAny([char[]]'[]') -ge 0) {
	$temp = [Path]::GetTempPath()
	$sourceRoot = [Path]::TrimEndingDirectorySeparator($temp)
}
$source = Join-Path $sourceRoot ([Path]::GetRandomFileName())
$goRoot = "$cache/$goTag"
$go = "$goRoot/bin/go.exe"
$tar = "$env:SystemRoot/System32/tar.exe"

# The four archives are the complete set of extra offline inputs. Check
# the same digest for downloaded files and user-supplied cache entries.
function Get-Archive($Url, $Name, $Hash) {
	$file = "$cache/$Name"
	$path = $file
	if (![File]::Exists($file)) {
		if ($Offline) { throw "Missing offline input $file" }
		$path = "$stage/$Name"
		Write-Host "Downloading $Url"
		Invoke-WebRequest -Uri $Url -OutFile $path -MaximumRetryCount 2
	}
	$actual = (Get-FileHash -LiteralPath $path).Hash
	if ($actual -ne $Hash) {
		throw "Bad SHA256 for $Name. Expected $Hash, got $actual."
	}
	if ($path -ne $file) { [File]::Move($path, $file) }
	return $file
}

function Get-ToolSource($Repo, $Tag, $Hash) {
	$name = [Path]::GetFileName($Repo)
	$url = "https://proxy.golang.org/github.com/$Repo/@v/$Tag.zip"
	Get-Archive $url "$name-$Tag.zip" $Hash
}

# Isolate Git from the enclosing checkout and Go from user settings.
$start = [Diagnostics.ProcessStartInfo]::new()
$start.UseShellExecute = $false
$start.WorkingDirectory = $stage
$child = $start.Environment
foreach ($key in @($child.Keys)) {
	if ($key -match '^(GO|GIT_)') { [void]$child.Remove($key) }
}
$child['GIT_CEILING_DIRECTORIES'] = $sourceRoot
$child['GIT_CONFIG_NOSYSTEM'] = '1'
$child['GIT_CONFIG_GLOBAL'] = 'NUL'
$child['PATH'] = "$stage;$goRoot/bin;$env:SystemRoot/System32"
$child['APPDATA'] = $stage
$child['CGO_ENABLED'] = '0'
$child['GOARCH'] = 'amd64'
$child['GOENV'] = 'off'
$child['GOWORK'] = 'off'
$child['GOPROXY'] = 'off'
$child['GOTOOLCHAIN'] = 'local'
$child['GOTMPDIR'] = $stage
$child['GOPATH'] = "$stage/gopath"
$child['GOCACHE'] = "$cache/gocache"
$child['GOFLAGS'] = '-buildvcs=false -trimpath'

function Invoke-Build([string] $Program) {
	$start.FileName = $Program
	$start.ArgumentList.Clear()
	foreach ($item in $args) { $start.ArgumentList.Add($item) }
	$process = [Diagnostics.Process]::Start($start)
	try {
		$process.WaitForExit()
		if ($process.ExitCode) {
			throw "$Program $args failed ($($process.ExitCode))"
		}
	} finally {
		$process.Dispose()
	}
}

if ([Path]::GetDirectoryName($stage) -ne $cache -or
    [Path]::GetDirectoryName($source) -ne $sourceRoot) {
	throw "Unexpected staging path $stage"
}
[void][Directory]::CreateDirectory($stage)
try {
	[void][Directory]::CreateDirectory($source)
	$url = "https://github.com/git-lfs/git-lfs/releases/download/$lfsTag"
	$name = "git-lfs-vendor-$lfsTag.tar.gz"
	$lfs = Get-Archive "$url/$name" $name $lfsSha
	$name = "$goTag.windows-amd64.zip"
	$tools = Get-Archive "https://go.dev/dl/$name" $name $goSha
	$info = Get-ToolSource josephspurrier/goversioninfo v1.7.0 $infoSha
	$rsrc = Get-ToolSource akavel/rsrc v0.10.2 $rsrcSha

	if (![Directory]::Exists($goRoot)) {
		Invoke-Build $tar -xf $tools -C $stage
		[Directory]::Move("$stage/go", $goRoot)
	}
	if ((Get-FileHash -LiteralPath $go).Hash -ne $exeSha) {
		throw "Bad SHA256 for $go. Check the extracted toolchain."
	}
	$tool = [Directory]::CreateDirectory("$stage/info").FullName
	[void][Directory]::CreateDirectory("$stage/rsrc")
	Invoke-Build $tar -xf $lfs --strip-components=1 -C $source
	Invoke-Build $tar -xf $info --strip-components=3 -C $tool
	Invoke-Build $tar -xf $rsrc --strip-components=3 -C "$stage/rsrc"
	$start.WorkingDirectory = $source
	foreach ($patch in $patches) {
		Invoke-Build $git apply --whitespace=error-all $patch.FullName
	}

	# Build the resource generator with only its pinned local dependency.
	$replace = '-replace=github.com/akavel/rsrc=../rsrc'
	Invoke-Build $go -C $tool mod edit $replace
	$exe = "$stage/goversioninfo.exe"
	$cmd = './cmd/goversioninfo'
	Invoke-Build $go -C $tool build -mod=readonly -o $exe $cmd
	[void][Directory]::CreateDirectory("$source/po/build")
	Invoke-Build $msgfmt -o po/build/es.mo po/es.po
	Invoke-Build $go generate -mod=vendor . ./commands ./tr
	if ($Test) {
		$child['PATH'] += ";$PortableRoot/cmd"
		$child['HOME'] = $stage
		$child['TMP'] = $stage
		$child['TEMP'] = $stage
		$cases = 'TestFastGit|TestFilterProcessScanner|' +
			'TestCopyWithCallback'
		Invoke-Build $go test -mod=vendor -count=1 -run $cases `
			./git ./commands ./lfs ./tools github.com/git-lfs/gitobj/v2/pack
		return
	}

	$config = 'github.com/git-lfs/git-lfs/v3/config'
	$flags = "-s -w -X $config.GitCommit=a662a6db " +
		"-X $config.Vendor=FastGit/$($names.Tag)"
	$exe = "$stage/git-lfs.exe"
	Invoke-Build $go build -mod=vendor -ldflags $flags -o $exe .
	[File]::Move("$source/LICENSE.md", "$cache/LICENSE.md", $true)
	[File]::Move($exe, "$cache/git-lfs.exe", $true)
	Write-Host "Built $cache/git-lfs.exe"
} finally {
	if ([Directory]::Exists($source)) {
		[Directory]::Delete($source, $true)
	}
	[Directory]::Delete($stage, $true)
}
