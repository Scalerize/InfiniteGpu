# ONNX distribué en local

Ce banc lance trois providers desktop et leurs workers Windows AppContainer sur un seul PC. Le calcul ONNX Runtime, les transferts HTTP signés, les baux SignalR et le règlement en base sont réels. Les capacités matérielles déclarées, les comptes et les soldes sont propres au test. L'API écoute sur la boucle locale et crée un catalogue SQL Server LocalDB unique, supprimé en sortie. Azurite reste en mémoire. Aucun accès à la plateforme ou à un moyen de paiement n'est requis.

## Vérifier le redémarrage du partage

Avec le SDK .NET 11, SQL Server LocalDB et le cache NuGet local déjà alimenté, lancer depuis la racine du dépôt

```powershell
dotnet restore tests/InfiniteGPU.OnnxClusterTests -m:1 --source "$HOME/.nuget/packages" -p:NuGetAudit=false
dotnet build tests/InfiniteGPU.OnnxClusterTests -c Release -m:1 --no-restore --disable-build-servers
dotnet run --project tests/InfiniteGPU.OnnxClusterTests -c Release --no-build -- --sharing-restart
```

Le [scénario de redémarrage](ProviderProcess.Restart.cs) lance cinq processus du fournisseur l’un après l’autre sur le même profil temporaire. Le premier enregistre les limites et ouvre le partage. Le deuxième se connecte avec un autre compte et doit rester en mode privé. Le troisième retrouve le partage du premier compte sans nouvel accord. Après une pause au quatrième lancement, le cinquième doit rester privé. Chaque arrêt doit fermer la connexion précédente en base.

Les demandes de session et les annonces SignalR passent par une API locale et deux identités synthétiques. Le test vérifie les préférences conservées, les droits et les limites réellement annoncées. Il ne lance ni interface, ni calcul, ni Azurite. Il ne mesure pas l’installation du MSI ou la reprise après mise à jour du système.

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

### Délégation pendant un programme PyTorch

Le [pont PyTorch](../../compute/InfiniteGPU.PythonBridge/README.md) laisse le contrôle du programme sur le poste émetteur. Le drapeau de test `--eager` désactive la compilation dans le processus isolé de recette pour vérifier les appels individuels du même module. Le banc attend cinq appels pour l’inférence, auxquels s’ajoutent neuf appels de retour en entraînement. Le nombre d’appels, les opérations et les résultats sont contrôlés après chaque transfert.

Le scénario `--regions` utilise le modèle de test à branchement dont l’empreinte est épinglée. Le demandeur l’ouvre dans un AppContainer et lance deux appels consécutifs sur les fournisseurs de test. Le résultat du premier détermine la branche du second. Les processus partagent un PC. La validation sur deux machines physiques reste distincte.

Fournir le chemin absolu vers le fichier vérifié `Capture/runtime.index` ou `Capture/runtime.zip` du desktop dans la variable d’environnement `INFINITEGPU_TEST_CAPTURE`. Les fichiers Hugging Face ne sont pas nécessaires pour ce scénario. Depuis la racine du dépôt avec Azurite installé comme indiqué plus haut, exécuter les trois variantes séparément.

```powershell
$project = 'tests/InfiniteGPU.OnnxClusterTests'
dotnet build $project -c Release -m:1 -p:TestPythonRegions=true
if ($LASTEXITCODE -ne 0) { throw 'Échec de compilation' }
$exe = Join-Path $project 'bin/Release/net11.0/InfiniteGPU.OnnxClusterTests.exe'
$options = @('--azurite', $azurite, '--fixtures', $env:INFINITEGPU_TEST_CAPTURE, '--regions')
& $exe @options
& $exe @options --personal
& $exe @options --mixed --overlap
& $exe @options --gradients
& $exe @options --personal --gradients
& $exe @options --mixed --gradients --overlap
& $exe @options --eager
& $exe @options --personal --eager
& $exe @options --mixed --eager
& $exe @options --eager --gradients
& $exe @options --personal --eager --gradients
& $exe @options --mixed --eager --gradients
& $exe @options --wide
& $exe @options --personal --wide
& $exe @options --mixed --wide
```

