# Sélecteur de modèles dans WebView2

Ce test vérifie le passage d’un identifiant Hugging Face à une opération vidéo dans le bundle de production de `frontend/dist`. Il ouvre un WebView2 Evergreen Windows x64 dans une fenêtre qui reste masquée. Le profil temporaire est distinct, exclusif, privé et supprimé à la fermeture. Le clavier passe par le protocole DevTools de cette instance. Aucune touche n’est envoyée au bureau Windows.

Le composant JavaScript `BridgeBootstrapScript` de `WebViewCommunicationService.cs` envoie ses messages à des gestionnaires de test. L’hôte sert les fichiers locaux sans les transformer, applique une politique restrictive, intercepte les requêtes et refuse les autres destinations. Le compte et la connexion SignalR sont simulés. Les résultats d’inspection proviennent du scénario synthétique ou d’un enregistrement de l’API locale. Seul le mode facultatif de soumission Wan simule un devis, le stockage et la création d’une demande. Aucun scénario ne valide les poids, les calculs, l’authentification ou la disponibilité des dépôts.

Le parcours standard de la version 2.0 vérifie aussi le formulaire d’inférence PyTorch sur le réseau, sur les PC personnels et en mode mixte. Le test choisit une signature simulée sans données, saisit des valeurs JSON, revient à **Inputs**, puis joint un fichier NPY temporaire. Le récepteur vérifie que WebView2 reçoit un objet fichier natif, que le devis est renouvelé et que la fermeture libère la sélection. Aucun programme Python ni calcul payant ne démarre. Les six [captures du récapitulatif](../../output/playwright/webview-review/) couvrent le rappel de garder le PC allumé et l’absence de commande « Run locally ».

## Exécution locale

Préparer le bundle de production, le SDK .NET 11 x64 avec Windows Desktop et le cache NuGet utilisé par le client WinUI. Depuis la racine du dépôt, ces commandes utilisent uniquement le cache NuGet local par défaut. Adapter `$cache` si la machine utilise un autre emplacement.

```powershell
$project = "tests/InfiniteGPU.WebViewTests/InfiniteGPU.WebViewTests.csproj"
$cache = Join-Path $env:USERPROFILE ".nuget/packages"
$output = "artifacts/engine-v2/webview/bin"
dotnet restore $project --source $cache -p:NuGetAudit=false --disable-parallel
if ($LASTEXITCODE) { throw "Échec de la restauration locale." }
dotnet build $project --no-restore -c Release -m:1 --disable-build-servers -p:UseSharedCompilation=false -o $output
if ($LASTEXITCODE) { throw "Échec de la compilation." }
dotnet "$output/InfiniteGPU.WebViewTests.dll"
if ($LASTEXITCODE) { throw "Échec du contrôle WebView2." }
```

Le test refuse un profil ou un exécutable de navigateur imposé par une variable d’environnement. Le rapport `artifacts/engine-v2/webview/selector.json` contient la version du moteur, la version de client simulée, les empreintes des fichiers réellement servis, les appels autorisés, les identifiants testés et les contrôles d’accessibilité observés. Recompiler le test si le script natif change. Relancer le binaire après chaque modification du bundle pour obtenir ses nouvelles empreintes.

Pour vérifier une publication locale déjà authentifiée, ajoutez `--client <chemin-vers-InfiniteGPU.Desktop.dll>` en fin de commande. Le test lit dans les métadonnées de l’assembly la version et la constante JavaScript utilisée par le desktop. Il n’exécute aucun code .NET de la bibliothèque fournie. Utilisez uniquement des fichiers issus d’une publication de confiance. Le test exige que la version soit identique à celle du projet. Le rapport contient l’empreinte de l’assembly. La version figure dans le nom des rapports du sélecteur et du catalogue, ou dans le chemin du dossier pour la paire de fichiers Wan. Aucun installateur n’est téléchargé ni exécuté.


## Vérifier les outils de Studio

Depuis la racine du dépôt, après avoir compilé le client web et le banc, lancer le scénario dédié.

```powershell
dotnet "$output/InfiniteGPU.WebViewTests.dll" --tools
```

Le scénario utilise `frontend/dist`. Pour comparer une copie du bundle de test navigateur compilée avec l’origine fictive `http://127.0.0.1:43873`, ajouter le chemin de cette copie après `--tools`. Les fichiers et les réponses sont servis en mémoire, sans serveur sur ce port. Chaque exécution écrit le rapport `artifacts/mcp/webview/tools.json` et 18 captures PNG dans le même dossier.

