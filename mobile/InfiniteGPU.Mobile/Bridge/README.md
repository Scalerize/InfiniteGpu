# Pont Android InfiniteGPU

Le contrôle `AndroidBridgeView()` affiche l’application React embarquée en aperçu hors ligne. Il laisse le coffre de session intact, désactive les formulaires et refuse les appels réseau. Le projet exclut ce répertoire lorsque `DiagnosticBuild=true`. La mesure matérielle est indépendante de la WebView.

## Chargement

Depuis Android 2.0.1.0, le profil Connected récupère la page de production sur `https://salmon-island-06e155e0f.2.azurestaticapps.net` à chaque chargement du document. Publier le frontend Vite habituel suffit pour les changements React compatibles avec le pont installé. Une relance complète charge la dernière publication. Une reprise depuis l’arrière-plan conserve le document ouvert.

Le client prépare les scripts et styles d’entrée avant de choisir la version en ligne. En cas d’échec ou après six secondes, il utilise le build mobile de l’APK pour ce document. Les modules différés de la version en ligne nécessitent une connexion. Les profils Offline et Isolated utilisent toujours le build embarqué.

La WebView conserve l’origine `https://appassets.androidplatform.net`. Le client refuse les redirections du serveur de publication. Il vérifie l’origine déclarée par AndroidX, le document actif et le cadre principal. La WebView interdit les navigations principales vers un autre site.

