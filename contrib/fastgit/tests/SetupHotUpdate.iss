; Compile twice. The embedded helper only checks its arguments and exits.
#define APP_VERSION "2.56.1.2"
#define FASTGIT_VERSION "0.6.0"
#define FASTGIT_AUTHOR "jiangxiaoxu"

[Setup]
AppName=FastGit update probe
AppVersion=1
SetupArchitecture=x64
PrivilegesRequired=lowest
CreateAppDir=no
Uninstallable=no
CloseApplications=no
RestartApplications=no
#ifdef PROBE_HELPER
OutputBaseFilename=fastgit-update
#else
OutputBaseFilename=SetupHotUpdate
[Files]
Source: "fastgit-update.exe"; Flags: dontcopy solidbreak
#endif

[Code]
procedure ExitProcess(Code: DWORD);
external 'ExitProcess@kernel32.dll stdcall';

procedure RecordAction(Action: String);
begin
    if not SaveStringToFile(GetEnv('FASTGIT_PROBE_MARKER'),
        AnsiString(Action), False) then ExitProcess(75);
end;

#ifdef PROBE_HELPER
function InitializeSetup(): Boolean;
begin
    Result := False;
    RecordAction(ParamStr(4));
    if (ParamCount <> 4) or (ParamStr(1) <> '--apply') or
        (ParamStr(2) <> '--dir') or
        (ParamStr(3) <> GetEnv('FASTGIT_PROBE_ROOT')) then ExitProcess(76);
    if GetEnv('FASTGIT_PROBE_CASE') = 'failure' then ExitProcess(42);
    ExitProcess(0);
end;
#else
var
    Scenario, Root: String;

function ProbeQuery(Hive: Integer; Key, Name: String; var Value: String): Boolean;
var
    Machine: Boolean;
begin
    Result := False;
    Machine := (Scenario = 'machine') or (Scenario = 'unprivileged') or
        (Scenario = 'ui-elevate') or (Scenario = 'ui-decline') or
        (Scenario = 'ui-child-error') or (Scenario = 'ui-recover-machine');
    if (Scenario = 'missing') or
        ((Scenario <> 'both') and ((Hive = HKLM64) <> Machine)) then Exit;
    if (Name = 'InstallPath') or (Name = 'CurrentVersion') then begin
        if Key <> 'Software\GitForWindows' then Exit;
    end else if Key <> 'Software\Microsoft\Windows\CurrentVersion\Uninstall\Git_is1' then
        Exit;
    if Name = 'Inno Setup: App Path' then Value := Root
    else if Name = 'InstallPath' then Value := Root + '\'
    else if Name = 'CurrentVersion' then begin
        Value := '{#APP_VERSION}';
        if Scenario = 'base' then Value := '2.55.0.1';
    end else if Name = 'Publisher' then Value := '{#FASTGIT_AUTHOR}'
    else if Name = 'DisplayName' then begin
        Value := 'FastGit 0.5.6';
        if Scenario = 'stock' then Value := 'Git';
        if (Scenario = 'same') or (Scenario = 'interrupted') then
            Value := 'FastGit {#FASTGIT_VERSION}';
        if Scenario = 'newer' then Value := 'FastGit 0.7.0';
    end else if Name = 'DisplayVersion' then begin
        Value := '0.5.6';
        if Scenario = 'same' then Value := '{#FASTGIT_VERSION}';
        if Scenario = 'newer' then Value := '0.7.0';
    end else Exit;
    Result := True;
end;

function ProbeAdmin(): Boolean;
begin
    Result := (Scenario = 'machine') or (Scenario = 'changed-scope');
end;

function ParamIsSet(Key: String): Boolean;
begin
    Result := ExpandConstant('{param:' + Key + '|0}') <> '0';
end;

function ProbeUninstaller(): Boolean;
begin
    Result := Scenario = 'uninstall';
end;

function ProbeSilent(): Boolean;
begin
    Result := (Pos('ui-', Scenario) <> 1) and (Scenario <> 'same');
end;

function ProbeDialog(Heading, Text: String; Kind: TMsgBoxType; Buttons: Cardinal;
    Labels: TArrayOfString; Shield: Integer): Integer;
begin
    if Pos('ui-recover', Scenario) = 1 then begin
        if (Pos('{#FASTGIT_VERSION}', Heading) = 0) or (Pos('0.5.6', Text) = 0)
            or (Pos(Root, Text) = 0) or (Pos('--recover', Text) = 0)
            or (Buttons <> MB_OKCANCEL) or (GetArrayLength(Labels) <> 1)
            or (Pos('Recover and update', Labels[0]) = 0)
            or ((Shield = IDOK) <> (Scenario = 'ui-recover-machine')) then
            ExitProcess(81);
        if Scenario = 'ui-recover-cancel' then Result := IDCANCEL
        else Result := IDOK;
        Exit;
    end;
    if (Pos('0.5.6', Heading) = 0) or (Pos('{#FASTGIT_VERSION}', Heading) = 0)
        or (Text <> Root) or (Buttons <> MB_YESNOCANCEL)
        or (GetArrayLength(Labels) <> 2) or (Pos('Hot update', Labels[0]) = 0)
        or (Pos('Full setup', Labels[1]) = 0) then ExitProcess(77);
    Result := IDYES;
    if Scenario = 'ui-full' then Result := IDNO;
    if Scenario = 'ui-cancel' then Result := IDCANCEL;
end;

procedure ProbeMessage(Text: String; Kind: TMsgBoxType; Buttons: Cardinal);
begin
    Log(Text);
end;

function ProbeElevate(Verb, Filename, Params, WorkingDir: String;
    ShowCmd: Integer; Wait: TExecWait; var Code: Integer): Boolean;
begin
    if (Verb <> 'runas') or (Filename <> ExpandConstant('{srcexe}')) or
        (Params <> '/HOTUPDATE /HOTUPDATEMACHINE /DIR="' + Root + '"') or
        (Wait <> ewWaitUntilTerminated) then ExitProcess(78);
    RecordAction('runas');
    Result := Scenario <> 'ui-decline';
    if not Result then Code := 1223
    else if Scenario = 'ui-child-error' then Code := 1
    else Code := 0;
end;

procedure ExitEarlyWithSuccess();
begin
    ExitProcess(0);
end;

#include "HotUpdate.iss"

function InitializeSetup(): Boolean;
var
    Marker: String;
begin
    Result := False;
    Scenario := GetEnv('FASTGIT_PROBE_CASE');
    Root := GetEnv('FASTGIT_PROBE_ROOT');
    if not ProbeUninstaller() and not ContinueFullSetup() then Exit;
    Marker := GetEnv('FASTGIT_PROBE_MUTEX');
    if Scenario <> 'late' then RequireIdleFastGit(Root, False);
    if CheckForMutexes(Marker) then ExitProcess(79);
    RequireIdleFastGit(Root, True);
    if CheckForMutexes(Marker) = ((Scenario = 'missing') or (Scenario = 'stock'))
        then ExitProcess(80);
    ExitProcess(20);
end;
#endif
