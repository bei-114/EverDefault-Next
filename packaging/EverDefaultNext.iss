; A per-user copy of the self-contained portable distribution. Keep this AppId
; independent of EverDefault 2.x and stable across Next upgrades.
#define ProductName "EverDefault Next"
#define ProductVersion "3.0.0-preview.11"
#define ProductExe "EverDefault.Next.exe"

[Setup]
AppId={{1D3729B4-C05C-4624-9125-D5D8E0F827D4}
AppName={#ProductName}
AppVersion={#ProductVersion}
VersionInfoVersion=3.0.0.11
VersionInfoTextVersion={#ProductVersion}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DefaultDirName={localappdata}\Programs\{#ProductName}
DefaultGroupName={#ProductName}
DisableDirPage=no
DisableProgramGroupPage=no
AllowNoIcons=yes
WizardStyle=modern
SetupIconFile=..\App\Assets\logo.ico
UninstallDisplayIcon={app}\{#ProductExe}
CloseApplications=no
RestartApplications=no
OutputDir=..\artifacts\setup
OutputBaseFilename=EverDefault-Next-Setup
Compression=lzma2/fast
SolidCompression=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
#if FileExists(CompilerPath + "\Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\artifacts\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#ProductName}"; Filename: "{app}\{#ProductExe}"; WorkingDir: "{app}"
Name: "{userdesktop}\{#ProductName}"; Filename: "{app}\{#ProductExe}"; WorkingDir: "{app}"; Tasks: desktopicon
