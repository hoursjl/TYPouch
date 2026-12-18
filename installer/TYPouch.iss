#ifndef AppVersion
  #error AppVersion must be supplied by package.ps1.
#endif
#ifndef PayloadDirectory
  #error PayloadDirectory must be supplied by package.ps1.
#endif
#ifndef OutputDirectory
  #error OutputDirectory must be supplied by package.ps1.
#endif
#ifndef InputHostSHA256
  #error InputHostSHA256 must be supplied by package.ps1.
#endif
#ifndef InputHostInstaller
  #error InputHostInstaller must be supplied by package.ps1.
#endif
#ifndef DesktopLauncher
  #error DesktopLauncher must be supplied by package.ps1.
#endif
#ifndef DesktopLauncherSHA256
  #error DesktopLauncherSHA256 must be supplied by package.ps1.
#endif
#ifndef PackageVariant
  #define PackageVariant "Full"
#endif
#ifndef ReleaseChannel
  #define ReleaseChannel "Stable"
#endif
#if PackageVariant != "Full" && PackageVariant != "Light"
  #error PackageVariant must be Full or Light.
#endif
#if PackageVariant == "Full"
  #ifndef ModelFilesInclude
    #error ModelFilesInclude must be supplied for Full packages.
  #endif
#endif
#define ProductName "TYPouch"
#define ProductId "{9A7F9151-687F-4BE8-AC87-5D4F0A3381C6}"

