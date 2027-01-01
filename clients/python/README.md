# Appeler des outils depuis le client Python

Ce client exécute les fonctions sur la machine qui lance le programme. Une connexion MCP envoie seulement les arguments approuvés au serveur choisi. Chaque inférence reste soumise au budget de la clé et à son propre plafond. Un échange peut donc coûter davantage que ce plafond.

```powershell
python -m pip install ./clients/python
```

L’exemple utilise Python 3.11 ou supérieur. Configurer `INFINITEGPU_BASE_URL` avec une origine HTTPS de confiance incluant `/v1`, puis fournir la clé et les identifiants locaux depuis le gestionnaire de secrets de l’application appelante. Générer une fois une clé de journal avec `Fernet.generate_key()` et la conserver dans le coffre de cet appareil. Utiliser un dossier privé.

```python
import asyncio
import os
from pathlib import Path
from uuid import uuid4

from infinitegpu_tools import Function, InfiniteGPU, Journal


async def reading(arguments):
    return {"city": arguments["city"], "temperature": 23.58}


async def approve(proposal):
    print(proposal.origin, proposal.name, proposal.arguments)
    return await asyncio.to_thread(input, "Autoriser cet appel [o/N] ? ") == "o"


async def main():
    sensor = Function("get_temperature", "Get the temperature in Celsius in a city.", {
        "type": "object",
        "properties": {"city": {"type": "string"}},
        "required": ["city"],
        "additionalProperties": False,
    }, reading)
    journal = Journal(Path.home() / "infinitegpu-progress.db",
                      os.environ["INFINITEGPU_JOURNAL_KEY"].encode("ascii"),
                      account=os.environ["ACCOUNT_ID"], device=os.environ["DEVICE_ID"])
    exchange = uuid4()  # Conserver cet UUID avant le premier appel.
    try:
        async with InfiniteGPU(base_url=os.environ["INFINITEGPU_BASE_URL"],
                               api_key=os.environ["INFINITEGPU_API_KEY"],
                               journal=journal, approve=approve, functions=[sensor],
                               max_cost_usd=0.05) as client:
            print(await client.run("Quelle est la température à Paris ?",
                                   model="Qwen/Qwen2.5-0.5B-Instruct", exchange=exchange))
    finally:
        journal.close()


asyncio.run(main())
```

## Sélection, MCP et templates

- Pour un template publié, remplacer `model=…` par `template=UUID(identifiant)`. Utiliser une clé liée au template. Les outils sont désactivés par défaut. Si sa signature indique `allowTools: true`, le client envoie les mêmes définitions publiques dans `tools` pour chaque devis, lancement et continuation. Le demandeur choisit les outils sur son appareil. Les connexions MCP restent locales. Chaque résultat est lié à son `tool_call_id`. Les templates pris en charge produisent un seul texte.
- Si la signature du template prévoit aussi une entrée image ou vidéo, transmettre son identifiant de téléversement dans `inputs={"image": {"uploadId": str(upload_id)}}` ou l’équivalent vidéo. La demande textuelle reste le premier argument de `run`. Réutiliser les mêmes champs et identifiants à chaque reprise. Le mode direct de ce client accepte le texte seul.
- Fournir `servers=[Server(url, {"docs_search": "search"}, token=jeton_du_service)]`. Choisir un alias distinct par connexion. Le client négocie le protocole avec le SDK MCP, découvre les pages de résultats, puis revérifie le schéma et la description avant l’appel. Le jeton fourni appartient au service externe. Le renouvellement des jetons relève de l’application appelante.
- Ajouter `read_page()` ou `web_search("exa", cle)` ou `web_search("brave", cle)` à `functions`. La clé de recherche appartient au demandeur. Les outils de lecture et les connexions MCP sont limités à des destinations HTTPS publiques sur le port 443, sans redirection ni compression, avec un plafond de 512 Kio par réponse. Ne transmettre aucun secret dans les arguments. Pour exécuter du code, enregistrer uniquement un gestionnaire relié à un environnement isolé fourni par l’hôte.
- `enabled=["docs_search"]` sur `run` limite la sélection. `await client.discover()` renvoie les fonctions disponibles. Seules les signatures publiques partent vers le modèle. Une fonction locale doit déclarer une nouvelle `version` si son comportement change.
- `observe=callback` reçoit les phases ordonnées de préparation, inférence, proposition, autorisation, exécution, résultat, reprise, fin ou arrêt. Les appels multiples sont traités dans l’ordre. Le consentement ne peut provenir que du callback `approve`, hors du modèle. Toute valeur différente de `True` vaut refus.
- Fournir `filter_output=filtre` pour retirer les données privées de l’extrait avant sa soumission. Le client retire les clés configurées et quelques formats courants. Ce filtre générique ne connaît pas les secrets métier. Les résultats restent des données non fiables. Éviter les traces HTTP détaillées de l’hôte.

## Arrêt et reprise

Fournir `active=verification` pour suspendre les nouvelles opérations si l’hôte n’est plus actif. En cas de perte réseau, rappeler `run` avec les mêmes identifiants, appareil, clé, sélection et demande. Le journal SQLite chiffre le dernier état avec Fernet. L’écriture conditionnelle refuse les continuations concurrentes. Chaque inférence possède sa propre clé d’idempotence. Une opération locale d’effet incertain exige une vérification manuelle et ne redémarre jamais automatiquement. Après traitement, `journal.remove(exchange)` efface son état. Ne pas réutiliser ensuite cet identifiant.

Utiliser `task.cancel()` sur la tâche asyncio pour arrêter la boucle. Un calcul ou une opération distante peuvent déjà avoir consommé des ressources. Le programme tente aussi une annulation du run natif connu. Aucune limite du nombre d’étapes n’est fixée. Les échanges directs gardent la demande et les derniers groupes complets d’appels et résultats. Le client signale chaque réduction par l’événement `context_trimmed`.

## Mode manuel et vérifications

`await client.infer(model=…, messages=…, functions=[sensor], operation=uuid4())` réalise une seule inférence. L’application appelante contrôle et exécute les appels retournés. Pour le SDK OpenAI seul, voir [le scénario de référence](../../tests/InfiniteGPU.ClusterTests/openai_client.py). Le SDK renvoie des appels de fonctions dans `message.tool_calls`. Ajouter ce message puis un message `role="tool"` par identifiant avant la requête suivante. Attendre la fin valide de la réponse avant toute action.

Depuis `clients/python`, lancer `python -B -m unittest discover -s tests -v`. La suite utilise le SDK OpenAI, des réponses HTTP simulées, des serveurs MCP intégrés de test et un journal éphémère. Elle ne dépense aucun crédit.
