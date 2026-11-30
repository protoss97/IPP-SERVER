[Setup]
AppName=DirProbe
AppVersion=1.0
DefaultDirName={sd}\DirProbe
OutputDir=..\dist
OutputBaseFilename=DirProbe
PrivilegesRequired=admin
Uninstallable=no
CreateAppDir=no
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableFinishedPage=yes
DisableStartupPrompt=yes

[Code]
function GetDiskFreeSpaceW(lpRootPathName: PChar;
  var lpSectorsPerCluster, lpBytesPerSector,
      lpNumberOfFreeClusters, lpTotalNumberOfClusters: DWORD): BOOL;
  external 'GetDiskFreeSpaceW@kernel32.dll stdcall';

function Probe: String;
var
  SPC, BPS, FC, TC: DWORD;
  OK: Boolean;
  FreeMB: Double;
begin
  Result := 'DirExists(D:\)=' + IntToStr(Ord(DirExists('D:\'))) + #13#10;

  SPC := 0; BPS := 0; FC := 0; TC := 0;
  OK := GetDiskFreeSpaceW('D:\', SPC, BPS, FC, TC);

  Result := Result + 'CallOk=' + IntToStr(Ord(OK)) + #13#10;
  Result := Result + 'SPC=' + IntToStr(SPC) + ' BPS=' + IntToStr(BPS) + ' FC=' + IntToStr(FC) + #13#10;

  if OK then
  begin
    FreeMB := Double(SPC) * Double(BPS) * Double(FC) / 1024 / 1024;
    Result := Result + 'FreeMB=' + FloatToStr(FreeMB) + #13#10;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
  begin
    SaveStringToFile('C:\IppDev\dirprobe.txt', Probe, False);
  end;
end;
