// The updater owns validation, recovery and all changes to the installation.
// Setup only selects a registered copy and hands it the embedded package.
type
    FastGitInstall = record
        Root, Title, Version, GitVersion: String;
        Machine, Pending: Boolean;
    end;

function HotUpdateOptions(var Requested, MachineOnly, InstallUsn, RemoveUsn: Boolean;
    var Directory: String): Boolean;
var
    I: Integer;
    Arg, Seen: String;
begin
    Result := True;
    for I := 1 to ParamCount do begin
        Arg := Uppercase(ParamStr(I));
        if Arg = '/HOTUPDATE' then
            Requested := True
        else if Arg = '/HOTUPDATEMACHINE' then
            MachineOnly := True
        else if Arg = '/FASTGITUSN' then
            InstallUsn := True
        else if Arg = '/REMOVEFASTGITUSN' then
            RemoveUsn := True
        else if Pos('/DIR=', Arg) = 1 then begin
            Directory := RemoveBackslashUnlessRoot(Copy(ParamStr(I), 6, MaxInt));
            if Directory = '' then Result := False;
            Arg := '/DIR';
        end else if Pos('/LOG=', Arg) = 1 then
            Arg := '/LOG'
        else if (Arg <> '/SILENT') and (Arg <> '/VERYSILENT') and
            (Arg <> '/SUPPRESSMSGBOXES') and (Arg <> '/SP-') and
            (Arg <> '/NORESTART') and (Arg <> '/LOG') then begin
            Result := False;
            // Misspelled switches (including updater syntax) must not run full setup.
            StringChangeEx(Arg, '-', '', True);
            StringChangeEx(Arg, '/', '', True);
            Arg := Trim(Arg);
            if (Pos('HOTUPDATE', Arg) = 1) or (Pos('FASTGIT', Arg) = 1) or
                (Pos('REMOVEFASTGIT', Arg) = 1) then Requested := True;
            Continue;
        end;
        // Only exact switch names reach this point, without their values.
        if Pos(Arg + '|', Seen) <> 0 then Result := False
        else Seen := Seen + Arg + '|';
    end;
    if InstallUsn and not Requested then Result := False;
    if RemoveUsn and (Requested or InstallUsn or MachineOnly or (Directory <> '')) then
        Result := False;
    // A runas child must never switch scopes or try to elevate again.
    if MachineOnly and (not Requested or (Directory = '') or not IsAdmin) then begin
        Requested := True;
        Result := False;
    end;
end;

const
    FastGitUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\Git_is1';
    FastGitKey = 'Software\GitForWindows';

function RegisteredFastGit(Hive: Integer; Directory: String;
    var Info: FastGitInstall): Boolean;
var
    Path, Publisher: String;
begin
    Result := False;
    if not RegQueryStringValue(Hive, FastGitUninstallKey, 'Inno Setup: App Path',
        Info.Root) then Exit;
    Info.Root := RemoveBackslashUnlessRoot(Info.Root);
    if (Info.Root = '') or (Pos('"', Info.Root) <> 0) or
        ((Directory <> '') and (CompareText(Directory, Info.Root) <> 0)) or
        not RegQueryStringValue(Hive, FastGitKey, 'InstallPath', Path) or
        (CompareText(RemoveBackslashUnlessRoot(Path), Info.Root) <> 0) or
        not RegQueryStringValue(Hive, FastGitKey, 'CurrentVersion', Info.GitVersion) or
        not RegQueryStringValue(Hive, FastGitUninstallKey, 'Publisher', Publisher) or
        (Publisher <> '{#FASTGIT_AUTHOR}') or
        not RegQueryStringValue(Hive, FastGitUninstallKey, 'DisplayName', Info.Title) or
        (Pos('FastGit ', Info.Title) <> 1) or
        not RegQueryStringValue(Hive, FastGitUninstallKey, 'DisplayVersion',
            Info.Version) then Exit;
    // Use GitForWindows\InstallPath for the same spelling as the updater.
    Info.Root := RemoveBackslashUnlessRoot(ExpandFileName(Path));
    Info.Machine := Hive = HKLM64;
    Result := True;
end;

function HotUpdateCandidate(Hive: Integer; Directory: String;
    var Info: FastGitInstall): Boolean;
var
    Previous, Target: Int64;
