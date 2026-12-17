; HSAssist installer (Inno Setup 6). Built by installer\build.ps1, which publishes the app first and passes
; the folders in with /D (Publish = the published app, Models = the models that ship, Out = where Setup goes).
#ifndef Version
  #define Version "0.1.0"
#endif
#ifndef Publish
  #error Publish folder not given (run installer\build.ps1)
#endif
#ifndef Models
  #error Models folder not given (run installer\build.ps1)
#endif
#ifndef Out
  #define Out "."
#endif

[Setup]
AppId={{6B1E5E0A-3A5C-4E57-9C6F-5B2D0B7C1A41}
AppName=AHS - Another Hitsound Software
AppVersion={#Version}
AppVerName=AHS - Another Hitsound Software {#Version} alpha
AppPublisher=AHS
DefaultDirName={autopf}\HSAssist
DefaultGroupName=HSAssist
DisableProgramGroupPage=yes
UninstallDisplayName=AHS - Another Hitsound Software
UninstallDisplayIcon={app}\HSAssist.exe
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
MinVersion=10.0.17763
Compression=lzma2/max
SolidCompression=yes
OutputDir={#Out}
OutputBaseFilename=AHS-{#Version}-alpha-setup
LicenseFile={#SourcePath}\..\LICENSE
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
; The app and the plug-in host (self-contained: no .NET install needed), without debug symbols.
Source: "{#Publish}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion
; Models that ship: the drum separator, the beat tracker and the DrumSep kit-split model (437.7 MB). The stem-cleaning and GPU packs are downloaded from Settings > Components.
Source: "{#Models}\htdemucs_ft_drums\*"; DestDir: "{app}\models\htdemucs_ft_drums"; Flags: ignoreversion
Source: "{#Models}\beat_this\*"; DestDir: "{app}\models\beat_this"; Flags: ignoreversion
Source: "{#Models}\drumsep6\drumsep_mdx23c_6stem.onnx"; DestDir: "{app}\models\drumsep6"; Flags: ignoreversion
Source: "{#SourcePath}\..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourcePath}\..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
; alpha.1 shortcuts carried the old name
Type: files; Name: "{group}\HSAssist.lnk"
Type: files; Name: "{group}\Uninstall HSAssist.lnk"
Type: files; Name: "{autodesktop}\HSAssist.lnk"

[Icons]
Name: "{group}\AHS"; Filename: "{app}\HSAssist.exe"
Name: "{group}\Uninstall AHS"; Filename: "{uninstallexe}"
Name: "{autodesktop}\AHS"; Filename: "{app}\HSAssist.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\HSAssist.exe"; Description: "Start AHS"; Flags: nowait postinstall skipifsilent

; Uninstall removes the program folder only. Projects (Documents\HSAssist\Projects), settings and caches
; (%LocalAppData%\HSAssist) and downloaded packs are the user's and stay.
