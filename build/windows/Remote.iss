#ifndef AppVersion
  #error AppVersion must be supplied by package-windows.ps1
#endif

[Setup]
AppId=Remote.Desktop
AppName=Remote
AppVersion={#AppVersion}
AppVerName=Remote {#AppVersion}
VersionInfoVersion={#NumericVersion}
DefaultDirName={localappdata}\Programs\Remote
DefaultGroupName=Remote
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
UninstallDisplayIcon={app}\{code:GetExecutableName}
CloseApplicationsFilter=Remote-win-x64.exe,Remote-win-arm64.exe
RestartApplications=no
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\..\src\Remote.UI\Assets\Remote.ico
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
Source: "https://github.com/{#GitHubRepo}/releases/download/v{#AppVersion}/Remote-{#AppVersion}-win-arm64.zip"; DestName: "Remote-{#AppVersion}-win-arm64.zip"; DestDir: "{app}"; ExternalSize: {#arm64Size}; Hash: "{#arm64Hash}"; Flags: external download extractarchive recursesubdirs ignoreversion; Check: PreferArm64Files
Source: "https://github.com/{#GitHubRepo}/releases/download/v{#AppVersion}/Remote-{#AppVersion}-win-x64.zip"; DestName: "Remote-{#AppVersion}-win-x64.zip"; DestDir: "{app}"; ExternalSize: {#x64Size}; Hash: "{#x64Hash}"; Flags: external download extractarchive recursesubdirs ignoreversion; Check: PreferX64Files
#else
Source: "{#BinaryPath}"; DestDir: "{app}"; DestName: "{#BinaryName}"; Flags: ignoreversion
Source: "{#LicensePath}"; DestDir: "{app}"; DestName: "LICENSES.txt"; Flags: ignoreversion
#endif

[Icons]
Name: "{autoprograms}\Remote"; Filename: "{app}\{code:GetExecutableName}"; WorkingDir: "{app}"
Name: "{autodesktop}\Remote"; Filename: "{app}\{code:GetExecutableName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{code:GetExecutableName}"; Description: "Launch Remote"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{code:GetExecutableName}"; WorkingDir: "{app}"; Flags: nowait skipifnotsilent; Check: IsRemoteUpdate

[Code]
function OpenProcess(Access: Cardinal; Inherit: Boolean; ProcessId: Cardinal): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function IsRemoteUpdate: Boolean;
begin
  Result := StrToIntDef(ExpandConstant('{param:RemoteUpdate|0}'), 0) > 0;
end;

function InitializeSetup: Boolean;
var
  Previous: THandle;
begin
  Result := True;
  if not IsRemoteUpdate then Exit;
  Previous := OpenProcess($00100000, False, StrToInt(ExpandConstant('{param:RemoteUpdate}')));
  if Previous = 0 then Exit;
  try
    Result := WaitForSingleObject(Previous, 60000) = 0;
    if not Result then
      MsgBox('Remote is still running. Close it and retry the update.', mbError, MB_OK);
  finally
    CloseHandle(Previous);
  end;
end;

function GetExecutableName(Param: String): String;
begin
#ifdef OnlineInstaller
  if IsArm64 then
    Result := 'Remote-win-arm64.exe'
  else
    Result := 'Remote-win-x64.exe';
#else
  Result := '{#BinaryName}';
#endif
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
