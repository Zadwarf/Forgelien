<#
.SYNOPSIS
  Installe ou met à jour Forgelien chez le client. À lancer en administrateur depuis le dossier du paquet
  (double-clic sur Installer.cmd).

.DESCRIPTION
  - Copie les fichiers dans le dossier d'installation (défaut C:\Forgelien). Une mise à jour conserve Config.json,
    License.lic, BackOffice.json et le dossier data (bases, journal, file de réessai).
  - Crée Config.json à partir de Config.example.json s'il n'existe pas, et copie le fichier de licence s'il est fourni.
  - Crée la tâche planifiée « Forgelien » (un passage toutes les N minutes), sous le compte Windows choisi :
    ce compte doit pouvoir ouvrir la société Sage (partage réseau des fichiers .mae/.gcm) et la base SQL.
  - Ajoute « Forgelien - Administration » au menu Démarrer.

.EXAMPLE
  .\Install-Forgelien.ps1 -LicenseFile D:\CLIENT-001.lic -IntervalMinutes 10
#>
param(
    [string]$InstallDir = "C:\Forgelien",
    [string]$LicenseFile,
    [ValidateRange(1, 1440)] [int]$IntervalMinutes = 10,
    # Compte qui exécute la tâche planifiée (DOMAINE\nom ou PC\nom). Défaut : l'utilisateur courant.
    [string]$TaskUser = "$env:USERDOMAIN\$env:USERNAME",
    # Installe sans créer la tâche planifiée (elle peut être créée plus tard en relançant le script).
    [switch]$NoTask,
    # Utilisé par l'installeur .exe : les fichiers sont déjà en place dans InstallDir (pas de copie ni de raccourci).
    [switch]$FilesInstalled,
    # Utilisé par l'installeur .exe : fichier contenant le mot de passe du compte de la tâche, supprimé dès sa lecture.
    [string]$PasswordFile
)

$ErrorActionPreference = "Stop"
$source = if ($FilesInstalled) { $InstallDir } else { $PSScriptRoot }

# Mot de passe fourni par l'installeur : lu puis effacé immédiatement, jamais affiché ni journalisé.
$taskPassword = $null
if ($PasswordFile) {
    try { $taskPassword = [IO.File]::ReadAllText($PasswordFile).TrimEnd("`r", "`n") }
    finally { Remove-Item $PasswordFile -Force -ErrorAction SilentlyContinue }
}
$taskName = "Forgelien"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Lancez l'installation en administrateur (double-clic sur Installer.cmd)."
}
if (-not (Test-Path (Join-Path $source "Forgelien.exe"))) {
    throw "Forgelien.exe introuvable à côté de ce script : lancez-le depuis le dossier du paquet décompressé."
}

# Prérequis Sage : Objets métiers et pilote OLE DB utilisé par Sage 100c.
$om = Get-ChildItem "${env:ProgramFiles(x86)}\Common Files\Sage", "$env:ProgramFiles\Common Files\Sage" -Recurse -Filter "objets100c*.dll" -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $om) { Write-Warning "Objets métiers Sage 100c introuvables sur ce poste : installez le poste client Sage 100c avant de lancer le connecteur." }
if (-not (Test-Path "$env:windir\SysWOW64\msoledbsql.dll") -and -not (Test-Path "$env:windir\System32\msoledbsql.dll")) {
    Write-Warning "Pilote « Microsoft OLE DB Driver for SQL Server » (version 18, MSOLEDBSQL) absent : les Objets métiers ne pourront pas ouvrir la base (erreur 3706)."
}

# 1. Fichiers
$legacy = "SageConnector"   # nom du produit avant le renommage en Forgelien (versions 0.9.8 et antérieures)
$isUpdate = (Test-Path (Join-Path $InstallDir "Forgelien.exe")) -or (Test-Path (Join-Path $InstallDir "$legacy.exe"))
New-Item -ItemType Directory -Force $InstallDir | Out-Null

