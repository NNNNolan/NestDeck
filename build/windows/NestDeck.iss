#ifndef AppVersion
  #error AppVersion must be supplied by package-windows.ps1
#endif

[Setup]
; Keep the installed product identity so upgrades use the existing uninstall entry.
AppId=Remote.Desktop
AppName=NestDeck
AppVersion={#AppVersion}
AppVerName=NestDeck {#AppVersion}
VersionInfoVersion={#NumericVersion}
DefaultDirName={localappdata}\Programs\NestDeck
DefaultGroupName=NestDeck
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
UninstallDisplayIcon={app}\{code:GetExecutableName}
CloseApplicationsFilter=NestDeck-win-x64.exe,NestDeck-win-arm64.exe
RestartApplications=no
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\..\src\NestDeck\Assets\NestDeck.ico
LicenseFile={#LicensePath}
#ifdef OnlineInstaller
ArchitecturesAllowed=x64compatible or arm64
ArchitecturesInstallIn64BitMode=x64compatible or arm64
ArchiveExtraction=full
#else
  #if RuntimeIdentifier == "win-arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
  #else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
  #endif
#endif

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
#ifdef OnlineInstaller
Source: "https://github.com/{#GitHubRepo}/releases/download/v{#AppVersion}/NestDeck-{#AppVersion}-win-arm64.zip"; DestName: "NestDeck-{#AppVersion}-win-arm64.zip"; DestDir: "{app}"; ExternalSize: {#arm64Size}; Hash: "{#arm64Hash}"; Flags: external download extractarchive recursesubdirs ignoreversion; Check: PreferArm64Files
Source: "https://github.com/{#GitHubRepo}/releases/download/v{#AppVersion}/NestDeck-{#AppVersion}-win-x64.zip"; DestName: "NestDeck-{#AppVersion}-win-x64.zip"; DestDir: "{app}"; ExternalSize: {#x64Size}; Hash: "{#x64Hash}"; Flags: external download extractarchive recursesubdirs ignoreversion; Check: PreferX64Files
#else
Source: "{#BinaryPath}"; DestDir: "{app}"; DestName: "{#BinaryName}"; Flags: ignoreversion
Source: "{#LicensePath}"; DestDir: "{app}"; DestName: "LICENSES.txt"; Flags: ignoreversion
#endif

[Icons]
Name: "{autoprograms}\NestDeck"; Filename: "{app}\{code:GetExecutableName}"; WorkingDir: "{app}"
Name: "{autodesktop}\NestDeck"; Filename: "{app}\{code:GetExecutableName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{code:GetExecutableName}"; Description: "Launch NestDeck"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{code:GetExecutableName}"; WorkingDir: "{app}"; Flags: nowait skipifnotsilent; Check: IsApplicationUpdate

[Code]
function OpenProcess(Access: Cardinal; Inherit: Boolean; ProcessId: Cardinal): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function IsApplicationUpdate: Boolean;
begin
  Result := StrToIntDef(ExpandConstant('{param:RemoteUpdate|0}'), 0) > 0;
end;

function InitializeSetup: Boolean;
var
  Previous: THandle;
begin
  Result := True;
  if not IsApplicationUpdate then Exit;
  Previous := OpenProcess($00100000, False, StrToInt(ExpandConstant('{param:RemoteUpdate}')));
  if Previous = 0 then Exit;
  try
    Result := WaitForSingleObject(Previous, 60000) = 0;
    if not Result then
      MsgBox('NestDeck is still running. Close it and retry the update.', mbError, MB_OK);
  finally
    CloseHandle(Previous);
  end;
end;

function GetExecutableName(Param: String): String;
begin
#ifdef OnlineInstaller
  if IsArm64 then
    Result := 'NestDeck-win-arm64.exe'
  else
    Result := 'NestDeck-win-x64.exe';
#else
  Result := '{#BinaryName}';
#endif
end;

function PreviousExecutablePath: String;
begin
  Result := '';
  if not PathSame(WizardForm.PrevAppDir, ExpandConstant('{app}')) then Exit;
  Result := GetExecutableName('');
  StringChangeEx(Result, 'NestDeck-', 'Remote-', False);
  Result := ExpandConstant('{app}\') + Result;
end;

procedure RegisterExistingExecutable(const FilePath: String);
begin
  if (FilePath = '') or not FileExists(FilePath) then Exit;
  if not RegisterExtraCloseApplicationsResource(False, FilePath) then
    Log('Could not register executable with Restart Manager: ' + FilePath);
end;

procedure RegisterExtraCloseApplicationsResources;
begin
  { The renamed executable and files inside the online ZIP have no direct [Files] entry. }
  RegisterExistingExecutable(PreviousExecutablePath);
#ifdef OnlineInstaller
  RegisterExistingExecutable(ExpandConstant('{app}\') + GetExecutableName(''));
#endif
end;

procedure RemoveLegacyShortcut(const LinkPath, PreviousExe: String);
var
  Shell, Shortcut: Variant;
begin
  if not FileExists(LinkPath) then Exit;
  try
    Shell := CreateOleObject('WScript.Shell');
    Shortcut := Shell.CreateShortcut(LinkPath);
    if not PathSame(Shortcut.TargetPath, PreviousExe) or
       not PathSame(Shortcut.WorkingDirectory, ExpandConstant('{app}')) or
       (Shortcut.Arguments <> '') then Exit;
    if not DeleteFile(LinkPath) then
      Log('Could not remove previous shortcut ' + LinkPath);
  except
    Log('Could not inspect ' + LinkPath + '. ' + GetExceptionMessage);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  PreviousExe: String;
begin
  if CurStep <> ssPostInstall then Exit;
  PreviousExe := PreviousExecutablePath;
  if (PreviousExe = '') or not FileExists(PreviousExe) then Exit;
  RemoveLegacyShortcut(ExpandConstant('{autoprograms}\Remote.lnk'), PreviousExe);
  RemoveLegacyShortcut(ExpandConstant('{autodesktop}\Remote.lnk'), PreviousExe);
end;

#ifdef OnlineInstaller
function PreferArm64Files: Boolean;
begin
  Result := IsArm64;
end;

function PreferX64Files: Boolean;
begin
  Result := not PreferArm64Files and IsX64Compatible;
end;
#endif
