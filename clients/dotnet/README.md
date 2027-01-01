# Appeler InfiniteGPU avec .NET

L’application qui crée le client découvre les serveurs MCP, demande l’autorisation puis exécute les fonctions. L’API InfiniteGPU reçoit une description des fonctions sélectionnées, les messages d’inférence et les résultats autorisés. Les jetons des services tiers restent dans l’application. Les inférences sont soumises au plafond fourni à chaque appel et aux limites de la clé. Un échange peut déclencher plusieurs inférences. Une fonction locale ne crée aucune ligne de facturation InfiniteGPU. Les services tiers gardent leurs propres tarifs.

Ajouter une référence à [InfiniteGPU.Client](./InfiniteGPU.Client/InfiniteGPU.Client.csproj) dans une application .NET 11. Injecter la clé depuis le coffre du demandeur. Aucun secret ne doit figurer dans le binaire, dans le code ou dans l’interface web.

## Sélectionner des outils

```csharp
using System.Text.Json;
using InfiniteGPU.Client;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Tools;

var definition = new ToolDefinition("function", new ToolFunction("twice",
    JsonElement.Parse("""
    {"type":"object","properties":{"value":{"type":"integer","minimum":-1000,"maximum":1000}},
     "required":["value"],"additionalProperties":false}
    """), "Return twice an integer."));
var kit = new ToolKit().Register(definition, (call, token) =>
{
    token.ThrowIfCancellationRequested();
    int value = JsonElement.Parse(call.Function.Arguments).GetProperty("value").GetInt32();
    return Task.FromResult(new ToolResult(call.Id, JsonSerializer.Serialize(2 * value)));
});

// Facultatif, avec une adresse MCP HTTPS et un jeton émis pour ce seul serveur.
await kit.ConnectAsync("meteo", new ToolServer(weatherEndpoint, weatherToken),
    new HashSet<string> { "forecast" }, cancellationToken);
```

La connexion utilise Streamable HTTP. Un préfixe propre à chaque serveur évite les collisions. Le catalogue est mis à jour en une seule opération. Un nom déjà pris ou une sélection indisponible annule cet ajout. Pour une recherche, créer `new RequesterTools(search: new SearchCredential(SearchProvider.Brave, personalSearchKey))` puis sélectionner `kit.Use(tools, "web_search")`. Ne fournir que les outils utiles. Un serveur est contacté à la découverte puis avant exécution pour vérifier la déclaration. Le marqueur d’échange empêche un calcul imbriqué auprès du serveur InfiniteGPU.

## Approuver et lancer

```csharp
var options = new ClientOptions(Approve: ReviewAsync, Journal: journal);
using var client = new InferenceClient(trustedV1Endpoint, infiniteGpuKey, kit, options);
client.Changed += e => ShowStatus(e.ExchangeId, e.Stage);
string result = await client.ChatAsync(model, "Double 21", maxCostUsd: 0.02m, ct: cancellationToken);
// Autre point d’entrée pour un template publié avec une réponse texte.
string answer = await client.TemplateAsync(templateId, "Double 21", 0.02m, cancellationToken);
// Si la signature exige aussi un champ image, fournir la référence de fichier déjà chargée.
var extra = new Dictionary<string, JsonElement> { ["image"] = JsonSerializer.SerializeToElement(uploadId) };
string caption = await client.TemplateAsync(multimodalId, "Décris cette image.", extra, 0.02m, cancellationToken);
```

Les valeurs `trustedV1Endpoint` (adresse de base HTTPS finissant par `/v1`), `model`, `templateId`, les clés, `ShowStatus` et `ReviewAsync` proviennent de l’application. Choisir une révision du modèle compatible avec les appels de fonctions. La méthode `TemplateAsync` utilise le champ `prompt` et la sortie `text`. Elle accepte aussi les autres entrées publiées, par exemple une référence d’image pour un modèle multimodal.

