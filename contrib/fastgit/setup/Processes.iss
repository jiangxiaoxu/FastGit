// Included after the Git for Windows Restart Manager definitions.
const
    QueryLimited = $1000;
    EventModify = $0002;
type
    GitProcessInfo = record
        Image: String;
        Created: Int64;
        Daemon, StopRequested: Boolean;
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
function OpenListedProcess(Index: Integer; Access: DWORD): THandle;
var
    Proc: THandle;
    Info: GitProcessInfo;
begin
    Result := 0;
    if (Index < 0) or (Index >= GetArrayLength(GitProcesses)) then Exit;
    if GitProcesses[Index].Daemon then begin
        // The named event only authorizes a graceful shutdown.
        if (Access and PROCESS_TERMINATE) <> 0 then Exit;
    end else if not GitImage(GitProcesses[Index].Image) then Exit;
    Proc := OpenProcess(QueryLimited or Access, False, Processes[Index].ID);
    if Proc = 0 then Exit;
    if IdentifyProcess(Proc, Info) and
        (Info.Created = GitProcesses[Index].Created) and
        (Info.Image = GitProcesses[Index].Image) then
        Result := Proc
    else
        CloseHandle(Proc);
end;

function IsListedGit(Index: Integer): Boolean;
var
    Proc: THandle;
begin
    Result := False;
    if Index < 0 then Exit;
    if GitProcesses[Index].Daemon then Exit;
    Proc := OpenListedProcess(Index, 0);
    Result := Proc <> 0;
    if Result then CloseHandle(Proc);
end;

#include "StopFSMonitor.iss"

// Wait for the entire batch on one budget. Never refresh the approved
// list in the middle of a batch, even when another git.exe starts.
procedure WaitForGitExit;
var
    I, Pass: Integer;
    Proc: THandle;
    Pending: Boolean;
begin
    for Pass := 1 to 15 do begin
        Pending := False;
        for I := 0 to GetArrayLength(GitProcesses) - 1 do begin
            if not GitProcesses[I].StopRequested then Continue;
            Proc := OpenListedProcess(I, SYNCHRONIZE);
            if Proc = 0 then Continue;
            Pending := WaitForSingleObject(Proc, 0) = WAIT_TIMEOUT;
            CloseHandle(Proc);
            if Pending then Break;
        end;
        if not Pending then Exit;
        Sleep(100);
    end;
end;

procedure StopGitDaemons;
var
    I: Integer;
    Proc, Event: THandle;
    NeedFSMonitor: Boolean;
begin
    NeedFSMonitor := False;
    for I := 0 to GetArrayLength(GitProcesses) - 1 do begin
        GitProcesses[I].StopRequested := False;
        if GitProcesses[I].Daemon then begin
            Proc := OpenListedProcess(I, 0);
            if Proc = 0 then Continue;
            Event := OpenStopEvent(EventModify, False,
                StopPrefix + IntToStr(Processes[I].ID));
            if Event <> 0 then begin
                GitProcesses[I].StopRequested := RequestStop(Event);
                CloseHandle(Event);
            end;
            CloseHandle(Proc);
        end else if GitImage(GitProcesses[I].Image) then
            NeedFSMonitor := True;
    end;
    if NeedFSMonitor then StopFSMonitorDaemons();
    WaitForGitExit();
end;

// Only the interactive, confirmed action calls this function.
procedure EndAllGitProcesses;
var
    I: Integer;
    Proc: THandle;
begin
    StopGitDaemons();
    for I := 0 to GetArrayLength(GitProcesses) - 1 do begin
        if not GitImage(GitProcesses[I].Image) then Continue;
        Proc := OpenListedProcess(I, PROCESS_TERMINATE);
        if Proc = 0 then Continue;
        GitProcesses[I].StopRequested := TerminateProcess(Proc, 3);
        CloseHandle(Proc);
    end;
    WaitForGitExit();
end;
