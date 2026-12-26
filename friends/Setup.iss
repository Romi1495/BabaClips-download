; The installer for friends: one file to download and open. release.ps1 builds it with Inno Setup, like this:
;   ISCC.exe /DVersion=1.2 /DApp=<folder with the built program> /O<folder for the result> friends\Setup.iss
;
; It installs for one Windows account and needs no administrator rights, except for the option to run BabaClips as
; administrator, for which Windows asks. It works as an update too, also over a copy from the zip that came before it.
; The Update button in the app doesn't use it: src/Updates.cs renames whole folders, so the uninstaller lives
; outside the program's folder, and that folder has to be one of its own. files.txt in it says which files are
; BabaClips', so nothing else is ever deleted.

#define Folder "{localappdata}\Programs\BabaClips"   ; unless you choose another
#define Entry "Software\Microsoft\Windows\CurrentVersion\Uninstall\BabaClips_is1"   ; install.ps1 looks for the folder there too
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
DefaultDirName={code:DefaultFolder}
UsePreviousAppDir=no
UsePreviousTasks=no
DisableDirPage=no
DirExistsWarning=no
AllowUNCPath=no
AllowNetworkDrive=no
; The one from before may name files in a folder that BabaClips has left.
UninstallLogMode=overwrite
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
WizardSelectDir=Install BabaClips {#Version}
SelectDirDesc=It records your games and saves clips when you press the key left of 1.
SelectDirLabel3=BabaClips goes in this folder. It's fine as it is, unless you want it somewhere else.
SelectDirBrowseLabel=Your clips are kept in a folder of their own, which you can choose in BabaClips' settings.
WizardSelectTasks=Options
SelectTasksDesc=You can change these at any time.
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

[Dirs]
; So the uninstaller removes its own folder too, also after a second install, when that folder was there already.
Name: "{localappdata}\Programs\BabaClips uninstaller"; Flags: uninsalwaysuninstall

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
; The program's folder is up to RemoveOurs.
Type: files; Name: "{userstartup}\BabaClips.lnk"

[Code]
const
  EndSession = $16;            // WM_ENDSESSION: Windows sends it when an installer needs a program closed
  Tray = 'BabaClipsTray';
  TrayMutex = 'BabaClips.Tray';

var
  AppFolder: String;                       // where it goes
  Installed: String;                       // where it was, which may be the same, or empty
  BoxesSet, Finished: Boolean;
  Aside: array of String;                  // folders that have ".old" behind their names until the new version is there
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
function SHGetFolderPath(Window: HWND; Folder: Integer; Token: THandle; Flags: DWORD; Path: String): Integer;
external 'SHGetFolderPathW@shell32.dll stdcall';

function UsualFolder: String;
begin
  Result := ExpandConstant('{#Folder}');
end;

function IsEmpty(const Folder: String): Boolean;
var
  Found: TFindRec;
begin
  Result := True;
  if not FindFirst(AddBackslash(Folder) + '*', Found) then Exit;
  repeat
    if (Found.Name <> '.') and (Found.Name <> '..') then Result := False;
  until not Result or not FindNext(Found);
  FindClose(Found);
end;

{ Also if a virus scanner took some of it, because installing again has to fix that. }
function HasBabaClips(const Folder: String): Boolean;
begin
  Result := FileExists(Folder + '\BabaClips.exe') or FileExists(Folder + '\obs.dll') or FileExists(Folder + '\files.txt');
end;

{ Windows' list of apps knows the place. Copies from the zip or install.ps1 aren't in it, but were always in the usual one. }
function InstalledFolder: String;
begin
  if RegQueryStringValue(HKCU, '{#Entry}', 'InstallLocation', Result) then
  begin
    Result := RemoveBackslashUnlessRoot(Result);
    if HasBabaClips(Result) then Exit;
  end;
  if not IsEmpty(UsualFolder) then Result := UsualFolder else Result := '';
end;

function DefaultFolder(Param: String): String;
begin
  Result := InstalledFolder;
  if Result = '' then Result := UsualFolder;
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
          if CompareText(ExtractFileDir(Link.TargetPath), Installed) <> 0 then Stray := Link.TargetPath;   // that one goes away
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
  if (Window <> 0) and IsStray(ProgramOf(Window)) and (CompareText(ExtractFileDir(ProgramOf(Window)), Installed) <> 0) then Stray := ProgramOf(Window);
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

{ Deletes BabaClips' own files, and the folder if nothing else was in it. }
procedure RemoveOurs(const Folder: String);
var
  Files: TArrayOfString;
  I: Integer;
  Part: String;
begin
  if not LoadStringsFromFile(Folder + '\files.txt', Files) then
  begin
    { Versions up to 1.0.4 have no list, and were always in the usual folder. }
    if Pos(Lowercase(UsualFolder), Lowercase(Folder)) = 1 then
    begin
      DelTree(Folder, True, True, True);
      Exit;
    end;
    if not LoadStringsFromFile(AppFolder + '\files.txt', Files) then Exit;   // somebody deleted the list, and this is close enough
  end;
  for I := 0 to GetArrayLength(Files) - 1 do DeleteFile(Folder + '\' + Files[I]);
  DeleteFile(Folder + '\files.txt');
  for I := 0 to GetArrayLength(Files) - 1 do
  begin
    Part := ExtractFileDir(Folder + '\' + Files[I]);
    while (Length(Part) >= Length(Folder)) and RemoveDir(Part) do Part := ExtractFileDir(Part);   // only works on an empty one
  end;
end;

{ What somebody else put in the program's folder goes back to where it was. }
procedure PutBack(const Source, Target: String);
var
  Found: TFindRec;
  Name: String;
begin
  if not DirExists(Source) then Exit;
  ForceDirectories(Target);
  if FindFirst(Source + '\*', Found) then
  try
    repeat
      if (Found.Name = '.') or (Found.Name = '..') then Continue;
      Name := Target + '\' + Found.Name;
      if (Found.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0) and DirExists(Name) then PutBack(Source + '\' + Found.Name, Name)
      else
      begin
        while FileExists(Name) or DirExists(Name) do Name := Name + ' (old)';
        RenameFile(Source + '\' + Found.Name, Name);
      end;
    until not FindNext(Found);
  finally
    FindClose(Found);
  end;
  RemoveDir(Source);
end;

{ A text from BabaClips' settings, or nothing. }
function Setting(const Name: String): String;
var
  Json: AnsiString;
  Text: String;
  I: Integer;
begin
  Result := '';
  if not LoadStringFromFile(ExpandConstant('{localappdata}\BabaClips\settings.json'), Json) then Exit;
  Text := String(Json);
  I := Pos('"' + Name + '": "', Text);
  if I = 0 then Exit;
  I := I + Length(Name) + 5;
  while (I <= Length(Text)) and (Text[I] <> '"') do
  begin
    if (Text[I] = '\') and (Text[I + 1] = 'u') then
    begin
      Result := Result + Chr(StrToInt('$' + Copy(Text, I + 2, 4)));
      I := I + 6;
    end
    else
    begin
      if Text[I] = '\' then I := I + 1;
      Result := Result + Text[I];
      I := I + 1;
    end;
  end;
end;

function ClipsFolder: String;
var
  Shell: Variant;
begin
  Result := Setting('OutputFolder');
  try
    if Result <> '' then
    begin
      Shell := CreateOleObject('WScript.Shell');
      Result := Shell.ExpandEnvironmentStrings(Result);
    end
    else
    begin
      SetLength(Result, 260);
      if SHGetFolderPath(0, 14 { Videos }, 0, 0, Result) = 0 then
        Result := AddBackslash(Copy(Result, 1, Pos(#0, Result) - 1)) + 'BabaClips'
      else
        Result := '';
    end;
  except
    Log(GetExceptionMessage);
  end;
end;

function RunsAsAdministrator: Boolean;
begin
  Result := CompareText(Setting('AdministratorFor'), Exe) = 0;
end;

function IsInside(const Path, Folder: String): Boolean;
begin
  Result := (Folder <> '') and (Pos(AddBackslash(Lowercase(Folder)), AddBackslash(Lowercase(Path))) = 1);
end;

{ An update puts the new version beside the old one and swaps their names, so the folder around it counts. }
function CanUpdateIn(const Folder: String): Boolean;
var
  Around, Test: String;
begin
  Around := ExtractFileDir(Folder);
  while not DirExists(Around) and (Around <> ExtractFileDir(Around)) do Around := ExtractFileDir(Around);
  Test := AddBackslash(Around) + 'BabaClips installer test';
  Result := CreateDir(Test) and RenameFile(Test, Test + ' 2');
  RemoveDir(Test);
  RemoveDir(Test + ' 2');
  { Setup may have more rights than BabaClips will. }
  if IsInside(Folder, ExpandConstant('{commonpf64}')) or IsInside(Folder, ExpandConstant('{commonpf32}')) or IsInside(Folder, ExpandConstant('{win}')) then Result := False;
end;

{ Why BabaClips can't go in this folder, or nothing. }
function WhyNot(const Folder: String): String;
begin
  Result := '';
  if (CompareText(Folder, Installed) = 0) or (CompareText(Folder, UsualFolder) = 0) then Exit;
  if not CanUpdateIn(Folder) then
    Result := 'Windows protects that place, so BabaClips couldn''t update itself there. Choose a folder outside Program Files, such as one on another drive.'
  else if IsInside(Folder, ClipsFolder) or IsInside(ClipsFolder, Folder) then
    Result := 'Your clips are kept there: ' + ClipsFolder + #13#10#13#10 + 'Choose another folder, so clips and program stay apart.'
  else if IsInside(Folder, ExpandConstant('{localappdata}\BabaClips')) then
    Result := 'BabaClips keeps its settings there. Choose another folder.'
  else if IsInside(Folder, Installed) then
    Result := 'That is inside the folder BabaClips is in now. Choose another folder.'
  else if not IsEmpty(Folder) then
    Result := 'There are already other things in that folder, and BabaClips needs one of its own. Choose another folder, or type a new name.'
  else if DirExists(Folder + '.old') or DirExists(Folder + '.new') then
    Result := 'BabaClips needs the names "' + ExtractFileName(Folder) + '.old" and "' + ExtractFileName(Folder) + '.new" for its updates, and there is already such a folder. Choose another name.';
end;

{ Someone who types a folder that has other things in it means a new one inside. Browse adds that by itself. }
function ChooseFolder: Boolean;
var
  Inside, Problem: String;
begin
  AppFolder := RemoveBackslashUnlessRoot(ExpandFileName(Trim(WizardDirValue)));
  Problem := WhyNot(AppFolder);
  Result := Problem = '';
  if Result then Exit;
  Inside := AddBackslash(AppFolder) + 'BabaClips';
  if DirExists(AppFolder) and (CompareText(ExtractFileName(AppFolder), 'BabaClips') <> 0) and (WhyNot(Inside) = '') then
  begin
    Problem := 'BabaClips needs a folder of its own, so it will go here:' + #13#10#13#10 + Inside;
    if SuppressibleMsgBox(Problem, mbInformation, MB_OKCANCEL, IDCANCEL) <> IDOK then Exit;
    WizardForm.DirEdit.Text := Inside;
    AppFolder := Inside;
    Result := True;
  end
  else
    SuppressibleMsgBox(Problem, mbError, MB_OK, IDOK);
end;

{ The box in the file's Properties, under Compatibility, which people were told to tick before there was a setting.
  With it Windows asks at every start and doesn't start BabaClips at sign-in, so the option here replaces it. }
function CompatibilityBox(const Exe: String; Remove: Boolean): Boolean;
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
  Installed := InstalledFolder;
  KeyPage := CreateInputFilePage(wpInstalling, 'Share your clips', 'BabaClips is installed. This part is optional.',
    'If you were sent a key file, choose it here. It lets you share clips with a link.' + #13#10#13#10
    + 'Without one, everything else works. You can also add it later, in Settings under Sharing.');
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
  if (Installed <> '') and not FileExists(ExpandConstant('{userstartup}\BabaClips.lnk')) and not StrayLinks(ExpandConstant('{userstartup}'), False) then
    WizardSelectTasks('!startup');
  if (Setting('AdministratorFor') <> '') or ((Installed <> '') and CompatibilityBox(Installed + '\BabaClips.exe', False)) then WizardSelectTasks('administrator');
end;

{ OBS needs these and doesn't bring them. Most gaming PCs have them. }
function NextButtonClick(Page: Integer): Boolean;
var
  Code: Integer;
begin
  Result := True;
  if Page = KeyPage.ID then Result := ConnectKey;
  if Page = wpSelectDir then Result := ChooseFolder;
  if (Page <> wpSelectTasks) or HasRuntime then Exit;
  Result := False;
  if SuppressibleMsgBox('BabaClips also needs the Visual C++ runtime from Microsoft, which this PC doesn''t have.' + #13#10#13#10
    + 'Download it now? Open it once it''s there, then come back here and press Install again.', mbConfirmation, MB_YESNO, IDNO) = IDYES then
    ShellExec('open', 'https://aka.ms/vs/17/release/vc_redist.x64.exe', '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

{ Gives a folder back the name it had. }
procedure TakeBack(const Folder: String);
begin
  if DirExists(Folder) then DelTree(Folder, True, True, True);   // half of the new version. The one from before is whole
  MoveFolder(Folder + '.old', Folder);
end;

{ Empty if it worked, or if there's nothing in the way. }
function PutAside(const Folder: String): String;
var
  Old: String;
begin
  Result := '';
  Old := Folder + '.old';
  if (Folder = '') or not DirExists(Folder) or IsEmpty(Folder) then Exit;
  if DirExists(Old) then RemoveOurs(Old);
  if DirExists(Old) then
    Result := 'A folder from an earlier update is in the way: ' + Old + '. Restart the PC and try again, or move it somewhere else.'
  else if not MoveFolder(Folder, Old) then
    Result := 'Another program is using the folder ' + Folder + '. Close it, or restart the PC, and try again.'
  else
  begin
    SetArrayLength(Aside, GetArrayLength(Aside) + 1);
    Aside[GetArrayLength(Aside) - 1] := Folder;
  end;
end;

{ The installed version is set aside whole and only deleted once the new one is there. That also leaves no old files behind. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := CloseBabaClips;
  if Result = '' then Result := PutAside(AppFolder);
  if (Result = '') and (CompareText(Installed, AppFolder) <> 0) then Result := PutAside(Installed);
end;

procedure CurStepChanged(Step: TSetupStep);
var
  I: Integer;
begin
  if Step = ssInstall then StrayLinks(ExpandConstant('{userstartup}'), True);   // before ours is made, which may have the same name
  if Step <> ssPostInstall then Exit;
  Finished := True;
  for I := 0 to GetArrayLength(Aside) - 1 do
  begin
    RemoveOurs(Aside[I] + '.old');
    PutBack(Aside[I] + '.old', Aside[I]);
  end;
  if not FileExists(Exe) or not FileExists(AppFolder + '\obs.dll') or not FileExists(AppFolder + '\core\win-capture\win-capture.dll')
    or not FileExists(AppFolder + '\data\libobs\default.effect') then
    SuppressibleMsgBox('Some of BabaClips'' files are gone again right after installing. A virus scanner may have removed them. Look there first, then install BabaClips again.', mbError, MB_OK, IDOK);

  StrayLinks(ExpandConstant('{userprograms}'), True);
  StrayLinks(ExpandConstant('{userdesktop}'), True);
  StrayLinks(ExpandConstant('{userappdata}\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar'), True);
  CompatibilityBox(Exe, True);
  if Installed <> '' then CompatibilityBox(Installed + '\BabaClips.exe', True);

  if WizardIsTaskSelected('administrator') then
  begin
    if RunsAsAdministrator then Exit;
    WizardForm.StatusLabel.Caption := 'Windows asks for your permission now...';
    if not SetAdministrator('on') then
      SuppressibleMsgBox('BabaClips is installed, but it won''t run as administrator, because Windows didn''t get your permission. You can try again in Settings, under App.', mbInformation, MB_OK, IDOK);
  end
  else if (Setting('AdministratorFor') <> '') and not SetAdministrator('off') then
    SuppressibleMsgBox('BabaClips still runs as administrator, because Windows didn''t get your permission to change that. You can try again in Settings, under App.', mbInformation, MB_OK, IDOK);
end;

{ Cancelled or failed halfway: the version from before comes back. }
procedure DeinitializeSetup;
var
  I, Code: Integer;
begin
  if Finished or (GetArrayLength(Aside) = 0) then Exit;
  for I := 0 to GetArrayLength(Aside) - 1 do TakeBack(Aside[I]);
  Exec(Installed + '\BabaClips.exe', 'tray', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

function InitializeUninstall: Boolean;
begin
  AppFolder := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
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
  if Problem = '' then
  begin
    RemoveOurs(AppFolder);
    RemoveOurs(AppFolder + '.old');   // from an update that was cut off
    RemoveOurs(AppFolder + '.new');
    Exit;
  end;
  SuppressibleMsgBox(Problem, mbError, MB_OK, IDOK);
  Abort;
end;
