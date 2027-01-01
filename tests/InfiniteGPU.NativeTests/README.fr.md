# Rejouer le sélecteur Hugging Face

Pour tester les conversations avec outils et un modèle local, suivre la [qualification du chat multimodal](MediaTools.fr.md).

Le scénario `survey-hub` inspecte chaque dépôt dans l’ordre du [fichier d’exemples](model-examples.txt). Il lit les métadonnées publiques, les descriptions, les vocabulaires et les plages de fichiers nécessaires à la découverte. Il n’exécute aucun des modèles et ne soumet aucune tâche. La limite de lecture est de 16 Mio par réponse et de 48 Mio par dépôt, composants compris.

Les [choix de test](model-examples.choices.json) représentent des sélections utilisateur explicites. Le test commence par examiner la réponse sans choix. Il vérifie qu’un fichier proposé existe dans les alternatives avant de le choisir. Les révisions des composants et les paramètres des adaptateurs servent à tester les liaisons et les dimensions. Ces valeurs ne définissent ni la qualité attendue du résultat, ni les réglages recommandés par l’auteur. Elles sont absentes du moteur et du sélecteur.

Les dépôts peuvent évoluer, devenir privés ou changer de licence. Seuls les comptes qui disposent des droits nécessaires peuvent utiliser leurs poids. Vérifier notamment les [restrictions territoriales de MiniMax H3](https://huggingface.co/MiniMaxAI/MiniMax-H3/blob/main/LICENSE). La présence d’une signature compatible dans le catalogue ne vaut pas autorisation d’utilisation.

## Exécuter depuis la racine

Dans PowerShell, créer un dossier distinct pour chaque campagne en ligne. Conserver ce dossier pour la relecture.

```powershell
$tests = 'tests/InfiniteGPU.NativeTests'
$models = Join-Path $tests 'model-examples.txt'
$report = Join-Path 'artifacts/engine-v2' ('survey-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $report | Out-Null
Copy-Item -LiteralPath (Join-Path $tests 'model-examples.choices.json') -Destination (Join-Path $report 'choices.json')
dotnet run --project $tests -c Release -- survey-hub $models $report --choices --select-gguf --component-heads
if ($LASTEXITCODE) { throw 'Échec de la campagne en ligne' }
dotnet run --project $tests -c Release --no-build -- survey-hub $models $report --choices --select-gguf --component-heads --offline
if ($LASTEXITCODE) { throw 'Échec de la relecture' }
dotnet run --project $tests -c Release --no-build -- survey-hub $models $report --choices --select-gguf --component-heads --offline --rename
if ($LASTEXITCODE) { throw 'Échec de la relecture sous des noms neutres' }
```

Le premier passage écrit `inspect.jsonl` et les réponses dans `metadata/`. Le second écrit `replay.jsonl` sans contacter le Hub. Comparer les résultats, les révisions, les dépendances, les choix et les signatures. Les temps, les compteurs réseau et les mesures de mémoire peuvent varier. L’état `inspected` atteste que les composants et la description de calcul sont résolus. Il ne garantit pas la réussite d’une exécution avec les poids réels.

Le troisième passage (`--offline --rename`) écrit `renamed.jsonl`. Il remplace l’identifiant du dépôt principal et le préfixe de la variante présentée à l’inspecteur par `relocated/source-001`, etc. Seul le lecteur des fichiers locaux connaît la correspondance avec le nom d’origine. Les dépendances et les noms de fichiers demeurent identiques. Comparez les opérations, les blocs, l’architecture, le moteur, le type de diagnostic et les révisions ligne par ligne. Les tailles des réponses JSON peuvent changer lorsque le lecteur remplace les champs `id` et `modelId`.

L’option `--component-heads` enregistre aussi la liste publique des fichiers à la révision courante pour les composants choisis. Le sélecteur a besoin de cette réponse avant de connaître leur révision. Si la révision diffère de celle du composant épinglé, le test signale l’écart. Une campagne qui vérifie uniquement les composants déjà épinglés peut omettre cette option.

Sur Windows avec SQL Server LocalDB, rejouer ces mêmes réponses au travers de l’API de test et du catalogue SQL. L’option `--export-ui` écrit les demandes et réponses d’inspection ainsi que les limites de l’API locale dans un nouveau dossier. Les autorisations et autres requêtes du scénario restent hors de ces fichiers. Les [tests du desktop](../InfiniteGPU.WebViewTests) peuvent ensuite relire ces échanges dans WebView2.

```powershell
$traces = Join-Path $report ('webview-' + [guid]::NewGuid().ToString('N'))
dotnet run --project tests/InfiniteGPU.DispatchTests -c Release -- --catalog-v2 $report --export-ui $traces
if ($LASTEXITCODE) { throw 'Échec de la relecture API et SQL' }
```

Pour tester de nouveaux noms, employer une liste de dépôts à raison d’un identifiant par ligne. Omettre `--choices` et `--select-gguf` pour relever les propositions initiales seules. Si un dépôt demande une base, une variante ou un composant, renseigner un choix dans le dossier du nouveau test et relancer l’inspection. Un dépôt à accès restreint doit rester signalé comme tel.
