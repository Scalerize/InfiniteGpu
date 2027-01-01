# Publier InfiniteGPU pour Windows avec Velopack

Depuis la version 2.0.3.0, les binaires du compte Windows résident sous
`%LOCALAPPDATA%\InfiniteGPU.Windows`. Réserver ce dossier exclusivement à Velopack.
Les profils historiques `Scalerize.InfiniteGpu.Desktop` et `InfiniteGPU.Desktop`,
ainsi que `InfiniteGPU\Sharing` et `InfiniteGPU\OnnxCache`, restent dans leurs
répertoires existants sous `%LOCALAPPDATA%`. Le premier profil est prioritaire.

## Construire et vérifier

Utiliser PowerShell 7.4+, .NET 11, les outils WinUI x64 et Python 3.12 x64.
Le script installe vpk 1.2.161 localement et exige la clé CNG stable du compte de diffusion.
Le paramètre facultatif `-SignParams` fournit les paramètres Authenticode de signtool à vpk.
La signature du manifeste couvre le paquet complet utilisé pour les mises à jour.

```powershell
./update-version.ps1 -Check
./desktop/InfiniteGPU.Installer/Tests/Test-ProfileUpgrade.ps1
./desktop/InfiniteGPU.Installer/Tests/Test-ReleaseScripts.ps1
./desktop/InfiniteGPU.Desktop/build-installer.ps1
$version = ./update-version.ps1 -Check
$output = "desktop/InfiniteGPU.Installer/bin/Release/x64/$version"
./desktop/InfiniteGPU.Installer/ReleaseSigning.ps1 -Operation Verify -Directory $output
dotnet run --project tests/InfiniteGPU.ClientTests -c Release -- --signed-release $output 2.0.2.0
```

Publier sous `/releases/stable/` le Setup EXE versionné et le paquet complet
`.nupkg`, puis `windows.json.sig` et `windows.json` sans cache. Comparer les
empreintes des téléchargements publics avec les fichiers locaux. Réserver
`release.json` et `release.json.sig` au dernier MSI pour les anciens clients.
Déployer les liens publics et le frontend après vérification des téléchargements.

## Migration et recette

Sur un compte de test, attendre la fin des calculs et quitter le client MSI depuis
la zone de notification. Exécuter le Setup avec le compte courant. Vérifier la
session WebView2, l’identité de l’appareil, les limites de partage, la capture,
les workers et le cache. Tester les deux raccourcis, le démarrage avec `--tray`
et un lien `infinitegpu:`. Sur un PC partagé, migrer chaque compte avant de
retirer le MSI machine avec les droits administrateur. Contrôler ensuite le
démarrage à la connexion et les raccourcis pour chaque compte.

Tester une mise à jour avec un calcul actif puis après sa fin. Le client vérifie
le manifeste et le paquet avant la fermeture. La barre affiche le pourcentage
du téléchargement, puis une animation pendant la vérification. Cliquer sur
« Restart » pour afficher la progression indéterminée pendant la fermeture.
Après l’arrêt des services, `ApplyUpdatesAndRestart` ferme le processus.
Velopack remplace les fichiers et relance le client hors de la WebView. Vérifier aussi la désinstallation et la
réinstallation avec les mêmes profils.