Le scénario `--wide` isole le transport du graphe C# sans ouvrir l’interpréteur. Il produit 129 sorties dans l’ordre inverse des opérations. Le serveur attribue 128 sorties au premier bail, puis la dernière au second. Une valeur intermédiaire doit revenir au demandeur tout en servant d’entrée au second calcul. Le test exige cinq envois physiques au total et contrôle que la passe arrière dispose d’une autorisation distincte. La session consomme exactement trois appels et 130 opérations, puis libère toute réserve restante.

Le scénario `--gradients` vérifie les dérivées du premier ordre par rapport à l’entrée et aux poids partagés. Il ne modifie aucun poids et ne lance pas d’optimiseur.

Le scénario `--training` lance deux époques depuis le client desktop avec un interpréteur isolé par époque. Le demandeur délègue quatre régions de propagation avant et deux de propagation arrière. Il applique chaque mise à jour SGD en C# sur sa copie privée des poids. Le banc compare les sorties, la perte, les deux gradients et le point de contrôle final au calcul analytique. Il rouvre ensuite le point de contrôle avec le modèle d’origine et vérifie que le jeu de données reste à fournir.

Utiliser l’arborescence du MSI avec `runtime.index`, `runtime.sha256` et `Runtime/` ou le paquet de test avec `runtime.zip` et `runtime.sha256`. Renseigner `INFINITEGPU_TEST_CAPTURE` avec le chemin absolu de l’index ou de l’archive vérifiés. Conserver un répertoire de sortie par format. Les options `--personal` et `--mixed` s’utilisent séparément. Par défaut, le banc choisit le réseau de test local.

```powershell
$capture = Split-Path -Parent $env:INFINITEGPU_TEST_CAPTURE
dotnet build $project -c Release -m:1 "-p:TestInputCapture=$capture" -p:TestPythonRegions=true
if ($LASTEXITCODE -ne 0) { throw 'Échec de compilation' }
& $exe --azurite $azurite --fixtures $env:INFINITEGPU_TEST_CAPTURE --regions --training
if ($LASTEXITCODE -ne 0) { throw 'Échec du test d’entraînement délégué' }
```

Avec `--training --recover`, le banc sépare les deux époques. Il reprend le point de contrôle avec un nouveau devis et les exemples dans un ordre différent. Il perd la réponse HTTP de la première admission après reprise, vérifie le refus d’un changement de destination et compare la réserve avant et après rejeu. Il coupe la connexion SignalR du fournisseur juste après la prise en charge du bail. Le balayage des baux a lieu toutes les deux secondes dans cet hôte de test. Un autre fournisseur reçoit le même calcul avec un nouveau bail. Le banc renvoie le résultat à l’identique et vérifie chaque reçu, le solde et l’absence de double débit. La coupure intervient avant la lecture des tenseurs par le premier fournisseur.

Le scénario `--regions --reuse` envoie deux multiplications de matrices à un unique fournisseur. Il contrôle les octets reçus de chaque côté, le réemploi de la session native et la libération ciblée du processus isolé à la clôture du devis. Les options `--personal` et `--mixed` utilisent un seul PC du demandeur. Le scénario de reprise vérifie séparément le passage à un fournisseur externe en Mixed.

Avec `--regions --reuse-output`, la sortie de la première multiplication sert d’entrée à la seconde. Le fournisseur doit faire valider son nouveau bail avant de relire ses données en mémoire. Le test vérifie les valeurs 6 puis 18, trois envois du demandeur au total et le maintien du plafond initial de transferts.

Ajouter `--switch-provider` pour arrêter le premier fournisseur entre les deux calculs. Le suivant récupère le fichier produit via sa propre autorisation de lecture. En mode Mixed, le premier calcul utilise le PC du demandeur et le second donne lieu à un débit externe.

En mode `--mixed --overlap`, le demandeur lance aussi une négation FP32 avec son propre devis pendant la première région du modèle à branchement. Le banc retient temporairement les deux réponses aux messages de progression et vérifie en base que les deux baux sont simultanément en cours, l’un chez le demandeur et l’autre sur le réseau. Les deux calculs suivent ensuite le circuit ordinaire et leurs sorties sont vérifiées séparément. Retirer `--overlap` permet d’observer le choix libre du fournisseur pour le seul modèle à branchement.

