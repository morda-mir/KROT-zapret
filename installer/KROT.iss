#define MyAppName "KROT zapret"
#ifndef MyAppVersion
  #define MyAppVersion "2.1"
#endif
#ifndef MyOutputDir
  #define MyOutputDir "Output"
#endif
#define MyAppPublisher "morda-mir"
#define MyAppExeName "KROT.exe"
#define MyRepositoryUrl "https://github.com/morda-mir/KROT-zapret"

[Setup]
AppId={{503BB53A-44CA-4754-AF87-3FD76B9894D1}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyRepositoryUrl}
AppSupportURL={#MyRepositoryUrl}/issues
AppUpdatesURL={#MyRepositoryUrl}/releases/latest
VersionInfoVersion={#MyAppVersion}
DefaultDirName={autopf64}\KROT zapret
DefaultGroupName=KROT zapret
DisableProgramGroupPage=yes
MinVersion=10.0
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
PrivilegesRequired=admin
OutputDir={#MyOutputDir}
OutputBaseFilename=KROT-Setup-{#MyAppVersion}-x64
SetupIconFile=..\assets\tray\krot-tray-off.ico
Compression=zip
SolidCompression=no
WizardStyle=modern
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\KROT.exe
AppMutex=Local\KROT-zapret-GUI-v1
CloseApplications=no
RestartApplications=no
SetupLogging=yes

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Ярлыки:"; Flags: unchecked

[Files]
Source: "..\src\KROT.App\bin\x64\Release\net48\*"; DestDir: "{app}"; Excludes: "*.pdb,*.xml"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\src\KROT.Service\bin\x64\Release\net48\*"; DestDir: "{app}\service"; Excludes: "*.pdb,*.xml"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\third_party\licenses\*"; DestDir: "{app}\licenses"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\THIRD_PARTY_NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
Type: filesandordirs; Name: "{app}\tools"
Type: filesandordirs; Name: "{app}\service\runtime\zapret2-v1.0.2"
Type: filesandordirs; Name: "{app}\service\runtime\zapret2-v1.0.3"
Type: filesandordirs; Name: "{app}\service\runtime\zapret2-v1.0.5.2"
Type: filesandordirs; Name: "{app}\service\runtime\telegram\tg-ws-proxy-v1.10.4"

[Icons]
Name: "{group}\KROT zapret"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{group}\Удалить KROT zapret"; Filename: "{uninstallexe}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\KROT zapret"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Запустить KROT zapret"; Flags: nowait postinstall skipifsilent runasoriginaluser; Check: IsManualInstall
Filename: "{app}\{#MyAppExeName}"; Parameters: "--after-update"; WorkingDir: "{app}"; Flags: nowait runasoriginaluser; Check: IsKrotAutoUpdate

[UninstallRun]
Filename: "{app}\service\KROT.Service.exe"; Parameters: "--uninstall-service"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveKrotService"

[Code]
const
  NetFramework48Release = 528040;
  SynchronizeProcess = $00100000;

function OpenProcess(Access: Cardinal; Inherit: Boolean; ProcessId: Cardinal): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function OldKrotProcessId(): Integer;
begin
  Result := StrToIntDef(ExpandConstant('{param:KROTUPDATEPID|0}'), 0);
end;

function IsKrotAutoUpdate(): Boolean;
begin
  Result := OldKrotProcessId() > 0;
end;

function IsManualInstall(): Boolean;
begin
  Result := not IsKrotAutoUpdate();
end;

function WaitForOldKrot(): Boolean;
var
  ProcessHandle: THandle;
begin
  ProcessHandle := OpenProcess(SynchronizeProcess, False, OldKrotProcessId());
  if ProcessHandle = 0 then
    Result := not CheckForMutexes('Local\KROT-zapret-GUI-v1')
  else
  begin
    try
      Result := WaitForSingleObject(ProcessHandle, 45000) = 0;
    finally
      CloseHandle(ProcessHandle);
    end;
  end;
end;

function InitializeSetup(): Boolean;
var
  Release: Cardinal;
begin
  Result := RegQueryDWordValue(
    HKLM64,
    'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full',
    'Release',
    Release) and (Release >= NetFramework48Release);

  if not Result then
    MsgBox(
      'Для KROT zapret требуется Microsoft .NET Framework 4.8.' + #13#10 +
      'Установите его с официального сайта Microsoft и повторите установку.',
      mbError,
      MB_OK)
  else if IsKrotAutoUpdate() then
  begin
    Result := WaitForOldKrot();
    if not Result then
      MsgBox('KROT не завершился. Закройте приложение и повторите обновление.', mbError, MB_OK);
  end;
end;

function HasCommandLineParameter(const Parameter: String): Boolean;
var
  Index: Integer;
begin
  Result := False;
  for Index := 1 to ParamCount do
  begin
    if CompareText(ParamStr(Index), Parameter) = 0 then
    begin
      Result := True;
      exit;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ServiceControlPath: String;
  ResultCode: Integer;
begin
  Result := '';
  ServiceControlPath := ExpandConstant('{sys}\net.exe');
  if Exec(
      ServiceControlPath,
      'stop KROTZapret /y',
      '',
      SW_HIDE,
      ewWaitUntilTerminated,
      ResultCode) then
    Log('KROT service stop command completed with code ' + IntToStr(ResultCode) + '.');
end;

procedure InstallKrotService();
var
  ServiceExecutable: String;
  ResultCode: Integer;
begin
  ServiceExecutable := ExpandConstant('{app}\service\KROT.Service.exe');

  if not Exec(
      ServiceExecutable,
      '--install-service',
      '',
      SW_HIDE,
      ewWaitUntilTerminated,
      ResultCode) then
    RaiseException('Не удалось запустить установку службы KROT.');

  if ResultCode <> 0 then
    RaiseException(
      'Не удалось установить службу KROT. Код ошибки: ' +
      IntToStr(ResultCode) + '.');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    InstallKrotService();
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    if HasCommandLineParameter('/DELETEUSERDATA') or
       ((not HasCommandLineParameter('/KEEPUSERDATA')) and
        (MsgBox(
          'Удалить пользовательские настройки и логи KROT?',
          mbConfirmation,
          MB_YESNO) = IDYES)) then
    begin
      DelTree(ExpandConstant('{localappdata}\KROT zapret'), True, True, True);
      DelTree(
        ExpandConstant('{commonappdata}\KROT zapret\service-state'),
        True,
        True,
        True);
    end;
  end;
end;
