# Quand une couche dépasse la mémoire d'un PC

La répartition est automatique pour les inférences compatibles. La requête, l'API et Studio conservent les mêmes entrées et produisent la même structure de réponse. Le choix du parc reste prioritaire. **My PC** utilise uniquement les PC du compte, **Mixed** autorise aussi ceux du réseau et **InfiniteGPU** utilise les offres publiques admissibles. Une tâche personnelle attend les PC du compte si nécessaire.

## Exemple de 90 Go

Le test `TensorPlacementScenarios` décrit une couche dense de 90,002 Go en FP32. La dimension cachée est de 49 152, avec 384 têtes, 96 groupes de clés et valeurs et 111 630 canaux intermédiaires. Le planificateur dimensionne les poids, les états d'attention et les tampons sans allouer la matrice. Les capacités et pics ci-dessous sont en Go décimaux.

| PC | Capacité utilisable | Pic prévu |
| --- | ---: | ---: |
| 1 | 30 | 27,510 |
| 2 | 30 | 27,120 |
| 3 | 10 | 9,377 |
| 4 | 30 | 27,373 |

Si ces 100 Go correspondent à la mémoire libre **avant** la marge de sécurité de 20 %, le budget utilisable tombe à 80 Go. Le second scénario conserve certaines projections et lit les autres par tuiles depuis le disque du provider. Il réserve au total 76,672 Go de RAM avec quatre PC et un plafond de stockage de 45 Go par PC. Ce sont deux tests de dimensionnement. Les essais de calcul ont utilisé des modèles plus petits.

Sur 100 répétitions à chaud du scénario résident, en Release sur le poste de test, la durée de calcul du plan seul est la suivante. L'acquisition du catalogue, les lectures SQL, le téléchargement et le lancement des processus s'ajoutent séparément.

| Offres | Médiane | 95ᵉ percentile | 99ᵉ percentile |
| ---: | ---: | ---: | ---: |
| 4 | 0,188 ms | 0,205 ms | 0,270 ms |
| 128 | 1,220 ms | 1,705 ms | 2,199 ms |

## Choix du découpage

1. Le planificateur tente d'abord le placement existant par couches entières. Un modèle résident sur un PC évite les échanges entre pairs. Les contraintes explicites de la demande, le protocole, le profil tarifaire et les disponibilités de RAM et disque restent applicables.
2. Si une couche bloque, impose des relectures ou nécessite la pagination, le décodeur peut distribuer ses têtes et ses canaux sur plusieurs PC. La recherche essaie des groupes alignés sur les clés et valeurs, la quantification et les experts. Elle ajuste les proportions aux budgets locaux. Un PC peut ne traiter que des canaux intermédiaires. La projection de sortie peut également être répartie par plages de vocabulaire.
3. La comparaison prend en compte les débits de calcul et de transfert, la latence, les caches, la relecture des poids et les opérations à synchroniser. La taille des morceaux d'entrée, la précision native si autorisée et les pages d'attention peuvent s'adapter. La limite du contexte demandée est conservée. La recherche est bornée et peut manquer un placement réalisable.
4. Les PC capables d'utiliser le protocole 4 ont leur propre sélection quand les premières offres sont plus anciennes. Les parcours classiques restent accessibles aux versions compatibles antérieures. Le serveur vérifie de nouveau le groupe au moment de réserver les PC. Un devis accepté, les identifiants des entrées et le périmètre d'exécution sont conservés lorsqu'un dépôt en attente est redécoupé.

## Calcul chez les providers

Pour deux matrices successives, avec une activation élément par élément, on peut écrire la première sous la forme de blocs de colonnes `W = [W₁ W₂]` et la seconde en blocs de lignes `V = [V₁ ; V₂]`. Chaque PC calcule `Yᵢ = activation(X Wᵢ) Vᵢ`. Le premier PC additionne les contributions et applique une seule fois le biais de sortie. Il n'a pas à reconstituer les matrices complètes. Un découpage par lignes de sortie indépendantes utilise une concaténation.