Le template autorise les outils avec `allowTools: true`. La valeur par défaut est `false`. Le client lit cette permission dans `GET /v1/templates/{id}`. Si elle est absente ou désactivée, l’inférence se déroule sans fonction et tout appel inattendu est refusé. Sinon, le client envoie ses propres déclarations `tools` à l’identique dans chaque demande de devis et d’exécution, y compris les continuations. La sélection des fonctions et toutes les entrées sont figées pour cet échange.

La méthode `ValueTask<bool> ReviewAsync(ToolAuthorization request, CancellationToken ct)` doit présenter l’origine, le nom d’origine, la déclaration et les arguments exacts. Renvoyer `false` en cas de refus. Vérifier les résultats sensibles dans le gestionnaire avant son retour. Le filtrage automatique couvre des signatures de secrets connues et la clé du client. Seule l’application sait quelles autres données doivent rester privées.

Pour obtenir un seul résultat sans exécuter de fonction, appeler `ChatOnceAsync(model, prompt, maxCostUsd, ct)`. Examiner `FinishReason`, `ToolCalls` ou `Content`. Les autres méthodes enchaînent les tours. Chaque action a son propre délai, réglable avec `ClientOptions.ToolTimeout`. Un avertissement `RepeatedAction` signale la répétition d’un lot sans appliquer de limite au nombre de tours. `ContextReduced` indique le retrait de groupes anciens complets. La progression expose des identifiants. Conserver l’identifiant d’échange transmis dès `Preparing`. Les gestionnaires d’événements doivent retourner rapidement et ne pas lever d’exception. Utiliser le jeton d’annulation pour arrêter l’échange.

## Reprendre après interruption

Le journal est facultatif. Pour le brancher à l’exemple précédent, récupérer du coffre local un identifiant d’appareil stable et une clé aléatoire de 32 octets propre au compte et à l’appareil.

```csharp
using var journal = new ExchangeJournal(privateDirectory, deviceId, vaultKey);
```

Le répertoire absolu doit être local, privé et réservé à l’application. Une clé de journal distincte et un identifiant d’appareil distinct empêchent le partage d’état entre appareils. Les instantanés sont chiffrés et authentifiés avec AES-GCM. Ils sont liés à la clé API, à son origine, à l’appareil et à l’échange. Un changement de clé rend les anciens fichiers inaccessibles. Le journal conserve la fenêtre de messages nécessaire, la clé de rejeu, la tâche distante et les résultats déjà enregistrés. À la fin, seule la réponse finale est conservée avec son identifiant. Une écriture remplace l’instantané précédent. L’accès concurrent à un même échange est exclusif.

- Après une coupure, reconstruire le client et le même catalogue, puis demander explicitement `await client.ResumeAsync(exchangeId, ct)`. Si l’admission a été interrompue, la reprise réutilise la même identité de rejeu. Si une tâche est connue, la reprise relit son état. Une modification de version, d’origine ou de schéma empêche de poursuivre. Un devis expiré peut nécessiter une nouvelle reprise explicite.
- Si l’état d’une action reste inconnu, `UnknownToolOutcomeException` fournit son identifiant. Vérifier indépendamment son effet. Quand le résultat est confirmé, utiliser `await client.ReconcileAsync(exchangeId, new ToolResult(callId, verifiedContent), ct)` puis reprendre. Aucune action indéterminée n’est relancée automatiquement.
- Supprimer l’instantané avec `client.Forget(exchangeId)` une fois la réponse livrée ou à l’abandon définitif de l’échange. L’hôte définit la durée de conservation et supprime ses propres données à la déconnexion. Sans journal, les opérations en cours restent en mémoire et ne survivent pas à la fermeture. L’API `ChatOnceAsync` laisse le suivi à l’appelant.

## Vérification locale

```powershell
dotnet run --project tests/InfiniteGPU.ToolClientTests -c Release
```

La suite utilise des services simulés. Elle couvre notamment 155 tours, la continuation d’un template, deux serveurs MCP dotés d’un outil homonyme, le mode manuel, les refus, l’annulation, les effets incertains, la confidentialité et la reprise.

