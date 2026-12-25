# Utiliser Studio

Dans **Requests → New request**, choisir **Studio** à l’étape **How will you run this model?**. On peut aussi passer par **Studio → New studio**.

Le parcours reprend les réglages de Request Template. Une fois le studio créé, la session du propriétaire suffit. Aucune clé API n’est nécessaire. Un studio privé ne peut pas être appelé depuis les routes publiques de templates.

## Lancer un calcul

Choisir le modèle et la destination, puis régler **Max cost per call (USD)** pour plafonner chaque tâche sur le réseau. Ce réglage reste dans la configuration. Les calculs sur **My PCs** suivent la tarification personnelle.

Chaque envoi accepté crée une tâche. **Regenerate** crée une nouvelle tâche avec les entrées de l’échange choisi et le contexte courant du fil. **View task** ouvre le détail de la tâche. Les transferts et les devis ne lancent aucun calcul. Le coût final apparaît sous le résultat.

Fermer Studio laisse le calcul en cours. Les studios et les échanges soumis sont conservés côté serveur. Les brouillons en cours de saisie restent en mémoire pendant la navigation entre les fils d’un même studio ouvert.

## Organiser les échanges

- Pour un modèle de dialogue, le serveur réutilise jusqu’à 16 échanges terminés, dans la limite de la taille autorisée. Un indicateur signale une réduction du contexte. **New conversation** repart de zéro.
- Pour les questions sur une image, une vidéo, un enregistrement ou un document, la source reste disponible. On peut la retirer ou la remplacer avant l’envoi.
- Pour les autres modèles, le fil regroupe des calculs indépendants. **Use as input** permet de reprendre une sortie compatible.
- Modifier la configuration crée une version. Les anciens fils restent consultables en lecture seule. **Rename** conserve la version en cours. **Duplicate** copie la configuration sans les conversations.
- **Pause** suspend les nouveaux envois. **Archive** retire le studio de la liste courante.

## Fichiers et résultats

Les champs dépendent du modèle sélectionné. Les réglages fixes ne sont pas redemandés lors d’un envoi. Les types acceptés et les limites sont validés avant l’exécution. Les modèles Any-to-Any sont exclus.

Pour les documents avec coordonnées de mots, choisir une page PDF contenant du texte sélectionnable. Le navigateur prépare une image et les coordonnées sur cette page. Pour un scan, fournir également les mots et leurs coordonnées OCR au format demandé. Le studio ne lance pas d’OCR automatique.

Pour les tenseurs binaires NumPy, utiliser le format numérique NPY v1, en ordre C. Les entrées structurées peuvent être renseignées en JSON ou depuis un CSV compatible. Les fichiers 3D PLY disposent d’un aperçu WebGL et restent téléchargeables si le rendu est indisponible.

La disponibilité d’un calcul dépend du moteur et de la révision du modèle. La présence d’un lecteur ou d’un champ d’import n’ajoute pas de nouveau moteur d’inférence.

## Déploiement et vérification

Appliquer la migration EF Core `20261225201726_StudioConversations` après `20261225192049_MixedExecution`, avant de démarrer la nouvelle version du backend. Les templates existants conservent leur usage API.

Depuis la racine du dépôt, sur Windows avec SQL Server LocalDB et le SDK .NET du projet, les commandes suivantes vérifient le parcours et la persistance.

```powershell
dotnet run --project tests/InfiniteGPU.MigrationTests
dotnet run --project tests/InfiniteGPU.DispatchTests -- --templates
npm --prefix frontend run test:studio
```

La suite `dotnet run --project tests/InfiniteGPU.DispatchTests -- --files <chemin-vers-azurite/dist/src/blob/main.js>` couvre également le dialogue en trois tours et la circulation d’un tenseur ONNX avec Azurite. Les résultats des fournisseurs sont déterministes dans ces tests.

