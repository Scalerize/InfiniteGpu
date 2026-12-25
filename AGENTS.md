# Site public InfiniteGPU

Pour les textes de `landing/`, adopter un ton commercial et accessible. Commencer par le bénéfice concret pour la personne qui lance un calcul ou partage son PC. Préférer une formule courte et un exemple parlant. Réserver les détails de fonctionnement au guide API.

# Frontend

Adopter un ton user-friendly et accessible. Ne pas forcément exposer la totalité des options de configuration à l'utilisateur. Lui présenter d'abord une alternative simple et éventuellement cacher les détails les plus complexes, soit totalement, soit derrière un bouton moins mis en avant. 

# Publication de l’API Linux

- Depuis la racine, créer une archive neuve avec `python tools/package_backend.py output/api-release.zip`. Le script publie en Release autonome pour Linux x64. Sous Windows, les outils ZIP génériques peuvent perdre les droits Unix nécessaires au démarrage.
- Avant tout envoi, exécuter `python tools/package_backend.py --verify output/api-release.zip` sur le fichier exact à transférer. Arrêter en cas d’erreur. Le lanceur, les bibliothèques natives et `createdump` doivent être exécutables (0755), les autres fichiers en 0644. Ne pas recompresser le résultat.
- Vérifier la cible, la configuration de production, les migrations et la disponibilité du paquet précédent. Garder les secrets dans les gestionnaires de configuration et ne jamais les afficher dans les journaux ou les instructions.
- Après transfert, attendre le démarrage effectif du nouveau conteneur. Un transfert accepté ou un ancien conteneur sain ne valide pas la nouvelle version. Vérifier le paquet actif, les journaux de démarrage, `/health/live` (200), `/health/ready` (204) et une route propre à la version. Pour Studio, `GET /api/studios` sans session doit renvoyer 401.
- En cas d’échec de démarrage, réactiver le paquet précédent compatible avec le schéma et vérifier le retour du service. Éviter les redémarrages répétés pendant le préchauffage. Ne publier le manifeste desktop et le frontend qu’après validation de l’API et vérification de l’empreinte du MSI téléchargé depuis son URL publique.
- En cas d’erreur SQL au démarrage, distinguer la migration de schéma du contrôle automatique des anciennes clés. Vérifier uniquement les compteurs agrégés et les journaux expurgés. Ne pas modifier les réglages d’authentification pour contourner un échec.
- Après publication du manifeste et de sa signature, rafraîchir le cache du site public et vérifier les octets téléchargés à travers le proxy. Après publication des pages, contrôler leurs liens MSI. Tester les garde-fous du paquet avec `python tools/test_package_backend.py`.
