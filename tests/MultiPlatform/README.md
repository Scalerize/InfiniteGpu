# Matrice locale K1

Le script `Invoke-Matrix.ps1` relie les sept charges de la section 6 de [task-multi-platform.md](../../task-multi-platform.md) aux destinations Network, Personal et Mixed. Par défaut, il écrit le plan des 21 cases sans lancer les bancs. Les sept lignes par destination utilisent six exécutions. Le décodeur et LoRA partagent leurs poids et vérifient le même adaptateur dans une session de test commune.

La charge Gradients sert uniquement au contrôle interne de la dérivation entre régions lors d’un calcul. Elle ne correspond à aucun mode proposé dans l’application.

Le [plan de reprise par charge](Resilience.md) précise comment provoquer les pannes et vérifier le budget, l’expiration, la reconnexion et les droits des fournisseurs.

## Préparation

Utiliser Windows x64, PowerShell 7.4 ou ultérieur, le SDK .NET 11, SQL Server LocalDB avec MSSQLLocalDB, Node.js et Azurite Blob local. Préparer les artefacts vérifiés indiqués dans le [banc ONNX](../InfiniteGPU.OnnxClusterTests/README.md) et le [banc de langage](../InfiniteGPU.ClusterTests/README.md). Les répertoires paired-onnx et paired-transformers contiennent les graphes, poids, entrées et valeurs de référence, y compris les trajectoires SGD. Les cas dynamiques utilisent le runtime de capture local du desktop. Seul le processus de l’émetteur ouvre le modèle Python de test épinglé.

Depuis la racine du dépôt, ces commandes préparent les projets avec le cache NuGet local déjà alimenté. Elles ne téléchargent pas les dépendances manquantes.

```powershell
$localPackages = Join-Path $HOME '.nuget/packages'
dotnet restore compute/InfiniteGPU.Node -r win-x64 -m:1 --source $localPackages -p:NuGetAudit=false
dotnet restore tests/InfiniteGPU.ClusterTests -m:1 --source $localPackages -p:NuGetAudit=false
dotnet restore tests/InfiniteGPU.OnnxClusterTests -m:1 --source $localPackages -p:NuGetAudit=false -p:TestPythonRegions=true
dotnet restore tests/InfiniteGPU.DispatchTests -m:1 --source $localPackages -p:NuGetAudit=false
dotnet restore tests/InfiniteGPU.ExecutionTests -m:1 --source $localPackages -p:NuGetAudit=false
```

Le script utilise les chemins par défaut `artifacts/engine-v2/fixtures`, `artifacts/engine-v2/Capture/runtime.zip` et `artifacts/api-test-azurite/node_modules/azurite/dist/src/blob/main.js`. Les paramètres `-Fixtures`, `-Capture` et `-Azurite` acceptent des chemins locaux de confiance. La variable `INFINITEGPU_TEST_CAPTURE` est également reconnue. Pour le contrôle facultatif `-VisionFixture`, fournir un dépôt local au format du test `--media-cluster <source> text-generation --optional-image` avec poids, configuration de vision et tokenizer. Restaurer alors DispatchTests avec `-p:EnableRealPipelines=true`.

## Lancement

