# Sessions de régions ONNX

L’application authentifiée conserve le contrôle du programme et envoie un graphe ONNX autonome par appel. Le serveur reçoit les références des fichiers du propriétaire, les tailles vérifiées et la destination. Les clés d’API publiques ne donnent pas accès aux sessions.

| Destination | Préfixe de soumission |
| --- | --- |
| Network | `/api/tasks` |
| My PC | `/api/personal/tasks` |
| Mixed | `/api/mixed/tasks` |

1. Envoyer un `RegionQuoteRequest` à `POST {préfixe}/region-quote`. Le serveur conserve un devis sans débit ni réservation. L’application vérifie la destination, l’empreinte du périmètre, la date d’expiration UTC, les plafonds d’appels et d’opérations ainsi que le montant maximal en USD. Elle présente ces informations à la personne qui lance le calcul avant l’envoi de ses fichiers.
2. Lorsque le demandeur lance la tâche, obtenir les tickets via `POST {préfixe}/upload-url`. Utiliser des identifiants de tâche et de sous-tâche neufs pour chaque appel. Envoyer le modèle sous le nom `model` et les entrées NumPy sous leurs noms de tenseurs. Utiliser uniquement les références stables `blobUri` dans les tâches.
3. Envoyer `RegionSubmission<CreateTaskRequest>` à `POST {préfixe}/region`. La séquence commence à 1. Chaque requête doit décrire une inférence avec entrées et sorties binaires `npy`. Le premier appel réserve le plafond total sous verrou du compte. Chaque appel transfère une part de cette réservation à une tâche ONNX et conserve le tarif du devis. Les règles de sélection de machine, de bail et de facturation des tâches ONNX s’appliquent.
4. Attendre la fin de la tâche par `GET /api/tasks/{id}`, puis lire `GET /api/tasks/{id}/results`. Le client vérifie les noms, formats, dimensions, types, tailles et empreintes SHA-256 avant de reprendre le programme. Une perte de réponse autorise la répétition de la soumission à l’identique avec les mêmes identifiants. Le serveur refuse une deuxième tâche pour la même séquence et toute séquence suivante tant que la précédente est inachevée.
5. Fermer par `POST {préfixe}/region-close` avec `RegionCloseRequest`, y compris après un abandon. La fermeture annule la tâche en cours et libère la réserve. L’annulation directe de la tâche produit le même effet. À expiration, le serveur écarte les nouvelles affectations et les résultats tardifs. Le balayage périodique termine les tâches restantes et supprime les devis expirés. Les reçus des tâches restent dans l’historique.

## Limites

