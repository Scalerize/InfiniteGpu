# Construire et vérifier une mise à jour Windows x64

## Préparer une release

Sur Windows x64, utiliser PowerShell 7.4 ou ultérieur avec le SDK .NET 10 et les outils nécessaires à la compilation du projet WinUI. Le constructeur du MSI utilise Windows Installer, MakeCab et SetupAPI. Lancer les commandes depuis la racine du dépôt avec le compte Windows qui détient la clé de signature du canal stable.

Le client embarque la clé **publique** de [ReleasePublicKey.txt](./ReleasePublicKey.txt). La commande de construction utilise la clé de signature correspondante du compte Windows, via CNG. Elle signe les octets exacts de `release.json` avec ECDSA P-256 et SHA-256. En cas de clé absente ou différente, arrêter la publication et retrouver le compte ou la sauvegarde protégée de la clé d’origine. Conserver cette sauvegarde hors du dépôt. Remplacer la clé publique sur le serveur ne permettrait pas aux clients déjà installés de vérifier les futures mises à jour.

Le mode `-WhatIf`, les tests ci-dessous et `ReleaseSigning.ps1 -Operation Verify` fonctionnent sans la clé privée. La commande finale de construction signée est réservée au responsable de la diffusion.

```powershell
./update-version.ps1 -Check
$previous = 'artifacts/previous/ScalerizeInfiniteGpuDesktopSetup.msi'
./desktop/InfiniteGPU.Desktop/build-installer.ps1 -PreviousMsi $previous -WhatIf
./desktop/InfiniteGPU.Desktop/build-installer.ps1 -PreviousMsi $previous
```

Le script publie dans un nouveau dossier le client WinUI, les processus d'inférence et d'entraînement ONNX et le moteur de langage. Il contrôle leurs binaires natifs, rassemble les avis des dépendances, construit le MSI et compare tous les fichiers extraits. Dans un répertoire de travail distinct, il signe le manifeste et valide cette signature. Il déplace ensuite les trois fichiers terminés dans le dossier final. Une erreur laisse la nouvelle version hors du dossier de diffusion. Aucun logiciel n'est installé, aucune release n'est envoyée sur Internet.

Lors d'un changement de dépendances, partir d'un espace de compilation propre. Les cibles MSBuild réutilisent les sorties intermédiaires des processus `Training` et `Language` avant la copie dans le nouveau dossier de publication.

La version 1.1.0.0 utilise par défaut `desktop/InfiniteGPU.Installer/bin/Release/x64/1.1.0.0/`. On peut préciser `-OutputDirectory` avec un dossier neuf ou vide. Les versions existantes sont préservées. Les trois fichiers destinés à la publication sont les suivants.

| Fichier | Rôle |
|---|---|
| `InfiniteGPU.Desktop-1.1.0.0-x64.msi` | Installation ou mise à niveau de la version x64 |
| `release.json` | Version du fichier, nom exact, taille en octets et empreinte SHA-256 |
| `release.json.sig` | Signature binaire de 64 octets du manifeste fourni |

Conserver exactement les octets, les noms et la casse de ces fichiers. Le bouton de `landing/index.html` doit avoir un seul lien MSI vers `/releases/stable/InfiniteGPU.Desktop-1.1.0.0-x64.msi`. Placer le MSI à ce chemin versionné avant d'exposer le nouveau manifeste et sa signature dans le même répertoire. Le client contacte directement `https://www.infinite-gpu.scalerize.fr/releases/stable/`. Pour chacun des trois fichiers, vérifier qu'une requête GET sans compression renvoie HTTP 200, sans redirection ni en-tête `Content-Encoding`, et les mêmes octets que la publication locale. Empêcher la mise en cache des deux fichiers de métadonnées. Vérifier la copie téléchargée avec `-Operation Verify` avant de déployer la page d'accueil et le frontend qui exige cette version. Le script affiche également le dossier de publication de référence à conserver pour les contrôles ultérieurs.

La signature du manifeste protège la mise à jour vérifiée par le client. Le MSI lui-même ne porte pas de signature Authenticode. La landing précise que Windows peut afficher un avertissement « Éditeur inconnu ».

Le client 1.0.16.0 propose un lien de téléchargement et un bouton de copie. Attendre la fin des tâches et quitter l'application depuis la zone de notification avant d'ouvrir le MSI. À partir de 1.1.0.0, les prochaines mises à jour utilisent le téléchargement natif, la vérification du manifeste et la confirmation de Windows.