- **Décodeurs natifs.** Un groupe traite les mêmes couches avec des parties différentes des projections. Le premier PC conserve la lecture du texte et la sélection du prochain jeton. Il partage les états utiles, coordonne le choix des experts et rassemble les résultats. Les têtes gardent leur historique local. Certaines clés et valeurs peuvent être répétées si plusieurs PC se partagent un groupe. Les adaptateurs LoRA peuvent être restaurés pour l'inférence. Leur entraînement conserve le découpage par couches.
- **Encodeurs et pipelines.** Les sections d'attention et de réseau dense compatibles se succèdent dans le plan existant. Une section envoie l'état résiduel et la somme partielle à la suivante. Plusieurs sections peuvent s'exécuter sur le même PC. Les projections et filtres compatibles peuvent aussi être lus par tuiles locales. Un filtre lu de cette manière requiert encore sa place entière sur disque.
- **ONNX.** Le compilateur exécuté sur un PC découpe les opérateurs compatibles et ajoute les assemblages au graphe. Les cas couverts comprennent les projections `MatMul`, `Gemm`, `MatMulInteger`, des convolutions et des tables `Gather`. Voir les [limites des poids externes](../backend/task-limits.fr.md) et les [scénarios de cluster](../tests/InfiniteGPU.OnnxClusterTests/README.md).

L'API supervise les affectations, les baux, les compteurs d'échanges et les résultats. Elle peut relayer les activations selon les autorisations et budgets existants. Les calculs matriciels et la réduction des contributions restent sur les PC. Un groupe incomplet ne valide pas de résultat. Les unités de travail et les parts des participants ne comptent pas plusieurs fois les données répliquées.

## Téléchargement et limites

Le provider lie ses lectures à la révision retenue. Il peut réutiliser une archive locale vérifiée ou demander des plages HTTP. Les lignes contiguës se prêtent aux lectures exactes. Pour des colonnes discontinues, le lecteur sépare les plages jusqu'à 32 lignes ou si l'intervalle ignoré atteint 1 Mio. Au-delà de 32 lignes avec de petits intervalles, il peut lire les octets intermédiaires puis les écarter par tampon borné. Cela réduit le nombre d'allers-retours. Les octets utiles et le trafic HTTP sont mesurés séparément. Les données communes, les archives anciennes et les reprises peuvent aussi augmenter le trafic.

La somme des RAM annoncées ne suffit pas à garantir l'exécution. Il faut loger les tuiles indivisibles, les activations, les caches et le runtime, respecter les plafonds de transfert, et disposer de stockage. Le premier PC conserve certaines opérations d'entrée, de routage et de sortie. Les topologies sans découpage compatible utilisent les chemins habituels. La subdivision ne rend pas exécutable un opérateur inconnu ou un format de poids que l'importeur ne sait pas interpréter.

## Quand le modèle dépasse aussi la RAM totale

Un seul PC peut conserver les poids sur disque et lire les projections par tuiles. Si la place sur disque manque aussi, le décodeur garde les poids permanents et remplace les autres par groupes. Quand le format expose les lignes d'une matrice, un groupe peut être plus petit qu'une projection. Le PC n'a alors besoin que de la place d'un groupe à la fois, en plus des poids permanents, des métadonnées et des fichiers de travail. Cette stratégie augmente le trafic dès qu'il faut refaire une passe.

Le serveur choisit le moteur d'après les opérations vérifiées dans la révision et les entrées de **tout le lot**. Un modèle à image facultative avec un décodeur texte peut emprunter le même chemin que la génération de texte explicite lorsque chaque ligne contient uniquement un prompt. Le contrat publié, le plafond de la demande, le périmètre des PC et les sorties restent ceux du formulaire. Une entrée obligatoire ou un média effectivement fourni conserve son traitement. Quand une séparation est disponible, un encodeur peut alimenter plusieurs PC de décodage, y compris pour un seul jeton.

Pour un lot mixte avec image facultative, seules les lignes ayant une image passent par un encodeur séparé. Le décodeur garde les positions d'origine. Une ligne de texte ne télécharge aucune projection et chaque axe de rotation suit alors la position du jeton. L'absence de fichier dépend des entrées acceptées par le serveur. Elle ne permet jamais de remplacer une image fournie par du texte.