### Inférence et entraînement ONNX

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

## Vérifier l’inférence et l’entraînement par entrées, couches et tenseurs

Utiliser l’environnement Python du [pont de capture](../../tools/model_bridge/README.md) et un dossier neuf. Les miniatures utilisent les mêmes poids et les mêmes entrées. Le script produit localement les résultats PyTorch pour quatre mises à jour successives.

```powershell
$sgd = Join-Path $PWD 'artifacts/comparaison-neuve'
& $python -I -B tools/model_bridge/tests/paired_fixtures.py $sgd
dotnet run -c Release --project tests/InfiniteGPU.TrainingTests -- --protocol-checks
dotnet run -c Release --project tests/InfiniteGPU.TrainingTests -- --sgd $sgd
dotnet run -c Release --project tests/InfiniteGPU.TrainingTests -- --sgd-plan $sgd
$measure = Join-Path $project 'Measure-Matrix.ps1'
foreach ($mode in 'personal','mixed','network') {
    foreach ($case in 'sgd-onnx','sgd-transformers','infer-onnx','infer-portable','infer-simple',
        'strategies-onnx','strategies-portable','adaptive-onnx','adaptive-portable',
        'queued-onnx','queued-portable','collectives','shared-inputs','sgd-shared','sgd-shared-scalar') {
        & $measure -Mode $mode -Case $case -Fixtures $sgd -Azurite $azurite -Reports artifacts/distribution
    }
}
```

Les tests locaux vérifient les versions du protocole, l’accumulation pondérée des gradients et les lots partiels. Ils contrôlent aussi le refus d’un argument commun trop volumineux avant le transfert. Le test `--sgd-plan` change les coupes, rejoue une mise à jour après perte de son accusé de réception et recharge le résultat dans un nouveau processus.

Chaque essai en grappe lance ensuite trois applications desktop locales. Pour chaque mode, les captures SGD suivent les mêmes deux tours par entrées, par bandes de tenseur puis par couches. Le demandeur vérifie les transferts, les baux, les pertes, les poids intermédiaires et le troisième pas obtenu en rechargeant le checkpoint final. La tolérance absolue par poids vaut `2e-5`.

Les variantes directes de l’exécutable sont `--sgd`, `--sgd --onnx-source`, `--inference-matrix` et `--inference-matrix --simple`. Ajouter `--personal` ou `--mixed` après les arguments communs pour changer de mode.

Les variantes `sgd-micro-onnx`, `sgd-micro-transformers`, `sgd-micro-shared` et `sgd-micro-shared-scalar` ajoutent `--micro`. Les PC répartissent quatre exemples en groupes de 1, 1 et 2, puis calculent une moyenne pondérée des pertes et des gradients. Le dernier PC applique une seule mise à jour. Le banc teste le graphe entier par groupe, deux branches tensorielles et trois étapes par couches. L’ordre varie selon la miniature et la destination pour répartir le coût du démarrage à froid. Il rejoue un dépôt de gradient et deux dépôts de checkpoint, puis vérifie le reçu, le nombre de pas et les débits.

Le demandeur vérifie aussi la topologie de chaque tour. Les trois contributions rejoignent un unique optimiseur. La compilation suivante dépend du checkpoint précédent et la route `GET /api/tasks/{id}/results` livre uniquement le checkpoint final. Le scénario SQL `dotnet run -c Release --project tests/InfiniteGPU.DispatchTests -- --sgd-plan` contrôle également une interruption du PC responsable de la mise à jour, les baux périmés et les droits d’accès.

