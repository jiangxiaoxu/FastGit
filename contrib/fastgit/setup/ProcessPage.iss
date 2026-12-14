#include "Processes.iss"

// Listing a process must not close it, including during silent upgrades.
procedure FindApplications(Directory: String);
var
    Modules: TArrayOfString;
    Session: DWORD;
begin
    AppDir := Directory;
    SetArrayLength(Processes, 0);
    SetArrayLength(GitProcesses, 0);
    if DirExists(AppDir) then begin
        AppendToArray(Modules, AppDir + '\usr\bin\msys-2.0.dll');
        AppendToArray(Modules, AppDir + '\mingw64\bin\zlib1.dll');
        AppendToArray(Modules, AppDir + '\mingw64\libexec\git-core\zlib1.dll');
        AppendToArray(Modules, AppDir + '\ucrt64\bin\tcl86.dll');
        AppendToArray(Modules, AppDir + '\ucrt64\bin\tk86.dll');
        AppendToArray(Modules, AppDir + '\ucrt64\bin\zlib1.dll');
        AppendToArray(Modules, AppDir + '\ucrt64\bin\fastgit-client.dll');
        AppendToArray(Modules, AppDir + '\ucrt64\libexec\git-core\zlib1.dll');
        Session := FindProcessesUsingModules(Modules, Processes);
        if Session <> 0 then RmEndSession(Session);
        CollectGitProcesses();
    end;
end;

procedure RefreshProcessList(Sender: TObject);
var
    I: Integer;
    Caption: String;
begin
    // Updating the Install button can run before the directory page.
    // The uninstaller has no wizard and already knows its destination.
    if IsUninstaller then
        FindApplications(ExpandConstant('{app}'))
    else
        FindApplications(WizardDirValue);
    ProcessesListBox.Items.Clear;
    for I := 0 to GetArrayLength(Processes) - 1 do begin
        Caption := Processes[I].Name + ' (PID ' +
            IntToStr(Processes[I].ID) + ')';
        if GitProcesses[I].Daemon then
            Caption := Caption + ' - FastGit cache service'
        else if GitProcesses[I].Image <> '' then
            Caption := Caption + ' - ' + GitProcesses[I].Image
        else
            Caption := Caption + ' - close manually';
        ProcessesListBox.Items.Append(Caption);
    end;
    if ContinueButton <> nil then
        ContinueButton.Enabled := GetArrayLength(Processes) = 0;
end;

procedure StopDaemonsClick(Sender: TObject);
begin
    StopGitDaemons();
    RefreshProcessList(nil);
end;

procedure EndAllGitClick(Sender: TObject);
var
    I, Count: Integer;
    Question: String;
begin
    Count := 0;
    for I := 0 to GetArrayLength(GitProcesses) - 1 do
        if GitProcesses[I].Daemon or GitImage(GitProcesses[I].Image) then
            Count := Count + 1;
    if Count = 0 then begin
        MsgBox('No Git commands or daemons from this installation listed.',
            mbInformation, MB_OK);
        Exit;
    end;
    Question := 'Stop all listed Git daemons and force any remaining ' +
        'listed git.exe processes to exit?' + #13 + #13 +
        'Git processes: ' + IntToStr(Count) + #13 + AppDir + #13 + #13 +
        'This can interrupt a commit, merge, or other operation and leave ' +
        'unfinished changes or lock files. Let active commands finish ' +
        'whenever possible.';
    if MsgBox(Question, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES
        then Exit;
    EndAllGitProcesses();
    RefreshProcessList(nil);
    if GetArrayLength(Processes) > 0 then
        MsgBox('Some applications are still running. Wait for busy ' +
            'daemons to exit, or close the remaining applications ' +
            'and refresh the list.', mbInformation, MB_OK);
end;

procedure AddProcessButtons;
var
    StopButton, EndButton: TNewButton;
begin
    ProcessesListBox.Height := ProcessesListBox.Height - ScaleY(32);
    StopButton := TNewButton.Create(ProcessesListBox);
    with StopButton do begin
        Parent := ProcessesListBox.Parent;
        Left := ProcessesListBox.Left;
        Top := ProcessesListBox.Top + ProcessesListBox.Height + ScaleY(5);
        Width := ScaleX(116);
        Height := ScaleY(23);
        Caption := 'Stop &daemons';
        OnClick := @StopDaemonsClick;
    end;
    EndButton := TNewButton.Create(ProcessesListBox);
    with EndButton do begin
        Parent := ProcessesListBox.Parent;
        Left := StopButton.Left + StopButton.Width + ScaleX(6);
        Top := StopButton.Top;
        Width := ScaleX(176);
        Height := StopButton.Height;
        Caption := '&End all Git and daemons...';
        OnClick := @EndAllGitClick;
    end;
end;

function ReadyToReplace(Silent: Boolean): Boolean;
begin
    RefreshProcessList(nil);
    if Silent and (GetArrayLength(Processes) > 0) then
        StopDaemonsClick(nil);
    Result := GetArrayLength(Processes) = 0;
    if not Result then begin
        Log('Git files are in use in ' + AppDir);
        if not Silent then
            MsgBox('Close the remaining applications and refresh the list.',
                mbError, MB_OK);
    end;
end;

procedure ExitEarlyWithSuccess(); forward;

function ReadyToInstall(): Boolean;
var
    Destination: String;
    SkipInUse: Boolean;
begin
    SkipInUse := ParamIsSet('SKIPIFINUSE') or ParamIsSet('VSNOTICE');
    Destination := ExpandConstant('{app}');
    // An upgrade can remove an older copy at a different location.
    // Never stop those processes on behalf of the selected destination.
    if (UninstallString <> '') and (UninstallAppPath <> '') and
        (CompareText(UninstallAppPath, Destination) <> 0) then begin
        FindApplications(UninstallAppPath);
        if GetArrayLength(Processes) <> 0 then begin
            if SkipInUse then ExitEarlyWithSuccess();
            RefreshProcessList(nil);
            SuppressibleMsgBox('Close Git applications in ' +
                UninstallAppPath + ' before moving the installation.',
                mbError, MB_OK, IDOK);
            Result := False;
            Exit;
        end;
    end;
    if SkipInUse then begin
        RefreshProcessList(nil);
        if GetArrayLength(Processes) <> 0 then ExitEarlyWithSuccess();
    end;
    Result := ReadyToReplace(WizardSilent());
end;
