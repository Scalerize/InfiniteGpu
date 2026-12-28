# Mesures locales des régions

Les seules données du corpus sont produites en C# à partir de suites entières et de fractions binaires. Une empreinte SHA-256 identifie chaque graphe ONNX canonique, chaque tampon d’entrée, chaque sortie et chaque point de reprise. Le corpus ne télécharge aucun poids et ne crée aucune demande payante.

## Conditions de comparaison

Une machine et un pilote inchangés, un processus de test Release 64 bits, un appel actif, une unité de calcul CPU par session, mêmes formes, poids, budget et précision. Mesurer l’option automatique et chaque moteur admissible dans un ordre tournant. Garder la première exécution de la session à part, puis huit passages de chauffe et au moins 101 observations. Présenter les rangs p50, p95 et p99 par rang supérieur et les appels par seconde. Les comparaisons de durée reposent sur le temps écoulé sur l’hôte, copies et synchronisation comprises. Les durées de compilation, d’exécution et de calibration permettent d’expliquer le résultat.

Les budgets suivants s’appliquent avant d’exécuter le banc. Une variation au-delà du budget déclenche une investigation sur la même machine, avec trois répétitions, en isolant les autres travaux lourds. Les résultats d’un émulateur, du S22 et d’un PC restent séparés.

| Contrôle | Critère |
| --- | --- |
| Convolution à deux groupes, ReLU et MatMul FP32 du corpus | Valeurs exactes. Seuls des produits et sommes de petits entiers ou fractions binaires sont utilisés. |
| SGD FP32, perte, dérivées et état de reprise | Accord bit à bit avec la voie scalaire sur les données du corpus. Aucun changement de paramètre gelé. Une seule mise à jour par étape validée. |
| Opérations flottantes hors corpus exact | Erreur absolue + relative par rapport à une référence indépendante. FP32 1e-5 + 1e-5 × valeur absolue de la référence, FP16 1e-3 + 2e-3 × référence absolue, BF16 8e-3 + 1e-2 × référence absolue. Un contrat plus strict prévaut. |
| Entiers, booléens, vues et formes | Correspondance exacte. Pour une quantification avec échelle et arrondi définis, comparer les codes avant déquantification. |
| Cas non finis | Même classe et même signe pour les infinis, même position pour les NaN autorisés. Un résultat non fini invalide toujours une mise à jour SGD. |
| Choix automatique | Comparer au CPU et à la meilleure cible vérifiée, à cache équivalent. Marquer pour analyse si le p50 dépasse le meilleur de plus de 10 % et 0,25 ms, ou le p95 de plus de 20 % et 1 ms. |
| Noyau SGD SIMD | Conserver la voie scalaire pour les petites tailles. Exiger au moins 10 % de gain médian sur un lot de 1 048 576 paramètres, sans allocation supplémentaire par mise à jour. |
| Mémoire | Respecter le nombre de régions et les octets réservés au cache. Examiner tout dépassement de 10 % et 16 Kio d’allocations managées par appel à charge identique. Pour le test prolongé, examiner une hausse de mémoire privée dépassant à la fois 20 % et 64 Mio après chauffe et collecte. |
| Réseau et coût | Zéro octet réseau et zéro débit de compte pour ce banc local. Pour les sessions réparties, comparer octets et coût avec les preuves de la [matrice](README.md) et les plafonds du devis. |

## Périmètre des compteurs

Une compilation à froid est la première demande dans un cache vide. Elle peut utiliser un pilote déjà initialisé. Les paliers de découverte et la première exécution sont mesurés séparément. Les octets de tenseurs sont ceux des entrées et sorties de l’hôte, ils ne mesurent pas le trafic réseau ni les copies internes du pilote. Les temps de copie de calibration sont des mesures mémoire sur l’hôte.

Les allocations concernent le thread de l’appel. Les collectes, la mémoire privée et le maximum résident concernent le processus de test. Pour une carte à mémoire partagée, distinguer les compteurs dédiés et partagés. Une mesure absente est indiquée comme indisponible. Le temps CPU, la batterie et un TDP ne sont pas des compteurs d’énergie. La taille des paquets et celle des fichiers installés sont suivies séparément.

## Lancement du corpus

Depuis la racine, sur Windows x64 disposant d’un adaptateur DirectML qualifié à l’index 0, utiliser PowerShell 7.

```powershell
./tests/MultiPlatform/Measure-Regions.ps1 -DirectMLAdapter 0
```

