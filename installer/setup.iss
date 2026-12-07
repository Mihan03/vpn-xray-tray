#ifndef AppVersion
  #define AppVersion "2.0.0"
#endif
#ifndef StageDir
  #define StageDir "..\dist\stage"
#endif
#ifndef OutDir
  #define OutDir "..\dist"
#endif
#ifndef IconFile
  #define IconFile "..\src\tray.ico"
#endif

[Setup]
AppId={{8E92D6B4-5A7F-4D31-9C0A-71F6E4A2C3B8}
AppName=VPN и Xray
AppVersion={#AppVersion}
AppVerName=VPN и Xray {#AppVersion}
AppPublisher=VPN и Xray
DefaultDirName={localappdata}\Programs\VpnXray
DefaultGroupName=VPN и Xray
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutDir}
OutputBaseFilename=VpnXray-Setup-{#AppVersion}
SetupIconFile={#IconFile}
UninstallDisplayIcon={app}\VpnXray.exe
UninstallDisplayName=VPN и Xray
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern dynamic
DisableWelcomePage=no
ShowLanguageDialog=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительно:"
Name: "autostart"; Description: "Запускать вместе с Windows (в трее)"; GroupDescription: "Дополнительно:"

[Files]
Source: "{#StageDir}\VpnXray.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\bin\xray.exe"; DestDir: "{app}\bin"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\VPN и Xray"; Filename: "{app}\VpnXray.exe"
Name: "{autodesktop}\VPN и Xray"; Filename: "{app}\VpnXray.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "BssV2rayTray"; ValueData: """{app}\VpnXray.exe"" --hidden"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\VpnXray.exe"; Description: "Запустить VPN и Xray"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\VpnXray.exe"; Parameters: "--uninstall-cleanup"; RunOnceId: "VpnXrayCleanup"; Flags: runhidden waituntilterminated

[Code]
procedure CloseTrayGui();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM VpnXray.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(300);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExistingExe: String;
  ResultCode: Integer;
begin
  CloseTrayGui();
  ExistingExe := ExpandConstant('{app}\VpnXray.exe');
  if FileExists(ExistingExe) then
  begin
    Exec(ExistingExe, '--stop-core', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(300);
  end;
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  // Закрываем GUI перед запуском [UninstallRun] (--uninstall-cleanup сам снимет PAC, автозапуск и остановит наш xray.exe).
  CloseTrayGui();
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    DataDir := ExpandConstant('{localappdata}\BssV2rayTray');
    if DirExists(DataDir) then
    begin
      if MsgBox('Удалить также сохранённые настройки, подписки и журналы VPN и Xray?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(DataDir, True, True, True);
    end;
  end;
end;