```powershell
# Validation légère du plan et des garde-fous du lanceur
& ./tests/MultiPlatform/Test-Matrix.ps1
& ./tests/MultiPlatform/Invoke-Matrix.ps1

# Une destination avec les deux bancs de délégation et les contrôles correspondants
& ./tests/MultiPlatform/Invoke-Matrix.ps1 -Run -Destination Personal -Workload Dynamic,Gradients

# Déconnexion, annulation et garde-fous du fournisseur mobile sans relancer les calculs
& ./tests/MultiPlatform/Invoke-Matrix.ps1 -Run -Workload Dynamic -ControlsOnly

# Réemploi du résultat précédent sur un même PC et révocation des droits de lecture
& ./tests/MultiPlatform/Invoke-Matrix.ps1 -Run -Workload Dynamic -ControlsOnly -RegionOutputs

# Grandes régions et délégation sans regroupement des opérations
& ./tests/MultiPlatform/Invoke-Matrix.ps1 -Run -Workload Dynamic -ControlsOnly -RegionBoundaries

# Réutilisation de binaires Release vérifiés pour une répétition ciblée
& ./tests/MultiPlatform/Invoke-Matrix.ps1 -Run -Destination Mixed -Workload Hub,Lora -SkipBuild -SkipControls

# Exécutions isolées avec 4,5 Gio libres avant chaque lancement
& ./tests/MultiPlatform/Invoke-Matrix.ps1 -Run -ArtifactsPath output/v6tests -MinimumFreeMiB 4608 -SkipBuild -SkipControls

# Matrice et contrôles transversaux
& ./tests/MultiPlatform/Invoke-Matrix.ps1 -Run
```

Un mutex Windows empêche deux matrices simultanées dans la même session. Le script compile en série avec `-m:1 --no-restore` puis attend la fin de chaque banc. Un banc peut lui-même ouvrir plusieurs processus de fournisseurs pour éprouver le calcul distribué. Les clients utilisent des identités synthétiques, une API sur la boucle locale et un catalogue LocalDB jetable. Le stockage utilise Azurite en mémoire ou le stockage en boucle locale du banc natif. Aucun paramètre n’accepte une URL de service ou un compte réel.

Pour isoler les sorties, utiliser le même dossier avec `--artifacts-path` lors des restaurations et compilations, puis avec `-ArtifactsPath` pour la matrice. Si `-MinimumFreeMiB` est positif, le lanceur attend la quantité de mémoire physique libre demandée avant chaque compilation et chaque banc. Cette attente est limitée par `-WatchdogMinutes`. Elle ne réserve pas de mémoire au système. Une attente infructueuse empêche de lancer le processus et produit un résultat bloqué.

Les délais internes des bancs laissent normalement le temps de retirer le catalogue temporaire. Le garde-fou `-WatchdogMinutes` vaut 40 par défaut. À son expiration le lanceur termine son processus de test et ses descendants puis interrompt la série. Un catalogue de test peut alors subsister. Vérifier son origine avant toute intervention.

## Lecture des résultats

Le contrôle complémentaire `-RegionOutputs` calcule 2 × 3, puis multiplie le résultat obtenu par 3. Le demandeur envoie le graphe et deux fichiers NPY au premier appel. Aucun fichier supplémentaire ne doit être envoyé par le demandeur au second appel. Le premier essai utilise un seul PC, qui doit avoir lu chaque fichier une seule fois, puis avoir libéré le processus à la fermeture de la session. Le second essai ferme ce PC entre les deux calculs. Le suivant télécharge les fichiers avec son propre bail. En mode Mixed, ce second essai passe d’un PC personnel à un fournisseur externe. Le contrôle distinct de chevauchement vérifie leur participation simultanée.

L’option `-RegionBoundaries` ajoute trois essais par destination. Une région de 129 sorties exige deux baux pour la passe avant et un pour la passe arrière. Le test vérifie l’ordre des résultats, le réemploi de la sortie intermédiaire et du paramètre, les cinq envois physiques de l’émetteur et la clôture du budget. Les deux autres essais exécutent sans regroupement les 5 opérations de l’inférence, puis les 14 opérations de la passe avant et de la dérivation. Chaque appel doit avoir un reçu. Ces essais séquentiels autorisent le mode Mixed à conserver le même appareil. Pour exiger deux appareils travaillant simultanément, exécuter les cas Dynamic et Gradients en Mixed, sans `-ControlsOnly`.

Chaque essai crée un dossier neuf sous `output/multi-platform/K1`. Les fichiers `matrix.md` et `matrix.tsv` donnent les cas logiques. `benches.tsv` et les journaux par banc contiennent seulement des identifiants fixes, des marqueurs reconnus, des durées et des statuts. La sortie brute, les URL signées, les chemins locaux, les messages d’exception, les identifiants de machine et les résultats des modèles ne sont jamais recopiés.

