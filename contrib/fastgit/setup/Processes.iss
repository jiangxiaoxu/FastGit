// Included after the Git for Windows Restart Manager definitions.
const
    QueryLimited = $1000;
    EventModify = $0002;
type
    GitProcessInfo = record
        Image: String;
        Created: Int64;
        Daemon: Boolean;
    end;
var
    GitProcesses: array of GitProcessInfo;
    StopPrefix: String;

function QueryImage(Proc: THandle; Flags: DWORD; Name: String;
    var Len: DWORD): BOOL;
external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function ProcessTimes(Proc: THandle; var Created, Finished, Kernel,
    User: Int64): BOOL;
external 'GetProcessTimes@kernel32.dll stdcall';
function OpenStopEvent(Access: DWORD; Inherit: BOOL; Name: String): THandle;
external 'OpenEventW@kernel32.dll stdcall';
function RequestStop(Event: THandle): BOOL;
external 'SetEvent@kernel32.dll stdcall';

function IdentifyProcess(Proc: THandle; var Info: GitProcessInfo): Boolean;
var
    Len: DWORD;
    Finished, Kernel, User: Int64;
    Name: String;
begin
    Len := 32768;
    SetLength(Name, Len);
    Result := QueryImage(Proc, 0, Name, Len) and
        ProcessTimes(Proc, Info.Created, Finished, Kernel, User);
    if Result then begin
        SetLength(Name, Len);
        Info.Image := Name;
    end;
end;

function GitImage(Name: String): Boolean;
begin
    Result := (CompareText(Name, AppDir + '\cmd\git.exe') = 0) or
        (CompareText(Name, AppDir + '\bin\git.exe') = 0) or
        (CompareText(Name, AppDir + '\mingw64\bin\git.exe') = 0) or
        (CompareText(Name, AppDir + '\mingw64\libexec\git-core\git.exe') = 0) or
        (CompareText(Name, AppDir + '\ucrt64\bin\git.exe') = 0) or
        (CompareText(Name, AppDir + '\ucrt64\libexec\git-core\git.exe') = 0);
end;

function ListedPid(Pid: DWORD): Integer;
var
    I: Integer;
begin
    for I := 0 to GetArrayLength(Processes) - 1 do
        if Processes[I].ID = Pid then begin
            Result := I;
            Exit;
        end;
    Result := -1;
end;

// The daemon runs a private copy, so its image path is not the install
// path. Only the daemon for this installation and PID has this event.
procedure CollectGitProcesses;
var
    Ids: IdList;
    I, N: Integer;
    Proc, Event: THandle;
    Info: GitProcessInfo;
begin
    SetArrayLength(GitProcesses, 0);
    SetArrayLength(GitProcesses, GetArrayLength(Processes));
    if (AppDir = '') or not GetProcessList(Ids) then Exit;
    AppDir := RemoveBackslashUnlessRoot(ExpandFileName(AppDir));
    StopPrefix := 'Global\FastGit.stop.' +
        Uppercase(GetSHA256OfUnicodeString(Uppercase(AppDir))) + '.';
    for I := 0 to GetArrayLength(Ids) - 1 do begin
        Proc := OpenProcess(QueryLimited, False, Ids[I]);
        if Proc = 0 then Continue;
        try
            if not IdentifyProcess(Proc, Info) then Continue;
            Info.Daemon := CompareText(ExtractFileName(Info.Image),
                'fastgit-daemon.exe') = 0;
            if Info.Daemon then begin
                Event := OpenStopEvent(EventModify, False,
                    StopPrefix + IntToStr(Ids[I]));
                if Event = 0 then Continue;
                CloseHandle(Event);
            end else if not GitImage(Info.Image) then Continue;

            N := ListedPid(Ids[I]);
            if N < 0 then begin
                N := GetArrayLength(Processes);
                SetArrayLength(Processes, N + 1);
                SetArrayLength(GitProcesses, N + 1);
            end;
            Processes[N].ID := Ids[I];
            Processes[N].Name := ExtractFileName(Info.Image);
            Processes[N].Restartable := False;
            Processes[N].ToTerminate := False;
            GitProcesses[N] := Info;
        finally
            CloseHandle(Proc);
        end;
    end;
end;

// Check the handle we will act on. A PID from an old list can be reused.
function OpenListedGit(Index: Integer; Access: DWORD): THandle;
var
    Proc: THandle;
    Info: GitProcessInfo;
begin
    Result := 0;
    if (Index < 0) or (Index >= GetArrayLength(GitProcesses)) then Exit;
    if not GitImage(GitProcesses[Index].Image) then Exit;
    Proc := OpenProcess(QueryLimited or Access, False, Processes[Index].ID);
    if Proc = 0 then Exit;
    if IdentifyProcess(Proc, Info) and
        (Info.Created = GitProcesses[Index].Created) and
        (Info.Image = GitProcesses[Index].Image) then
        Result := Proc
    else
        CloseHandle(Proc);
end;

function IsListedGit(Pid: DWORD): Boolean;
var
    Proc: THandle;
begin
    Proc := OpenListedGit(ListedPid(Pid), 0);
    Result := Proc <> 0;
    if Result then CloseHandle(Proc);
end;

#include "StopFSMonitor.iss"

procedure StopGitDaemons;
var
    I: Integer;
    Event: THandle;
    NeedFSMonitor: Boolean;
begin
    NeedFSMonitor := False;
    for I := 0 to GetArrayLength(GitProcesses) - 1 do begin
        if GitProcesses[I].Daemon then begin
            Event := OpenStopEvent(EventModify, False,
                StopPrefix + IntToStr(Processes[I].ID));
            if Event <> 0 then begin
                RequestStop(Event);
                CloseHandle(Event);
            end;
        end else if GitImage(GitProcesses[I].Image) then
            NeedFSMonitor := True;
    end;
    if NeedFSMonitor then StopFSMonitorDaemons();
end;

// Only the interactive, confirmed action calls this function.
function EndGitProcess(Index: Integer): Boolean;
var
    Proc: THandle;
begin
    Result := False;
    Proc := OpenListedGit(Index, PROCESS_TERMINATE or SYNCHRONIZE);
    if Proc = 0 then Exit;
    try
        Result := TerminateProcess(Proc, 3) and
            (WaitForSingleObject(Proc, 5000) = 0);
    finally
        CloseHandle(Proc);
    end;
end;