La vue requiert la fonctionnalité AndroidX [WebMessageListener](https://developer.android.com/develop/ui/views/layout/webapps/native-api-access-jsbridge). Elle n’utilise aucun objet Java exposé par réflexion. Le script chargé avant React fournit l’interface `window.DesktopBridge`. Un rechargement invalide l’identifiant du document et annule les appels en cours. Les identifiants de requête sont des chaînes décimales strictement croissantes, y compris pour les événements.

Le conteneur appelle `TryGoBack()` au retour Android, `Resume()` à la reprise de la fenêtre et `Disconnect()` à sa destruction. L’observateur React et les ressources du compte ont des cycles de vie distincts. Le fournisseur appelle `RevokeAsync` avec le justificatif refusé par le serveur. Une réponse tardive liée à une ancienne session ne doit pas déconnecter le nouveau compte. Les événements natifs déclarés dans le catalogue utilisent `Notify`.

La page ajuste la couleur des barres système au thème courant. [KeyboardViewport](KeyboardViewport.cs) mesure le recouvrement du clavier Android après prise en compte des marges système. Il réduit uniquement la hauteur encore masquée pour permettre à Studio de conserver le champ et le bouton d’envoi au-dessus du clavier. Vérifier la saisie avant et après une réponse, la fermeture du clavier avec Retour et la conservation du fil dans les deux orientations.

## Profils de compilation

Le projet garde le mode Vite `test` dans les trois profils. La configuration du service vient des métadonnées de l’application. La page reçoit l’origine via la propriété immuable `window.DesktopBridge.apiOrigin`, avant le chargement de React. Le code natif et le client web vérifient chacun cette origine. Elle ne contient ni chemin, ni port explicite, ni identifiant.

| MobileProfile | MobileApiOrigin | Comportement |
| --- | --- | --- |
| `Offline` par défaut | vide | Aperçu sans accès au coffre ni permission réseau. |
| `Isolated` | par exemple `https://api.mobile.test` | Service de test sous `.test`, application `com.scalerize.infinitegpu.isolated`, coffre distinct par origine. |
| `Connected` | `https://api.infinite-gpu.scalerize.fr` | Origine HTTPS exacte du service desktop, à fournir explicitement. |

Pour le profil isolé, configurer la résolution du nom et un certificat HTTPS reconnu par l’appareil dans l’environnement de test. L’application conserve la validation TLS du système. Côté API, ajouter uniquement `https://appassets.androidplatform.net` aux entrées `Frontend:AllowedOrigins` pour HTTP et WebSocket. Vérifier la connexion, la reprise et la révocation de session avant activation d’un service public.

### Contrôle facultatif de connexion

L’application demande à l’API la configuration publique de reCAPTCHA sur `GET /api/auth/recaptcha`. Si la réponse l’active, l’action de connexion ou d’inscription charge un [cadre de l’API](../../../backend/InfiniteGPU.Backend/Features/Auth/Recaptcha/RecaptchaFrame.cs). L’origine du cadre diffère de celle du client. L’échange utilise un port temporaire du navigateur. Le cadre et ses sous-cadres n’ont pas accès au pont natif. Aucune clé Google n’est configurée dans l’application.

La [politique Android](../../../shared/InfiniteGPU.ClientBridge/MobileAuthFrame.cs) conserve `frame-src 'none'` hors ligne. Les deux profils en ligne n’autorisent pour le document principal que le cadre de leur propre API au chemin exact `/api/auth/recaptcha/frame`. Le profil `Isolated` peut servir un cadre de recette local, sans contacter Google. Seul `Connected` accepte les [ressources documentées de reCAPTCHA](https://developers.google.com/recaptcha/docs/faq#im-using-content-security-policy-csp-on-my-website-how-can-i-configure-it-to-work-with-recaptcha) pendant les douze secondes du défi, sous les préfixes HTTPS `www.google.com/recaptcha/`, `www.gstatic.com/recaptcha/` et `recaptcha.google.com/recaptcha/`. La page locale ne donne à Google aucun accès direct dans ses directives de script ou de connexion.

Le [filtre des requêtes et navigations](LocalClient.cs) complète les politiques de contenu servies par chaque document. [Android](https://developer.android.com/reference/android/webkit/WebViewClient) ne signale pas nécessairement chaque navigation ou chaque étape de redirection aux mêmes méthodes. La vérification finale du défi appartient à l’API. Les [tests de politique](../../../tests/InfiniteGPU.ClientBridgeTests/MobileAuthFrameTests.cs) passent par le groupe `--phone-policies` et n’appellent aucun service extérieur.

`AndroidBridgeView.CreateConfigured()` sélectionne le profil de build. Dans un profil en ligne, le pont vérifie le compte sur `/api/auth/session` avant tout accès au coffre protégé Android et avant d’ouvrir l’espace de travail. À la restauration, il lit le coffre et revalide le compte. Le manifeste désactive la sauvegarde Android pour éviter la restauration d’un coffre sans sa clé d’installation. Une expiration invalide le compte auquel appartient la réponse.

## Profil isolé et essai local

L’écran de démarrage du profil `Isolated` est indépendant de la WebView. **Tester le calcul local** crée un bail de test et ses ressources en mémoire. Le moteur du téléphone valide le graphe FP32, reconstruit sa convolution, traite ses deux entrées NPY avec ONNX Runtime CPU et vérifie chaque octet de la sortie et du reçu. Le stockage utilise un gestionnaire de messages sans transport réseau. Le temps total affiché comporte la préparation du graphe et le contrôle du résultat. Le nom du GPU est renseigné seulement après validation d’une seconde convolution locale via Vulkan. Le bouton **Ouvrir l’app de test** charge séparément React et permet la connexion au service isolé.

Pour vérifier l’APK sur un appareil Android ARM64, contrôler au préalable son empreinte et la signature avec la commande ci-dessous. Le fichier peut être installé directement sur le téléphone. Si le propriétaire a choisi une connexion ADB, l’installation et l’ouverture sont aussi possibles avec les commandes suivantes. Aucun port réseau ni mécanisme de contournement de TLS n’est requis.

```powershell
adb -d install -r $apk
adb -d shell am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p com.scalerize.infinitegpu.isolated
```

Le résultat attendu est `[1, 0, -2, -3]`. L’empreinte SHA-256 du NPY de 144 octets vaut `67886a20d128053a56ec00d6b6bf80737c903fb1fea786496f8af7b5e711abf9`. Une réussite locale valide le moteur et le format du bail. La disponibilité du serveur, l’affectation entre appareils, le calcul sur données réelles et le règlement demandent leurs propres essais. Le bouton de test et le stockage en mémoire sont exclus des profils `Connected`, `Offline` et du diagnostic matériel.

## Utilisation connectée

Le partage requiert Android 11 ou ultérieur. La négociation `app:getVersion` décrit les méthodes disponibles sans lancer le moteur. Une fois le compte autorisé par le serveur au premier plan, `provider:getSharing` vérifie les deux moteurs dans le [processus de calcul](../../README.md#isolation-du-calcul-tiers). Une première requête exécute une addition, un sinus et une comparaison avec ONNX Runtime. Une seconde déquantifie une entrée 8 bits et réinterprète ses bits en entier 32 bits avec les opérateurs C#. L’application vérifie chaque résultat et le moteur CPU réellement utilisé avant de permettre le partage. Si le processus manque, peut ouvrir un socket Internet ou échoue à l’un des deux calculs, le compte et Studio restent accessibles et le partage reste indisponible.

À partir d’Android 17, une liaison ouvre un service natif sous un UID isolé. Le pont contrôle l’identité du processus et un défi propre à la liaison avant tout envoi de données. Le [contrat des tubes](../../../shared/InfiniteGPU.PhoneKernel/KernelWire.cs) est partagé par le service natif et la voie Android 11 à 16. Le compte, le téléchargement et le transport restent dans le client. Si la liaison isolée échoue, ce client ne demande pas le service hérité.

La [qualification du matériel](../../../shared/InfiniteGPU.MobileProvider/KernelQualification.cs) confronte l’autorisation du propriétaire, les mesures locales et les résultats du service isolé. Elle peut démarrer avant une inscription ou lors d’un renouvellement sans tâche active. Une demande de calcul ne peut pas provoquer cette qualification. Chaque nouvelle liaison perd les droits sur les accélérateurs accordés à l’ancienne. La carte matérielle de l’application conserve ses propres résultats locaux.

La [sonde préalable](../../../shared/InfiniteGPU.MobileProvider/KernelReadiness.cs) attend la liaison Android pendant dix secondes au maximum. Seule l’expiration de cette liaison autorise une deuxième tentative, avant l’envoi du graphe. Le calcul de contrôle dispose ensuite de douze secondes, dans une limite totale de 32 secondes. Le client conserve la conclusion pendant la vie du processus principal. Une annulation libère le canal sans enregistrer de conclusion. Ni un refus d’accès ni une réponse invalide ne déclenchent de nouvel essai. Ces délais ne changent aucune échéance d’un bail réel.

Le téléphone annonce le profil `region-ir-v3` avec SignalR v6 et la révision 2 du contrat de moteurs. Le PC envoie les mêmes [programmes typés](../../../compute/InfiniteGPU.Formats.Onnx/RegionModel.Transfer.cs) que pour un autre PC. Le téléphone reconstruit les opérations et vérifie l’encodage canonique avant tout calcul. Le service utilise uniquement ses moteurs intégrés et refuse les fichiers ONNX arbitraires.

Le PC reste responsable de l’entraînement. Le fournisseur accepte uniquement des baux bornés en mode inférence. Pour accepter une passe avant ou arrière, il vérifie d’abord sur la liaison au service une activation puis son gradient sur CPU. Si l’un des résultats manque, il propose uniquement l’inférence. La phase du bail, celle du programme et celle du résultat doivent correspondre. L’optimisation et la sauvegarde de l’état d’entraînement restent sur le PC.

Pour une passe avant ou arrière, le téléphone peut choisir un accélérateur si le propriétaire et le bail l’autorisent. Cette décision porte sur le programme FP32 de cette passe uniquement. Trois exécutions sur données synthétiques doivent correspondre aux résultats CPU et montrer un avantage de temps, compilation et transferts compris. Les régions qui nécessitent les opérateurs gérés, les tirages aléatoires et les sorties de taille variable restent sur CPU.

Les [limites communes par région](../../../shared/InfiniteGPU.ModelContracts/RegionProgramLimits.cs) sont de 64 Kio pour le graphe, 128 entrées, 128 sorties, 128 étapes, un rang maximal de 8, 32 Mio cumulés de tenseurs et 128 millions d’opérations. Les plafonds du bail s’appliquent en plus, avec les en-têtes NPY pour le transfert et la mémoire temporaire de convolution pour le calcul.

Les ports acceptent les booléens canoniques (0 ou 1), les entiers signés 8, 32 et 64 bits, les entiers non signés 8 et 64 bits, les flottants 32 et 64 bits et les complexes 64 bits. Une comparaison peut alimenter une autre opération dans la région ou revenir au PC qui décide de la suite. Le [moteur du téléphone](../../../shared/InfiniteGPU.PhoneKernel/PhoneKernel.cs) vérifie la taille et la représentation de chaque tenseur, les indices et les nombres finis, y compris les deux composantes des complexes. Les données quantifiées 8 bits conservent leurs paramètres affines par tenseur ou par canal. Le service vérifie chaque échelle et chaque point zéro.

Les entrées FP32 non finies sont réservées au CPU lorsque toutes les opérations qui les consomment les admettent explicitement, par exemple `IsNaN` ou `IsInf`. Pour CTC, seuls les états inaccessibles de la table des probabilités logarithmiques doivent contenir moins l’infini. La remise à l’échelle des gradients préserve les valeurs non finies aux mêmes positions et exige un facteur positif fini.

En inférence, les produits `ScaledFloat8` et `GroupedFloat8` utilisent le CPU C# avec deux matrices FP8 E4M3FN finies et des échelles FP32 finies. Le premier restitue du FP32. Le second restitue du BF16 en sortie terminale, avec deux octets par nombre dans le dernier axe du fichier NPY. Le [contrôle de la région](../../../compute/InfiniteGPU.Runtime.Delegation/PortableRegionGraph.cs) vérifie les types logiques, y compris les valeurs intermédiaires. Le transport des octets ne donne pas accès à d’autres précisions.

Le même chemin CPU accepte aussi les quatre opérations de sélection et d’application de masques CUTLASS 2:4 sur des matrices FP16 ou BF16 finies. Chaque dimension doit être un multiple de 64. Chaque bloc de 4 × 4 conserve deux positions par ligne et par colonne. Les métadonnées Int16 sont réservées aux sorties de sélection. Les [tests du canal mobile](../../../tests/InfiniteGPU.ClientBridgeTests/PortableTileTests.cs) comparent les octets des matrices, des transposées, des masques et des métadonnées.

Les produits mixtes conservent les poids signés sur 4 ou 8 bits dans leur ordre physique attendu. Les activations, échelles et biais sont tous en FP16 ou tous en BF16. Le produit à points zéro séparés utilise des poids Int4 empaquetés dans des mots Int32, des échelles FP32 et des points zéro Int8. Ces calculs ne qualifient aucun pilote GPU ou NPU.

Les entrées ont une forme fixe. Les sélections terminales `NonZero`, `Unique`, `Compress` et `NonMaxSuppression` peuvent retourner moins d’éléments que leur borne. Le client réserve la taille maximale avant d’accepter le travail. Le service transmet la longueur observée sur l’axe variable. Les deux processus vérifient les dimensions, le nombre d’octets et la cohérence des projections avant toute remise. Les fichiers NPY conservent la forme réelle, y compris pour un résultat vide.

Le calcul sur GPU ou NPU et le transfert direct sont cochés lors de la première configuration. Les choix explicites ultérieurs sont conservés. Une préférence active reste sans effet si le partage est arrêté, si la ressource manque ou si l’autorisation requise fait défaut. Après calibration ou modification des droits, le fournisseur actualise son offre sur la même connexion dès qu’il est disponible. Les mesures de la carte matérielle ne valent pas attribution d’un bail.

La ligne réseau utilise les mêmes mesures que le desktop. Elle indique la médiane des neuf derniers transferts terminés d’au moins 128 Kio dans chaque sens, sur quinze minutes au maximum. Chaque compte démarre sans historique. Le débit partagé avec le serveur reste inconnu tant que les deux sens ne sont pas mesurés.

Le CPU fournit le résultat par défaut. Le client et le service identifient séparément le moteur qui convient à la région et vérifient son placement observé. La réponse distingue ONNX Runtime, le moteur C# et leur combinaison. Un accélérateur doit avoir été vérifié localement et autorisé par le propriétaire, par l’offre enregistrée et par le bail.

La [sélection du téléphone](../../../shared/InfiniteGPU.PhoneKernel/PhoneAcceleration.cs) exige les mêmes octets que le moteur CPU retenu sur trois jeux synthétiques typés appliqués au graphe reçu. Elle additionne le coût de préparation et la médiane des trois exécutions, transferts et synchronisation compris. Un moteur est écarté dès que sa préparation ou ses deux premiers essais excluent une amélioration. Un programme déjà compilé reste éligible à son coût réel d’accès. La qualification dispose de quatre secondes. Les sondes couvrent jusqu’à 128 étapes et 8 Mio de tenseurs, sous réserve de la mémoire temporaire du moteur et de l’enveloppe totale de 64 Mio. Les graphes portables plus grands et les tirages aléatoires restent sur CPU. Une fois les données réelles confiées à un moteur, le téléphone ne rejoue pas le calcul sur une autre cible.

La [fabrique Android](../../InfiniteGPU.MobileHardware/AndroidExecutionTargets.cs) propose les bibliothèques LiteRT ARM64 incluses dans l’installation, sur le GPU à partir de l’API 29 et sur le NPU à partir de l’API 31. Le processus Android géré consulte [les informations d’installation](https://developer.android.com/reference/android/content/pm/ApplicationInfo#nativeLibraryDir) et refuse les modules non extraits. Dans le [service isolé de l’API 37](../../InfiniteGPU.MobileKernel/KernelDevices.cs), l’adresse de son propre point d’entrée permet au [chargeur Android](https://android.googlesource.com/platform/bionic/+/main/libc/include/dlfcn.h) d’identifier la bibliothèque déjà chargée. Seul son répertoire d’installation ARM64 sert à [retrouver les modules LiteRT](https://github.com/google-ai-edge/LiteRT/blob/main/litert/DISPATCH_API.md). Aucun chemin n’est reçu du client. Une bibliothèque dans un APK, une origine inconnue ou un répertoire non reconnu exclut LiteRT. Les chemins CPU et Vulkan conservent leurs contrôles indépendants.

La présence des modules ne démontre pas la disponibilité du matériel. LiteRT doit attribuer la totalité des nœuds au type de processeur demandé. La calibration MatMul 384 vérifiée demeure obligatoire pour proposer l’accélérateur au réseau. Le service isolé doit la réussir sous son propre UID avant toute offre. Une sonde de convolution réussie seule peut donc figurer dans le diagnostic local sans rendre le NPU disponible au partage. Le fabricant ou les restrictions du processus peuvent empêcher l’accès au pilote. Vérifier chaque cible en conditions réelles après le [contrôle de l’extraction dans les APK](../../README.md#contrôler-les-apk-fractionnés-et-lextraction-des-modules-litert).

La référence CPU des baux utilise le même choix que le PC entre les noyaux C# et ONNX Runtime. Le canal valide le moteur réellement observé, y compris pour un programme qui combine les deux. Le test isolé peut sélectionner un pilote CPU NNAPI pour sa petite convolution. Cette mesure reste locale. Le [module C# ONNX Runtime 1.24.4](https://github.com/microsoft/onnxruntime/blob/v1.24.4/csharp/src/Microsoft.ML.OnnxRuntime/SessionOptions.shared.cs#L336-L343) limite son adaptateur NNAPI aux builds Android dédiés. L’assembly générique livré dans le paquet ne permet pas de l’activer. Pour proposer cette autre cible CPU au réseau, il faut encore vérifier le placement et la maîtrise des threads sur un graphe quelconque.

Le [chemin Vulkan](../../InfiniteGPU.MobileHardware/Vulkan/MatrixLayout.cs) accepte un produit de deux matrices FP32 sans lot, avec biais et activation ReLU facultatifs. Chaque dimension va de 1 à 512. Les groupes de calcul partiels restent dans les limites du tenseur. Les plafonds du profil portable s’appliquent à l’ensemble de la région. La multiplication de deux matrices carrées de dimension 384 compte 113 246 208 opérations et celle de dimension 400 atteint le plafond avant tout ajout de biais. La mesure de débit inclut les transferts et exclut la compilation. Elle ne prédit donc pas à elle seule le délai d’un travail réel.

La [convolution Vulkan](../../InfiniteGPU.MobileHardware/PhoneConvolution.cs) concerne uniquement une image FP32 mono-canal de 3 × 3, un filtre de 2 × 2, un pas de 1, sans biais ni remplissage. Les deux processus emploient désormais le même choix en fonction du graphe, avec revalidation du rendu, des résultats et du temps de transfert.

Le mode direct permet au téléphone de renvoyer les sorties au demandeur par WebRTC après écriture de la copie de référence. L’offre enregistrée, le consentement courant et la disponibilité du moteur ARM64 sont contrôlés. La négociation et l’envoi partagent une échéance de six secondes. Si le pair ne répond pas, la copie déjà stockée reste utilisable.

## Cycle de vie du partage

Le propriétaire choisit **Start sharing** dans l’application visible. Cette action suffit pour autoriser les tâches compatibles de tous les utilisateurs InfiniteGPU, sans dialogue de confirmation supplémentaire. Les anciens réglages de partage personnel sont ignorés. Les limites sont mémorisées par compte, appareil et serveur. L’autorisation de démarrer reste en mémoire pour la session courante. L’aperçu hors ligne et le diagnostic matériel ne démarrent aucun service de partage.

[AndroidSharing](AndroidSharing.cs) rattache le [service privé](SharingService.cs) au compte connecté et à la demande en cours. Seuls `Isolated` et `Connected` déclarent ce service de premier plan Android de type [`specialUse`](https://developer.android.com/develop/background-work/services/fgs/service-types). L’application peut passer en arrière-plan pendant que le service reste actif. Le système peut afficher sa propre demande de [permission de notification à partir d’Android 13](https://developer.android.com/develop/ui/views/notifications/notification-permission). En cas de refus, la notification n’apparaît pas dans le volet, même si le service continue. Le propriétaire peut toujours arrêter le partage dans l’application. La notification, lorsqu’elle est visible, permet de le faire directement sans attendre la WebView.

Le service vérifie l’éligibilité au calcul toutes les deux secondes. L’écran peut être éteint. S’il est actif, InfiniteGPU doit être visible et déverrouillé. Le partage se met en pause lorsqu’une autre application est utilisée. Le téléphone doit disposer d’une [alimentation externe stable](../../../shared/InfiniteGPU.MobileProvider/PhonePowerGuard.cs) pendant dix secondes, d’un Wi-Fi validé et non facturé au volume, d’au moins 25 % de batterie, de suffisamment de mémoire et d’une température acceptable. L’économie d’énergie doit être désactivée. Une alimentation USB convient si la batterie ne se décharge pas. Quand Android indique une charge suspendue, une mesure de courant nulle ou positive est nécessaire.

Une période de 60 secondes sans interaction est mesurée par horloge monotone. Un toucher, une saisie ou un changement d’état de l’écran interrompt le calcul et relance l’attente. Le signal du clavier virtuel reste local et ne contient aucune saisie. [SharingPower](SharingPower.cs) traite aussi le débranchement et la [perte du réseau Wi-Fi](https://developer.android.com/develop/connectivity/network-ops/reading-network-state). Le verrou CPU partiel expire après 30 secondes et peut être renouvelé après 15 secondes si les conditions le permettent. La suspension le libère et conserve le choix du propriétaire pour une reprise automatique lorsque toutes les conditions sont réunies.

Le serveur autorise le partage via `phoneSharingEnabled` dans `GET /api/auth/session`. L’hôte vérifie cette autorisation toutes les 45 secondes tant que le client ou son service est actif, et à la reprise de l’hôte. La vérification expire après 55 secondes à compter du début de la requête. Une panne temporaire suspend l’offre en attendant une nouvelle vérification. Un refus explicite ou un indicateur absent dans une réponse valide arrête le service, sans bloquer Studio. Un refus d’authentification ferme la session.

L’action **Stop sharing**, la déconnexion, le changement de compte, la fermeture de la tâche Android depuis les applications récentes ou le retrait de l’autorisation serveur imposent un nouvel ordre volontaire de démarrage. Le service utilise `stopWithTask=true` et `NotSticky`. Vérifier les scénarios de reprise et les [conditions de distribution Google Play](../../README.md#contraintes-de-google-play) avant la remise d’un paquet.

## Fichiers et extensions du pont

La WebView accepte les pièces jointes choisies par le propriétaire dans le [sélecteur de documents Android](https://developer.android.com/training/data-storage/shared/documents-files). Les entrées accessibles sont limitées aux documents individuels de taille connue sous `content://`, jusqu’à 256 Mio, en plus des restrictions du champ Studio. Les téléchargements utilisent une [entrée MediaStore en attente](https://developer.android.com/training/data-storage/shared/media) dans Téléchargements après accord natif. Un seul transfert peut être actif par compte. Le fichier est rendu visible après succès et l’échec entraîne le retrait de l’entrée. Le stockage reçoit uniquement l’URL signée à durée limitée. Le service de test doit utiliser `https://storage.<nom du serveur isolé>` avec son propre certificat et sa propre configuration CORS. Le profil isolé interdit les redirections Stripe et les URL de stockage de production.

Pour ajouter un fournisseur natif, passer à `CreateConfigured` un adaptateur `IAndroidBridgeHost` déclarant exclusivement les opérations réellement implémentées. Activer les ressources une seule fois après validation du compte. Dans `ReleaseAsync`, annuler le fournisseur, purger ses caches et libérer les fichiers temporaires. Vérifier la génération des préférences, la mémoire et le nombre de threads avant l’application du consentement. Les références de fichiers sont limitées aux artefacts de tâche et restent à autoriser pour le compte actif. L’édition d’un modèle requiert un transport natif de poignées temporaires. Python et la mise à jour Windows restent exclus.

## Solde et historique

Tous les profils Android limitent l’accès au portefeuille à la lecture de `/api/finance/summary` et de `/api/finance/ledger`. Le catalogue du pont réserve Stripe Connect à Windows. Les demandes de paiement, de rechargement et de retrait sont refusées par le client mobile, même si le compte est connecté.

## Contrôles reproductibles

Depuis la racine, avec le SDK .NET 11, la charge de travail MAUI Android et les dépendances npm du frontend installées, compiler dans un dossier dédié. Le bloc suivant utilise PowerShell. Les outils Android et Java doivent être accessibles via `ANDROID_HOME` et `JAVA_HOME`.

```powershell
pwsh -NoProfile -File mobile/BuildAndroidRtc.ps1
if ($LASTEXITCODE -ne 0) { throw 'Échec de préparation du transport direct.' }
$root = Join-Path $PWD 'output/multi-platform/arm64-isolated'
dotnet build mobile/InfiniteGPU.Mobile -c Release -m:1 --artifacts-path $root -p:MobileProfile=Isolated -p:MobileApiOrigin=https://api.mobile.test
$apk = Join-Path $root 'bin/InfiniteGPU.Mobile/release_android-arm64/com.scalerize.infinitegpu.isolated-Signed.apk'
$web = Join-Path $root 'obj/InfiniteGPU.Mobile/Release/web'
$tools = Join-Path $env:ANDROID_HOME 'build-tools/37.0.0'
$java = Join-Path $env:JAVA_HOME 'bin/java.exe'
dotnet run -c Release --project tests/InfiniteGPU.ClientBridgeTests -- --verify-apk $apk $web $tools $java "$root/verification.json"
dotnet run -c Release --project tests/InfiniteGPU.ClientBridgeTests
node --experimental-strip-types frontend/tests/bridge.contract.mjs
node --experimental-strip-types --test frontend/tests/mobile.storage.test.mjs
$env:IG_PREVIEW_DIR = $web
try {
    node frontend/tests/androidBridge.browser.mjs
} finally {
    Remove-Item Env:IG_PREVIEW_DIR
}
```

Le vérificateur compare l’inventaire et le SHA-256 de chaque ressource web de l’APK au bundle Vite. Il contrôle aussi les liens HTML, l’ABI ARM64, la signature APK v3, l’alignement ZIP et chaque segment ELF `PT_LOAD` à 16 Kio. Pour les profils en ligne, il contrôle les permissions, le caractère privé du service, son arrêt avec la tâche et la propriété descriptive de `specialUse`. Le rapport donne l’empreinte du paquet, le nombre de ressources et l’alignement minimal de chaque bibliothèque. La signature de développement confirme l’intégrité du paquet local. Une version store nécessite séparément la vérification de l’identité de signature de publication.

Le test Playwright charge le script de démarrage réel et simule le port Android ainsi que le service isolé. Il bloque le trafic externe. Sur matériel, vérifier aussi le coffre natif, le retour arrière, la rotation, les champs sensibles, les interruptions réseau et l’annulation des sélecteurs. Contrôler que la reprise ne crée aucun bail fournisseur supplémentaire.
