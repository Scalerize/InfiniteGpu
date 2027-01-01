# InfiniteGPU pour Android

L’application C# MAUI cible ARM64. Le projet reste indépendant de la solution Windows et du filtre de compilation du serveur. Le client intégré embarque la même application React que le desktop. L’aperçu local utilise la configuration Vite de test sans adresse d’API. Il ne faut pas le publier sur un canal de distribution.

## Outils dans Studio

Ouvrir un Studio configuré sur PC et choisir **Tools** pour le message à envoyer. Le téléphone orchestre les outils indépendamment du partage de calcul. Le service Android JavaScriptSandbox fournit un environnement isolé sur les appareils compatibles. Le code est indisponible si le service manque. Les recherches, lectures de pages et connexions MCP utilisent la connexion du téléphone. Dans **Settings**, ajouter sa propre clé Exa ou Brave Search via la fenêtre native. SecureStorage protège les secrets locaux. Voir [le guide du demandeur](../shared/InfiniteGPU.Tools/README.fr.md).

## Préparer le poste de développement

Utiliser le SDK .NET 11 avec la charge de travail `maui-android`, le SDK Android 37 et un JDK compatible. Exécuter les commandes depuis la racine du dépôt. Le projet ne requiert ni outil Apple ni interpréteur Python. Les chemins de sortie distincts évitent de mélanger les deux identifiants et les artefacts des builds desktop.

```powershell
dotnet workload install maui-android
npm ci --prefix frontend
dotnet build mobile/InfiniteGPU.Mobile -c Release -m:1 --artifacts-path output/multi-platform/arm64-client
```

Le produit porte l’identifiant `com.scalerize.infinitegpu`. Incrémenter `ApplicationVersion` à chaque édition Android distribuée, y compris si la version du desktop reste inchangée. Le logo de l’icône et de l’écran de démarrage provient de `landing/logo-blue.svg`. Le build adapte les deux boucles au fond blanc. La variante du site reste inchangée.

## Diagnostic matériel hors ligne

```powershell
dotnet publish mobile/InfiniteGPU.Mobile -c Release -m:1 -p:DiagnosticBuild=true --artifacts-path output/multi-platform/arm64-test
```

Installer uniquement le fichier signé de la variante `com.scalerize.infinitegpu.diagnostics` pour ce test. Son certificat local et son identifiant séparé permettent la coexistence avec le client. Vérifier la signature, les permissions, l’ABI et le SHA-256 avant de transmettre le fichier. Aucune clé de publication ni aucun certificat privé ne doit être ajouté au dépôt.

Dans **InfiniteGPU Test**, choisir **Tester ce téléphone**. Une convolution à un canal utilise la primitive C# commune. Le CPU exécute la référence ONNX Runtime. Si Android expose des pilotes NNAPI, le diagnostic compile le même calcul pour chaque pilote séparément, en FP32 puis en INT8 signé quand le pilote l’accepte. Il compare chaque résultat à `[1, 0, -2, -3]`. Une erreur est indiquée pour le pilote concerné. Le test ne relance pas le calcul ailleurs en cas d’échec.

