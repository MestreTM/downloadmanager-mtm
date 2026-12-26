; Instalador por usuário: não pede administrador.
#define AppName "Mestre Download Manager"
#ifndef AppVersion
  #error Use build.ps1, que informa a versão
#endif

[Setup]
AppId={{7B1C6E0A-3C54-4E0B-9C1D-4D444D010001}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppName}
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\MestreDownloadManager
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=MDM-Setup-{#AppVersion}
SetupIconFile=..\src\MDM.App\Assets\mdm.ico
UninstallDisplayIcon={app}\MDM.exe
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
LZMANumBlockThreads=4
WizardStyle=modern
CloseApplications=no
; A ponte do navegador procura este nome para não abrir o programa no meio da troca.
SetupMutex=MDM.Setup.7B1C6E0A
AppPublisherURL=https://github.com/MestreTM/downloadmanager-mtm
AppUpdatesURL=https://github.com/MestreTM/downloadmanager-mtm/releases

[Languages]
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "desktopicon"; Description: "Criar atalho na área de trabalho"

[InstallDelete]
Type: filesandordirs; Name: "{app}\extension"

[Files]
Source: "..\dist\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\MDM.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\MDM.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\MDM.exe"; Parameters: "--register"; Flags: runhidden waituntilterminated
Filename: "{app}\MDM.exe"; Description: "Abrir o {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\MDM.exe"; Parameters: "--quit"; Flags: runhidden waituntilterminated; RunOnceId: "Quit"
Filename: "{app}\MDM.exe"; Parameters: "--unregister"; Flags: runhidden waituntilterminated; RunOnceId: "Unregister"

[Code]
var
  Closed: Boolean;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Closed := True;
  { Atualização: fecha o programa aberto guardando os downloads em andamento. }
  if FileExists(ExpandConstant('{app}\MDM.exe')) then
    Exec(ExpandConstant('{app}\MDM.exe'), '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := '';
end;

{ Atualização pedida pelo próprio programa: reabre como estava, mesmo que a instalação tenha falhado. }
procedure DeinitializeSetup();
var
  Mode, Args: String;
  Code: Integer;
begin
  Mode := ExpandConstant('{param:UPDATE|}');
  if not Closed or (Mode = '') then Exit;
  Args := '--updated';
  if Mode <> 'show' then Args := Args + ' --background';
  Exec(ExpandConstant('{app}\MDM.exe'), Args, '', SW_SHOWNORMAL, ewNoWait, Code);
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
begin
  if (Step = usPostUninstall) and not UninstallSilent and DirExists(ExpandConstant('{localappdata}\MestreDownloadManager')) then
    if MsgBox('Apagar também a lista de downloads, as opções e as contas salvas?' + #13#10 + 'Os arquivos que você baixou não são apagados.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{localappdata}\MestreDownloadManager'), True, True, True);
end;
