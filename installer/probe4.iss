[Setup]
AppName=Probe4
AppVersion=1.0
OutputDir=..\dist
OutputBaseFilename=Probe4
CreateAppDir=no
DisableDirPage=yes

[Code]
function GetDiskFreeSpaceW(lpRootPathName: String;
  var lpSectorsPerCluster: DWORD; var lpBytesPerSector: DWORD;
  var lpNumberOfFreeClusters: DWORD; var lpTotalNumberOfClusters: DWORD): BOOL;
  external 'GetDiskFreeSpaceW@kernel32.dll stdcall';

function Probe: String;
var
  SPC, BPS, FC, TC: DWORD;
  OK: Boolean;
begin
  SPC := 0; BPS := 0; FC := 0; TC := 0;
  OK := GetDiskFreeSpaceW('D:\', SPC, BPS, FC, TC);
  Result := 'CallOk=' + IntToStr(Ord(OK)) + ' SPC=' + IntToStr(SPC) + ' BPS=' + IntToStr(BPS) + ' FC=' + IntToStr(FC);
  SaveStringToFile('C:\IppDev\probe4.txt', Result, False);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    Probe;
end;
