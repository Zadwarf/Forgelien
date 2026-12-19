# Installer Forgelien chez un client

## Prérequis sur le poste qui exécute le connecteur

- Windows 10/11 ou Windows Server 2016+. Rien à installer côté .NET : le runtime est inclus dans le paquet.
- **Poste client Sage 100c** de la même version que le serveur Sage (il fournit les Objets métiers).
- **Le plus simple : installer le connecteur sur le serveur Sage**, ou sur un poste où Sage 100c s'ouvre déjà. Ailleurs, les
  Objets métiers peuvent ne pas trouver le pilote SQL attendu (erreur 3706, voir le catalogue des erreurs du guide).
- Un **compte Windows** qui ouvre la société Sage (partage réseau des fichiers `.mae` / `.gcm`) et un **login SQL**
  en lecture sur la base de la société (`db_datareader`).
- Le **fichier de licence** du client (`License.lic`).

## Installation (5 minutes)

1. Lancer **`Forgelien-Setup-<version>.exe`** (droits administrateur demandés) et suivre l'assistant :
   dossier (`C:\Forgelien`), fichier de licence (facultatif), compte Windows de la synchronisation et son mot de passe,
   fréquence en minutes. La tâche planifiée **SageConnector** est créée désactivée.
2. À la fin, l'administration s'ouvre sur l'onglet **Mise en service** :
   1. **Licence** : importer le fichier `.lic` s'il n'a pas été donné à l'assistant ;
   2. **Société** : l'ajouter (nom et type de boutique), puis renseigner Sage (serveur SQL, base, fichiers `.mae`/`.gcm`
      avec « Parcourir », utilisateur Sage) et la boutique (adresse, clés d'API) ;
   3. **Enregistrer et tester** : connexions Sage et boutique, et contrôle de ce qui est présent ou manquant (client WEB,
      article PORT, articles publiés, droits de la clé d'API, statuts de commandes, moyens de paiement...) ;
   4. onglet **Suivi des flux** : **Simuler un passage** (rien n'est écrit), contrôler le journal ;
   5. **Synchronisation automatique** : **Activer**.

Sans l'installeur `.exe` (zip seul) : décompresser `SageConnector-<version>.zip` et double-cliquer sur **`Installer.cmd`**.
Options en ligne de commande :
`Install-SageConnector.ps1 -InstallDir C:\SageConnector -LicenseFile D:\CLIENT-001.lic -IntervalMinutes 10 -TaskUser PC\compte`

En cas d'échec de la création de la tâche (mot de passe erroné le plus souvent), le détail est dans
`C:\Forgelien\install.log` (dossier choisi dans l'assistant) ; relancer l'installeur.

## Mise à jour

Relancer l'installeur (ou `Installer.cmd`) avec la nouvelle version : `Config.json`, `License.lic` et le dossier `data`
(journal, correspondances, file de réessai) sont conservés.

## Désinstallation

Installé avec le `.exe` : **Paramètres > Applications > Forgelien > Désinstaller** (retire la tâche et le programme,
garde configuration, licence et données). Installé avec le zip :
`C:\SageConnector\Uninstall-SageConnector.ps1` retire la tâche et le raccourci. `-RemoveFiles` supprime le programme en
gardant configuration, licence et données ; `-RemoveFiles -RemoveData` supprime tout.