| Statut | Interprétation |
| --- | --- |
| Planned ou Running | Pas encore de preuve complète. |
| Blocked | Artefact, compilation ou binaire manquant. |
| Failed ou Timeout | Échec du banc, ou délai de sécurité dépassé. |
| Review | Diagnostic de délai malgré un code retour nul. |
| Incomplete | Code retour nul sans toutes les assertions attendues. |
| Passed | Code retour nul avec les assertions prévues, y compris après nettoyage. |

Les contrôles complémentaires de compatibilité, consentement, mémoire, admission, annulation, expiration et reprise figurent séparément. `-SkipControls` les omet et `-ControlsOnly` exécute uniquement ceux des charges retenues. Un échec du contrôle complémentaire fait échouer le lancement sans falsifier le résultat du banc principal.

L’option `-RegionTraining` ajoute un contrôle de reprise par destination sélectionnée. Préparer `Capture/runtime.zip` et son fichier `runtime.sha256`. Pour exécuter les contrôles de délégation et de reprise, lancer `./tests/MultiPlatform/Invoke-Matrix.ps1 -Run -ControlsOnly -Workload Gradients -RegionTraining`. Cette vérification appelle deux fois le parcours d’entraînement desktop dans deux sessions distinctes avec sauvegarde et relecture des poids. Elle exige deux mises à jour SGD, la perte d’une réponse HTTP, une déconnexion SignalR, un changement de fournisseur et le rapprochement des reçus avec le solde. En Mixed, elle exige un calcul effectué chez le demandeur et au moins un calcul externe réglé.

Chaque banc d’exécution doit confirmer le protocole 6. Le contrôle Profiles vérifie aussi le refus des versions 4 et 5 dès l’inscription. Les bancs LoRA demandent un devis pour la destination choisie avant de soumettre les données. Le contrôle Quotes exige que le serveur refuse un entraînement ONNX sans devis sur les trois destinations avant toute réservation.

Le contrôle Regions coupe la connexion de l’appareil du propriétaire avant la soumission et vérifie que le serveur ne réserve rien sans offre admissible. Network et Mixed peuvent reprendre sur un appareil partagé. Personal attend le retour du propriétaire. Une annulation sur un bail déjà en cours doit ensuite fermer le devis et libérer les réservations. Le marqueur Direct couvre les autorisations de la signalisation WebRTC de sortie. Le contrôle Phone vérifie l’interrupteur de partage du serveur et le maintien des appareils desktop. Ces contrôles utilisent des profils simulés. Le transport des données est vérifié séparément par InfiniteGPU.PeerTests.

Les marqueurs Owner et Network des graphes ONNX et des régions indiquent les types de fournisseurs ayant reçu un bail. La matrice exige les deux en Mixed. Les régions Mixed exigent également le marqueur Overlap. Il atteste que deux tâches indépendantes disposaient en même temps de baux d’exécution actifs, sur un appareil du propriétaire et un autre du réseau. Chaque région reste indivisible. Le banc synchronise l’acquittement de la progression des fournisseurs sur une même machine et contrôle leurs résultats séparément. Cette mesure ne quantifie pas le parallélisme physique des puces.

DataOnly atteste que les baux échangés contiennent exclusivement les données du calcul. Seule une installation contrôlée sans le runtime de capture peut produire CaptureAbsent.

Une case Passed confirme ce que mesure son banc. Les preuves Windows sur un hôte ne suffisent pas à clore K1. Le plan de qualification exige encore les contrôles d’indisponibilité, de déconnexion et d’annulation sur toutes les charges, les poids externes, l’import d’un état PyTorch avec architecture, la couverture multimédia Mixed et la validation matérielle séparée. Le contrôle facultatif Vision vérifie des lots image et texte en Network et Personal ainsi que du texte en Mixed. Pour les contrôles de puce, conserver les preuves du worker isolé séparément des résultats de cette matrice.
