# Utiliser des outils avec InfiniteGPU

Les fonctions sont exécutées par l’application qui fait la demande. Pour un outil MCP, cette application contacte le serveur choisi. Le réseau InfiniteGPU ou les appareils personnels réalisent l’inférence selon la destination configurée. L’exécution locale, la découverte et l’attente ne créent aucune unité de calcul facturée par InfiniteGPU. Chaque nouvelle inférence traite aussi le contexte qu’elle reçoit et conserve son propre plafond. Plusieurs inférences peuvent coûter davantage que ce plafond. Il n’y a pas de nombre maximal d’étapes.

- [Client .NET](dotnet/README.md) et [client Python](python/README.md) pour gérer automatiquement les demandes du modèle avec vos gestionnaires, vos serveurs et votre politique d’autorisation.
- [Studio](../frontend/src/features/studio/README.md) et [outils de l’appareil](../shared/InfiniteGPU.Tools/README.fr.md) pour la recherche Exa ou Brave Search avec clé personnelle, la lecture de pages et JavaScript isolé.
- [Serveur MCP InfiniteGPU](../backend/InfiniteGPU.Backend/Features/Mcp/README.md) sur `https://api.infinite-gpu.scalerize.fr/mcp` en Streamable HTTP, avec une clé API Bearer du coffre de l’agent.

## Une inférence avec le protocole OpenAI

Lire `GET /v1/models` et vérifier `capabilities.tools`. La révision initiale est `Qwen/Qwen2.5-0.5B-Instruct` à `7ae557604adf67be50417f59c2c2f167def9a775`. Le modèle peut se tromper ou choisir de répondre directement. Vérifier les arguments côté client. Ne jamais interpréter du code ou du JSON trouvé dans le texte de la réponse comme un appel autorisé.

Dans cet exemple Bash, `INFINITEGPU_BASE_URL` désigne l’adresse HTTPS de confiance incluant `/v1`. Utiliser une clé API autorisant l’inférence directe. Chaque soumission réelle peut être facturée. Donner une valeur unique à `OPERATION` et la réutiliser seulement pour le rejeu strict du même calcul.

```bash
curl --fail-with-body "$INFINITEGPU_BASE_URL/chat/completions" \
  -H "Authorization: Bearer $INFINITEGPU_API_KEY" \
  -H "Idempotency-Key: $OPERATION" -H "Content-Type: application/json" \
  -d '{
    "model": "Qwen/Qwen2.5-0.5B-Instruct",
    "messages": [{"role":"user","content":"Get the local temperature for Paris."}],
    "tools": [{"type":"function","function":{
      "name":"reading","description":"Read the local sensor for a city.",
      "parameters":{"type":"object","properties":{"city":{"type":"string"}},
        "required":["city"],"additionalProperties":false}
    }}],
    "tool_choice":"auto","parallel_tool_calls":false,
    "max_tokens":128,"max_cost_usd":0.015
  }'
```

Attendre une réponse complète. Avec `finish_reason = tool_calls`, conserver le message assistant avec les appels, vérifier le nom et le JSON de chaque chaîne `function.arguments`, demander les autorisations, exécuter localement puis ajouter une réponse par identifiant. Exemple de forme après lecture d’un capteur de démonstration, à adapter à l’identifiant effectivement reçu.

```json
{"role":"tool","tool_call_id":"call_example","content":"23.58 °C"}
```

Relancer avec la conversation enrichie, le même catalogue et une nouvelle clé d’idempotence. Réutiliser la clé précédente en cas de réponse de transport perdue pour la même inférence. En SSE, regrouper les fragments de `delta.tool_calls` par index et attendre la fin avec sa raison. Si un résultat est ambigu, interrompu ou invalide, arrêter. Une opération distante d’effet incertain demande une vérification manuelle.

Le catalogue admet au plus 64 fonctions et 32 Kio de déclarations par requête. Utiliser des objets JSON Schema simples, sans références distantes, et des noms uniques de 1 à 64 lettres ASCII, chiffres, tirets ou soulignés. Les modes proposés sont `auto`, `none`, `required` et le choix nommé `{"type":"function","function":{"name":"reading"}}`. Le serveur contrôle les sorties. Il rejette `strict: true`, les séquences d’arrêt personnalisées avec outils et les outils sur `/completions`. Ne pas confondre les limites par message, le plafond de 16 appels par réponse et la longueur totale d’un échange.