# Reprise d'une installation antérieure au renommage : anciens programmes, raccourci et tâche planifiée retirés
# (la tâche est recréée plus bas sous le nom « Forgelien »). Configuration, licence et données sont conservées.
foreach ($name in "$legacy.exe", "$legacy.dll", "$legacy.pdb", "$legacy.deps.json", "$legacy.runtimeconfig.json",
                  "${legacy}Admin.exe", "${legacy}Admin.dll", "${legacy}Admin.pdb", "${legacy}Admin.deps.json", "${legacy}Admin.runtimeconfig.json") {
    Remove-Item (Join-Path $InstallDir $name) -Force -ErrorAction SilentlyContinue
}
foreach ($name in "Install-$legacy.ps1", "Uninstall-$legacy.ps1") {
    Remove-Item (Join-Path $InstallDir $name) -Force -ErrorAction SilentlyContinue
}
$backOffice = Join-Path $InstallDir "BackOffice.json"
if (Test-Path $backOffice) {
    $text = [IO.File]::ReadAllText($backOffice)
    if ($text -match "$legacy\.exe") { [IO.File]::WriteAllText($backOffice, ($text -replace "$legacy\.exe", "Forgelien.exe")) }
}
Remove-Item (Join-Path ([Environment]::GetFolderPath("CommonStartMenu")) "Programs\$legacy - Administration.lnk") -Force -ErrorAction SilentlyContinue
if (Get-ScheduledTask -TaskName $legacy -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName $legacy -Confirm:$false
    Write-Host "Ancienne tâche planifiée « $legacy » retirée."
    if ($NoTask) { Write-Warning "Aucune tâche « Forgelien » n'est créée : relancez l'installation avec la synchronisation automatique pour la recréer." }
}
if (-not $FilesInstalled) {
    $keep = @("Config.json", "License.lic", "License.lic.clock", "BackOffice.json")
    Get-ChildItem $source -File | Where-Object {
        $_.Name -notin @("Install-Forgelien.ps1", "Installer.cmd") -and -not ($isUpdate -and $_.Name -in $keep -and (Test-Path (Join-Path $InstallDir $_.Name)))
    } | Copy-Item -Destination $InstallDir -Force
    Get-ChildItem $source -Directory | Copy-Item -Destination $InstallDir -Recurse -Force
    Copy-Item (Join-Path $source "Uninstall-Forgelien.ps1") $InstallDir -Force
}
New-Item -ItemType Directory -Force (Join-Path $InstallDir "data") | Out-Null

# Configuration vierge : la société et ses connexions se renseignent dans l'administration, onglet « Mise en service ».
$config = Join-Path $InstallDir "Config.json"
if (-not (Test-Path $config)) {
    [IO.File]::WriteAllText($config, "{`r`n  `"StoreDirectory`": `"data`",`r`n  `"License`": { `"Path`": `"License.lic`" },`r`n  `"Companies`": []`r`n}`r`n")
    Write-Host "Config.json créé : ajoutez la société dans l'administration, onglet « Mise en service »."
}
if ($LicenseFile) {
    if (-not (Test-Path $LicenseFile)) { throw "Fichier de licence introuvable : $LicenseFile" }
    Copy-Item $LicenseFile (Join-Path $InstallDir "License.lic") -Force
    Write-Host "Licence installée."
} elseif (-not (Test-Path (Join-Path $InstallDir "License.lic"))) {
    Write-Warning "Aucune licence : déposez License.lic dans $InstallDir (sans licence, aucun flux ne s'exécute)."
}

# Le compte de la tâche doit pouvoir écrire dans data (bases, verrous) et relire la configuration.
& icacls (Join-Path $InstallDir "data") /grant "${TaskUser}:(OI)(CI)M" /T /Q | Out-Null
& icacls $InstallDir /grant "${TaskUser}:(OI)(CI)RX" /Q | Out-Null

# 2. Raccourci d'administration (l'installeur .exe crée le sien)
if (-not $FilesInstalled) {
$shortcut = Join-Path ([Environment]::GetFolderPath("CommonStartMenu")) "Programs\Forgelien - Administration.lnk"
$shell = New-Object -ComObject WScript.Shell
$lnk = $shell.CreateShortcut($shortcut)
$lnk.TargetPath = Join-Path $InstallDir "ForgelienAdmin.exe"
$lnk.WorkingDirectory = $InstallDir
$lnk.Save()
}

# 3. Tâche planifiée
if (-not $NoTask) {
    if ($null -ne $taskPassword) {
        $cred = New-Object Management.Automation.PSCredential($TaskUser, (ConvertTo-SecureString $taskPassword -AsPlainText -Force))
        $taskPassword = $null
    } else {
        Write-Host "Mot de passe du compte $TaskUser (la tâche tourne même session fermée) :"
        $cred = Get-Credential -UserName $TaskUser -Message "Compte Windows qui exécute Forgelien (accès à Sage et à la base SQL)"
    }
    $action = New-ScheduledTaskAction -Execute (Join-Path $InstallDir "Forgelien.exe") -WorkingDirectory $InstallDir
    $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes $IntervalMinutes)
    # Un passage en cours n'est jamais doublé (le connecteur a aussi son propre verrou par société).
    $settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 1) -StartWhenAvailable
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings `
        -User $cred.UserName -Password $cred.GetNetworkCredential().Password -RunLevel Limited -Force | Out-Null
    Write-Host "Tâche planifiée « $taskName » : un passage toutes les $IntervalMinutes minutes, sous $($cred.UserName)."
    Write-Host "Elle est créée DÉSACTIVÉE : activez-la après un diagnostic et une simulation réussis."
    Disable-ScheduledTask -TaskName $taskName | Out-Null
}

Write-Host ""
Write-Host "Installation terminée dans $InstallDir$(if ($isUpdate) { ' (mise à jour : configuration, licence et données conservées)' })."
Write-Host "Ensuite :"
Write-Host "  1. Menu Démarrer > Forgelien - Administration, onglet « Mise en service » : licence, société, connexions, test."
Write-Host "  2. Onglet « Suivi des flux » : simuler un passage (rien n'est écrit), vérifier le journal."
Write-Host "  3. Onglet « Mise en service » : activer la synchronisation automatique."
