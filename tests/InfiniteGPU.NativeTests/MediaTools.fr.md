# Qualifier les appels d’outils sur un modèle local

Le scénario cible [Qwen3.5-0.8B à la révision 2fc0636](https://huggingface.co/Qwen/Qwen3.5-0.8B/tree/2fc06364715b967f1860aea9cf38778875588b17). Il utilise le processeur du poste et le moteur du dépôt. Les entrées sont synthétiques. Le modèle propose un appel à `report_color`. Le test compare la réponse XML à la valeur attendue avant de créer un numéro de reçu aléatoire. Une seconde inférence doit restituer ce numéro sans nouvelle demande d’outil. Le scénario exige un jeton de fin reconnu à chaque tour.

## Vérifier le format sans poids

Depuis la racine du dépôt sous Windows x64, compiler en Release. `media-tool-checks` contrôle les emplacements de projection, la sérialisation des données, l’absence d’une deuxième enveloppe de chat et les refus des entrées ambiguës. On peut lui passer le répertoire contenant le seul fichier `tokenizer.json` de la révision pour vérifier également le vocabulaire réel. La commande de préparation écrit une image rouge et son texte de requête dans un répertoire neuf.

```powershell
dotnet build tests/InfiniteGPU.NativeTests -c Release -m:1
$exe = 'tests/InfiniteGPU.NativeTests/bin/Release/net11.0/win-x64/InfiniteGPU.NativeTests.dll'
dotnet $exe media-tool-checks
dotnet $exe --media-tools --prepare (Join-Path $env:TEMP ([guid]::NewGuid().ToString('N')))
```

## Exécuter avec les poids

Fournir le chemin d’une copie locale neuve de la révision. Conserver les noms de dépôt pour les fichiers `config.json`, `tokenizer.json`, `tokenizer_config.json`, `chat_template.jinja`, `preprocessor_config.json`, `video_preprocessor_config.json`, `model.safetensors.index.json` et `model.safetensors-00001-of-00001.safetensors`. Le scénario vérifie les empreintes SHA-256 du vocabulaire et des poids. Aucun téléchargement, accès à un outil tiers ni appel à un service d’inférence n’est nécessaire pendant les tests.

```powershell
$checkpoint = Join-Path $env:TEMP 'ig-mcp-vision-weights'
dotnet $exe media-tool-checks $checkpoint
dotnet $exe --media-tools $checkpoint
dotnet $exe --media-tools $checkpoint --text
dotnet $exe --media-tools $checkpoint --video
```

| Mode | Entrée | Valeur attendue |
| --- | --- | --- |
| Image par défaut | Carré rouge de 128 × 128 pixels | `red` |
| `--text` | Description d’un drapeau bleu, sans média | `blue` |
| `--video` | Huit images de 128 × 128 pixels, disque vert foncé mobile sur fond vert vif | `green` |

L’image et la vidéo suivent le chemin de projection en une puis deux étapes. Le test vérifie l’égalité exacte des activations IGPA avant de les confier au décodeur. Celui-ci lit les poids par blocs avec un seul fil CPU. Les compteurs de tokens, la durée de génération et le pic mémoire du processus sont affichés. L’essai couvre le moteur natif sur un poste. La distribution via le réseau, les reçus du serveur, la facturation et l’interface nécessitent leurs suites d’intégration respectives.
