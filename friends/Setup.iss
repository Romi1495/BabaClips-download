; The installer for friends: one file to download and open. release.ps1 builds it with Inno Setup, like this:
;   ISCC.exe /DVersion=1.2 /DApp=<folder with the built program> /O<folder for the result> friends\Setup.iss
;
; It installs for one Windows account and needs no administrator rights, except for the option to run BabaClips as
; administrator, for which Windows asks. It works as an update too, also over a copy from the zip that came before it.
; The Update button in the app doesn't use it: src/Updates.cs renames whole folders, so the uninstaller lives
; outside the program's folder, and removes that folder whole.

#define Folder "{localappdata}\Programs\BabaClips"   ; install.ps1 and src/Administrator.cs count on one fixed place
#define Layers "Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers"

[Setup]
AppId=BabaClips
AppName=BabaClips
AppVersion={#Version}
AppPublisher=Romi1495
AppPublisherURL=https://babaclips.com
AppSupportURL=https://github.com/Romi1495/BabaClips-download
VersionInfoVersion={#Version}
UninstallDisplayName=BabaClips
UninstallDisplayIcon={app}\BabaClips.exe
UninstallFilesDir={localappdata}\Programs\BabaClips uninstaller
DefaultDirName={#Folder}
UsePreviousAppDir=no
UsePreviousTasks=no
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
SetupArchitecture=x64
ArchitecturesAllowed=x64compatible
MinVersion=10.0.19041
; Windows' own way to close programs doesn't reach a tray icon. CloseBabaClips does.
CloseApplications=no
SetupMutex=BabaClipsSetup
SetupLogging=yes
OutputBaseFilename=BabaClips-Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern dark polar includetitlebar
SetupIconFile=..\icons\app.ico
WizardSmallImageFile=..\icons\setup.png
WizardImageFile=..\icons\setup-side.png

[Messages]
SetupAppTitle=BabaClips
SetupWindowTitle=Install %1
WizardSelectTasks=Install BabaClips {#Version}
SelectTasksDesc=It records your games and saves clips when you press the key left of 1.
SelectTasksLabel2=Choose what you want, then press Install. To change it later, open this installer again.
FinishedHeadingLabel=BabaClips is installed
FinishedLabel=It keeps running next to the clock, as a cat that may be behind the little arrow. Click the cat, or open BabaClips from the Start menu, to see your clips and the settings.
ClickFinish=
ConfirmUninstall=Remove BabaClips from this PC? Your clips and settings stay.
UninstalledAll=BabaClips was removed. Your clips are still in your clips folder.

[CustomMessages]
Administrator=Run BabaClips as administrator%nOnly for games that run as administrator, because your keys do nothing there otherwise. BabaClips then has full control of this PC, so leave this off if you're not sure.

[Tasks]
Name: startup; Description: "Start BabaClips with Windows"
Name: administrator; Description: "{cm:Administrator}"; Flags: unchecked

[InstallDelete]
Type: files; Name: "{userstartup}\BabaClips.lnk"; Tasks: not startup

[Files]
Source: "{#App}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{userprograms}\BabaClips"; Filename: "{app}\BabaClips.exe"; Comment: "Game recorder and clip sharer"
Name: "{userstartup}\BabaClips"; Filename: "{app}\BabaClips.exe"; Parameters: "tray"; Comment: "Game recorder and clip sharer"; Tasks: startup

[Run]
Filename: "{app}\BabaClips.exe"; Description: "Start BabaClips now"; Flags: postinstall nowait skipifsilent
Filename: "{app}\BabaClips.exe"; Parameters: "tray"; Flags: nowait skipifnotsilent
Filename: "{app}\READ ME.txt"; Description: "Show the short guide"; Flags: postinstall nowait shellexec unchecked skipifsilent

[UninstallDelete]
; Not {app}, so that a different folder on the command line is never deleted whole.
Type: filesandordirs; Name: "{#Folder}"
Type: filesandordirs; Name: "{#Folder}.old"
Type: filesandordirs; Name: "{#Folder}.new"
Type: files; Name: "{userstartup}\BabaClips.lnk"

[Code]
const
  EndSession = $16;            // WM_ENDSESSION: Windows sends it when an installer needs a program closed
  Tray = 'BabaClipsTray';
  TrayMutex = 'BabaClips.Tray';

var
  BoxesSet, SetAside, Finished: Boolean;   // SetAside: the version that was installed is in OldFolder
  KeyPage: TInputFileWizardPage;
  KeyFile: String;                         // the one that was connected
  Stray: String;                           // a BabaClips.exe outside AppFolder, such as one in an extracted zip

function GetWindowThreadProcessId(Window: HWND; var Process: DWORD): DWORD;
external 'GetWindowThreadProcessId@user32.dll stdcall';
function OpenProcess(Access: DWORD; Inherit: BOOL; Process: DWORD): THandle;
external 'OpenProcess@kernel32.dll stdcall';
function QueryFullProcessImageName(Process: THandle; Flags: DWORD; Name: String; var Size: DWORD): BOOL;
external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL;
external 'CloseHandle@kernel32.dll stdcall';

function AppFolder: String;
begin
  Result := ExpandConstant('{#Folder}');
end;

function OldFolder: String;
begin
  Result := AppFolder + '.old';
end;

function Exe: String;
begin
  Result := AppFolder + '\BabaClips.exe';
end;

function ProgramOf(Window: HWND): String;
var
  Id, Size: DWORD;
  Process: THandle;
begin
  Result := '';
  GetWindowThreadProcessId(Window, Id);
  Process := OpenProcess($1000 { PROCESS_QUERY_LIMITED_INFORMATION }, False, Id);
  if Process = 0 then Exit;
  Size := 1024;
  SetLength(Result, Size);
  if QueryFullProcessImageName(Process, 0, Result, Size) then SetLength(Result, Size) else Result := '';
  CloseHandle(Process);
end;

function IsStray(const Path: String): Boolean;
begin
  Result := (CompareText(ExtractFileName(Path), 'BabaClips.exe') = 0) and (CompareText(Path, Exe) <> 0);
end;

{ Shortcuts to a copy in another folder would keep opening that one. With Fix they open the new one from now on, except
  in the Startup folder, where they go, because the box decides about that. Without Fix it only looks. }
function StrayLinks(const Folder: String; Fix: Boolean): Boolean;
var
  Found: TFindRec;
  Shell, Link: Variant;
begin
  Result := False;
  if not FindFirst(AddBackslash(Folder) + '*.lnk', Found) then Exit;
  try
    repeat
      try
        Shell := CreateOleObject('WScript.Shell');
        Link := Shell.CreateShortcut(AddBackslash(Folder) + Found.Name);
        if IsStray(Link.TargetPath) then
        begin
          Result := True;
          Stray := Link.TargetPath;
          Log('Leads to another copy: ' + Folder + '\' + Found.Name);
          if Fix and (Folder = ExpandConstant('{userstartup}')) then DeleteFile(AddBackslash(Folder) + Found.Name)
          else if Fix then
          begin
            Link.TargetPath := Exe;
            Link.WorkingDirectory := AppFolder;
            Link.IconLocation := Exe + ',0';
            Link.Save;
          end;
        end;
      except
        Log(GetExceptionMessage);   // not worth stopping for
      end;
    until not FindNext(Found);
  finally
    FindClose(Found);
  end;
end;

{ The engine keeps its log open while it captures, and nobody else may write to it then. }
function Capturing: Boolean;
var
  EngineLog: String;
begin
  Result := False;
  EngineLog := ExpandConstant('{localappdata}\BabaClips\engine.log');
  if FileExists(EngineLog) then
  try
    TFileStream.Create(EngineLog, fmOpenWrite or fmShareDenyNone).Free;
  except
    Result := True;
  end;
end;

{ Asks the tray to quit, which closes the clip window too and lets a trim finish. Empty if it's closed. }
function CloseBabaClips: String;
var
  Window: HWND;
  Waited: Integer;
begin
  Result := '';
  if Capturing then
  begin
    Result := 'BabaClips is capturing right now. Close the game, or choose "Stop capturing" in the menu of its icon next to the clock, then try again.';
    Exit;
  end;
  Window := FindWindowByClassName(Tray);
  if (Window <> 0) and IsStray(ProgramOf(Window)) then Stray := ProgramOf(Window);
  if (Window <> 0) and not PostMessage(Window, EndSession, 1, 1) then
  begin
    { Version 1.0 blocks this if someone made it run as administrator. }
    Result := 'BabaClips is running as administrator, so it has to be closed by you. Right-click its icon next to the clock, choose Quit, then try again.';
    Exit;
  end;
  Waited := 0;
  while (FindWindowByClassName(Tray) <> 0) or CheckForMutexes(TrayMutex) do
  begin
    if Waited >= 40000 then
    begin
      Result := 'BabaClips is still running. Right-click its icon next to the clock, choose Quit, then try again.';
      Exit;
    end;
    Sleep(250);
    Waited := Waited + 250;
  end;
end;

{ Virus scanners, and a process that's just ending, can hold on to a folder for a moment. }
function MoveFolder(const Source, Target: String): Boolean;
var
  Attempt: Integer;
begin
  for Attempt := 1 to 40 do
  begin
    Result := RenameFile(Source, Target);
    if Result then Exit;
    Sleep(250);
  end;
end;

{ Whether the setting is on, for this copy or for one in another folder. }
function AdministratorFor(const Copy_: String): Boolean;
var
  Settings: AnsiString;
begin
  Result := LoadStringFromFile(ExpandConstant('{localappdata}\BabaClips\settings.json'), Settings)
    and (Pos('"AdministratorFor": "', Settings) > 0) and (Pos('"AdministratorFor": ""', Settings) = 0)
    and ((Copy_ = '') or (Pos(Copy_, Settings) > 0));
end;

function RunsAsAdministrator: Boolean;
begin
  Result := AdministratorFor('\\Programs\\BabaClips\\BabaClips.exe"');   // as JSON writes it, without the account's name
end;

{ The box in the file's Properties, under Compatibility, which people were told to tick before there was a setting.
  With it Windows asks at every start and doesn't start BabaClips at sign-in, so the option here replaces it. }
function CompatibilityBox(Remove: Boolean): Boolean;
var
  Flags: String;
begin
  Result := RegQueryStringValue(HKCU, '{#Layers}', Exe, Flags) and (Pos('RUNASADMIN', Flags) > 0);
  if not Result or not Remove then Exit;
  StringChangeEx(Flags, 'RUNASADMIN', '', True);
  if Trim(Flags) = '~' then RegDeleteValue(HKCU, '{#Layers}', Exe) else RegWriteStringValue(HKCU, '{#Layers}', Exe, Flags);
end;

{ BabaClips asks Windows for permission by itself, and does nothing if you say no. }
function SetAdministrator(const OnOff: String): Boolean;
var
  Code: Integer;
begin
  Result := Exec(Exe, 'administrator ' + OnOff, '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

function HasRuntime: Boolean;
begin
  Result := FileExists(ExpandConstant('{sys}\vcruntime140.dll')) and FileExists(ExpandConstant('{sys}\vcruntime140_1.dll'))
    and FileExists(ExpandConstant('{sys}\msvcp140.dll'));
end;

procedure AddToLastPage(const Text: String);
begin
  WizardForm.FinishedLabel.Caption := TrimRight(WizardForm.FinishedLabel.Caption) + #13#10#13#10 + Text;
  WizardForm.IncTopDecHeight(WizardForm.RunList, WizardForm.AdjustLabelHeight(WizardForm.FinishedLabel));
end;

procedure ShowKeyButton(Sender: TObject);
begin
  if Trim(KeyPage.Values[0]) = '' then WizardForm.NextButton.Caption := 'Skip' else WizardForm.NextButton.Caption := 'Connect';
end;

{ After the files are there, because BabaClips itself checks the key with AWS and keeps it, encrypted for this Windows account. }
procedure InitializeWizard;
begin
  KeyPage := CreateInputFilePage(wpInstalling, 'Share your clips', 'BabaClips is installed. This part is optional.',
    'If you were sent a key file, choose it here. It lets you share clips with a link.' + #13#10#13#10
    + 'Without one, everything else works. You can also add it later: right-click the cat next to the clock and choose "Connect to share clips".');
  KeyPage.Add('Key file:', 'Key files (*.csv)|*.csv|All files (*.*)|*.*', '.csv');
  KeyPage.Edits[0].OnChange := @ShowKeyButton;
end;

function ShouldSkipPage(Page: Integer): Boolean;
begin
  Result := (Page = KeyPage.ID) and (WizardSilent or FileExists(ExpandConstant('{localappdata}\BabaClips\aws.dat')));
end;

{ Only the file's path goes to BabaClips and into the log, never what's in it. }
function ConnectKey: Boolean;
var
  Code: Integer;
  Answer: TExecOutput;
  Problem: String;
begin
  KeyFile := RemoveQuotes(Trim(KeyPage.Values[0]));   // Explorer's "Copy as path" adds them
  Result := KeyFile = '';
  if Result then Exit;
  Problem := '';
  if not FileExists(KeyFile) then Problem := 'There is no file with that name. Use Browse to find it.'
  else
  begin
    WizardForm.NextButton.Caption := 'Checking...';
    WizardForm.NextButton.Enabled := False;
    try
      Result := ExecAndCaptureOutput(Exe, 'key ' + AddQuotes(KeyFile), '', SW_SHOWNORMAL, ewWaitUntilTerminated, Code, Answer) and (Code = 0);
      if not Result and (GetArrayLength(Answer.StdOut) > 0) then Problem := Answer.StdOut[0];
    except
      Log(GetExceptionMessage);
    end;
    WizardForm.NextButton.Enabled := True;
    ShowKeyButton(nil);
  end;
  if Result then Exit;
  KeyFile := '';
  if Problem = '' then Problem := 'The key could not be checked. You can skip this and add it later.';
  MsgBox(Problem, mbError, MB_OK);
end;

{ The boxes show how it is now, not what was chosen the last time, because both can be changed without this installer. }
procedure CurPageChanged(Page: Integer);
begin
  if Page = KeyPage.ID then ShowKeyButton(nil);
  if Page = wpFinished then
  begin
    if KeyFile <> '' then
      AddToLastPage('Sharing is connected. Delete "' + ExtractFileName(KeyFile) + '" now, because BabaClips keeps its own encrypted copy.');
    if (Stray <> '') and FileExists(Stray) then
      AddToLastPage('There is another copy of BabaClips in this folder. You can delete it:' + #13#10 + ExtractFileDir(Stray));
  end;
  if Page <> wpSelectTasks then Exit;
  WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
  if BoxesSet then Exit;
  BoxesSet := True;   // coming back to this page keeps what you chose
  if ExpandConstant('{param:tasks|-}') <> '-' then Exit;
  if FileExists(Exe) and not FileExists(ExpandConstant('{userstartup}\BabaClips.lnk')) and not StrayLinks(ExpandConstant('{userstartup}'), False) then
    WizardSelectTasks('!startup');
  if AdministratorFor('') or CompatibilityBox(False) then WizardSelectTasks('administrator');
end;

{ OBS needs these and doesn't bring them. Most gaming PCs have them. }
function NextButtonClick(Page: Integer): Boolean;
var
  Code: Integer;
begin
  Result := True;
  if Page = KeyPage.ID then Result := ConnectKey;
  if (Page <> wpSelectTasks) or HasRuntime then Exit;
  Result := False;
  if SuppressibleMsgBox('BabaClips also needs the Visual C++ runtime from Microsoft, which this PC doesn''t have.' + #13#10#13#10
    + 'Download it now? Open it once it''s there, then come back here and press Install again.', mbConfirmation, MB_YESNO, IDNO) = IDYES then
    ShellExec('open', 'https://aka.ms/vs/17/release/vc_redist.x64.exe', '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

{ The installed version is set aside whole and only deleted once the new one is there. That also leaves no old files behind. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := CloseBabaClips;
  if (Result <> '') or not DirExists(AppFolder) then Exit;
  if DirExists(OldFolder) and not DelTree(OldFolder, True, True, True) then
    Result := 'A folder from an earlier update can''t be deleted: ' + OldFolder + '. Restart the PC and try again.'
  else if not MoveFolder(AppFolder, OldFolder) then
    Result := 'Another program is using the folder ' + AppFolder + '. Close it, or restart the PC, and try again.'
  else
    SetAside := True;
end;

procedure CurStepChanged(Step: TSetupStep);
begin
  if Step = ssInstall then StrayLinks(ExpandConstant('{userstartup}'), True);   // before ours is made, which may have the same name
  if Step <> ssPostInstall then Exit;
  Finished := True;
  DelTree(OldFolder, True, True, True);
  if not FileExists(Exe) or not FileExists(AppFolder + '\obs.dll') or not FileExists(AppFolder + '\core\win-capture\win-capture.dll')
    or not FileExists(AppFolder + '\data\libobs\default.effect') then
    SuppressibleMsgBox('Some of BabaClips'' files are gone again right after installing. A virus scanner may have removed them. Look there first, then install BabaClips again.', mbError, MB_OK, IDOK);

  StrayLinks(ExpandConstant('{userprograms}'), True);
  StrayLinks(ExpandConstant('{userdesktop}'), True);
  StrayLinks(ExpandConstant('{userappdata}\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar'), True);
  CompatibilityBox(True);

  if WizardIsTaskSelected('administrator') then
  begin
    if RunsAsAdministrator then Exit;
    WizardForm.StatusLabel.Caption := 'Windows asks for your permission now...';
    if not SetAdministrator('on') then
      SuppressibleMsgBox('BabaClips is installed, but it won''t run as administrator, because Windows didn''t get your permission. You can try again in Settings, under Keys.', mbInformation, MB_OK, IDOK);
  end
  else if AdministratorFor('') and not SetAdministrator('off') then
    SuppressibleMsgBox('BabaClips still runs as administrator, because Windows didn''t get your permission to change that. You can try again in Settings, under Keys.', mbInformation, MB_OK, IDOK);
end;

{ Cancelled or failed halfway: the version from before comes back. }
procedure DeinitializeSetup;
var
  Code: Integer;
begin
  if not SetAside or Finished then Exit;
  DelTree(AppFolder, True, True, True);
  if MoveFolder(OldFolder, AppFolder) then Exec(Exe, 'tray', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

function InitializeUninstall: Boolean;
begin
  Result := not Capturing;
  if not Result then
    SuppressibleMsgBox('BabaClips is capturing right now. Close the game first, then try again.', mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Problem: String;
begin
  if Step <> usUninstall then Exit;
  Problem := CloseBabaClips;
  { The task may start BabaClips with full rights, so it must not stay behind without it. }
  if (Problem = '') and RunsAsAdministrator and FileExists(Exe) and not SetAdministrator('off') then
    Problem := 'BabaClips runs as administrator, and undoing that needs your permission. Nothing was removed.';
  if Problem = '' then Exit;
  SuppressibleMsgBox(Problem, mbError, MB_OK, IDOK);
  Abort;
end;
