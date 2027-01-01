# Outils du demandeur

L’application qui demande l’inférence choisit les outils et autorise leur usage. Le moteur d’inférence reçoit leurs signatures, puis un résultat textuel ou JSON. Un appel de fonction reste une proposition jusqu’à sa validation. Aucun appel de cette bibliothèque ne requiert de partage de calcul.

## Bibliothèque .NET 11

Instancier `RequesterTools` avec les capacités explicitement fournies par le client. Sans configuration, seule la lecture de pages est déclarée. Pour la recherche, fournir une instance de `SearchCredential` avec la clé personnelle récupérée depuis le gestionnaire de secrets de l’appelant.

```csharp
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Tools;

static async Task<ToolResult> ReadAsync(string address, CancellationToken ct)
{
    var tools = new RequesterTools();
    string arguments = System.Text.Json.JsonSerializer.Serialize(new { url = address });
    return await tools.InvokeAsync(new ToolCall("read_1", "function",
        new ToolInvocation("read_page", arguments)), ct);
}
```

Le client qui traite les appels d’un modèle doit vérifier sa sélection et son consentement avant d’appeler `InvokeAsync`. Chaque nouvelle inférence garde sa tarification. Les outils ne déclenchent aucune tâche InfiniteGPU. Les services tiers peuvent appliquer leurs propres tarifs.

