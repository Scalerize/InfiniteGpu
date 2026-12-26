# ONNX distribué en local

Ce banc lance trois providers desktop et leurs workers Windows AppContainer sur un seul PC. Le calcul ONNX Runtime, les transferts HTTP signés, les baux SignalR et le règlement en base sont réels. Les capacités matérielles déclarées, les comptes et les soldes sont propres au test. L'API écoute sur la boucle locale et crée un catalogue SQL Server LocalDB unique, supprimé en sortie. Azurite reste en mémoire. Aucun accès à la plateforme ou à un moyen de paiement n'est requis.

## Préparer une machine Windows

Prévoir le SDK .NET 11, SQL Server LocalDB avec l'instance `MSSQLLocalDB`, Node.js avec `--experimental-strip-types` et Azurite 3.35.0. Depuis la racine du dépôt, ces commandes PowerShell permettent de préparer les éléments manquants. Le script de fixtures télécharge les fichiers absents depuis les révisions Hugging Face épinglées, vérifie leur SHA-256 et exécute les tests de partitionnement.

```powershell
$fixtures = Join-Path $env:LOCALAPPDATA 'InfiniteGPU/PartitionTests'
$blob = Join-Path $PWD 'artifacts/api-test-azurite'
$azurite = Join-Path $blob 'node_modules/azurite/dist/src/blob/main.js'
if (!(Test-Path -LiteralPath $azurite)) {
    npm install --prefix $blob --no-save --no-audit --no-fund azurite@3.35.0
}
if (@('bert.onnx','tinystories.onnx','tokenizer.json').Where({ !(Test-Path (Join-Path $fixtures $_)) }).Count) {
    & ./tests/InfiniteGPU.PartitionTests/Test-HuggingFace.ps1 -Cache $fixtures
}
```

## Reproduire les scénarios

Le banc vérifie les empreintes des modèles locaux avant le démarrage des providers. Les quatre exécutions sont indépendantes. Les lancer successivement dans la même fenêtre PowerShell.

```powershell
$project = 'tests/InfiniteGPU.OnnxClusterTests'
$env:DOTNET_PROCESSOR_COUNT = '2'
$env:DOTNET_GCConserveMemory = '9'
dotnet build $project -c Release -m:1 --nologo
if ($LASTEXITCODE -ne 0) { throw 'Échec de compilation' }
$exe = Join-Path $project 'bin/Release/net11.0/InfiniteGPU.OnnxClusterTests.exe'
$common = @('--azurite', $azurite, '--fixtures', $fixtures, '--check-ui')
& $exe @common
& $exe @common --template-api
& $exe @common --tiny
& $exe @common --tiny --template-api
```

BERT est utilisé par défaut. `--tiny` sélectionne TinyStories et vérifie aussi le jeton suivant de « Once upon a ». `--check-ui` contrôle le réassemblage des tenseurs par les modules TypeScript de l'application.

Avec `--template-api`, le test crée une clé synthétique limitée aux templates, publie un template ONNX lié à cette clé et transmet les entrées NPY par URL signée. Il vérifie le devis, le rejeu idempotent, les sorties signées de `/v1/runs/{id}` et le même reçu côté API et desktop. Aucun secret ne passe par la ligne de commande.

Chaque scénario exige une compilation et douze sous-tâches d'inférence, réparties en quatre micro-lots de trois étapes. Il rapproche chaque alias de PC du bail de sa sous-tâche, puis compare les résultats à une exécution CPU complète. Pendant le premier téléchargement, le plafond est réservé sans débit. Le test vérifie l'exclusion de cette attente, le coût d'un seul élément, les gains des providers, les frais, les quatre soldes et l'absence de débit supplémentaire après lecture des résultats, avec une précision de 10⁻¹² USD. Les montants exacts dépendent de la mémoire mesurée et du barème chargé.

Les réponses HTTP 401 de l'appel anonyme et 403 de l'ancien provider font partie des contrôles d'accès. Une exécution réussie affiche `PASS ONNX desktop cluster` et renvoie un code de sortie nul.

Le délai de renouvellement des baux provient de `Execution:HeartbeatSeconds` dans la configuration desktop. Il détermine aussi le délai accordé à SignalR pour confirmer la progression. Le banc affiche les durées maximales côté serveur de ces appels et des soumissions, sans journaliser leur contenu. La réception du résultat final peut prendre jusqu'à deux minutes dans la limite globale de trois minutes.

## Subdivision automatique d'un opérateur

Ces scénarios utilisent les mêmes variables PowerShell et la même vérification des résultats.

```powershell
& $exe @common --projection
& $exe @common --projection --personal
& $exe @common --projection --template-api
& $exe @common --studio-mixed
& $exe @common --projection --queued
& $exe @common --pinned-minilm --template-api
```

Les cinq premiers scénarios soumettent un seul `MatMul` de 24 Mio sans réglage de partition. Le banc limite les capacités annoncées pour empêcher l'exécution en un bloc. Il vérifie deux fragments indépendants et une étape `Concat` sur les PC du périmètre choisi. Le scénario Studio combine un PC personnel et un PC du réseau. Les scénarios vérifient les tenseurs NPY, les écritures comptables et l'ordre des sorties.

L'option `--queued` attend que la requête soit en file avant de connecter les trois PC. Le test vérifie que le serveur convertit l'inférence directe en compilation quand les capacités deviennent connues. Cette option fonctionne aussi avec `--projection --personal`, `--projection --template-api` et `--studio-mixed`.

Le dernier scénario nécessite un accès au Hub public. Il abaisse le plafond d'import autonome du banc à 1 Mio pour exercer les plages HTTP sur les poids externes de MiniLM. Le compilateur transmet des descripteurs compacts aux PC. Chaque PC écrit les octets demandés directement dans le fichier ONNX en mémoire du fragment et vérifie sa longueur avant exécution isolée.

Le test `PlansNinetyGiBProjectionFromMetadataAlone` de `InfiniteGPU.PartitionTests` vérifie séparément le plan d'une matrice de 90 Gio et la couverture exacte de ses plages, sans télécharger les poids. Il mesure la planification. Le débit et le temps de calcul d'une matrice aussi grande restent à mesurer sur des machines physiques.

Les coupes automatiques concernent les projections `MatMul`, `Gemm`, `MatMulInteger`, les convolutions `Conv` et les tables `Gather` dont les dimensions et les poids sont connus. Les sommes de produits partiels peuvent modifier les arrondis. Une activation trop grande, une forme inconnue ou une opération indivisible peut empêcher l'exécution même si la somme des mémoires disponibles paraît suffisante.
