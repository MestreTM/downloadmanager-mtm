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

; O idioma é o do Windows; o primeiro da lista vale para os que não temos.
ShowLanguageDialog=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "it"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "ko"; MessagesFile: "compiler:Languages\Korean.isl"

[CustomMessages]
ptbr.DesktopIcon=Criar atalho na área de trabalho
ptbr.OpenApp=Abrir o Mestre Download Manager
ptbr.DeleteData=Apagar também a lista de downloads, as opções e as contas salvas?%nOs arquivos que você baixou não são apagados.
en.DesktopIcon=Create a desktop shortcut
en.OpenApp=Open Mestre Download Manager
en.DeleteData=Also delete the download list, options and saved accounts?%nThe files you downloaded are not deleted.
es.DesktopIcon=Crear un acceso directo en el escritorio
es.OpenApp=Abrir Mestre Download Manager
es.DeleteData=¿Eliminar también la lista de descargas, las opciones y las cuentas guardadas?%nLos archivos que descargaste no se eliminan.
fr.DesktopIcon=Créer un raccourci sur le Bureau
fr.OpenApp=Ouvrir Mestre Download Manager
fr.DeleteData=Supprimer aussi la liste des téléchargements, les options et les comptes enregistrés ?%nLes fichiers que vous avez téléchargés ne sont pas supprimés.
de.DesktopIcon=Desktopverknüpfung erstellen
de.OpenApp=Mestre Download Manager öffnen
de.DeleteData=Auch die Downloadliste, die Optionen und die gespeicherten Konten löschen?%nIhre heruntergeladenen Dateien werden nicht gelöscht.
it.DesktopIcon=Crea un collegamento sul desktop
it.OpenApp=Apri Mestre Download Manager
it.DeleteData=Eliminare anche l'elenco dei download, le opzioni e gli account salvati?%nI file che hai scaricato non vengono eliminati.
ru.DesktopIcon=Создать ярлык на рабочем столе
ru.OpenApp=Открыть Mestre Download Manager
ru.DeleteData=Удалить также список загрузок, настройки и сохраненные аккаунты?%nСкачанные вами файлы не будут удалены.
zh.DesktopIcon=创建桌面快捷方式
zh.OpenApp=打开 Mestre Download Manager
zh.DeleteData=同时删除下载列表、选项和已保存的账户吗？%n您下载的文件不会被删除。
ja.DesktopIcon=デスクトップにショートカットを作成する
ja.OpenApp=Mestre Download Manager を開く
ja.DeleteData=ダウンロード リスト、オプション、保存されたアカウントも削除しますか?%nダウンロードしたファイルは削除されません。
ko.DesktopIcon=바탕 화면에 바로 가기 만들기
ko.OpenApp=Mestre Download Manager 열기
ko.DeleteData=다운로드 목록, 옵션, 저장된 계정도 삭제하시겠습니까?%n다운로드한 파일은 삭제되지 않습니다.

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopIcon}"

[InstallDelete]
Type: filesandordirs; Name: "{app}\extension"

[Files]
Source: "..\dist\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\MDM.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\MDM.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\MDM.exe"; Parameters: "--register"; Flags: runhidden waituntilterminated
Filename: "{app}\MDM.exe"; Description: "{cm:OpenApp}"; Flags: nowait postinstall skipifsilent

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
    if MsgBox(CustomMessage('DeleteData'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{localappdata}\MestreDownloadManager'), True, True, True);
end;