Les variantes `sgd-frozen-text`, `sgd-frozen-peft`, `sgd-frozen-half`, `sgd-frozen-bfloat`, `sgd-frozen-explicit` et `sgd-frozen-scalar` utilisent les miniatures locales produites par `tools/model_bridge/tests/frozen_fixtures.py`. Chaque processus relit les plages de poids figés dont il a besoin via le dépôt simulé. Le compteur `rangeBytes` mesure les lectures partielles de ces fichiers, y compris les en-têtes. Pour chaque PC, `duplicateBytes` mesure les requêtes répétées pour exactement le même intervalle du même fichier durant les deux tours. Les lignes `Verified matching stages` indiquent le volume potentiellement réutilisable lorsque deux étapes distinctes ont la même empreinte sur le même PC. Le compteur `readBytes` mesure séparément les transferts depuis Azurite. Le checkpoint contient les paramètres entraînés. Une nouvelle instance isolée vérifie leur empreinte exacte au redémarrage, puis exporte les valeurs avec un gradient nul pour les comparer à PyTorch.

Pour ces tests, la ligne `PC` couvre le processus desktop et son worker d’inférence. Le pic global `peakWorkingBytes` inclut aussi les workers d’entraînement, le demandeur, l’API et Azurite. Les deux compteurs échantillonnent la mémoire à des fréquences différentes. La première demande inclut le démarrage des workers.

```powershell
& $python -I -B tools/model_bridge/tests/frozen_fixtures.py $sgd
& $measure -Mode mixed -Case sgd-frozen-peft -Fixtures $sgd -Azurite $azurite -Reports artifacts/distribution
```

L’inférence lit soit le fichier ONNX direct, soit le graphe BERT issu de la capture Transformers. Le banc vérifie que les deux modèles, les tableaux d’entrées et les références PyTorch sont identiques octet pour octet. Les quatre variantes BERT donnent 36 scénarios sur les trois modes et les trois découpages. Le cas supplémentaire `infer-simple` utilise une projection dont on recalcule les sorties directement. Dans le scénario par couches, après la première étape, le premier PC signale une mémoire disponible nulle pour obliger l’ordonnanceur à transférer les activations à un autre PC.

Les variantes `strategies-onnx` et `strategies-portable` associent deux micro-lots à une coupe tensorielle et à un plan en trois étapes. Elles testent aussi le choix automatique des étapes sous une limite de 48 Kio par étape pour ce modèle miniature. Deux demandes impossibles, à une et à cinq branches, doivent rester sans bail. Les tests de partitionnement comparent les résultats au calcul sur un seul PC et à la référence PyTorch.

Les variantes `adaptive-onnx` et `adaptive-portable` envoient la même inférence sans option de partitionnement. Les PC de test annoncent une RAM insuffisante pour la réservation directe. Le serveur fixe les limites de la compilation et le PC choisit le nombre de lots. Le banc vérifie que les entrées sont réellement réparties, puis réassemble les sorties NPY dans l’ordre des exemples.

Les variantes `queued-onnx` et `queued-portable` soumettent la requête avant la connexion des PC. Le banc vérifie que l’inférence attend bien une machine, puis connecte les PC et contrôle la nouvelle répartition automatique ainsi que les résultats.

La variante `collectives` exécute deux projections adjacentes sur des poids synthétiques. Le premier calcul répartit les sommes partielles entre les PC avant la projection suivante. Le second répartit les résultats sur un autre axe. Chaque PC reçoit uniquement les blocs dont il a besoin. Le banc compare les deux résultats avec l’exécution intégrale sur CPU, rejoue l’envoi d’un résultat intermédiaire et vérifie que le reçu et les débits du demandeur ne comptent chaque bail qu’une fois.

La variante `shared-inputs` divise quatre exemples en trois lots de tailles différentes, d’abord par couches puis par tenseurs. Deux entrées portent les exemples. Un scalaire, un contexte de forme [1,4], un vecteur de longueur quatre et une matrice carrée de côté quatre restent entiers. Un troisième calcul laisse le compilateur choisir la répartition sur 48 exemples. Le banc vérifie les noms des entrées découpées à chaque étape et compare les lignes réassemblées au calcul intégral.

Les variantes `sgd-shared` et `sgd-shared-scalar` conservent le scalaire, le contexte et le vecteur dans les trois modes d’entraînement. La première fournit des cibles et la seconde intègre la perte au graphe. Le premier calcul distribue quatre lignes sur trois PC, puis agrège les mises à jour selon le nombre de lignes traité par chacun. Les deux autres vérifient les coupes par tenseurs et par couches.