Omettre `-DirectMLAdapter` pour contrôler la voie CPU seule. L’index est un paramètre du banc de tests. Le client choisit automatiquement les puces compatibles. Pour le passage prolongé, indiquer `-Passes 1001` ou davantage. Une nouvelle exécution peut reprendre les mêmes binaires avec `-NoBuild`. Si la compilation a été faite hors de l’arbre de travail, utiliser le même `-ArtifactsPath` pour les deux projets de tests.

Chaque résultat est écrit sous `output/multi-platform/measurements` dans un dossier neuf. Les fichiers ne contiennent ni données de compte, ni contenu de demande, ni identifiant de machine.

| Fichier | Vérification |
| --- | --- |
| `regions.json` | Deux convolutions groupées suivies d’une ReLU avec sorties avant et après activation, deux tailles de multiplication matricielle. Les graphes convolutifs de trois sources doivent produire le même programme. Les trois parcours chronométrés sont la voie CPU, chaque accélérateur demandé au banc et la planification automatique. |
| `training.json` et `trained.safetensors` | Six étapes FP32. Perte, dérivées par rapport à l’entrée et au poids comparées aux différences finies, biais gelé et empreinte de reprise à chaque étape. Les mesures d’exécution excluent les évaluations en différences finies. L’empreinte finale doit correspondre au fichier produit. |
| `sgd.json` | Mesures du noyau scalaire et de la voie SIMD sur sept tailles de lot. |
| `host.json` | Modèle du processeur, pilote vidéo et maximum observé des compteurs WDDM pour le seul processus du test. Le délai avant le corpus est mesuré depuis le lancement de la commande de test. |
| `SHA256SUMS` | Empreintes des rapports et de l’état final. |

## Preuves par signature

Les tests réutilisent les cas synthétiques de chaque adaptateur. Ils comparent le bloc C# avec la référence numérique du cas et, si demandé, rejouent les mêmes octets sur un moteur matériel strict. L’index DirectML est une option du banc. Le client choisit automatiquement ses appareils. Aucun réglage de la tâche n’est changé.

Depuis une session PowerShell 7 à la racine du dépôt, sur Windows x64, choisir un dossier neuf par exécution. Pour une mesure CPU seule, omettre la ligne qui choisit l’adaptateur. Le test du NPU exige un fournisseur déjà enregistré et un unique appareil physique correspondant. Indiquer son nom de fournisseur dans `INFINITEGPU_TEST_NPU_PROVIDER`.

```powershell
$run = Join-Path (Get-Location) ("output/multi-platform/proof-" + [guid]::NewGuid().ToString("N"))
$env:INFINITEGPU_SIGNATURE_PROOFS = Join-Path $run "suites"
$env:INFINITEGPU_TEST_DML_ADAPTER = "0"
try {
    dotnet test tests/InfiniteGPU.RuntimeTests -c Release --filter "FullyQualifiedName~OnnxRevisionTests|FullyQualifiedName~EarlyOperatorTests|FullyQualifiedName~ControlFlowTests|FullyQualifiedName~SignatureProofTests|FullyQualifiedName~BooleanConversionTests"
    if ($LASTEXITCODE) { throw "Échec des contrôles ONNX" }
    dotnet run --project tests/InfiniteGPU.PythonBridgeTests -c Release -- --contracts
    if ($LASTEXITCODE) { throw "Échec des contrôles ATen" }
    dotnet run --project tools/InfiniteGPU.OperatorInventory -c Release -- (Join-Path $run "catalogue") --evidence $env:INFINITEGPU_SIGNATURE_PROOFS
    if ($LASTEXITCODE) { throw "Preuves incomplètes ou incompatibles" }
} finally {
    $env:INFINITEGPU_SIGNATURE_PROOFS = $null
    $env:INFINITEGPU_TEST_DML_ADAPTER = $null
}
```

Dans `operator-evidence.csv`, les indices de cas sont propres à une signature et à sa suite. Le nombre d’exécutions peut donc dépasser le nombre de signatures. Les noms sont sensibles à la casse. `Reference` correspond à la sortie CPU. `Verified` exige le placement effectif sur la cible attendue et l’accord de toutes les sorties. Les entiers et booléens sont comparés octet par octet. Pour les nombres finis FP32, l’écart maximal est de `5e-5 + 1e-4 × abs(référence)`. Les infinis doivent avoir le même signe et les NaN occuper les mêmes positions. Le SHA-256 porte sur les sorties successives dans l’ordre des ports. Il peut différer pour deux résultats FP32 dans la tolérance. Une divergence numérique invalide le passage.

