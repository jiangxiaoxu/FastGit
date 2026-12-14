#Requires -Version 7.0
using namespace System.IO
using namespace System.IO.Compression
using namespace System.Diagnostics

[CmdletBinding()]
param(
	[string] $Dist = "$PSScriptRoot/../../../artifacts/dist",
	[string] $CacheRoot = "$PSScriptRoot/../../../artifacts/gfw-installer"
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Use PowerShell 7 on Windows.' }
$names = & "$PSScriptRoot/Get-PackageNames.ps1"
$gitVersion = $names.GitVersion
$version = $names.FileVersion
$Dist = [Path]::GetFullPath($Dist, $PWD.ProviderPath)
$CacheRoot = [Path]::GetFullPath($CacheRoot, $PWD.ProviderPath)
$archive = $names.Portable
$installer = $names.Installer
$manifest = Join-Path $Dist $names.Checksums
$lines = [File]::ReadAllLines($manifest)
$record = '^[a-fA-F0-9]{64}  ' + [regex]::Escape($archive) + '$'
$entry = @($lines -cmatch $record)
if ($entry.Count -ne 1) {
	throw "Expected one SHA256 entry for $archive in $manifest"
}
$zip = Join-Path $Dist $archive
if ((Get-FileHash -LiteralPath $zip).Hash -ne $entry[0].Substring(0, 64)) {
	throw "SHA256 mismatch for $zip"
}

# Query the packaged Git without importing the builder's Git configuration.
function Invoke-ReleaseGit([string[]] $Arguments) {
	$start = [ProcessStartInfo]::new("$portable/cmd/git.exe")
	$start.UseShellExecute = $false
	$start.RedirectStandardOutput = $true
	$start.WorkingDirectory = $portable
	foreach ($key in @($start.Environment.Keys -like 'GIT_*')) {
		[void]$start.Environment.Remove($key)
	}
	$start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
	$start.Environment['GIT_CONFIG_GLOBAL'] = 'NUL'
	$start.Environment['GIT_DIR'] = "$portable/.git/missing"
	$start.Environment['FASTGIT_BYPASS'] = '1'
	foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
	$process = [Process]::Start($start)
	try {
		$output = $process.StandardOutput.ReadToEnd()
		$process.WaitForExit()
		if ($process.ExitCode) { throw "git $Arguments failed" }
		$output.TrimEnd() -split '\r?\n'
	} finally {
		$process.Dispose()
	}
}

function Copy-ReleasePayload {
	# The fingerprint order is shared with Package-Portable.ps1.
	$daemon = 'ucrt64/libexec/fastgit/fastgit-daemon'
	$components = 'ucrt64/bin/git.exe', 'ucrt64/bin/fastgit-client.dll',
		"$daemon.exe", 'ucrt64/bin/git-lfs.exe'
	$fingerprint = "$daemon.build"
	$hashes = [File]::ReadAllLines("$portable/$fingerprint")
	$gitCore = 'ucrt64/libexec/git-core/git.exe'
	$files = $components + $fingerprint + @(
		'ucrt64/libexec/git-core/git-merge-one-file'
		'usr/share/fastgit/source.zip'
		'usr/share/fastgit/COPYING'
		'usr/share/fastgit/lfs/LICENSE.md'
		'usr/share/fastgit/lfs/git-lfs-vendor-v3.8.1.tar.gz'
		'usr/share/fastgit/dotnet/LICENSE.TXT'
		'usr/share/fastgit/dotnet/THIRD-PARTY-NOTICES.TXT'
	)
	$guide = & "$PSScriptRoot/Get-UpdateGuide.ps1"
	foreach ($file in $guide.Paths) {
		$bytes = [File]::ReadAllBytes("$portable/$file")
		$text = [Text.Encoding]::UTF8.GetString($bytes)
		if (!$guide.Text.Equals($text)) {
			throw "Unexpected update command in $archive at $file"
		}
	}
	$files += $guide.Paths
	foreach ($file in ($files + $gitCore)) {
		$source = Get-Item -LiteralPath "$portable/$file"
		if (!$source.Length) { throw "Empty release file: $file" }
		$target = Join-Path $tree $file
		[void][Directory]::CreateDirectory(
			[Path]::GetDirectoryName($target))
		[File]::Copy($source.FullName, $target, $true)
	}
	[File]::Copy("$portable/README.portable",
		"$tree/usr/share/fastgit/README.md")
	$expected = $hashes + $hashes[0]
	$paths = foreach ($name in ($components + $gitCore)) {
		Join-Path $tree $name
	}
	$actual = (Get-FileHash -LiteralPath $paths).Hash
	if (($expected -join ',') -ne ($actual -join ',')) {
		throw "Mismatched binaries in $archive"
	}
	# The updater recreates Git's aliases from the verified primary.
	$files + 'usr/share/fastgit/README.md'
}

# Match the UCRT64 release.sh file list. PortableGit creates extra DLL
# copies and links in its own post-install step. Inno creates them itself.
function Write-FileList {
	$skip = @(
		'bin\git.exe', 'bin\sh.exe', 'bin\bash.exe'
		'etc\gitconfig', 'etc\package-versions.txt'
		'etc\post-install\13-copy-dlls.post'
		'usr\share\git\git-for-windows.ico', 'usr\share\git\git.ico'
		'LICENSE.txt', 'README.portable', 'post-install.bat'
	)
	$files = foreach ($path in [Directory]::EnumerateFiles(
		$tree, '*', 'AllDirectories')) {
		$name = [Path]::GetRelativePath($tree, $path)
		if ($name -in $skip) { continue }
		if ($name -like 'ucrt64\libexec\git-core\*.dll') { continue }
		$name
	}
	[array]::Sort($files, [StringComparer]::Ordinal)
	$flags = 'Flags: replacesameversion restartreplace'
	$normal = "$flags; AfterInstall: DeleteFromVirtualStore"
	$bash = 'Source: "ucrt64\share\git\compat-bash.exe"'
	$list = @(
		'Source: "{#SourcePath}\fastgit-update.exe"; Flags: dontcopy solidbreak'
		'Source: "ucrt64\bin\blocked-file-util.exe"; Flags: dontcopy solidbreak'
		'Source: "{#SourcePath}\package-versions.txt"; ' +
			"DestDir: {app}\etc; $normal"
		'Source: "{#SourcePath}\..\ReleaseNotes.css"; ' +
			"DestDir: {app}\usr\share\git; $normal"
		'Source: "cmd\git.exe"; DestDir: {app}\bin; ' + $normal
		"$bash; DestName: bash.exe; DestDir: {app}\bin; $normal"
		"$bash; DestName: sh.exe; DestDir: {app}\bin; $normal"
		'Source: "{#SourcePath}\..\post-install.bat"; ' +
			"DestName: post-install.bat; DestDir: {app}; $flags"
		foreach ($name in $files) {
			$dir = [Path]::GetDirectoryName($name)
			if ($dir) { $dir = '\' + $dir }
			'Source: "' + $name + '"; DestDir: {app}' +
				$dir + '; ' + $normal
		}
	)
	[File]::WriteAllLines("$iss/file-list.iss", [string[]]$list)
}

# Match the installer features of this Git for Windows release. The
# system gitconfig is generated by the wizard, including optional LFS.
function Write-ReleaseConfig {
	$build = @(Invoke-ReleaseGit @('version', '--build-options'))
	$tag = $names.Tag
	if ($build[0] -cne "git version $gitVersion (FastGit $tag)" -or
	    $build -cnotcontains 'feature: worktree-accelerator') {
		throw "Unexpected Git build in $archive. Found $($build[0])"
	}
	$branch = Invoke-ReleaseGit @('var', 'GIT_DEFAULT_BRANCH')
	$config = Invoke-ReleaseGit @(
		'config', '--file', "$tree/etc/gitconfig", '--list'
	)
	$keys = '^(diff\.astextplain\.|filter\.lfs\.|http\.sslcainfo$)'
	$lfs = "WizardIsComponentSelected('gitlfs') And "
	$defines = @(
		"#define APP_VERSION '$version'"
		"#define FASTGIT_VERSION '$tag'"
		"#define FILENAME_VERSION '$version'"
		"#define MINGW_BITNESS 'ucrt64'"
		'#define SOURCE_DIR "' + $tree + '"'
		"#define ETC_GITCONFIG_DIR 'etc'"
		"#define INSTALLER_FILENAME_SUFFIX '64-bit'"
		"#define GIT_VERSION '$($build[0])'"
		"#define DEFAULT_BRANCH_NAME '$branch'"
		'#define WITH_SCALAR 1'
		if ($build -contains 'feature: fsmonitor--daemon') {
			'#define WITH_EXPERIMENTAL_BUILTIN_FSMONITOR 1'
		}
		'[Code]'
		'function GitSystemConfigSet(Key,Value:String):Boolean; ' +
			'forward;'
		'function SetSystemConfigDefaults():Boolean;'
		'begin'
		'    Result:=True;'
		foreach ($line in $config) {
			$key, $value = $line.Split('=', 2)
			if ($key -notmatch $keys) { continue }
			if ($line.Contains("'")) {
				throw "Unsupported gitconfig value: $line"
			}
			$test = '    if '
			if ($key -like 'filter.lfs.*') { $test += $lfs }
			$test + "not GitSystemConfigSet('$key','$value') then"
			'        Result:=False;'
		}
		'end;'
		'#define HAVE_SET_SYSTEM_CONFIG_DEFAULTS 1'
		'function DeleteOpenSSHFiles():Boolean;'
		'var AppDir:String;'
		'begin'
		"    AppDir:=ExpandConstant('{app}');"
		'    Result:=True;'
		# The OpenSSH package does not own ssh-pageant.
		foreach ($file in $openSsh) {
			"    if not DeleteFile(AppDir+'\$file') then"
			'        Result:=False;'
		}
		'end;'
		'#define DELETE_OPENSSH_FILES 1'
	)
	[File]::WriteAllLines("$iss/config.iss", [string[]]$defines,
		[Text.UTF8Encoding]::new($true))
}

function Publish-Setup {
	$files = [ordered]@{
		(Join-Path $Dist $installer) = $exe
		(Join-Path $Dist $names.Update) = "$iss/fastgit-update.exe"
	}
	$updated = $lines
	$records = foreach ($target in $files.Keys) {
		$name = [Path]::GetFileName($target)
		$hash = (Get-FileHash -LiteralPath $files[$target]).Hash
		$record = '  ' + [regex]::Escape($name) + '$'
		$updated = @($updated -cnotmatch $record)
		"$($hash.ToLowerInvariant())  $name"
	}
	[File]::WriteAllText($sums, (($updated + $records) -join "`n") + "`n")
	# Keep a verified copy for the isolated installation tests only.
	$probe = [Directory]::CreateDirectory(
		"$PSScriptRoot/../../../artifacts/managed/update").FullName
	$files["$probe/payload.zip"] = "$root/payload.zip"
	$files[$manifest] = $sums

	# Replace each file on the same volume, publishing the manifest last.
	# Keep the old files until all replacements have succeeded.
	$published = @()
	$suffix = '.' + [Path]::GetFileName($stage)
	try {
		foreach ($target in $files.Keys) {
			[File]::Move($files[$target], "$target$suffix.tmp")
		}
		foreach ($target in $files.Keys) {
			if ([File]::Exists($target)) {
				[File]::Replace("$target$suffix.tmp", $target,
					"$target$suffix.bak")
			} else {
				[File]::Move("$target$suffix.tmp", $target)
			}
			$published += $target
		}
	} catch {
		foreach ($target in $published) {
			if ([File]::Exists("$target$suffix.bak")) {
				[File]::Move("$target$suffix.bak", $target, $true)
			} else {
				[File]::Delete($target)
			}
		}
		throw
	} finally {
		foreach ($target in $files.Keys) { [File]::Delete("$target$suffix.tmp") }
	}
	foreach ($target in $published) { [File]::Delete("$target$suffix.bak") }
	$records
}

# Use a clean extraction of the published ZIP, never its unpacked test tree.
$parent = [Directory]::CreateDirectory(
	"$PSScriptRoot/../../../artifacts/setup-build").FullName
$stage = Join-Path $parent ([Path]::GetRandomFileName())
if ([Path]::GetDirectoryName($stage) -ne $parent -or
    [Directory]::Exists($stage)) {
	throw "Unexpected setup build path $stage"
}
$portable = Join-Path $stage 'portable'
$root = Join-Path $stage 'build'
$tree = Join-Path $root 'tree'
$iss = Join-Path $root 'installer'
$exe = Join-Path $stage "Git-$version-64-bit.exe"
$sums = Join-Path $stage 'SHA256SUMS'
[void][Directory]::CreateDirectory($stage)
try {
	[ZipFile]::ExtractToDirectory($zip, $portable)
	[File]::SetAttributes("$portable/etc/mtab", 'System')
	[void][Directory]::CreateDirectory($root)
	& (Join-Path $PSScriptRoot 'Prepare-Setup.ps1') `
		-CacheRoot $CacheRoot -PortableRoot $portable -OutputRoot $root
	$payload = @(Copy-ReleasePayload)
	$openSsh = @(
		'etc\ssh\moduli', 'etc\ssh\ssh_config', 'etc\ssh\sshd_config'
		'usr\bin\scp.exe', 'usr\bin\sftp.exe', 'usr\bin\ssh.exe'
		'usr\bin\ssh-add.exe', 'usr\bin\ssh-agent.exe'
		'usr\bin\ssh-copy-id', 'usr\bin\ssh-keygen.exe'
		'usr\bin\ssh-keyscan.exe', 'usr\lib\ssh\sftp-server.exe'
		'usr\lib\ssh\ssh-keysign.exe', 'usr\lib\ssh\ssh-sk-helper.exe'
		'usr\lib\ssh\ssh-pkcs11-helper.exe'
		'usr\share\licenses\openssh\LICENCE'
	)
	$required = @(
		'cmd/git.exe', 'cmd/scalar.exe', 'usr/bin/bash.exe'
		'ucrt64/bin/git-lfs.exe', 'ucrt64/bin/wintoast.exe'
		'ucrt64/bin/blocked-file-util.exe'
		'ucrt64/share/git/builtins.txt'
		'ucrt64/share/git/edit-git-bash.exe'
		'ucrt64/share/git/compat-bash.exe'
		'etc/post-install/01-devices.post'
		'etc/post-install/03-mtab.post'
		'etc/post-install/06-windows-files.post'
	)
	foreach ($name in ($required + $openSsh)) {
		if (![File]::Exists("$tree/$name")) {
			throw "Incomplete installer tree. Missing $name"
		}
	}
	Write-ReleaseConfig
	& "$PSScriptRoot/Build-Update.ps1" -SetupRoot $root -Files $payload
	Write-FileList
	& (Join-Path $PSScriptRoot 'Customize-Setup.ps1') -InstallerRoot $iss
	& "$iss/InnoSetup/ISCC.exe" /Q "/O$stage" "$iss/install.iss"
	$code = $LASTEXITCODE
	if ($code) { throw "Inno Setup compilation failed ($code)" }
	if (!(Get-Item -LiteralPath $exe).Length) {
		throw "Empty installer at $exe"
	}

	Publish-Setup
} finally {
	[Directory]::Delete($stage, $true)
}