[Setup]
AppId={{#ProductId}
AppName={#ProductName}
AppVersion={#AppVersion}
AppVerName={#ProductName} {#AppVersion} {#ReleaseChannel} {#PackageVariant}
AppPublisher={#ProductName}
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName={#ProductName}
VersionInfoDescription=TYPouch 安装程序
DefaultDirName={localappdata}\Programs\TYPouch
UsePreviousAppDir=yes
DefaultGroupName={#ProductName}
DisableProgramGroupPage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
CloseApplications=yes
CloseApplicationsFilter=TYPouch.exe,TYSearch.exe,Everything.exe
RestartApplications=no
UninstallDisplayIcon={app}\TYPouch.exe
UninstallDisplayName={#ProductName} {#AppVersion}
SetupIconFile=..\src\TYPouch.App\Assets\AppIcon.ico
OutputDir={#OutputDirectory}
OutputBaseFilename=TYPouch-{#AppVersion}-{#PackageVariant}-Setup-win-x64
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
#if PackageVariant == "Full"
InfoBeforeFile={#PayloadDirectory}\RELEASE-NOTES.txt
#endif
UsePreviousTasks=no
SetupLogging=yes
DisableWelcomePage=no

[Languages]
Name: "chinesesimp"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "autostart"; Description: "登录 Windows 后自动启动 TYPouch"; GroupDescription: "启动选项："
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："; Flags: unchecked

#if PackageVariant == "Full"
Name: "offlinetranslation"; Description: "安装离线翻译（中英双向）"; GroupDescription: "离线组件："
Name: "offlineocr"; Description: "安装离线 OCR（识别截图文字）"; GroupDescription: "离线组件："
#endif

[Files]
Source: "{#InputHostInstaller}"; DestName: "InputHostSetup.exe"; Flags: dontcopy
Source: "{#DesktopLauncher}"; DestName: "StartTYPouch.exe"; Flags: dontcopy
Source: "{#PayloadDirectory}\*"; DestDir: "{app}"; Excludes: "\data,\Runtime\Ocr"; Flags: ignoreversion recursesubdirs createallsubdirs
#if PackageVariant == "Full"
Source: "{#PayloadDirectory}\Runtime\Ocr\*"; DestDir: "{app}\Runtime\Ocr"; Flags: ignoreversion recursesubdirs createallsubdirs; Tasks: offlineocr
  #include ModelFilesInclude
#endif

[InstallDelete]
Type: files; Name: "{app}\TYSearch.dll"
Type: files; Name: "{app}\TYSearch.deps.json"
Type: files; Name: "{app}\TYSearch.runtimeconfig.json"
Type: files; Name: "{app}\TYSearch.Commands.dll"
Type: files; Name: "{app}\TYSearch.Core.dll"
Type: files; Name: "{app}\TYSearch.FlyingMouse.Core.dll"
Type: files; Name: "{app}\TYSearch.Index.Everything.dll"
Type: files; Name: "{app}\TYSearch.Translate.dll"
Type: files; Name: "{app}\TYSearch.Web.dll"

[Dirs]
Name: "{app}\data"; Flags: uninsneveruninstall

[Icons]
Name: "{group}\TYPouch"; Filename: "{app}\TYPouch.exe"; WorkingDir: "{app}"
Name: "{group}\卸载 TYPouch"; Filename: "{uninstallexe}"
Name: "{autodesktop}\TYPouch"; Filename: "{app}\TYPouch.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TYPouch"; ValueData: """{app}\TYPouch.exe"""; Tasks: autostart; Check: not IsOnlineUpdate

[Run]
Filename: "{app}\TYPouch.exe"; Parameters: "--after-install"; Description: "运行 TYPouch"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent runasoriginaluser; Check: IsStandardSetup
Filename: "{tmp}\StartTYPouch.exe"; Parameters: """{app}"" --report-failure"; Description: "运行 TYPouch"; WorkingDir: "{tmp}"; Flags: runhidden waituntilterminated postinstall skipifsilent runascurrentuser; Check: IsElevatedSetup; BeforeInstall: PrepareDesktopLauncher

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  StartupName = 'TYPouch';
  LegacyStartupName = 'TYsearch';
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#ProductId}_is1';
  InputHostUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7819B5A2-AEB9-4BF0-A0C8-987B99069E78}_is1';
  MinimumInputHostVersion = '1.0.13';
var
  PreviousDirectory: String;
  StartupConfigured: Boolean;
  StartupDefaultPending: Boolean;

function IsOnlineUpdate: Boolean;
begin
  Result := ExpandConstant('{param:TYPouchUpdate|0}') = '1';
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := IsOnlineUpdate and
    ((PageID = wpSelectDir) or (PageID = wpSelectProgramGroup) or (PageID = wpSelectTasks));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if IsOnlineUpdate and ((PreviousDirectory = '') or
    (CompareText(AddBackslash(PreviousDirectory), AddBackslash(ExpandConstant('{app}'))) <> 0) or
    not FileExists(ExpandConstant('{app}\TYPouch.exe'))) then
    Result := '找不到对应的 TYPouch 安装目录，无法执行在线升级。';
end;

function NeedsModelFile(const Relative, ExpectedSHA256: String): Boolean;
var
  Target: String;
begin
  Target := AddBackslash(ExpandConstant('{app}\data\models')) + Relative;
  Result := True;
  if FileExists(Target) then
  begin
    try
      { Content hashes repair modified files even if size and timestamps are unchanged. }
      Result := CompareText(GetSHA256OfFile(Target), ExpectedSHA256) <> 0;
    except
      Result := True;
    end;
  end;
end;

function IsStandardSetup: Boolean;
begin
  Result := not IsAdmin;
end;

function IsElevatedSetup: Boolean;
begin
  Result := IsAdmin;
end;

procedure InitializeWizard;
begin
  { Migrate the previous default Start menu folder while preserving custom names. }
  if CompareText(WizardForm.GroupEdit.Text, 'TYsearch') = 0 then
    WizardForm.GroupEdit.Text := '{#ProductName}';

  { Read the actual setting so an upgrade respects changes made inside the app. }
  if RegQueryStringValue(HKCU64, UninstallKey, 'InstallLocation', PreviousDirectory) then
    StartupConfigured := RegValueExists(HKCU64, RunKey, StartupName) or
      RegValueExists(HKCU64, RunKey, LegacyStartupName)
  else
    StartupConfigured := True;
  { Explicit unattended task choices take precedence over interactive defaults. }
  StartupDefaultPending :=
    (ExpandConstant('{param:TASKS|__not_specified__}') = '__not_specified__') and
    (ExpandConstant('{param:MERGETASKS|__not_specified__}') = '__not_specified__');
end;

procedure RegisterExtraCloseApplicationsResources;
begin
  { Include an orphaned private engine even when the main application has exited. }
  RegisterExtraCloseApplicationsResource(True, ExpandConstant('{app}\engine\Everything.exe'));
  { Also close the previous installation when the user chooses a new directory. }
  if PreviousDirectory <> '' then
  begin
    RegisterExtraCloseApplicationsResource(True, AddBackslash(PreviousDirectory) + 'TYPouch.exe');
    RegisterExtraCloseApplicationsResource(True, AddBackslash(PreviousDirectory) + 'TYSearch.exe');
    RegisterExtraCloseApplicationsResource(True, AddBackslash(PreviousDirectory) + 'engine\Everything.exe');
  end;
end;

function InitializeUninstall: Boolean;
begin
  Result := False;
  { Setup uses Restart Manager; uninstall still protects a running application. }
  while CheckForMutexes('TYPouch.App.SingleInstance,TYSearch.App.SingleInstance') do
    if SuppressibleMsgBox('TYPouch 正在运行，请先退出程序再继续卸载。',
      mbInformation, MB_OKCANCEL, IDCANCEL) <> IDOK then Exit;
  Result := True;
end;

procedure PrepareDesktopLauncher;
begin
  ExtractTemporaryFile('StartTYPouch.exe');
  if CompareText(GetSHA256OfFile(ExpandConstant('{tmp}\StartTYPouch.exe')), '{#DesktopLauncherSHA256}') <> 0 then
    RaiseException('TYPouch 启动组件校验失败。');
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
    ((CompareText(Command, '"' + AddBackslash(Directory) + 'TYPouch.exe"') = 0) or
     (CompareText(Command, '"' + AddBackslash(Directory) + 'TYSearch.exe"') = 0));
end;

procedure RemoveOwnedStartup(const Name, Previous: String);
var
  Command: String;
begin
  if RegQueryStringValue(HKCU64, RunKey, Name, Command) then
    if IsOwnedStartup(Command, ExpandConstant('{app}')) or IsOwnedStartup(Command, Previous) then
      RegDeleteValue(HKCU64, RunKey, Name);
end;

function CanReuseInputHost: Boolean;
var
  Directory, Version: String;
  Installed, Minimum: Int64;
begin
  { Keep existing host authorizations when the installed component is compatible. }
  Directory := ExpandConstant('{commonpf64}\TYPouch Input Host');
  Result := RegQueryStringValue(HKLM64, InputHostUninstallKey, 'DisplayVersion', Version) and
    StrToVersion(Version, Installed) and StrToVersion(MinimumInputHostVersion, Minimum) and
    (ComparePackedVersion(Installed, Minimum) >= 0) and
    FileExists(AddBackslash(Directory) + 'TYPouch.InputHost.exe') and
    FileExists(AddBackslash(Directory) + 'TYPouch.FlyingMouse.InputHost.exe') and
    FileExists(AddBackslash(Directory) + 'TYPouch.FlyingMouse.InputHost.dll');
end;

procedure InstallInputHost;
var
  ExitCode: Integer;
  Completed: Boolean;
begin
  if CanReuseInputHost then
  begin
    Log('Compatible administrator input component already installed.');
    Exit;
  end;
  Completed := False;
  try
    ExtractTemporaryFile('InputHostSetup.exe');
    if CompareText(GetSHA256OfFile(ExpandConstant('{tmp}\InputHostSetup.exe')), '{#InputHostSHA256}') = 0 then
      if ShellExec('runas', ExpandConstant('{tmp}\InputHostSetup.exe'),
      '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', ExpandConstant('{tmp}'),
      SW_SHOWNORMAL, ewWaitUntilTerminated, ExitCode) then
      Completed := ExitCode = 0;
  except
    Log('Could not start the administrator input component setup.');
  end;
  if Completed then
    Log('Administrator input component installed.')
  else
  begin
    Log('Administrator input component was not installed.');
    SuppressibleMsgBox('管理员输入组件未安装。TYPouch 已安装，可正常使用普通窗口。' + #13#10 +
      '如需控制管理员窗口，请重新运行本安装包，并确认 Windows 管理员授权。', mbInformation, MB_OK, IDOK);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    InstallInputHost;
    if not IsOnlineUpdate then
    begin
      RemoveOwnedStartup(LegacyStartupName, PreviousDirectory);
      if not WizardIsTaskSelected('autostart') then
        RemoveOwnedStartup(StartupName, PreviousDirectory);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    RemoveOwnedStartup(StartupName, '');
    RemoveOwnedStartup(LegacyStartupName, '');
  end;
  { Default to retaining personal data. Silent uninstalls never delete it. }
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent then
    if MsgBox('是否同时删除此安装目录 data 文件夹中的设置、皮肤和离线模型？' + #13#10 +
      '选择“否”可保留个人数据，供下次安装使用。', mbConfirmation,
      MB_YESNO or MB_DEFBUTTON2) = idYes then
      DelTree(ExpandConstant('{app}\data'), True, True, True);
end;
