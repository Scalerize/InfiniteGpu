# Passerelle de modèles V2

Ce paquet convertit un calcul Python local ou une bibliothèque installée en graphe ONNX exploitable par InfiniteGPU. Il fournit aussi des gradients, des artefacts SGD et un mode local pour les programmes qui dépendent de valeurs observées à l'exécution.

Un fichier de poids ne définit pas la fonction `forward`. L'import exige un graphe, une implémentation installée avec sa configuration ou un module local approuvé. Le nom du dépôt et le nombre de paramètres ne décident jamais du calcul.

## Environnement de développement

Les trois fichiers de verrouillage ciblent Windows x64, CPython 3.12 et les roues CPU. Depuis la racine du dépôt, ces commandes créent un environnement dédié et exécutent les contrôles en série. Seule l'installation des dépendances nécessite un accès aux dépôts de paquets.

```powershell
py -3.12 -m venv artifacts/model-bridge-venv
$python = 'artifacts/model-bridge-venv/Scripts/python.exe'
& $python -I -m pip install --require-hashes --only-binary=:all: -r tools/model_bridge/requirements-win-py312.lock -r tools/model_bridge/requirements-test-win-py312.lock
& $python -I -m pip install --require-hashes --only-binary=:all: --no-deps --target artifacts/model-bridge-venv/training-cpu -r tools/model_bridge/requirements-training-win-py312.lock
& $python -I -B tools/model_bridge/tests/run.py
```

Le convertisseur utilise PyTorch 2.10.0, Transformers 5.8.0, Diffusers 0.43.0, PEFT 0.22.0 et ONNX 1.21.0. Les contrôles d'inférence utilisent ONNX Runtime 1.23.2. Les artefacts et les dérivées ONNX utilisent ONNX Runtime Training CPU 1.19.2 dans `<sys.prefix>/training-cpu/`. Les deux distributions fournissent le même nom de module et des bibliothèques natives incompatibles. Le lanceur de tests crée un processus par suite. Le convertisseur refuse une version d'inférence déjà chargée lorsqu'il a besoin du moteur d'apprentissage.

## Points d'entrée

### Commande locale

```powershell
& $python -I -B tools/model_bridge/bridge.py export exemple/request.json exemple/resultat
```

Le dossier de sortie doit être neuf. La commande écrit une seule réponse JSON sur la sortie standard et renvoie le code 0 en cas de succès. Le parent contrôle les tailles, les noms et les empreintes des fichiers avant de publier le dossier par renommage. Un refus produit une réponse telle que `{"ok":false,"code":"invalid_weights","message":"…"}`.

| Argument | Valeur par défaut | Rôle |
| --- | ---: | --- |
| `--timeout` | 180 | Durée maximale en secondes |
| `--memory-mib` | 4096 | Mémoire maximale du processus |
| `--input-mib` | 256 | Budget des exemples ou du modèle ONNX déclaré |
| `--state-mib` | 1024 | Budget de l'état matérialisé |
| `--output-mib` | 512 | Budget total des résultats |

### Hôte desktop

Pour les données, l'hôte exécute `python.exe -I -B <chemin_absolu>/desktop.py` sans autre argument. Le répertoire courant jetable contient uniquement les données approuvées par l'hôte. Le processus lit `request.json`, crée `out/` et ne lance aucun enfant. Le runtime et son fichier `._pth` sont en lecture seule. L'hôte impose un AppContainer sans capacité réseau, un Job Windows limité à un processus, la mémoire et le délai. Il élimine le profil et les sorties partielles en cas d'erreur.

Les demandes acceptées sans argument sont la capture d'une bibliothèque à partir de `snapshot/` et de ses en-têtes, la préparation SGD d'un snapshot Transformers complet ou gelé, celle d'un composant Diffusers à base gelée et la différentiation de `model.onnx`. Les adaptateurs se trouvent dans `adapter-00000/`, `adapter-00001/` et ainsi de suite.

Le parcours local d'un programme Python exige une approbation distincte dans un dialogue natif. L'hôte présente et vérifie les octets du fichier, puis ajoute directement l'une des deux suites d'arguments suivantes. Le JSON et le contenu du WebView ne peuvent pas accorder cette autorisation.

```text
export --trust-code-sha256 <64hex>
run --trust-code-sha256 <64hex> --allow-dynamic [--capture-segments]
```

Le modèle doit se nommer `model.py`, ses poids locaux facultatifs `state.safetensors`. Les fichiers d’entrée respectent `[a-zA-Z0-9_-]{1,96}.npy` à la racine. Les sorties du programme restent des données à revérifier dans l’hôte, y compris les noms, tailles, types, formes et contenus. En cas d’échec de l’export, le lancement dynamique nécessite toujours sa propre approbation.

### Associer une architecture locale à un dépôt de poids

L’auteur fournit `model.py` et une signature `request.json` avec `source.kind` égal à `module`. Lors de la préparation, l’hôte ajoute `source.revision` et `source.externalWeights` à partir de la révision retenue et des fichiers sélectionnés. Il révèle au processus les seuls en-têtes SafeTensors, y compris leurs huit octets de taille, sous les alias successifs `state-00000.safetensors`, `state-00001.safetensors` et suivants, à la racine. Chaque valeur `bytes` indique la taille complète du fichier de sa révision. L’auteur peut demander une inférence ou un apprentissage SGD limité aux paramètres explicitement choisis. Le second passage SGD reçoit uniquement ce sous-ensemble supplémentaire en FP32. Les fichiers de poids complets, adaptateurs et exécutions dynamiques restent interdits sur ce parcours.

L’argument de confiance est le SHA-256 des octets exacts de `model.py`, avec les fins de ligne et l’éventuel BOM UTF-8. Seule la compilation enlève ce BOM. L’empreinte `source.sha256` du manifeste est le SHA-256 du tableau JSON compact UTF-8 `[["module",tailleCode,shaCode],[alias,tailleComplète,shaEnTête],…]` par alias croissant. Chaque `shaEnTête` inclut les huit premiers octets. Les empreintes hexadécimales sont en minuscules. L’hôte vérifie également la révision, `requestSha256` sur les octets transmis, les clés, plages, types et formes de tous les initializers référencés. Le code local reste sur le poste du demandeur.

Le générateur `python -I -B tools/model_bridge/tests/local_headers.py <dossier-neuf>` crée un exemple synthétique à deux fichiers. La racine contient la signature originale et le code relu, `reference/` les poids, `prepared/` la requête complétée avec les seuls en-têtes, `out/` le graphe et le manifeste et `identity.json` les empreintes attendues.

### Comparer les formats de poids

`python -I -B tools/model_bridge/tests/multiformat_fixtures.py <nouveau-dossier>` produit une architecture locale, son empreinte et huit répertoires de poids équivalents. Ils contiennent les mêmes trois paramètres et le même buffer FP32 sous les formes SafeTensors, PyTorch ZIP, PyTorch historique, PyTorch ZIP fragmenté avec index, Flax MessagePack, Flax découpé, HDF5 Keras à stockage contigu et GGUF dense.

Le calcul attend `x[batch,3,4,7]` et produit `scores[batch,5]`. Le fichier `identity.json` donne les SHA-256 du code, des fichiers et des octets de chaque tenseur dans sa disposition PyTorch. Le test vérifie aussi les deux formats à noyaux spatiaux en effectuant la convolution directement sur les données `[hauteur,largeur,entrée,sortie]` avec NumPy. Le découpage Flax par groupes de sept nombres traverse les lignes et les canaux. Le générateur utilise `h5py` du paquet de développement pour l’apprentissage et `msgpack` local, éventuellement fourni avec `pip`. Il ne participe jamais au chargement d’un dépôt dans le bureau.

Pour rejouer la chaîne avec les lecteurs et le compilateur .NET, utiliser le projet `InfiniteGPU.PartitionTests` préalablement restauré et un dossier sans sous-dossier `multiformat`. La commande suivante prépare elle-même les huit variantes.

```powershell
& $python -I -B tools/model_bridge/tests/portable_storage.py artifacts/verification-stockage
```

Le script exécute `PortableStorageTests.PartitionFromRealDirectory` une première fois avec `INFINITEGPU_STAGE_STORAGE=1`. Il vérifie ensuite chaque dossier préparé et lance les huit captures desktop en série. L’approbation est calculée sur le fichier de test `multiformat_model.py` livré avec le script. La seconde exécution .NET, sans cette variable, contrôle les résultats de deux étapes ONNX. Les rapports `multiformat/results/stage.trx` et `execute.trx` doivent chacun contenir huit tests réussis. L’option `--no-build` permet de reprendre une compilation Release déjà prête. Aucune restauration de paquets ni requête au Hub n’est nécessaire pendant ce parcours.

### Comparer un GGUF Q4_0 à son équivalent PyTorch

