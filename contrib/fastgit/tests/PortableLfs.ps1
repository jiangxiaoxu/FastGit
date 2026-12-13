#requires -Version 7.2
param([Parameter(Mandatory)][string]$Root)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Commands.ps1"
$Root = (Get-Item -LiteralPath $Root).FullName
$git = (Get-Item -LiteralPath "$Root/cmd/git.exe").FullName
$sandbox = New-TestSandbox
$repo = "$sandbox/source with spaces"
$clone = "$sandbox/fresh clone"
$bare = Join-Path $sandbox 'remote.git'
$isolated = @{
	PATH = "$Root\cmd;$([Environment]::SystemDirectory);$env:SystemRoot"
	USERPROFILE = $sandbox
	APPDATA = $sandbox
	LOCALAPPDATA = $sandbox
	TEMP = $sandbox
	TMP = $sandbox
}

function Invoke-PortableGit([string[]]$Arguments, [string]$Directory = $repo) {
	$result = Invoke-Program $git $Arguments $Directory $isolated
	[Text.Encoding]::UTF8.GetString($result.Stdout)
}

function Assert-CloneStatus([string]$Expected) {
	$query = @('--no-optional-locks', 'status', '--porcelain=v1', '-z')
	$result = Invoke-Program $git $query $clone $isolated
	$actual = [Text.Encoding]::UTF8.GetString($result.Stdout)
	if ($actual -cne $Expected -or $result.Stderr.Length) {
		$errorText = [Text.Encoding]::UTF8.GetString($result.Stderr)
		throw "Expected [$Expected], got [$actual] $errorText"
	}
}

function Get-CloneStats {
	$query = @('fastgit', 'stats', '--json')
	$stats = Invoke-PortableGit $query $clone | ConvertFrom-Json
	if (!$stats.running) { throw 'No daemon after status' }
	$relative = [IO.Path]::GetRelativePath($Root, $stats.git)
	if ([IO.Path]::IsPathRooted($relative) -or $relative -like '..\*') {
		throw "Unexpected daemon Git path: $($stats.git)"
	}
	$stats
}

try {
	[void][IO.Directory]::CreateDirectory($repo)
	$version = (Invoke-PortableGit @('lfs', 'version')).Trim()
	if ($version -cnotmatch '^git-lfs/3\.8\.1(\s|$)') {
		throw "Unexpected Git LFS version: $version"
	}
	$null = Invoke-PortableGit @('init', '-q', '-b', 'main')
	$null = Invoke-PortableGit @('config', 'user.name', 'FastGit Test')
	$null = Invoke-PortableGit @('config', 'user.email', 'a@test.invalid')
	$null = Invoke-PortableGit @('lfs', 'install', '--local')
	$null = Invoke-PortableGit @('lfs', 'track', '*.bin')

	$bytes = [byte[]]::new(65537)
	[Random]::new(73).NextBytes($bytes)
	$bytes[0] = 0
	[IO.File]::WriteAllBytes("$repo/sample.bin", $bytes)
	$hash = Get-FileHash -LiteralPath "$repo/sample.bin" -Algorithm SHA256
	$oid = $hash.Hash.ToLowerInvariant()
	$null = Invoke-PortableGit @('add', '.gitattributes', 'sample.bin')
	$null = Invoke-PortableGit @('commit', '-qm', 'Track LFS data')
	$pointer = "version https://git-lfs.github.com/spec/v1`n" +
		"oid sha256:$oid`nsize $($bytes.Length)`n"
	$blob = Invoke-PortableGit @('cat-file', 'blob', 'HEAD:sample.bin')
	if ($blob -cne $pointer) { throw 'Incorrect committed LFS pointer' }

	# Exercise the pre-push hook and the standalone file transfer adapter.
	$remote = [uri]::new($bare).AbsoluteUri
	$null = Invoke-PortableGit @('init', '--bare', '-b', 'main', $bare)
	$null = Invoke-PortableGit @('remote', 'add', 'origin', $remote)
	$null = Invoke-PortableGit @('push', '-q', 'origin', 'main')
	$argsClone = @('clone', '-q', '--no-checkout', $remote, $clone)
	$null = Invoke-PortableGit $argsClone $sandbox
	$null = Invoke-PortableGit @('lfs', 'install', '--local') $clone
	$null = Invoke-PortableGit @('checkout', '-q', '-f', 'main') $clone
	$file = "$clone/sample.bin"
	if ((Get-FileHash -LiteralPath $file).Hash -cne $hash.Hash) {
		throw 'LFS smudge did not restore the original bytes'
	}

	Assert-CloneStatus ''
	$before = Get-CloneStats
	Assert-CloneStatus ''
	$after = Get-CloneStats
	if ($after.pid -ne $before.pid -or $after.hits -le $before.hits) {
		throw 'Repeated LFS worktree status did not hit the cache'
	}
	[IO.File]::AppendAllText($file, 'changed')
	Assert-CloneStatus " M sample.bin`0"
	$null = Invoke-PortableGit @('checkout', '--', 'sample.bin') $clone
	Assert-CloneStatus ''
	if ((Get-FileHash -LiteralPath $file).Hash -cne $hash.Hash) {
		throw 'Checkout did not restore the original bytes'
	}
	if ([IO.FileInfo]::new("$sandbox/empty.config").Length) {
		throw 'Local LFS installation changed the global config'
	}
	Write-Host "Portable LFS passed. $version"
} finally {
	# Use the same isolated PATH for shutdown as for status.
	foreach ($dir in $clone, $repo) {
		if (![IO.Directory]::Exists("$dir/.git")) { continue }
		try {
			$null = Invoke-PortableGit @('fastgit', 'stop') $dir
		} catch {
			Write-Warning "Failed to stop daemon in $dir. $_"
		}
	}
	Remove-TestSandbox @()
}
