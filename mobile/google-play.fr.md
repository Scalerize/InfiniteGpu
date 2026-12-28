# Dossier de préparation Google Play

La publication Android de `com.scalerize.infinitegpu` revient à Frank. Le [guide de construction et de signature](README.md) distingue les paquets de test, la clé d’importation et le certificat distribué. Les textes proposés ici supposent que le parcours décrit fonctionne sur le canal retenu. Vérifier la configuration active de l’API avant de les reprendre.

## Fiche française

**InfiniteGPU**

*Suivez vos calculs et utilisez vos Studios depuis votre téléphone.*

Retrouvez vos demandes en cours, vérifiez leur progression et consultez les résultats dès qu’ils sont prêts. Dans un Studio déjà configuré, reprenez une conversation ou lancez-en une nouvelle. Posez par exemple une question à votre assistant de voyage et retrouvez sa réponse dans le même fil.

Consultez les performances de vos appareils, votre solde et votre historique. Un compte InfiniteGPU est nécessaire. Selon la configuration du Studio, l’envoi d’un message peut utiliser votre solde.

**Paragraphe à inclure uniquement si le partage est proposé sur le canal**

Vous pouvez aussi partager la puissance disponible de votre téléphone avec les autres utilisateurs. Choisissez vos limites et arrêtez le partage à tout moment. Les calculs compatibles démarrent lorsque le téléphone est inactif, en charge et connecté à un Wi-Fi non facturé au volume. Le partage se met en pause dès que vous reprenez le téléphone. Les performances dépendent de votre appareil.

## English listing

**InfiniteGPU**

*Track your jobs and use your existing Studios from your phone.*

Check the progress of a job and view the result when it is ready. Open an existing Studio, continue a conversation or start a new one. Ask your travel assistant a question and find the answer in the same thread.

Review device performance, your balance and your account history. An InfiniteGPU account is required. Depending on the Studio settings, sending a message may use your account balance.

**Optional paragraph for a release with phone sharing enabled**

Share spare computing power with other InfiniteGPU users. Choose your limits and stop at any time. Compatible jobs run when your phone is idle, charging and on unmetered Wi-Fi. Using your phone pauses sharing. Performance varies by device.

## Coordonnées et écrans

