#Requires -Version 7.0
using namespace System.IO

[CmdletBinding()]
param([Parameter(Mandatory)][string] $InstallerRoot)

# Patch only the staging copy from the pinned build-extra archive.
$ErrorActionPreference = 'Stop'
$target = Join-Path $InstallerRoot 'install.iss'
$hash = '408347E3676180950DFC14C64423462F62D6F8B7634F333CCC5BC8674B10F18B'
if ((Get-FileHash -LiteralPath $target).Hash -ne $hash) {
	throw 'Review installer changes before updating build-extra.'
}
$iss = [File]::ReadAllText($target).ReplaceLineEndings("`n")
function Replace-Block([string] $Begin, [string] $End,
		[string] $With = '') {
	$first = $script:iss.IndexOf($Begin, [StringComparison]::Ordinal)
	if ($first -lt 0) { throw "Missing installer anchor: $Begin" }
	$last = $script:iss.IndexOf($End, $first + $Begin.Length,
		[StringComparison]::Ordinal)
	if ($last -lt 0) { throw "Missing installer anchor: $End" }
	$script:iss = $script:iss.Remove($first, $last - $first).
		Insert($first, $With)
}

$iss = $iss.Replace('Compression=lzma2/ultra64',
	"Compression=lzma2/fast`nLZMANumBlockThreads=8")

# Keep APP_NAME for Git's install paths, output filename and upgrade ID.
# APP_VERSION still drives GitForWindows registry and downgrade checks.
Replace-Block 'AppName={#APP_NAME}' 'ChangesAssociations=yes'
Replace-Block 'UninstallDisplayName=' 'UninstallDisplayIcon='
Replace-Block '[Messages]' '[Registry]' "#include `"Product.iss`"`n`n"
$notes = 'View Release Notes; Flags: shellexec skipifdoesntexist ' +
	'postinstall skipifsilent'
$iss = $iss.Replace($notes, $notes.Replace('View Release Notes',
		'View FastGit release notes') + ' unchecked').
	Replace('{group}\Git Release Notes', '{group}\FastGit Release Notes').
	Replace('Git Uninstall:', '{#FASTGIT_TITLE} Uninstall:').
	Replace('Do you really want to downgrade to Git for Windows ',
		'Install {#FASTGIT_TITLE} and downgrade Git for Windows to ')

# Reinstalling the same Git version is common between FastGit releases.
# A per-user installation may have only an uninstall path, not a
# machine-wide version. Never skip unseen pages on a fresh install.
$iss = $iss.Replace('For upgrades, default to skipping.',
		'Reuse saved choices on upgrades and reinstalls.').
	Replace("Checked:=IsUpgrade(ExpandConstant('{#APP_VERSION}'));",
		"Checked:=(PreviousGitForWindowsVersion<>'') or " +
		"(UninstallAppPath<>'');").
	Replace("if (PreviousGitForWindowsVersion='') then`n" +
		'        OnlyShowNewOptions.Hide;',
		"if not OnlyShowNewOptions.Checked then`n" +
		'        OnlyShowNewOptions.Hide;')

# No Explorer commands, including upgrades with remembered components
# or unattended installs which explicitly request the old component IDs.
Replace-Block 'Name: ext;' 'Name: gitlfs;'
Replace-Block "    {`n        Create the Windows Explorer integrations" `
	"    {`n        Optionally disable Git LFS"
Replace-Block "    {`n        Delete the Windows Explorer integrations" `
	"`nend;"
$iss = $iss.Replace('FileName,Cmd,Msg,Ico:String;', 'FileName,Cmd:String;').
	Replace("    RootKey:Integer;`n", '')

# Upstream's scheduled task would replace this build with a stock release.
Replace-Block 'Name: autoupdate;' 'Name: windowsterminal;'
Replace-Block 'procedure InstallAutoUpdater;' `
	'procedure InstallWindowsTerminalFragment;'
Replace-Block "    {`n        Install a scheduled task" `
	"    {`n        Run post-install scripts"
Replace-Block "    {`n        Remove the scheduled task" `
	"    {`n        Modify the environment"

# Keep the wrapper on PATH. Old CmdTools answers from the registry,
# an INF or /o:PathOption fall through to Cmd. Keep the legacy check
# in the uninstaller so it can still remove old entries.
Replace-Block '    GP_CmdTools ' '    GP_MaxPath '
$iss = $iss.Replace('GP_MaxPath        = 3;', 'GP_MaxPath        = 2;')
Replace-Block "    // 3rd choice`n    RdbPath[GP_CmdTools]" `
	'    // Restore the setting chosen during a previous install.'
Replace-Block "        'CmdTools': RdbPath" "`n    else"
Replace-Block "    // Get the current user's directories in PATH." `
	'        // First, remove the current installation directory' `
	@'
    if RdbPath[GP_Cmd].Checked then begin
        EnvPath:=GetEnvStrings('PATH',IsAdmin);

'@
Replace-Block '        // List \cmd before \bin' `
	"`n`n    {`n        Create shortcuts" @'
        EnvPath[i]:=AppDir+'\cmd';
        if not SetEnvStrings('PATH',EnvPath,True,IsAdmin,True) then
            LogError('Unable to set the PATH environment variable.');
    end;