## Préparer la version suivante

Utiliser par exemple `./update-version.ps1 1.1.1.0 -WhatIf`, puis `./update-version.ps1 1.1.1.0` et enfin `./update-version.ps1 -Check`. Le script met à jour les trois versions .NET du client, la version requise par le frontend, les champs de version racine de npm dans `frontend/package.json` et `frontend/package-lock.json` et le numéro de version du lien MSI de la landing. Il laisse intactes les versions des dépendances. Le mode `-Check` refuse un lien manquant, en double, hors de `/releases/stable/` ou décalé par rapport au client. Une quatrième composante seule ne suffit pas pour une mise à niveau Windows Installer. Pour chaque nouvelle release, transmettre le dernier MSI distribué à `-PreviousMsi`.

## Contrôler une release déjà construite

Remplacer `$publish` par le chemin indiqué en fin de construction. Le premier contrôle valide la signature du manifeste. Le second contrôle l'intégrité de la publication, la structure du MSI et sa compatibilité avec la version antérieure. Il accepte la présence du fichier de signature et ne l'interprète pas.

```powershell
$project = 'desktop/InfiniteGPU.Installer'
$publish = 'artifacts/publish'
$output = 'desktop/InfiniteGPU.Installer/bin/Release/x64/1.1.0.0'
$previous = 'artifacts/previous/ScalerizeInfiniteGpuDesktopSetup.msi'

& "$project/ReleaseSigning.ps1" -Operation Verify -Directory $output
if (-not $?) { throw 'Échec du contrôle de signature' }
$metadata = Get-Content -Raw -LiteralPath (Join-Path $output 'release.json') | ConvertFrom-Json
$msi = Join-Path $output $metadata.fileName
dotnet run --project $project -c Release -- verify --source $publish --package $msi --previous $previous
if ($LASTEXITCODE) { throw 'Échec du contrôle du MSI' }
```

Le dossier doit contenir exactement un exécutable principal, `InfiniteGPU.Desktop.exe` ou l'ancien `Scalerize.InfiniteGpu.Desktop.exe`, ainsi que `Assets/logo-blue.ico` et `Assets/ErrorPage.html`. Tous les fichiers du dossier sont distribués. Préparer une publication propre en amont et garder modèles, clés privées, fichiers de développement et données utilisateur en dehors de ce dossier. Le constructeur refuse les liens et ne suit pas les jonctions.

La version vient de la ressource PE FileVersion de l'exécutable x64. La version minimale de référence est 1.0.16.0. Au moins un des trois premiers champs doit progresser, conformément au [fonctionnement de ProductVersion](https://learn.microsoft.com/en-us/windows/win32/msi/productversion). La commande de développement `dotnet run --project desktop/InfiniteGPU.Installer -c Release -- build --source <publication> --output <répertoire neuf> --previous <ancien.msi>` crée uniquement le MSI et le manifeste. Réserver cette commande à la recette locale. Utiliser le script complet pour la diffusion.

## Mise à niveau

### Composants requis sur le poste

Pour la distribution publique, viser Windows 11 x64. Le projet WinUI déclare une version minimale de plateforme `10.0.19041.0`. La condition d'architecture du MSI vérifie la présence d'un système 64 bits. Elle ne garantit pas la compatibilité des versions antérieures de Windows ni de chaque pilote d'accélération.

L'installeur x64 exécute [AppSearch](https://learn.microsoft.com/en-us/windows/win32/msi/appsearch-action) puis ses contrôles de lancement avant de retirer une version existante. Il ne lance aucun installateur externe. Si un composant indispensable manque, la personne peut l'installer depuis Microsoft puis relancer le MSI. Une installation déjà enregistrée reste désinstallable.