La commande `dotnet run -c Release --project tests/InfiniteGPU.ExecutionTests -- --batch-contracts` vérifie séparément les contrats de versions, les plafonds de calcul et de transfert et la priorité des réglages explicites.

Chaque journal contient les écarts numériques et le nombre de baux, d’applications utilisées et de transferts inter-PC. Le script échantillonne les processus de l’API, du demandeur, des applications desktop, d’Azurite et des workers. Les pics de mémoire privée et de mémoire résidente observés excluent SQL Server, qui peut servir d’autres tests. La somme des mémoires résidentes peut compter plusieurs fois les pages partagées.

Les valeurs `Peak declared bytes` sont celles des baux. Le compilateur y déclare la taille du graphe et, pour les poids lus sur disque, celle des tampons de sérialisation. Les workers y déclarent la mémoire de leur calcul. La réservation d’un processus Windows inclut aussi une marge pour le chargement du moteur, les bibliothèques et les allocations temporaires. Pour évaluer la RAM utilisée par l’ensemble du banc, consulter `peakWorkingBytes` et `peakPrivateBytes` en fin de journal. Un échantillonnage peut manquer des pics brefs.

## Vérifier que les PC de calcul fonctionnent sans Python

Le MSI complet peut contenir le convertisseur de l’expéditeur. Le scénario `-ComputeOnly` utilise une sortie de test distincte et exige l’absence de ce convertisseur ainsi que de l’interpréteur sur les trois applications de calcul. Préparer les miniatures et leurs références dans `$sgd` sur le poste expéditeur avec `generation_fixtures.py` et `frozen_fixtures.py`, puis exécuter les commandes suivantes depuis la racine du dépôt.

```powershell
$project = 'tests/InfiniteGPU.OnnxClusterTests'
$measure = Join-Path $project 'Measure-Matrix.ps1'
$reports = Join-Path $PWD 'artifacts/distribution-native'
dotnet build $project -c Release -m:1 -p:ComputeOnlyTest=true
if ($LASTEXITCODE -ne 0) { throw 'Échec de compilation du banc natif.' }
foreach ($mode in 'personal','mixed','network') {
    foreach ($case in 'generation-causal','sgd-frozen-peft') {
        & $measure -ComputeOnly -Mode $mode -Case $case -Fixtures $sgd -Azurite $azurite -Reports $reports
    }
}
```

Le banc isole le chemin de recherche des fournisseurs, vérifie les baux de compilation et d’exécution avant leur envoi par SignalR et examine les extensions des fichiers transférés aux workers. Il applique ces contrôles également quand le demandeur calcule sur ses propres PC. Des témoins négatifs simulent l’envoi de scripts et de paquets exécutables. Le script de mesure vérifie les processus descendants par échantillonnage, ce qui peut manquer un processus très bref. Le contrôle indépendant de l’absence du convertisseur s’effectue au démarrage de chaque fournisseur.

Après les calculs, le poste expéditeur peut vérifier les compteurs des journaux avec `summarize_matrix.py --compute-only --all-scopes`. Cette option exige les preuves de l’absence du paquet et rapproche les compteurs par rôle de ceux de SQL et de SignalR.

## Comparer les transferts et les temps par PC

Ces modèles et leurs résultats de référence sont générés en C# sans téléchargement. Ils répartissent sept lignes sur trois micro-lots, seuls ou associés à deux branches tensorielles ou à trois étapes par couches. Le paramètre `-Fixtures` accepte ici n’importe quel dossier existant.

```powershell
dotnet test tests/InfiniteGPU.PartitionTests -c Release --filter FullyQualifiedName~ArchitectureTests
foreach ($mode in 'personal','mixed','network') {
    foreach ($case in 'temporal','chamfer','volume','quantized','quantized-packed') {
        & $measure -Mode $mode -Case $case -Fixtures $PWD -Azurite $azurite -Reports artifacts/distribution
    }
}
```

