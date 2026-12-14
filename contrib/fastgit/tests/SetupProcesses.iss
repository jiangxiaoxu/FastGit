; Exercise only the process code. Never run the Git installer in this test.
#define APP_NAME "FastGit process probe"
[Setup]
AppName={#APP_NAME}
AppVersion=1
SetupArchitecture=x64
PrivilegesRequired=lowest
CreateAppDir=no
Uninstallable=no
CloseApplications=no
RestartApplications=no
OutputBaseFilename=SetupProcesses

#include "helpers.inc.iss"
#include "modules.inc.iss"

[Code]
var
	AppDir: String;
	Processes: ProcessList;

#include "Processes.iss"

procedure ExitProcess(Code: DWORD);
external 'ExitProcess@kernel32.dll stdcall';

function InitializeSetup(): Boolean;
var
	Index, FastGit, Monitor: Integer;
	Action: String;
begin
	Result := False;
	AppDir := ExpandConstant('{src}\Git');
	SetArrayLength(Processes, 0);
	CollectGitProcesses();
	Index := ListedPid(StrToInt(ExpandConstant('{param:Blocker}')));
	if Index < 0 then ExitProcess(11);

	// Check the entire list before acting on any of its entries.
	FastGit := StrToInt(ExpandConstant('{param:FastGit}'));
	Monitor := StrToInt(ExpandConstant('{param:Monitor}'));
	if ListedPid(FastGit) < 0 then ExitProcess(12);
	if ListedPid(Monitor) < 0 then ExitProcess(13);
	if GetArrayLength(Processes) <> 6 then ExitProcess(14);
	Action := ExpandConstant('{param:Action}');
	if Action = 'stale' then begin
		// Simulate PID reuse between enumeration and confirmation.
		for Index := 0 to GetArrayLength(GitProcesses) - 1 do
			GitProcesses[Index].Created := 0;
		EndAllGitProcesses();
	end else if Action = 'stop' then
		StopGitDaemons()
	else if Action = 'end' then
		EndAllGitProcesses()
	else ExitProcess(17);
	ExitProcess(0);
end;
