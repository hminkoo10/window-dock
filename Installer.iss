#define AppName "창을 지배하는 강한 사람이 돼라"
#define AppExeName AppName + ".exe"
#ifndef PayloadDir
  #define PayloadDir AddBackslash(SourcePath) + "publish"
#endif
#define PayloadPrefix AddBackslash(PayloadDir) + AppName
#define AppExePath PayloadPrefix + ".exe"
#define AppVersion GetVersionNumbersString(AppExePath)

[Setup]
AppId={{8CAEC22E-477E-4F44-AB78-EC1CC6BBABDD}
AppName={#AppName}
AppVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} 설치
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\{#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
MinVersion=10.0.14393
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=release
OutputBaseFilename=WindowDock-Setup-win-x64
SetupIconFile=Assets\WindowDock.ico
UninstallDisplayIcon={app}\{#AppExeName}
AppMutex=Local\WindowDock.Installation
CloseApplications=no
WizardStyle=modern light
Compression=lzma2/fast
SolidCompression=yes

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#AppExePath}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PayloadPrefix}.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PayloadPrefix}.deps.json"; DestDir: "{app}"
Source: "{#PayloadPrefix}.runtimeconfig.json"; DestDir: "{app}"
Source: "ThirdParty\dotnet\*.txt"; DestDir: "{app}\ThirdParty\dotnet"

[Icons]
Name: "{userprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent
