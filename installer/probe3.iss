[Setup]
AppName=Probe3
AppVersion=1.0
OutputDir=..\dist
OutputBaseFilename=Probe3
CreateAppDir=no
DisableDirPage=yes

[Code]
function Probe: String;
var
  T: Integer;
begin
  T := GetDriveType('D:\');
  Result := 'DriveType=' + IntToStr(T);
  SaveStringToFile('C:\IppDev\drivetype.txt', Result, False);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    Probe;
end;