| Nom | Contrat et destination |
| --- | --- |
| `web_search` | `query` contient les termes recherchés. [Exa](https://exa.ai/docs/reference/search) ou [Brave](https://api-dashboard.search.brave.com/documentation/services/web-search) reçoit directement les termes et la clé BYOK de ce fournisseur. Aucune autre source n’est essayée. Le résultat liste jusqu’à cinq titres, URL et extraits. |
| `read_page` | `url` désigne une page HTML ou du texte sur HTTPS public, port 443. La lecture refuse les identifiants dans l’adresse, les réseaux réservés et les redirections hors périmètre. Trois redirections et 512 Kio décompressés au maximum par réponse. AngleSharp 1.5.0 extrait le texte sans charger de ressources externes. Le résultat inclut le titre, la source et un indicateur de troncature. |
| `run_javascript` | `code` est le corps d’une fonction synchrone avec retour JSON, par exemple `return input.reduce((sum,n) => sum + n, 0);`. `input` est une chaîne JSON optionnelle comme `"[10,12,20]"`. Sans entrée, la fonction reçoit `null`. Utiliser des nombres finis, tableaux et objets JSON. Ne pas dépendre du fuseau horaire, des fonctions d’affichage ou des particularités d’un moteur. |

Le client API doit fournir son propre `IJavaScriptSandbox` isolé pour activer le code. L’application Windows embarque Jint 4.20.1 dans un processus neuf, avec [AppContainer Windows](https://learn.microsoft.com/en-us/windows/win32/secauthz/appcontainer-isolation) sans capacité et un Job limité à un processus et 192 Mio. Le programme confirme les deux protections avant de lire l’entrée. Android utilise [JavaScriptSandbox 1.1.1](https://developer.android.com/develop/ui/views/layout/webapps/jsengine) et exige les fonctions de terminaison, de limitation du tas et de la sortie. Chaque évaluation demande un plafond de 16 Mio au moteur, deux secondes d’évaluation et 16 Kio de sortie JSON. La disponibilité réelle dépend du système. Si le moteur ne fournit pas les protections requises, l’exécution échoue sur cet appareil.

Pour désactiver le code seul dans les applications Windows et Android, compiler avec `-p:EnableJavaScriptTools=false` dans un dossier de sortie neuf. Le pont ne fournit alors aucun moteur à l’exécution et la compilation de l’hôte exclut les dépendances propres à JavaScript. Le réglage par défaut permet le code si l’appareil dispose des protections demandées. Le paquet Windows autonome réutilise le runtime .NET du client pour le processus isolé.

## Serveurs MCP

`ToolServer` utilise le [SDK C# MCP](https://github.com/modelcontextprotocol/csharp-sdk) 2.5.0 en Streamable HTTP. `ListAsync` énumère les outils compatibles avec `ToolSchema` en suivant les curseurs. Conserver la déclaration brute pour `InvokeAsync(expected, call, ct)`. Un nom préfixé pour éviter les collisions doit être reconverti au nom du serveur avant cet appel. La déclaration est comparée à celle de la session courante. Une évolution du schéma ou du texte nécessite une nouvelle sélection. Les résultats d’un serveur tiers restent des données non fiables.

Studio conserve l’URL, les liaisons et les justificatifs dans le coffre de l’appareil, séparément par compte et origine. Ne mettre aucune clé dans une URL. Les serveurs HTTPS peuvent être publics, accepter un jeton Bearer propre au service ou utiliser le [flux OAuth par code d’appareil](https://www.rfc-editor.org/rfc/rfc8628.html). Ce dernier requiert un client public déjà enregistré et un service compatible avec la découverte des métadonnées, un seul émetteur déclaré et des points de terminaison sur l’origine de cet émetteur. Confirmer le code depuis un autre appareil. Se reconnecter à l’expiration du jeton. Lors de la déconnexion, le client tente la révocation si le service l’annonce. Vérifier également l’accès chez le fournisseur, notamment en cas de perte réseau.

Les clés de recherche se configurent dans **Settings → Tools on this device**. L’application ouvre un champ natif. Aucun secret n’est accepté par le contrat des méthodes de gestion du pont. Sous Windows les données sont chiffrées via DPAPI pour le compte Windows courant. Sous Android le coffre MAUI est utilisé. Les paramètres et autorisations locales ne suivent pas la duplication d’un Studio.

Le journal natif conserve les résultats récents et une marque d’incertitude avant exécution. Il garde au plus 32 reçus et 65 536 caractères de contenu pour le compte actif. La perte d’un reçu ancien ne permet pas de déduire qu’une action a échoué. En cas d’effet incertain, contrôler le service avant de lancer une autre action.

## Vérification

Depuis la racine du dépôt, sur Windows x64, lancer les vérifications groupées après l’intégration.

```powershell
dotnet run -c Release --project tests/InfiniteGPU.ClientBridgeTests -- --tools --windows
dotnet run -c Release --project tests/InfiniteGPU.ClientBridgeTests -- --phone-policies
node --experimental-strip-types frontend/tests/bridge.contract.mjs
```

La commande `--tools` seule teste le pont et les politiques avec un coffre de test, des exemples de réponses de recherche et un transport HTTP simulé. Les deux dialogues MCP couverts sont la découverte 2026-07-28 en SSE et l’initialisation 2025-11-25 en JSON. L’option `--windows` ajoute les appels réels au worker isolé. Pour la qualification Android, contrôler la disponibilité du moteur, les mêmes calculs, le refus en arrière-plan, le retour d’activité et l’annulation sur un appareil ARM64. Les tests de fournisseurs externes doivent utiliser des comptes de test dédiés et consentis.

## Relevé du 1er janvier 2027

| Vérification locale | Résultat et portée |
| --- | --- |
| WinUI x64 Release | `dotnet build desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop -c Release -p:Platform=x64 -p:RuntimeIdentifier=win-x64` a réussi en 5 min 04 s, sans avertissement. Cette compilation précède la mutualisation finale du runtime, contrôlée séparément sur la cible `BuildJavaScriptWorker`. |
| Pont et outils | Suites `InfiniteGPU.ClientBridgeTests` complète, `--phone-policies`, `--tools --windows` et contrat React/C# réussis. La bibliothèque du pont compile aussi avec `EnableJavaScriptTools=false`. Les vérifications de recherche utilisent des réponses simulées et des clés fictives. |
| AppContainer réel | Calcul, absence d’API hôte, sortie excessive, boucle, plafond mémoire, annulation et renouvellement du processus testés. Deux exécutions du démarrage avec somme ont pris 1 765 et 2 350 ms pour 9 940 992 et 9 900 032 octets de pic de mémoire engagée du Job. Ces observations sur une machine de développement en charge ne constituent pas une garantie de latence. |
| Taille Windows x64 | Le lot autonome de référence pesait 90 585 094 octets. Avec les bibliothèques communes déjà fournies par le client, le lot ajouté contient six fichiers, soit 3 488 838 octets, dont 3 002 368 pour Jint et 374 784 pour Acornima. Un ZIP témoin pèse 1 394 115 octets. La taille du paquet de mise à jour dépend du conditionnement final. |
| Android Connected ARM64 Release | Avec le SDK .NET 11.0.101 et les références déjà construites, compilation de Java, de la liaison C# générée, du noyau et de l’application réussie sans avertissement. L’AAR de JavaScriptSandbox pèse 104 765 octets, le JAR de Guava 2 992 246 et la classe adaptatrice 2 996, avant conversion en DEX et compression. Android fournit le moteur du service isolé. |

La version Android 2.0.7.0 a été assemblée et signée après réduction. L’alignement à 16 Kio et la signature v3 ont été vérifiés. Les essais de dialogue avec les services OAuth et de recherche utilisent des données de test. L’installation sur téléphone physique et les dialogues de coffre restent à contrôler sur les appareils cibles.
