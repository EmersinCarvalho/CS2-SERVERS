#ifndef MyAppVersion
  #define MyAppVersion "2.2.15"
#endif
#ifndef AppNumericVersion
  #define AppNumericVersion "2.2.15.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\artifacts\CS2Servers-v2.2.15-win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\releases\v2.2.15"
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
DirExistsWarning=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
AppMutex=Local\CS2ServersV2_AppRunning
RedirectionGuard=no
CloseApplications=no
UninstallDisplayIcon={app}\CS2Servers.Desktop.exe
UninstallDisplayName=CS2 Servers V2
OutputBaseFilename=CS2Servers-v{#MyAppVersion}-win-x64-setup
OutputDir={#OutputDir}
SetupIconFile=..\src\CS2Servers.Desktop\Assets\CS2Servers.ico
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
Name: "{group}\CS2 Servers V2"; Filename: "{app}\CS2Servers.Desktop.exe"; IconFilename: "{app}\CS2Servers.Desktop.exe"
Name: "{group}\{cm:UninstallProgram,CS2 Servers V2}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\CS2 Servers V2"; Filename: "{app}\CS2Servers.Desktop.exe"; IconFilename: "{app}\CS2Servers.Desktop.exe"; Tasks: desktopicon

[UninstallDelete]
; Remove exclusivamente ficheiros residuais conhecidos criados pelo gestor/Updater dentro de {app}.
; Nunca apaga dados do utilizador nem pastas/ficheiros desconhecidos.
Type: files; Name: "{app}\current-version.json"
Type: files; Name: "{app}\current-version.json.tmp"
Type: files; Name: "{app}\.cs2servers-v2-install.json"
Type: files; Name: "{app}\*.tmp"
Type: filesandordirs; Name: "{app}\.updater"
Type: filesandordirs; Name: "{app}\logs"
Type: filesandordirs; Name: "{app}\staging"
Type: filesandordirs; Name: "{app}\Demo"

[Run]
Filename: "{app}\CS2Servers.Desktop.exe"; Description: "{cm:LaunchProgram,CS2 Servers V2}"; Flags: nowait postinstall skipifsilent shellexec

[Code]
const
  AutostartKeyPath = 'Software\Microsoft\Windows\CurrentVersion\Run';
  AutostartEntryName = 'CS2ServersV2_Worker_Autostart';

var
  RollbackSnapshotReady: Boolean;
  RollbackDir: string;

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

function IsFileWriteLocked(const FilePath: string): Boolean;
var
  FS: TFileStream;
begin
  Result := False;
  if not FileExists(FilePath) then Exit;
  try
    FS := TFileStream.Create(FilePath, fmOpenReadWrite);
    FS.Free;
    Result := False;
  except
    Result := True;
  end;
end;

function HasActiveInstallOperation(): Boolean;
var
  DataDir, InstFile, BaseRoot, OpFile, LockFile: string;
  Lines: TArrayOfString;
begin
  Result := False;
  DataDir := GetEffectiveDataDir();
  InstFile := DataDir + '\installation-path.txt';
  if FileExists(InstFile) and LoadStringsFromFile(InstFile, Lines) and (GetArrayLength(Lines) > 0) then
    BaseRoot := Trim(Lines[0])
  else
    BaseRoot := DataDir + '\Laboratory';

  BaseRoot := RemoveBackslashUnlessRoot(BaseRoot);
  OpFile := BaseRoot + '\operation.json';
  LockFile := BaseRoot + '\maintenance.lock';
  if FileContainsText(OpFile, 'Em curso') and IsFileWriteLocked(LockFile) then
    Result := True;
end;

function HasActiveWorkerLock(): Boolean;
var
  DataDir, LockPath: string;
begin
  DataDir := GetEffectiveDataDir();
  LockPath := DataDir + '\worker.lock';
  Result := IsFileWriteLocked(LockPath);
end;

function IsRecognizedV2EntryName(const EntryName: string): Boolean;
var
  L: string;
begin
  L := Lowercase(EntryName);
  Result :=
    (L = '.cs2servers-v2-install.json') or
    (L = 'current-version.json') or
    (L = 'current-version.json.tmp') or
    (L = 'cs2servers.desktop.exe') or
    (L = 'cs2servers.worker.exe') or
    (L = 'cs2servers.updater.exe') or
    (L = 'd3dcompiler_47_cor3.dll') or
    (L = 'penimc_cor3.dll') or
    (L = 'presentationnative_cor3.dll') or
    (L = 'vcruntime140_cor3.dll') or
    (L = 'wpfgfx_cor3.dll') or
    (L = 'demo') or
    (L = '.updater') or
    (L = 'logs') or
    (L = 'staging') or
    (L = 'unins000.exe') or
    (L = 'unins000.dat') or
    (L = 'unins000.msg') or
    (L = 'unins001.exe') or
    (L = 'unins001.dat') or
    (ExtractFileExt(L) = '.tmp');
end;

function IsLegacyMultiFileV2Directory(const CleanDir: string): Boolean;
var
  Base: string;
begin
  Base := AddBackslash(CleanDir);
  Result :=
    FileExists(Base + 'CS2Servers.Core.dll') or
    FileExists(Base + 'CS2Servers.Desktop.deps.json') or
    FileExists(Base + 'CS2Servers.Desktop.runtimeconfig.json');
end;

function IsRecognizedLegacyMultiFileV2Entry(const EntryName: string; const IsDir: Boolean): Boolean;
var
  L: string;
begin
  L := Lowercase(EntryName);
  if IsDir then
  begin
    Result :=
      (L = 'cs') or
      (L = 'de') or
      (L = 'es') or
      (L = 'fr') or
      (L = 'it') or
      (L = 'ja') or
      (L = 'ko') or
      (L = 'pl') or
      (L = 'pt-br') or
      (L = 'ru') or
      (L = 'tr') or
      (L = 'zh-hans') or
      (L = 'zh-hant') or
      (L = 'runtimes');
  end
  else
  begin
    Result :=
      (L = 'createdump.exe') or
      (L = 'cs2servers.desktop.deps.json') or
      (L = 'cs2servers.desktop.runtimeconfig.json') or
      (L = 'cs2servers.worker.deps.json') or
      (L = 'cs2servers.worker.runtimeconfig.json') or
      (L = 'cs2servers.updater.deps.json') or
      (L = 'cs2servers.updater.runtimeconfig.json') or
      (L = 'cs2servers.core.deps.json') or
      (L = 'cs2servers.contracts.deps.json') or
      (ExtractFileExt(L) = '.dll');
  end;
end;

procedure CleanupLegacyMultiFileEntries(const AppDir: string);
var
  CleanDir, FullPath: string;
  FindRec: TFindRec;
  Paths: TArrayOfString;
  IsDirs: array of Boolean;
  Count, I: Integer;
  IsDir: Boolean;
begin
  CleanDir := RemoveBackslashUnlessRoot(Trim(AppDir));
  if not IsLegacyMultiFileV2Directory(CleanDir) then Exit;

  Count := 0;
  SetArrayLength(Paths, 0);
  SetLength(IsDirs, 0);

  if FindFirst(AddBackslash(CleanDir) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          IsDir := (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0;
          if (not IsRecognizedV2EntryName(FindRec.Name)) and
             IsRecognizedLegacyMultiFileV2Entry(FindRec.Name, IsDir) then
          begin
            Count := Count + 1;
            SetArrayLength(Paths, Count);
            SetLength(IsDirs, Count);
            Paths[Count - 1] := AddBackslash(CleanDir) + FindRec.Name;
            IsDirs[Count - 1] := IsDir;
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;

  for I := 0 to Count - 1 do
  begin
    FullPath := Paths[I];
    if IsDirs[I] then
      DelTree(FullPath, True, True, True)
    else
      DeleteFile(FullPath);
  end;
end;

procedure ClassifyTargetDirectory(const DirPath: string; var DetectedMode, DetectedVersion, UnknownList: string);
var
  CleanDir, VDesk, VWork, VUpd: string;
  FindRec: TFindRec;
  EntryCount, UnknownCount, ExeCount: Integer;
  HasDesktop, HasWorker, HasUpdater, HasManifest, AllSameVer, IsLegacyMultiFile, IsDir: Boolean;
begin
  DetectedMode := 'empty';
  DetectedVersion := '';
  UnknownList := '';
  CleanDir := RemoveBackslashUnlessRoot(Trim(DirPath));

  if IsV1ProtectedPath(CleanDir) then
  begin
    DetectedMode := 'v1';
    Exit;
  end;

  if not DirExists(CleanDir) then
  begin
    DetectedMode := 'empty';
    Exit;
  end;

  IsLegacyMultiFile := IsLegacyMultiFileV2Directory(CleanDir);
  EntryCount := 0;
  UnknownCount := 0;
  if FindFirst(AddBackslash(CleanDir) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          EntryCount := EntryCount + 1;
          IsDir := (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0;
          if not (IsRecognizedV2EntryName(FindRec.Name) or
                  (IsLegacyMultiFile and IsRecognizedLegacyMultiFileV2Entry(FindRec.Name, IsDir))) then
          begin
            UnknownCount := UnknownCount + 1;
            if UnknownCount <= 10 then
            begin
              if UnknownList <> '' then UnknownList := UnknownList + ', ';
              UnknownList := UnknownList + FindRec.Name;
            end;
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;

  if EntryCount = 0 then
  begin
    DetectedMode := 'empty';
    Exit;
  end;

  if UnknownCount > 0 then
  begin
    if UnknownCount > 10 then
      UnknownList := UnknownList + ' (+' + IntToStr(UnknownCount - 10) + ' mais)';
    DetectedMode := 'unknown';
    Exit;
  end;

  HasManifest := FileContainsText(AddBackslash(CleanDir) + '.cs2servers-v2-install.json', 'CS2 Servers V2');
  HasDesktop := FileExists(AddBackslash(CleanDir) + 'CS2Servers.Desktop.exe');
  HasWorker := FileExists(AddBackslash(CleanDir) + 'CS2Servers.Worker.exe');
  HasUpdater := FileExists(AddBackslash(CleanDir) + 'CS2Servers.Updater.exe');

  ExeCount := 0;
  if HasDesktop then ExeCount := ExeCount + 1;
  if HasWorker then ExeCount := ExeCount + 1;
  if HasUpdater then ExeCount := ExeCount + 1;

  if ExeCount = 0 then
  begin
    DetectedMode := 'reinstall_residual';
    Exit;
  end;

  VDesk := '';
  VWork := '';
  VUpd := '';
  if HasDesktop then GetVersionNumbersString(AddBackslash(CleanDir) + 'CS2Servers.Desktop.exe', VDesk);
  if HasWorker then GetVersionNumbersString(AddBackslash(CleanDir) + 'CS2Servers.Worker.exe', VWork);
  if HasUpdater then GetVersionNumbersString(AddBackslash(CleanDir) + 'CS2Servers.Updater.exe', VUpd);

  if HasDesktop then DetectedVersion := VDesk
  else if HasWorker then DetectedVersion := VWork
  else DetectedVersion := VUpd;

  if IsLegacyMultiFile and HasDesktop then
  begin
    DetectedMode := 'upgrade';
    Exit;
  end;

  if ExeCount < 3 then
  begin
    DetectedMode := 'repair_incomplete';
    Exit;
  end;

  AllSameVer := (VDesk <> '') and (VDesk = VWork) and (VDesk = VUpd);
  if (not AllSameVer) or ((not HasManifest) and (DetectedVersion = '')) then
  begin
    DetectedMode := 'repair_incomplete';
    Exit;
  end;

  if DetectedVersion = '{#AppNumericVersion}' then
    DetectedMode := 'repair'
  else
    DetectedMode := 'upgrade';
end;

procedure ReconcileAutostartRegistry(const AppDir: string; const RemoveOnly: Boolean);
var
  Names: TArrayOfString;
  I: Integer;
  Val, DataDir, WorkerExe, DesiredCmd, NameLower: string;
  HadAnyAutostart, ShouldEnable: Boolean;
begin
  DataDir := GetEffectiveDataDir();
  WorkerExe := AddBackslash(AppDir) + 'CS2Servers.Worker.exe';
  HadAnyAutostart := False;

  if RegGetValueNames(HKEY_CURRENT_USER, AutostartKeyPath, Names) then
  begin
    for I := 0 to GetArrayLength(Names) - 1 do
    begin
      NameLower := Lowercase(Names[I]);
      if Pos('cs2serversv2', NameLower) = 1 then
      begin
        if RegQueryStringValue(HKEY_CURRENT_USER, AutostartKeyPath, Names[I], Val) then
        begin
          if Pos('cs2servers.worker.exe', Lowercase(Val)) > 0 then
          begin
            HadAnyAutostart := True;
            if RemoveOnly or (Names[I] <> AutostartEntryName) then
              RegDeleteValue(HKEY_CURRENT_USER, AutostartKeyPath, Names[I]);
          end;
        end;
      end;
    end;
  end;

  if RemoveOnly then
  begin
    RegDeleteValue(HKEY_CURRENT_USER, AutostartKeyPath, AutostartEntryName);
    Exit;
  end;

  ShouldEnable := HadAnyAutostart or FileContainsText(DataDir + '\worker-settings.json', '"StartWithWindows": true');
  if ShouldEnable and FileExists(WorkerExe) then
  begin
    DesiredCmd := '"' + WorkerExe + '" --watchdog --data-dir "' + DataDir + '"';
    RegWriteStringValue(HKEY_CURRENT_USER, AutostartKeyPath, AutostartEntryName, DesiredCmd);
  end;
end;

procedure SnapshotExecutablesForRollback(const AppDir: string);
var
  Names: array[0..3] of string;
  I: Integer;
  Src, Dst: string;
begin
  RollbackSnapshotReady := False;
  RollbackDir := ExpandConstant('{tmp}\cs2v2-rollback');
  if DirExists(RollbackDir) then DelTree(RollbackDir, True, True, True);
  if not ForceDirectories(RollbackDir) then Exit;

  Names[0] := 'CS2Servers.Desktop.exe';
  Names[1] := 'CS2Servers.Worker.exe';
  Names[2] := 'CS2Servers.Updater.exe';
  Names[3] := '.cs2servers-v2-install.json';

  for I := 0 to 3 do
  begin
    Src := AddBackslash(AppDir) + Names[I];
    Dst := AddBackslash(RollbackDir) + Names[I];
    if FileExists(Src) then
    begin
      if CopyFile(Src, Dst, False) then
        RollbackSnapshotReady := True;
    end;
  end;
end;

procedure RestoreRollbackSnapshot(const AppDir: string);
var
  Names: array[0..3] of string;
  I: Integer;
  Src, Dst: string;
begin
  if not RollbackSnapshotReady then Exit;
  Names[0] := 'CS2Servers.Desktop.exe';
  Names[1] := 'CS2Servers.Worker.exe';
  Names[2] := 'CS2Servers.Updater.exe';
  Names[3] := '.cs2servers-v2-install.json';
  for I := 0 to 3 do
  begin
    Src := AddBackslash(RollbackDir) + Names[I];
    Dst := AddBackslash(AppDir) + Names[I];
    if FileExists(Src) then
      CopyFile(Src, Dst, False);
  end;
end;

procedure InitializeWizard();
var
  ParamDir, CurrentDirLower, TempDirLower, UserTempLower: string;
begin
  ParamDir := Trim(ExpandConstant('{param:DIR|}'));
  if ParamDir <> '' then Exit;

  CurrentDirLower := Lowercase(RemoveBackslashUnlessRoot(Trim(WizardForm.DirEdit.Text)));
  TempDirLower := Lowercase(RemoveBackslashUnlessRoot(Trim(GetEnv('TEMP'))));
  UserTempLower := Lowercase(RemoveBackslashUnlessRoot(ExpandConstant('{localappdata}\Temp')));

  if ((TempDirLower <> '') and (Pos(TempDirLower, CurrentDirLower) = 1)) or
     ((UserTempLower <> '') and (Pos(UserTempLower, CurrentDirLower) = 1)) or
     (Pos('\appdata\local\temp\', CurrentDirLower) > 0) then
  begin
    WizardForm.DirEdit.Text := ExpandConstant('{autopf}\CS2 Servers V2');
  end;
end;

function InitializeSetup(): Boolean;
var
  ParamDir, Mode, Ver, Unknowns: string;
begin
  Result := True;
  ParamDir := ExpandConstant('{param:DIR|}');
  if ParamDir <> '' then
  begin
    ClassifyTargetDirectory(ParamDir, Mode, Ver, Unknowns);
    if Mode = 'v1' then
    begin
      if not WizardSilent then
        MsgBox('A pasta C:\CS2Manager pertence à instalação V1 e não pode ser modificada pela V2.', mbError, MB_OK);
      Result := False;
      Exit;
    end;
    if Mode = 'unknown' then
    begin
      if not WizardSilent then
        MsgBox(
          'A pasta escolhida contém ficheiros desconhecidos e não pode ser usada sem proteção:' + #13#10 +
          Unknowns + #13#10 + #13#10 +
          'Escolha outra pasta. Nenhum ficheiro foi alterado.',
          mbError, MB_OK);
      Result := False;
      Exit;
    end;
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
var
  Mode, Ver, Unknowns, Msg: string;
begin
  Result := True;
  if CurPageID <> wpSelectDir then Exit;

  ClassifyTargetDirectory(WizardDirValue, Mode, Ver, Unknowns);
  if Mode = 'v1' then
  begin
    if not WizardSilent then
      MsgBox('A pasta C:\CS2Manager pertence à instalação V1 em produção e nunca deve ser sobrescrita pela V2. Escolha outro diretório.', mbError, MB_OK);
    Result := False;
  end
  else if Mode = 'unknown' then
  begin
    if not WizardSilent then
      MsgBox(
        'A pasta escolhida contém ficheiros desconhecidos que impedem a instalação/reinstalação segura:' + #13#10 +
        Unknowns + #13#10 + #13#10 +
        'Escolha outra pasta. Nenhum ficheiro existente será apagado.',
        mbError, MB_OK);
    Result := False;
  end
  else if Mode = 'upgrade' then
  begin
    if not WizardSilent then
    begin
      Msg := 'Foi detetada uma instalação válida do CS2 Servers V2 (' + Ver + ') nesta pasta.' + #13#10 +
             'Pretende atualizar para a versão {#MyAppVersion} preservando os seus dados em ' + GetEffectiveDataDir() + '?';
      Result := (MsgBox(Msg, mbConfirmation, MB_YESNO or MB_DEFBUTTON1) = IDYES);
    end;
  end
  else if Mode = 'repair' then
  begin
    if not WizardSilent then
    begin
      Msg := 'A versão {#MyAppVersion} do CS2 Servers V2 já está instalada nesta pasta.' + #13#10 +
             'Pretende reparar a instalação (repor Desktop, Worker, Updater e manifesto)?';
      Result := (MsgBox(Msg, mbConfirmation, MB_YESNO or MB_DEFBUTTON1) = IDYES);
    end;
  end
  else if Mode = 'repair_incomplete' then
  begin
    if not WizardSilent then
    begin
      Msg := 'Foi detetada uma instalação incompleta ou com versões incompatíveis do CS2 Servers V2 nesta pasta.' + #13#10 +
             'Pretende reparar agora para a versão {#MyAppVersion} preservando os dados do utilizador?';
      Result := (MsgBox(Msg, mbConfirmation, MB_YESNO or MB_DEFBUTTON1) = IDYES);
    end;
  end
  else if Mode = 'reinstall_residual' then
  begin
    if not WizardSilent then
    begin
      Msg := 'Restam apenas ficheiros reconhecidos do CS2 Servers V2 nesta pasta (resíduos pós-desinstalação).' + #13#10 +
             'Pretende reinstalar a versão {#MyAppVersion} nesta mesma pasta?';
      Result := (MsgBox(Msg, mbConfirmation, MB_YESNO or MB_DEFBUTTON1) = IDYES);
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  Mode, Ver, Unknowns: string;
begin
  Result := '';
  ClassifyTargetDirectory(WizardDirValue, Mode, Ver, Unknowns);
  if Mode = 'v1' then
    Result := 'Destino recusado: C:\CS2Manager é reservado à instalação V1.'
  else if Mode = 'unknown' then
    Result := 'Destino recusado: ficheiros desconhecidos encontrados (' + Unknowns + '). Escolha outra pasta.'
  else if HasActiveInstallOperation() then
    Result := 'Existe uma operação do SteamCMD/Base CS2 em curso.';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  AppDir, VDesk, VWork, VUpd: string;
  ParityOk: Boolean;
begin
  AppDir := ExpandConstant('{app}');
  if CurStep = ssInstall then
  begin
    SnapshotExecutablesForRollback(AppDir);
    if DirExists(AddBackslash(AppDir) + '.updater\staging') then
      DelTree(AddBackslash(AppDir) + '.updater\staging', True, True, True);
  end
  else if CurStep = ssPostInstall then
  begin
    VDesk := '';
    VWork := '';
    VUpd := '';
    if FileExists(AddBackslash(AppDir) + 'CS2Servers.Desktop.exe') then
      GetVersionNumbersString(AddBackslash(AppDir) + 'CS2Servers.Desktop.exe', VDesk);
    if FileExists(AddBackslash(AppDir) + 'CS2Servers.Worker.exe') then
      GetVersionNumbersString(AddBackslash(AppDir) + 'CS2Servers.Worker.exe', VWork);
    if FileExists(AddBackslash(AppDir) + 'CS2Servers.Updater.exe') then
      GetVersionNumbersString(AddBackslash(AppDir) + 'CS2Servers.Updater.exe', VUpd);

    ParityOk :=
      (VDesk = '{#AppNumericVersion}') and
      (VWork = '{#AppNumericVersion}') and
      (VUpd = '{#AppNumericVersion}') and
      FileExists(AddBackslash(AppDir) + '.cs2servers-v2-install.json');

    if not ParityOk then
    begin
      RestoreRollbackSnapshot(AppDir);
      if not WizardSilent then
        MsgBox(
          'Falha na verificação pós-instalação: Desktop, Worker e Updater não apresentaram paridade de versão ({#AppNumericVersion}). Os ficheiros anteriores foram restaurados.',
          mbCriticalError, MB_OK);
    end
    else
    begin
      CleanupLegacyMultiFileEntries(AppDir);
      ReconcileAutostartRegistry(AppDir, False);
    end;
  end;
end;

function InitializeUninstall(): Boolean;
var
  DataDir: string;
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
    Exit;
  end;

  if not UninstallSilent then
  begin
    DataDir := GetEffectiveDataDir();
    MsgBox(
      'Esta desinstalação remove apenas os executáveis, atalhos e resíduos internos da aplicação.' + #13#10 + #13#10 +
      'Serão preservados:' + #13#10 +
      '• Configurações e credenciais DPAPI (instances.json)' + #13#10 +
      '• Backups e pontos de recuperação' + #13#10 +
      '• Automatizações, rotações, mapas, plugins e base CS2' + #13#10 +
      'Local dos dados: ' + DataDir + #13#10 + #13#10 +
      'A instalação V1 em C:\CS2Manager nunca é afetada.',
      mbInformation, MB_OK);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    ReconcileAutostartRegistry(ExpandConstant('{app}'), True);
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