Le modèle multimodal, la conversation, le catalogue local et les réponses du service sont synthétiques. Le test ouvre le sélecteur au clavier puis par un geste tactile simulé dans WebView2, contrôle le focus, le serveur indisponible, la sélection et la conservation du message. Il vérifie l’alignement de **Tools** et **Add image** et l’absence de débordement en clair et sombre à 1 280 × 800, 360 × 740 et 740 × 360. Ces trois fenêtres utilisent le moteur Windows. La qualification Android requiert un appareil distinct. Aucun message, fichier ou calcul n’est envoyé.

## Rejouer les inspections du catalogue

L’option `--catalog` ouvre un nouveau profil privé et remplace les signatures synthétiques par les réponses du serveur de test. Elle utilise deux fichiers produits ensemble par `InfiniteGPU.DispatchTests --catalog-v2 <corpus> --export-ui <dossier neuf>`. Générer ces fichiers sur l’environnement isolé de DispatchTests, qui dispose du corpus de métadonnées hors ligne et de sa propre base de test. WebView2 peut ensuite les relire sans démarrer le serveur ni ouvrir cette base.

```powershell
$report = "artifacts/engine-v2/final"
$traces = "artifacts/engine-v2/webview-" + [guid]::NewGuid().ToString("N")
dotnet run --project tests/InfiniteGPU.DispatchTests -c Release -- --catalog-v2 $report --export-ui $traces
if ($LASTEXITCODE) { throw "Échec de l’enregistrement de l’API de test." }
dotnet "$output/InfiniteGPU.WebViewTests.dll" --catalog $traces
if ($LASTEXITCODE) { throw "Échec de la relecture du catalogue." }
```

- `webview-limits.json` contient uniquement la réponse JSON de `GET /api/task-limits`.
- `webview-inspect.jsonl` contient les réponses de `POST /api/models/inspect`, avec une ligne JSON UTF-8 par appel. Chaque ligne comporte `repository`, `request`, `status` et `response`. Conserver les objets JSON, l’ordre des appels et tous les diagnostics intermédiaires 422. N’inclure aucun en-tête, cookie ou jeton.

Le scénario ouvre une demande par dépôt, saisit son identifiant et vérifie chaque requête émise par le formulaire avant de livrer la réponse correspondante. Une option absente peut être sérialisée avec la valeur `null`. Les sources de composants, les révisions vides, les coefficients d’adaptateur et les noms de fichiers doivent correspondre. Le clavier permet de choisir les variantes, les composants proposés ou compatibles et les adaptateurs de pipeline. Une ambiguïté ou un choix absent arrête le test.

Pour chaque signature, le test vérifie l’identifiant affiché, la révision complète dans le titre, le mode de répartition, les champs d’entrée et les noms de sortie. Il parcourt toutes les opérations proposées, puis annule la demande. Pour un diagnostic, il vérifie le texte et le focus du message dans l’arbre d’accessibilité. Le rapport `artifacts/engine-v2/webview/catalog.json` garde les empreintes des deux fichiers sources, les réponses finales par dépôt, les codes intermédiaires et les opérations vérifiées. Contrôler les totaux et les empreintes avec le corpus attendu, car une campagne peut aussi porter sur un sous-ensemble.

## Vérifier les demandes Wan

Avec l’inspection complète de `Wan-AI/Wan2.2-TI2V-5B` dans le même format de catalogue, ce mode conduit l’assistant jusqu’à la soumission. Il couvre « Text to video » et « Image to video » pour « InfiniteGPU network », « My PCs » et « Mixed ». L’option `--catalog` conserve son arrêt à la signature.

```powershell
dotnet "$output/InfiniteGPU.WebViewTests.dll" --wan-request $traces
if ($LASTEXITCODE) { throw "Échec du contrôle des demandes Wan." }
```

Le scénario choisit l’exemple avec le clavier. Pour l’image, il fournit au champ de fichier le PNG de 1 × 1 pixel utilisé par DispatchTests. Le stockage simulé vérifie en mémoire les octets et l’absence d’autorisation API. Le test vérifie la destination, l’opération, la révision, les entrées, la signature et la reprise du devis affiché avec sa clé d’idempotence. Les prix et les PC sont fictifs. React peut réutiliser une inspection en cache.

