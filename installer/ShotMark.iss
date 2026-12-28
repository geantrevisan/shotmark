; Instalador do ShotMark (Inno Setup 6) — https://jrsoftware.org/isinfo.php
; Compilado pelo build-installer.cmd ou pelo GitHub Actions (.github/workflows/release.yml).
; A atualização automática do app roda este instalador com /SILENT.
; Uso manual: iscc /DAppVersion=1.0.0 /DSourceDir=..\publish\win-x64 installer\ShotMark.iss

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

#define AppName "ShotMark"
#define AppPublisher "Gean Fioramonte Trevisan"
#define AppURL "https://github.com/geantrevisan/shotmark"
#define AppExe "ShotMark.exe"
; Chave de desinstalação que o Inno Setup cria a partir do AppId abaixo.
#define UninstallKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\{6F3C2B1E-8A4D-4F7B-9C21-5D0E7A9B3C42}_is1"

[Setup]
AppId={{6F3C2B1E-8A4D-4F7B-9C21-5D0E7A9B3C42}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Instala sem pedir administrador (por usuário); quem quiser pode instalar para todos.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=ShotMark-Setup-{#AppVersion}
SetupIconFile=..\src\ShotMark\Assets\ShotMark.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; O Explorer passa a conhecer os arquivos .smk na hora.
ChangesAssociations=yes
CloseApplications=force
RestartApplications=no

[Languages]
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "startup"; Description: "Iniciar o ShotMark com o Windows (fica na bandeja)"; GroupDescription: "Opções:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon; Check: not IsSilentUpgrade

[Registry]
; Mesmo valor que o próprio app grava em Configurações > Geral > Iniciar com o Windows.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "ShotMark"; ValueData: """{app}\{#AppExe}"" --tray"; Tasks: startup; Check: not IsSilentUpgrade; Flags: uninsdeletevalue
; Arquivos .smk abrem com o ShotMark; imagens só ganham o ShotMark na lista do "Abrir com" (o programa padrão não muda).
Root: HKA; Subkey: "Software\Classes\.smk\OpenWithProgids"; ValueType: string; ValueName: "ShotMark.smk"; ValueData: ""; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\ShotMark.smk"; ValueType: string; ValueName: ""; ValueData: "Captura do ShotMark"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\ShotMark.smk\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#AppExe},0"
Root: HKA; Subkey: "Software\Classes\ShotMark.smk\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".smk"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".png"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".jpg"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".jpeg"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".bmp"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".gif"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".webp"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".tif"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".tiff"; ValueData: ""

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
; Atualização automática (o app roda o instalador com /SILENT): reabre o ShotMark ao terminar.
Filename: "{app}\{#AppExe}"; Flags: nowait runasoriginaluser; Check: WizardSilent

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/im {#AppExe} /f"; Flags: runhidden; RunOnceId: "KillShotMark"

[UninstallDelete]
; Remove a entrada de inicialização mesmo se foi ligada pelo app (as capturas do usuário são mantidas).
Type: files; Name: "{app}\*.log"
; Atualizações baixadas e arquivos temporários do app (melhor esforço: é a pasta de quem desinstala).
Type: filesandordirs; Name: "{%TEMP}\{#AppName}"
Type: filesandordirs; Name: "{%TEMP}\.net\{#AppName}"

[Code]
var
  SilentUpgrade, CopyDone: Boolean;
  InstalledDir: String;

function InitializeSetup: Boolean;
begin
  // Verificado uma vez só, antes de este instalador gravar a própria chave de desinstalação.
  SilentUpgrade := WizardSilent and
    (RegKeyExists(HKEY_CURRENT_USER, '{#UninstallKey}') or RegKeyExists(HKEY_LOCAL_MACHINE, '{#UninstallKey}'));
  RegQueryStringValue(HKA, '{#UninstallKey}', 'InstallLocation', InstalledDir);
  Result := True;
end;

// Atualização automática: não recria o ícone nem a inicialização com o Windows que o usuário removeu.
// Numa primeira instalação silenciosa (winget etc.) as opções padrão valem.
function IsSilentUpgrade: Boolean;
begin
  Result := SilentUpgrade;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then CopyDone := True;
end;

// A atualização falhou (disco cheio, antivírus, Windows à espera de reinício): reabre a versão que ficou, que avisa
// o usuário. Até a 1.2.1 o ShotMark fecha antes de o instalador começar, então vale também para falhas antes da cópia;
// uma cópia ainda aberta ignora o aviso. Em caso de sucesso quem reabre é a seção [Run].
procedure DeinitializeSetup;
var
  Code: Integer;
begin
  // A pasta vem do registro: {app} ainda não existe quando a falha é logo no início.
  if SilentUpgrade and not CopyDone and (InstalledDir <> '') then
    ExecAsOriginalUser(AddBackslash(InstalledDir) + '{#AppExe}', '--update-failed', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'ShotMark');
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run', 'ShotMark');
  end;
end;