begin
    Result := False;
    if not RegisteredFastGit(Hive, Directory, Info) then Exit;
    // The previous update may have stopped between registry writes.
    Info.Pending := FileExists(Info.Root + '\.fastgit-update\pending');
    Result := (Info.GitVersion = '{#APP_VERSION}') and
        StrToVersion(Info.Version, Previous) and
        (VersionToStr(Previous) = Info.Version + '.0') and
        StrToVersion('{#FASTGIT_VERSION}', Target) and
        (ComparePackedVersion(Previous, PackVersionComponents(0, 5, 6, 0)) >= 0) and
        (ComparePackedVersion(Previous, Target) <= 0) and
        (Info.Pending or ((Info.Title = 'FastGit ' + Info.Version) and
            FileExists(Info.Root + '\ucrt64\libexec\fastgit\fastgit-daemon.build')));
end;

// Never remove a registered tree while the updater owns it or needs its
// backups. This applies even when full setup changes the Git base version.
procedure RequireIdleFastGit(Directory: String; Reserve: Boolean);
var
    Info: FastGitInstall;
    I: Integer;
    Marker, Problem: String;
begin
    if Directory = '' then Exit;
    Directory := RemoveBackslashUnlessRoot(Directory);
    if not RegisteredFastGit(HKLM64, Directory, Info) and
        not RegisteredFastGit(HKCU64, Directory, Info) then Exit;
    // CreateMutex keeps a handle until process exit. Both setup and its
    // child uninstaller can hold it. The updater checks after taking lock.
    if Reserve then begin
        // Inno's Uppercase folds a-z only. Match Program.SetupMarker.
        Marker := 'Global\FastGit.full-setup.' +
            Uppercase(GetSHA256OfUnicodeString(Uppercase(Info.Root)));
        CreateMutex(Marker);
        if not CheckForMutexes(Marker) then
            Problem := 'Cannot reserve this installation for setup.';
    end;
    if FileExists(Info.Root + '\.fastgit-update\lock') then
        Problem := 'Wait for the FastGit update to finish.'
    else if FileExists(Info.Root + '\.fastgit-update\pending') then
        Problem := 'An interrupted FastGit update needs recovery. ' +
            'Run the FastGit installer with /HOTUPDATE to retry.';
    if Problem = '' then Exit;
    Problem := Problem + #13#10 + Info.Root;
    Log(Problem);
    if IsUninstaller then begin
        if not UninstallSilent() then MsgBox(Problem, mbError, MB_OK);
    end else begin
        // ParamIsSet reads /KEY=value only. Also honor the bare switches.
        if ParamIsSet('SKIPIFINUSE') or ParamIsSet('VSNOTICE') then
            ExitEarlyWithSuccess();
        for I := 1 to ParamCount do
            if (CompareText(ParamStr(I), '/SKIPIFINUSE') = 0) or
                (CompareText(ParamStr(I), '/VSNOTICE') = 0) then
                ExitEarlyWithSuccess();
        if not WizardSilent() then MsgBox(Problem, mbError, MB_OK);
    end;
    Abort;
end;

procedure UpdateMessage(Text: String; Kind: TMsgBoxType);
begin
    Log(Text);
    if not WizardSilent() then MsgBox(Text, Kind, MB_OK);
end;

procedure RunFastGitUpdater(Params, SuccessMessage: String);
var
    Details: String;
    Code: Integer;
    Output: TExecOutput;
