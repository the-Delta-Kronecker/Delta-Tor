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

#define AppName        "DeltaTor"
#define AppPublisher   "Delta-Kronecker"
#define AppUrl         "https://github.com/Delta-Kronecker/Delta-Tor"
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

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce

[Files]
; The whole staged app, copied verbatim into {app}. "external" keeps it out of
; setup.exe; {src} is the folder setup.exe runs from (checked in InitializeSetup).
Source: "{src}\{#PayloadDir}\*"; DestDir: "{app}"; Flags: external ignoreversion recursesubdirs createallsubdirs

[Icons]
; Both shortcuts point at the app root, where the exe and its runtime live.
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; IconFilename: "{app}\data\DeltaTor.ico"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; IconFilename: "{app}\data\DeltaTor.ico"; Tasks: desktopicon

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
  { The literal path: the "User Pinned\TaskBar" folder is the same on Windows 10
    and 11, and the shell-constant noun for it varies by version. }
  PinnedDir    = '\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar';

var
  PinRequested: Boolean;

function StateDir(): string;
begin
  Result := ExpandConstant('{localappdata}\' + StateDirName);
end;

{ Is DeltaTor on the taskbar? The shell suffixes a duplicate name with " (2)".
  The taskband registry blob is deliberately not consulted: it is undocumented,
  and writing it by hand can reset the user's existing pins. }
function IsPinnedToTaskbar(): Boolean;
var
  Dir: string;
begin
  Dir := ExpandConstant('{userappdata}' + PinnedDir);
  Result := FileExists(Dir + '\{#AppName}.lnk')
         or FileExists(Dir + '\{#AppName} (2).lnk');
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

{ Refuse to start without the payload. setup.exe is a few megabytes and the app
  is not inside it, so "setup.exe downloaded on its own" has to fail with a
  sentence that says what to do, not with an Inno file-not-found error later. }
function InitializeSetup(): Boolean;
begin
  Result := True;
  if FileExists(ExpandConstant('{src}\{#PayloadDir}\{#AppExe}')) then Exit;

  MsgBox(
    'The DeltaTor program folder was not found next to setup.exe.' + #13#10#13#10 +
    'setup.exe expects a folder named "' + '{#PayloadDir}' + '" beside it:' + #13#10 +
    ExpandConstant('{src}\{#PayloadDir}') + #13#10#13#10 +
    'Extract the whole release archive and run setup.exe from the extracted folder.',
    mbCriticalError, MB_OK);
  Result := False;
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

  { Nothing is asked of the shell here, on purpose.

    The obvious call - the shell's own "pin to taskbar" verb, ShellExec
    ('TaskbarPin', ...) on the Start Menu shortcut - is a trap. Measured on
    Windows 11 build 26300: the call reports success, no shortcut appears in
    %APPDATA%\...\User Pinned\TaskBar, and Windows *launches the target* instead.
    On top of the [Run] entry below that would start the app twice, so the verb
    is not called at all. Dropping the .lnk straight into that folder does not
    work either: the shell does not pick it up (also measured), and writing the
    undocumented Taskband blob by hand can reset the user's existing pins. Since
    Windows 10 1607 the shell simply does not accept pin requests from other
    programs, and there is no supported API for an unpackaged app - so the
    finish page states the situation instead of faking it. }
  if not WizardSilent() then
    PinRequested := not IsPinnedToTaskbar();
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Note: TNewStaticText;
  NoteText: string;
begin
  if CurPageID <> wpFinished then Exit;
  if not PinRequested then Exit;
  if IsPinnedToTaskbar() then Exit;

  NoteText :=
    'Windows does not let an installer pin an app to the taskbar.' + #13#10 +
    'To pin DeltaTor yourself: right-click the DeltaTor icon on the taskbar' +
    ' (or DeltaTor in the Start menu) and choose "Pin to taskbar".';

  Note := TNewStaticText.Create(WizardForm);
  Note.Parent := WizardForm.FinishedPage;
  Note.Left := WizardForm.FinishedLabel.Left;
  Note.Top := WizardForm.FinishedLabel.Top + WizardForm.FinishedLabel.Height + ScaleY(12);
  Note.Width := WizardForm.FinishedLabel.Width;
  Note.WordWrap := True;
  Note.Caption := NoteText;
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