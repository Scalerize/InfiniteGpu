# Exécution PyTorch sur le poste émetteur

L’émetteur garde la main sur les branchements du script. Il doit rester allumé jusqu’au résultat du dernier appel dans les trois destinations. L’inférence et l’entraînement utilisent le même courtier C#. L’interface de création et les paramètres de partage sont indépendants.

## Appels depuis le client

| Parcours | Entrée C# | Opération autorisée |
| --- | --- | --- |
| Module pour une tâche, un modèle de requête ou Studio | [MainWindow.LocalModule](../../desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop/MainWindow.LocalModule.cs) | Exporter le module isolé avec vérification de son empreinte. Seule une tâche peut garder un émetteur Python actif. |
| Import d’un modèle Hugging Face | [CaptureGraphAsync](../../desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop.Workers/Provider/BackgroundWorkService.Capture.cs) | Capturer l’architecture et les relations entre entrées et sorties. C# vérifie le dépôt, la révision, les empreintes et les métadonnées. |
| Entraînement ONNX et import de poids figés | [TrainingDraft](../../desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop.Models/Training/Import/TrainingDraft.cs) et [FrozenMaterial](../../desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop.Models/Training/Import/FrozenMaterial.cs) | Pour un graphe compatible, [produire les dérivées et le paquet SGD en C#](../InfiniteGPU.Formats.Onnx.Training/README.md). La capture isolée peut fournir le graphe dérivé pour une architecture non couverte. |
| Tâche Python dynamique | [DelegatedModule](../../desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop.Models/Delegation/DelegatedModule.cs) | Démarrer [le processus du demandeur](../../desktop/InfiniteGPU.Desktop/InfiniteGPU.Python.Worker/Program.cs) dans un AppContainer distinct. Les fichiers source et l’interpréteur y restent. |
| Texte généré | [TextDecoding](../InfiniteGPU.Formats.HuggingFace/Hub/TextDecoding.cs) et [TokenRenderer](../InfiniteGPU.Node/Isolation/TokenRenderer.cs) | Le processus Language vérifie les empreintes du vocabulaire et de la configuration puis utilise le même [décodeur](../InfiniteGPU.Runtime.Tokenizers/DecoderTokenizer.cs) que le pipeline de langage. Ce parcours n’ouvre ni image de capture ni poids. |

[CaptureWorker](../InfiniteGPU.Isolation.Windows/CaptureWorker.cs) lance les exports avec un répertoire temporaire privé. [DelegatedWorker](../InfiniteGPU.Isolation.PyTorch/DelegatedWorker.cs) lance uniquement le worker Python installé. Le processus démarre sans réseau, avec une mémoire bornée et un canal anonyme. Un arrêt de Python termine la session. Le script ne redémarre jamais automatiquement à la suite d’une erreur réseau.

## Calcul à distance

[FxCompiler](FxCompiler.cs) traduit les régions compilées. [Le mode de distribution ATen](PyTorchSession.Dispatch.cs) intercepte les opérations exécutées entre ces régions. Lecture d’une décision scalaire et détachement d’une valeur permettent à Python de choisir la suite. Les vues privées autorisées pendant la rétropropagation sont matérialisées. Une mutation visible, un opérateur opaque ou un argument non pris en charge interrompt la tâche.

[FxRegionExecutor](../InfiniteGPU.Runtime.PyTorch/FxRegionExecutor.cs) lie chaque appel aux valeurs courantes puis applique les validations de types, formes et budget. L’aller et le retour partagent le même canal. La [session distante](../InfiniteGPU.Runtime.Delegation/RemoteRegionSession.cs) transmet des graphes de calcul autorisés et des tenseurs. Le fournisseur reçoit les poids nécessaires au calcul. L’état de reprise de l’optimiseur reste chez le demandeur. Les [plafonds de session](../../backend/README.md#dynamic-python-session-limits) sont fixés par le serveur. Les limites de mémoire et de durée continuent à s’appliquer.

Les événements locaux `InfiniteGPU-Regions` sont désactivés sans écouteur. Le niveau Information indique les volumes et les durées. Le niveau Verbose ajoute la position et le nom canonique des opérations après vérification de la réponse. Le numéro de session est un compteur local sans lien avec les identifiants de compte ou de tâche.

## Contrôles sous Windows x64

Depuis la racine, avec les miniatures publiques de génération et le runtime vérifié du poste de test, lancer les vérifications suivantes.

```powershell
dotnet run --project tests/InfiniteGPU.SandboxTests -c Release -p:EnableLanguageNode=true -- --vocabulary artifacts/engine-v2/fixtures-proof
dotnet run --project tests/InfiniteGPU.PythonBridgeTests -c Release -- --contracts
dotnet run --project tests/InfiniteGPU.PythonBridgeTests -c Release -- --eager $env:INFINITEGPU_TEST_CAPTURE
dotnet run --project tests/InfiniteGPU.PythonBridgeTests -c Release -- --eager-training $env:INFINITEGPU_TEST_CAPTURE
dotnet run --project tests/InfiniteGPU.PythonBridgeTests -c Release -- --interruptions $env:INFINITEGPU_TEST_CAPTURE
```

Le [banc de fournisseurs](../../tests/InfiniteGPU.OnnxClusterTests/README.md) couvre les trois destinations avec SQL Server LocalDB et Azurite. Les validations de calcul sans interpréteur utilisent ses sorties dédiées `ComputeOnlyTest`.
