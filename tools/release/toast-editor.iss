; Build with: iscc /DReleaseName=axolotl /DSourceDir=<folder from stage.sh> toast-editor.iss

#ifndef ReleaseName
  #error ReleaseName not defined
#endif
#ifndef SourceDir
  #error SourceDir not defined
#endif

[Setup]
AppId={{C2A7D9E4-31B8-4F6A-8E57-9D0B64F1A3C8}
AppName=Toast Editor
AppVersion={#ReleaseName}
AppVerName=Toast Editor ({#ReleaseName})
AppPublisher=nullptr Studios
; Per user and writable: the engine compiles the native extension in here.
; The folder is fixed because updates delete subfolders of it
DefaultDirName={localappdata}\nullptr-studios\toast-editor
DisableDirPage=yes
UsePreviousAppDir=no
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no
ChangesAssociations=yes
ChangesEnvironment=yes
OutputBaseFilename=ToastEditor-setup
SetupIconFile=installer.ico
Compression=lzma2
SolidCompression=yes
UninstallDisplayIcon={app}\editor\editor.exe
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[InstallDelete]
; Leave nothing of the previous release behind. build and .xmake too: xmake compares
; file dates and could keep objects compiled from the old sources
Type: filesandordirs; Name: "{app}\editor"
Type: filesandordirs; Name: "{app}\src"
Type: filesandordirs; Name: "{app}\include"
Type: filesandordirs; Name: "{app}\protos"
Type: filesandordirs; Name: "{app}\build"
Type: filesandordirs; Name: "{app}\.xmake"

[UninstallDelete]
; Written after the install, by the editor and by xmake
Type: filesandordirs; Name: "{app}\editor"
Type: filesandordirs; Name: "{app}\include"
Type: filesandordirs; Name: "{app}\build"
Type: filesandordirs; Name: "{app}\.xmake"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{autoprograms}\Toast Editor"; Filename: "{app}\editor\editor.exe"; WorkingDir: "{app}\editor"
Name: "{autodesktop}\Toast Editor"; Filename: "{app}\editor\editor.exe"; WorkingDir: "{app}\editor"; Tasks: desktopicon

[Registry]
; The editor writes these itself on every start (ShellIntegration.cs), they are here so
; .toast files work before the first start and so uninstalling removes them
Root: HKCU; Subkey: "Software\Classes\.toast"; ValueType: string; ValueData: "ToastEngine.Project"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\ToastEngine.Project"; ValueType: string; ValueData: "Toast Engine Project"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\ToastEngine.Project\DefaultIcon"; ValueType: string; ValueData: """{app}\editor\Resources\toast_file.ico"""
Root: HKCU; Subkey: "Software\Classes\ToastEngine.Project\shell\open\command"; ValueType: string; ValueData: """{app}\editor\editor.exe"" ""%1"""
Root: HKCU; Subkey: "Environment"; ValueType: string; ValueName: "TOAST_EDITOR_SDK"; ValueData: "{app}\editor\sdk\editor"; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Environment"; ValueType: none; ValueName: "TOAST_PATH"; Flags: uninsdeletevalue

[Run]
; Interactive install
Filename: "{app}\editor\editor.exe"; WorkingDir: "{app}\editor"; Description: "Launch Toast Editor"; Flags: nowait postinstall skipifsilent
; Update started from the editor
Filename: "{app}\editor\editor.exe"; WorkingDir: "{app}\editor"; Flags: nowait; Check: WizardSilent

[Code]
{ A newer major version doesn't replace the .NET 8 runtime, so look for 8.x }
function DotNet8In(Folder: String): Boolean;
var
  Found: TFindRec;
begin
  Result := FindFirst(Folder + '\dotnet\shared\Microsoft.NETCore.App\8.*', Found);
  if Result then
    FindClose(Found);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ErrorCode: Integer;
begin
  if (CurStep = ssPostInstall) and (not WizardSilent) and
     (not DotNet8In(ExpandConstant('{commonpf64}'))) and
     (not DotNet8In(ExpandConstant('{localappdata}\Microsoft'))) then
    if MsgBox('Toast Editor needs the .NET 8 runtime, which was not found.' + #13#10 +
              'Open the download page now?', mbConfirmation, MB_YESNO) = IDYES then
      ShellExec('open', 'https://dotnet.microsoft.com/download/dotnet/8.0', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
end;