'@
Replace-Block '    end else if RdbPath[GP_CmdTools].Checked' `
	"    end;`n    RecordChoice(PreviousDataKey,'Path Option'"
if ($iss.Replace("(PathOption='CmdTools')", '') -match 'CmdTools' -or
	$iss -notmatch 'GP_MaxPath\s*= 2;' -or
	$iss -match 'EnvPath\[i\+\d+\]:=AppDir') {
	throw 'Unexpected PATH option in installer.'
}

# Use the same controls at install and uninstall time. Do not use the
# upstream unscoped FSMonitor/GPG shutdown or automatic termination loop.
$includes = 'Product.iss', 'HotUpdate.iss', 'ProcessPage.iss', 'Processes.iss',
	'StopFSMonitor.iss'
foreach ($name in $includes) {
	[File]::Copy("$PSScriptRoot/../setup/$name", "$InstallerRoot/$name")
}
Replace-Block 'procedure DeleteContextMenuEntries;' `
	'procedure SetAndMarkEnvString(' "#include `"ProcessPage.iss`"`n`n"
# Decide before the wizard probes Git, stops daemons or invokes an old
# uninstaller. Only the full setup path continues into InitializeSetup.
$initialize = 'function InitializeSetup:Boolean;'
$iss = $iss.Replace($initialize, "#include `"HotUpdate.iss`"`n`n$initialize")
Replace-Block '    UpdateInfFilenames;' '    if not IsWin64' @'
    Result := ContinueFullSetup();
    if not Result then Exit;
    UpdateInfFilenames;

'@
# Check before probing Git. Reserve both registered locations before
# full setup can remove one and replace the other.
$query = '    QueryUninstallValues();'
$iss = $iss.Replace($query, "$query`n    RequireIdleFastGit(UninstallAppPath, False);")
$refresh = '    ProcessesRefresh:=TNewButton.Create(WizardForm);'
$iss = $iss.Replace("    SessionHandle:DWORD;`n", '').
	Replace($refresh, "    AddProcessButtons();`n$refresh")
Replace-Block 'function NextButtonClick(CurPageID:Integer):Boolean;' `
	"begin`n    // On a silent install" `
	"function NextButtonClick(CurPageID:Integer):Boolean;`n"
Replace-Block "        RefreshProcessList(NIL);`n        // It would" `
	'// Procedure to create hardlinks for builtins.' `
	"        Result:=ReadyToInstall();`n    end;`nend;`n`n"
Replace-Block '        // Shutdown locking processes' `
	'        CleanupWhenUpgrading();' @'
        RequireIdleFastGit(UninstallAppPath, True);
        if CompareText(UninstallAppPath, ExpandConstant('{app}')) <> 0 then
            RequireIdleFastGit(ExpandConstant('{app}'), True);
        if not ReadyToInstall() then
            RaiseException('Git files are still in use.');

'@
# Stop an upgrade when the registered uninstaller reports failure.
Replace-Block '        if not ExecAndCaptureOutput(RemoveQuotes(Uninstall' `
	"`n    end;`nend;" @'
        if not ExecAndCaptureOutput(RemoveQuotes(UninstallString),
            '/VERYSILENT /SILENT /NORESTART /SUPPRESSMSGBOXES',
            '', SW_HIDE, ewWaitUntilTerminated, ErrorCode, Output)
            or (ErrorCode <> 0) then
            RaiseException('Could not remove the previous Git version (' +
                IntToStr(ErrorCode) + '). Close active commands and retry.');
'@
Replace-Block "    {`n        Restart any processes" `
	"`nend;`n`nprocedure RegisterPreviousData("
Replace-Block '        Form.ActiveControl:=ContinueButton;' `
	"    finally`n        Form.free;" @'
        RequireIdleFastGit(ExpandConstant('{app}'), False);
        AddProcessButtons();
        if UninstallSilent() then begin
            Result:=ReadyToReplace(True);
            Exit;
        end;
        RefreshProcessList(nil);
        if GetArrayLength(Processes)>0 then
            Result:=(Form.ShowModal()=mrOk) and ReadyToReplace(False);

'@
$reset = '    // Reset the console font'
$iss = $iss.Replace($reset,
	"    RequireIdleFastGit(ExpandConstant('{app}'), True);`n$reset")
if ($iss -match 'git_shell|git_gui|ext\\(guihere|shellhere)|autoupdate' -or
	$iss -match 'TerminateProcessByID|ShutdownGPGDaemons|RmShutdown') {
	throw 'Unexpected shell integration or process action in installer.'
}
[File]::WriteAllText($target, $iss, [Text.UTF8Encoding]::new($true))

# Even a refresh with no matches creates a Restart Manager session.
# Return its handle so the caller can close it after each enumeration.
$modules = Join-Path $InstallerRoot 'modules.inc.iss'
$content = [File]::ReadAllText($modules)
$anchor = '    if RmRegisterResources(Handle,'
$content = $content.Replace($anchor, "    Result:=Handle;`n" + $anchor)
[File]::WriteAllText($modules, $content, [Text.UTF8Encoding]::new($true))