## Mesurer le coût du client

Pour isoler l’orchestration, compiler en Release puis exécuter le mode facultatif `--measure`. Ces commandes supposent que le client et ses dépendances ont déjà été compilés en Release. Pour comparer deux révisions, reprendre la même machine, le même environnement et la même série de tests.

```powershell
dotnet build tests/InfiniteGPU.ToolClientTests -c Release --no-restore --no-dependencies -m:1 -clp:ErrorsOnly
$previous = $env:DOTNET_TieredCompilation
try {
    $env:DOTNET_TieredCompilation = '0'
    dotnet tests/InfiniteGPU.ToolClientTests/bin/Release/net11.0/InfiniteGPU.ToolClientTests.dll --measure
} finally {
    $env:DOTNET_TieredCompilation = $previous
}
```

Le test enchaîne les échanges sur un seul client. Le transport en mémoire sérialise chaque corps JSON vers un flux réutilisé puis renvoie une réponse préparée. Les arguments sont validés, l’approbation est immédiate et la fonction renvoie toujours le texte `42`. Le modèle, le réseau, la découverte MCP, le pont natif, le journal chiffré et le rendu de l’application ne sont pas mesurés.

Chaque série comprend un premier échange, 128 échanges de chauffe puis 2 048 échanges chronométrés un par un. Les quantiles utilisent le rang supérieur. La série sans action comporte une seule réponse simulée. Celle avec une ou quatre actions ajoute un second appel d’inférence simulé. Les quatre actions relèvent d’un même lot et s’exécutent en série. Les deux premières lignes permettent d’observer le coût de la déclaration d’un outil inutilisé.

Relevé du 1er janvier 2027 sur Windows x64, Intel Core i5-1135G7 à huit processeurs logiques, .NET 11.0.1, GC station de travail, compilation par niveaux désactivée. **Le processeur était occupé à 100 % juste avant et après le test.** Cette série sert à vérifier le protocole et les volumes. L’ordonnancement concurrent perturbe les latences et le débit, notamment pour le témoin. Il faudra répéter le test sur une machine au repos avant d’en tirer un seuil de performance.

| Scénario | p50 µs | p95 µs | p99 µs | Échanges/s | Octets alloués/échange | GC 0/1/2 | CPU ms/série | Corps maximal en octets |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Sans outil | 61,7 | 200,5 | 851,6 | 8 894 | 6 208 | 2/0/0 | 156,25 | 102 |
| Une déclaration inutilisée | 79,8 | 190,1 | 688,9 | 9 255 | 7 576 | 3/0/0 | 171,88 | 307 |
| Un appel | 207,8 | 551,1 | 1 927,0 | 3 329 | 17 688 | 8/0/0 | 453,12 | 507 |
| Quatre appels groupés | 284,1 | 905,5 | 4 255,6 | 2 252 | 24 040 | 11/0/0 | 656,25 | 999 |

Le premier échange du processus sans outil a pris 515,09 ms, initialisation du code comprise. Le client et le double HTTP étaient déjà construits. Les premiers échanges des autres séries réutilisent le processus. Pour cet exemple, déclarer la fonction ajoute 205 octets au corps de requête et 1 368 octets alloués par échange. Les compteurs d’allocation, GC et CPU concernent l’ensemble du processus pendant les séries à chaud.

Après une conversation de chauffe de 1 024 actions, le tas managé mesuré après collecte complète occupait 791 680 octets. Les deux conversations suivantes de 1 024 actions se sont achevées en 1 049,42 et 1 399,16 ms avec 791 144 octets après collecte dans les deux cas. Le plus grand corps de requête atteignait 24 107 octets et le pic de mémoire résidente du processus 46 510 080 octets. Les réponses préparées et le tampon réutilisable restent en mémoire pendant les relevés. Deux observations stables ne suffisent pas à exclure une fuite sur des sessions plus longues.
