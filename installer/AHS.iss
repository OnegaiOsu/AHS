; AHS installer (Inno Setup 6). Built by installer\build.ps1, which publishes the app first and passes
; the folders in with /D (Publish = the published app, Models = the models that ship, Out = where Setup goes).
; With /DSmall=<the models' mark> and /DModelFiles=<path|size;...> it is the small update: without the models, only for
; a copy that is installed already and has exactly those.
#ifndef Version
  #error Version not given (run installer\build.ps1)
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

; Never changes: it is how Setup finds the copy already installed.
#define AppId "{6B1E5E0A-3A5C-4E57-9C6F-5B2D0B7C1A41}"

[Setup]
AppId={{#AppId}
AppName=AHS - Another Hitsound Software
AppVersion={#Version}
AppVerName=AHS - Another Hitsound Software {#Version}
AppPublisher=AHS
DefaultDirName={autopf}\AHS
#ifdef Small
; It goes where AHS is.
DisableDirPage=yes
#else
; When AHS is installed already, FoundPage below asks first and this page comes only when it is to move.
DisableDirPage=no
#endif
DefaultGroupName=AHS
; Up to 0.2.3 it was HSAssist, which an update would go on with.
UsePreviousGroup=no
DisableProgramGroupPage=yes
UninstallDisplayName=AHS - Another Hitsound Software
UninstallDisplayIcon={app}\AHS.exe
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
MinVersion=10.0.17763
Compression=lzma2/max
SolidCompression=yes
OutputDir={#Out}
; The updater looks for these names in a release (UpdateFeed.InstallerName and SmallName).
#ifdef Small
OutputBaseFilename=AHS-{#Version}-update-{#Small}
#else
OutputBaseFilename=AHS-{#Version}-setup
#endif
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
#ifndef Small
; Models that ship: the drum separator, the beat tracker and the DrumSep kit-split model (437.7 MB). The stem-cleaning and GPU packs are downloaded from Settings > Components.
Source: "{#Models}\htdemucs_ft_drums\*"; DestDir: "{app}\models\htdemucs_ft_drums"; Flags: ignoreversion
Source: "{#Models}\beat_this\*"; DestDir: "{app}\models\beat_this"; Flags: ignoreversion
Source: "{#Models}\drumsep6\drumsep_mdx23c_6stem.onnx"; DestDir: "{app}\models\drumsep6"; Flags: ignoreversion
#endif
Source: "{#SourcePath}\..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourcePath}\..\THIRD-PARTY-NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
; Up to 0.2.3 the app was HSAssist: its programs and shortcuts go, so no second app stays beside AHS.exe. The folder it is in keeps its name.
Type: files; Name: "{app}\HSAssist.exe"
Type: files; Name: "{app}\HSAssist.dll"
Type: files; Name: "{app}\HSAssist.deps.json"
Type: files; Name: "{app}\HSAssist.runtimeconfig.json"
Type: files; Name: "{app}\HSAssist.Core.dll"
Type: files; Name: "{app}\HSAssist.Osu.dll"
Type: files; Name: "{app}\HSAssist.Plugins.dll"
Type: files; Name: "{app}\HSAssist.Server.dll"
Type: files; Name: "{app}\HSAssist.PluginHost.exe"
Type: files; Name: "{app}\HSAssist.PluginHost.deps.json"
Type: files; Name: "{app}\HSAssist.PluginHost.runtimeconfig.json"
Type: files; Name: "{app}\pluginhost\HSAssist.PluginHost.exe"
Type: files; Name: "{app}\pluginhost\HSAssist.PluginHost.dll"
Type: files; Name: "{app}\pluginhost\HSAssist.PluginHost.deps.json"
Type: files; Name: "{app}\pluginhost\HSAssist.PluginHost.runtimeconfig.json"
Type: files; Name: "{app}\pluginhost\HSAssist.Plugins.dll"
Type: files; Name: "{autoprograms}\HSAssist\AHS.lnk"
Type: files; Name: "{autoprograms}\HSAssist\Uninstall AHS.lnk"
Type: files; Name: "{autoprograms}\HSAssist\HSAssist.lnk"
Type: files; Name: "{autoprograms}\HSAssist\Uninstall HSAssist.lnk"
Type: dirifempty; Name: "{autoprograms}\HSAssist"
Type: files; Name: "{autodesktop}\HSAssist.lnk"

[Icons]
Name: "{group}\AHS"; Filename: "{app}\AHS.exe"
Name: "{group}\Uninstall AHS"; Filename: "{uninstallexe}"
Name: "{autodesktop}\AHS"; Filename: "{app}\AHS.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\AHS.exe"; Description: "Start AHS"; Flags: nowait postinstall skipifsilent
; Started by the app's updater: AHS opens again, as the user rather than as the administrator Setup runs as.
Filename: "{app}\AHS.exe"; Flags: nowait runasoriginaluser skipifnotsilent; Check: IsUpdate

; Uninstall removes the program folder only. Projects (Documents\AHS\Projects), settings and caches
; (%LocalAppData%\AHS; both HSAssist where 0.2.3 or earlier made them) and downloaded packs are the user's and stay.

[Code]
// The updater (Updater.cs) starts Setup with /AHSUPDATE=1 /AHSPID=<its process> and closes AHS.
function OpenProcess(Access: DWORD; Inherit: BOOL; ProcessId: DWORD): THandle; external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: DWORD): DWORD; external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL; external 'CloseHandle@kernel32.dll stdcall';

function IsUpdate: Boolean;
begin
  Result := ExpandConstant('{param:AHSUPDATE|0}') = '1';
end;

// ---- A copy already installed: Setup says so, and updates it in its folder or moves it.

var
  FoundPage: TInputOptionWizardPage;
  FoundFolder, FoundVersion: String;

// A value of the copy already installed ('' when there is none).
function Installed(Name: String): String;
begin
  if not RegQueryStringValue(HKA, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#AppId}_is1', Name, Result) then
    Result := '';
end;

// The part of S up to Separator, cut off it.
function Cut(var S: String; Separator: String): String;
var
  At: Integer;
begin
  At := Pos(Separator, S);
  if At = 0 then
  begin
    Result := S;
    S := '';
  end
  else
  begin
    Result := Copy(S, 1, At - 1);
    S := Copy(S, At + 1, Length(S));
  end;
end;

#ifdef Small
// The models are not in here: every one this update was made with has to be in the folder already, whole.
function ModelMissing(Folder: String): Boolean;
var
  Left, One, Name: String;
  Size: Integer;
begin
  Result := False;
  Left := '{#ModelFiles}';
  while (Left <> '') and not Result do
  begin
    One := Cut(Left, ';');
    Name := Cut(One, '|');
    Result := not FileSize(AddBackslash(Folder) + 'models\' + Name, Size) or (IntToStr(Size) <> One);
  end;
end;

function NeedsWhole: String;
begin
  Result := 'This small update is only for an AHS that is installed already, with its models in place.' + #13#10#13#10
    + 'Use AHS-{#Version}-setup.exe instead, which has everything. Projects, settings and downloaded components stay.';
end;

function InitializeSetup: Boolean;
var
  Folder: String;
begin
  Folder := RemoveBackslashUnlessRoot(Installed('Inno Setup: App Path'));
  Result := (Folder <> '') and not ModelMissing(Folder);
  if not Result then
    SuppressibleMsgBox(NeedsWhole, mbCriticalError, MB_OK, IDOK);
end;
#endif

// Dotted parts in order: numbers as numbers, a number before a word, fewer parts first.
function ComparePartsOf(A, B: String): Integer;
var
  X, Y: String;
  M, N: Integer;
begin
  Result := 0;
  while (Result = 0) and ((A <> '') or (B <> '')) do
  begin
    X := Cut(A, '.');
    Y := Cut(B, '.');
    M := StrToIntDef(X, -1);
    N := StrToIntDef(Y, -1);
    if X = '' then Result := -1
    else if Y = '' then Result := 1
    else if (M >= 0) and (N >= 0) then Result := M - N
    else if M >= 0 then Result := -1
    else if N >= 0 then Result := 1
    else Result := CompareStr(X, Y);
  end;
end;

// Versions in order, as the app's updater has it (AppVersion.cs): 0.1.0-alpha.3 is before 0.1.0.
function CompareVersions(A, B: String): Integer;
var
  X, Y: String;
begin
  X := Cut(A, '-');
  Y := Cut(B, '-');
  Result := ComparePartsOf(X, Y);
  if Result <> 0 then Exit;
  if (A = '') and (B <> '') then Result := 1
  else if (A <> '') and (B = '') then Result := -1
  else Result := ComparePartsOf(A, B);
end;

// The program of the copy in a folder ('' when there is none): HSAssist.exe up to 0.2.3.
function ProgramIn(Folder: String): String;
begin
  Result := AddBackslash(Folder) + 'AHS.exe';
  if not FileExists(Result) then
    Result := AddBackslash(Folder) + 'HSAssist.exe';
  if not FileExists(Result) then
    Result := '';
end;

procedure InitializeWizard;
var
  Order: Integer;
  Update: String;
begin
  FoundFolder := RemoveBackslashUnlessRoot(Installed('Inno Setup: App Path'));
  if (FoundFolder = '') or (ProgramIn(FoundFolder) = '') then
  begin
    FoundFolder := '';
    Exit;
  end;
  FoundVersion := Installed('DisplayVersion');
  // Alpha 1 and 2 registered as 0.1.0; Setup keeps its full version since.
  if (FoundVersion = '0.1.0') and (GetPreviousData('Version', '') = '') then
    FoundVersion := '0.1.0-alpha';
  Order := CompareVersions(FoundVersion, '{#Version}');
  if Order < 0 then Update := 'Update it to {#Version}'
  else if Order = 0 then Update := 'Install {#Version} again'
  else Update := 'Go back to the older {#Version}';
  FoundPage := CreateInputOptionPage(wpWelcome, 'AHS is already installed', 'Version ' + FoundVersion + ' was found on this computer.',
    'It is in ' + FoundFolder + '.' + #13#10#13#10 + 'Projects, settings and downloaded components stay.', True, False);
  FoundPage.Add(Update);
#ifndef Small
  FoundPage.Add('Move it to another folder');
#endif
  FoundPage.SelectedValueIndex := 0;
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'Version', '{#Version}');
end;

// In place: the folder and the shortcuts stay as they are.
function InPlace: Boolean;
begin
  Result := (FoundFolder <> '') and (FoundPage.SelectedValueIndex = 0);
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := InPlace and ((PageID = wpSelectDir) or (PageID = wpSelectTasks));
end;

// (Also called by a silent Setup, where /DIR may name another folder.)
function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (FoundFolder <> '') and not WizardSilent then
    if (CurPageID = FoundPage.ID) and InPlace then
      WizardForm.DirEdit.Text := FoundFolder;
end;

// The folder AHS is in now, when another one was chosen; '' for a first install or the same folder.
function MovingFrom: String;
begin
  Result := FoundFolder;
  if CompareText(Result, RemoveBackslashUnlessRoot(WizardDirValue)) = 0 then
    Result := '';
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo;
  if FoundFolder <> '' then
    Result := 'Version:' + NewLine + Space + FoundVersion + ' to {#Version}' + NewLine + NewLine + Result;
  if MovingFrom <> '' then
    Result := Result + NewLine + NewLine + 'Removed from the old folder (projects, settings and components stay):' + NewLine + Space + MovingFrom;
  if MemoTasksInfo <> '' then
    Result := Result + NewLine + NewLine + MemoTasksInfo;
end;

// A program that runs can't be opened for writing.
function IsRunning(Exe: String): Boolean;
var
  F: TFileStream;
begin
  Result := False;
  try
    F := TFileStream.Create(Exe, fmOpenReadWrite or fmShareExclusive);
    F.Free;
  except
    Result := True;
  end;
end;

// The copy in the old folder goes through its own uninstaller, which removes only what Setup put there.
function RemoveOld(Folder: String): String;
var
  Uninstaller: String;
  Code: Integer;
begin
  Result := '';
  if IsRunning(ProgramIn(Folder)) then
  begin
    Result := 'AHS is running. Close it, then try again.';
    Exit;
  end;
  Uninstaller := RemoveQuotes(Installed('UninstallString'));
  if not Exec(Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
    Result := 'The copy in ' + Folder + ' could not be removed. Uninstall it in Windows Settings, then run Setup again.';
end;

// HSAssist.exe is removed, not replaced, and one that runs would stay. Something else may hold it for a moment just after it closed.
function OldStillRuns: Boolean;
var
  Exe: String;
  Tries: Integer;
begin
  Exe := AddBackslash(WizardDirValue) + 'HSAssist.exe';
  Result := FileExists(Exe) and IsRunning(Exe);
  Tries := 0;
  while Result and (Tries < 30) do
  begin
    Sleep(500);
    Tries := Tries + 1;
    Result := IsRunning(Exe);
  end;
end;

// Before any file is touched: wait until the AHS that started the update has closed; then, when AHS moves, remove the old copy.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ProcessId: Integer;
  Handle: THandle;
begin
  Result := '';
  ProcessId := StrToIntDef(ExpandConstant('{param:AHSPID|0}'), 0);
  if ProcessId > 0 then
  begin
    Handle := OpenProcess($00100000, False, ProcessId);
    if Handle <> 0 then
    begin
      if WaitForSingleObject(Handle, 60000) <> 0 then
        Result := 'AHS is still running. Close it, then start the update again.';
      CloseHandle(Handle);
    end;
  end;
  if (Result = '') and OldStillRuns then
    Result := 'AHS is running. Close it, then try again.';
#ifdef Small
  if (Result = '') and ModelMissing(WizardDirValue) then
    Result := NeedsWhole;
#else
  if (Result = '') and (MovingFrom <> '') then
    Result := RemoveOld(MovingFrom);
#endif
end;
