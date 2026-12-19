# Installer SageConnector chez un client

## Prérequis sur le poste qui exécute le connecteur

- Windows 10/11 ou Windows Server 2016+. Rien à installer côté .NET : le runtime est inclus dans le paquet.
- **Poste client Sage 100c** de la même version que le serveur Sage (il fournit les Objets métiers).
- **Microsoft OLE DB Driver for SQL Server, version 18** (`MSOLEDBSQL`). La version 19 seule ne suffit pas :
  Sage cherche le pilote sous son nom de la version 18 (erreur 3706 sinon).
- Un **compte Windows** qui ouvre la société Sage (partage réseau des fichiers `.mae` / `.gcm`) et un **login SQL**
  en lecture sur la base de la société (`db_datareader`).
- Le **fichier de licence** du client (`License.lic`).

## Installation (5 minutes)

1. Décompresser `SageConnector-<version>.zip` dans un dossier temporaire.
2. Double-cliquer sur **`Installer.cmd`** (droits administrateur demandés).
   Options possibles en ligne de commande :
   `Install-SageConnector.ps1 -InstallDir C:\SageConnector -LicenseFile D:\CLIENT-001.lic -IntervalMinutes 10 -TaskUser PC\compte`
3. Le script installe dans `C:\SageConnector`, crée `Config.json`, ajoute **SageConnector - Administration** au menu Démarrer
   et crée la tâche planifiée **SageConnector** (désactivée).
4. Dans l'administration : renseigner les liaisons Sage et boutique, puis lancer le **Diagnostic** jusqu'à tout voir en vert.
5. **Simuler un passage** (rien n'est écrit), contrôler le journal.
6. Activer la tâche : `Enable-ScheduledTask -TaskName SageConnector`.

## Mise à jour

Relancer `Installer.cmd` avec le nouveau paquet : `Config.json`, `License.lic` et le dossier `data` (journal,
correspondances, file de réessai) sont conservés.

## Désinstallation

`C:\SageConnector\Uninstall-SageConnector.ps1` retire la tâche et le raccourci. `-RemoveFiles` supprime le programme en
gardant configuration, licence et données ; `-RemoveFiles -RemoveData` supprime tout.
