#define MyAppName "DRIFTR"
#define MyAppVersion "2.2.1"
#define MyFileVersion "2.2.1.0"
#define MyPayloadDir "..\artifacts\DRIFTR-2.2.1-win-x64"
#define MyAppPublisher "DRIFTR"
#define MyAppExeName "DRIFTR.exe"

[Setup]
; This identity is permanent. Every future DRIFTR installer must reuse it.
AppId={{7B167009-F34A-4CAD-829E-47310861AA48}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\DRIFTR
DefaultGroupName=DRIFTR
DisableWelcomePage=no
DisableDirPage=no
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0
OutputDir=..\artifacts\installer
OutputBaseFilename=DRIFTR-Setup-{#MyAppVersion}
SetupIconFile=..\Assets\driftr.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter={#MyAppExeName}
RestartApplications=no
SetupMutex=DRIFTR-Installer-7B167009-F34A-4CAD-829E-47310861AA48
UsePreviousAppDir=yes
UsePreviousGroup=yes
UsePreviousTasks=yes
VersionInfoVersion={#MyFileVersion}
VersionInfoProductVersion={#MyFileVersion}
VersionInfoProductName={#MyAppName}
VersionInfoDescription=DRIFTR Setup
VersionInfoCompany={#MyAppPublisher}
VersionInfoCopyright=DRIFTR
SetupLogging=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#MyPayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\DRIFTR"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; AppUserModelID: "DRIFTR.Desktop"
Name: "{autodesktop}\DRIFTR"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; AppUserModelID: "DRIFTR.Desktop"; Tasks: desktopicon

[Run]
; In-app update only (DRIFTR 2.2.0+): DRIFTR starts this installer with /SILENT /DRIFTRRELAUNCH=1 after closing itself,
; and this entry reopens it once the upgrade has succeeded. Interactive installs are unchanged (skipifnotsilent), and a
; silent install without /DRIFTRRELAUNCH=1 never starts DRIFTR. Per-user setup: it runs as the same user, unelevated.
Filename: "{app}\{#MyAppExeName}"; Parameters: "--after-update"; Flags: nowait postinstall skipifnotsilent; Check: RelaunchRequested

[Code]
function RelaunchRequested: Boolean;
begin
  Result := ExpandConstant('{param:DRIFTRRELAUNCH|0}') = '1';
end;

function IsDirectInstallPath(Path: String): Boolean;
var
  Parent: String;
  Entry: TFindRec;
begin
  Result := False;
  while True do
  begin
    Parent := ExtractFileDir(Path);
    if (Parent = '') or (Parent = Path) then Break;
    if FindFirst(Path, Entry) then
    begin
      try
        { Require a real directory with the requested long name and reject junctions and symlinks. }
        if ((Entry.Attributes and $10) = 0) or ((Entry.Attributes and $400) <> 0) or
           (CompareText(Entry.Name, ExtractFileName(Path)) <> 0) then Exit;
      finally
        FindClose(Entry);
      end;
    end
    else if DirExists(Path) or FileExists(Path) then Exit;
    Path := Parent;
  end;
  Result := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Target: String;
begin
  Result := '';
  Target := RemoveBackslashUnlessRoot(ExpandFileName(WizardDirValue));
  if not IsDirectInstallPath(Target) then
  begin
    Result := 'Select a regular installation folder without redirected directories or path aliases.';
    Exit;
  end;
  Target := Lowercase(AddBackslash(Target));
  if (Pos(Lowercase(ExpandConstant('{localappdata}\Programs\DRIFTR-OwnerPreview\')), Target) = 1) or
     (Pos(Lowercase(ExpandConstant('{localappdata}\DRIFTR-OwnerPreview\')), Target) = 1) or
     (Pos(Lowercase(ExpandConstant('{localappdata}\DRIFTR\')), Target) = 1) or
     FileExists(AddBackslash(WizardDirValue) + 'DRIFTR-OwnerPreview.exe') then
    Result := 'Select the regular DRIFTR installation folder. The Owner Preview uses a separate installation.';
end;
