<#
.SYNOPSIS
  Désinstalle SageConnector : tâche planifiée et raccourci. Les fichiers ne sont supprimés qu'avec -RemoveFiles,
  et la configuration, la licence et les données (journal, correspondances) seulement avec -RemoveData.
#>
param(
    [string]$InstallDir = "C:\SageConnector",
    [switch]$RemoveFiles,
    [switch]$RemoveData
)

$ErrorActionPreference = "Stop"
if (Get-ScheduledTask -TaskName "SageConnector" -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName "SageConnector" -Confirm:$false
    Write-Host "Tâche planifiée supprimée."
}
$shortcut = Join-Path ([Environment]::GetFolderPath("CommonStartMenu")) "Programs\SageConnector - Administration.lnk"
if (Test-Path $shortcut) { Remove-Item $shortcut -Force }

if ($RemoveFiles -and (Test-Path $InstallDir)) {
    $keep = if ($RemoveData) { @() } else { @("Config.json", "License.lic", "License.lic.clock", "BackOffice.json", "data") }
    Get-ChildItem $InstallDir | Where-Object { $_.Name -notin $keep } | Remove-Item -Recurse -Force
    if ($RemoveData) { Remove-Item $InstallDir -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host "Fichiers supprimés$(if (-not $RemoveData) { ' (configuration, licence et données conservées)' })."
}
Write-Host "Désinstallation terminée."