Pour lire le graphe, une partie correspond à une affectation sur un PC. Des PC travaillant sur les mêmes couches sont reliés par une accolade sans flèche. Les flèches représentent les dépendances et les reprises. Une série de lectures locales reste une seule sous-tâche. Le détail de la partie apparaît dans sa chronologie.

### Essai avec un PC disposant de 4 Go libres

La [révision du modèle Qwen4-35B-A3B](https://huggingface.co/Qwen/Qwen4-35B-A3B/tree/c93e56b88723044caa5fb44d752795e41f7a0cc8) sert de test. Le catalogue a fourni 33 en-têtes. Sur le prompt `1 + 1 =` sans image, avec un jeton demandé, l'ancien chemin réservait 2 704 Mio dès le premier bloc. Les deux marges de partage et de placement réduisent 4 Gio libres à environ 2 458 Mio utilisables. Le nouveau parcours dimensionne le décodeur d'après les poids lus ensemble.

| RAM libre avant marges | Plafond de cache du décodeur | Pic de RAM prévu | Disque réservé | Lecture des poids |
| --- | --- | --- | --- | --- |
| 4 Go décimaux | 492 Gio | 553,99 Mio | 105 905 Mio | cache complet puis tuiles locales |
| 4 Gio | 24 Gio | 555,67 Mio | 24 Gio | groupes successifs |
| 4 Gio | 1 Gio | 555,74 Mio | 1 Gio | groupes de lignes |

Le devis, l'admission et l'attribution d'un bail ont été vérifiés en SQL Server LocalDB, sans lancer de tâche publique. Les réservations sont propres au contexte et à la précision du modèle. Le processus isolé Windows a ensuite exécuté les 40 couches aux dimensions d'origine, avec le tokenizer officiel et des poids synthétiques. Le pic d'engagement du worker reste sous 308 Mio dans les essais réalisés avec une limite de 556 Mio. Avec 1 310 Mio réservés, le simulateur HTTP local a servi 759 plages et 153 groupes sans doublon pendant la passe. Un autre essai avec les trois vrais tenseurs d'indices et des poids BF16 synthétiques non nuls a donné le même identifiant et le même score au bit près pour 1 310 et 2 048 Mio. Le score change quand on désactive les experts. Ces contrôles valident les lectures, le calcul et la mémoire. Ils ne mesurent pas la qualité du texte que produiraient les poids officiels.

Au premier passage à froid, la partie texte de cette révision représente 111 036 131 864 octets de poids, soit 103,41 Gio. À 100 Mbit/s utiles, compter au minimum 2 h 28 de transfert, et à 20 Mbit/s environ 12 h 20. Un cache de 24 Gio impose ensuite environ 86,89 Go de relecture par passe. Les plages publiques restent indépendantes du contenu du prompt. Les lignes de vocabulaire et les experts activés sont sélectionnés localement.

Les durées par défaut de préparation et de travail sont de quatre heures chacune. Pour une inférence volumineuse, `Language.AdditionalTransferSeconds` accorde jusqu'à 57 600 secondes supplémentaires au total, selon les octets et le débit mesuré, plafonné à `Language.WeightTransferMbps` pour l'estimation. Les préparations simultanées sont comptées au maximum, les lectures successives s'additionnent. Le bureau applique sa propre limite `Execution.Language.AdditionalTransferSeconds` au supplément du ticket depuis la version 1.2.11.0. Les contrôles de présence et d'expiration des baux restent actifs. Un débit trop bas, une limite de la source ou de nombreuses passes peuvent épuiser ce budget.

## Travaux de référence

- [Megatron-LM](https://arxiv.org/abs/1909.08053) décrit le couplage des deux axes de projection et la distribution des têtes qui réduisent les synchronisations.
- [Galaxy](https://arxiv.org/abs/2405.17245) étudie l'adaptation des parts aux capacités de calcul et aux limites de mémoire sur des appareils hétérogènes.
- [HexGen](https://arxiv.org/abs/2311.11514) étudie la combinaison du parallélisme de tenseurs et des étapes de pipeline en présence de liens de qualité variable.
- [FlexGen](https://arxiv.org/abs/2303.06865) décrit le partage du travail et des données entre GPU, CPU et disque pour des lots à mémoire limitée.
- [LLM in a flash](https://arxiv.org/abs/2312.11514) étudie la lecture à la demande de portions de poids depuis le stockage local.
- [Fast Inference of Mixture-of-Experts Language Models with Offloading](https://arxiv.org/abs/2312.17238) étudie la mise en cache des experts. La sélection dépendante du prompt doit rester sur le PC.

Les chiffres de ce document proviennent des tests du dépôt.

## Vérification

Les options suivantes s'utilisent en Release sur les exécutables de test. Les scénarios SQL créent une base LocalDB isolée. Les tests de bout en bout utilisent Windows et les processus de calcul confinés du desktop.

| Projet et option | Ce que le test contrôle |
| --- | --- |
| `InfiniteGPU.ExecutionTests --tensor` | Décodeur de 90,002 Go, encodeur de 89,993 Go, placements hétérogènes, limites de disque, KV paginé et reçus |
| `InfiniteGPU.ExecutionTests --tensor-fit <graine> <essais>` | Répartition réalisable construite avant le test, puis oubliée et recherchée sur les PC en ordre différent. Les couples 95673/100, 413725/500, 22767/2000 et 867449/5000 couvrent 45 600 cas, vocabulaire distribué ou entier, marges de 0, 1 et 10 %. Tous ont trouvé un placement. |
| `InfiniteGPU.ExecutionTests --tensor-fleet` | 128 offres avec alignements contraignants, RAM et disque sur des machines différentes, historique trop grand et caches utilisables |
| `InfiniteGPU.NativeTests tensor-parallel` | 123 cas de comparaison des jetons et scores, dont 53 avec restauration LoRA |
| `InfiniteGPU.NativeTests tensor-sections` | 29 variantes d'encodeur, dont CLIP, SigLIP, XCLIP, TimeSformer, BART et T5. Écart absolu maximal de 5,61 × 10⁻⁶ sur le jeu de référence. |
| `InfiniteGPU.ClusterTests --tensor-local <chemin de InfiniteGPU.Node.exe>` | Exécution locale, quatre participants, réemploi du cache, perte d'un participant, reprise, restauration d'adaptateur. Répéter avec `--direct`. |
| `InfiniteGPU.DispatchTests --pipelines-real --tensor-language` et `--tensor-bert` | Construction avec `-p:EnableRealPipelines=true`. Requête, API et Studio, chacun sur les trois modes d'exécution. Vérification des sorties, de l'ordre des entrées et des attributions. |
| `InfiniteGPU.DispatchTests --tensor-queue` et `--waiting` | Deux PC compatibles séparés dans la rotation de 256 PC, 129 tâches antérieures, dépôt sans PC, reprise VITS, changement de capacité et exclusion des versions incompatibles |
| `InfiniteGPU.PartitionTests` | Couverture des fragments ONNX et des plages de poids, dont un opérateur virtuel de 90 Gio. Lancer `Test-HuggingFace.ps1` pour inclure les modèles épinglés. |

L'ordre d'addition en virgule flottante change lors des réductions. Un score proche d'un seuil peut changer de classement. Les écarts mesurés dépendent des poids et de la précision. Ils ne constituent pas une borne pour tous les modèles.

Pour reproduire le devis et le bail avec les seuls en-têtes publics, exécuter depuis la racine du dépôt sous Windows avec LocalDB. Le second test crée ses données localement et compare une génération résidente à quatre variantes de chargement partiel.

```powershell
dotnet run --project tests/InfiniteGPU.ExecutionTests -c Release -- --decoder-route Qwen/Qwen4-35B-A3B c93e56b88723044caa5fb44d752795e41f7a0cc8
dotnet run --project tests/InfiniteGPU.NativeTests -c Release -- delta-ple-phases
```

Le scénario `--pricing` de `InfiniteGPU.DispatchTests` couvre les dépendances et les reprises. Dans `frontend/`, `node tests/requests.browser.mjs --tensor-graph` couvre la répartition dynamique des sous-tâches, la chronologie, les deux modes d'affichage et six largeurs d'écran.

### Accès SQL du serveur

Les lectures ci-dessous utilisent des délégués statiques `EF.CompileAsyncQuery` et des projections bornées. Les chemins partent de [backend/InfiniteGPU.Backend/Features](../backend/InfiniteGPU.Backend/Features). Les compteurs ont été relevés sur SQL Server LocalDB avec un intercepteur de commandes.

| Fichier et délégués | Mesure |
| --- | --- |
| `Tasks/Infrastructure/TaskAccounts.cs` · `ActiveBalance` | Une lecture de solde, en plus de celle des offres, soit deux commandes pour le devis du décodeur sur un PC. |
| `Tasks/Infrastructure/TaskEvidence.cs` · `Summary` et `Graph` | Deux lectures pour le graphe, y compris à 1 024 sous-tâches. Les parties de tenseurs et les relectures sont dérivées des spécifications déjà projetées. |
| `Dispatch/Infrastructure/WorkerOffers.cs` · `Offers` | Une lecture par page de 512 PC. Une page pour 1, 2, 4, 24 ou 32 PC et deux pour 602. |
| `Dispatch/Infrastructure/DispatchQueries.cs` · `Candidates`, `Group` | Une lecture de candidats par recherche, filtre de version avant la limite. Vérification groupée des baux. Après une nouvelle coupe, une recherche ciblée du groupe précède la réservation. |
| `Dispatch/Infrastructure/DispatchStore.Media.cs` · `DecoderPlan` et `Projections` | Une lecture du plan et une lecture ordonnée des projections pour tout le lot, une fois la dernière image encodée. |
| `Dispatch/Infrastructure/DispatchStore.Waiting.cs` · `Waiting` | Une lecture de la file et une des offres par passage dans le scénario de 256 PC. Le curseur suit la priorité des reprises, la date et l'identifiant. |
| `Language/Infrastructure/LanguageStore.cs` · `Reservations`, `Cohort` | Une lecture par contrôle des réservations et une pour le groupe. Aucune commande SQL par échange d'activations entre participants. |
| `Templates/Infrastructure/WaitingInference.cs` · `Pending` et `WaitingInference.Media.cs` · `MediaInputs` | Détection du prochain dépôt sans charger les entrées. Sept commandes au total pour le redécoupage d'un pipeline ordinaire de 1 ou 128 entrées. Une lecture ordonnée du lot quand le décodeur multimodal doit consommer les textes. Pour un lot mixte réaffecté, une seule mise à jour supplémentaire retire toutes les réservations d'encodage sans image. |
| `Dispatch/Infrastructure/OnnxCompilerAdmission.Waiting.cs` · `PendingOnnx` | Après sélection du dépôt, deux lectures dont les offres, un verrou d'attribution et une mise à jour conditionnelle pour 1 ou 1 024 entrées. |
| `ExecutionPlans/Infrastructure/PlanStore.cs` · `Context` et `Tasks/Infrastructure/TaskResultStore.cs` · `CompletedOutputs` | Contexte du plan et résultats terminaux projetés. Une lecture des résultats sur 1, 15, 129 et 130 étapes. |

Les commandes de verrouillage et les écritures conditionnelles sont transactionnelles. Elles emploient `ExecuteUpdateAsync` et du SQL paramétré pour les mises à jour de lots. Le contrôle des plans réels dans les scénarios ciblés n'a pas relevé de débordement sur disque.

Les bancs de test utilisent aussi des lectures compilées. Sous [tests](../tests), `InfiniteGPU.ClusterTests/TensorCheckpoint.cs` définit `ExecutionSpec` et `ReleasedLeases`. Dans `InfiniteGPU.DispatchTests/ApiFileScenarios.MixedImages.cs`, `SingleImageShard` contrôle en une lecture que seule l'image fournie a déclenché une projection. Les fichiers `ProviderProcess.cs` et `Requester.cs` de `InfiniteGPU.OnnxClusterTests` définissent `Connected` et `ReadPlan`. Dans `InfiniteGPU.DispatchTests`, `OnnxCompilerScenarios.cs`, `OnnxWaitingScenarios.cs`, `WaitingPipelineScenarios.cs` et `LivePlacementScenarios.cs` regroupent les lectures `TerminalJobs`, `WaitingItems`, `PipelineRows`, `PlacedRanks` et `HistoricalLeases`.
