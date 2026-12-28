# Préparer un entraînement ONNX

Le demandeur prépare les graphes et l’état initial avec cette bibliothèque C#. Le worker reçoit les fichiers validés et exécute les étapes d’entraînement dans ONNX Runtime Training. L’interpréteur Python reste sur le poste du demandeur quand une architecture doit être capturée ou quand une tâche utilise le pilotage dynamique.

## Entrées

- Un modèle ONNX accompagné du choix des paramètres entraînables et de l’objectif. [OnnxDifferentiation](OnnxDifferentiation.cs) ajoute les dérivées du premier ordre nécessaires au calcul. Les cibles de l’erreur quadratique moyenne sont des tenseurs FP32 de même forme que les prédictions. L’entropie croisée attend des scores de forme `[lot, classes]` et un indice Int64 par exemple. Une sortie scalaire du modèle peut également fournir directement la perte.
- Un graphe déjà dérivé avec son manifeste de capture. [SgdCompiler](SgdCompiler.cs) vérifie la liaison entre le graphe, les ports, les poids et la preuve de capture avant de préparer les fichiers. Les modules PyTorch exportables et les architectures Hugging Face capturées suivent cette voie.
- Un jeu d’artefacts préconstruits compatible. [TrainingDraft](../../desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop.Models/Training/Import/TrainingDraft.cs) vérifie le jeu complet avant son utilisation.

Le compilateur accepte les modèles ONNX d’IR 4 à 10 avec un seul opset standard de 13 à 21. Les paramètres sélectionnés sont des initialisateurs FP32 denses. Le graphe joint doit exposer les gradients associés et une perte scalaire adaptée à la réduction. Le compilateur refuse les liaisons manquantes, les formes incompatibles et les dépassements de budget. Un opérateur dont la dérivée nécessite l’architecture déclenche une erreur dédiée que le client desktop peut traiter via son exporteur isolé. Un échec de validation ne déclenche pas ce recours.

## Sorties et reprise

Le graphe d’entraînement accumule les gradients des micro-lots. Le graphe d’optimisation applique SGD aux seuls paramètres sélectionnés. Le [checkpoint initial](OrtCheckpoint.cs) conserve ces paramètres dans le [format ORT Training version 2](https://github.com/microsoft/onnxruntime/blob/v1.19.2/onnxruntime/core/flatbuffers/schema/ort_training_checkpoint.fbs). Les poids externes gelés restent liés à leur révision et à leur empreinte. Les empreintes et tailles des fichiers sont conservées dans le manifeste vérifié par le destinataire.

La limite par artefact fournie par l’appelant et la limite cumulée de 512 Mio s’appliquent pendant la génération. Une interruption arrête la préparation avant la remise d’un ensemble partiel. La reprise utilise le dernier checkpoint validé par le protocole d’entraînement.

## Vérification

Depuis la racine du dépôt, ces commandes utilisent les graphes et les références préparés pour la [matrice locale](../../tests/MultiPlatform/README.md).

```powershell
dotnet test tests/InfiniteGPU.PartitionTests -c Release --filter "FullyQualifiedName~OnnxDifferentiationTests|FullyQualifiedName~ActivationTrainingTests|FullyQualifiedName~ProductTrainingTests|FullyQualifiedName~TrainingCaptureTests"
dotnet run --project tests/InfiniteGPU.TrainingTests -c Release -- --sgd-derived artifacts/engine-v2/fixtures
dotnet run --project tests/InfiniteGPU.TrainingTests -c Release -- --sgd-compiled artifacts/engine-v2/fixtures
```

Le premier groupe compare les dérivées à des références indépendantes. Les deux autres vérifient les mises à jour et les reprises dans les workers isolés avec les mêmes paramètres et lots.