- `temporal` calcule la moyenne et le pic d’un signal par convolution 1D en trois groupes, avec une correction par canal et par exemple.
- `chamfer` recherche les voisins dans deux nuages de points. Le graphe exploite un produit entre deux entrées variables. Le calcul de référence parcourt les couples de points et compare directement leurs coordonnées.
- `volume` applique une convolution 3D à une courte séquence conditionnée par exemple. Le masque spatiotemporel reste entier pour chaque lot. Le test vérifie les activations et les descripteurs de chaque image.
- `quantized` enchaîne une projection 4 bits, une activation `BiasGelu` avec biais commun et une projection dense. Le test compare les résultats à un calcul indépendant en C# et vérifie que le plan coupe la projection dense en deux branches lorsque le découpage tensoriel est demandé.
- `quantized-packed` augmente la largeur d’entrée pour que les poids 4 bits soient les plus volumineux. Le plan tensoriel doit alors diviser la table empaquetée en deux tranches disjointes. Le banc reconstitue la table octet par octet. L’option `--verify-kernels` du récapitulatif vérifie les capacités de quantification et de fusion sur chaque bail des deux variantes.

Les tests de partition vérifient aussi les plages de poids des deux convolutions quand le nombre de branches passe de trois à deux puis revient à trois. Les tests de grappe chargent les petits graphes complets et vérifient les données transmises entre les processus.

Chaque ligne `PC` indique le rang dans la grappe et le processus correspondant. Les colonnes `readBytes` et `writeBytes` comptent les contenus des réponses GET et des requêtes PUT réussies sur le stockage local, y compris les modèles. Le banc rapproche leur somme des totaux relevés à l’arrêt. Les en-têtes HTTP, SignalR et les transferts du demandeur sont exclus. Les durées `meanMs` et `maxMs` couvrent un bail d’exécution, de son acquisition à sa libération. Le bail de compilation figure séparément dans `compileMs`. La durée `wallMs` est commune aux PC d’une même requête et inclut le dépôt des entrées, la soumission et l’attente des résultats.

Les colonnes `gets` et `puts` indiquent le nombre de requêtes de stockage. `leaseMs` donne chaque durée d’exécution en millisecondes. `desktopCpuMs` et `desktopAlloc` donnent le temps processeur et une estimation des octets alloués par le code managé de l’application, hors processus ONNX Runtime. `peakBytes` échantillonne la mémoire résidente de l’application desktop et de son worker isolé toutes les 100 ms environ. `workerPeakBytes` couvre le worker seul.

Chaque PC est un processus distinct sur la même machine Windows. Le premier calcul inclut le démarrage à froid et les suivants peuvent réutiliser le cache. Pour équilibrer cette différence, l’ordre change selon le modèle et la cible. Pour un modèle donné, chacune des stratégies passe en premier sur l’une des trois cibles. Ces mesures permettent de comparer les plans locaux, sans prédire les performances de PC distants.

## Comparer les découpages de boucles

Le cas `recurrence` applique sept rotations à sept lignes. Il utilise un poids constant, une activation commune aux tours et le numéro absolu de chaque tour. Pour cinq requêtes, les cas `generation-causal` et `generation-seq2seq` calculent jusqu’à quatre jetons. Les cas `generation-image` et `generation-audio` en calculent jusqu’à sept à partir d’images ou de signaux audio. Le banc vérifie les identifiants entiers et les longueurs de chaque ligne avec ONNX Runtime, puis avec la référence PyTorch de `cases/batch5` si elle est présente. La colonne `torchRows` indique combien de lignes ont été comparées à cette référence. Le contrôle `--all-oracles` exige une référence pour chacune des cinq lignes.

Les trois stratégies divisent les entrées en trois micro-lots. `Inputs` exécute la boucle entière sur chaque lot. `Intervals2` et `Intervals3` répartissent ses tours en deux et trois intervalles. Le demandeur vérifie les empreintes des programmes, les dépendances des états, les reçus rejoués et les deux objets de stockage distincts pour l’initialisation et le corps de la boucle.

