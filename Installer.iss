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
#ifdef SignUninstaller
SignedUninstaller=yes
SignedUninstallerDir={#SignUninstallerDir}
#endif
SetupIconFile=Assets\WindowDock.ico
UninstallDisplayIcon={app}\{#AppExeName}
AppMutex=Local\WindowDock.Installation
SetupMutex=Local\WindowDock.Setup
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
Source: "LICENSE"; DestDir: "{app}"
Source: "ThirdParty\dotnet\*.txt"; DestDir: "{app}\ThirdParty\dotnet"

[Icons]
Name: "{userprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent

[Code]
const
  SynchronizeAccess = $00100000;
  WaitObjectSignaled = 0;

function OpenUpdateProcess(DesiredAccess: LongWord; InheritHandle: Boolean;
  ProcessId: LongWord): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForUpdateProcess(ProcessHandle: THandle; Milliseconds: LongWord): LongWord;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseUpdateProcess(ProcessHandle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function InitializeSetup(): Boolean;
var
  PreviousPid: Integer;
  PreviousProcess: THandle;
begin
  Result := True;
  PreviousPid := StrToIntDef(ExpandConstant('{param:UPDATEPID|0}'), 0);
  if PreviousPid <= 0 then
    Exit;

  PreviousProcess := OpenUpdateProcess(SynchronizeAccess, False, PreviousPid);
  if PreviousProcess = 0 then
    Exit;

  try
    Result := WaitForUpdateProcess(PreviousProcess, 15000) = WaitObjectSignaled;
  finally
    CloseUpdateProcess(PreviousProcess);
  end;

  if not Result then
    SuppressibleMsgBox('이전 앱이 종료된 뒤 다시 업데이트하세요.', mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  StartupDirectory, ShortcutName, ShortcutPath: String;
  Shell, StartupFolder, ShortcutItem, Shortcut: Variant;
begin
  if CurUninstallStep <> usUninstall then
    Exit;

  StartupDirectory := ExpandConstant('{userstartup}');
  ShortcutName := '{#AppName}.lnk';
  ShortcutPath := AddBackslash(StartupDirectory) + ShortcutName;
  if not FileExists(ShortcutPath) then
    Exit;

  try
    Shell := CreateOleObject('Shell.Application');
    StartupFolder := Shell.NameSpace(StartupDirectory);
    ShortcutItem := StartupFolder.ParseName(ShortcutName);
    Shortcut := ShortcutItem.GetLink;
    if (CompareText(Shortcut.Path, ExpandConstant('{app}\{#AppExeName}')) = 0) and
        (Shortcut.Arguments = '') then
    begin
      if not DeleteFile(ShortcutPath) then
        Log('Unable to remove the login startup shortcut.');
    end;
  except
    Log('Unable to inspect the login startup shortcut: ' + GetExceptionMessage);
  end;
end;
