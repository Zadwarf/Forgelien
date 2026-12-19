; Installeur .exe (Inno Setup 6), compilé par deploy\build.ps1 si Inno Setup est installé.
; Assistant : dossier, licence, compte Windows de la synchronisation, fréquence. Il copie les fichiers, crée le raccourci
; et un désinstalleur, puis lance Install-SageConnector.ps1 -FilesInstalled pour la configuration vierge, les droits du
; dossier et la tâche planifiée (créée désactivée). La suite se fait dans l'administration, onglet « Mise en service ».

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #error SourceDir doit pointer vers le dossier publié (deploy\out\SageConnector-<version>)
#endif

[Setup]
AppId={{6A2E1C5B-3F4D-4B8E-9C1A-5D7E2F8B9A10}
AppName=Forgelien
AppVersion={#AppVersion}
AppVerName=Forgelien {#AppVersion}
AppPublisher=Nain Dépendant
; Hors de Program Files : le connecteur écrit sa configuration et ses données dans son dossier.
DefaultDirName=C:\Forgelien
DisableDirPage=no
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
OutputBaseFilename=Forgelien-Setup-{#AppVersion}
PrivilegesRequired=admin
ArchitecturesAllowed=x86compatible
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName=Forgelien
UninstallDisplayIcon={app}\SageConnectorAdmin.exe
SetupLogging=yes
SetupIconFile=..\assets\brand\forgelien.ico
WizardImageFile=..\assets\brand\wizard-large.bmp
WizardSmallImageFile=..\assets\brand\wizard-small.bmp
VersionInfoProductName=Forgelien
VersionInfoCompany=Nain Dépendant

[Languages]
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"

[Tasks]
Name: "desktopicon"; Description: "Créer un raccourci de l'administration sur le Bureau"; Flags: unchecked

[Files]
; Une mise à jour remplace les programmes mais jamais la configuration, la licence ni les données.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "Installer.cmd,Config.json,License.lic,BackOffice.json"; \
  Flags: recursesubdirs ignoreversion
Source: "{#SourceDir}\BackOffice.json"; DestDir: "{app}"; Flags: onlyifdoesntexist

[Dirs]
Name: "{app}\data"

[Icons]
Name: "{autoprograms}\Forgelien - Administration"; Filename: "{app}\SageConnectorAdmin.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\Forgelien - Administration"; Filename: "{app}\SageConnectorAdmin.exe"; WorkingDir: "{app}"; Tasks: desktopicon
Name: "{autoprograms}\Forgelien - Guide d'utilisation"; Filename: "{app}\docs\Guide.html"

[Run]
Filename: "{app}\SageConnectorAdmin.exe"; WorkingDir: "{app}"; Description: "Ouvrir l'administration (Mise en service)"; \
  Flags: postinstall nowait skipifsilent runasoriginaluser

[UninstallRun]
Filename: "powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""Unregister-ScheduledTask -TaskName 'SageConnector' -Confirm:$false -ErrorAction SilentlyContinue"""; \
  Flags: runhidden waituntilterminated; RunOnceId: "RemoveTask"

[UninstallDelete]
; Les données (data), la configuration et la licence sont conservées : elles servent à une réinstallation.
Type: files; Name: "{app}\install.log"

[Code]
var
  LicensePage: TInputFileWizardPage;
  AccountPage: TInputQueryWizardPage;
  OptionsPage: TInputOptionWizardPage;
  FrequencyPage: TInputQueryWizardPage;

procedure InitializeWizard;
begin
  LicensePage := CreateInputFilePage(wpSelectDir,
    'Licence', 'Fichier de licence fourni avec votre abonnement',
    'Sélectionnez le fichier .lic. Vous pouvez aussi l''importer plus tard depuis l''administration (onglet « Mise en service »).');
  LicensePage.Add('Fichier de licence (facultatif) :', 'Licence Forgelien (*.lic)|*.lic|Tous les fichiers|*.*', '.lic');

  OptionsPage := CreateInputOptionPage(LicensePage.ID,
    'Synchronisation automatique', 'Faut-il préparer la tâche planifiée ?',
    'La synchronisation tourne en tâche planifiée Windows, même session fermée. Elle est créée désactivée : vous l''activerez '
    + 'depuis l''administration après un test réussi.', False, False);
  OptionsPage.Add('Créer la tâche planifiée de synchronisation (recommandé)');
  OptionsPage.Values[0] := True;

  AccountPage := CreateInputQueryPage(OptionsPage.ID,
    'Compte Windows de la synchronisation', 'Sous quel compte le connecteur tourne-t-il ?',
    'Ce compte doit pouvoir ouvrir la société Sage (partage réseau des fichiers .mae et .gcm) et la base SQL. '
    + 'Format : NOM ou DOMAINE\NOM. Le mot de passe n''est conservé que par Windows, dans la tâche planifiée.');
  AccountPage.Add('Compte Windows :', False);
  AccountPage.Add('Mot de passe :', True);
  AccountPage.Values[0] := GetEnv('USERDOMAIN') + '\' + GetUserNameString;

  FrequencyPage := CreateInputQueryPage(AccountPage.ID,
    'Fréquence', 'Toutes les combien de minutes synchroniser ?',
    'Un passage met à jour articles, stocks et prix, et importe les nouvelles commandes. 10 minutes conviennent à la plupart des boutiques.');
  FrequencyPage.Add('Intervalle en minutes (1 à 1440) :', False);
  FrequencyPage.Values[0] := '10';
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := ((PageID = AccountPage.ID) or (PageID = FrequencyPage.ID)) and not OptionsPage.Values[0];
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Minutes: Integer;
begin
  Result := True;
  if (CurPageID = LicensePage.ID) and (LicensePage.Values[0] <> '') and not FileExists(LicensePage.Values[0]) then
  begin
    MsgBox('Fichier de licence introuvable : ' + LicensePage.Values[0], mbError, MB_OK);
    Result := False;
  end;
  if (CurPageID = AccountPage.ID) and ((Trim(AccountPage.Values[0]) = '') or (AccountPage.Values[1] = '')) then
  begin
    MsgBox('Indiquez le compte Windows et son mot de passe (la tâche doit tourner même session fermée).', mbError, MB_OK);
    Result := False;
  end;
  if CurPageID = FrequencyPage.ID then
  begin
    Minutes := StrToIntDef(Trim(FrequencyPage.Values[0]), 0);
    if (Minutes < 1) or (Minutes > 1440) then
    begin
      MsgBox('L''intervalle doit être un nombre de minutes entre 1 et 1440.', mbError, MB_OK);
      Result := False;
    end;
  end;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo + NewLine + NewLine;
  if LicensePage.Values[0] <> '' then
    Result := Result + 'Licence :' + NewLine + Space + LicensePage.Values[0] + NewLine + NewLine
  else
    Result := Result + 'Licence :' + NewLine + Space + 'à importer plus tard' + NewLine + NewLine;
  if OptionsPage.Values[0] then
    Result := Result + 'Synchronisation automatique (créée désactivée) :' + NewLine
      + Space + 'compte ' + AccountPage.Values[0] + ', toutes les ' + Trim(FrequencyPage.Values[0]) + ' minutes' + NewLine
  else
    Result := Result + 'Synchronisation automatique : non créée' + NewLine;
  if MemoTasksInfo <> '' then Result := Result + NewLine + MemoTasksInfo;
end;

function Quote(S: String): String;
begin
  Result := '"' + S + '"';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Params, PasswordFile: String;
  Lines: TArrayOfString;
  Code: Integer;
begin
  if CurStep <> ssPostInstall then Exit;

  Params := '-NoProfile -ExecutionPolicy Bypass -File ' + Quote(ExpandConstant('{app}\Install-SageConnector.ps1'))
    + ' -InstallDir ' + Quote(ExpandConstant('{app}')) + ' -FilesInstalled';
  if LicensePage.Values[0] <> '' then
    Params := Params + ' -LicenseFile ' + Quote(LicensePage.Values[0]);

  if OptionsPage.Values[0] then
  begin
    // Le mot de passe passe par un fichier du dossier temporaire de l'installation (réservé à l'administrateur),
    // que le script efface dès sa lecture ; il n'apparaît jamais sur une ligne de commande.
    PasswordFile := ExpandConstant('{tmp}\task.pwd');
    SetArrayLength(Lines, 1);
    Lines[0] := AccountPage.Values[1];
    SaveStringsToUTF8File(PasswordFile, Lines, False);
    Params := Params + ' -TaskUser ' + Quote(Trim(AccountPage.Values[0]))
      + ' -IntervalMinutes ' + Trim(FrequencyPage.Values[0]) + ' -PasswordFile ' + Quote(PasswordFile);
  end
  else
    Params := Params + ' -NoTask';

  WizardForm.StatusLabel.Caption := 'Configuration de Forgelien et de la tâche planifiée...';
  // Sortie du script dans install.log (sans le mot de passe) pour le support.
  if not Exec(ExpandConstant('{cmd}'), '/C "powershell.exe ' + Params + ' > ' + Quote(ExpandConstant('{app}\install.log')) + ' 2>&1"',
              ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
    MsgBox('La configuration n''a pas pu se terminer (code ' + IntToStr(Code) + ').' + #13#10
      + 'Cause la plus fréquente : compte Windows ou mot de passe incorrect pour la tâche planifiée.' + #13#10#13#10
      + 'Les fichiers sont installés. Détail dans ' + ExpandConstant('{app}\install.log') + '. Relancez l''installeur pour recréer la tâche.',
      mbError, MB_OK);
  DeleteFile(PasswordFile);
end;
