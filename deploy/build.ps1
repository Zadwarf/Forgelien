<#
.SYNOPSIS
  Construit le paquet d'installation client de SageConnector (à lancer sur VOTRE poste, pas chez le client).

.DESCRIPTION
  1. Vérifie que la vraie clé publique de licence est compilée (sinon le connecteur refuserait de démarrer chez le client).
  2. Publie SageConnector.exe et SageConnectorAdmin.exe en « autonome » (runtime .NET inclus, rien à installer chez le client),
     en 32 bits comme les Objets métiers Sage.
  3. Ajoute les scripts d'installation et produit deploy\out\SageConnector-<version>.zip.
  4. Si Inno Setup 6 est installé, produit aussi deploy\out\SageConnector-Setup-<version>.exe.

  Ne contient jamais : l'outil de licences (LicenseTool), la clé privée, ni aucun Config.json réel.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File deploy\build.ps1 -Version 1.0.0
#>
param(
    [string]$Version = "1.0.0",
    [ValidateSet("x86", "x64")] [string]$Architecture = "x86"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $PSScriptRoot "out"
$stage = Join-Path $out "SageConnector-$Version"
$rid = "win-$Architecture"

# 1. Clé publique de licence
$pem = Get-Content (Join-Path $root "src\Connector.Host\license-public.pem") -Raw
if ($pem -notmatch "BEGIN PUBLIC KEY") {
    throw "src\Connector.Host\license-public.pem ne contient pas de clé publique : générez vos clés (LicenseTool keygen) et collez la clé publique (voir README, Licence)."
}
Write-Host "Clé publique de licence compilée : vérifiez que c'est bien VOTRE clé de production (pas une clé de test)."

# 2. Publication autonome
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null
$common = @("-c", "Release", "-r", $rid, "--self-contained", "true", "-p:PlatformTarget=$Architecture",
            "-p:Version=$Version", "-p:DebugType=none", "-o", $stage)
dotnet publish (Join-Path $root "src\Connector.Host\Connector.Host.csproj") @common
if ($LASTEXITCODE -ne 0) { throw "échec de la publication de SageConnector.exe" }
dotnet publish (Join-Path $root "src\SageConnector.Wpf\SageConnector.Wpf.csproj") @common
if ($LASTEXITCODE -ne 0) { throw "échec de la publication de SageConnectorAdmin.exe" }

# Objets100cLib.dll (assembly d'interopérabilité des Objets métiers) est nécessaire à l'exécution. Elle ne contient que
# la description des interfaces COM de Sage ; les Objets métiers eux-mêmes restent ceux du poste client Sage du client.
if (-not (Test-Path (Join-Path $stage "Objets100cLib.dll"))) { throw "Objets100cLib.dll absente du paquet (voir libs\sage\LISEZMOI.txt)." }
foreach ($f in "Config.json", "License.lic", "LicenseTool.exe", "LicenseTool.dll") {
    if (Test-Path (Join-Path $stage $f)) { Remove-Item (Join-Path $stage $f) -Force }
}

# 3. Scripts d'installation et notice
Copy-Item (Join-Path $PSScriptRoot "Install-SageConnector.ps1"), (Join-Path $PSScriptRoot "Uninstall-SageConnector.ps1"), (Join-Path $PSScriptRoot "INSTALLATION.md") $stage
Set-Content -Path (Join-Path $stage "Installer.cmd") -Encoding ASCII -Value @'
@echo off
rem Lance l'installation (droits administrateur demandés).
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File \"%~dp0Install-SageConnector.ps1\"'"
'@
Set-Content -Path (Join-Path $stage "VERSION.txt") -Value "SageConnector $Version ($rid), construit le $(Get-Date -Format 'dd/MM/yyyy HH:mm')"

$zip = Join-Path $out "SageConnector-$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip
Write-Host "Paquet : $zip"

# 4. Installeur .exe (facultatif)
$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($iscc) {
    & $iscc "/DAppVersion=$Version" "/DSourceDir=$stage" "/O$out" (Join-Path $PSScriptRoot "SageConnector.iss")
    if ($LASTEXITCODE -ne 0) { throw "échec de la compilation Inno Setup" }
} else {
    Write-Host "Inno Setup 6 non installé : seul le zip est produit (suffisant : Installer.cmd fait l'installation)."
}