- Les copies ONNX et LibTorch importent `msvcp140.dll`, `msvcp140_1.dll`, `vcruntime140.dll` et `vcruntime140_1.dll`. Le MSI cherche les quatre fichiers dans [System64Folder](https://learn.microsoft.com/en-us/windows/win32/msi/system64folder). Si nécessaire, installer le [redistribuable Visual C++ v14 x64](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist). La détection porte sur la présence des fichiers. Pour la compatibilité des versions, préférer le redistribuable actuel. Le paquet [Microsoft.VCRTForwarders.140](https://www.nuget.org/packages/Microsoft.VCRTForwarders.140/1.1.0) suppose le runtime déjà installé. La copie de bibliothèques depuis le système de compilation est exclue du script. Microsoft détaille les [conditions de redistribution](https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files).
- L'interface utilise [WebView2 Evergreen](https://developer.microsoft.com/microsoft-edge/webview2/#download-section). Le MSI lit les deux valeurs `pv` recommandées par [Microsoft](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution), pour la machine et pour l'utilisateur. Une version absente, vide ou égale à `0.0.0.0` ne suffit pas. Sur un PC partagé, préférer une installation pour toute la machine.
- Sur les éditions **Windows N**, les traitements d'images et de vidéos via OpenCV dépendent de Media Foundation. Pour ces usages, ajouter le [Media Feature Pack](https://support.microsoft.com/en-us/windows/experience/platform-variants/media-feature-pack-for-windows-10-11-n-february-2023) dans les fonctionnalités facultatives de Windows et redémarrer. Son absence n'empêche pas l'installation du client pour les calculs de texte.

### Compatibilité avec la version antérieure

L'installation reste commune à tous les utilisateurs sous `Program Files\Scalerize\InfiniteGpu`. Le paquet conserve l'UpgradeCode, la langue 1033, le nom de la fonctionnalité, les deux raccourcis et le protocole `infinitegpu`. L'argument facultatif `--previous` vérifie ces points sur l'ancien MSI ouvert en lecture seule. La [table Upgrade](https://learn.microsoft.com/en-us/windows/win32/msi/upgrade-table) détecte les versions antérieures et les versions concurrentes. L'outil interdit de remplacer une version identique ou supérieure par une autre version portant un code produit différent.

L'UpgradeCode historique reprend un GUID d'exemple que d'autres logiciels pourraient aussi utiliser. Le MSI exige une seule installation antérieure lors d'une mise à niveau, avec le nom exact `InfiniteGpu` et l'éditeur `Scalerize`. Il vérifie ces deux valeurs dans la [clé de désinstallation](https://learn.microsoft.com/en-us/windows/win32/msi/uninstall-registry-key) du produit détecté, via [RegLocator](https://learn.microsoft.com/en-us/windows/win32/msi/reglocator-table) dans la vue 64 bits de la machine. Le contrôle a lieu avant la transaction et s'applique aussi aux actions de migration et de retrait. Si plusieurs versions correspondent ou si les informations manquent, l'installation s'interrompt. Relever les entrées concernées dans **Paramètres → Applications → Applications installées** et demander une mise à niveau assistée au support. Conserver les produits et les données en place pendant cette vérification.

Attendre la fin des calculs en cours avant de quitter le client et de lancer le MSI. Une installation 1.0.16 dans un dossier choisi manuellement rejoint l'emplacement par défaut lors d'une mise à niveau standard. Le paquet n'écrit pas dans le profil personnel. Le client reprend `%LOCALAPPDATA%\Scalerize.InfiniteGpu.Desktop` si ce dossier existe pour retrouver l'identifiant de l'appareil et les données de WebView2.

La suppression de l'ancienne version se trouve entre `InstallInitialize` et `ProcessComponents`, à l'intérieur de la transaction de Windows Installer. Une condition de lancement bloque la mise à niveau si Windows désactive la restauration. Les détails figurent dans les documents Microsoft sur [RemoveExistingProducts](https://learn.microsoft.com/en-us/windows/win32/msi/removeexistingproducts-action) et [RollbackDisabled](https://learn.microsoft.com/en-us/windows/win32/msi/rollbackdisabled). Aucun script ni action personnalisée ne s'exécute. Le [niveau d'interface de base](https://learn.microsoft.com/en-us/windows/win32/msi/limitui) confie la progression et les erreurs à Windows. Les raccourcis utilisent la fonctionnalité MSI liée à l'exécutable, conformément à [ICE43](https://learn.microsoft.com/en-us/windows/win32/msi/ice43). Chaque fichier versionné précise sa [langue](https://learn.microsoft.com/en-us/windows/win32/msi/ice60), éventuellement neutre.

## Contrôles sans installation

Toujours choisir un répertoire de publication dédié. Le constructeur refuse les liens et certains fichiers privés courants, dont les certificats PFX, les profils de publication, les fichiers `.env` et les exports BACPAC. Ce filtrage des noms ne détecte pas un secret dans un fichier de configuration ordinaire. Vérifier la configuration destinée aux clients avant toute diffusion.

Le constructeur relit le MSI avant de rendre la release disponible. Il contrôle les tables, les flux, l'icône et l'architecture. Chaque cabinet est extrait dans un dossier temporaire en imposant l'ordre, les identifiants internes, la taille et le SHA-256 de chaque fichier. Les noms Unicode du dossier publié restent dans la base MSI et les directives MakeCab utilisent uniquement des identifiants ASCII. Le mode `verify` vérifie également le manifeste et le SHA-256 du MSI. Il faut conserver la publication correspondante pour ce contrôle.

```powershell
./desktop/InfiniteGPU.Installer/Tests/Test-ReleaseScripts.ps1
dotnet run --project desktop/InfiniteGPU.Installer/Tests -c Release -- $previous
```

La suite crée une publication factice versionnée et des paquets temporaires. Elle vérifie en particulier les noms Unicode, les espaces, les fichiers vides et en lecture seule, 2 087 fichiers sur deux cabinets, le refus d'écriture sur une release existante, la détection des altérations, les tables des prérequis, les conditions d'identité du produit et l'ordre des actions de restauration. Le script de version est également testé sur une écriture interrompue au quatrième fichier, la landing. Aucun test de cette suite n'installe ou ne désinstalle le produit.

Sur son propre MSI miniature, la suite ouvre une [session Windows Installer restreinte](https://learn.microsoft.com/en-us/windows/win32/api/msi/nf-msi-msiopenpackageexw). Elle compare les résultats de la détection des prérequis avec les DLL et WebView2 du poste. Elle modifie uniquement des propriétés en mémoire pour simuler un composant absent, un produit homonyme, plusieurs anciennes versions et une tentative de retour à une version antérieure. Le moteur Windows évalue les conditions du paquet puis calcule le répertoire cible sans lancer de transaction d’installation.

Pour la recette Windows sur une machine isolée, tester un poste neuf avec et sans prérequis, une mise à niveau depuis 1.0.16.0, un produit témoin de nom ou d'éditeur différent partageant le même UpgradeCode, une interruption pendant le transfert des fichiers et un retour à une version inférieure. La présence du produit témoin doit bloquer la mise à niveau avant le retrait de tout produit. En cas d'interruption, vérifier que les anciens fichiers, raccourcis et liens de protocole fonctionnent de nouveau. Après succès, contrôler le profil WebView2, l'identifiant de l'appareil, la confirmation UAC, les deux raccourcis et une ouverture via `infinitegpu`. Ces vérifications en situation réelle restent distinctes du contrôle statique du MSI.

## Avis des composants tiers

Le script parcourt les quatre fichiers `.deps.json` de la publication et lit le cache NuGet local. Le dossier installé `ThirdPartyNotices` regroupe l'inventaire des versions, les informations de provenance et les avis présents dans les paquets. Les composants natifs ont leurs propres conditions. La DLL vidéo fournie par [OpenCV 4.11](https://github.com/opencv/opencv/tree/4.11.0/3rdparty/ffmpeg) utilise [FFmpeg](https://ffmpeg.org/legal.html). Le transport pair à pair utilise [libdatachannel](https://github.com/paullouisageneau/libdatachannel), [libjuice](https://github.com/paullouisageneau/libjuice) et [usrsctp](https://github.com/sctplab/usrsctp/blob/master/LICENSE.md). L’index rattache les paquets MIT aux attributions de leurs éditeurs. Les licences MIT, usrsctp et [Protobuf](https://github.com/protocolbuffers/protobuf/blob/v33.2/LICENSE) sont aussi fournies séparément. Avant une diffusion publique, vérifier les obligations et la disponibilité des sources correspondant aux DLL effectivement redistribuées. Une nouvelle version de ces composants doit également donner lieu à une revue de `Notices/NativeComponents.txt`.

Le script de construction exige les quatre fichiers d'hôte du processus `InfiniteGPU.Inference.Worker` à côté du client. L'outil `notices` reste utilisable pour contrôler une publication antérieure à l'isolation ONNX. Il lit également le manifeste dans `Inference` pour une publication autonome qui sépare ces bibliothèques. Un processus présent sans son manifeste interrompt la collecte.
