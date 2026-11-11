#ifndef AppVersion
  #error AppVersion must be supplied by package.ps1.
#endif
#ifndef PayloadDirectory
  #error PayloadDirectory must be supplied by package.ps1.
#endif
#ifndef OutputDirectory
  #error OutputDirectory must be supplied by package.ps1.
#endif
#define ProductName "TYsearch"
#define ProductId "{9A7F9151-687F-4BE8-AC87-5D4F0A3381C6}"

[Setup]
AppId={{#ProductId}
AppName={#ProductName}
AppVersion={#AppVersion}
AppVerName={#ProductName} {#AppVersion}
AppPublisher={#ProductName}
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName={#ProductName}
VersionInfoDescription=TYsearch 安装程序
DefaultDirName={localappdata}\Programs\TYsearch
DefaultGroupName={#ProductName}
DisableProgramGroupPage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
CloseApplications=yes
CloseApplicationsFilter=TYSearch.exe
RestartApplications=no
UninstallDisplayIcon={app}\TYSearch.exe
UninstallDisplayName={#ProductName} {#AppVersion}
SetupIconFile=..\src\TYSearch.App\Assets\AppIcon.ico
OutputDir={#OutputDirectory}
OutputBaseFilename=TYsearch-{#AppVersion}-Setup-win-x64
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
InfoBeforeFile={#PayloadDirectory}\RELEASE-NOTES.txt
UsePreviousTasks=no
SetupLogging=yes
DisableWelcomePage=no

[Languages]
Name: "chinesesimp"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "autostart"; Description: "登录 Windows 后自动启动 TYsearch"; GroupDescription: "启动选项："
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："; Flags: unchecked

[Files]
Source: "{#PayloadDirectory}\*"; DestDir: "{app}"; Excludes: "data\*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PayloadDirectory}\data\models\*"; DestDir: "{app}\data\models"; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall

[Dirs]
Name: "{app}\data"; Flags: uninsneveruninstall

[Icons]
Name: "{group}\TYsearch"; Filename: "{app}\TYSearch.exe"; WorkingDir: "{app}"
Name: "{group}\卸载 TYsearch"; Filename: "{uninstallexe}"
Name: "{autodesktop}\TYsearch"; Filename: "{app}\TYSearch.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TYsearch"; ValueData: """{app}\TYSearch.exe"""; Tasks: autostart

[Run]
Filename: "{app}\TYSearch.exe"; Description: "运行 TYsearch"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#ProductId}_is1';
var
  PreviousDirectory: String;
  StartupConfigured: Boolean;
  StartupDefaultPending: Boolean;

procedure InitializeWizard;
begin
  { Read the actual setting so an upgrade respects changes made inside the app. }
  if RegQueryStringValue(HKCU64, UninstallKey, 'InstallLocation', PreviousDirectory) then
    StartupConfigured := RegValueExists(HKCU64, RunKey, 'TYsearch')
  else
    StartupConfigured := True;
  { Explicit unattended task choices take precedence over interactive defaults. }
  StartupDefaultPending :=
    (ExpandConstant('{param:TASKS|__not_specified__}') = '__not_specified__') and
    (ExpandConstant('{param:MERGETASKS|__not_specified__}') = '__not_specified__');
end;

procedure RegisterExtraCloseApplicationsResources;
begin
  { Also close the previous installation when the user chooses a new directory. }
  if PreviousDirectory <> '' then
    RegisterExtraCloseApplicationsResource(True, AddBackslash(PreviousDirectory) + 'TYSearch.exe');
end;

function InitializeUninstall: Boolean;
begin
  Result := False;
  { Setup uses Restart Manager; uninstall still protects a running application. }
  while CheckForMutexes('TYSearch.App.SingleInstance') do
    if SuppressibleMsgBox('TYsearch 正在运行，请先退出程序再继续卸载。',
      mbInformation, MB_OKCANCEL, IDCANCEL) <> IDOK then Exit;
  Result := True;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  { Tasks do not exist in InitializeWizard; apply once after Inno creates them. }
  if (CurPageID = wpSelectTasks) and StartupDefaultPending then
  begin
    StartupDefaultPending := False;
    if StartupConfigured then
    begin
      WizardSelectTasks('autostart');
      Log('Autostart task default: enabled (first install or current Run state).');
    end
    else
    begin
      WizardSelectTasks('!autostart');
      Log('Autostart task default: disabled (current Run state).');
    end;
  end;
end;

function IsOwnedStartup(const Command, Directory: String): Boolean;
begin
  Result := (Directory <> '') and
    (CompareText(Command, '"' + AddBackslash(Directory) + 'TYSearch.exe"') = 0);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Command: String;
begin
  if (CurStep = ssPostInstall) and not WizardIsTaskSelected('autostart') then
    if RegQueryStringValue(HKCU64, RunKey, 'TYsearch', Command) then
      if IsOwnedStartup(Command, ExpandConstant('{app}')) or
        IsOwnedStartup(Command, PreviousDirectory) then
        RegDeleteValue(HKCU64, RunKey, 'TYsearch');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command: String;
begin
  if CurUninstallStep = usUninstall then
    if RegQueryStringValue(HKCU64, RunKey, 'TYsearch', Command) then
      if IsOwnedStartup(Command, ExpandConstant('{app}')) then
        RegDeleteValue(HKCU64, RunKey, 'TYsearch');
  { Default to retaining personal data. Silent uninstalls never delete it. }
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent then
    if MsgBox('是否同时删除此安装目录 data 文件夹中的设置、皮肤和离线模型？' + #13#10 +
      '选择“否”可保留个人数据，供下次安装使用。', mbConfirmation,
      MB_YESNO or MB_DEFBUTTON2) = idYes then
      DelTree(ExpandConstant('{app}\data'), True, True, True);
end;
