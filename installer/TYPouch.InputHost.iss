#ifndef AppVersion
  #error AppVersion must be supplied by package.ps1.
#endif
#ifndef PayloadDirectory
  #error PayloadDirectory must be supplied by package.ps1.
#endif
#ifndef OutputDirectory
  #error OutputDirectory must be supplied by package.ps1.
#endif

[Setup]
AppId={{7819B5A2-AEB9-4BF0-A0C8-987B99069E78}
AppName=TYPouch 管理员输入组件
AppVersion={#AppVersion}
AppPublisher=TYPouch
VersionInfoVersion={#AppVersion}.0
VersionInfoDescription=TYPouch 飞鼠可选管理员输入组件
DefaultDirName={commonpf64}\TYPouch Input Host
DisableDirPage=yes
UsePreviousAppDir=no
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
SetupIconFile=..\src\TYPouch.App\Assets\AppIcon.ico
OutputDir={#OutputDirectory}
OutputBaseFilename=TYPouch-{#AppVersion}-InputHost-Setup-win-x64
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
CloseApplications=no
UninstallDisplayIcon={app}\TYPouch.InputHost.exe

[Languages]
Name: "chinesesimp"; MessagesFile: "ChineseSimplified.isl"

[Files]
Source: "{#PayloadDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Code]
function Attributes(Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function IsReparsePoint(const Path: String): Boolean;
var
  Flags: Cardinal;
begin
  Flags := Attributes(Path);
  Result := (Flags <> $FFFFFFFF) and ((Flags and $400) <> 0);
end;

function RevokeInstalledInputHost(const Directory: String): Boolean;
var
  Exe: String;
  ExitCode: Integer;
begin
  Exe := AddBackslash(Directory) + 'TYPouch.InputHost.exe';
  Result := not FileExists(Exe);
  if not Result then
    if not IsReparsePoint(Exe) then
      if Exec(Exe, '--remove-all', Directory, SW_HIDE, ewWaitUntilTerminated, ExitCode) then
        Result := ExitCode = 0;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Target: String;
begin
  Result := '';
  Target := ExpandConstant('{app}');
  if (CompareText(Target, ExpandConstant('{commonpf64}\TYPouch Input Host')) <> 0) or IsReparsePoint(Target) then
    Result := '管理员输入组件只能安装到 Program Files 下的固定目录。'
  else if not RevokeInstalledInputHost(Target) then
    Result := '无法撤销旧组件的授权。请关闭飞鼠授权窗口后重试。';
end;

function InitializeUninstall: Boolean;
var
  Target: String;
begin
  Target := ExpandConstant('{app}');
  Result := (CompareText(Target, ExpandConstant('{commonpf64}\TYPouch Input Host')) = 0) and
    (not IsReparsePoint(Target)) and RevokeInstalledInputHost(Target);
  if not Result then
    SuppressibleMsgBox('无法撤销管理员输入授权，卸载已停止。请关闭飞鼠授权窗口后重试。', mbError, MB_OK, IDOK);
end;