begin
    ExtractTemporaryFile('fastgit-update.exe');
    if not ExecAndCaptureOutput(ExpandConstant('{tmp}\fastgit-update.exe'),
        Params, '', SW_HIDE, ewWaitUntilTerminated, Code, Output) then begin
        UpdateMessage('Could not start FastGit updater. ' + SysErrorMessage(Code), mbError);
        Exit;
    end;
    Details := Trim(StringJoin(#13#10, Output.StdOut) + #13#10 +
        StringJoin(#13#10, Output.StdErr));
    if Code <> 0 then begin
        // Exit 3 means Git committed and only the requested helper failed.
        if Code = 3 then begin
            if Details = '' then
                Details := 'Git was updated but the FastGit USN helper is unavailable.';
            UpdateMessage(Details, mbError);
        end else
            UpdateMessage('FastGit updater failed (' + IntToStr(Code) + ').'#13#10 +
                Details, mbError);
        Exit;
    end;
    if Details = '' then Details := SuccessMessage;
    UpdateMessage(Details, mbInformation);
    ExitEarlyWithSuccess();
end;

procedure ApplyHotUpdate(Info: FastGitInstall; InstallUsn: Boolean);
var
    Params: String;
    Code: Integer;
begin
    if Info.Machine and not IsAdmin then begin
        if WizardSilent() then begin
            Log('Run setup as administrator to update this FastGit installation.');
            Exit;
        end;
        // Elevate the original setup, never a helper in a user temp folder.
        Params := '/HOTUPDATE /HOTUPDATEMACHINE /DIR="' + Info.Root + '"';
        if InstallUsn then Params := Params + ' /FASTGITUSN';
        if not ShellExec('runas', ExpandConstant('{srcexe}'), Params, '',
            SW_SHOWNORMAL, ewWaitUntilTerminated, Code) then begin
            if Code <> 1223 then
                UpdateMessage('Could not elevate setup. ' + SysErrorMessage(Code), mbError);
            Exit;
        end;
        if Code = 0 then ExitEarlyWithSuccess();
        Exit;
    end;

    Params := '--apply --dir "' + Info.Root + '"';
    if Info.Machine then Params := Params + ' --machine'
    else Params := Params + ' --user';
    if InstallUsn then Params := Params + ' --fastgit-usn';
    RunFastGitUpdater(Params, 'FastGit {#FASTGIT_VERSION} is up to date.');
end;

function ChooseUpdate(Info: FastGitInstall): Integer;
var
    Shield: Integer;
begin
    Shield := 0;
    if Info.Pending then begin
        if Info.Machine and not IsAdmin then Shield := IDOK;
        Result := TaskDialogMsgBox('Finish updating to FastGit {#FASTGIT_VERSION}?',
            'FastGit ' + Info.Version + ' is registered in ' + Info.Root +
            '.'#13#10#13#10'Full setup requires recovery first.',
            mbConfirmation, MB_OKCANCEL, [
            '&Recover and update'#13#10'Restore the previous version, then apply this update.'],
            Shield);
        if Result = IDOK then Result := IDYES else Result := IDCANCEL;
    end else begin
        if Info.Machine and not IsAdmin then Shield := IDYES;
        Result := TaskDialogMsgBox('Update FastGit ' + Info.Version +
            ' to {#FASTGIT_VERSION}?', Info.Root, mbConfirmation,
            MB_YESNOCANCEL, [
            '&Hot update'#13#10'Keep running Git commands and current settings.',
            '&Full setup'#13#10'Review options and reinstall Git.'], Shield);
    end;
end;

function ContinueFullSetup(): Boolean;
var
    Requested, MachineOnly, InstallUsn, RemoveUsn, MachineFound, UserFound: Boolean;
    Directory: String;
    Info, UserInfo: FastGitInstall;
    Choice: Integer;
begin
    Result := False;
    if not HotUpdateOptions(Requested, MachineOnly, InstallUsn, RemoveUsn, Directory) then begin
        if Requested or InstallUsn or RemoveUsn then
            UpdateMessage('Invalid options. Use /HOTUPDATE with optional /FASTGITUSN ' +
                'or use /REMOVEFASTGITUSN alone.', mbError)
        else
            Result := True;
        Exit;
    end;
    // Cleanup also works after Git has been uninstalled.
    if RemoveUsn then begin
        if not IsAdmin then begin
            UpdateMessage('Run setup as administrator to remove the FastGit USN helper.', mbError);
            Exit;
        end;
        try
            RunFastGitUpdater('--remove-fastgit-usn', 'Removed the FastGit USN helper.');
        except
            UpdateMessage('FastGit USN removal failed. ' + GetExceptionMessage, mbError);
        end;
        Exit;
    end;
    if not Requested and WizardSilent() then begin
        Result := True;
        Exit;
    end;
    MachineFound := HotUpdateCandidate(HKLM64, Directory, Info);
    UserFound := HotUpdateCandidate(HKCU64, Directory, UserInfo);
    if InstallUsn and not MachineFound then begin
        UpdateMessage('/FASTGITUSN requires an all-users FastGit installation. ' +
            'Check the version and /DIR.', mbError);
        Exit;
    end;
    if (MachineFound = UserFound) or (MachineOnly and not MachineFound) then begin
        if Requested then
            UpdateMessage('Expected one registered FastGit installation for Git ' +
                '{#APP_VERSION}. Check the version and /DIR.', mbError)
        else
            Result := True;
        Exit;
    end;
    if UserFound then Info := UserInfo;
    if not Requested then begin
        if (Info.Version = '{#FASTGIT_VERSION}') and not Info.Pending then begin
            Result := True;
            Exit;
        end;
        Choice := ChooseUpdate(Info);
        if Choice <> IDYES then begin
            Result := Choice = IDNO;
            Exit;
        end;
    end;
    try
        ApplyHotUpdate(Info, InstallUsn);
    except
        UpdateMessage('FastGit update failed. ' + GetExceptionMessage, mbError);
    end;
end;
