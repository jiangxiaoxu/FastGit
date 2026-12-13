# 安装和卸载共用的所有权记录. 只按调用方指定的目录操作, 不从记录中加载任意文件路径.
function Get-FastGitInstallation([string] $BinDirectory) {
    if (-not $IsWindows -or -not [IO.Path]::IsPathFullyQualified($BinDirectory)) {
        throw 'FastGit requires Windows and an absolute -BinDirectory.'
    }
    $directory = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($BinDirectory))
    $exe = Join-Path $directory 'fastgit.exe'
    $manifest = Join-Path $directory '.fastgit-install.json'
    $installed = [IO.File]::Exists($exe)
    if ([IO.File]::Exists($manifest)) {
        $record = [IO.File]::ReadAllText($manifest) | ConvertFrom-Json
        if ($record.schema -cne 'FastGit.Install/1' -or
            -not $directory.Equals($record.directory, [StringComparison]::OrdinalIgnoreCase) -or
            $record.sha256 -notmatch '^[0-9a-f]{64}$' -or $record.pathState -cnotin 'None', 'Created', 'Appended') {
            throw "Invalid FastGit installation record: $manifest"
        }
        if ($installed) {
            try {
                $hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
            } catch {
                throw "Cannot verify $exe. If in use, run 'fastgit self stop' in each active worktree and retry. $_"
            }
            if ($hash -ne $record.sha256) {
                throw "Refusing to modify an executable changed outside this installer: $exe"
            }
        }
    } else {
        if ($installed) { throw "Refusing to modify an unmanaged executable: $exe" }
        $record = [pscustomobject]@{
            schema = 'FastGit.Install/1'
            directory = $directory
            sha256 = $null
            pathState = 'None'
        }
    }
    return @{ Exe = $exe; Manifest = $manifest; Installed = $installed; Record = $record }
}

function Save-FastGitInstallation($Installation) {
    $temp = "$($Installation.Manifest).$([guid]::NewGuid()).tmp"
    try {
        [IO.File]::WriteAllText($temp, ($Installation.Record | ConvertTo-Json))
        [IO.File]::Move($temp, $Installation.Manifest, $true)
    } finally {
        [IO.File]::Delete($temp)
    }
}

function Update-FastGitUserPath($Installation, [switch] $Remove) {
    $record = $Installation.Record
    $directory = $record.directory
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
    try {
        # 保留用户原始的 %变量%, 空项和注册表类型, 避免写入进程 PATH 中的系统目录.
        $raw = $key.GetValue('Path', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $kind = if ($null -eq $raw) { [Microsoft.Win32.RegistryValueKind]::ExpandString } else { $key.GetValueKind('Path') }
        if ($kind -notin 'String', 'ExpandString') { throw "Unsupported user Path registry type: $kind" }

        if ($Remove) {
            $entries = [Collections.Generic.List[string]]::new(([string]$raw).Split(';'))
            if (-not $entries.Remove($directory)) { return }
            if ($entries.Count -eq 0 -and $record.pathState -eq 'Created') {
                $key.DeleteValue('Path')
            } else {
                $key.SetValue('Path', ($entries -join ';'), $kind)
            }
        } else {
            $expanded = if ($kind -eq 'ExpandString') { [Environment]::ExpandEnvironmentVariables([string]$raw) } else { $raw }
            foreach ($item in ([string]$expanded).Split(';')) {
                if ($item.Trim().Trim('"').Replace('/', '\').TrimEnd('\') -eq $directory.TrimEnd('\')) { return }
            }
            $next = if ([string]::IsNullOrEmpty($raw)) { $directory } else { "$raw;$directory" }
            $previous = $record.pathState
            $record.pathState = if ($null -eq $raw) { 'Created' } else { 'Appended' }
            Save-FastGitInstallation $Installation
            try {
                $key.SetValue('Path', $next, $kind)
            } catch {
                $record.pathState = $previous
                Save-FastGitInstallation $Installation
                throw
            }
        }
    } finally {
        $key.Dispose()
    }

    # 通知 Explorer 更新后续子进程的环境. 已打开的终端仍使用原有 PATH.
    try {
        if (-not ('FastGit.PathNotification' -as [type])) {
            Add-Type -Namespace FastGit -Name PathNotification -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
public static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam,
    string lParam, uint flags, uint timeout, IntPtr result);
'@
        }
        [void][FastGit.PathNotification]::SendMessageTimeout(0xffff, 0x1a, [UIntPtr]::Zero, 'Environment', 2, 1000, [IntPtr]::Zero)
    } catch {
        Write-Warning "User PATH updated. Could not notify Explorer: $_"
    }
    Write-Host 'User PATH updated. Open a new terminal for the change to take effect.'
}