Utiliser le [site public](https://www.infinite-gpu.scalerize.fr/), le contact [hello@scalerize.fr](mailto:hello@scalerize.fr), la [politique de confidentialité](https://www.infinite-gpu.scalerize.fr/privacy-policy.html) et le [parcours de suppression du compte](https://www.infinite-gpu.scalerize.fr/privacy-policy.html#delete-account). Contrôler la page déployée et son ancre en navigation privée avant soumission.

Les deux visuels de la remise locale reprennent l’infini noir et bleu sur fond blanc exporté par `PrepareBrand`. Ils respectent les formats des [ressources de fiche Google Play](https://support.google.com/googleplay/android-developer/answer/9866151?hl=fr). Vérifier l’aperçu Play sur les fonds clair et sombre, notamment sur les pages qui utilisent un fond blanc. Le document `evidence/listing.json` contient les dimensions, le type PNG et les empreintes des fichiers.

| Fichier | Format | Texte alternatif proposé |
| --- | --- | --- |
| `listing/icon-512.png` | 512 × 512, PNG 32 bits avec canal alpha, moins de 1 024 Ko | Symbole infini noir et bleu sur fond blanc. |
| `listing/feature-1024x500.png` | 1 024 × 500, PNG 24 bits sans alpha | Le nom InfiniteGPU et son symbole au centre de lignes bleues reliées par des points. |

Les propositions en anglais de la remise locale se trouvent dans `screenshots/en-US/`. Elles montrent la véritable WebView Android avec un serveur de recette et des données synthétiques. Le rapport `evidence/screenshots.json` conserve les dimensions, les empreintes des originaux et la comparaison de tous les pixels décodés. Les cinq PNG RVB 24 bits de 720 × 1 560 satisfont les dimensions de base du téléphone, entre 320 et 3 840 pixels avec un rapport maximal de 2,3. Valider chaque écran contre le paquet et le compte proposés au public. Retenir deux à huit captures fidèles. Pour les formats promotionnels, prévoir quatre nouvelles captures portrait 9:16 d’au moins 1 080 × 1 920, sans agrandir ces fichiers.

| Proposition | Vérification avant utilisation |
| --- | --- |
| 01 · Conversation Studio | Montrer la réponse et la commande de signalement. Confirmer que le Studio de démonstration est accessible sur le canal. |
| 02 · Liste des Studios | Vérifier les actions disponibles pour le compte de revue. |
| 03 · Import d’une matrice | Montrer les valeurs d’un exemple ONNX, sans chemin ou donnée personnelle. |
| 04 · Mesures du téléphone | Les valeurs de l’émulateur ne représentent pas celles d’un modèle commercial. Privilégier une nouvelle capture sur un appareil pris en charge. |
| 05 · Pause du partage | Utiliser uniquement si le partage est proposé sur ce canal et si l’état correspond au parcours de revue. |

Compléter si possible avec une demande terminée et son résultat réel. Prévoir des captures adaptées aux langues effectivement proposées dans l’application.

## Scénario de revue sans facturation commerciale

1. Préparer un compte distinct réservé à la revue, accessible depuis l’application soumise, avec un Studio déjà créé, un jeu de données synthétique autorisé et un solde d’essai. Saisir les informations d’accès uniquement dans [Accès à l’application](https://support.google.com/googleplay/android-developer/answer/9859455?hl=fr). L’évaluateur doit pouvoir rouvrir le compte sans dépendre d’un code reçu par Frank.
2. Ouvrir **My Devices**, identifier le téléphone et vérifier que les mesures absentes restent indiquées comme indisponibles. Consulter une demande terminée depuis ce compte.
3. Dans **Studio**, envoyer une question à partir du contenu d’essai, vérifier le résultat et montrer **Report content**. Réserver les signalements envoyés à un environnement de revue qui les traite explicitement.
4. Si le partage est actif, lancer **Share this phone**, ajuster les limites et sélectionner **Start sharing**. Montrer la notification Android. Laisser le téléphone branché, en Wi-Fi non facturé au volume, sans action pendant au moins une minute. Observer l’affectation du calcul d’essai. Vérifier sa pause pendant l’utilisation puis la reprise.
5. Arrêter via **Stop sharing** dans la notification. Contrôler la disparition de l’offre, du service et de la notification. Ouvrir le journal du compte et vérifier l’absence de double écriture après reprise.
6. Dans **Settings**, montrer **Delete account** puis annuler pour garder le compte de revue utilisable. Vérifier séparément la suppression effective sur un compte jetable.

### Justification du service de premier plan

Le propriétaire ouvre volontairement une session de partage pour proposer de la capacité au réseau. Pendant cette session, le téléphone communique sa disponibilité et doit pouvoir répondre aux affectations dont la durée est bornée. Une interruption pendant un calcul peut invalider un bail, nécessiter une nouvelle affectation et retarder la réponse au demandeur. L’utilisateur peut suspendre le calcul en reprenant le téléphone ou arrêter la session depuis la notification et depuis l’application. La session ne redémarre pas seule après l’arrêt manuel.

Fournir la [déclaration de service de premier plan](https://support.google.com/googleplay/android-developer/answer/13392821?hl=fr) et un lien vers une vidéo de ce parcours sur le paquet présenté. Documenter aussi les périodes sans affectation et justifier leur durée. Montrer les arrêts lors d’une déconnexion du compte et d’un refus du serveur. Distinguer ces arrêts de la pause lors du débranchement ou de la perte du Wi-Fi compatible. Refaire le test après [refus des notifications sous Android 13 ou ultérieur](https://developer.android.com/develop/ui/views/notifications/notification-permission) et montrer l’arrêt depuis l’application.

Sur Android 17 ou ultérieur, montrer aussi la demande système d’[accès au réseau local](https://developer.android.com/privacy-and-security/local-network-permission) lors de l’activation du transfert direct pendant le partage. Vérifier qu’aucune demande ne surgit en enregistrant les préférences lorsque le partage est arrêté. En cas de refus, le transfert direct reste possible entre deux adresses IPv6 publiques compatibles. Montrer que le résultat reste récupérable depuis le stockage si aucune route autorisée n’est disponible.

La désactivation distante du partage masque les commandes et interdit les affectations. Elle conserve les permissions déclarées dans l’AAB. Expliquer à la revue ce qui est livré et comment tester le service. Justifier le type [specialUse](https://developer.android.com/develop/background-work/services/fgs/service-types), la durée d’attente, le verrou CPU et la nécessité d’une disponibilité immédiate face aux [règles de Google Play](https://support.google.com/googleplay/android-developer/answer/16559646?hl=fr). Si cette nécessité ne peut être démontrée, revoir le paquet avant dépôt. Le test local hors ligne ne couvre pas ce service.

## Éléments à vérifier pour la sécurité des données

Confronter cette liste aux flux réels de la version soumise et aux traitements du serveur et des SDK. Pour chaque famille, préciser si elle est obligatoire, si elle quitte l’appareil, son destinataire, sa finalité et la durée de conservation. Utiliser les définitions de la [fiche Sécurité des données](https://support.google.com/googleplay/android-developer/answer/10787469?hl=fr) pour qualifier la collecte et le partage, y compris les échanges entre participants.

| Données | Vérification à effectuer |
| --- | --- |
| Adresse électronique et identifiants de compte, session et installation | Authentification, accès, association des appareils et fermeture de compte |
| Conversations, pièces jointes, résultats et signalements | Traitement par le service et les fournisseurs autorisés, conservation des échanges, modération des contenus et suppression des objets devenus inutiles |
| Caractéristiques et mesures matérielles, disponibilité, durée, taille et statut des calculs | Découverte, affectation, contrôle du travail et règlement. Distinguer les mesures transmises des conditions de batterie, d’utilisation et de température traitées localement |
| Historique des transactions, solde et gains | Lecture du compte, justificatifs et obligations de conservation. Confirmer l’absence de collecte de nouveaux moyens de paiement sur Android |
| Adresses réseau et téléversements | Connexions à l’API, stockage et découverte des pairs. Les connexions directes peuvent exposer les adresses aux autres participants |
| Journaux, diagnostics et SDK | Recenser ce qui sort effectivement de l’appareil. Contrôler l’absence de données privées, de tickets de téléchargement et de jetons d’accès dans les traces |

Vérifier la [suppression de compte](https://support.google.com/googleplay/android-developer/answer/13327111?hl=fr) dans le client et depuis le Web. Les fichiers du demandeur devenus inutiles sont supprimés après contrôle des tâches actives, des liens temporaires et des éventuels blocages. Les fournisseurs conservent leur historique de travail et de règlement.

## Solde et activité financière

L’application Android permet de consulter le solde et le journal. Les paiements, la configuration des virements et les retraits restent réservés au client de bureau. Un calcul demandé en Studio peut consommer du solde et une prestation de calcul peut produire un crédit. Confronter ces deux flux aux [règles de paiement de Google Play](https://support.google.com/googleplay/android-developer/answer/9858738?hl=fr) pour les marchés visés avant soumission. Éviter tout renvoi vers un paiement externe dans la fiche et dans l’application. Décrire les fonctions effectivement présentes dans la [déclaration des fonctionnalités financières](https://support.google.com/googleplay/android-developer/answer/13849271?hl=fr). Le masquage des commandes de paiement ne suffit pas à qualifier les flux de calcul.

## Classification et contenu

Déclarer la génération de contenu en Studio, les types de pièces jointes et l’accès aux résultats dans le [questionnaire de classification](https://support.google.com/googleplay/android-developer/answer/9859655?hl=fr). Vérifier le public effectivement ciblé, les restrictions de contenu des modèles présentés et les traitements de signalement. Faire tester le refus de contenus interdits et la [fonction de signalement intégrée](https://support.google.com/googleplay/android-developer/answer/13985936?hl=fr) avant remise. Les organismes de classification attribuent les âges à partir des réponses du responsable de publication.

Le responsable de publication valide les réponses finales et joint les justificatifs dans Play Console. Garder les comptes de revue, les mots de passe et les clés hors du dépôt et des pièces publiques.
