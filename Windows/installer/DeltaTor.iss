; DeltaTor Windows installer.
;
; The release folder holds setup.exe next to a folder named "deltator" that
; contains the whole app:
;
;   deltator-vX.Y.Z-windows-x64/
;     setup.exe
;     deltator/            <- the app exactly as the build stages it
;       DeltaTor.exe
;       <the self-contained .NET runtime>
;       data/             <- app assemblies, Tor bundle, assets, Wintun plane
;
; setup.exe compiles none of that in - every [Files] entry is "external", so
; {src} (the folder setup.exe runs from) is copied at install time. setup.exe
; therefore stays a few megabytes, and the payload next to it can be re-copied
; or repaired without rebuilding the installer.
;
; Compile with: ISCC.exe /DAppVersion=2.0.0 DeltaTor.iss
; (CI calls Windows/installer/build-installer.ps1, which does the staging.)
;
; Update from an existing install: when the previous install's state folder
; (%LOCALAPPDATA%\DeltaTor, with its install.ini record) is present, setup
; offers the user an Update button before the wizard starts. Choosing it stops
; the running app and its Tor cores, wipes both the state folder and the
; recorded InstallDir, and then installs afresh -- the same path a first-time
; install takes. See PromptUpdateFromExistingInstall in [Code].

#define AppName        "DeltaTor"
#define AppPublisher   "Delta-Kronecker"
#define AppUrl         "https://codeberg.org/Delta-Kronecker/Delta-Tor"
#define AppExe         "DeltaTor.exe"
#define PayloadDir     "deltator"
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

