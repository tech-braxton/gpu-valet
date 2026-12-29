[Setup]
AppId={{335a6f4a-0429-49f0-8395-c5279423b59f}
AppName=GPU Valet
AppVersion={#ProductVersion}
DefaultDirName={autopf}\GPU Valet
DisableDirPage=yes
UsePreviousAppDir=no
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible and not arm64
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputBaseFilename=GpuValetSetup
CloseApplications=no
RestartApplications=no
SetupMutex=Global\GpuValet.Setup.v1
UninstallDisplayIcon={app}\GpuValet.exe
SetupIconFile=..\src\GpuValet.App\Assets\GpuValet.ico
ChangesEnvironment=no
#ifdef SignBuild
SignTool=GpuValetSign
SignedUninstaller=yes
#endif

[Tasks]
Name: "startup"; Description: "Start GPU Valet when I sign in"; Flags: unchecked

[Files]
Source: "{#Payload}\SetupControl.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\*"; Excludes: "SetupControl.exe"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{commonprograms}\GPU Valet"; Filename: "{app}\GpuValet.exe"

[Registry]
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "GpuValet"; ValueType: string; ValueData: """{app}\GpuValet.exe"" --tray"; Tasks: startup; Flags: uninsdeletevalue
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "GpuValet"; Tasks: not startup; Flags: deletevalue

[Code]
var
  Prepared, Finished: Boolean;

function Control(Path, Action: String): Integer;
begin
  if not Exec(Path, Action, ExtractFileDir(Path), SW_HIDE, ewWaitUntilTerminated, Result) then
    Result := 1;
end;

function Prepare(Path, Action: String): String;
var
  Code, Ignored: Integer;
  WasOpen: Boolean;
begin
  WasOpen := CheckForMutexes('Local\GpuValet.App.v1');
  Code := Control(Path, Action);
  case Code of
    0: Result := '';
    2: Result := 'Close GPU Valet in all Windows sessions and try again.';
    4: Result := 'Restart Windows and try again.';
    5: Result := 'The GPU Valet recovery tool is missing or damaged. Run the installer again to repair it, then try uninstalling again.';
  else
    Result := 'Setup could not confirm that the GPU is back. Copy the recovery command from Help in GPU Valet, run it in Terminal (Admin), and try again.';
  end;
  if (Code <> 0) and WasOpen and not CheckForMutexes('Local\GpuValet.App.v1') then
    { Ask the desktop shell to reopen the app as the signed-in user. }
    Exec(ExpandConstant('{win}\explorer.exe'), ExpandConstant('"{app}\GpuValet.exe"'), '', SW_SHOW, ewNoWait, Ignored);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  if CompareText(ExpandConstant('{app}'), ExpandConstant('{autopf}\GPU Valet')) <> 0 then begin
    Result := 'Install GPU Valet in Program Files.';
    exit;
  end;
  ExtractTemporaryFile('SetupControl.exe');
  { Use Inno's private temporary directory. These files are also installed normally. }
  ExtractTemporaryFile('valetctl.exe');
  ExtractTemporaryFile('GpuValet.Core.dll');
  ExtractTemporaryFile('GpuValet.Contracts.dll');
#if FileExists(Payload + "\valetctl.exe.config")
  ExtractTemporaryFile('valetctl.exe.config');
#endif
  Result := Prepare(ExpandConstant('{tmp}\SetupControl.exe'), 'upgrade');
  Prepared := Result = '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then begin
    if Control(ExpandConstant('{app}\SetupControl.exe'), 'install') <> 0 then
      RaiseException('Could not start GPU Valet or verify its folder permissions.');
    Finished := True;
  end;
end;

procedure DeinitializeSetup;
begin
  if Prepared and not Finished then
    Control(ExpandConstant('{tmp}\SetupControl.exe'), 'resume');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Action, ErrorText: String;
begin
  if CurUninstallStep = usUninstall then begin
    Action := 'remove';
    if SuppressibleMsgBox('Keep the GPU Valet service log?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      Action := 'keep-log';
    ErrorText := Prepare(ExpandConstant('{app}\SetupControl.exe'), Action);
    if ErrorText <> '' then begin
      Log(ErrorText);
      SuppressibleMsgBox(ErrorText, mbError, MB_OK, IDOK);
      Abort;
    end;
  end;
end;