Le paquet de test [gguf-py de llama.cpp](https://github.com/ggml-org/llama.cpp/tree/master/gguf-py) prépare deux matrices Q4_0 de 256 × 256 et 16 × 256 avec leurs biais FP32. Un décodeur indépendant vérifie chaque bloc. Le script écrit aussi les valeurs déquantifiées exactes dans un checkpoint SafeTensors. Les empreintes de `identity.json` portent sur ces valeurs FP32 et celles de `gguf-layout.json` sur les plages GGUF physiques. Les noms des quatre tenseurs restent ceux du module approuvé `gguf_model.py`. Le bureau déployé n’embarque pas la bibliothèque GGUF de test.

```powershell
& $python -I -B tools/model_bridge/tests/gguf_fixtures.py artifacts/verification-stockage
& $python -I -B tools/model_bridge/tests/gguf_storage.py artifacts/verification-stockage
$env:INFINITEGPU_BRIDGE_FIXTURES = (Resolve-Path artifacts/verification-stockage).Path
dotnet test tests/InfiniteGPU.PartitionTests/InfiniteGPU.PartitionTests.csproj -c Release --no-restore -m:1 --filter "FullyQualifiedName~PortableStorageTests.PartitionQuantizedReference"
```

Le dossier `gguf-q4-0` doit être absent au démarrage. Le générateur reproduit le calcul des en-têtes logiques du client, dans l’ordre des offsets GGUF croissants. Les deux exports utilisent les seuls en-têtes. La comparaison finale donne au modèle les mêmes entrées `x[batch,256]` dans les deux cas et vérifie les sorties `scores[batch,16]` calculées par PyTorch. Pour compléter un ancien jeu de sept formats sans le régénérer, ajouter `--extend-spatial` à la première commande et `--include-spatial` à la seconde.

### Essayer une inférence depuis le bureau

Dans **New request**, choisir une tâche, un modèle de requête ou un studio. À l’étape **Run on**, choisir le réseau, ses propres appareils ou le mode mixte. À l’étape **Model**, sélectionner **Inference** et **Python / PyTorch**. Choisir ensemble les deux fichiers ci-dessous et, si le modèle le demande, `state.safetensors`. Le sélecteur Windows suffit. Pour une tâche en inférence, le calcul démarre seulement après la soumission.

`model.py`

```python
from torch import nn

class Project(nn.Module):
    def forward(self, x):
        return (x + 1).square()

def build():
    return Project()
```

`request.json`

```json
{
  "version": 1,
  "source": {"kind":"module","path":"model.py"},
  "inputs": [{"name":"x","dtype":"float32","shape":["batch",3]}],
  "dimensions": {"batch":{"min":1,"max":32,"example":2}},
  "outputs": ["prediction"]
}
```

À l’étape **Inputs**, saisir `[[0,1,2],[-1,-2,3]]` dans **JSON values** ou choisir **File** et fournir le tenseur `float32` de forme `[2,3]` au format NPY. Les références aux anciens fichiers d’exemple dans `request.json` ne fournissent aucune donnée à la tâche. Dans cet exemple, la sortie attendue est `[[1,4,9],[0,1,16]]`.

Pour une tâche en inférence sur desktop 2.0, vérifier la destination et le plafond à l’étape **Review**. Revenir à **Inputs** et changer les données déclenche un nouveau devis à la validation. Au lancement, Python contrôle l’exécution dans le processus isolé de l’émetteur. Le moteur C# délègue les opérations compatibles aux appareils autorisés. Une opération non prise en charge arrête la demande. Les résultats se récupèrent dans **Requests**.

Les studios et modèles de requête conservent un graphe ONNX autonome de 8 Mio au plus. **Inputs** permet de laisser une entrée à fournir à chaque appel ou de fixer une valeur compatible dans le modèle de requête. Seuls les programmes exportables sont disponibles dans ces parcours. Le graphe peut incorporer des poids et des constantes issus des fichiers sélectionnés. Vérifier les droits de transmission aux appareils choisis.

Pour **Training**, préparer le modèle puis fournir le jeu d’entraînement à l’étape **Data**. Le modèle peut calculer sa perte ou recevoir des cibles séparées selon sa signature.

La sélection complète est bornée à 128 Mio, dont 1 Mio pour le code et 2 Mio pour le JSON. Les données numériques produites sont limitées à 32 Mio cumulés. Utiliser des fichiers locaux ordinaires, des tableaux NPY numériques et des noms simples. Les liens, chemins de réseau, tableaux d’objets et fichiers supplémentaires sont refusés. Un modèle exigeant une autre bibliothèque ou des poids volumineux doit être exporté dans l’environnement de son auteur.

Le générateur hors ligne `python -I -B tools/model_bridge/tests/local_modules.py <dossier-neuf>` produit les exemples intégrés. Définir `INFINITEGPU_BRIDGE_FIXTURES` sur ce dossier pour les tests .NET filtrés par `LocalModuleTests`. Depuis `frontend/`, lancer `node --experimental-strip-types --test tests/localModule.test.mjs` et `node tests/localModule.browser.mjs`. Le second test utilise un hôte simulé et vérifie aussi l’annulation, le passage de la signature et l’absence d’envoi.

### Programme Python relu en ligne de commande

Pour brancher un modèle absent des bibliothèques installées, son auteur peut fournir un seul fichier UTF-8 dont une fabrique sans argument, une classe ou une instance produit un `torch.nn.Module`. Le demandeur doit vérifier le code et son empreinte avant de le lancer sur une machine de confiance.

```json
{
  "version": 1,
  "source": {"kind":"module","path":"model.py","entry":"build","weights":"state.safetensors"},
  "inputs": [
    {"name":"x","dtype":"float32","shape":["batch",3],"file":"x.npy"},
    {"name":"target","dtype":"float32","shape":["batch",2],"file":"target.npy"}
  ],
  "dimensions": {"batch":{"min":1,"max":32,"example":2}},
  "outputs": ["prediction","loss"],
  "training": {"loss":"loss","parameters":["weight"],"inputs":["x"]}
}
```

```powershell
& $python -I -B tools/model_bridge/bridge.py export exemple/request.json exemple/graphe --trust-code-sha256 $empreinteApprouvee
& $python -I -B tools/model_bridge/bridge.py run exemple/request.json exemple/valeurs --trust-code-sha256 $empreinteApprouvee --allow-dynamic --capture-segments
```

L'approbation est transmise par l'appelant, jamais par la demande JSON. Les octets compilés sont ceux dont le condensat a été comparé. Les poids sont facultatifs. `run` nécessite les tableaux locaux au format NPY, sans pickle. Il calcule les sorties et les gradients du chemin réellement parcouru. Les segments FX éventuellement observés valent uniquement pour cette invocation. Une branche dépendante des données qui empêche l'export renvoie `dynamic_required`. L'appelant décide explicitement s'il autorise une exécution locale.

Le processus local utilise une liste réduite de variables d'environnement, les modes hors ligne des bibliothèques, un contrôle des ouvertures de fichiers et des tentatives de connexion ou de création de processus. Les extensions natives peuvent contourner un contrôle Python. Cette commande locale est réservée au code de confiance et n'est pas une barrière contre un programme hostile.

## Modèles de bibliothèque

Le chargeur vérifie les chemins, la configuration, les clés, les dimensions et les types. Les poids chargés intégralement doivent être en SafeTensors. Les clés absentes, inattendues ou incompatibles interdisent de présenter une initialisation aléatoire comme des poids chargés. `configOnly:true` réserve l'initialisation locale explicite aux essais de la commande. Les résolutions de classes utilisent les registres installés. Les dépôts qui exigent du code distant sont refusés.

```json
{
  "version": 1,
  "source": {
    "kind":"transformers",
    "task":"auto",
    "path":"snapshot",
    "revision":"4444444444444444444444444444444444444444",
    "externalWeights":[{"file":"state-00000.safetensors","bytes":7144}],
    "adapters":[{
      "path":"adapter-00000",
      "scale":0.625,
      "revision":"5555555555555555555555555555555555555555",
      "externalWeights":[{"file":"adapter-00000.safetensors","bytes":880}]
    }]
  }
}
```

Pour un modèle de base seul, omettre `adapters`. Pour une capture locale à poids intégrés, omettre tous les `externalWeights`. Le mode externe exige des révisions de 40 chiffres hexadécimaux minuscules et des noms de fichiers relatifs uniques. Chaque fichier contient les 8 premiers octets de taille et l'en-tête JSON, ou le fichier complet. Le champ `bytes` indique toujours la taille complète du fichier. Les plages doivent couvrir exactement la charge utile sans chevauchement ni trou.

Les paramètres du modèle sont créés sur `meta`, puis associés à des tenseurs fictifs sur CPU. Les initializers externes ONNX gardent exactement la clé SafeTensors. Leurs trois champs sont `location`, `offset` absolu en octets depuis le début du fichier et `length` en octets. L'hôte relie chaque alias aux octets de la révision vérifiée avant l'inférence. Le graphe seul ne permet pas de déduire le contenu des poids.

### Poids enregistrés sous une autre forme

Pour une capture Transformers par en-têtes, le pont consulte les règles de chargement de la classe installée. Une clé renommée garde son nom physique dans le graphe. Lorsque plusieurs matrices sont regroupées dans le fichier, ou qu’une couche attend plusieurs matrices assemblées, le pont trace les opérations officielles sur des tenseurs virtuels et les place au début du graphe ONNX. Les références aux fichiers restent attachées aux matrices physiques.

Le manifeste donne les noms complets de la classe chargée dans `parameters` et les emplacements vérifiables dans `externalWeights`. Si une transformation est nécessaire, `capture.weightConversions` contient une entrée par groupe. Par exemple, une projection d’attention compacte peut donner les trois paramètres suivants.

```json
{
  "sources": ["nomic_bert.layers.0.attn.Wqkv.weight"],
  "targets": [
    "nomic_bert.layers.0.self_attn.q_proj.weight",
    "nomic_bert.layers.0.self_attn.k_proj.weight",
    "nomic_bert.layers.0.self_attn.v_proj.weight"
  ],
  "operations": ["Chunk"]
}
```

Les sources suivent l’ordre des motifs de la bibliothèque, puis l’ordre numérique des modules pour chaque motif, quel que soit le fichier qui les contient. Les cibles sont les chemins complets de `model.state_dict()`. La passerelle accepte `Chunk`, `MergeModulelist`, `Concatenate` et `Transpose` de la version verrouillée. Elle vérifie la présence de chaque source, la continuité des indices, le type, les formes cibles et la conservation du nombre d’éléments. Une clé de destination ambiguë, une transformation de quantification ou un opérateur tiers interrompent la capture.

Pour les couches à experts compatibles, le pont choisit le calcul matriciel par lots fourni par Transformers. Les indices d’experts restent calculés à l’exécution. La mémoire des projections sélectionnées dépend du nombre de jetons et d’experts actifs.

`python -I -B tools/model_bridge/tests/conversion_fixtures.py <dossier>` génère trois modèles aléatoires locaux. Chaque dossier contient `request.json` à sa racine, les deux fragments du checkpoint et leur index sous `reference/`, puis la configuration et les en-têtes seuls sous `snapshot/`. La vérification réintroduit les octets des poids dans `out/` après l’export. Le fichier `parity.json` donne les erreurs maximales observées sur trois tailles de lots et de séquences. Le cas multimodal exerce le chemin texte seul et n’embarque aucune projection visuelle inutilisée.

Une classe Transformers sélectionnée comme composant Diffusers isolé conserve ses propres noms. Dans une capture de pipeline, les transformations s’appliquent séparément à chaque composant. Une clé physique telle que `infinitegpu.component.text_encoder.layers.0.attn.Wqkv.weight` alimente alors les cibles logiques `text_encoder.layers.0.self_attn.q_proj.weight`, `k_proj.weight` et `v_proj.weight` du même encodeur. Le préfixe du rôle figure aussi dans les paramètres et buffers du manifeste. La commande `python -I -B tools/model_bridge/tests/component_fixtures.py <dossier>` produit les deux parcours avec le même encodeur miniature.

### Sélection des entrées et sorties

- `task` désigne la tâche d'un registre installé, par exemple `image-classification`. `auto` utilise les architectures déclarées par la configuration ou les tables AutoModel de Transformers.
- Les exemples automatiques privilégient les entrées factices de la bibliothèque, puis les formes établies par la configuration et les couches. La taille du lot est dynamique de 1 à 32. Pour la capture Transformers par en-têtes, le pont propose aussi une longueur de séquence variable lorsque la configuration fixe une limite de positions et que le budget d’entrée le permet. Passer `inputs` et `dimensions` pour imposer les longueurs, résolutions ou symboles compatibles avec le programme.
- Les formes acceptent des entiers et des noms de dimensions partagées. Les exemples d'export sans fichier sont synthétiques. `constants` fournit des arguments scalaires et `positional:true` permet un appel positionnel. `outputPaths` associe des noms de sortie à des clés ou indices imbriqués, par exemple `{"scores":"predictions.0"}`.
- Les sorties automatiques sont les tenseurs directs du résultat. Préciser `outputs` et `outputPaths` lorsque des structures imbriquées sont importantes. Une signature ambiguë demande des entrées explicites.

### Identifier une tête de modèle

Quand `config.json` omet `architectures`, le pont interroge les tables AutoModel installées pour cette
classe de configuration. Il compare les signatures de paramètres, groupes de poids partagés, tampons
persistants, dimensions et règles de conversion de chaque classe avec le répertoire des tenseurs.
Les essais utilisent des paramètres abstraits. Le pont lit uniquement les en-têtes dans la voie
à références externes. Le budget autorise 16 classes distinctes au maximum et au plus 1 048 576
couples classe et clé. Si ce budget ne suffit pas, préciser la tâche ou la classe à utiliser.

Lorsqu'une seule classe installée correspond et que l'auteur n'avait déclaré aucune architecture,
le manifeste indique `source.resolution`. Par exemple,
`{"version":1,"method":"registry-weights","tested":3,"matched":1}` atteste trois essais et une
correspondance. `source.className` identifie l'implémentation effectivement capturée. La correspondance
des poids établit une compatibilité de structure. Deux programmes peuvent consommer exactement les mêmes
paramètres et calculer des sorties différentes. L'identité du calcul dépend également du code de la classe,
de ses options, de sa version et de la signature choisie.

En cas d'ambiguïté, `task_selection_required` propose les couples `task` et `className` compatibles.
Si le nom déclaré désigne une classe absente, l’utilisateur doit choisir explicitement une implémentation,
même quand la liste contient une seule alternative. Aucun code externe n’est importé depuis `auto_map`.
Un dépôt qui nécessite son propre code peut être associé à un module local relu et approuvé.

Un checkpoint peut réunir un encodeur complet et plusieurs têtes de prédiction dans des espaces de noms
distincts. Si la classe manque ou n'est pas déclarée, le pont peut proposer **feature-extraction** pour
l'encodeur enregistré dans `AutoModel`. L'utilisateur choisit cette proposition explicitement. Les paramètres
doivent se trouver sous le préfixe déclaré par la bibliothèque, correspondre à tous les paramètres requis
et conserver leurs noms et plages physiques d'origine. Le contrôle refuse un mélange de noms préfixés et
non préfixés, un paramètre absent ou un adaptateur LoRA présenté comme poids de base. Le traitement
des [anciens identifiants de position](https://github.com/huggingface/transformers/blob/f49b28caecaa62d8ada68f639d06aad8b2aea7b6/src/transformers/modeling_utils.py#L4725-L4734)
exige qu'un buffer non persistant de même nom, forme et type existe dans le module. La sortie contient les
représentations de l'encodeur. Un classifieur exige sa propre tête et ses propres poids.

Les contrôles hors ligne `tests/registry_fixtures.py` reproduisent une classe trouvée, une classe absente,
des classifieurs compatibles entre eux et des paramètres liés partagés entre plusieurs têtes de langage.

### Décrire des arguments imbriqués et des axes liés

Avec des entrées explicites, `inputTree` reconstruit les arguments de l'appel à partir des ports du graphe.
Un objet racine représente les arguments nommés. Avec `positional: true`, un tableau représente les arguments
positionnels. Chaque feuille nomme un port déclaré dans `inputs`. Chaque port intervient une seule fois.
Les conteneurs autorisés sont `{"tuple":[…]}`, `{"list":[…]}` et `{"dict":{…}}`. La structure comporte au
plus 8 niveaux et 256 nœuds sous la racine. Aucune expression ou classe Python n’est chargée par cet objet.
Les constantes restent des arguments nommés séparés. Le prétraitement automatique et les appels
`encode` ou `decode` possèdent leur propre signature.

Par exemple, ce fragment décrit un graphe de nœuds avec une matrice de caractéristiques
`x[nodes,4]`, des arêtes `edge_index[2,edges]` en int64, des poids `edge_weight[edges,1]`,
une porte `gate[nodes,1]` et un vecteur `skip[4]` partagé. Les nombres de nœuds et d'arêtes varient
indépendamment. Les indices d'arêtes doivent désigner des nœuds existants. Découper ces tableaux ligne
par ligne sans remapper les indices et conserver les arêtes entre lots changerait le calcul.

```json
{
  "inputTree": {
    "graph": {"dict": {"states":"x", "topology":{"tuple":["edge_index","edge_weight"]}}},
    "controls": {"list":["gate","skip"]}
  }
}
```

Le champ facultatif `relations` associe des longueurs avec une formule entière
`taille = base × scale + offset`. Chaque symbole de base est indépendant. Les chaînes et cycles sont exclus.
Le facteur va de 1 à 65 536, le décalage de −2 147 483 647 à 2 147 483 647. Les bornes de la dimension
dérivée doivent être exactement les images des bornes de départ. Le pont déduit l'exemple dérivé si
`example` est omis. Dans ce fragment, `x[batch,steps,3]` et `memory[batch,extent,3]` entrent dans un tuple.

```json
{
  "positional": true,
  "inputTree": [{"tuple":["x",{"dict":{"history":"memory"}}]}],
  "dimensions": {
    "batch":{"min":1,"max":8,"example":2},
    "steps":{"min":1,"max":32,"example":5},
    "extent":{"min":3,"max":65}
  },
  "relations":{"extent":{"base":"steps","scale":2,"offset":1}}
}
```

Les contrôles s'appliquent aux exemples fournis, à la capture par `torch.export.Dim` et aux données
concrètes du calcul. Le manifeste inclut les `relations` de la demande. L’hôte doit comparer ces règles
aux règles approuvées et vérifier les égalités sur entiers 64 bits avant chaque exécution, y compris
lors d'une réutilisation du graphe. Les seuls noms d'axes ONNX ne font pas respecter une relation affine.

### Prévoir une série temporelle

Une capture Transformers automatique accepte les valeurs observées d’une série dans le port
`past_values`. Le pont examine la signature de `forward`, les dimensions déclarées par la
configuration et la tête de prévision.

* Avec `layout="sequence"`, le port `past_values` contient une seule série FP32 de longueur
  `steps`. Le modèle reçoit une liste contenant ce tenseur 1D. Les ports `mean_predictions` et
  `full_predictions` conservent leurs noms et une dimension de lot fixe de 1. Le profil conserve
  le traitement de la positivité du modèle, qui dépend de la série entière.
* Avec `layout="tensor"`, `past_values` a la forme `[batch,context,channels]` et
  `prediction_outputs` la forme `[batch,horizon,channels]`, avec 1 à 32 exemples. L'intervalle
  de lecture et les canaux sont ceux du modèle. La tête doit donner une prédiction déterministe.

La preuve `capture.timeSeries` décrit `version=1`, `layout`, le contexte et l'horizon. Pour une
liste, le pont choisit le plus grand multiple de la taille d'un bloc respectant trois plafonds.
Il garde un horizon libre dans le contexte déclaré, limite le calcul à 32 blocs et borne le
contexte à 1 024 observations. Le modèle complète à gauche les entrées de 1 à `context-1` valeurs.
Une série plus longue exige une signature explicite. Une projection probabiliste, un sous-ensemble
de canaux ou des covariables obligatoires exigent aussi un appel explicite. Le pont ne présente
aucun état interne de l'encodeur comme une prévision.

**Importer un ancien format de paramètres**

`engine/checkpoint_profiles.py` enregistre des profils locaux qui examinent la configuration et
l'inventaire physique d'un instantané. Le profil `timesfm2_5-original` suit le
[convertisseur Transformers épinglé](https://github.com/huggingface/transformers/blob/f49b28caecaa62d8ada68f639d06aad8b2aea7b6/src/transformers/models/timesfm2_5/convert_timesfm2_5_original_to_hf.py).
Il exige les dimensions et noms de l'ancien format, utilise la classe de prévision 2.5
installée et convertit les projections regroupées avec l'opération de bibliothèque `Chunk`.
Chaque initialiseur ONNX conserve la clé, la forme, le type et les octets du fichier original.

La preuve `source.checkpointConversion` enregistre la version, la méthode, le commit de référence,
les noms de classe et de configuration d'origine, le type cible et les nombres de groupes avant et
après conversion (`physical` et `logical`). Le nom de la classe exécutée reste dans
`source.className`. Les projections figurent dans `capture.weightConversions` par numéro de couche.
Les poids déjà au format de la bibliothèque empruntent leur chemin habituel.
Le profil valide le programme de la version Transformers épinglée. Les preuves numériques portent
sur de petits modèles synthétiques et ne mesurent pas la précision d'un modèle publié.

En signature manuelle du format original, conserver les deux sorties et l'unique historique
dans une liste. Le contexte peut être réduit à un multiple de `patch_length` d'au moins
4 observations. La plage `steps` doit correspondre exactement à `[1, contexte − 1]`.
Par exemple, pour des blocs de 32 observations et un contexte disponible d'au moins 256,
ajouter ces champs à la requête.

```json
{
  "inputs": [{ "name": "past_values", "dtype": "float32", "shape": ["steps"] }],
  "inputTree": { "past_values": { "list": ["past_values"] } },
  "dimensions": { "steps": { "min": 1, "max": 255, "example": 64 } },
  "constants": { "forecast_context_len": 256 },
  "outputs": ["mean_predictions", "full_predictions"]
}
```

Le code `invalid_forecast` signale une signature incompatible avec cette conversion.
Supprimer la signature pour reprendre le profil automatique.

Pour reproduire les comparaisons CPU hors ligne, utiliser le Python de test dans `$python`
et un nouveau répertoire. Les cinq cas couvrent deux formats du même prédicteur à
quantiles, un contexte manuel réduit, un prédicteur à attention et un prédicteur à couches denses. Chaque fichier
`parity.json` contient les écarts absolus pour plusieurs longueurs de série ou tailles de lot.

```powershell
$series = New-Item -ItemType Directory -Path "artifacts/forecast-$([guid]::NewGuid().ToString('N'))"
& $python -I -B tools/model_bridge/tests/forecast_fixtures.py $series.FullName
& $python -I -B tools/model_bridge/tests/structured_transport.py "$series/forecast-original"
& $python -I -B tools/model_bridge/tests/structured_transport.py "$series/forecast-original" --cli
```

Pour auditer une capture du format original avec les seuls en-têtes, passer le dossier
contenant `request.json`, `snapshot/` et `out/` à la commande suivante. Elle compare les
références d'octets du graphe aux en-têtes et vérifie l'ordre des projections Q, K, V.
Elle ne résout aucun emplacement externe du graphe et ne mesure aucune prédiction.

```powershell
& $python -I -B tools/model_bridge/tests/forecast_headers.py "$series/forecast-original"
```

### Vérifier le domaine d'un graphe exporté

Chaque nouvelle capture dynamique par `torch.export` renseigne `capture.guards`. Le champ `axes`
énumère les axes publics dans l'ordre des entrées avec leur symbole, leur minimum et leur maximum.
Les cibles ajoutées après l'export pour calculer la perte ont leur propre contrôle. Une cible fournie
directement à la méthode du modèle fait partie des entrées vérifiées. L'hôte doit vérifier
l'intégralité de la liste et les éventuelles `relations` avant d'accepter un programme réutilisable.

Le pont compare les symboles physiques des entrées, les intervalles fournis par PyTorch et les
prédicats évalués à la capture. Il vérifie les assertions de métadonnées sur les tenseurs fictifs.
`checkedAssertions` compte ces contrôles et les prédicats observés. Les chaînes de diagnostic de
`capture.constraints` restent informatives. Aucune chaîne n'est interprétée comme du code.

La version épinglée de PyTorch peut supposer qu'un axe symbolique comporte au moins deux éléments.
Une méthode qui calcule autre chose pour une ligne exige alors une seconde capture. Pour l'inférence
sans préprocesseur, le pont peut fixer un unique symbole à 1 en conservant ses dépendances affines.
Il vérifie l'ordre et les types des ports, les formes et les poids communs aux deux branches.
Le graphe ONNX final choisit la branche par `If` sur la taille effective de l'axe. Un tel calcul doit
conserver son lot entier. Le champ `singleton` désigne le port, l'axe, le symbole et le nombre de
nœuds FX de cette variante. Chaque branche est limitée à 12 000 nœuds FX et 32 Mio de graphe.

Si l'exemple fourni ne comporte qu'une ligne sur un axe dynamique, le traceur répète ses données
pour représenter aussi un lot plus grand. Les axes liés grandissent selon leurs relations affines.
L'original et les copies doivent tenir ensemble dans le budget d'entrée. Le fichier reçu, les valeurs
du préprocesseur et les arguments d'une exécution dynamique restent inchangés.

Le contrôle inclut les prédicats implicites comme `if x.size(0) - 1`. À la traduction, `squeeze`
ignore les axes non unitaires comme dans PyTorch. Si le rang de la sortie finale change selon la
taille du lot, le contrat est refusé. Chaque indice de `select`, même négatif ou dérivé d'une
dimension, doit rester valide pour toutes les formes de la branche qui l'utilise.

Si une garde requiert plusieurs profils, des données inconnues ou une sortie incompatible, le
périmètre demandé est refusé avec `unsupported_guard`. Fixer les dimensions pour l'appel concerné,
expliciter une branche compatible avec `torch.cond` ou choisir un lancement dynamique local approuvé.

### Décomposer un opérateur ATen

En cas d'échec du traducteur ONNX officiel sur une surcharge ATen identifiée, une seule nouvelle
tentative est admise. Le pont retrouve le nœud typé de PyTorch, vérifie sa présence dans le programme
initial et consulte la table officielle `torch.export.default_decompositions()`. Il écarte notamment
les écritures, l'aléatoire, les opérateurs personnalisés et les graphes à effets de bord. Les
paramètres, constantes, ports et intervalles doivent rester identiques. Une capture avec branche
singleton ou issue d'une chaîne Diffusers conserve sa voie de traduction initiale.

La preuve `capture.decomposition` n'apparaît qu'après succès. Elle conserve le nom exact de la
surcharge ainsi que les tailles du graphe avant et après transformation. La limite initiale est de
12 000 nœuds, puis de 100 000 au plus dans la limite de huit fois la taille initiale plus 64.
Le cas `aten.repeat_interleave.self_int` sans axe explicite est couvert par une comparaison sur
quatre tailles avec les mêmes poids de projection.

```powershell
& $python -I -B tools/model_bridge/tests/guard_fixtures.py $fixtures
& $python -I -B tools/model_bridge/tests/structured_transport.py "$fixtures/guards-singleton" --trust-code-sha256 $empreinteApprouvee
```

### Réutiliser les clés et valeurs d'un décodeur

Pour enchaîner des pas d'inférence, une demande Transformers peut fournir les états du pas précédent.
La source utilise des en-têtes SafeTensors épinglés, une tête installée d’`AutoModelForCausalLM` et la tâche
`text-generation` ou `auto`. La signature est explicite et distincte de la génération depuis un texte.
Chaque pas consomme un seul nouveau jeton par ligne. L'hôte fournit les identifiants, le masque et les états
associés au même modèle. Il transmet les sorties vers les entrées du pas suivant.

```json
{
  "inputTree": {
    "input_ids":"ids",
    "attention_mask":"mask",
    "past_key_values":{"cache":{"kind":"dynamic","layers":[["k0","v0"],["k1","v1"]]}}
  },
  "constants":{"use_cache":true},
  "relations":{"context":{"base":"past","scale":1,"offset":1}},
  "outputs":["logits","presentK0","presentV0","presentK1","presentV1"],
  "outputPaths":{
    "presentK0":"past_key_values.0.0","presentV0":"past_key_values.0.1",
    "presentK1":"past_key_values.1.0","presentV1":"past_key_values.1.1"
  }
}
```

- `ids[batch,1]` et `mask[batch,context]` utilisent des entiers 64 bits. Le masque couvre toutes les
  positions jusqu'au nouveau jeton inclus. La longueur `context` est bornée et commune au lot.
- Chaque paire K/V possède la forme `[batch,kvHeads,length,headDim]` et le même type flottant FP32, FP16
  ou BF16, selon les poids et les opérations disponibles. En mode `dynamic`, `length=past` commence à 1.
  Le préremplissage appartient à l'appelant. Chaque sortie d'état a une longueur de `context=past+1`.
- En mode `static`, une capacité entière remplace `length` sur les entrées et les sorties. Retirer
  `relations` et borner `context` entre 1 et cette capacité. Le pont déduit la position d'écriture de la
  largeur du masque, en travaille une copie et masque les positions inutilisées. Le premier pas peut
  commencer avec des caches nuls. Les `logits` ont la forme `[batch,1,vocabulaire]`.
- Le contrat accepte les décodeurs à attention complète de 1 à 63 couches, sans partage de cache,
  fenêtre glissante ni couches hybrides. Pour L couches, il mobilise 2 + 2L entrées et 1 + 2L sorties
  sur les 128 ports admis dans chaque sens. Les états mobilisent
  `2 × L × batch × kvHeads × length × headDim × octets` par copie. Inclure les entrées, les sorties et les
  temporaires dans le budget de calcul. Le pont contrôle les budgets d'entrée et de sortie à la taille
  maximale déclarée. Un appel de cache n’active ni entraînement, ni adaptateur, ni processeur.

Les programmes d'essai sont générés hors ligne. Les deux scripts locaux doivent être relus avant
d'approuver leur empreinte. Les deux jeux de cache comparent chaque résultat à un calcul PyTorch du
préfixe entier sur plusieurs lots et longueurs, puis réinjectent les états calculés par ONNX Runtime.

```powershell
& $python -I -B tools/model_bridge/tests/structured_fixtures.py $fixtures
& $python -I -B tools/model_bridge/tests/structured_transport.py "$fixtures/tree-graph" --trust-code-sha256 $empreinteApprouvee
& $python -I -B tools/model_bridge/tests/structured_transport.py "$fixtures/cache-dynamic" --cli
```

### Comprendre un refus de capture

Une bibliothèque installée peut renvoyer `diagnostic` en complément des champs habituels `ok`, `code` et
`message`. L’exemple ci-dessous indique les paramètres de l’appel de la bibliothèque.

```json
{
  "ok":false,
  "code":"invalid_signature",
  "message":"Provide named tensor inputs, outputs and valid dimension ranges.",
  "diagnostic":{"version":1,"stage":"signature","required":["sample","timestep"],"optional":["class_labels"]}
}
```

Le champ `stage` vaut `binding` pour la liaison du programme aux poids, `signature` pour l’appel,
`processor` pour les entrées préparées, `capture` pour le traçage, `translation` pour la traduction
ONNX ou `objective` pour l’apprentissage. Les listes facultatives `required` et `optional` proviennent
de la classe installée. Elles contiennent au plus 32 identifiants ASCII au total. Elles décrivent
les arguments Python, qui peuvent inclure des options scalaires. Elles ne prouvent aucun type de tenseur.

Pour une sélection invalide, `invalidParameters` contient au plus 32 indices croissants dans
`training.parameters`, à partir de zéro. L’hôte peut ainsi surligner les entrées à corriger en
réutilisant les noms saisis localement. Un refus ne doit exposer ni données d’entrée, ni trace brute,
ni texte d’exception, ni nom de poids lu dans le dépôt. Le flux de choix de tâche conserve son champ
`choices`. Ignorer tout diagnostic additionnel pour ONNX ou un programme Python local approuvé.

### Préparer une phrase pour Transformers

Pour une inférence Transformers avec poids externes, ajouter un objet `processor` dans `source`.
Laisser la bibliothèque déduire la signature, sans `inputs`, `dimensions`, `positional`, `training` ni constantes.

```json
{
  "text": "Bonjour le monde !",
  "textPair": "Un exemple de texte en français.",
  "maxLength": 11
}
```

Le champ `text` est obligatoire. Une seconde phrase `textPair` sert par exemple à la classification de paires.
Les deux textes comptent au plus 65 536 octets UTF-8 au total. La longueur inclut les jetons spéciaux.
Elle est bornée par le modèle, le tokenizer et `maxLength` (512 par défaut, de 1 à 4 096).
La bibliothèque conserve les jetons spéciaux lors d'une troncature. Une limite incompatible entraîne un refus.

Placer le tokenizer de la même révision dans le dossier `processor/`, à côté de `snapshot/`.
Le modèle fournit sa configuration à `AutoTokenizer` depuis `snapshot/config.json`. Le dossier du tokenizer
accepte uniquement `tokenizer.json`, `tokenizer_config.json`, `special_tokens_map.json`, `added_tokens.json`,
`vocab.txt`, `vocab.json`, `merges.txt`, `tokenizer.model`, `spiece.model`, `sentencepiece.bpe.model`
et `sentencepiece.model`, dans la limite de 32 Mio cumulés. La résolution est locale, sans code distant ni
application d'un modèle de dialogue. Les liens, chemins de redirection et configurations de code personnalisé sont refusés.

La réponse locale sur la sortie standard contient `processor.className`, `processor.sha256`, `processor.length`,
`processor.truncated` et les vecteurs plats de `processor.tokens`. Chaque nom (`input_ids`, `attention_mask`
ou `token_type_ids` selon les ports requis) correspond à une entrée int64 de forme `[1,length]`.
**Ces vecteurs peuvent révéler la phrase.** L'hôte doit les réserver au calcul demandé et éviter de journaliser la réponse.
Le graphe est capturé avec des exemples factices et conserve une longueur symbolique.
Seuls la classe et le SHA-256 du tableau JSON compact UTF-8 `[[nom,taille,sha256],…]` trié par nom ordinal
figurent dans `capture.processor`. Le dossier `processor/` ne modifie pas `source.sha256`.
Le champ `requestSha256` couvre toujours les octets de `request.json`.

### Générer du texte avec une tête de langage

Utiliser le même dossier de tokenizer et les mêmes en-têtes de poids. Ajouter une demande de génération
à `source.processor` et définir `source.task` à `auto`, `text-generation` ou `text2text-generation`.

```json
{
  "text": "Sur le toit, le chat",
  "maxLength": 512,
  "generation": { "maxNewTokens": 32 }
}
```

Le mode automatique consulte la configuration instanciée et les classes installées de
`AutoModelForCausalLM` ou `AutoModelForSeq2SeqLM`. La tâche résolue figure dans `source.task` du
manifeste. Fournir une seule phrase, sans `textPair` ni signature manuelle. `maxNewTokens` est
obligatoire et compris entre 1 et 128. Le worker réserve la place nécessaire aux nouveaux jetons
dans la fenêtre de contexte du modèle causal. Un fichier `snapshot/generation_config.json` de la
même révision peut préciser les identifiants spéciaux. Il entre dans l'empreinte `source.sha256`.

Le profil `capture.generation` décrit la stratégie gloutonne, la famille `causal` ou `seq2seq`, le
vocabulaire, le remplissage et les jetons d'arrêt ou imposés. Chaque étape sélectionne par argmax
le premier identifiant de probabilité maximale. Les autres stratégies de la bibliothèque (échantillonnage,
recherche en faisceau, pénalités et filtres personnalisés) sont hors de ce profil explicite.
La boucle ONNX conserve un seul exemplaire du calcul du modèle. Elle réutilise le résultat de
l'encodeur indépendant de la séquence générée. Le décodeur recalcule à chaque tour son contexte
complété à droite et masqué, sans cache des clés et valeurs. Les projections incompatibles avec
`logits_to_keep` peuvent nécessiter les logits de toutes les positions. Prévoir le coût maximal de
la boucle pour le devis. Le mode glouton exige un modèle exportable avec masque et longueur dynamique.

Les vecteurs privés de l'entrée gardent les mêmes noms. Soumettre des lignes de même longueur utile,
avec un masque entièrement actif. Le graphe renvoie deux sorties int64.

- `generated_ids[batch,maxNewTokens]` contient la suite seule, y compris le premier jeton d'arrêt éventuel.
- `generated_length[batch]` compte les jetons produits pour chaque ligne avant remplissage.
  La boucle s'arrête dès que toutes les lignes ont atteint leur jeton d'arrêt ou que la borne est atteinte.

Décoder uniquement le préfixe valide de chaque ligne, avec `skip_special_tokens=True`. Pour le décodage
Python local, lancer `python -I -B <chemin_absolu>/desktop.py decode` dans un profil isolé contenant
uniquement `request.json`, `snapshot/config.json` et le dossier `processor/` d'origine.
La commande de développement `python -I -B <chemin_absolu>/bridge.py decode request.json`
accepte la même enveloppe et confie le décodage au processus supervisé du pont.

```json
{
  "version": 1,
  "decode": {
    "className": "TokenizersBackend",
    "sha256": "<empreinte de capture.processor>",
    "configSha256": "<SHA-256 hexadécimal des octets de snapshot/config.json>",
    "tokenIds": [5, 6, 2]
  }
}
```

Reprendre la classe et le SHA-256 de `capture.processor` et l'empreinte de la configuration épinglée
par le client. Le worker contrôle ces trois valeurs et renvoie `{"ok":true,"text":"…"}` sur la sortie
standard, dans la limite de 131 072 octets. Il refuse les poids et les fichiers supplémentaires.

### Préparer une image pour Transformers

Avec la même capture automatique, remplacer la phrase par `"processor": {"image":"image.bin"}` dans `source`.
Le fichier `image.bin` se trouve à côté de `request.json`. Le dossier `processor/` reçoit les métadonnées de
la même révision, `preprocessor_config.json` ou `processor_config.json`, éventuellement les deux.
La clé imbriquée `image_processor` du second fichier est prioritaire selon la convention Transformers.
L'hôte vérifie leur empreinte selon la même formule que celle du tokenizer.

Le worker appelle `AutoImageProcessor` avec le moteur PIL local de Transformers. La bibliothèque applique
l'orientation EXIF, la conversion RVB, le redimensionnement, le recadrage et la normalisation prévus par
le processeur. Les images PNG, JPEG, BMP et WebP statiques sont acceptées jusqu'à 16 Mio, 8 192 pixels
par axe et 16 777 216 pixels en entrée. Avant le redimensionnement, la vérification des tailles tient compte
des proportions et du recadrage ultérieur. Une étape dépassant 8 388 608 pixels est refusée.

Seuls la classe et le SHA-256 des fichiers de configuration figurent dans `capture.processor`.
La réponse privée `processor` comporte ces deux champs et un objet `tensors`. Chaque clé correspond à une
entrée du graphe. Par exemple, un petit classifieur produit `pixel_values` de forme `[1,3,8,8]` en
`float32`. Les champs `file`, `bytes`, `dtype`, `shape` et `sha256` décrivent le fichier binaire brut
correspondant dans `out/`. Le nom suit l'ordre des entrées, de `processor000.bin` à `processor007.bin`.
Le stockage est contigu en ordre C, petit-boutiste. Les types acceptés sont `float32`, `int64`, `int32`
et `bool` sur un octet (0 ou 1). Le premier axe vaut 1. Les autres axes sont fixes, strictement positifs,
pour un rang total de 1 à 6. Les tenseurs préparés occupent au plus 32 Mio cumulés.

**Ces fichiers contiennent des données privées.** Avant leur conversion locale en entrées NPY, contrôler
chaque chemin, type, forme, taille et empreinte. Les retirer du dossier destiné à la diffusion du modèle.
Le graphe est capturé avec des tenseurs factices de même signature. Le fichier image reste en dehors de
l'empreinte `source.sha256`.

### Préparer un extrait audio pour Transformers

Utiliser `"processor": {"audio":"audio.wav"}` et placer le WAV à côté de `request.json`.
Le dossier `processor/` accepte les mêmes noms de fichiers que pour une image. Pour le son, Transformers
lit en priorité `feature_extractor`, puis `audio_processor`, dans `processor_config.json`. En l'absence
d'une configuration imbriquée utilisable, fournir `preprocessor_config.json`.

Fournir au plus 30 secondes et 16 Mio en PCM entier de 8, 16, 24 ou 32 bits, en mono ou en stéréo.
Les échantillons stéréo sont convertis en mono par moyenne des deux canaux. La fréquence doit être
comprise entre 8 et 96 kHz et correspondre à celle du processeur du modèle. En cas de refus
`sampling_rate_mismatch`, rééchantillonner le WAV à cette fréquence avant l'envoi.

La bibliothèque applique `AutoFeatureExtractor` hors ligne. Les fichiers privés, la preuve et l'ordre
des tenseurs suivent le même contrat que pour les images. Pour des échantillons directs, le graphe
expose par exemple `input_values` de forme `[batch,T]` en float32. Seul l'axe du lot est symbolique,
de 1 à 32. Une autre durée peut produire une autre signature.

### Associer une phrase à une image ou à un son

Le même champ `source.processor` accepte une phrase et un seul fichier média.

```json
{"image":"image.bin","text":"Bonjour le monde !","maxLength":16}
```

Pour un son, remplacer `"image":"image.bin"` par `"audio":"audio.wav"`. Les limites de chaque média
restent applicables. `processor/` réunit les fichiers locaux du tokenizer et la configuration du média
pour un total de 32 Mio. Une même empreinte couvre l'ensemble du dossier par ordre ordinal de nom.
La composition doit être prise en charge par une classe installée acceptant exactement un tokenizer
et un processeur d'images ou extracteur audio. Les modèles nécessitant d'autres composants, une
configuration additionnelle du constructeur ou un gabarit d'auteur demandent des tenseurs explicites.

Le texte doit être non vide et occuper au plus 65 536 octets UTF-8. `maxLength` vaut 512 par défaut et
peut varier de 1 à 4 096 dans la limite du modèle. En cas de dépassement, `context_exceeded` invite à
raccourcir la phrase. La génération de texte, `textPair` et l'entraînement nécessitent un autre mode.

La réponse privée `processor.tensors` utilise le format binaire du média seul pour tous les tenseurs,
y compris les jetons. Chaque forme décrit une entrée de lot 1. Le second axe des jetons peut porter
le symbole `sequence` dans le manifeste. Vérifier la longueur commune des identifiants et masques dans
les limites de `dimensions.sequence`. Certains modèles comparent toutes les phrases à tous les médias
d'un lot. Découper leurs calculs par couches préserve les comparaisons entre exemples.

```powershell
python -I -B tools/model_bridge/tests/multimodal_fixtures.py <racine-des-tests>
python -I -B tools/model_bridge/tests/diagnostic_transport.py <racine-des-tests>/processor-clip paired
python -I -B tools/model_bridge/tests/diagnostic_transport.py <racine-des-tests>/processor-clap context --cli
```

### Composants Diffusers

Une source `{"kind":"diffusers","path":"snapshot","task":"auto","component":"transformer"}` utilise l’index présent dans le dossier et la configuration du sous-dossier `transformer`. L’hôte peut ainsi exporter un composant à partir des en-têtes seuls. Une capture du débruiteur ne suffit pas à valider le tokenizer, les solveurs et les décodeurs. Pour exécuter une pipeline complète avec `run --allow-dynamic`, fournir tous les composants locaux nécessaires au parcours choisi, avec leurs poids complets, et demander explicitement les sorties numériques.

1. Lire en priorité `modular_model_index.json`, puis `model_index.json`. Conserver l’index à la racine du dossier de capture. Pour une clé de composant, accepter une paire `[bibliothèque, classe]` ou un triplet `[bibliothèque, classe, spécification]`. Si `type_hint` existe, sa paire doit être identique aux deux premiers éléments. Si `subfolder` est renseigné, il doit être égal à la clé. L’hôte fournit le `config.json` dans ce sous-dossier. Les références à d’autres dépôts, variantes ou révisions dans la spécification sont inertes.
2. N’utiliser que des classes des bibliothèques installées. L’entrée `_blocks_class_name` d’une pipeline modulaire doit correspondre aux blocs par défaut de sa classe. Une tâche explicite doit apparaître dans les parcours proposés par ces blocs. Par exemple, `t2va` et `ref2va` sélectionnent des débruiteurs distincts dans une même pipeline. Seuls les composants nécessaires au parcours sont demandés. Dans une pipeline classique, les tâches explicites utilisent les registres AutoPipeline disponibles.
3. Envoyer par composant les alias de fichiers et leurs tailles dans `source.externalWeights`. Les clés de poids ne reçoivent aucun préfixe supplémentaire. La projection par patches et le champ `expand_timesteps` peuvent définir un exemple de tenseur vidéo et le rang du pas de temps. Pour un autoencodeur, `source.operation` peut valoir `encode` ou `decode`. L’encodage renvoie le mode déterministe de la distribution quand elle existe. Le décodage renvoie l’échantillon. Les deux opérations s’exportent séparément. Un codec vidéo causal qui déclare ses facteurs de compression peut proposer une grille latente de 2 × 4 × 4. Fournir une signature explicite pour les résolutions et durées retenues par l’application.
4. Conserver les fichiers `scheduler_config.json` dans leurs sous-dossiers respectifs. Un solveur détermine les pas et met les latents à jour à partir des prédictions successives. S’il existe plusieurs flux, un solveur peut avoir sa propre grille temporelle. La validation de la pipeline exige alors une comparaison à chaque étape sur chaque flux.

Pour les débruiteurs qui réunissent trois suites de jetons, la signature automatique reconnaît les dix arguments attendus et vérifie les couches de projection. Les seuls tenseurs portant l’axe du lot sont `hidden_states`, `encoder_hidden_states` et `audio_hidden_states`. Les vecteurs entiers `video_indices`, `text_indices` et `audio_indices` partitionnent l’ordre commun. `token_tags` indique le flux de chaque jeton, `position_ids` contient ses trois coordonnées et `timestep_indices` pointe dans le vecteur flottant `timestep`. Le producteur des entrées doit garantir cette partition, les limites des indices et la cohérence des positions. Les longueurs des trois flux, du vecteur des temps et de la séquence commune sont symboliques.

Le générateur `tests/packed_fixtures.py <dossier-neuf>` crée un exemple hors ligne pour l’hôte. `reference/` contient une miniature aléatoire et deux solveurs de la bibliothèque, `snapshot/` les métadonnées et le seul en-tête, `request.json` une capture, et les fichiers NPY les entrées et valeurs de référence. Copier le fichier SafeTensors de la référence sous l’alias demandé seulement après la capture pour exécuter le graphe. Les tests comparent les deux sorties sur trois géométries, puis les latents après chaque étape des deux solveurs.

Le générateur `tests/video_chain.py <dossier-neuf>` compare une pipeline Wan entièrement synthétique au calcul de la même pipeline dont les trois réseaux s’exécutent sous ONNX Runtime CPU. Chaque sous-dossier `text_encoder/`, `transformer/` et `vae/` contient une requête de capture, les seules métadonnées sous `snapshot/`, le graphe et les poids réassociés sous `out/`. Les deux appels à l’encodeur et les six prédictions du débruiteur permettent le guidage du texte sur trois pas. Après chaque mise à jour des latents, puis après le décodage et le traitement des cinq images, les tests comparent les tenseurs à la bibliothèque installée. Les pas et coefficients se trouvent dans `trajectory.json`, les écarts dans `parity.json`. Le tokenizer, le solveur et les traitements de la pipeline restent ceux de Diffusers et Transformers.

Les tailles, paramètres et données d’essai sont synthétiques. Cette vérification de l’implémentation installée ne valide ni une révision du Hub, ni sa licence d’utilisation, ni un rendu final sur des poids réels.

### Capturer aussi le guidage, le solveur et le décodage

Pour demander un graphe unique, attribuer un `component` à **chaque** fichier d’en-tête. Le nom correspond à la clé déclarée dans `model_index.json`. L’exemple ci-dessous utilise les tailles de la miniature générée par `tests/pipeline_fixtures.py`. L’hôte fournit les configurations des trois réseaux, le dossier du tokenizer et le `scheduler/scheduler_config.json` de la révision choisie. Les alias globaux contiennent exclusivement la taille d’en-tête et le JSON SafeTensors.

```json
{
  "version": 1,
  "source": {
    "kind": "diffusers", "path": "snapshot", "task": "text-to-video",
    "revision": "cccccccccccccccccccccccccccccccccccccccc",
    "externalWeights": [
      {"component": "text_encoder", "file": "state-00000.safetensors", "bytes": 25600},
      {"component": "transformer", "file": "state-00001.safetensors", "bytes": 59608},
      {"component": "vae", "file": "state-00002.safetensors", "bytes": 665236}
    ]
  },
  "constants": {
    "prompt": "yellow cube", "negative_prompt": "gray",
    "height": 16, "width": 16, "num_frames": 5, "num_inference_steps": 3,
    "max_sequence_length": 8, "guidance_scale": 2
  }
}
```

Le worker utilise le véritable tokenizer local et la préparation du texte de la bibliothèque. Le dossier du tokenizer contient sa configuration et son vocabulaire local, par exemple `tokenizer.json` ou un fichier SentencePiece `spiece.model`. Le champ `capture.pipeline.tokens` du manifeste contient les vecteurs privés d’identifiants et de masques. L’hôte les transforme en entrées int64 de forme `[1,L]` et retire ces valeurs de toute preuve à partager. Les identifiants peuvent permettre de reconstruire le texte.

Le bruit initial `latents` est une entrée float32 issue de la graine choisie. Pour `image-to-video`, fournir aussi l’image RVB `image` en float32 de forme `[1,3,H,W]` dans l’intervalle [0,1]. Les deux parcours vidéo renvoient `frames` de forme `[1,F,3,H,W]` en float32. Pour `text-to-image`, omettre `num_frames`. L’encodeur peut ne déclarer aucun masque. Le résultat `images` est alors un tenseur float32 de forme `[1,3,H,W]`. Une pipeline qui exige un filtre ou un traitement non exportable est refusée.

| Paramètre | Valeur par défaut | Limites |
|---|---:|---|
| `prompt` | obligatoire | 1 à 4 096 caractères, texte non blanc |
| `negative_prompt` | vide | 4 096 caractères, vide si le guidage vaut 1 |
| `height`, `width` | 256 | multiples de 16 de 16 à 2 048 |
| `num_frames` | 5 | 1 à 129, au plus 16 777 216 pixels cumulés |
| `num_inference_steps` | 3 | 1 à 16 |
| `max_sequence_length` | 128 en vidéo, longueur native en image | 1 à 512, longueur native obligatoire si le tokenizer l’impose |
| `guidance_scale` | 2 | 1 à 30, les entrées négatives sont omises à 1 |

La géométrie doit aussi respecter les facteurs de compression de l’autoencodeur, la grille de patches du débruiteur et les ressources du poste. Les modèles numériques sont construits sur `meta`. La trace FX suit le code installé avec de faux tenseurs pour les paramètres et les données de l’utilisateur. Les décisions du calendrier qui dépendent seulement des constantes restent sur CPU pendant la capture. Les appels du solveur sont déroulés pour le profil demandé. Un branchement Python dépendant des entrées, une source de hasard supplémentaire, une préparation du texte incompatible ou un profil qui dépasse les limites provoquent un refus. Le chemin n’autorise ni code distant, ni entraînement, ni repli dynamique automatique.

Chaque initializer externe de ce graphe porte le nom `infinitegpu.component.<rôle>.<clé originale>`. L’hôte vérifie le rôle par le répertoire d’origine du fichier, puis la correspondance exacte de la clé, du type, de la forme et de la plage de données. Le graphe peut réutiliser un même initializer à plusieurs étapes et ignorer certains paramètres de la partie inutilisée d’un réseau. La capture classique d’un seul composant conserve ses clés originales.

Un graphe global de plus de 65 536 nœuds passe par l’optimiseur ONNX Script avant la réassociation des poids externes. Le pont vérifie que les entrées, les sorties et les versions sont conservées. Si le graphe reste trop grand, il est refusé. Les profils exportables dépendent aussi du budget mémoire et du délai de l’hôte.

Pour rejouer les trois miniatures hors ligne, utiliser `python -I -B tools/model_bridge/tests/pipeline_fixtures.py <dossier-neuf> --task <tâche>` dans l’environnement dédié. Avec `--stage prepare`, le générateur s’arrête après la préparation. Lancer ensuite le worker dans le dossier, puis le générateur avec `--stage check` pour comparer deux textes, bruits et, le cas échéant, images d’entrée sur le même ONNX. Les réseaux Wan et le couple CLIP et U-Net de ces tests ont leurs propres poids aléatoires. Leurs performances ne préjugent pas de la capacité à capturer un modèle lourd.

Les mentions supplémentaires de la bibliothèque SentencePiece figurent dans [RUNTIME-NOTICES.txt](RUNTIME-NOTICES.txt).

### Fichier LoRA fourni sans configuration

L’hôte choisit le fichier et la base, vérifie leurs révisions et leurs licences séparément, puis prépare un `adapter_config.json` de données. Le fichier suivant associe deux paires de rangs éventuellement différents à deux projections d’une base miniature. Les valeurs sont lues dans les plages des deux tenseurs scalaires après vérification de leur en-tête SafeTensors.

```json
{
  "version": 1, "format": "lora", "prefix": "diffusion_model.",
  "scaling": "alphaOverRank",
  "scalars": {
    "diffusion_model.attention.query.alpha": 4,
    "diffusion_model.attention.value.alpha": 8
  }
}
```

Le préfixe est littéral et peut être vide. Après son retrait, chaque nom doit correspondre à un module exact de la base. Les suffixes `lora_A.weight` et `lora_B.weight`, `lora.down.weight` et `lora.up.weight`, ou `lora_down.weight` et `lora_up.weight` s’utilisent par paires complètes. Le rang de chaque cible vient de la forme de A et doit correspondre à celle de B. Un fichier d’entraînement, une quantification ou un autre type d’adaptateur ne sont pas interprétés comme des paires manquantes.

Avec `alphaOverRank`, la correction vaut `scale × alpha / rang × B @ A`. `scalars` doit couvrir exactement les clés `.alpha` présentes. Les valeurs sont finies, strictement positives et représentables dans le type du fichier. En lecture locale complète, le chargeur les compare aux octets. Avec les seuls en-têtes, la vérification des plages revient à l’hôte. S’il manque un scalaire pour certaines cibles, fournir explicitement `"alpha": 16` pour ces seules cibles. Lorsque le coefficient est déjà incorporé dans les facteurs et qu’aucun scalaire n’est présent, choisir `"scaling": "baked"` sans `alpha` ni `scalars`. Le multiplicateur `scale` de la requête s’applique dans les deux cas.

Pour une disposition établie par le programme de la base, on peut décrire une projection par un nom exact et une suite d’opérations sur les lignes de B. Chaque entrée de `projections` déclare le nom après retrait du préfixe et les modules cibles. Exemple miniature avec deux têtes et trois projections de largeur quatre par tête.

```json
{
  "version": 1, "format": "lora", "prefix": "", "scaling": "alphaOverRank", "alpha": 6,
  "projections": [
    {"source":"packed","targets":["attention.query","attention.key","attention.value"],
     "reshape":[2,3,4],"transpose":[1,0,2]},
    {"source":"paired","targets":["intermediate.dense"],"chunks":[1,0]}
  ]
}
```

La première entrée regroupe les lignes par projection avant la découpe selon les dimensions de sortie. La seconde échange deux moitiés de même taille. Ces opérations apparaissent dans le graphe ONNX. Les matrices sources gardent leur nom, leurs dimensions et leurs plages de stockage. A reste partagée. Les permutations ne se déduisent pas de la forme seule. Le choix du programme, des encodeurs, du traitement des entrées et des décodeurs reste nécessaire pour exécuter une tâche complète.

Le générateur `python -I -B tools/model_bridge/tests/raw_adapter_fixtures.py <dossier-neuf>` prépare une base locale et des coefficients scalaires. Ajouter `--projected` pour le cas à projections liées. Les deux exemples utilisent des paramètres synthétiques et un calcul dense indépendant pour la référence.

### Adaptateurs PEFT

Chaque adaptateur local fournit `adapter_config.json` et des couples `lora_A.weight` et `lora_B.weight`. La base est fournie séparément. Le chargeur ne suit jamais une URL, un nom de base ou une classe indiquée par l'adaptateur. Une révision figée déclarée par l'adaptateur doit correspondre à la base. Les noms de cibles sont des suffixes littéraux, jamais des expressions régulières reçues du dépôt.

Les couches linéaires, les convolutions 1D à 3D sans groupes et les projections Conv1D de Transformers sont contrôlées avant injection. Les rangs et coefficients peuvent varier par cible. Le facteur effectif est `scale × alpha / rang` en LoRA ou `scale × alpha / √rang` en rsLoRA. Les cibles de plusieurs adaptateurs doivent être disjointes. Un facteur manquant, des poids supplémentaires, un DoRA, un biais entraîné ou une variante non représentable entraînent un refus explicite. Ce chemin vérifie l'inférence des adaptateurs. La mise à jour des poids LoRA relève du moteur d'apprentissage dédié.

## Apprentissage supervisé

### Snapshot Transformers complet

```json
{
  "version":1,
  "source":{"kind":"transformers","task":"auto","path":"snapshot"},
  "training":{
    "objective":{"kind":"crossEntropy","output":"logits","target":"labels"},
    "artifacts":"sgd"
  }
}
```

La projection reliée aux logits est identifiée dans le graphe ONNX capturé. Un nom de couche seul ne suffit pas. Le mode automatique reconnaît une projection finale Gemm ou MatMul et son biais éventuel. Si elle reste ambiguë, fournir `training.parameters` avec les clés exactes du modèle. La bibliothèque fonctionne en mode évaluation afin de figer les effets tels que le dropout. La dérivation porte sur la perte explicite et les variables sélectionnées.

| Objectif | Sortie attendue | Cible fournie par le jeu de données |
| --- | --- | --- |
| `crossEntropy` | Logits flottants `[batch, classes]`, au moins deux classes | `int64[batch]`, indices de 0 à classes − 1 |
| `mse` | Matrice `[batch, largeur]` en sélection automatique, tenseur flottant de rang quelconque en sélection explicite | Même forme et même type que la sortie |

Le manifeste inclut `capture.objective`. Pour une matrice de prédictions Transformers de largeur connue, il indique aussi `capture.head.selection`, `capture.head.parameters` et `capture.head.width`. La liste `trainingArtifacts.inputs` donne les données à préparer, toutes les cibles comprises. Une demande explicite avec `training.loss` au lieu de `training.objective` permet d'utiliser la perte scalaire native d'un modèle entraînable, ses propres entrées, sorties et paramètres.

Lorsque `capture.head` existe, la réponse JSON du desktop contient l’objet `supervised`. Les champs `task`, `className`, `selection`, `parameters`, `width`, `objective` et `inputs` résument la sélection et les tenseurs à fournir. `classes` donne le nombre de catégories en classification et vaut `null` en régression. Un refus `task_selection_required` inclut `choices`. Pour réessayer après sélection, recopier les deux champs `choices[i].task` et `choices[i].className` dans `source`.

### Entraîner un sous-ensemble avec une base gelée

Seuls les paramètres à mettre à jour doivent tenir dans le fichier de travail du poste qui prépare le modèle. La bibliothèque installée sert à capturer le calcul sur des tenseurs virtuels. Le programme portable référence les plages physiques des poids gelés. Les étapes qui calculent les gradients doivent disposer des poids de leurs couches, des activations et de la mémoire nécessaire aux conversions.

```json
{
  "version":1,
  "source":{
    "kind":"transformers","task":"auto","path":"snapshot",
    "revision":"7777777777777777777777777777777777777777",
    "externalWeights":[{"file":"state-00000.safetensors","bytes":12345678}]
  },
  "training":{
    "artifacts":"sgd",
    "objective":{"kind":"mse","output":"logits","target":"labels"},
    "frozen":{"version":1,"selection":"automatic"}
  }
}
```

Remplacer la révision et la taille d'exemple par les valeurs du dépôt épinglé. `snapshot/` contient uniquement `config.json` et les en-têtes SafeTensors complets avec leurs huit octets de longueur. La taille `bytes` désigne toujours le fichier entier au dépôt. Le contrat refuse les fichiers complets dans ces emplacements.

| Sélection | Paramètres mis à jour |
|---|---|
| `automatic` | La projection finale reconnue dans le graphe et son biais éventuel. |
| `explicit` | Les noms logiques exacts dans `training.parameters`. L'objectif peut aussi être une moyenne scalaire calculée par la bibliothèque, déclarée dans `training.loss` et `outputs`, avec ses propres `inputs`. |
| `adapter` | Les paires A et B de toutes les cibles PEFT LoRA déclarées dans `source.adapters`. Fournir la configuration et les en-têtes de chaque adaptateur. Ce parcours déterministe exige un facteur non nul et `lora_dropout` nul. |

Le calcul est limité aux paramètres associés chacun à une clé physique sans transformation structurelle. Les transformations prises en charge pour les poids gelés restent applicables. Une clé partagée se sélectionne une seule fois sous le nom canonique de la bibliothèque. Il faut conserver au moins un tenseur gelé. Les modes `automatic` et `adapter` sont réservés aux modèles Transformers. La régression explicite calcule la moyenne des erreurs quadratiques sur tous les axes, y compris les axes spatiaux et temporels. La taille des cibles doit suivre celle des prédictions dans chaque lot.

1. Lancer `desktop.py` sans argument pour une bibliothèque installée ou avec l'approbation décrite ci-dessous pour un module local. L'équivalent en ligne de commande est `bridge.py export request.json out`, avec la même approbation si nécessaire. Le premier passage écrit exclusivement `out/selection.json` et renvoie `{"ok":true,"selection":"selection.json"}`. Vérifier `version`, `sourceSha256` et les liaisons ordonnées de `parameters`. Chaque objet contient `parameter` pour le nom logique, `file` pour l'alias local et `name` pour la clé physique. Vérifier la révision, le fichier, le type, la forme et les bornes exactes de chaque plage avant lecture.
2. Déplacer ce reçu à côté de `request.json`. L'hôte doit lire et authentifier les plages sélectionnées. Il convertit chaque valeur FP16 ou BF16 en FP32 et écrit `trainable.safetensors` à côté du reçu, sous les clés logiques. Ce fichier doit contenir exactement les tenseurs sélectionnés, finis et de forme inchangée. Il est limité à 128 Mio en-tête compris et à 1 023 paramètres. Le convertisseur ne peut pas vérifier les octets distants à partir des en-têtes seuls.
3. Relancer la même commande sur un emplacement de sortie neuf, sans changer la demande. La passerelle recalcule la sélection et contrôle le reçu avant de lire le fichier FP32. Le second passage produit `model.onnx`, `manifest.json`, `training.onnx`, `optimizer.onnx` et `initial.ckpt`. Les poids gelés FP16 ou BF16 gardent leur type et leur taille dans `externalWeights`. Des opérateurs ONNX `Cast` les convertissent en FP32 dans le graphe. Les paramètres modifiables restent surchargeables via `parameter0`, `parameter1` et les ports suivants.

La preuve `trainingArtifacts.frozen` reprend la sélection, ses liaisons, `computeDtype` fixé à `float32`, l'empreinte `trainableSha256` et les ports privés `ports[].name` associés aux clés physiques gelées `ports[].weight`. Les métadonnées `infinitegpu.training.sourceSha256`, `infinitegpu.training.revision` et `infinitegpu.training.trainableSha256` de `training.onnx` lient l'état initial au snapshot. La limite de 65 536 entrées porte sur le graphe ORT final, y compris les accumulateurs et le contrôle de remise à zéro.

Le graphe portable calcule la perte et les gradients. Le graphe d'entraînement terminal ne contient aucune référence externe et n'embarque aucun des poids gelés. Le worker terminal ouvre le checkpoint et applique les gradients reçus au vecteur FP32. **Ne jamais lancer `TrainStep` sur ce graphe privé**. Les ports `ig_frozen_NNNNN` n'appartiennent ni au jeu de données ni aux entrées à demander à l'utilisateur. Le découpage par entrées qui exige un entraînement complet local doit rester désactivé pour ce type de preuve.

Les scripts de `tests/frozen_fixtures.py` créent des miniatures hors ligne et comparent les sorties, gradients et mises à jour successives aux bibliothèques d'origine. Le dossier `reference/` et l'éventuel `reference-adapter/` restent du côté de l'hôte de test.

### Décrire un programme local ou un composant Diffusers à base gelée

L’auteur du programme local fournit sa signature sans la révision ni les alias, que l'hôte ajoute après sélection des poids. Voici l’exemple de `tests/frozen_source.py` où le programme calcule lui-même sa perte.

```json
{
  "version":1,
  "source":{"kind":"module","path":"model.py","entry":"build"},
  "inputs":[
    {"name":"x","shape":["batch",4],"dtype":"float32"},
    {"name":"labels","shape":["batch",3],"dtype":"float32"}
  ],
  "dimensions":{"batch":{"min":1,"max":8}},
  "outputs":["logits","loss"],
  "training":{
    "artifacts":"sgd","loss":"loss",
    "frozen":{"version":1,"selection":"explicit"},
    "parameters":["readout.weight","readout.bias"]
  }
}
```

Les deux passages utilisent `python -I -B desktop.py export --trust-code-sha256 <empreinte-approuvée>`. L’empreinte porte sur les octets du code relu, y compris le BOM. Elle vient de l’hôte et ne peut pas être déclarée dans la requête. Toute modification du code impose une nouvelle approbation et un nouveau reçu. L’hôte vérifie également l’identité des autres fichiers de la demande à chaque passage.

Pour un composant de bibliothèque, l’hôte prépare `snapshot/model_index.json` ou `snapshot/modular_model_index.json`, `snapshot/unet/config.json` et les seuls en-têtes à la racine de `snapshot/`. La déclaration `unet` de l’index identifie la classe installée. Les éventuels liens vers d'autres dépôts sont ignorés. Une configuration autonome sans composant peut se trouver directement dans `snapshot/config.json` sans aucun index. L’exemple ci-dessous utilise la sortie `sample` d’un débruiteur comme prédiction et ajoute une cible `labels[batch,3,8,8]` en FP32.

```json
{
  "version":1,
  "source":{
    "kind":"diffusers","task":"auto","path":"snapshot","component":"unet",
    "revision":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",
    "externalWeights":[{"file":"state-00000.safetensors","bytes":12345678}]
  },
  "inputs":[
    {"name":"sample","shape":["batch",3,8,8],"dtype":"float32"},
    {"name":"timestep","shape":["batch"],"dtype":"int64"}
  ],
  "dimensions":{"batch":{"min":1,"max":8}},
  "outputs":["logits"],"outputPaths":{"logits":"sample"},
  "training":{
    "artifacts":"sgd","objective":{"kind":"mse","output":"logits","target":"labels"},
    "frozen":{"version":1,"selection":"explicit"},
    "parameters":["conv_out.weight","conv_out.bias"]
  }
}
```

Le script suivant prépare quatre références sur des poids synthétiques. `frozen-module/author/` contient les fichiers de l’auteur, `identity.json` les empreintes et `steps.json` les quatre mises à jour de référence. `frozen-module-mse` confie au moteur le calcul de la même perte. `frozen-diffusers` exerce le débruiteur et `frozen-tokens` utilise une signature Transformers automatique avec des cibles `[batch,sequence,3]` et vérifie aussi une seconde longueur de séquence. Le second script reproduit les deux passages dans deux processus indépendants sur ces seuls fichiers de test.

```powershell
python -I -B tools/model_bridge/tests/frozen_program_fixtures.py <racine-des-tests>
python -I -B tools/model_bridge/tests/frozen_transport.py <racine-des-tests>/frozen-module
```

### ONNX d'inférence

```json
{
  "version":1,
  "source":{"kind":"onnx","path":"model.onnx"},
  "training":{
    "parameters":["W","b"],
    "objective":{"kind":"mse","output":"prediction","target":"target"},
    "artifacts":"sgd"
  }
}
```

Le modèle ONNX d'origine doit être autonome, IR 4 à 10, opset standard 11 à 21. Les références externes, opérateurs privés, fonctions et sous-graphes de contrôle ne passent pas cette voie. Les anciens opsets compatibles sont convertis vers 18. Le modèle peut déjà produire une perte scalaire, auquel cas utiliser `"loss":"nomDeLaPerte"` à la place de `objective`. Les paramètres sont explicites. `training.inputs` peut aussi demander les gradients d'entrées flottantes.

Le générateur officiel Microsoft calcule le graphe des dérivées. Les opérations privées que la passerelle sait traduire sont abaissées vers les opérations ONNX standard. Une opération inconnue ou une incohérence de forme fait échouer la conversion. La sortie portable ne contient aucun opérateur privé.

### Fichiers et comportement SGD

L'export produit `model.onnx` et `manifest.json`. Chaque variable entraînable est une entrée ONNX munie d'un initializer par défaut. ONNX Runtime l'expose par `get_overridable_initializers()`. Les champs `parameter` et `input` des sorties `gradient` relient chaque gradient à son tenseur. Les paramètres et variables remplacés lors d'un nouveau pas se relient par le nom, jamais par un tri lexical.

Avec `training.artifacts:"sgd"`, les trois fichiers supplémentaires sont `training.onnx`, `optimizer.onnx` et `initial.ckpt`. La perte doit être une moyenne scalaire sans pondération ni classe ignorée. Les exemples doivent être indépendants entre lignes du lot et l'exécution déterministe. Le worker accepte ici les poids entraînables FP32 et les données embarquées. Les poids gelés externes ne sont pas transmis à ce worker. Sur plusieurs lots ou workers, pondérer chaque contribution par son nombre réel d'exemples.

Pour le découpage par exemples, déclarer le même symbole de lot sur le premier axe des entrées concernées, par exemple `x[batch,4]` et `labels[batch,2]`. Les coefficients communs tels que `gain[]`, `bias[4]` et `context[1,4]` accompagnent intégralement chaque lot, même lorsque celui-ci contient quatre exemples. Les deux variantes `sgd-shared` de `tests/paired_fixtures.py` comparent les mises à jour avec une cible fournie et avec une perte déjà intégrée au graphe.

Le graphe SGD contient `com.microsoft.SGDOptimizerV2` et un `Squeeze` ONNX sans axes ni attributs appliqué uniquement à son booléen terminal. Le schéma ORT 1.19.2 infère un scalaire et le noyau CPU produit un vecteur de longueur un. Cette normalisation évite un avertissement au chargement ou à chaque pas et ne transforme aucun poids. Les paramètres initiaux sont dans le checkpoint et le SGD est sans moment.

## Provenance et intégration

- `version:1` identifie le contrat. `runtime`, `mode`, `versions`, `bridgeSha256` et `requestSha256` identifient le chemin et les versions utilisées. Le SHA-256 de la demande porte sur les octets du JSON reçu.
- `source.sha256` d'un snapshot vaut le SHA-256 UTF-8 d'un JSON compact des entrées triées par chemin relatif ASCII avec séparateur `/`. Une entrée est `[chemin, tailleComplète, empreinteHexMinuscule]`. L'empreinte porte sur les octets complets ou, en mode externe, les 8 octets de taille et l'en-tête. Les adaptateurs ajoutent dans l'ordre `["adapter", revision, scale, sha256Adaptateur]`. Le nombre `scale` suit la représentation JSON de Python pour un flottant. Un fichier ONNX autonome ou un programme approuvé sans en-tête externe utilise directement le SHA-256 de ses octets.
- `source.stateSha256` vaut `null` pour les données externes. L'empreinte des métadonnées identifie la structure du checkpoint. L'hôte doit vérifier les révisions, autorisations, longueurs et contenus avant d'associer les poids.
- `graph` donne la taille, l'empreinte, la version IR, l'opset et les opérations effectivement émises. Les graphes PyTorch utilisent l'opset 18. `capture` décrit les nœuds FX et les contraintes disponibles, sans promettre de noyau ni de stratégie de partition.
- `trainingArtifacts.graphSha256` est le SHA-256 de la concaténation des deux empreintes binaires de `training.onnx` et de `optimizer.onnx`, dans cet ordre. Chaque entrée inclut son propre nom, sa taille et son empreinte. `parameters` associe la clé d'origine, le nom du checkpoint et le port de gradient.

## Schémas et vérification

### Rejouer les captures d'un corpus de test

Le script `tests/proof_corpus.py` reprend un corpus de miniatures existant et crée un dossier
distinct. La demande doit correspondre à l’empreinte enregistrée. Seuls les octets des programmes
Python synthétiques relus pour cette suite sont approuvés. Un modèle étranger au corpus exige le
parcours d’approbation normal. Ce script de test ne fait pas partie du convertisseur embarqué.

```powershell
$source = "artifacts/engine-v2/fixtures"
$nouveau = "artifacts/engine-v2/fixtures-proof"
& $python -I -B tools/model_bridge/tests/proof_corpus.py $source $nouveau --inspect
if ($LASTEXITCODE -ne 0) { throw "Corpus invalide" }
& $python -I -B tools/model_bridge/tests/proof_corpus.py $source $nouveau
if ($LASTEXITCODE -ne 0) { throw "Validation incomplète" }
$env:INFINITEGPU_BRIDGE_FIXTURES = (Resolve-Path $nouveau).Path
```

Le premier appel valide les chemins, les requêtes et les approbations sans charger les modèles.
Le second sépare la capture d'inférence, l'entraînement et la comparaison numérique dans trois
processus successifs. Les deux bibliothèques natives ORT restent ainsi séparées. Les sélections de
poids gelés sont recalculées depuis les en-têtes et les octets FP32 doivent correspondre à l'oracle
d'origine. Le contrôle final relit chaque sortie avec ONNX Runtime ou compare les tableaux d'un
lancement Python local aux fichiers attendus. Pour les formats de stockage, il utilise les tenseurs
FP32 de référence dont chaque empreinte est vérifiée. Le décodage des formats physiques est testé
séparément par la suite .NET. Les rapports `verification-inference.json`, `verification-training.json`
et `verification-numeric.json` sont créés dans le nouveau dossier après réussite de chaque étape.
Le fichier `verified.json` n’apparaît qu’après contrôle de la couverture de chaque phase et de
l’empreinte commune du pont. La comparaison refuse un intervalle d’entrée plus étroit ou une
égalité nouvelle entre deux dimensions auparavant indépendantes.

### Contrôler les schémas de bibliothèque

`generate_schemas.py` produit `schemas-v1.json.gz` à partir de l'historique ONNX et des schémas ATen de la version verrouillée. Le GZIP a une date fixe et contient un objet JSON avec `version`, `sources` et `operators`. La clé d'une entrée réunit dialecte, domaine, nom, surcharge et version. Les informations de position, optionalité, attributs, alias, mutations et types décrivent un contrat. Seul le registre d'implémentations du moteur peut confirmer qu'un noyau est disponible sur une machine. Les mentions de licence figurent dans `SCHEMA-NOTICES.txt`.

```powershell
& $python -I -B tools/model_bridge/generate_schemas.py --check
& $python -I -B tools/model_bridge/tests/paired_fixtures.py artifacts/comparaison-neuve
```

La deuxième commande produit une capture Transformers et un graphe de dérivées issu de l'ONNX d'inférence avec les mêmes poids BERT. Elle crée aussi un modèle à douze paramètres pour contrôler l'ordre des buffers et deux cas à entrées partagées. Chaque `steps.json` contient les quatre mises à jour de référence calculées avec PyTorch. Les scripts `library_fixtures.py`, `adapter_fixtures.py`, `video_fixtures.py`, `supervised_fixtures.py`, `conversion_fixtures.py` et `multiformat_fixtures.py` créent des miniatures locales. Les tests ne récupèrent aucun poids sur le Hub.

Pour vérifier les préprocesseurs sur un nouveau dossier, exécuter les commandes suivantes à la racine du dépôt.
Les générateurs calculent des références locales avec Transformers et PyTorch. Le script de vérification rejoue
chacune des captures dans un dossier vide avec les seuls en-têtes de poids, la configuration et l'entrée privée.
Il vérifie le rapport, les empreintes des fichiers et la signature sans imprimer les données préparées.

```powershell
$fixtures = "artifacts/preprocesseurs-neufs"
New-Item -ItemType Directory -Path $fixtures -ErrorAction Stop | Out-Null
foreach ($generator in "processor", "image", "audio", "generation") {
    & $python -I -B "tools/model_bridge/tests/${generator}_fixtures.py" $fixtures
    if ($LASTEXITCODE) { throw "Échec de la génération $generator" }
}
foreach ($case in "processor-text", "processor-vision", "processor-audio", "processor-audio-features",
                  "generation-causal", "generation-seq2seq") {
    foreach ($entrypoint in "desktop", "bridge") {
        & $python -I -B tools/model_bridge/tests/processor_host.py "$fixtures/$case" $entrypoint
        if ($LASTEXITCODE) { throw "Échec de la vérification $case avec $entrypoint" }
    }
}
& $python -I -B tools/model_bridge/tests/generation_decode.py "$fixtures/generation-causal" "$fixtures/generation-seq2seq"
if ($LASTEXITCODE) { throw "Échec du décodage local" }
```
