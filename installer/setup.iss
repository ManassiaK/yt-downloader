; The installation wizard, made with Inno Setup (https://jrsoftware.org/isinfo.php).
; build.ps1 builds the app and runs this with /DAppVersion and /DAppFiles.

#ifndef AppVersion
  #error Run build.ps1, which says which version this is
#endif
; Where the app keeps its settings, queue and helper programs, as in AppSettings.DataDirectory.
#ifndef DataFolder
  #define DataFolder "YtDownloader"
#endif
#define Page "https://github.com/ManassiaK/yt-downloader"

; Every open window holds one of these names, see QueueSlot. While one does, nothing is replaced or removed,
; so that a recording is never cut off.
#define OpenWindows "YtDownloader.Queue"
#define Slot 2
#sub AddWindow
  #define public OpenWindows OpenWindows + ",YtDownloader.Queue." + Str(Slot)
#endsub
#for {Slot = 2; Slot <= 20; Slot++} AddWindow

[Setup]
; Never change this: it is how a new version finds the old one.
AppId={{6F0B7C52-3E1D-4B8A-9C57-2D8E41A7F3B6}
AppName=YT Downloader
AppVersion={#AppVersion}
AppVerName=YT Downloader {#AppVersion}
AppPublisher=ManassiaK
AppPublisherURL={#Page}
AppSupportURL={#Page}/issues
AppUpdatesURL={#Page}/releases/latest
VersionInfoVersion={#AppVersion}
; For this Windows account only, so that nobody has to ask an administrator.
PrivilegesRequired=lowest
DefaultDirName={autopf}\YT Downloader
MinVersion=10.0.17763
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
AppMutex={#OpenWindows}
CloseApplications=no
DisableWelcomePage=no
DisableProgramGroupPage=yes
DisableReadyPage=yes
Uninstallable=not IsPortable
UninstallDisplayName=YT Downloader
UninstallDisplayIcon={app}\YtDownloader.App.exe
OutputBaseFilename=YtDownloader-Setup
Compression=lzma2/max
SolidCompression=yes
SetupIconFile=..\src\YtDownloader.App\app.ico
; Light or dark as Windows is, in the app's own colours.
WizardStyle=modern dynamic windows11 hidebevels
WizardBackColor=#F0F4F9
WizardBackColorDynamicDark=#131314
WizardImageBackColor=#F0F4F9
WizardImageBackColorDynamicDark=#131314
WizardSmallImageBackColor=#F0F4F9
WizardSmallImageBackColorDynamicDark=#131314
WizardImageFile=wizard-light.png
WizardImageFileDynamicDark=wizard-dark.png
WizardSmallImageFile=small-light.png
WizardSmallImageFileDynamicDark=small-dark.png

[Messages]
SetupWindowTitle=Install %1
WelcomeLabel1=Install YT Downloader
WelcomeLabel2=This puts version {#AppVersion} on your computer. It takes less than a minute and needs no administrator rights.%n%nIf you already have it, it is updated. Your settings and unfinished downloads are kept.
ClickNext=
WizardSelectDir=Folder
SelectDirDesc=Where should it be installed?
SelectDirLabel3=It will be installed in this folder.
SelectDirBrowseLabel=The suggested folder is fine for most people. To choose another one, press Browse.
WizardSelectTasks=Shortcuts
SelectTasksDesc=How do you want to start it?
SelectTasksLabel2=It will be in the Start menu. You can have it on your desktop too.
FinishedHeadingLabel=YT Downloader is installed
FinishedLabelNoIcons=You will find it in the Start menu.%n%nThe first time it opens, it downloads the helper programs it needs. Give it a minute or two, depending on your connection.
FinishedLabel=You will find it in the Start menu.%n%nThe first time it opens, it downloads the helper programs it needs. Give it a minute or two, depending on your connection.
ClickFinish=

[Tasks]
Name: desktop; Description: "Put a shortcut on the desktop"

[Files]
Source: "{#AppFiles}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\YT Downloader"; Filename: "{app}\YtDownloader.App.exe"; Check: not IsPortable
Name: "{autodesktop}\YT Downloader"; Filename: "{app}\YtDownloader.App.exe"; Tasks: desktop; Check: not IsPortable

[Run]
Filename: "{app}\YtDownloader.App.exe"; Description: "Open YT Downloader now"; Flags: nowait postinstall skipifsilent

[InstallDelete]
; What .NET unpacks from the app when it starts, which is another folder for every version.
Type: filesandordirs; Name: "{%TEMP}\.net\YtDownloader.App"

[UninstallDelete]
Type: filesandordirs; Name: "{%TEMP}\.net\YtDownloader.App"

[Code]
{ The app updates itself by starting this wizard with /REOPEN=<itself>, and with /PORTABLE=yes when it is a copy that was
  never installed. See AppUpdate.cs. }
var
  Updated: Boolean;

function IsPortable: Boolean;
begin
  Result := ExpandConstant('{param:portable|no}') = 'yes';
end;

function AppToReopen: String;
begin
  Result := ExpandConstant('{param:reopen|}');
end;

function IsRunning(const App: String): Boolean;
var
  Stream: TFileStream;
begin
  Result := False;
  if not FileExists(App) then Exit;
  try
    Stream := TFileStream.Create(App, fmOpenReadWrite or fmShareExclusive);
    Stream.Free;
  except
    Result := True;
  end;
end;

{ The app closes after starting this, once its downloads have stopped. }
function InitializeSetup: Boolean;
var
  Waited: Integer;
begin
  Result := True;
  if AppToReopen = '' then Exit;
  while (Waited < 60000) and (CheckForMutexes('{#OpenWindows}') or IsRunning(AppToReopen)) do
  begin
    Sleep(200);
    Waited := Waited + 200;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then Updated := True;
end;

{ Also comes after a failure, so that the user always gets the app back. }
procedure DeinitializeSetup;
var
  How: String;
  Code: Integer;
begin
  if (AppToReopen = '') or CheckForMutexes('{#OpenWindows}') then Exit;
  if Updated then How := '--updated' else How := '--update-failed';
  Exec(AppToReopen, How, '', SW_SHOWNORMAL, ewNoWait, Code);
end;

{ The last page with a question says what its button does. }
procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpSelectTasks then WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Data: String;
begin
  if CurUninstallStep <> usPostUninstall then Exit;
  Data := ExpandConstant('{localappdata}\{#DataFolder}');
  if DirExists(Data) and (SuppressibleMsgBox('Do you also want to delete your settings, the list of unfinished downloads and the helper programs the app downloaded?'
    + #13#10#13#10 + 'The videos you saved stay where they are either way.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES) then
    DelTree(Data, True, True, True);
end;
