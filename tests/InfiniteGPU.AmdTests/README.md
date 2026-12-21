# Contrôle local DirectML

Ce programme Windows x64 n’a besoin d’aucun compte ni modèle externe. Il n’ouvre aucun port, ne contient aucun client réseau et désactive la télémétrie ONNX Runtime. Les valeurs d’entrée et les deux matrices du bloc de calcul sont générées localement. Les fiches de [TinyStories-1M](https://huggingface.co/roneneldan/TinyStories-1M) et de [sa conversion ONNX](https://huggingface.co/onnx-community/TinyStories-1M-ONNX) ne précisant pas de licence de redistribution, le kit n’embarque pas ces poids.

## Vérification

1. Lancer `InfiniteGPU.AmdTests.exe` pour exiger un GPU AMD. L’option `--any-gpu` accepte aussi d’autres GPU physiques pour reproduire le test.
2. Le programme sélectionne un adaptateur validé en exécutant la sonde matricielle de l’application. Il refuse les adaptateurs logiciels et toute substitution d’un GPU Intel à un GPU AMD dans le mode normal.
3. Deux profils indépendants vérifient le placement d’une multiplication matricielle puis d’un bloc de réseau à deux projections avec activation ReLU et connexion résiduelle. Les sessions GPU interdisent le repli sur le processeur. Le test exige au moins un événement DirectML et aucun événement de calcul CPU dans chaque profil. Le pilote peut réunir plusieurs opérateurs en un événement.
4. Après deux échauffements par appareil, neuf passages chronométrés sans profileur mesurent la latence locale, copie des sorties comprise. Chaque passage contrôle 196 608 valeurs par rapport au CPU à 0,0001 près en valeur absolue. La médiane et le 95ᵉ percentile concernent le seul bloc de calcul. Ces chiffres ne prédisent ni la latence d’un modèle de langage entier ni celle d’un échange entre machines.

Le programme écrit `Resultat-AMD-ONNX.json` à côté de l’exécutable ou dans le dossier existant fourni par `--output-dir`. Ce rapport contient le nom commercial de l’adaptateur et les résultats du calcul, sans chemin local, nom de compte, adresse réseau ou identifiant de l’appareil. Les traces de profilage brutes sont temporaires. Un code de sortie 0 indique une vérification réussie, 1 un échec matériel ou numérique, 2 des arguments invalides, 3 une erreur d’écriture.

## Reproduire la publication

Depuis le dépôt, avec PowerShell et le SDK .NET 10 ou ultérieur, choisir un dossier neuf hors du dépôt.

```powershell
$project = 'tests/InfiniteGPU.AmdTests'
$destination = Join-Path $env:LOCALAPPDATA ("InfiniteGPU/AmdDiagnostics/" + [Guid]::NewGuid().ToString('N'))
dotnet publish $project -c Release -m:1 -o $destination
if ($LASTEXITCODE -eq 0) { & "$project/Write-Notices.ps1" -Directory $destination }
```

Conserver le fichier `LICENCES.txt` avec l’exécutable. Le mode de publication local ne signe pas le fichier.
