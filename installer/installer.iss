; ============================================================
;  IPP Server（打印机共享）安装脚本
;  用 Inno Setup 5 编译：ISCC.exe installer.iss
;  注意：本文件需保存为 ANSI(GBK) 编码
; ============================================================

#define MyAppName "打印机共享"
#ifndef MyAppVersion
#define MyAppVersion "2.1.1"
#endif
#define MyAppPublisher "草原企鹅"
#define MyAppURL "https://github.com/btwise/ipp-server"
#define MyAppExeName "IppServer.Host.exe"
#define SourceRoot "..\IppServer.Host\bin\Release\net47"

[Setup]
AppId={{8F3C2A54-6D1B-4E7A-9C33-1A5B7E2D4F60}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
VersionInfoVersion={#MyAppVersion}
VersionInfoDescription={#MyAppName} 安装程序
DefaultDirName={code:GetDefaultDir}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes
OutputDir=..\dist
OutputBaseFilename=IppServerSetup-{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
PrivilegesRequired=admin
SetupIconFile=..\IppServer.Host\Ui\server.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
AppMutex=Global\IppServerHost.SingleInstance.6F2B1C4A
ShowLanguageDialog=no

[Languages]
; 简体中文语言包为 Inno Setup 非官方翻译，官方安装包不含。
; 下载 ChineseSimplified.isl 并复制为 <Inno Setup>\Languages\ChineseSimp.isl 即可启用。
; 缺失时，build-installer.ps1 会传入 /DChineseISL 关闭该语言，安装界面回退英文。
#ifdef ChineseISL
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimp.isl"
#endif
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: checkedonce

[Files]
Source: "{#SourceRoot}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\{#MyAppExeName}.config"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\PdfiumViewer.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\x64\pdfium.dll"; DestDir: "{app}\x64"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Comment: "启动打印机共享服务"
Name: "{group}\使用说明"; Filename: "{app}\README.md"; Comment: "查看使用说明"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{commondesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/f /im {#MyAppExeName}"; Flags: runhidden skipifdoesntexist; RunOnceId: "KillAppBeforeUninstall"
Filename: "{sys}\schtasks.exe"; Parameters: "/delete /tn IppServerAutoStart /f"; Flags: runhidden; RunOnceId: "RemoveAutoStartTask"
Filename: "{sys}\reg.exe"; Parameters: "delete ""HKCU\Software\Microsoft\Windows\CurrentVersion\Run"" /v IPPServerHost /f"; Flags: runhidden; RunOnceId: "RemoveLegacyRunKey"

[Code]

// Inno Setup 6 移除了 PChar，改用 String + ...W 系列 API；5.x 保持原写法，两边都能编译。
#if VER >= EncodeVer(6,0,0)
function GetDiskFreeSpaceW(lpRootPathName: String;
  var lpSectorsPerCluster, lpBytesPerSector,
      lpNumberOfFreeClusters, lpTotalNumberOfClusters: DWORD): BOOL;
  external 'GetDiskFreeSpaceW@kernel32.dll stdcall';
#else
function GetDiskFreeSpaceA(lpRootPathName: PChar;
  var lpSectorsPerCluster, lpBytesPerSector,
      lpNumberOfFreeClusters, lpTotalNumberOfClusters: DWORD): BOOL;
  external 'GetDiskFreeSpaceA@kernel32.dll stdcall';
#endif

function DriveHasEnoughSpace(const Root: String; const MinMB: Integer): Boolean;
var
  SectorsPerCluster, BytesPerSector, FreeClusters, TotalClusters: DWORD;
  FreeMB: Double;
begin
  Result := False;
#if VER >= EncodeVer(6,0,0)
  if GetDiskFreeSpaceW(Root, SectorsPerCluster, BytesPerSector, FreeClusters, TotalClusters) then
#else
  if GetDiskFreeSpaceA(PChar(Root), SectorsPerCluster, BytesPerSector, FreeClusters, TotalClusters) then
#endif
  begin
    FreeMB := Double(SectorsPerCluster) * Double(BytesPerSector) * Double(FreeClusters) / 1024 / 1024;
    Result := FreeMB >= MinMB;
  end;
end;

function GetDefaultDir(Param: String): String;
begin
  Result := ExpandConstant('{sd}\Program Files\IPP Server');

  if DirExists('D:\') and DriveHasEnoughSpace('D:\', 300) then
  begin
    Result := 'D:\Program Files\IPP Server';
  end;
end;

function IsDotNet47OrLater: Boolean;
var
  Release: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', Release)
            and (Release >= 460798);
end;

function InitializeSetup: Boolean;
var
  Answer: Integer;
begin
  Result := True;

  if not IsDotNet47OrLater then
  begin
    Answer := MsgBox(
      '检测到本机未安装 .NET Framework 4.7 或更高版本。' + #13#10 + #13#10 +
      '本程序运行时需要 .NET Framework 4.7 及以上（Windows 10 1709 之后与 Windows 11 已自带）。' + #13#10 + #13#10 +
      '请先下载安装后再运行程序：' + #13#10 +
      'https://dotnet.microsoft.com/download/dotnet-framework' + #13#10 + #13#10 +
      '是否仍要继续安装？（安装完成后程序可能无法启动）',
      mbConfirmation, MB_YESNO);

    if Answer = IDNO then
    begin
      Result := False;
    end;
  end;
end;

procedure KillRunningApp;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/f /im {#MyAppExeName}', '', SW_HIDE,
    ewWaitUntilTerminated, ResultCode);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
  begin
    KillRunningApp;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    KillRunningApp;
  end;
end;