Une compilation refusée, un placement indéterminé ou une phase exclue ne valide jamais le matériel. L’absence de cas ne prouve rien sur le support possible. Les empreintes des correspondances sont vérifiées avant de réunir les fichiers. Utiliser un même instantané de sources, un même environnement et une même version des moteurs pour un relevé comparable. Le contrôle des anciens opérateurs ONNX utilise des références indépendantes. Pour `GlobalLpPool` et `LpNormalization` à la révision 22, ORT 1.24.4 n’expose aucun noyau CPU original. Seule la comparaison native FP32 est faite avec le schéma antérieur. L’adaptateur est toujours lié à la révision soumise.

## Qualification Windows ML dans le processus isolé

Sur Windows x64, exécuter `dotnet run -c Release --project tests/InfiniteGPU.IsolationTests -- --npu-policy` depuis la racine. Le test démarre le même exécutable d’inférence que le bureau. Il utilise un Job Windows et un AppContainer distincts à chaque changement de droits. Il ne faut pas placer le processus de test dans une enveloppe mémoire plus petite que celle du Job à vérifier.

La mesure du bureau décrit le matériel détecté. Avant la première offre et après un changement de périphérique, de budget ou de nombre de threads, le fournisseur contrôle la puce dans un processus isolé. Pour chaque précision détectée, deux entrées différentes doivent reproduire intégralement les 147 456 valeurs d’une multiplication 384 × 384. Le résultat doit aussi confirmer un placement NPU. Une validation quantifiée seule ne fournit aucun débit FP32.

Les workers démarrent sans capacité supplémentaire. Sur Windows 11 à partir de la build 26100, si aucune précision du NPU n’est utilisable dans ces conditions, le fournisseur teste un second processus d’inférence avec la seule capacité [packageQuery requise par Windows ML](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.ML/1.8.2109). Le lanceur et le processus vérifient chacun le jeton avant l’envoi du graphe. Seul un contrôle local réussi peut autoriser ce jeton pour les calculs suivants. Le catalogue sert à inscrire les moteurs certifiés déjà installés. Les tâches ne peuvent ni choisir les permissions, ni fournir un pilote, ni en provoquer le téléchargement.

Le contrôle s’arrête au bout de 30 secondes. Un refus est réexaminé à la prochaine offre après une minute, une réussite après quinze minutes au plus. Une perte de l’appareil, une réduction du budget ou une désactivation des accélérateurs retire l’offre NPU. L’absence de matériel vérifié produit une mention explicite dans le relevé. Les tests de permissions et de repli sur CPU ne constituent pas une mesure de NPU physique.

## Mise à jour SGD

Dans le répertoire de résultats, chaque fichier `sgd.json` contient les empreintes des poids, du gradient et du résultat, ainsi que l’ordre de grandeur des allocations et les trois percentiles. Le nombre de mises à jour successives par observation est précisé pour ne pas confondre temps par lot et temps par mise à jour. Pour comparer à la voie scalaire, les deux variantes reçoivent une copie des mêmes poids en dehors du chronométrage. La copie de préparation, le calcul du gradient, la validation de la structure du point de reprise et sa sauvegarde ne sont donc pas inclus dans ces durées.

```powershell
$previous = $env:INFINITEGPU_SGD_METRICS
$env:INFINITEGPU_SGD_METRICS = Join-Path (Get-Location) 'output/multi-platform/measurements/kernel-local'
try {
    dotnet test tests/InfiniteGPU.RuntimeTests -c Release --filter 'FullyQualifiedName~SgdKernelTests'
    if ($LASTEXITCODE) { throw 'Échec des contrôles SGD.' }
}
finally {
    $env:INFINITEGPU_SGD_METRICS = $previous
}
```

Le test sans mesure vérifie aussi l’annulation, les opérandes qui se recouvrent, les tailles non alignées, les poids non finis et le dernier élément d’un bloc. Le chemin scalaire peut être contrôlé dans un nouveau processus .NET avec `DOTNET_EnableHWIntrinsic=0`.

## Vocabulaire et décodage avec des modèles publics

Utiliser des dossiers locaux, sans exécuter de scripts du modèle. Chaque dossier reprend les chemins et les noms de fichier de la révision indiquée.

