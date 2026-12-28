# Compiler un graphe ONNX

Les applications consomment les mêmes bibliothèques .NET. Le choix du système d’exploitation, du transport et du pilote appartient à l’hôte.

| Étape | Bibliothèque et point d’entrée |
| --- | --- |
| Lire ou écrire le format et les régions communes | [InfiniteGPU.Formats.Onnx](../InfiniteGPU.Formats.Onnx/RegionModel.cs) contient le schéma protobuf et le convertisseur d'opérations. |
| Inspecter un modèle | [OnnxParsingService](Parsing/OnnxParsingService.cs) lit les signatures et décode l’enveloppe. [OnnxSignatureReader](Parsing/OnnxSignatureReader.cs) inspecte les métadonnées sans charger tous les poids. |
| Vérifier les poids | [OnnxCapture](Import/OnnxCapture.cs) lie la capture à son instantané. [OnnxPackage](Import/OnnxPackage.cs) vérifie les plages et [PinnedOnnxPackage](Import/PinnedOnnxPackage.cs) les fichiers de la révision retenue. |
| Calculer les dépendances, les formes et les durées de vie | [OnnxGraph](OnnxGraph.cs) conserve le modèle source et la représentation adaptée. [GraphPlanner](Planning/GraphPlanner.cs) compare les découpes, les micro-lots et les capacités disponibles. |
| Préparer des entrées ORT et émettre les étapes | [OnnxModelCompilerService](../InfiniteGPU.Runtime.OnnxRuntime.Admission/OnnxModelCompilerService.cs) lit les tenseurs à travers l’adaptateur géré. Les flux de poids transmis par l’appelant restent sous sa responsabilité. |
| Vérifier une étape à réception | [ExecutionAdmission](../InfiniteGPU.Runtime.OnnxRuntime.Admission/ExecutionAdmission.cs) revalide les types, les opérateurs et les plafonds avant exécution. Le worker vérifie à nouveau les tailles si la forme des entrées change. |

L’assemblage du graphe fonctionne sans ORT natif. L’adaptateur référence la partie gérée d’ORT. Le client fournit la bibliothèque native. Un hôte avec un seul moteur transmet à `OnnxSizeService` et à l’admission le catalogue correspondant exactement à sa version. Le worker Windows inspecte d’abord le modèle pour choisir entre ses deux bibliothèques. Le catalogue décrit les types acceptés. Seule l’exécution sur une puce vérifie son placement.

Les entrées sont des données. Les fonctions locales passent par [l’expansion bornée](Parsing/LocalFunctions.cs). Les opérations inconnues, récursives ou incompatibles sont rejetées. Les poids externes sont fournis par les flux explicites du paquet ou le dépôt vérifié. Le modèle ne choisit pas les chemins locaux ou les adresses de téléchargement.

## Vérification

Depuis la racine du dépôt, ces commandes compilent les bibliothèques et vérifient les opérations, le contrôle de flux, les budgets et les transferts.

```powershell
dotnet build compute/InfiniteGPU.Runtime.OnnxRuntime.Admission -c Release
dotnet test tests/InfiniteGPU.PartitionTests -c Release
```

[Les essais sur modèles publics](../../tests/InfiniteGPU.PartitionTests/Test-HuggingFace.ps1) contrôlent les empreintes des fichiers avant le test. Les [essais de cluster](../../tests/InfiniteGPU.OnnxClusterTests/README.md) et les tests en AppContainer s’exécutent séparément. Les données optionnelles absentes apparaissent comme des cas ignorés.
