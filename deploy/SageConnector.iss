; Installeur .exe (Inno Setup 6), compilé par deploy\build.ps1 si Inno Setup est installé.
; Il dépose le paquet dans un dossier temporaire puis lance Install-SageConnector.ps1, qui fait tout le travail
; (fichiers, Config.json, licence, raccourci, tâche planifiée) : un seul chemin d'installation à maintenir.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #error SourceDir doit pointer vers le dossier publié (deploy\out\SageConnector-<version>)
#endif

[Setup]
AppId={{6A2E1C5B-3F4D-4B8E-9C1A-5D7E2F8B9A10}
AppName=SageConnector
AppVersion={#AppVersion}
AppPublisher=SageConnector
DefaultDirName=C:\SageConnector
DisableDirPage=no
CreateAppDir=no
Uninstallable=no
OutputBaseFilename=SageConnector-Setup-{#AppVersion}
PrivilegesRequired=admin
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{tmp}\SageConnector"; Flags: recursesubdirs ignoreversion deleteafterinstall

[Run]
Filename: "powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{tmp}\SageConnector\Install-SageConnector.ps1"" -InstallDir ""{code:InstallDir}"""; \
  StatusMsg: "Installation de SageConnector..."; Flags: waituntilterminated

[Code]
var DirPage: TInputDirWizardPage;

procedure InitializeWizard;
begin
  DirPage := CreateInputDirPage(wpWelcome, 'Dossier d''installation', 'Où installer SageConnector ?',
    'Le connecteur, sa configuration, sa licence et ses données seront placés dans ce dossier.', False, '');
  DirPage.Add('');
  DirPage.Values[0] := 'C:\SageConnector';
end;

function InstallDir(Param: String): String;
begin
  Result := DirPage.Values[0];
end;