| Variable PowerShell | Données |
| --- | --- |
| `$qwen` | [Qwen4-35B-A3B](https://huggingface.co/Qwen/Qwen4-35B-A3B/tree/c93e56b88723044caa5fb44d752795e41f7a0cc8) avec `tokenizer_config.json`, `tiktoken.model`, `tokenizer-compat/tokenizer_config.json` et `tokenizer-compat/tokenizer.json` (SHA-256 `acfb8b5f1aefe5b6705cb33f4bd82e0525efcd6c26658f26a15397696983262e`). |
| `$alternate` | [Vocabulaire de comparaison](https://huggingface.co/hf-tiny-v2/tiny-random-Qwen3_5ForCausalLM/tree/1cddf8323e0e7a297511dbee4593a2dcd17f5d51), fichiers de configuration et du tokenizer. |
| `$whisper` | [Whisper tiny](https://huggingface.co/openai/whisper-tiny/tree/169d4a4341b33bc18d8881c4b69c2e104e1cc0af), fichiers JSON, `merges.txt` et `model.safetensors`. Les empreintes du modèle, de la configuration, du vocabulaire et des deux trames de test sont vérifiées [dans le banc](../InfiniteGPU.NativeTests/MediaPromptChecks.Whisper.cs). |

```powershell
dotnet run -c Release --project tests/InfiniteGPU.NativeTests -- byte-level-tokens $qwen $alternate
dotnet run -c Release --project tests/InfiniteGPU.NativeTests -- delta-ple-phases
dotnet run -c Release --project tests/InfiniteGPU.NativeTests -- whisper-tiny $whisper
```

Le premier test compare les identifiants et vérifie la normalisation. Le second emploie des poids synthétiques sur quatre couches, avec des flux delta, une table par couche et des experts. Il exige les mêmes identifiants avec et sans lecture par lignes. Il ne charge pas les 35 milliards de paramètres de Qwen4.

Le dernier test génère deux sorties d’encodeur FP32 de taille 1 × 1 500 × 384. Il compare un décodeur en un bloc à deux puis trois blocs, avec et sans lecture par pages. Les jetons doivent être identiques et l’écart maximal sur les scores doit rester inférieur ou égal à 0,001. Les données synthétiques servent à tester les coupures entre étages et la taille des transferts. La transcription de parole reste un essai distinct.

## Projections BF16 lues sur disque et gradients LoRA

Le [banc des couches denses](../InfiniteGPU.NativeTests/MixedPrecisionChecks.DenseVector.cs) lit le fichier local de [SmolLM2‑135M](https://huggingface.co/HuggingFaceTB/SmolLM2-135M/tree/93efa2f097d58c2a74874c7e644dbc9b0cee75a2). Le modèle reste hors du dépôt. Le test utilise un seul fil CPU et un jeton FP32. Il compare le chemin TorchSharp par tuiles au calcul SIMD combinant élargissement et multiplication, biais inclus pour le passage avant. Les deux variantes lisent les mêmes plages BF16. Le passage arrière calcule le gradient d’entrée de la matrice gelée. Le contrôle complémentaire passe par autograd.

Depuis la racine, dans une nouvelle session PowerShell, adapter le dossier local du modèle puis lancer les trois séries et le contrôle de repli.

```powershell
$model = Join-Path $env:LOCALAPPDATA 'InfiniteGPU/DistributedLab/SmolLM2-135M'
$hash = (Get-FileHash -LiteralPath (Join-Path $model 'model.safetensors') -Algorithm SHA256).Hash
if ($hash -ne '80521B40281D6CE74E35C9282C22539E75AA0AC8578892B2A59955EF78D55DA1') { throw 'Poids inattendus.' }
$env:DOTNET_PROCESSOR_COUNT = '1'
$env:OMP_NUM_THREADS = '1'
$env:MKL_NUM_THREADS = '1'
$env:OPENBLAS_NUM_THREADS = '1'
$project = 'tests/InfiniteGPU.NativeTests'
dotnet build $project -c Release -m:1
if ($LASTEXITCODE) { throw 'Échec de compilation.' }
foreach ($trial in 1..3) {
    dotnet run --no-build -c Release --project $project -- mixed-checks dense-vector $model 15
    if ($LASTEXITCODE) { throw "Échec de la série $trial." }
}
$previous = $env:DOTNET_EnableHWIntrinsic
try {
    $env:DOTNET_EnableHWIntrinsic = '0'
    dotnet run --no-build -c Release --project $project -- mixed-checks dense-vector $model 5
    if ($LASTEXITCODE) { throw 'Échec du repli sans SIMD.' }
} finally {
    $env:DOTNET_EnableHWIntrinsic = $previous
}
```

Cette comparaison locale utilise deux passages de chauffe par variante, puis quinze observations en ordre alterné par série. Elle impose une erreur L2 relative d’au plus `1e-5` face à une accumulation scalaire FP64 et à la voie TorchSharp. Les compteurs distinguent les octets lus, la taille maximale des tuiles natives et les allocations managées par appel. Le dernier processus vérifie la conservation des résultats sans les intrinsèques .NET. Ces durées isolent les projections et ne mesurent ni un pas LoRA complet ni une requête réseau. Les conditions de qualification prolongée restent celles du début de ce document.

## Série de qualification sur une même version

Dans une copie de travail de confiance, fermer les autres calculs lourds et conserver les mêmes réglages d’alimentation. Utiliser PowerShell 7.2 ou ultérieur et un dossier neuf. Sur le PC Windows x64, la source de paquets ci-dessous est le cache NuGet local déjà alimenté. Le jeu public SmolLM2‑135M est celui de la section précédente.

```powershell
$ErrorActionPreference = 'Stop'
$env:DOTNET_PROCESSOR_COUNT = '1'
$run = Join-Path (Get-Location) 'output/multi-platform/measurements/local-01'
$build = Join-Path $run 'build'
$model = Join-Path $env:LOCALAPPDATA 'InfiniteGPU/DistributedLab/SmolLM2-135M'
./tests/MultiPlatform/Build-Measurements.ps1 -ArtifactsPath $build -PackageSource "$env:USERPROFILE/.nuget/packages"
$settings = @{ ArtifactsPath = $build; NoBuild = $true; VerifiedBuild = $true; DirectMLAdapter = 0 }
./tests/MultiPlatform/Measure-Regions.ps1 @settings -Passes 101 -OutputDirectory "$run/short"
./tests/MultiPlatform/Measure-Regions.ps1 @settings -Passes 1001 -OutputDirectory "$run/long"
./tests/MultiPlatform/Measure-Dense.ps1 -ArtifactsPath $build -ModelDirectory $model -OutputDirectory "$run/dense"
./tests/MultiPlatform/Compare-Regions.ps1 -Baseline "$run/short" -Candidate "$run/long" -RequireSameBuild |
    Format-Table Case, Policy, Observed, P50Ms, P95Ms, P99Ms, Throughput, ReviewPlacement, ReviewAllocations, ReviewMemory
```

Le premier script recueille avant compilation les empreintes des projets, sources C# et ressources incorporées, y compris les fichiers liés. Il inventorie aussi les scripts de mesure et les dépendances exécutables des trois bancs. Les deux manifestes sont contrôlés avant et après chaque mesure. Le comparateur vérifie les rapports, l’hôte, les pilotes, les formes, les poids, les entrées, les sorties, les gradients, les pertes et les six points de reprise. Pour comparer à une ancienne série sans inventaire des binaires, omettre `-RequireSameBuild`. La colonne `SameBuild` reste fausse dans ce cas.

La planification amortit la compilation sur `-Passes` appels prévus si le programme peut rester en cache. En cas de changement de cible, on peut tester `-Passes 1001 -ScheduledExecutions 101` dans un troisième dossier. Cette commande conserve l’horizon court tout en chronométrant la série longue. Le contrôle SGD conserve ses 101 observations à chaque passage. Les six étapes de mise à jour restent un contrôle fonctionnel.

Pour les projections BF16, le banc qualifié utilise huit chauffes puis 101 mesures par variante en ordre alterné. Chaque observation porte sur un seul appel. Les premières durées par forme sont séparées et peuvent bénéficier du cache de fichiers et des contrôles de gradient antérieurs. Les p50, p95 et p99 de `dense.json` sont en microsecondes. L’accumulation et les sorties sont FP32. La voie optimisée doit respecter la tolérance FP32 élément par élément en plus du contrôle L2. Un rapport maximal de tolérance supérieur à un invalide la série.

Sous Windows, `processIo` donne les variations des compteurs logiques du processus. Chaque variation couvre toutes les variantes chronométrées d’une même forme. Dans `training.json` elle couvre les six étapes avec les vérifications, avant l’écriture du rapport. Les lectures en cache, les tubes et les entrées-sorties du banc peuvent y contribuer. Le nombre d’octets effectivement lus sur le support physique reste inconnu. Les compteurs de mémoire WDDM sont échantillonnés pendant les essais de régions, environ toutes les 350 ms si le fournisseur répond immédiatement. Le maximum observé peut être inférieur au vrai pic. Un compteur absent reste nul au sens JSON, sans être assimilé à une consommation nulle.

## Génération locale de bout en bout

Le test de requête utilise le même [décodeur de test](../InfiniteGPU.NativeTests/DenseTests.cs) et les mêmes assemblages que le reste du banc. L’option `-IncludeDecoderReference` compile une seconde bibliothèque dans le dossier du banc, avec un seul changement contrôlé dans une copie temporaire de `FrozenMatrix.Read`. Elle supprime l’appel à la projection SIMD afin de conserver le calcul antérieur par tuiles. Le code distribué aux utilisateurs ne possède aucun sélecteur entre les variantes.

Prendre une nouvelle série, sur une machine disponible. Le dossier local de SmolLM2‑135M doit contenir les six fichiers vérifiés par le lanceur. Aucun téléchargement ni exécution de script du modèle n’est nécessaire.

```powershell
$run = Join-Path (Get-Location) 'output/multi-platform/measurements/local-02'
$build = Join-Path $run 'build'
$model = Join-Path $env:LOCALAPPDATA 'InfiniteGPU/DistributedLab/SmolLM2-135M'
$env:DOTNET_PROCESSOR_COUNT = '1'
./tests/MultiPlatform/Build-Measurements.ps1 -ArtifactsPath $build -IncludeDecoderReference -PackageSource "$env:USERPROFILE/.nuget/packages"
./tests/MultiPlatform/Measure-Dense.ps1 -ArtifactsPath $build -ModelDirectory $model -OutputDirectory "$run/request" -Request -Passes 101
```

Chaque observation charge le tokenizer, les métadonnées et le graphe local, encode la même courte phrase, exécute les 30 couches, génère deux jetons puis libère la session. Le rapport `request.json` sépare la première exécution, les huit chauffes et les observations mesurées. Pour chaque paire d’observations, la référence commence aux indices pairs à partir de zéro, puis l’ordre s’inverse. Les jetons et le texte décodé doivent correspondre exactement. Les scores doivent respecter la plus stricte des deux marges, 0,001 ou la tolérance FP32 du tableau. La mémoire réservée doit rester identique.

Comparer les phases, les pauses du GC, la mémoire résidente et privée, les octets lus et le temps CPU de chaque observation. Ce sont des indices de corrélation. Les interruptions du système et les autres processus ne sont pas instrumentés. Les allocations sont celles du processus sur la requête, y compris les continuations asynchrones. Le p99 d’une série de 101 observations est la deuxième plus grande durée. Pour l’affiner, relancer `-Passes 1001` dans un répertoire neuf en conservant les mêmes binaires. Une série complète effectue alors environ 1,09 To de lectures logiques sur des fichiers susceptibles d’être déjà en cache.

## Endurance du cache de régions

Depuis la même session, on peut réutiliser les binaires compilés par le lanceur.

```powershell
./tests/MultiPlatform/Measure-Regions.ps1 -ArtifactsPath $build -NoBuild -VerifiedBuild -EnduranceMinutes 20 -OutputDirectory "$run/endurance"
```

Un processus conserve le même programme MatMul 384 FP32 sur une session CPU à un fil. L’essai vérifie les 147 456 sorties scalaires à chaque appel, ainsi que la cible et le nombre exact de réutilisations du cache. Il attend une seconde après chaque appel, sans rattraper les retards par des rafales. Les 1 200 appels prennent donc un peu plus de vingt minutes. Cette cadence permet de laisser le banc fonctionner en arrière-plan. Les durées dans `minutes.jsonl` ne se comparent pas aux débits obtenus sur une machine réservée.

Chaque relevé couvre 60 appels. Le rapport `endurance.json` compare le régime établi et la fin après collecte dans les mêmes conditions. Il indique aussi les compteurs avant collecte et après libération des programmes. Vérifier la mémoire privée, le résident, les handles du processus, les collectes, la fragmentation, le temps CPU et le plus long intervalle entre appels. Une hausse temporaire du résident ne suffit pas à démontrer une fuite. Le test exige une seule entrée pendant la série et aucune après libération.
