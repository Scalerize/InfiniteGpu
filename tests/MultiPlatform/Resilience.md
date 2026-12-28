# Couverture des incidents K1

Chaque ligne est à vérifier en Network, Personal et Mixed. La matrice conserve 21 résultats fonctionnels. Neuf contrôles distincts portent sur les incidents et les autorisations. Un contrôle commun ne démontre ni l’exécution d’un modèle précis ni la disponibilité d’une puce physique.

Depuis la racine, après la [préparation locale](README.md#préparation), limiter le banc à un processeur et conserver 4,5 Gio libres avant chaque lancement.

```powershell
$env:DOTNET_PROCESSOR_COUNT = '1'
& ./tests/MultiPlatform/Test-Matrix.ps1
& ./tests/MultiPlatform/Invoke-Matrix.ps1 -Run -MinimumFreeMiB 4608 -ControlsOnly
& ./tests/MultiPlatform/Invoke-Matrix.ps1 -Run -MinimumFreeMiB 4608 -SkipControls
```

| Charge | Appareils et partage vérifiés | Panne, délai, profil et propriétaire | Budget et échéance |
|---|---|---|---|
| Inférence ONNX | Trois processus Windows, lots, tenseurs et couches. Deux baux concurrents sur le même GPU simulé dans Placement. | Placement déconnecte le PC après attribution, retire la capacité, expire le bail et impose une reprise CPU. CurrentPlacement vérifie le refus d’accès aux fichiers. | Refus à solde nul sur les routes payantes et exécution privée gratuite. Le dépôt direct d’inférence n’accepte aucun devis d’entraînement. |
| Inférence PyTorch exportée | Même distribution, graphe BERT et manifeste exportés, référence indépendante. | Même admission et mêmes baux ONNX après export. Les incidents du contrôle Placement ne rejouent pas l’export. | Même contrôle de solde que le graphe ONNX. Aucun identifiant de devis à expirer sur cette route. |
| Délégation dynamique | Une région par fournisseur. En Mixed deux baux simultanés appartiennent à deux comptes distincts. | Regions retire le PC propriétaire avant soumission, laisse sa connexion périmée en mémoire, puis invalide le profil du fournisseur actif et fait expirer son bail. | Refus exactement à échéance et sans solde sur les routes payantes. Vérifier la limite d’octets, d’appels et d’opérations, la réservation conservée puis libérée par annulation. |
| Gradients délégués | Même chevauchement en Mixed. La dérivation est un contrôle interne à l’entraînement. | Regions provoque une panne en phase avant, puis dans une autre session à la phase arrière. La reprise du calcul complet avec checkpoint relève de RegionTraining. | Le remplacement doit conserver la phase, le règlement de l’aller et les quotas épuisés. Vérifier le refus du résultat tardif, du changement de phase et du double paiement. |
| Décodeur Hugging Face | 1, 4, 4 puis 3 processus Windows. Vérifier les prédictions et le réemploi des poids. | Le demandeur perd sa connexion de suivi pendant la panne du rang 1. Les anciens tickets doivent être refusés, les autres rangs conservent leurs identités. Broker contrôle les délais sur le transport commun. | Le reçu en jetons doit correspondre aux baux gagnants. Le rang fautif ne reçoit aucun paiement. Broker contrôle le quota de relais. L’inférence native directe ne demande aucun devis d’entraînement. |
| Entraînement ONNX | Deux travailleurs et réduction. Quotes compare les règlements SQL sur un et deux PC. | Reconnexion sans moteur valide, refus du checkpoint tardif et libération du bail sur la tâche simple en Network et le réducteur final en Personal et Mixed. Recovery provoque aussi une panne pendant une étape du graphe. | Quotes exige un devis dans les trois modes, le refuse à l’échéance et vérifie le refus à solde insuffisant sur les deux routes payantes. |
| Entraînement LoRA | Comparer les facteurs sur 1, 2 et 4 processus, puis la reprise de 4 vers 3 à une reprise indépendante sur 2. | Couper la connexion de suivi pendant la reprise et provoquer la panne d’un rang. Vérifier les tickets révoqués, les versions 4 et 8 et l’empreinte de la base gelée. Broker exclut les vieux profils du groupe et du paiement. | Devis périmé, plafond trop faible en mode payant, devis renouvelé et reçu final couvrant uniquement les rangs utiles. |

## Perte du moteur d’un fournisseur mobile

Après la préparation locale, lancer ce contrôle complémentaire en Network depuis la racine.

```powershell
dotnet run --project tests/InfiniteGPU.OnnxClusterTests -c Release -- --azurite artifacts/api-test-azurite/node_modules/azurite/dist/src/blob/main.js --fixtures artifacts/engine-v2/fixtures --regions --phone-recovery
```

Le [scénario de reprise](../InfiniteGPU.OnnxClusterTests/Requester.PhoneRecovery.cs) utilise deux fournisseurs mobiles C# sur PC, un stockage Azurite local et une base jetable. Le banc coupe le canal du premier moteur après réception des entrées. Le second doit reprendre le calcul et renvoyer les indices 1 et 3 de `NonZero` dans un seul fichier NPY de forme `[1,2]`. Deux baux successifs doivent figurer dans l’historique, avec un seul reçu, une seule rémunération simulée et aucun solde réservé. La coupure est simulée et le calcul utilise le moteur CPU. Le rétablissement du service Android reste à vérifier sur appareil.

## Lecture des preuves

Le contrôle Regions garde trois offres simultanées dans chaque destination. Les [profils synthétiques](../InfiniteGPU.DispatchTests/RegionCapacityScenarios.cs) utilisent les décisions et les baux de SQL Server. Le débit montant du NPU passe de 100 à 10 Mbit/s pour un retour autorisé de 1 Mio. Le GPU reçoit le bail à la limite exacte de mémoire, puis le CPU reprend après expiration et perte d’un octet de capacité. Vérifier un seul débit sur le compte en Network et aucun sur les deux reprises personnelles. Ce scénario ne mesure pas le débit d’un appareil physique.

- Dans `benches.tsv`, exiger `Passed` pour chaque banc sélectionné. Les journaux du lanceur conservent des marqueurs fermés, sans jetons ni identifiants. Le contrôle Broker exécute déjà la vérification SQL des profils LoRA.
- Pour rejouer la perte d’une réponse HTTP, le changement de fournisseur et la reprise SGD, ajouter `-ControlsOnly -Workload Gradients -RegionTraining`. Pour comparer une exécution séquentielle sur un seul fournisseur et une bascule entre deux, utiliser `-ControlsOnly -Workload Dynamic -RegionOutputs`.
- Les comptes, connexions et baux sont distincts sur un seul hôte. Les essais de retrait de profil utilisent la base SQL de test et l’horloge du banc. Les limites de temps internes du lanceur ne constituent pas une injection de panne réussie.
- La coupure de la connexion de suivi du demandeur et la perte d’un appareil qui héberge le calcul sont deux incidents distincts. Les essais physiques sur PC séparés, téléphone et matériel partagé entre applications restent à conduire séparément.
