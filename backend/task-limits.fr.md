# Régler les limites de New task request

Modifiez la section `TaskLimits` de [appsettings.json](../backend/InfiniteGPU.Backend/appsettings.json). Pour modifier la longueur du texte à convertir en audio, changez `Pipelines.MaxTextToAudioBytes`. La valeur est en octets UTF-8. Un caractère accentué peut occuper plusieurs octets. Un Mio vaut 1 048 576 octets.

| Section | Paramètres concernés |
| --- | --- |
| `Pipelines` | Champs texte, questions, étiquettes, images, audio, OCR, taille de sortie et lots des modèles Hugging Face exécutés par le worker C# dans un AppContainer Windows |
| `Language` | Prompts natifs, contexte, génération, nombre d'appareils, lots de séquences et entraînement LoRA |
| `Onnx` | Taille du modèle et des entrées, nombre d'éléments, découpage en étapes, micro-lots et paramètres d'entraînement |
| `Inference` | Taille de la requête HTTP et nombre de fichiers binaires |

## Appliquer une modification

1. Modifiez le fichier de configuration et redémarrez l'API. En production, republiez le paquet de l'API ou définissez une variable d'environnement Azure comme `TaskLimits__Pipelines__MaxTextToAudioBytes`. Une variable de même nom est prioritaire sur le fichier.
2. Rouvrez le formulaire. L'application consulte `GET /api/task-limits` et récupère les limites de chaque champ à l'inspection du modèle. La version Windows 1.2.3.0 reçoit les paramètres d'exécution avec chaque nouvelle tâche de pipeline.
3. Vérifiez le devis avant de lancer un traitement volumineux. Une tâche déjà envoyée conserve ses paramètres d'exécution.

## Limites cumulées

- Pour un lot de prompts natifs, le texte sérialisé doit tenir dans `MaxPromptBytes`. Le nombre de séquences multiplié par les nouveaux tokens demandés par séquence doit tenir dans `MaxNewTokens`.
- `Language.MaxWorkers` doit rester inférieur ou égal à `Dispatch.BatchSize` et à `Language.OfferLimit`. Le répartiteur accepte au plus 128 appareils par lot.
- Pour ONNX, les tenseurs texte et JSON sont aussi limités par `MaxTensorTextMiB` (16 Mio au plus). Utilisez NPY ou NPZ pour les tenseurs plus grands. Le produit du nombre d'étapes par le nombre de micro-lots et d'exemples doit tenir dans `MaxStageRuns`.
- Les limites en durée, dimensions et octets s'appliquent ensemble. Le contexte du modèle et la mémoire de l'appareil peuvent réduire la taille exploitable. Augmenter la taille du champ de synthèse vocale ne découpe pas automatiquement un texte entre plusieurs appareils.

Les bornes acceptées au démarrage figurent dans [PipelineLimits](../backend/InfiniteGPU.Backend/Features/Templates/Application/PipelineLimits.cs), [PipelineRuntimeLimits](../shared/InfiniteGPU.Contracts/Models/PipelineLimits.cs), [LanguageOptions](../backend/InfiniteGPU.Backend/Features/Language/Domain/LanguageOptions.cs) et [InferenceOptions](../backend/InfiniteGPU.Backend/Features/Inference/Application/InferenceOptions.cs).

## Poids ONNX externes

`Onnx.MaxModelMiB` limite un fichier autonome et chaque fragment reconstruit à 2 047 Mio dans la configuration fournie. Pour les exports publics du Hub avec des fichiers `external_data` nommés, `Onnx.MaxExternalModelGiB` limite le graphe et la somme des fichiers de poids référencés à 128 Gio. Une valeur de zéro désactive ce mode d'import. Le graphe seul doit respecter les deux limites de 128 Mio et de `MaxModelMiB`.

La révision du dépôt est fixée lors de l'import. Un PC compatible avec le protocole 4 prépare les fragments à partir des métadonnées. Chaque PC chargé d'un fragment externe doit lui aussi prendre en charge le protocole 4 et pouvoir lire ses plages HTTP. Le compilateur privilégie les lignes contiguës et vérifie la limite de 65 536 plages de poids par étape avant leur regroupement pour le téléchargement. Les transferts prévus pour un plan sont bornés par le plafond du paquet et par deux fois le volume des poids, augmenté du graphe et de 16 Mio. La mémoire des activations et le nombre maximal d'étapes peuvent limiter la taille exploitable avant ces plafonds.
