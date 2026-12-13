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
    FindApplications(ExpandConstant('{app}'));
    ProcessesListBox.Items.Clear;
    for I := 0 to GetArrayLength(Processes) - 1 do begin
        Caption := Processes[I].Name + ' (PID ' +
            IntToStr(Processes[I].ID) + ')';
        if GitProcesses[I].Daemon then
            Caption := Caption + ' - Git cache service'
        else if GitProcesses[I].Image <> '' then
            Caption := Caption + ' - ' + GitProcesses[I].Image;
        ProcessesListBox.Items.Append(Caption);
    end;
    if ContinueButton <> nil then
        ContinueButton.Enabled := GetArrayLength(Processes) = 0;
end;

procedure StopDaemonsClick(Sender: TObject);
var
    I: Integer;
begin
    StopGitDaemons();
    // A busy daemon finishes its current request before leaving.
    for I := 1 to 10 do begin
        Sleep(150);
        RefreshProcessList(nil);
        if GetArrayLength(Processes) = 0 then Exit;
    end;
end;

procedure EndSelectedGitClick(Sender: TObject);
var
    I: Integer;
    Question: String;
begin
    I := ProcessesListBox.ItemIndex;
    if I < 0 then begin
        MsgBox('Select a git.exe process first.', mbInformation, MB_OK);
        Exit;
    end;
    if not IsListedGit(Processes[I].ID) then begin
        MsgBox('Select a git.exe process from this installation.',
            mbInformation, MB_OK);
        Exit;
    end;
    Question := 'End git.exe (PID ' + IntToStr(Processes[I].ID) + ')?' + #13 +
        GitProcesses[I].Image + #13 + #13 +
        'This can interrupt a commit, merge, or other operation and leave ' +
        'unfinished changes or lock files. Let active commands finish ' +
        'whenever possible.';
    if MsgBox(Question, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        if not EndGitProcess(I) then
            MsgBox('The process changed or could not be ended. ' +
                'Close it manually if it is still running.', mbError, MB_OK);
    RefreshProcessList(nil);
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
        Width := ScaleX(156);
        Height := StopButton.Height;
        Caption := '&End selected Git process...';
        OnClick := @EndSelectedGitClick;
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