Par défaut, une session Python peut envoyer 4 096 appels et déléguer 1 048 576 opérations au total. Le serveur lit ces deux plafonds dans `TaskLimits:Python`. Voir le [guide des limites de session](../../../README.md#dynamic-python-session-limits) pour les bornes, la configuration par environnement et le calcul du montant réservé. Un appel regroupe plusieurs opérations du modèle. Par exemple, une convolution suivie de ReLU peut représenter un appel et deux opérations, indépendamment du nombre de multiplications.

Les plafonds de durée et de volume restent distincts. Un devis couvre au plus 600 secondes et 2 Gio de fichiers cumulés. `Pricing:Quotes:LifetimeMinutes` peut raccourcir sa durée. `Pricing:Quotes:RegionQuotesPerOwner` limite le nombre de devis par compte jusqu’à leur expiration, y compris les devis clôturés.

Le compteur de volume additionne les tailles de stockage du modèle et des entrées ainsi que le maximum de sortie annoncé pour chaque appel. Le serveur vérifie la somme des tailles de sortie dans le stockage avant le règlement. Le client borne aussi chaque téléchargement. Le compteur couvre les fichiers logiques. Les en-têtes HTTP, les retransmissions réseau, les lectures répétées et les dépôts rejetés dépassent ce périmètre. Une URL de dépôt déjà délivrée reste utilisable jusqu’à sa propre expiration.

L’empreinte de périmètre est fournie par le client. Elle lie le devis au programme approuvé dans cette application. Elle ne constitue pas une attestation indépendante de la provenance des graphes.

## Réutilisation des régions sur un même PC

Quand le devis automatique annonce `regionReuseVersion = 1`, l’émetteur peut joindre les empreintes SHA-256 du graphe et des fichiers NPY complets, en-têtes compris. Chaque empreinte inclut un préfixe propre à la session et à la phase. Le serveur fixe ce préfixe, l’échéance et les tailles mesurées pour le fournisseur retenu. Chaque appel garde ses références, ses autorisations, son bail et son débit. Une reprise avec des empreintes différentes invalide la clé de rejeu.

Quand le devis annonce aussi `reuseSources = true`, la tâche suivante peut demander à relire le graphe ou certaines entrées de la dernière tâche terminée. Seuls les fichiers déposés pour cette tâche sont éligibles. Un fichier emprunté ne peut donc pas servir de source au prochain emprunt. Le serveur contrôle la session, le propriétaire, la phase, le nom, la position, les empreintes, les tailles, les ETag de stockage, l’expiration et l’absence de suppression approuvée. Il vérifie encore le fichier avant de délivrer un lien en lecture seule limité à l’échéance de la session. Les volumes logiques et les tarifs restent identiques.

En cas de refus explicite `HTTP 412` avec le code `region_source_unavailable` avant toute réservation, l’émetteur envoie les seuls fichiers omis et soumet une fois le même identifiant de tâche et la même séquence sans option de réutilisation. Une panne, un refus d’accès ou une réponse ambiguë ne déclenche jamais cette substitution.

Après confirmation du bail, le fournisseur Windows vérifie les références de la tâche et les empreintes. Il peut relire les octets déjà vérifiés dans la même session pour le même compte et le même appareil. Le cache en mémoire contient au plus 129 fichiers et 32 Mio, dans la limite de la mémoire disponible pour le partage, du réglage local et d’un seizième de la réservation. Un changement de graphe, d’appareil ou de budget interdit la réutilisation de la session native compilée. Une nouvelle entrée déclenche toujours un calcul.

La déconnexion, une erreur d’exécution, l’inactivité ou l’échéance libèrent les données conservées. Une clôture anticipée interdit immédiatement tout nouveau bail. Le serveur avertit par SignalR les PC connectés qui ont annoncé `regionRelease` et qui conservent encore un bail de cette session. La notification concerne le compte fournisseur, l’appareil, la dernière réservation, l’empreinte de phase et l’échéance exacts. Si un transfert ou un calcul est encore en cours, la purge attend sa fin. Le serveur ne conserve qu’une destination par appareil connecté. Si la notification est perdue ou que la clôture arrive sur un autre serveur, les données expirent au délai d’inactivité local ou à l’échéance du devis. Les versions antérieures et les téléphones ne reçoivent aucune commande nouvelle.

## Phases et remplacement d’un fournisseur

Un devis ordinaire autorise les régions d’inférence. Pour déléguer des calculs d’entraînement, l’émetteur doit demander `trainingPhases = true` et vérifier la réponse avant de charger ses fichiers. Le premier appel doit être `forward`. Les appels suivants peuvent être `forward` ou `backward` dans les mêmes limites cumulées de volume, de durée, de coût et de nombre d’appels. Le serveur réserve ces phases aux PC qui déclarent explicitement leur prise en charge. La phase logique du bail doit correspondre au rapport du fournisseur et au reçu. Chaque région reste un graphe ONNX au tarif d’inférence. Le PC émetteur conserve le contrôle des mises à jour des poids.

Après remplacement d’un fournisseur, les sources gardent les références de la première tentative. Les sorties appartiennent exclusivement à la tentative terminée. En cas de changement d’identifiant sur le reçu, le client vérifie la chaîne de remplacement auprès de la route authentifiée `/api/tasks/{id}/topology`. Chaque tentative intermédiaire doit appartenir à la même phase, avoir échoué sans débit et pointer vers la suivante. Seule la dernière peut être terminée et facturée. Le canal direct de la tentative initiale est alors écarté.

## Mise en service et validation

Appliquer la migration additive `20261227101649_RegionSessions` avant tout démarrage avec cette version du serveur. Tous les services qui réservent ou dépensent le solde doivent connaître les réservations de régions avant ouverture aux clients. Pour revenir à un serveur antérieur, arrêter les nouvelles soumissions et attendre la libération de toutes les réservations en cours.

Les tests `InfiniteGPU.DispatchTests --region-sessions` démarrent un hôte Kestrel en boucle locale et SQL Server LocalDB. Le transport du SDK Azure répond en mémoire aux requêtes de métadonnées des fichiers synthétiques. `--pricing-admission` exerce les courses de réservation et de paiement et `InfiniteGPU.MigrationTests` vérifie les mises à niveau sur des bases jetables.

Sous Windows, `InfiniteGPU.IsolationTests --region-reuse` vérifie l’isolation, les quotas, l’éviction et l’expiration du processus. `InfiniteGPU.OnnxClusterTests --azurite <chemin-local-de-blob/main.js> --fixtures <répertoire-local> --regions --reuse` mesure les écritures et les lectures sur Azurite avec un seul PC admissible et deux appels MatMul sous des baux distincts. Il vérifie également la clôture de la session native avant son délai d’inactivité.