## Templates et exécutions natives

Dans l’éditeur d’un Request Template, cocher **Allow tools** pour autoriser les fonctions. Cette case est désactivée par défaut. La définition ne conserve que l’autorisation. Le client lit `GET /v1/templates/{id}` et vérifie que `allowTools` vaut `true`. Un champ absent équivaut à un refus.

Le demandeur choisit ses fonctions pour chaque requête. Dans `POST /v1/templates/{id}/quotes` puis `POST /v1/templates/{id}/runs`, fournir le tableau OpenAI `tools` à côté de `inputs`. Pour l’API native directe, utiliser ces mêmes champs dans `run` à côté de `definition` dans le corps transmis à `POST /v1/quotes` puis `POST /v1/runs`. Garder les adresses de connexion, autorisations, implémentations et secrets dans le client.

1. Placer le prompt et les éventuelles autres entrées acceptées par le modèle dans `inputs`. Placer `version` et `tools` au même niveau que `inputs`. Les appels sans fonctions restent possibles. Si des outils sont actifs, fournir une seule entrée avec un prompt, y compris pour un modèle qui accepte une image ou une vidéo. Le rapport de fin est vérifié avant de retourner les appels.
2. Confirmer le devis sur la route de lancement avec le même corps et `quoteId`. Lire `/v1/runs/{taskId}` jusqu’à l’état terminal. Vérifier le succès et l’absence de `toolError`.
3. Si `toolCalls` est présent, valider les appels et obtenir les résultats localement. Pour le devis suivant, conserver les entrées, y compris les références des fichiers, la version et le même tableau `tools`. Ajouter `"toolResponse":{"taskId":"…","results":[{"tool_call_id":"…","content":"…"}]}` avec les identifiants de l’étape précédente. Soumettre avec le nouveau devis et une nouvelle clé d’idempotence. En cas d’arrêt, annuler le calcul en cours si nécessaire.
4. Limiter les données envoyées, y compris les résultats de recherche. Les valeurs transmises sont du contexte d’inférence. Le serveur vérifie la corrélation des résultats et réduit le contexte par groupes complets quand nécessaire. Un seul résultat trop volumineux doit être réduit par le client.

## Compatibilité des modèles

Vérifier `supportsTools` pour l’opération inspectée avant de créer un Studio ou un template. Une réponse texte et une entrée modifiable nommée `prompt` sont nécessaires. La révision doit aussi disposer du bon format d’appel et d’un moteur capable de vérifier la fin de génération. Le serveur refuse avant le devis les modèles non pris en charge, les adaptateurs et les opérations comme la classification ou l’entraînement.

| Révision | Opérations avec outils | Qualification |
| --- | --- | --- |
| `Qwen/Qwen2.5-0.5B-Instruct` · `7ae557604adf67be50417f59c2c2f167def9a775` | `text-generation` | Inférence CPU réelle, format JSON |
| `Qwen/Qwen3.5-0.8B` · `2fc06364715b967f1860aea9cf38778875588b17` | `text-generation`, `image-text-to-text`, `video-text-to-text` | Inférence CPU réelle, format XML. La validation de la structure ne garantit pas la justesse de la réponse. |

Utiliser Studio ou les exécutions natives pour joindre des médias. Le point d’entrée compatible OpenAI décrit plus haut accepte des messages textuels. Si l’opération utilise une image ou une vidéo, il faut à la fois un encodeur disponible et un décodeur compatible. La présence d’un champ texte dans une autre opération ne suffit pas à autoriser les fonctions.

## Exploitation

Préparer la migration additive `20270101150417_ToolConversations` puis le backend compatible avant les applications. Pour suspendre les nouveaux appels, démarrer le backend avec `TaskLimits__Language__EnableTools=false`. Les capacités sont alors retirées du catalogue. Les historiques restent consultables. Publier le client sans JavaScript avec `-p:EnableJavaScriptTools=false` si nécessaire. Le serveur MCP est un exécutable distinct qui peut être arrêté séparément. Arrêter les boucles et réconcilier les actions en vol avant de revenir à une version compatible. Conserver les colonnes pour les historiques. Une migration descendante effacerait les informations de reprise.
