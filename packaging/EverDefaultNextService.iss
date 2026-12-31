; This is a separate, explicitly elevated installation. SCM must never run
; the copy under the desktop user's writable installation directory.
#define VersionText "3.0.0-preview.11"
#define ServiceFolder "EverDefault Next Service"
#define ExeName "EverDefault.Next.exe"

[Setup]
AppId={{89C99036-A534-4A1F-B6F0-5C300A1B837E}
AppName={#ServiceFolder}
AppVersion={#VersionText}
VersionInfoVersion=3.0.0.11
VersionInfoTextVersion={#VersionText}
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DefaultDirName={commonpf64}\{#ServiceFolder}
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableWelcomePage=no
UsePreviousAppDir=no
AllowCancelDuringInstall=no
WizardStyle=modern
SetupIconFile=..\App\Assets\logo.ico
UninstallDisplayIcon={app}\{#ExeName}
CloseApplications=no
RestartApplications=no
OutputDir=..\artifacts\setup
OutputBaseFilename=EverDefault-Next-ServiceSetup
Compression=lzma2/fast
SolidCompression=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
#if FileExists(CompilerPath + "\Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#endif

[Messages]
WelcomeLabel2=Install the optional read-only EverDefaultNext Windows service.%n%nThe service will be registered for manual start under LocalService and left stopped. Use Windows Services to select the same standard user as the desktop before starting it. Personal rules and EverDefault 2.x are left alone.
FinishedLabel=The read-only service is installed. In Windows Services, configure the Log On account for EverDefaultNext before starting it. See docs\service.md in the installation folder.

[Files]
Source: "..\artifacts\win-x64\*"; Excludes: "{#ExeName}"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\artifacts\win-x64\{#ExeName}"; DestDir: "{app}"; Flags: ignoreversion; AfterInstall: RegisterNextService

[Code]
const
  ServiceName = 'EverDefaultNext';
  ServiceKey = 'SYSTEM\CurrentControlSet\Services\EverDefaultNext';
  ScConnect = $0001;
  ScCreate = $0002;
  ServiceQueryStatus = $0004;
  DeleteAccess = $10000;
  OwnProcess = $0010;
  ManualStart = 3;
  NormalError = 1;
  Stopped = 1;

type
  TServiceStatus = record
    ServiceType, CurrentState, Accepted, ExitCode, SpecificCode, Checkpoint, WaitHint: LongWord;
  end;

function OpenSCManager(Machine, Database: THandle; Access: LongWord): THandle;
  external 'OpenSCManagerW@advapi32.dll stdcall';
function OpenService(Manager: THandle; Name: String; Access: LongWord): THandle;
  external 'OpenServiceW@advapi32.dll stdcall';
function CreateService(Manager: THandle; Name, DisplayName: String;
  Access, Kind, StartMode, Errors: LongWord; Image: String;
  GroupName, Tag, Dependencies: THandle; Account: String; Password: THandle): THandle;
  external 'CreateServiceW@advapi32.dll stdcall';
function QueryServiceStatus(Service: THandle; var Status: TServiceStatus): Boolean;
  external 'QueryServiceStatus@advapi32.dll stdcall';
function DeleteService(Service: THandle): Boolean;
  external 'DeleteService@advapi32.dll stdcall';
function CloseServiceHandle(Handle: THandle): Boolean;
  external 'CloseServiceHandle@advapi32.dll stdcall';

function ServiceDirectory: String;
begin
  Result := ExpandConstant('{commonpf64}\{#ServiceFolder}');
end;

function ServiceImage: String;
begin
  Result := '"' + ServiceDirectory + '\{#ExeName}" --service';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if CompareText(ExpandConstant('{app}'), ServiceDirectory) <> 0 then
    Result := 'Only the fixed Program Files service directory is supported.'
  else if DirExists(ServiceDirectory) or FileExists(ServiceDirectory) or RegKeyExists(HKLM64, ServiceKey) then
    Result := 'An existing service or directory was found. Stop and uninstall the older Next service first.';
end;

procedure RegisterNextService;
var
  Manager, Service: THandle;
begin
  if CompareText(ExpandConstant('{app}'), ServiceDirectory) <> 0 then
    RaiseException('Unexpected service path.');
  Manager := OpenSCManager(0, 0, ScConnect or ScCreate);
  if Manager = 0 then RaiseException('Could not open Windows Service Control Manager.');
  try
    Service := CreateService(Manager, ServiceName, 'EverDefault Next (read-only)',
      ServiceQueryStatus, OwnProcess, ManualStart, NormalError, ServiceImage,
      0, 0, 0, 'NT AUTHORITY\LocalService', 0);
    if Service = 0 then RaiseException('Could not register EverDefaultNext. No existing service was replaced.');
    CloseServiceHandle(Service);
  finally
    CloseServiceHandle(Manager);
  end;
end;

function CheckService(Remove: Boolean): Boolean;
var
  Manager, Service: THandle;
  Status: TServiceStatus;
  Image: String;
begin
  Result := False;
  if CompareText(ExpandConstant('{app}'), ServiceDirectory) <> 0 then Exit;
  if not RegKeyExists(HKLM64, ServiceKey) then
  begin
    Result := True;
    Exit;
  end;
  Manager := OpenSCManager(0, 0, ScConnect);
  if Manager = 0 then Exit;
  try
    Service := OpenService(Manager, ServiceName, ServiceQueryStatus or DeleteAccess);
    if Service = 0 then Exit;
    try
      if not RegQueryStringValue(HKLM64, ServiceKey, 'ImagePath', Image) then Exit;
      if CompareText(Image, ServiceImage) <> 0 then Exit;
      if not QueryServiceStatus(Service, Status) then Exit;
      if Status.CurrentState <> Stopped then Exit;
      if Remove then Result := DeleteService(Service)
      else Result := True;
    finally
      CloseServiceHandle(Service);
    end;
  finally
    CloseServiceHandle(Manager);
  end;
end;

function InitializeUninstall(): Boolean;
begin
  Result := CheckService(False);
  if not Result then
    SuppressibleMsgBox('Stop EverDefaultNext and verify its executable path before uninstalling.', mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    if not CheckService(True) then RaiseException('Could not remove the verified service.');
end;