Sans `--client`, les deux fichiers sont dans `artifacts/engine-v2/webview`. Avec `--client`, ils restent ensemble dans un sous-dossier nommé d’après la version du client, par exemple `artifacts/engine-v2/webview/2.0.0.0`. Après succès, `wan-report.json` donne les contrôles et les empreintes du PNG et de `wan-request.json`. Ce dernier contient six paires `{path, body, createPath, createBody}` relues sur les requêtes React. Aucun en-tête, jeton, octet d’image ou lien de stockage signé n’est enregistré. Utiliser uniquement la preuve du dernier passage réussi, après vérification de l’empreinte. Une exécution dans une API de test doit fournir un nouveau devis et les références d’image de son propre stockage local.

### Vérifier le devis, le placement et le premier bail

Conserver `$report` et `$traces` du parcours précédent. Ces trois commandes utilisent l’API locale du projet, une nouvelle base SQL Server LocalDB et le stockage de test Azurite. L’hôte contrôle la révision, le prix maximal, les entrées et la destination. Il annule chaque demande sans transmettre les poids à un worker de calcul.

```powershell
$azurite = (Resolve-Path 'artifacts/api-test-azurite/node_modules/azurite/dist/src/blob/main.js').Path
$evidenceDir = 'artifacts/engine-v2/webview'
# Avec --client, ajouter la version du client testé, par exemple
# $evidenceDir = Join-Path $evidenceDir '2.0.0.0'
$form = (Resolve-Path -LiteralPath (Join-Path $evidenceDir 'wan-request.json')).Path
$evidence = Get-Content -Raw -LiteralPath (Join-Path $evidenceDir 'wan-report.json') | ConvertFrom-Json
if ($evidence.failure -or $evidence.sha256.'wan-request.json' -ne (Get-FileHash -LiteralPath $form -Algorithm SHA256).Hash) {
    throw 'Rejouer les demandes Wan.'
}
foreach ($mode in '--catalog-plans', '--catalog-single', '--catalog-placement') {
    dotnet run --project tests/InfiniteGPU.DispatchTests -c Release -- $mode $report $azurite --webview $form
    if ($LASTEXITCODE) { throw "Échec de $mode." }
}
```

- `--catalog-plans` vérifie les demandes de tout le catalogue dans chaque destination, les variantes par clé API et les demandes du formulaire Wan. Sans offre de calcul, il vérifie le devis, la création, le rejeu et l’annulation sans bail.
- `--catalog-single` et `--catalog-placement` rejouent les six demandes Wan. Ils vérifient le registre de capacités et les vraies réservations SQL en simulant les connexions d’un ou quatre PC. Le premier bail est contrôlé puis libéré. Les lignes `THEORY` du premier mode viennent uniquement du planificateur et permettent de comparer plusieurs quantités de mémoire libre.

Les demandes passent par la boucle locale et les métadonnées du Hub sont rejouées depuis le disque. Les tests de calcul et de rendu vidéo se trouvent dans [NativeTests](../InfiniteGPU.NativeTests/README.fr.md).

## Ce que le scénario synthétique vérifie

- Accès à « Hugging Face » depuis une nouvelle demande. La touche Tab mène aux exemples. « Text to video » remplit l’identifiant `Wan-AI/Wan2.2-TI2V-5B`.
- Ouverture de la liste d’opérations avec Entrée, déplacement avec Fin, annulation avec Échap, choix « Image to video » et maintien du texte compatible. Le focus revient à la liste après annulation et sélection.
- Validation d’un champ vide, message d’erreur accessible et absence de requête. Le passage par ONNX puis la saisie d’un autre nom dérivé de l’empreinte du bundle vérifient l’effacement des anciennes données. La seconde liste permet d’exiger deux PC.
- Annulation d’une inspection en cours, rejet du `fetch` par son signal d’annulation et retour du focus au bouton de création.

L’arbre d’accessibilité Chromium permet de contrôler le rôle, le nom, les états sélectionné et développé ainsi que le focus du moteur. Pour une qualification avec Narrator ou NVDA, utiliser une fenêtre visible de test et vérifier l’ordre oral des annonces de progression, de changement d’option et d’erreur, le passage entre les modes navigation et formulaire, le retour au bon contrôle et la visibilité du focus. Le test masqué ne mesure ni la synthèse vocale ni le parcours complet du clavier dans la fenêtre WinUI.