**Copier le rapport** copie localement les résultats, le SoC, les pilotes, le niveau de batterie, l’état thermique et la mémoire PSS. Aucun résultat n’est transmis automatiquement. Les temps incluent la compilation et ne constituent pas une comparaison de débit. La présence d’un accélérateur générique ne prouve pas l’utilisation du NPU. [NNAPI](https://developer.android.com/ndk/guides/neuralnetworks) est ici une voie de diagnostic de compatibilité.

## Préparer le transfert direct

Les profils `Isolated` et `Connected` embarquent le moteur WebRTC pour Android ARM64. Installer Git, PowerShell 7, le NDK Android `27.1.12297006` et CMake `3.22.1` dans le SDK Android. La première commande compile les versions épinglées et leurs dépendances. Elle requiert un accès aux dépôts publics des bibliothèques. La seconde vérifie localement les révisions, la bibliothèque, l’ABI, les exports, l’alignement et la notice du NDK.

```powershell
pwsh -NoProfile -File mobile/BuildAndroidRtc.ps1 -Jobs 2
if ($LASTEXITCODE -ne 0) { throw 'Échec de compilation du transport direct.' }
pwsh -NoProfile -File mobile/BuildAndroidRtc.ps1 -VerifyOnly
if ($LASTEXITCODE -ne 0) { throw 'Vérification du transport direct refusée.' }
```

Le dossier `output/multi-platform/rtc-arm64` contient les sources contrôlées et le binaire. Les profils en ligne vérifient son empreinte avant assemblage. Lors de la publication, la vérification des révisions s’exécute à nouveau. L’application n’installe aucun moteur depuis le réseau. Le diagnostic matériel et l’aperçu hors ligne n’incluent pas cette bibliothèque.

## Partager un téléphone

Le partage est arrêté par défaut. Depuis l’application visible, ouvrir **Share this phone**, choisir les ressources proposées et sélectionner **Start sharing**. Cette action autorise les calculs compatibles de tous les utilisateurs InfiniteGPU. Il n’y a pas de seconde confirmation dans l’application. Les limites sont mémorisées pour ce compte et cet appareil. La session de partage doit être lancée à nouveau après un arrêt.

Le service de premier plan Android peut continuer lorsque l’écran est éteint. Il affiche **Sharing paused** ou **Sharing this phone** dans la notification lorsque le système la rend visible. **Stop sharing** arrête le service depuis la notification ou l’application. Avec Android 13 ou ultérieur, le système peut demander l’autorisation d’afficher les notifications. Un refus laisse le service fonctionner et masque sa notification dans le volet habituel. Le gestionnaire des tâches Android reste accessible. Voir les [règles Android de permission des notifications](https://developer.android.com/develop/ui/views/notifications/notification-permission).

| Événement | Conséquence attendue |
| --- | --- |
| Alimentation externe stable pendant 10 secondes, Wi-Fi validé et non facturé au volume, ressources disponibles | Le partage peut commencer après 60 secondes d’inactivité, écran éteint ou application visible et déverrouillée. Les deux délais peuvent s’écouler en parallèle. |
| Interaction, changement d’état de l’écran ou autre application au premier plan sur un écran actif | Le calcul se met en pause. InfiniteGPU ne surveille pas la saisie dans les autres applications. |
| Débranchement, décharge détectée, perte du Wi-Fi compatible, transport cellulaire même associé au Wi-Fi, surchauffe, manque de ressources, économie d’énergie, alerte de batterie faible ou niveau inférieur à 25 % | La connexion de calcul s’interrompt. Le service peut reprendre dès que toutes les conditions sont réunies et que le propriétaire souhaite toujours partager. |
| Arrêt manuel, fermeture de la tâche Android depuis les applications récentes, déconnexion du compte ou désactivation du partage par le serveur | Le service s’arrête. Le retour du réseau ou du chargeur ne réactive pas le partage. |

Un câble USB connecté au PC ne garantit pas une alimentation suffisante. Le client vérifie [la source déclarée par Android](https://developer.android.com/reference/android/os/BatteryManager#EXTRA_PLUGGED) puis le statut de la batterie et le [sens du courant net](https://developer.android.com/reference/android/os/BatteryManager#BATTERY_PROPERTY_CURRENT_NOW). Si le courant instantané manque, le client utilise le courant moyen. Un statut de décharge ou un courant négatif suspend le partage dès le relevé. Si la batterie a atteint une [limite de charge configurée](https://www.samsung.com/fr/support/galaxy-battery/battery-protection-tips/) et qu’Android indique `NotCharging`, un courant nul ou positif permet de rester éligible. Si aucune mesure de courant n’est disponible, Android doit indiquer une batterie en charge ou pleine. Le client ignore le seuil choisi par le constructeur et ne demande aucune modification des réglages.

Le [contrôle d’alimentation](../shared/InfiniteGPU.MobileProvider/PhonePowerGuard.cs) utilise une horloge monotone. Un changement de source ou une interruption de plus de cinq secondes entre deux lectures relance le délai de stabilité. Le service vérifie normalement ces conditions toutes les deux secondes. Les lectures électriques restent sur l’appareil. Vérifier les cas de décharge, de reprise et de capteurs indisponibles avec `dotnet run --project tests/InfiniteGPU.ClientBridgeTests -c Release -- --phone-policies`.

## Autoriser la WebView sur un environnement

Le document principal utilise l’[origine locale Android](https://developer.android.com/develop/ui/views/layout/webapps/load-local-content) `https://appassets.androidplatform.net`. Le projet API la déclare dans `Frontend:AllowedOrigins`. Lorsqu’un environnement remplace ce tableau, conserver cette entrée exacte, sans barre finale, en plus de l’origine desktop. Vérifier également l’origine dans la règle CORS du stockage Blob, en limitant les méthodes et en-têtes aux transferts prévus. La configuration de l’API ne modifie pas celle du stockage.

Vérifier la négociation HTTP et la connexion [WebSocket SignalR](https://learn.microsoft.com/en-us/aspnet/core/signalr/security) avec une session de test. Vérifier aussi qu’un domaine voisin est refusé. L’origine n’authentifie ni le client ni le compte. L’API vérifie toujours le jeton et les droits sur la ressource. Sur Android le pont et la WebView laissent uniquement consulter le solde et le journal. Le filtre de l’API refuse les écritures financières portant cette origine, y compris Connect. Le test `dotnet run --project tests/InfiniteGPU.DispatchTests -c Release -- --host` vérifie les origines et ces refus avec une base LocalDB et un prestataire de paiement simulé.

Le [filtre de la WebView](../shared/InfiniteGPU.ClientBridge/ClientEndpoint.cs) écarte aussi les demandes de création autonome sur le réseau, les appareils personnels et le mode mixte. Il maintient l’utilisation des Studios existants, la modification des modèles de demande et le suivi des calculs. Cette restriction appartient au client Android. Les autorisations des autres clients de l’API et les contrôles d’accès du serveur restent indépendants. Exécuter `dotnet run --project tests/InfiniteGPU.ClientBridgeTests -c Release -- --phone-policies` pour contrôler les routes WebView, les transports réseau admissibles et les règles de conditionnement.

## Essai du client intégré et du fournisseur

Le [guide du pont](InfiniteGPU.Mobile/Bridge/README.md) décrit les profils, les commandes de construction et les contrôles de signature. Le paquet `com.scalerize.infinitegpu.isolated` présente deux actions. **Tester le calcul local** crée un bail et des ressources en mémoire, vérifie le modèle et les entrées NPY, calcule la sortie et contrôle le reçu. Cette action fonctionne en mode avion. **Copier le résultat** inclut les mesures de convolution, de multiplication matricielle et l’état d’initialisation locale du moteur WebRTC. Aucun pair n’est contacté pendant cet essai. **Ouvrir l’app de test** ouvre la WebView avec le serveur HTTPS de test indiqué à la construction.

Pour l’essai sur PC et S22, utiliser un environnement de recette isolé du marché et de la facturation réels.

1. Configurer le PC et le téléphone pour atteindre la même API HTTPS sous `.test`, son WebSocket `/taskhub` et le stockage HTTPS `storage.<hôte de l’API>`. Vérifier les certificats, les politiques CORS du serveur et du stockage et le compte de test. L’origine WebView est `https://appassets.androidplatform.net`. Le serveur et le stockage doivent tous deux accepter cette origine. Éviter les contournements TLS et les jetons dans les journaux.
2. Vérifier la signature et l’empreinte sur le PC. Installer sur le S22 par transfert direct ou [ADB](https://developer.android.com/tools/adb) avec l’accord du propriétaire. Le test local peut être lancé avant toute connexion. Comparer les quatre valeurs, la taille et l’empreinte du résultat à celles du guide.
3. Ouvrir le client de test. Vérifier connexion et reprise de session, icône du téléphone dans **My Devices**, mémoire, stockage et calibrations. Une mesure de présence du GPU ou de son débit est indépendante de la mise à disposition de ce moteur. Un accélérateur NNAPI de type générique peut être un DSP. L’étiquette NPU exige une exécution validée sur une cible dédiée.
4. Vérifier que le partage est arrêté et qu’un compte sans autorisation serveur ne peut recevoir aucun bail. Activer l’autorisation sur l’API de test. Lancer le partage avec des limites réduites, téléphone branché sur un Wi-Fi non facturé au volume. Contrôler le démarrage sans confirmation de l’application et la présence du service. Laisser l’écran s’éteindre puis attendre 60 secondes sans interaction. Le serveur v6 doit enregistrer un seul fournisseur de régions portables FP32. L’observateur du tableau de bord ne doit jamais prendre de bail.
5. Depuis un PC utilisant un second compte de test, envoyer une petite région FP32 puis une région avec des indices entiers en mode réseau avec placement automatique. Rendre temporairement le PC indisponible comme fournisseur pour identifier sans ambiguïté le téléphone. Vérifier l’identifiant du bail, le placement effectif CPU, GPU ou NPU, le résultat, l’absence de double exécution et le retour à l’état disponible. Réactiver le PC puis vérifier les placements mixtes. Contrôler qu’une tâche incompatible est orientée ailleurs ou refusée. Vérifier aussi les deux phases d’un entraînement piloté par le PC et une sélection qui renvoie zéro élément.
6. Dans un Studio existant, envoyer une question puis une pièce jointe autorisée. Tester l’annulation du sélecteur, une pièce trop lourde, la reprise de conversation et le signalement. Contrôler le téléchargement d’un résultat et son annulation. Vérifier l’absence de création de tâche, de modèle de requête et de Studio ainsi que l’accès au solde et à l’historique sans paiement ni retrait.
7. Pendant un calcul, ouvrir une autre application, éteindre puis rallumer l’écran, perdre le Wi-Fi et débrancher le chargeur. Pour chaque pause, contrôler la récupération du bail côté serveur, l’absence de double règlement et la reprise lorsque toutes les conditions reviennent. Vérifier que le délai de veille de l’écran reste inchangé.
8. Arrêter le partage depuis la notification puis depuis l’application. Refaire l’essai sur Android 13 ou ultérieur avec les notifications refusées. Tester séparément la fermeture de la tâche Android, la déconnexion, l’expiration de session et le changement de compte. Après chaque arrêt, vérifier qu’aucun nouveau bail n’est demandé avant une activation volontaire.
9. Désactiver `phoneSharingEnabled` sur l’API de test. Vérifier l’arrêt du service sous une minute avec le serveur joignable, sans bloquer Studio, puis l’absence de reprise spontanée lorsque l’autorisation est rétablie. Tester aussi la demande de suppression du compte. Après mise à niveau, confirmer que les anciens choix de partage personnel ne lancent aucun calcul. Archiver uniquement des résultats expurgés de tout jeton, URL signée, identifiant de session ou contenu privé.

**Contrôle du placement et du transport.** Refaire le test de calcul avec les deux cases décochées. Le bail doit alors rester sur le CPU et les sorties transiter par le stockage sans négociation de pair. Autoriser les accélérateurs, attendre la calibration puis comparer l’offre, les droits du bail et le placement effectivement remonté. Une sonde trop lente, inexacte ou indisponible doit laisser le travail au CPU. Activer ensuite le transfert direct, contrôler l’acquittement final sur le demandeur, puis interrompre la connexion de pair et vérifier la récupération du même résultat depuis le stockage. Le suivi doit montrer un seul reçu et un seul règlement.

**Interruption et reprise.** `dotnet run --project tests/InfiniteGPU.ClientBridgeTests -c Release -- --phone-kernel` couvre le retrait du fournisseur pendant un téléchargement sur une connexion SignalR locale. La confirmation du bail par le serveur précède tout téléchargement après reconnexion. Un bail expiré doit être refusé avant le transfert. Une nouvelle affectation du même calcul doit produire un seul envoi de résultat malgré les notifications répétées. Le test vérifie aussi l’annulation de l’enregistrement d’un fichier à la déconnexion du compte. Contrôler séparément sur matériel la fermeture brutale de l’application, l’expiration effective du bail et l’unicité du règlement côté serveur.

## Données annoncées et résultats

Le compte reçoit les mesures disponibles pour la carte matérielle, avec la date de calibration, les débits de calcul, les noms de cibles et les ressources libres et totales. L’offre de partage associe à l’identifiant d’installation le type de téléphone, Android, les moteurs admissibles, le nombre de threads autorisé, les plafonds de mémoire et de stockage, le tarif minimal et la disponibilité du transfert direct. Une mesure affichée dans le tableau de bord n’autorise pas à elle seule une exécution. Un GPU ou NPU proposé pour un bail doit également avoir reçu l’autorisation du propriétaire et du serveur. L’enveloppe GPU de 64 Mio est comprise dans la RAM partagée.

Le vérificateur des APK en ligne et de l’AAB contrôle les permissions réseau, la permission privée des récepteurs AndroidX, les quatre permissions du service de partage et l’accès au réseau local décrit ci-dessous. La [fusion du manifeste](https://developer.android.com/build/manage-manifests) retire les permissions biométriques transitives dont le client n’a pas besoin. Le coffre de session utilise [SecureStorage de MAUI](https://learn.microsoft.com/en-us/dotnet/maui/platform-integration/storage/secure-storage?view=net-maui-10.0).

Avant de déléguer une région, tenir compte des données confiées au fournisseur. Son appareil reçoit le graphe de calcul et les tenseurs numériques nécessaires, qui peuvent inclure des poids ou des représentations des entrées du demandeur. Le moteur C# embarqué vérifie le graphe, reconstruit uniquement les opérations admises et limite les ressources avant l’exécution native. Le bénéficiaire du calcul doit être autorisé à confier ces données à un autre appareil. La conversion en tenseurs ne garantit pas leur anonymat.

Le téléphone dépose la sortie NPY de référence dans le stockage associé au bail. Il retourne la référence de ce fichier, son empreinte, le placement, le temps de calcul et les volumes de mémoire au service. Si le propriétaire a autorisé le transfert direct et que la négociation réussit, le même fichier est aussi envoyé au demandeur via WebRTC. Les deux pairs échangent alors des informations de connexion, y compris les adresses de réseau candidates. La copie de référence reste accessible au demandeur si le lien direct échoue. Le client mobile ne propose aucun paiement ni retrait.

## Isolation du calcul tiers

Le téléphone traite un calcul à la fois. Le PC traduit le modèle en opérations C# communes. Le profil `region-ir-v3` transmet les opérations et les propriétés nécessaires au calcul. Il conserve les types, les dimensions, les arguments répétés et la phase. Le PC et le téléphone [relisent le même programme](../compute/InfiniteGPU.Formats.Onnx/RegionModel.Transfer.cs) et reconstruisent localement les constantes dérivées et le graphe natif. Les noyaux C# utilisent [leur format canonique](../compute/InfiniteGPU.Formats.Onnx/RegionModel.Cpu.cs). Une signature du catalogue peut produire plusieurs opérations. Certaines restent sur le PC, par exemple la lecture de propriétés du modèle Python.

Chaque appareil vérifie le [budget de la région](../shared/InfiniteGPU.ModelContracts/RegionProgramLimits.cs) et les restrictions propres à ses pilotes. Les entrées ont une forme déterminée pour chaque appel. Pour les sorties de taille variable, le moteur vérifie l’axe, la borne et les dimensions liées avant l’envoi des fichiers NPY. Les types acceptés dépendent des opérations. Ils comprennent les nombres FP32 et FP64, les entiers signés de 8, 32 et 64 bits, les octets non signés, les booléens, les complexes FP32 et les tenseurs quantifiés avec leurs paramètres.

Un appareil qui a validé les deux phases de calcul peut recevoir une région de propagation avant ou arrière. Le PC pilote l’entraînement et conserve la mise à jour des poids et les points de reprise. Le téléphone reçoit les tenseurs du bloc sélectionné et les autorisations du bail. Le moteur reste séparé des fichiers, du compte et du réseau. Les accélérateurs automatiques ne changent pas le tarif CPU du bail mobile.

À partir d’Android 17, le client lie exclusivement [le service natif](InfiniteGPU.MobileKernel/KernelService.cs) sans composant Java, sans MAUI et sans compte. Android attribue un UID distinct au [service isolé de niveau 37](https://developer.android.com/reference/android/content/pm/ServiceInfo#FLAG_NATIVE_SERVICE). Les propriétés du manifeste désignent la bibliothèque C# NativeAOT et le [point d’entrée du NDK](https://developer.android.com/ndk/reference/group/native-service). Si la liaison échoue, l’appareil ne s’inscrit pas comme fournisseur. Il ne revient pas au niveau de protection des versions précédentes.

Sur Android 11 à 16, Android lance `KernelService` dans le processus privé `:kernel` et [retire la permission Internet à ce seul processus](https://developer.android.com/develop/connectivity/network-ops/managing). Sur les deux parcours, le service est inaccessible aux autres applications. Il tente de créer des sockets TCP et UDP en IPv4 et IPv6 sans établir de connexion. Il refuse la liaison si l’accès réseau subsiste. Avant d’annoncer ses ressources, le client vérifie une addition, un sinus et une comparaison de bout en bout, ainsi que l’exécution effective sur le CPU. L’arrêt du processus annule l’inscription concernée. Les régions tierces ne sont jamais rejouées dans le processus de l’interface.

La requête Binder se limite à 512 octets, avec deux descripteurs de [tubes anonymes](https://developer.android.com/reference/android/os/ParcelFileDescriptor#createPipe()). Les tenseurs dépassent parfois la [capacité de Binder](https://developer.android.com/reference/android/os/TransactionTooLargeException). Chaque échange a son propre identifiant et ses propres tubes. Le moteur vérifie l’UID, le PID de l’appelant et la forme des messages. Il reconstruit le graphe, recalcule les tailles et vérifie les quotas. Le client vérifie tous les résultats avant le premier envoi. Le calcul dispose de 30 secondes dans une échéance globale de deux minutes. Une annulation ou une échéance dépassée ferme la liaison. Un moteur bloqué peut arrêter son propre processus.

Sur Android 17, chaque liaison possède un défi aléatoire et un seul couple UID et PID autorisé. Le service vérifie l’identité effective de l’appelant via [Binder NDK](https://developer.android.com/ndk/reference/group/ndk-binder). Les deux descripteurs doivent viser des tubes anonymes distincts, bloquants et orientés dans le sens attendu. Un minuteur indépendant arrête ce seul processus après quatre secondes de grâce si une lecture ou un pilote reste bloqué. Chaque cible GPU ou NPU doit de nouveau réussir la calibration matricielle dans cet UID avant d’être annoncée. L’essai utilise des données produites localement sur autorisation du propriétaire, sans chemin de pilote provenant de la demande. Les appareils qui n’ont pas accès au matériel depuis le service isolé restent admissibles sur CPU si celui-ci est vérifié.

**Limites de sécurité.** Sur Android 11 à 16, le processus partage encore l’UID de l’application. Un code compromis garderait potentiellement accès aux fichiers privés et aux clés de cet UID. L’amorçage .NET 11 via l’environnement Java a échoué avant la liaison dans les essais avec UID distinct sous Android 14, avec et sans MAUI. Sur tous les appareils, les allocations des pilotes restent estimées. Le service ne reçoit aucun chemin, identifiant de compte, jeton, URL ou code de tiers. L’option de test local du profil `Isolated` utilise une région fixe en mémoire et ne qualifie pas le traitement des baux de tiers.

Les profils `Connected` et `Isolated` embarquent `libig_region_kernel.so`. La [cible de compilation](InfiniteGPU.Mobile/Bridge/Kernel/IsolatedKernel.targets) utilise le NDK 27.1.12297006 du SDK Android et [la bibliothèque partagée Bionic de .NET](https://github.com/dotnet/runtime/blob/main/src/coreclr/nativeaot/docs/android-bionic.md). Sous Windows, cette compilation utilise l’éditeur de liens croisé du NDK, hors du support général de [compilation NativeAOT entre systèmes](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/cross-compile). L’exception se limite à cette bibliothèque pour les deux architectures Bionic 64 bits. Contrôler l’export `ANativeService_onCreate`, les segments de 16 Kio et la présence de la bibliothèque dans le paquet ARM64. Les profils hors ligne et de diagnostic matériel ne l’incluent pas.

## Contraintes de Google Play

Le [dossier de préparation Google Play](google-play.fr.md) regroupe les textes français et anglais, le scénario de revue et les vérifications de confidentialité et de classification.

Pour la [fiche Sécurité des données](https://support.google.com/googleplay/android-developer/answer/10787469?hl=fr), recenser les identifiants de compte et d’installation, mesures matérielles, historiques, conversations, pièces jointes, signalements, résultats et adresses réseau. Distinguer les données du service, celles communiquées aux autres participants, les opérations réalisées à la demande de l’utilisateur et les informations qui restent dans le téléphone. Vérifier les finalités, durées de conservation, partenaires et modalités de suppression avec l’exploitant avant d’envoyer la déclaration. Confirmer que le consentement au partage et l’avertissement d’exposition des adresses IP sont lisibles sur l’appareil cible.

Le [manifeste du partage](InfiniteGPU.Mobile/Bridge/SharingService.xml) déclare `FOREGROUND_SERVICE`, `FOREGROUND_SERVICE_SPECIAL_USE`, `POST_NOTIFICATIONS` et `WAKE_LOCK`. Le service privé `com.scalerize.infinitegpu.SharingService` s’arrête avec la tâche Android. Le [type Android `specialUse`](https://developer.android.com/develop/background-work/services/fgs/service-types) est réservé aux usages légitimes qui ne correspondent à aucun autre type. La propriété `android.app.PROPERTY_SPECIAL_USE_FGS_SUBTYPE` explique le partage lancé par le propriétaire, soumis à des limites de calcul, sur chargeur et Wi-Fi non facturé au volume. Le verrou CPU partiel est temporaire et libéré en pause. Le service laisse l’écran s’éteindre. L’application ne demande aucune exemption d’économie d’énergie.

Sur Android 17 et les versions suivantes, le partage avec transfert direct utilise aussi [`ACCESS_LOCAL_NETWORK`](https://developer.android.com/privacy-and-security/local-network-permission) pour que les deux appareils puissent communiquer sur le même réseau. Le système peut demander ce droit au démarrage du partage avec l’option Direct active ou lors de son activation pendant le partage. Le client attend la fin d’une éventuelle demande de notification et vérifie que la même session est encore au premier plan. La demande concerne uniquement le profil de partage en réseau. Enregistrer ses préférences sans activer le partage ne la déclenche pas.

Un refus ne désactive ni les calculs ni le stockage normal des résultats. Le client limite alors le transfert direct à une adresse IPv6 publique de la connexion Wi-Fi active et à des candidats publics compatibles. Sans chemin autorisé, le demandeur récupère la copie déposée sur le service de stockage. La perte d’autorisation ou le changement d’adresse invalide le canal en cours. Les contrôles suivants consultent l’état système sans redemander le droit à chaque reconnexion.

**Avant toute soumission**, vérifier que ce mode de partage satisfait les [critères Google Play relatifs aux appareils et réseaux](https://support.google.com/googleplay/android-developer/answer/9888379?hl=en). Le partage doit apporter un bénéfice central à l’utilisateur, être demandé ou perceptible, pouvoir être arrêté et rester limité à la durée nécessaire. Il faut justifier le préjudice concret d’un report ou d’une interruption par le système. La capacité du fournisseur à se mettre en pause et à reprendre rend cette justification particulièrement importante. La présence d’une notification ou la déclaration de `specialUse` ne garantit pas l’acceptation.

Mesurer séparément la durée du service, l’attente sans travail, le calcul et le verrou CPU. [SharingPower](InfiniteGPU.Mobile/Bridge/SharingPower.cs) demande un verrou partiel de 30 secondes renouvelable après 15 secondes quand le téléphone est disponible, y compris entre deux affectations. Le cumul peut donc dépasser largement 30 secondes. Contrôler sa libération à la pause et à l’arrêt. [Android vitals](https://developer.android.com/google/play/vitals/excessive-wakelock) surveille notamment le cumul de deux heures sur 24 heures en arrière-plan ou en service de premier plan. Documenter les durées sur batterie et sur chargeur. Si l’attente prolongée ne peut être justifiée, revoir le service avant de proposer cette version.

Pour une application ciblant Android 14 ou ultérieur, Frank doit préparer la [déclaration de service de premier plan dans Play Console](https://support.google.com/googleplay/android-developer/answer/13392821?hl=en). Dans **Contenu de l’application**, expliquer la fonctionnalité, le type choisi et son cas d’usage, l’effet d’un report ou d’une interruption et les limites énergétiques. Joindre un lien vers une vidéo montrant le lancement volontaire depuis l’application, la notification, les pauses et l’arrêt par le propriétaire. Vérifier ces parcours sur le paquet destiné à la revue. L’essai du calcul local ne valide ni le service en arrière-plan ni sa conformité.

Le [règlement sur les appareils et réseaux](https://support.google.com/googleplay/android-developer/answer/16559646?hl=fr) encadre les accès autorisés, les mises à jour et le téléchargement de code exécutable. Les pilotes proviennent du système ou de la distribution signée. Les modèles distants du profil portable sont reconstruits à partir d’opérations approuvées et d’entrées numériques bornées. Refuser les extensions natives externes, les programmes arbitraires et le minage de cryptomonnaies conformément aux [règles du programme](https://support.google.com/googleplay/android-developer/answer/18977446). La version Play utilise le canal de mise à jour Play. Examiner à nouveau ces règles et fournir à l’équipe de validation un accès de recette restreint avant la soumission.

## ABI, notices et pages de mémoire

Le profil ARM64 actuel cible Android API 37 et prend en charge les appareils à partir de l’API 28. Les pilotes NNAPI séparés requièrent l’API 29 et la mise à disposition de ressources l’API 30. Vérifier la [cible exigée par Google Play](https://developer.android.com/google/play/requirements/target-sdk) au moment de la remise. Le rapport du vérificateur fait foi pour le contenu exact d’un paquet.

Le client réutilise la liaison C# du moteur commun. [Native.targets](InfiniteGPU.Mobile/OnnxRuntime/Native.targets) récupère la version Android 1.32.0 dans NuGet et vérifie les empreintes de l’archive et du moteur de l’architecture choisie. Seule la bibliothèque native C est chargée. Les processus MAUI et le service natif isolé désactivent la [télémétrie du moteur](https://github.com/microsoft/onnxruntime/blob/v1.32.0/docs/Privacy.md) avant son initialisation. La vérification des paquets contrôle les bibliothèques, les licences et l’absence du fournisseur Java d’initialisation.

Pour les multiplications et convolutions compatibles, la bibliothèque ARM64 inclut des noyaux [KleidiAI](https://onnxruntime.ai/docs/performance/kleidiai/) spécialisés, dont des variantes SME2. Le choix du noyau dépend du processeur, du système et des entrées. Une mesure CPU reste attribuée au CPU. Un résultat sur GPU ou NPU requiert une exécution confirmée sur ce périphérique.

| Composants ARM64 du client intégré | Bibliothèques |
| --- | --- |
| Moteur ONNX Runtime 1.32.0 | `libonnxruntime.so` |
| Hôte .NET et stockage des assemblies | `libcoreclr.so`, `libclrjit.so`, `libassembly-store.so`, `libmonodroid.so`, `libxamarin-app.so` |
| Services .NET | `libSystem.Native.so`, `libSystem.Globalization.Native.so`, `libSystem.IO.Compression.Native.so`, `libSystem.Security.Cryptography.Native.Android.so` |
| LiteRT 2.5.0 | `libLiteRt.so`, `libLiteRtClGlAccelerator.so` |
| LiteRT pour Google Tensor, MediaTek et Qualcomm | Trois paires de bibliothèques `libLiteRtCompilerPlugin_*.so` et `libLiteRtDispatch_*.so` |
| Transfert direct en ligne | `libdatachannel.so` 0.24.9, libjuice, plog, usrsctp, Mbed TLS 3.6.8 et runtime C++ liés statiquement |
| Pilotes système facultatifs | `libvulkan.so` et `libneuralnetworks.so` sont chargées depuis Android |

Conserver les avis d’ONNX Runtime et de ses dépendances, de MAUI, de la liaison AndroidX WebKit, de Vortice.Vulkan, de LiteRT et ses fournisseurs, de Google.FlatBuffers et des schémas d’opérateurs dans `assets/licenses/`. Pour le transfert direct, contrôler la [notice des sources](InfiniteGPU.Mobile/WebRTC/NOTICE.txt), les licences de [libdatachannel](https://github.com/paullouisageneau/libdatachannel/blob/v0.24.9/LICENSE), de [Mbed TLS](https://github.com/Mbed-TLS/mbedtls/blob/mbedtls-3.6.8/LICENSE), de [DataChannelDotnet](https://www.nuget.org/packages/DataChannelDotnet/1.3.1), des dépendances et du NDK. Le vérificateur enregistre les empreintes des fichiers présents. Examiner aussi les licences du frontend, des dépendances transitives et de tout nouveau moteur. Répéter ce contrôle après modification des versions. L’inventaire technique ne remplace pas la revue de conformité.

Les cinq archives Google Maven de [LiteRT](https://ai.google.dev/edge/litert) sont épinglées par SHA-256 dans [LiteRT.targets](InfiniteGPU.Mobile/LiteRT/LiteRT.targets). La compilation extrait les binaires ARM64, manifestes et avis. Elle ignore les fichiers Java. Pour une compilation avec cache local, indiquer `-p:LiteRtArchives=CHEMIN_ABSOLU` vers les cinq fichiers `<identifiant>.aar`, sans numéro de version dans le nom. Le contrôle de chaque empreinte reste obligatoire. La compilation échoue en cas de donnée altérée.

Android extrait les bibliothèques signées dans `ApplicationInfo.NativeLibraryDir`. Les pilotes système sont déclarés [facultatifs](https://developer.android.com/guide/topics/manifest/uses-native-library-element). Le client ne télécharge aucun pilote et ne reçoit aucun chemin de bibliothèque d’un autre appareil. Le service sous UID isolé ne dispose que de son propre environnement de chargement.

La [documentation LiteRT sur les NPU](https://developers.google.com/edge/litert/next/npu) distingue les modules Maven des bibliothèques propres aux constructeurs. Le client peut essayer le NPU LiteRT à partir d’Android 12 ARM64. Les versions antérieures conservent leurs calculs compatibles. La présence d’un module de compilation ou de distribution dans l’APK ne vaut pas preuve de placement.

| Plateforme | Prérequis pour les régions produites localement |
|---|---|
| [Qualcomm AI Engine Direct](https://developers.google.com/edge/litert/next/qualcomm) | La compilation sur le téléphone dépend du pilote et des bibliothèques QNN compatibles, notamment `libQnnHtp.so` et `libQnnSystem.so`. Le SDK constructeur ne fait pas partie de cette distribution. |
| [MediaTek NeuroPilot](https://developers.google.com/edge/litert/next/mediatek) | La compilation à la demande exige les composants Neuron appropriés à la puce. Une bibliothèque indisponible dans le processus concerné interdit de conclure à un placement. |
| [Google Tensor](https://developers.google.com/edge/litert/next/tensor-sdk) | La voie documentée repose sur la précompilation. Elle ne fournit pas de garantie pour la compilation locale de graphes dynamiques. |
| [Samsung Exynos AI LiteCore](https://developers.google.com/edge/litert/next/samsung) | La documentation cite les Exynos 2500 et 2600. Google ne distribue pas de module Samsung précompilé dans ces archives. Ce chemin ne permet pas de qualifier l’Exynos 2200 du S22. |

Pour Snapdragon, [ONNX Runtime distingue QNN GPU et QNN HTP](https://onnxruntime.ai/docs/execution-providers/QNN-ExecutionProvider.html). La voie GPU accepte le FP32, mais exige une intégration QNN Android et `libQnnGpu.so`, absentes du paquet actuel. Le client essaie Vulkan et LiteRT pour le GPU. La voie HTP documentée pour MatMul utilise des entrées quantifiées. Le fournisseur mobile ne quantifie jamais une région FP32 à la volée. Il vérifie uniquement les périphériques NPU déjà enregistrés auprès d’ORT, avec repli CPU désactivé, et évalue LiteRT séparément.

Après compilation, contrôler séparément les huit bibliothèques LiteRT, les avis et les déclarations du manifeste fusionné. Remplacer le répertoire d’artefacts par celui du build concerné.

```powershell
$base = 'output/multi-platform/arm64-client/obj/InfiniteGPU.Mobile'
dotnet run -c Release --project tests/InfiniteGPU.ClientBridgeTests -- --verify-litert `
  "$base/litert/2.5.0" "$base/release_android-arm64/android/AndroidManifest.xml" "$base/litert.verification.json"
```

### Vérifier une région entière

Dans le client de test Isolated, lancer le calcul local puis copier le résultat. Si le budget et les pilotes le permettent, le rapport inclut aussi un produit matriciel FP32 de dimensions 24 × 16 et 16 × 32, un biais de 32 éléments et une activation ReLU. Quatre essais avec des nombres positifs et négatifs vérifient les 768 sorties, l’intégrité des entrées et la cible réellement observée à chaque passage. Le rapport sépare la compilation, le premier calcul et la médiane des trois passages suivants. Le temps de calcul inclut les transferts et la synchronisation du moteur. L’échec de cette sonde ne retire pas les capacités prouvées indépendamment sur d’autres graphes. Une réussite ne donne aucune autorisation de partage.

À chaque affectation, le téléphone vérifie les moteurs annoncés, l’autorisation du propriétaire et les droits du bail. Le profil `region-ir-v3` borne une région à 128 étapes, 128 millions d’opérations scalaires et 32 Mio de tenseurs. Pour comparer des accélérateurs, le téléphone réserve au plus 64 Mio en mémoire partagée. Il compte huit fois la taille cumulée des tenseurs pour les essais, les données réelles et les copies. Il reste donc au plus 8 Mio de tenseurs admissibles, et moins si les programmes ou les convolutions demandent de la mémoire de travail. Le délai de qualification est de quatre secondes.

Les formes admissibles sont vérifiées séparément pour chaque moteur. Vulkan vérifie la géométrie exacte de la convolution ou du produit matriciel. LiteRT accepte pour examen les graphes statiques sans tirages aléatoires dont les tenseurs FP32 ou booléens ont au plus quatre dimensions. L’encodage et la délégation au pilote restent à vérifier. Si aucun candidat ne reste, le téléphone exécute directement sur CPU.

Le moteur CPU de référence puis les candidats restants sont évalués sur le même graphe, la même phase et trois jeux d’entrées synthétiques. Pour être retenu, un candidat doit préserver les entrées, produire les trois résultats exacts sur la cible attendue et battre le meilleur coût déjà mesuré. Ce coût additionne la préparation et la médiane des trois durées d’exécution, copies et synchronisation comprises. Les essais suivants peuvent être omis dès que la préparation seule, ou la préparation et le plus rapide des deux premiers essais, atteignent ce coût.

Chaque bail porte sur un calcul. Si le programme est déjà compilé dans la session privée du moteur, seul son temps d’accès réel compte comme préparation. Un refus à froid ne bloque pas un nouvel essai. La comparaison ne prédit pas le gain total du premier appel, car les sondes prennent elles-mêmes du temps. Le CPU reste disponible pour les régions admises hors du périmètre de comparaison. Une fois les entrées réelles soumises, aucun autre moteur ne rejoue le calcul.

Une identification Vulkan tardive ou modifiée invalide les anciennes mesures. Une seule sonde s’exécute à la fois, si le budget le permet. L’UID isolé conserve ses propres résultats uniquement pour la connexion courante. Il les retire après un changement d’autorisation, de cible ou d’étalonnage. La prochaine mesure attend une période d’inactivité, sans être déclenchée par la réception d’un calcul.

Vulkan traite en une seule passe un produit matriciel FP32 de rang deux, éventuellement suivi d’un biais et de ReLU, avec une seule sortie finale. Chaque dimension peut aller de 1 à 512, sous réserve des limites du profil. Le biais peut être scalaire, par ligne, par colonne ou par élément. Le module produit par le code C# protège les bords des groupes de calcul partiels. LiteRT et les fournisseurs ORT autorisés peuvent accepter d’autres enchaînements si la totalité de la région est déléguée à la cible vérifiée.

Pour les contrôles locaux sans téléphone, exécuter `dotnet run -c Release --project tests/InfiniteGPU.ClientBridgeTests -- --phone-matrix`. Pour vérifier sur un GPU physique Vulkan, définir aussi `IG_VERIFY_VULKAN=1` et `IG_SPIRV_VAL` avec le chemin absolu de `spirv-val` du NDK. Pour le contrôle LiteRT CPU, rendre disponible la bibliothèque native de test compatible avec le système hôte et lancer `dotnet run -c Release --project tests/InfiniteGPU.LiteRTTests -- --native`. Ces contrôles ne qualifient aucun pilote Android sur matériel réel.

Chaque version doit satisfaire les [exigences de pages de 16 Kio d’Android](https://developer.android.com/guide/practices/page-sizes). Vérifier chaque segment `PT_LOAD`, la configuration de l’AAB et chaque APK dérivé avec `zipalign -c -P 16 -v 4 fichier.apk`. Pour les bibliothèques compressées, Android extrait les fichiers à l’installation avec `extractNativeLibs=true`. Ce mode consomme davantage de stockage. Le drapeau `PAGE_ALIGNMENT_16K` concerne l’alignement ZIP des bibliothèques non compressées. Dans tous les cas, tester le démarrage, le calcul et les pilotes sur un appareil ou émulateur configuré pour 16 Kio. Vérifier que `adb -s SERIAL_AUTORISÉ shell getconf PAGE_SIZE` renvoie `16384`. Les contrôles statiques seuls ne démontrent pas ce démarrage.

### Contrôler les APK fractionnés et l’extraction des modules LiteRT

LiteRT recherche ses modules installés dans `ApplicationInfo.NativeLibraryDir`. Le [manifeste](InfiniteGPU.Mobile/LiteRT/Runtime.xml) exige l’extraction des bibliothèques signées. Pour que ce choix s’applique aussi aux APK fractionnés, [AndroidBundleConfigurationFile](https://learn.microsoft.com/dotnet/android/building-apps/build-properties#androidbundleconfigurationfile) transmet à bundletool la [configuration Android du projet](InfiniteGPU.Mobile/LiteRT/BundleConfig.json). Elle désactive explicitement [l’optimisation de décompression des bibliothèques](https://github.com/google/bundletool/blob/1.18.3/src/main/proto/config.proto#L175-L192). Sans cette indication, un APK universel avec extraction peut donner une variante fractionnée sans extraction. Le rapport `dump config` sérialise parfois l’option en objet vide, car Protobuf omet la valeur booléenne par défaut `false`. L’absence de l’objet entier doit faire échouer le contrôle.

Pour une vérification locale reproductible, utiliser un répertoire neuf et [bundletool](https://developer.android.com/tools/bundletool) avec le SDK Android et un certificat de développement déjà installé. Cette commande génère un jeu ciblé pour un appareil théorique Android 16 ARM64 à 420 dpi, sans utiliser ADB. Indiquer l’empreinte publique du certificat local de test dans `INFINITEGPU_TEST_CERT_SHA256`, sans séparateurs. Ce certificat peut différer de celui du bundle intermédiaire. Ne pas utiliser la clé d’importation pour les APK de test.

```powershell
$ErrorActionPreference = 'Stop'
$work = New-Item 'output/multi-platform/verify-android-splits' -ItemType Directory
$bundle = (Resolve-Path 'output/multi-platform/release-handoff/android/InfiniteGPU-Android-2.0.0.0-unsigned.aab').Path
$tools = Join-Path $env:ANDROID_HOME 'build-tools/37.0.0'
$spec = Join-Path $work.FullName 'device-spec.json'
$set = Join-Path $work.FullName 'test.apks'
@{ supportedAbis = @('arm64-v8a')
   supportedLocales = @('fr-FR', 'en-US')
   screenDensity = 420
   sdkVersion = 36 } | ConvertTo-Json | Set-Content $spec -Encoding utf8NoBOM
& "$env:JAVA_HOME/bin/java" -jar $env:ANDROID_BUNDLETOOL build-apks `
  "--bundle=$bundle" "--output=$set" "--device-spec=$spec" "--aapt2=$tools/aapt2.exe" --max-threads=1
if ($LASTEXITCODE -ne 0) { throw 'Échec de dérivation des APK.' }
dotnet run -c Release --project tests/InfiniteGPU.ClientBridgeTests -- --verify-play-splits `
  $bundle $set $tools $env:JAVA_HOME $env:ANDROID_BUNDLETOOL $env:INFINITEGPU_TEST_CERT_SHA256 `
  (Join-Path $work.FullName 'verification-splits.json')
if ($LASTEXITCODE -ne 0) { throw 'Vérification des APK refusée.' }
```

Le vérificateur contrôle chaque signature v3, l’identité et le code de version, l’alignement ZIP, les permissions et l’extraction dans le module de base. Il vérifie la compression des bibliothèques du module ARM64 et compare les empreintes des fichiers DEX, des ressources sous `assets` et des bibliothèques à l’AAB. Le niveau Android minimal d’une variante ciblée peut être supérieur au minimum du bundle. Conserver la description d’appareil et le rapport avec chaque série d’essais. Restent à vérifier sur la piste retenue l’installation réelle et l’exécution des modules pris en charge par l’appareil.

## Préparer l’AAB pour Frank

Choisir un code de version strictement supérieur aux codes déjà distribués. Vérifier l’identifiant `com.scalerize.infinitegpu` et le certificat public de la **clé d’importation** configurée dans Play Console. [Play App Signing](https://developer.android.com/studio/publish/app-signing) distingue cette clé de la clé de signature des installations. Conserver le magasin de clés, ses sauvegardes et les fichiers de mots de passe dans le coffre de publication, en dehors du dépôt et du dossier de sortie. Restreindre les droits aux seuls comptes de publication. Ne transmettre aucune valeur secrète en argument, dans les propriétés du projet ou dans une trace MSBuild.

### Signer la copie non signée déjà vérifiée

Le dossier local `output/multi-platform/release-handoff/android/` distingue l’AAB non signé de l’APK de test signé en développement. Aucun des deux ne peut être importé tel quel sur Google Play. Contrôler `SHA256SUMS.txt` et confirmer les empreintes avec la remise d’origine. Pour la version 2.0.0.0, vérifier que le code `2000000` est disponible. Si le code a déjà servi, reconstruire avec un code supérieur et reprendre les vérifications.

Frank peut [signer l’AAB avec jarsigner](https://developer.android.com/tools/bundletool) depuis une session privée. Utiliser un répertoire de sortie neuf hors du dépôt, garder le dossier Web de cette même compilation et saisir les mots de passe aux invites du JDK. Fournir l’empreinte publique du certificat d’importation depuis une source de confiance indépendante du paquet, sur 64 chiffres hexadécimaux sans séparateurs. Exécuter depuis la racine du dépôt.

```powershell
$ErrorActionPreference = 'Stop'
$package = 'output/multi-platform/release-handoff/android'
$unsigned = Join-Path $package 'InfiniteGPU-Android-2.0.0.0-unsigned.aab'
$web = 'output/multi-platform/arm64-connected-native/obj/InfiniteGPU.Mobile/Release/web'
$signed = Join-Path $env:INFINITEGPU_ANDROID_OUTPUT 'InfiniteGPU-Android-2.0.0.0-upload.aab'
$report = Join-Path $env:INFINITEGPU_ANDROID_OUTPUT 'verification-upload.json'
if ((Test-Path $signed) -or (Test-Path $report)) { throw 'Choisir un nouveau répertoire privé.' }
if ((Get-FileHash $unsigned).Hash -ne $env:INFINITEGPU_UNSIGNED_AAB_SHA256) { throw 'Empreinte AAB inattendue.' }
if (!(Test-Path (Join-Path $web 'index.html'))) { throw 'Retrouver les fichiers Web du même build.' }
& "$env:JAVA_HOME/bin/jarsigner" -keystore $env:INFINITEGPU_UPLOAD_STORE -signedjar $signed $unsigned $env:INFINITEGPU_UPLOAD_ALIAS
if ($LASTEXITCODE -ne 0) { throw 'Échec de signature.' }
dotnet run -c Release --project tests/InfiniteGPU.ClientBridgeTests -- --verify-aab `
  $signed $web $env:ANDROID_BUNDLETOOL $env:JAVA_HOME $env:INFINITEGPU_UPLOAD_CERT_SHA256 $report
if ($LASTEXITCODE -ne 0) { throw 'Vérification AAB refusée.' }
Get-FileHash $signed -Algorithm SHA256
```

Le contrôle impose une signature complète, un seul signataire, le certificat attendu et le refus d’une identité Android Debug. Archiver la nouvelle empreinte et le rapport d’importation séparément. La signature modifie les octets du paquet. Contrôler de nouveau les APK issus de ce fichier avant toute diffusion.

### Reconstruire si le code de version ou le produit change

Renseigner dans l’environnement de publication les chemins du magasin, des fichiers de mots de passe protégés, de `bundletool.jar` et le répertoire de sortie privé, ainsi que l’alias, le numéro de build et l’empreinte SHA-256 publique du certificat d’importation. La [procédure .NET MAUI](https://learn.microsoft.com/en-us/dotnet/maui/android/deployment/publish-cli) accepte les mots de passe par référence `file:`. Choisir un répertoire neuf et privé. Les commandes suivantes préparent et vérifient les fichiers localement.

```powershell
$release = $env:INFINITEGPU_ANDROID_OUTPUT
dotnet publish mobile/InfiniteGPU.Mobile -c Release -m:1 --artifacts-path $release `
  -p:DiagnosticBuild=false -p:MobileProfile=Connected -p:MobileApiOrigin=https://api.infinite-gpu.scalerize.fr `
  -p:AndroidPackageFormats=aab -p:ApplicationVersion="$env:INFINITEGPU_ANDROID_CODE" `
  -p:AndroidKeyStore=true -p:AndroidSigningKeyStore="$env:INFINITEGPU_UPLOAD_STORE" `
  -p:AndroidSigningKeyAlias="$env:INFINITEGPU_UPLOAD_ALIAS" `
  -p:AndroidSigningKeyPass="file:$env:INFINITEGPU_UPLOAD_KEY_FILE" `
  -p:AndroidSigningStorePass="file:$env:INFINITEGPU_UPLOAD_STORE_FILE"
if ($LASTEXITCODE -ne 0) { throw 'Échec de préparation Android.' }
$bundles = @(Get-ChildItem -LiteralPath (Join-Path $release 'publish') -Recurse -Filter '*-Signed.aab')
if ($bundles.Count -ne 1) { throw 'Vérifier le fichier AAB signé.' }
$web = Join-Path $release 'obj/InfiniteGPU.Mobile/Release/web'
dotnet run -c Release --project tests/InfiniteGPU.ClientBridgeTests -- --verify-aab `
  $bundles[0].FullName $web $env:ANDROID_BUNDLETOOL $env:JAVA_HOME `
  $env:INFINITEGPU_UPLOAD_CERT_SHA256 (Join-Path $release 'verification-aab.json')
if ($LASTEXITCODE -ne 0) { throw 'Vérification AAB refusée.' }
$proof = Get-Content -Raw (Join-Path $release 'verification-aab.json') | ConvertFrom-Json
$native = Get-FileHash 'output/multi-platform/rtc-arm64/dist/arm64-v8a/libdatachannel.so'
if ($proof.directLibrarySha256 -ne $native.Hash) { throw 'Le moteur de transfert empaqueté a changé.' }
```

Le contrôle utilise [bundletool](https://developer.android.com/tools/bundletool), `jarsigner` et `keytool`. Examiner le rapport, les permissions, les empreintes des bibliothèques et des fichiers Vite. Confirmer l’alignement demandé par le bundle ou, si les bibliothèques sont compressées, la configuration et le comportement des APK générés. Vérifier les parcours sur le canal de test approuvé. Préparer la politique de confidentialité, les déclarations de sécurité des données, l’accès de revue, la procédure de suppression du compte, le signalement et les captures validées. Remettre à Frank le paquet signé et les rapports sans y joindre les fichiers de signature.

## Distribution

Frank seul choisit la piste de test, dépose le paquet dans Play Console et décide de sa publication. Vérifier le [niveau d’API requis](https://support.google.com/googleplay/android-developer/answer/11926878?hl=fr), le certificat de signature des installations et les restrictions du compte. Pour un [compte personnel créé après le 13 novembre 2023](https://support.google.com/googleplay/android-developer/answer/14151465?hl=fr), prévoir au moins 12 testeurs inscrits en continu pendant 14 jours en test fermé avant de demander l’accès à la production.

Vérifier sur la piste retenue l’installation propre, la mise à jour depuis une version compatible, la session, Studio et le cycle complet du partage si proposé. Examiner les rapports de prélancement et Android vitals, en particulier les démarrages, plantages, blocages, échauffements et verrous CPU. En cas d’incident de partage, couper l’autorisation serveur et vérifier l’arrêt des sessions. Suspendre un déploiement progressif en cours et préparer une correction avec un code supérieur pour les installations déjà mises à jour.

Le diagnostic, l’aperçu et les signatures de développement sont exclus des publications. L’APK autonome et son manifeste suivent le [guide du canal stable Android](../tools/InfiniteGPU.AndroidRelease/README.md). Vérifier la compatibilité des certificats avant de promettre une mise à jour entre canaux. L’APK de test de la remise ne doit jamais alimenter le canal stable.