[Setup]
; A stable AppId is what makes an upgrade an upgrade: Inno finds the previous
; install, offers its folder again and replaces it instead of adding a second
; copy. Never change this value.
AppId={{8C4D3B2E-7A61-4F5C-9E23-41B7D6A02F19}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}
AppUpdatesURL={#AppUrl}/releases
VersionInfoVersion={#AppVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} Setup

DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
AllowNoIcons=yes
DisableProgramGroupPage=yes
DisableDirPage=no

; A per-user install, deliberately, and with no way to switch to a machine-wide
; one.
;
; The install record belongs in %LOCALAPPDATA% (see [Code] below), and that is
; the running user's folder only while setup is un-elevated: in administrative
; install mode Inno maps the user constants to the *elevated* account's profile,
; so an "over the shoulder" elevation would file the record under the
; administrator's account and the app would never see it. Installing un-elevated
; removes that class of bug, drops the UAC prompt at install time, and keeps the
; default folder trivially writable. Inno's own guidance is the same: in admin
; mode, "user-level files and settings must be handled by the application
; itself, and never in an administrative install mode installer".
;
; The app still needs administrator rights at *runtime* (the Wintun adapter and
; the route table); that is its own manifest's business, not the installer's.
; DeltaTor's settings are per-user regardless, so a machine-wide install would
; buy nothing.
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

OutputBaseFilename=setup
SetupIconFile=..\assets\app\DeltaTor.ico
UninstallDisplayIcon={app}\data\DeltaTor.ico
UninstallDisplayName={#AppName} {#AppVersion}

; The payload is already on disk and already compressed; LZMA would only cost
; setup-start time, and not compressing keeps setup.exe small next to it.
Compression=none
SolidCompression=no
SetupLogging=yes

; Inno asks Windows' Restart Manager to close the running app rather than failing
; on a locked file during an upgrade.
CloseApplications=yes
RestartApplications=no

; The release workflow passes /DSignWith=signtool and /Ssigntool="..."; a local
; build omits both and ships an unsigned installer.
#ifdef SignWith
SignTool={#SignWith}
SignedUninstaller=yes
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Files]
; The whole staged app, copied verbatim into {app}. "external" keeps it out of
; setup.exe; {src} is the folder setup.exe runs from (checked in InitializeSetup).
Source: "{src}\{#PayloadDir}\*"; DestDir: "{app}"; Flags: external ignoreversion recursesubdirs createallsubdirs

[Icons]
; Both shortcuts point at the app root, where the exe and its runtime live.
;
; The desktop one is unconditional, with no [Tasks] checkbox: it is created on
; every install. It used to be an opt-out task, which left the app unfindable
; from the desktop whenever the box was cleared by accident or by an unattended
; install.
;
; AppUserModelID is set to the exe's own path, which is what the shell reports as
; this app's identity for a plain Win32 shortcut. The app adopts the same string
; at startup (TaskbarPin.AdoptIdentity) and that match is what lets Windows allow
; the app's taskbar-pin request; an id that no Start Menu entry carries is
; refused silently. It must be the exe path, not a friendly name.
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; IconFilename: "{app}\data\DeltaTor.ico"; AppUserModelID: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; IconFilename: "{app}\data\DeltaTor.ico"; AppUserModelID: "{app}\{#AppExe}"

[Run]
; A successful install ends with the app running. skipifsilent keeps an
; unattended install unattended.
;
; shellexec is required, not stylistic. DeltaTor's manifest asks for elevation
; (the Wintun adapter and the route table need it) and this installer is
; deliberately un-elevated, so Inno's direct CreateProcess fails with
; "CreateProcess failed; code 740. The requested operation requires elevation."
; shellexec routes the launch through ShellExecute instead, which is what lets
; Windows put up the usual UAC prompt — the same path the desktop shortcut and
; Explorer use. Without it the app never starts after install.
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent shellexec

[UninstallDelete]
; The install record goes unconditionally: leaving it behind would make a later
; portable run of the app believe it is installed and write its state to
; %LOCALAPPDATA%. Whether the state itself survives is asked in
; InitializeUninstall.
Type: files; Name: "{localappdata}\DeltaTor\install.ini"

[Code]
const
  StateDirName = 'DeltaTor';

function StateDir(): string;
begin
  Result := ExpandConstant('{localappdata}\' + StateDirName);
end;

{ Read a text file, tolerating failure (an empty string means "cannot tell"). }
function LoadTextFile(const FileName: string): string;
var
  S: AnsiString;
begin
  if LoadStringFromFile(FileName, S) then Result := S else Result := '';
end;

{ Is the app running? tasklist's output is read from a temp file because Inno
  cannot capture a process' stdout directly; the image name is matched loosely,
  which is enough to tell "not running" from "running". }
function IsAppRunning(): Boolean;
var
  ResultCode: Integer;
  OutFile: string;
begin
  Result := False;
  OutFile := ExpandConstant('{tmp}\deltator-tasklist.txt');
  DeleteFile(OutFile);
  Exec(ExpandConstant('{cmd}'),
       '/C tasklist /FI "IMAGENAME eq {#AppExe}" /NH > "' + OutFile + '"',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  if FileExists(OutFile) then
    Result := Pos(LowerCase('{#AppExe}'), LowerCase(LoadTextFile(OutFile))) > 0;
end;


{ Read one value from install.ini's [DeltaTor] section ('' when absent). Pascal
  Script has no INI reader wired to arbitrary paths, so parse it directly,
  mirroring InstallRecord.Read in the app: comment lines, surrounding
  whitespace, case-insensitive section and key. }
function ReadInstallRecord(const KeyName: string): string;
var
  Lines: TArrayOfString;
  I: Integer;
  Line, Name: string;
  Eq: Integer;
  InSection: Boolean;
begin
  Result := '';
  if not LoadStringsFromFile(StateDir() + '\install.ini', Lines) then Exit;
  InSection := False;
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    Line := Trim(Lines[I]);
    if (Line = '') or (Line[1] = ';') or (Line[1] = '#') then Continue;
    if (Line[1] = '[') and (Line[Length(Line)] = ']') then
    begin
      InSection :=
        CompareText(Trim(Copy(Line, 2, Length(Line) - 2)), StateDirName) = 0;
      Continue;
    end;
    if not InSection then Continue;
    Eq := Pos('=', Line);
    if Eq <= 1 then Continue;
    Name := Trim(Copy(Line, 1, Eq - 1));
    if CompareText(Name, KeyName) = 0 then
    begin
      Result := Trim(Copy(Line, Eq + 1, Length(Line)));
      Exit;
    end;
  end;
end;

{ Close everything the update has to stop before a folder can be deleted:
  the app itself and the Tor cores it spawns (the Tor bundle's tor.exe and
  lyrebird.exe, and tun2socks.exe). The app runs elevated, so a plain kill may
  fail with "access denied" - that is why the caller verifies afterwards and
  tells the user, instead of deleting a live tree half-way. }
procedure StopDeltaTorProcesses();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#AppExe} /T /F',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM tor.exe /T /F',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM lyrebird.exe /T /F',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM tun2socks.exe /T /F',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1500);
end;

{ Is any DeltaTor process still alive - the app or one of its Tor cores - so a
  folder it holds open cannot be deleted? Same tasklist-to-temp-file approach
  as IsAppRunning, widened to the core image names. }
function AnyDeltaTorRunning(): Boolean;
var
  ResultCode: Integer;
  OutFile, Text: string;
  I: Integer;
  Names: TArrayOfString;
begin
  Result := False;
  Names := ['{#AppExe}', 'tor.exe', 'lyrebird.exe', 'tun2socks.exe'];
  OutFile := ExpandConstant('{tmp}\deltator-tasklist.txt');
  for I := 0 to GetArrayLength(Names) - 1 do
  begin
    DeleteFile(OutFile);
    Exec(ExpandConstant('{cmd}'),
         '/C tasklist /FI "IMAGENAME eq ' + Names[I] + '" /NH > "' + OutFile + '"',
         '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Text := LowerCase(LoadTextFile(OutFile));
    if Pos(LowerCase(Names[I]), Text) > 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

{ Update path. An install record in the state folder means an older DeltaTor
  is (or was) installed here. Tell the user, offer the update, and on Update:
  stop the app and its Tor cores, delete the state folder *and* the program
  folder the record points at, then let setup continue -- the wizard and the
  file copy that follows are the ordinary first-install path, so nothing
  else has to special-case an upgrade.

  Returns True when setup may continue (no old install, or the user just
  updated from it), False when the user declined the update or the old copy
  could not be stopped, in which case setup stops here rather than silently
  installing beside a live copy. }
function PromptUpdateFromExistingInstall(): Boolean;
var
  OldDir, OldVersion, Msg: string;
  Answer: Integer;
begin
  Result := True;
  if not DirExists(StateDir()) then Exit;
  if not FileExists(StateDir() + '\install.ini') then Exit;

  OldDir := ReadInstallRecord('InstallDir');
  OldVersion := ReadInstallRecord('Version');

  Msg :=
    'An existing DeltaTor install was found.' + #13#10#13#10 +
    'Version installed: ' + OldVersion + #13#10 +
    'Program folder:' + #13#10 + OldDir + #13#10#13#10 +
    'Update to version {#AppVersion}? This closes DeltaTor and its Tor ' +
    'cores, removes the old install (program folder and saved data), and ' +
    'then installs the new version.';
  Answer := MsgBox(Msg, mbConfirmation, MB_YESNO);

  { No: the user keeps the old install untouched and setup stops. Yes leaves
    the file copy and the pages below to do a clean first install. }
  if Answer <> IDYES then
  begin
    Result := False;
    Exit;
  end;

  StopDeltaTorProcesses();
  if AnyDeltaTorRunning() then
  begin
    MsgBox(
      'DeltaTor is still running, so the update cannot remove it.' + #13#10#13#10 +
      'It runs with administrator rights, so this setup cannot close it for ' +
      'you. Please quit DeltaTor from its tray icon (or Task Manager), then ' +
      'run setup.exe again.',
      mbError, MB_OK);
    Result := False;
    Exit;
  end;

  { Both folders go: the recorded program folder (from install.ini) and the
    state folder (%LOCALAPPDATA%\DeltaTor). The state folder holds the app's
    own settings and connection data, which is what "update" means here: a
    clean slate, exactly as if the old copy had been uninstalled first. }
  if (OldDir <> '') and DirExists(OldDir) then
    DelTree(OldDir, True, True, True);
  DelTree(StateDir(), True, True, True);
end;

{ Refuse to start without the payload. setup.exe is a few megabytes and the app
  is not inside it, so "setup.exe downloaded on its own" has to fail with a
  sentence that says what to do, not with an Inno file-not-found error later. }
function InitializeSetup(): Boolean;
begin
  Result := True;

  { First: offer the update from an existing install (see
    PromptUpdateFromExistingInstall). It runs before the payload check so a
    user who declines is told nothing is wrong with the release folder -
    setup simply does not continue. }
  if not PromptUpdateFromExistingInstall() then
  begin
    Result := False;
    Exit;
  end;

  if FileExists(ExpandConstant('{src}\{#PayloadDir}\{#AppExe}')) then Exit;

  MsgBox(
    'The DeltaTor program folder was not found next to setup.exe.' + #13#10#13#10 +
    'setup.exe expects a folder named "' + '{#PayloadDir}' + '" beside it:' + #13#10 +
    ExpandConstant('{src}\{#PayloadDir}') + #13#10#13#10 +
    'Extract the whole release archive and run setup.exe from the extracted folder.',
    mbCriticalError, MB_OK);
  Result := False;
end;

{ Make sure the app is closed before its files are replaced.

  Installing over a running copy would otherwise fail with a file-in-use error:
  the app runs elevated (its manifest requires it), and neither Restart Manager
  nor this un-elevated installer can close an elevated process. So ask the user
  to quit it, and stop rather than half-installing. A fresh install never sees
  this - the app cannot be running out of a folder that does not exist yet. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  Answer: Integer;
begin
  Result := '';
  if not IsAppRunning() then Exit;

  { A non-elevated instance can be closed for the user; an elevated one cannot,
    so try, then check honestly. }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#AppExe} /T /F',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1500);

  while IsAppRunning() do
  begin
    Answer := MsgBox(
      'DeltaTor is still running.' + #13#10#13#10 +
      'It runs with administrator rights, so setup cannot close it for you. ' +
      'Please quit DeltaTor from its tray icon (or Task Manager), then choose Retry.',
      mbError, MB_RETRYCANCEL);
    if Answer <> IDRETRY then
    begin
      Result := 'DeltaTor is still running, so its files cannot be replaced.';
      Exit;
    end;
    Sleep(1000);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  RecordText: string;
begin
  if CurStep <> ssPostInstall then Exit;

  { The install record. Its presence - and the folder it names - is what tells
    the app to keep its state in %LOCALAPPDATA% instead of writing next to the
    exe (see InstallRecord.cs). }
  ForceDirectories(StateDir());
  RecordText :=
    '[DeltaTor]' + #13#10 +
    'InstallDir=' + ExpandConstant('{app}') + #13#10 +
    'Version={#AppVersion}' + #13#10 +
    'InstalledAt=' + GetDateTimeString('yyyy-mm-dd hh:nn:ss', #0, #0) + #13#10;
  SaveStringToFile(StateDir() + '\install.ini', RecordText, False);

  { No pin attempt happens here. Windows does not accept a taskbar-pin request
    from an installer - Microsoft's own guidance is explicit ("Don't use
    installers to call the API", learn.microsoft.com/windows/apps/develop/
    windows-integration/pin-to-taskbar), and measurement on Windows 11 build
    26300 confirms every installer-side route is dead: the shell's "TaskbarPin"
    verb reports success while pinning nothing and merely launching the target,
    and a .lnk dropped into the User Pinned folder is ignored.

    The app asks instead, once, on its first run: Windows shows the user a real
    confirmation dialog and only pins on a yes. What this installer owes that
    path is the AppUserModelID on the shortcut above - the identity the app
    adopts at startup. }
end;

{ Close the running app before the uninstaller removes its files.

  DeltaTor's manifest asks for administrator rights, so a running instance is an
  elevated process that this un-elevated uninstaller cannot kill: taskkill fails
  with "access denied" and the program files stay behind. Rather than leaving a
  half-removed install, say so and let the user quit it from the tray and try
  again. The child processes (tor.exe, lyrebird.exe, tun2socks.exe) are killed
  with the parent's process tree. }
function InitializeUninstall(): Boolean;
var
  ResultCode: Integer;
  Answer: Integer;
begin
  Result := True;

  if IsAppRunning() then
  begin
    Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#AppExe} /T /F',
         '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(1500);
  end;

  if IsAppRunning() then
  begin
    MsgBox(
      'DeltaTor is still running.' + #13#10#13#10 +
      'Because it runs with administrator rights, the uninstaller cannot close it. ' +
      'Please quit DeltaTor from its tray icon, then run the uninstaller again.',
      mbError, MB_OK);
    Result := False;
    Exit;
  end;

  { The children can survive the parent if it was killed abruptly. Best effort:
    a failure here means a file is left behind, never a failed uninstall. }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM tor.exe /F',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM lyrebird.exe /F',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM tun2socks.exe /F',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  { Uninstall must not silently take the user's settings with it, and must not
    silently leave them either. Asked before anything is removed; a No answer
    (the default) simply keeps the folder. }
  if DirExists(StateDir()) and not UninstallSilent() then
  begin
    Answer := MsgBox(
      'Also delete your DeltaTor settings and connection data?' + #13#10#13#10 +
      'This removes saved preferences, remembered bridges, the torrc template and ' +
      'the recorded connection logs from:' + #13#10 + StateDir() + #13#10#13#10 +
      'Choose No to keep them, for example to install DeltaTor again later.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2);
    if Answer = IDYES then
      DelTree(StateDir(), True, True, True);
  end;
end;