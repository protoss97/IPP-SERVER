[Setup]
AppName=Probe5
AppVersion=1.0
OutputDir=..\dist
OutputBaseFilename=Probe5
CreateAppDir=no
DisableDirPage=yes

[Code]
function GetDiskFreeSpaceA(lpRootPathName: PChar;
  var lpSectorsPerCluster: DWORD; var lpBytesPerSector: DWORD;
  var lpNumberOfFreeClusters: DWORD; var lpTotalNumberOfClusters: DWORD): BOOL;
  external 'GetDiskFreeSpaceA@kernel32.dll stdcall';

function Probe: String;
var
  SPC, BPS, FC, TC: DWORD;
  OK: Boolean;
  FreeMB: Double;
begin
  SPC := 0; BPS := 0; FC := 0; TC := 0;
  OK := GetDiskFreeSpaceA('D:\', SPC, BPS, FC, TC);
  Result := 'CallOk=' + IntToStr(Ord(OK)) + ' SPC=' + IntToStr(SPC) + ' BPS=' + IntToStr(BPS) + ' FC=' + IntToStr(FC);
  if OK then
  begin
    FreeMB := Double(SPC) * Double(BPS) * Double(FC) / 1024 / 1024;
    Result := Result + ' FreeMB=' + FloatToStr(FreeMB);
  end;
  SaveStringToFile('C:\IppDev\probe5.txt', Result, False);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    Probe;
end;
