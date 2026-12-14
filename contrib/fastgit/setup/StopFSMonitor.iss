function OpenFSMonitorPipe(Name: String; Access, Share: DWORD;
    Security: ULONG_PTR; Disposition, Flags: DWORD; Template: THandle): THandle;
external 'CreateFileW@kernel32.dll stdcall';

function GetNamedPipeServerProcessId(Pipe: THandle; var Pid: DWORD): BOOL;
external 'GetNamedPipeServerProcessId@kernel32.dll stdcall';

function WriteFSMonitorPipe(Pipe: THandle; Data: AnsiString; Size: DWORD;
    var Written: DWORD; Overlapped: ULONG_PTR): BOOL;
external 'WriteFile@kernel32.dll stdcall';

const
    PipeRoot = '\\.\pipe\';
    ReadWrite = $C0000000;
    OpenExisting = 3;
    AnonymousSQOS = $00100000; // SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS
    QuitPacket = '0008quit0000'; // Git pkt-line "quit" and flush

procedure StopFSMonitorDaemons;
var
    Entry: TFindRec;
    Pipe: THandle;
    Index: Integer;
    Pid, Written: DWORD;
    Packet: AnsiString;
begin
    Packet := QuitPacket;
    if not FindFirst(PipeRoot + '*', Entry) then Exit;
    try
        repeat
            if not WildcardMatch(Entry.Name, '*\fsmonitor--daemon.ipc') then
                Continue;
            Pipe := OpenFSMonitorPipe(PipeRoot + Entry.Name, ReadWrite, 0, 0,
                OpenExisting, AnonymousSQOS, 0);
            if Pipe = THandle(INVALID_HANDLE_VALUE) then Continue;
            try
                // Check the server on the same connection we write to.
                if not GetNamedPipeServerProcessId(Pipe, Pid) then Continue;
                Index := ListedPid(Pid);
                if not IsListedGit(Index) then Continue;
                if not WriteFSMonitorPipe(Pipe, Packet,
                    Length(QuitPacket), Written, 0) then Continue;
                if Written = Length(QuitPacket) then begin
                    GitProcesses[Index].StopRequested := True;
                    Log('Requested FSMonitor exit for PID ' + IntToStr(Pid));
                end;
            finally
                CloseHandle(Pipe);
            end;
        until not FindNext(Entry);
    finally
        FindClose(Entry);
    end;
end;
