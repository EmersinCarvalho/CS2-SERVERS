#ifndef MyAppVersion
  #define MyAppVersion "2.2.0"
#endif
#ifndef AppNumericVersion
  #define AppNumericVersion "2.2.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\artifacts\CS2Servers-v2.2.0-win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\releases\v2.2.0"
#endif

[Setup]
AppId={{9E5C7A1B-4D82-4F6E-B319-7A2F5C8E4D02}
AppName=CS2 Servers V2
AppVersion={#MyAppVersion}
AppVerName=CS2 Servers V2 {#MyAppVersion}
AppPublisher=CS2 Servers V2
DefaultDirName={autopf}\CS2 Servers V2
DefaultGroupName=CS2 Servers V2
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
AppMutex=Local\CS2ServersV2_AppRunning
CloseApplications=no
UninstallDisplayIcon={app}\CS2Servers.Desktop.exe
UninstallDisplayName=CS2 Servers V2
OutputBaseFilename=CS2Servers-v{#MyAppVersion}-win-x64-setup
OutputDir={#OutputDir}
InfoBeforeFile=..\installer\INSTALL-INFO.txt
VersionInfoVersion={#AppNumericVersion}
VersionInfoProductName=CS2 Servers V2
VersionInfoProductVersion={#AppNumericVersion}
VersionInfoDescription=Instalador do CS2 Servers V2

[Languages]
Name: "portuguese"; MessagesFile: "compiler:Languages\Portuguese.isl"
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\CS2 Servers V2"; Filename: "{app}\CS2Servers.Desktop.exe"
Name: "{group}\{cm:UninstallProgram,CS2 Servers V2}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\CS2 Servers V2"; Filename: "{app}\CS2Servers.Desktop.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\CS2Servers.Desktop.exe"; Description: "{cm:LaunchProgram,CS2 Servers V2}"; Flags: nowait postinstall skipifsilent

[Code]
function IsV1ProtectedPath(const DirPath: string): Boolean;
var
  Normalized: string;
begin
  Normalized := Lowercase(RemoveBackslashUnlessRoot(Trim(DirPath)));
  Result := (Normalized = 'c:\cs2manager') or (Pos('c:\cs2manager\', Normalized) = 1);
end;

function GetEffectiveDataDir(): string;
var
  EnvDir: string;
begin
  EnvDir := Trim(GetEnv('CS2SERVERS_V2_DATA_DIR'));
  if EnvDir <> '' then
    Result := RemoveBackslashUnlessRoot(EnvDir)
  else
    Result := ExpandConstant('{localappdata}\CS2Servers\V2');
end;

function FileContainsText(const FilePath, Needle: string): Boolean;
var
  Lines: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if not FileExists(FilePath) then Exit;
  if LoadStringsFromFile(FilePath, Lines) then
  begin
    for I := 0 to GetArrayLength(Lines) - 1 do
    begin
      if Pos(Needle, Lines[I]) > 0 then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
end;

function HasActiveInstallOperation(): Boolean;
var
  DataDir, InstFile, BaseRoot, OpFile: string;
  Lines: TArrayOfString;
begin
  Result := False;
  DataDir := GetEffectiveDataDir();
  InstFile := DataDir + '\installation-path.txt';
  if FileExists(InstFile) and LoadStringsFromFile(InstFile, Lines) and (GetArrayLength(Lines) > 0) then
    BaseRoot := Trim(Lines[0])
  else
    BaseRoot := DataDir + '\Laboratory';

  OpFile := RemoveBackslashUnlessRoot(BaseRoot) + '\operation.json';
  if FileContainsText(OpFile, '"Em curso"') then
    Result := True;
end;

function HasActiveWorkerLock(): Boolean;
var
  DataDir, LockPath: string;
begin
  DataDir := GetEffectiveDataDir();
  LockPath := DataDir + '\worker.lock';
  Result := FileExists(LockPath);
end;

function InitializeSetup(): Boolean;
var
  ParamDir: string;
begin
  Result := True;
  ParamDir := ExpandConstant('{param:DIR|}');
  if (ParamDir <> '') and IsV1ProtectedPath(ParamDir) then
  begin
    if not WizardSilent then
      MsgBox('A pasta C:\CS2Manager pertence à instalação V1 e não pode ser modificada pela V2.', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  if HasActiveInstallOperation() then
  begin
    if not WizardSilent then
      MsgBox('Existe uma instalação ou atualização da base CS2 em curso neste momento. Conclua ou cancele essa operação antes de atualizar ou instalar.', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  if HasActiveWorkerLock() then
  begin
    if not WizardSilent then
      MsgBox('O Worker autónomo do CS2 Servers V2 encontra-se ativo. Pare primeiro o Worker nas Configurações -> Autonomia (preservando os seus servidores, se desejar) antes de atualizar os executáveis.', mbError, MB_OK);
    Result := False;
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = wpSelectDir then
  begin
    if IsV1ProtectedPath(WizardDirValue) then
    begin
      MsgBox('A pasta C:\CS2Manager pertence à instalação V1 em produção e nunca deve ser sobrescrita pela V2. Escolha outro diretório.', mbError, MB_OK);
      Result := False;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
begin
  Result := '';
  if IsV1ProtectedPath(WizardDirValue) then
    Result := 'Destino recusado: C:\CS2Manager é reservado à instalação V1.'
  else if HasActiveInstallOperation() then
    Result := 'Existe uma operação do SteamCMD/Base CS2 em curso.';
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  if CheckForMutexes('Local\CS2ServersV2_AppRunning') then
  begin
    if not UninstallSilent then
      MsgBox('O CS2 Servers V2 encontra-se aberto. Feche primeiro o gestor (e pare ou desacopla os servidores ativos) antes de desinstalar.', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  if HasActiveInstallOperation() then
  begin
    if not UninstallSilent then
      MsgBox('Existe uma operação da base CS2/SteamCMD em curso. Cancele ou conclua essa operação antes de desinstalar.', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  if HasActiveWorkerLock() then
  begin
    if not UninstallSilent then
      MsgBox('O Worker autónomo do CS2 Servers V2 encontra-se ativo. Pare primeiro o Worker antes de desinstalar.', mbError, MB_OK);
    Result := False;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'CS2ServersV2_Worker_Autostart');
    if not UninstallSilent then
    begin
    DataDir := GetEffectiveDataDir();
    if DirExists(DataDir) and (not IsV1ProtectedPath(DataDir)) then
    begin
      if MsgBox(
        'Apenas os ficheiros da aplicação foram removidos.' + #13#10 + #13#10 +
        'Os seus dados foram preservados em:' + #13#10 +
        DataDir + #13#10 +
        '(Perfis, credenciais DPAPI, backups, automatizações, mapas, plugins e base CS2).' + #13#10 + #13#10 +
        'Deseja eliminar também essa pasta de dados? (A V1 em C:\CS2Manager nunca é afetada.)',
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        if MsgBox(
          'Confirmação final e irreversível: eliminar permanentemente ' + DataDir + '?',
          mbCriticalError, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        begin
          DelTree(DataDir, True, True, True);
        end;
      end;
    end;
    end;
  end;
end;
