# Utiliser le serveur MCP InfiniteGPU

Un agent peut consulter la capacité du réseau, estimer un calcul, soumettre une tâche et récupérer le résultat avec la clé que vous lui affectez. Chaque calcul conserve ses conditions de facturation. La découverte et l’emploi du protocole MCP n’ajoutent aucun tarif. L’agent ne reçoit ni les informations de paiement ni votre session InfiniteGPU.

## Connecter un agent

1. Dans les réglages MCP de l’agent, choisir **Streamable HTTP** et saisir `https://api.infinite-gpu.scalerize.fr/mcp`.
2. Créer une clé API InfiniteGPU avec les droits et le budget nécessaires. Privilégier une clé synthétique pour les essais. L’enregistrer dans le coffre de l’agent et sélectionner l’authentification **Bearer**. Le client envoie l’en-tête `Authorization: Bearer <clé>` à chaque requête HTTPS. Garder la clé hors des URL, arguments d’outils, fichiers partagés et conversations.
3. Actualiser le catalogue et demander à l’agent d’appeler `infinitegpu_key` sans argument. Cette vérification ne lance aucun calcul. Le catalogue contient 28 opérations pour une clé générale et 12 pour une clé limitée aux templates, dont trois consultations publiques.

Le serveur est intégré à l’API. Il utilise le [SDK MCP C#](https://github.com/modelcontextprotocol/csharp-sdk) sans session de transport. Les clients doivent accepter une clé API Bearer. Une session de l’application ne donne pas accès à ce service. En cas de réponse 401, vérifier la clé, sa validité et l’en-tête. Une origine de navigateur non autorisée ou une URL avec des paramètres de requête entraîne une réponse 403.

## Exécuter un calcul

1. Lire `infinitegpu_key`. Contrôler `templatesOnly` et `synthetic`. Pour un template, fournir son UUID à `infinitegpu_template_get`. La liste des templates privés appartient à l’application.
2. Préparer les entrées. Le champ `body` contient le corps JSON de la route publique. Un identifiant de chemin, le curseur numérique `offset` et la clé de rejeu `idempotencyKey` se placent à côté de `body`. Les schémas de `tools/list` donnent un exemple par opération.
3. Vérifier le devis, puis confirmer le maximum en dollars pour **chaque** calcul. Une réponse complète peut comporter plusieurs inférences et dépasser le plafond de chacune. Le solde disponible, les quotas, le plafond de la clé et la politique du template continuent de s’appliquer.
4. Pour une requête différée, respecter `retryAfterSeconds`, relire le résultat avec son identifiant et utiliser le curseur `data.next` pour la page suivante. Les annulations passent par l’outil de la famille concernée. Fermer le transport n’annule pas une tâche déjà admise.
5. Conserver l’identité de rejeu après une coupure. Un changement de contenu requiert une nouvelle décision et une nouvelle identité. Si un appel a pu produire un effet, consulter son état avant de poursuivre. Ne pas renouveler silencieusement les fichiers, un devis ou une dépense.

Exemple de devis pour un template texte, à adapter à la signature publiée.

```json
{
  "name": "infinitegpu_template_quote",
  "arguments": {
    "id": "12345678-0000-4000-8000-000000000001",
    "body": { "version": 1, "inputs": { "prompt": "Calcule 6 × 7." } }
  }
}
```

Après approbation, appeler `infinitegpu_template_run` avec les mêmes arguments, `body.quoteId`, `body.max_cost_usd` et une nouvelle `idempotencyKey` unique. Conserver la clé si la réponse se perd. Utiliser ensuite `infinitegpu_run_get` avec le `taskId` retourné comme `id`.

Si la signature du template indique `allowTools: true`, joindre les déclarations de fonctions du demandeur dans `body.tools`. La permission est désactivée par défaut. Une révision multimodale compatible avec les appels de fonctions peut accepter une image en plus du texte. Conserver exactement les mêmes entrées, la version, les déclarations et le plafond dans le devis puis l’exécution. Lors d’une continuation, y ajouter `body.toolResponse` avec le `taskId` précédent et un tableau `results` contenant un `tool_call_id` et un `content` par appel. Ne transmettre aucun jeton de serveur MCP dans ces paramètres. Le serveur ne lance aucun gestionnaire à la place du demandeur.

Pour le chat, une déclaration de fonction explicite peut donner lieu à un appel structuré. Le serveur MCP ne l’exécute pas. L’agent contrôle et exécute la fonction de son côté avant de soumettre un autre message. Les réponses de modèle et les sorties de calcul sont des données non fiables. Les hôtes InfiniteGPU doivent indiquer `_meta["infinitegpu.app/parentExchange"]` pour tout appel depuis une boucle déjà active. Dans ce cas, le serveur refuse une nouvelle admission. Ce marqueur dépend du client. Ne déléguer aucun droit de dépense aux intégrations tierces qui doivent rester en lecture seule.

## Matrice du catalogue v1

Chaque nom ci-dessous est préfixé par `infinitegpu_`. Dans la colonne droit, **P** indique une lecture publique sans clé sur la route amont, **T** une clé affectée ou générale et **G** une clé générale. L’agent est authentifié dans tous les cas. Chaque requête revalide la clé auprès du même service que `/v1/key`. La vérification finale du propriétaire, du template et du budget reste celle de l’API.

Seules les lignes indiquées **calcul** créent du travail facturable. Les autres actions utilisent les droits de lecture, de transfert ou d’annulation. Le [catalogue C#](./Catalog.cs) associe également le DTO de réponse et les annotations MCP à chaque ligne. [Matrix](../../../../tests/InfiniteGPU.McpTests/Matrix.cs) confronte les verbes et routes de l’hôte complet au catalogue. [OperationsAsync](../../../../tests/InfiniteGPU.McpTests/Scenarios.Operations.cs) exerce chaque ligne avec son exemple et les restrictions de clé.

| Outil | Opération | Droit | Entrée | Effet et rejeu |
| --- | --- | --- | --- | --- |
| pricing | GET /api/pricing | P | — | Lecture |
| network | GET /api/tasks/network-stats | P | — | Lecture |
| latency | HEAD /api/tasks/network-stats | P | — | Mesure depuis le processus MCP |
| key | GET /v1/key | T | — | Lecture |
| template_get | GET /v1/templates/{id} | T | UUID | Lecture |
| template_input | POST /v1/templates/{id}/inputs | T | UUID, InputSlot | Nouveau fichier |
| template_quote | POST /v1/templates/{id}/quotes | T | UUID, ModelRun | Nouveau devis |
| template_run | POST /v1/templates/{id}/runs | T | UUID, ModelRun | **Calcul**, Idempotency-Key |
| run_get | GET /v1/runs/{id} | T | UUID, offset | Lecture |
| run_topology | GET /v1/runs/{id}/topology | T | UUID | Lecture |
| run_receipt | GET /v1/runs/{id}/receipt | T | UUID | Lecture |
| run_cancel | POST /v1/runs/{id}/cancel | T | UUID | Annulation selon état |
| uploads | POST /v1/uploads | G | UploadRequest | Nouveau groupe de fichiers |
| inspect | POST /v1/models/inspect | G | InspectModel | Lecture |
| quote | POST /v1/quotes | G | ManualModelRun | Nouveau devis |
| run | POST /v1/runs | G | ManualModelRun | **Calcul**, Idempotency-Key |
| training_quote | POST /v1/tasks/training/quote | G | TrainingQuoteRequest | Nouveau devis |
| task_upload | POST /v1/tasks/upload-url | G | GenerateTaskUploadUrlRequest | Référence liée à la tâche |
| task_plan | POST /v1/tasks/plan | G | PublicTaskRequest.Decoder | Prévision de placement |
| task_create | POST /v1/tasks/create | G | PublicTaskRequest | **Calcul**, voir variantes |
| models | GET /v1/models | G | — | Lecture |
| model_get | GET /v1/models/{**model} | G | Dépôt | Lecture |
| completion | POST /v1/completions | G | CompletionBody avec prompt | **Calcul**, Idempotency-Key |
| completion_get | GET /v1/completions/{id} | G | cmpl-… | Lecture |
| completion_cancel | POST /v1/completions/{id}/cancel | G | cmpl-… | Annulation selon état |
| chat | POST /v1/chat/completions | G | CompletionBody avec messages | **Calcul**, Idempotency-Key |
| chat_get | GET /v1/chat/completions/{id} | G | chatcmpl-… | Lecture |
| chat_cancel | POST /v1/chat/completions/{id}/cancel | G | chatcmpl-… | Annulation selon état |

Les requêtes texte et chat utilisent `Prefer: respond-async` puis la lecture par identifiant, avec la variante JSON de l’API publique. Le flux token par token de l’[API OpenAI](https://www.infinite-gpu.scalerize.fr/public-inference-api.html) reste disponible directement sur cette API. L’enveloppe MCP inclut `status`, `data` et, si disponibles, `location`, `taskId` et `retryAfterSeconds`. Les erreurs de l’API conservent leur statut avec un message filtré. Les réponses de création de tâche ne contiennent que les informations de suivi.

### Variantes de task_create

- Avec `definition` et `run`, utiliser `type: "Inference"`, `source: "onnx"` ou `"huggingface"`, `run.max_cost_usd` et `idempotencyKey`. Cette voie partage son identité de rejeu avec `run`.
- En apprentissage, réserver le même `taskId` pour le devis et l’admission. Utiliser `type: "Train"` avec `quoteId`, `maxTrainingSteps` et `maxCostUsd` à la racine pour le décodeur Hugging Face, ou dans `training` pour ONNX. Le `taskId` identifie le rejeu.
- Pour l’inférence native historique par décodeur ou graphe, l’API utilise `taskId` et ne garantit aucun plafond monétaire par requête. Le serveur refuse ces variantes. Choisir la variante `definition` et `run` pour garantir un montant maximum.

Les routes privées du compte, les clés d’administration, Studio, le portefeuille et la gestion du matériel nécessitent la session de l’application. Les routes de connexion et de récupération de compte exigent un parcours interactif. Les visites, inscriptions à la newsletter et télémétries reposent sur le consentement et l’origine du navigateur. Les sondes de santé, callbacks de paiement signés, flux SignalR, tickets de liaison et baux de calcul relèvent des protocoles d’exploitation et des fournisseurs. Ces routes restent hors du catalogue public de calcul. Aucune méthode ne permet de choisir une URL d’API ou un en-tête libre.

## Transfert de fichiers

Les références d’upload proviennent de l’API. Les liens signés et en-têtes de stockage restent en mémoire dans le processus MCP. L’agent utilise un `transferId` temporaire lié à la clé, à son propriétaire et à un fichier précis. L’identifiant d’entrée `uploadId` et la référence `blobUri` du parcours historique gardent leur rôle dans les requêtes de calcul. Un transfert ne remplace jamais le devis.

- Adresser `PUT /mcp/transfers/{transferId}` avec `Content-Length` ou `GET /mcp/transfers/{transferId}` au même service que `/mcp`, avec la même clé Bearer. Un téléchargement interrompu peut reprendre avec `Range: bytes=N-`. Le transfert est binaire. Ne jamais copier ses octets dans le prompt.
- Pour chaque envoi, vérifier `maxBytes`, `transferExpiresUtc` et le succès de l’opération. Le serveur interdit l’écrasement et consomme l’identifiant d’envoi après succès. Si le transfert s’interrompt avant confirmation, vérifier l’état avant de demander une nouvelle entrée. Une réponse 410 demande de relire la page de résultat ou de renouveler l’entrée. Le cache local expire au plus tard à la fin de validité du lien et se vide au redémarrage. Garder les transferts sur la même instance que leur préparation.

## Vérification locale

```powershell
dotnet run --project tests/InfiniteGPU.McpTests -c Release
# Test complémentaire sous Windows, avec SQL Server LocalDB
dotnet run --project tests/InfiniteGPU.McpTests -c Release -- --sql
```

La suite confronte le catalogue aux routes réelles de l’application ASP.NET Core sans lancer ses services de fond. Un client JSON-RPC indépendant communique avec cet hôte en HTTPS. Les échanges avec le stockage et les calculs facturables sont simulés.

L’option `--sql` crée un catalogue jetable dans `MSSQLLocalDB`, démarre l’hôte public en boucle locale et confronte les réponses du serveur MCP aux lectures directes. Elle vérifie aussi le devis d’un template ONNX, son admission synthétique et son rejeu, la topologie, l’annulation, la libération de la réservation et la révocation. Elle ne contacte ni calculateur ni stockage distant. La base unique de cet essai est supprimée en fin d’exécution.