Sur le poste expéditeur, préparer les références dans un répertoire neuf avec le Python du pont de capture. Utiliser la compilation `ComputeOnlyTest` décrite plus haut pour les calculs. Les miniatures `sgd-frozen-*` ci-dessous ajoutent deux modules utilisateur avec des pertes différentes, une classification par jeton et un U-Net. Le banc les compare par entrées, couches et tenseurs.

```powershell
$reports = Join-Path $PWD 'artifacts/boucles-profils'
$sgd = Join-Path $PWD 'artifacts/boucles-exemples'
& $python -I -B tools/model_bridge/tests/generation_fixtures.py $sgd
& $python -I -B tools/model_bridge/tests/media_generation_fixtures.py (Join-Path $sgd 'generation-image')
& $python -I -B tools/model_bridge/tests/media_generation_fixtures.py (Join-Path $sgd 'generation-audio') --audio
& $python -I -B tools/model_bridge/tests/frozen_program_fixtures.py $sgd
foreach ($mode in 'personal','mixed','network') {
    foreach ($case in 'recurrence','recurrence-migration','generation-causal','generation-seq2seq',
        'generation-image','generation-audio',
        'sgd-frozen-module','sgd-frozen-module-mse','sgd-frozen-tokens','sgd-frozen-diffusers') {
        & $measure -ComputeOnly -Mode $mode -Case $case -Fixtures $sgd -Azurite $azurite -Reports $reports
    }
}
& $python -I -B (Join-Path $project 'summarize_matrix.py') $reports (Join-Path $reports 'csv') --compute-only --all-oracles --verify-kernels --all-scopes --expected-profiles 30
```

`recurrence-migration` utilise une seule série d’entrées. Le premier PC qui exécute la boucle déclare sa mémoire indisponible avant de valider son résultat. Un autre PC doit reprendre l’état de cette même série au deuxième intervalle. `seedMoves` compte les changements de PC après l’initialisation et `intervalMoves` ceux entre deux intervalles de la boucle.

Le script vérifie les compteurs d’exécution, les mesures par PC, les baux et les soumissions SignalR avant d’écrire trois fichiers CSV. Chaque ligne porte le SHA-256 du journal source.

- `profile-summary.csv` contient une ligne par requête. `avoidedUploadBytes` compare le volume logique des étapes au volume stocké une seule fois par programme. Les téléchargements propres à chaque PC restent dans les compteurs de transfert.
- `--verify-kernels` exige que le profil de chaque capture ou boucle soit préservé sur tous les baux de compilation et de calcul, puis à la relecture des sous-tâches. Les colonnes `kernelOperators`, `kernelTypes` et `profiledGrants` consignent les capacités contrôlées et le nombre de baux correspondants.
- `profile-pcs.csv` détaille chaque processus participant. `cachePeakBytes` additionne les longueurs des fichiers du cache modèle privé, fichiers en cours d’écriture inclus, toutes les 100 ms environ et conserve le maximum.
- `profile-peaks.csv` donne le pic échantillonné de l’arbre de processus local, hors serveur SQL. `NA` signale une grandeur non applicable ou non mesurée, notamment la VRAM et l’espace physique réellement alloué sur disque.

## Contrôles d’inférence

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

Le test `PlansNinetyGiBProjectionFromMetadataAlone` de `InfiniteGPU.PartitionTests` vérifie le plan automatique d'une matrice de 90 Gio et la couverture exacte de ses plages, sans télécharger les poids. Le test `FourBandsSplitBothSixGiBProductsWithoutDownloadingEitherWeight` exige quatre branches pour chacune de deux matrices de 6 Gio, vérifie les deux sommes de produits et refuse une largeur insuffisante. Les deux tests mesurent séparément l’initialisation des schémas partagés et la planification. Le débit et le temps de calcul de matrices aussi grandes restent à mesurer sur des machines physiques.

Les coupes automatiques concernent les projections `MatMul`, `Gemm`, `MatMulInteger`, les convolutions `Conv` et les tables `Gather` dont les dimensions et les poids sont connus. Les sommes de produits partiels peuvent modifier les arrondis. Une activation trop grande, une forme inconnue ou une opération indivisible peut empêcher l'exécution même si la somme des mémoires disponibles paraît suffisante.
