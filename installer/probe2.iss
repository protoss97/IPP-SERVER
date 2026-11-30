[Setup]
AppName=Probe2
AppVersion=1.0
OutputDir=..\dist
OutputBaseFilename=Probe2
CreateAppDir=no

[Code]
function TestSpace: Boolean;
var
  Free, Total: Cardinal;
begin
  Result := GetSpaceOnDisk('D:\', Free, Total);
end;
