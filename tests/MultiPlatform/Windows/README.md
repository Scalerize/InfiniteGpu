# Contrôle du retour à la version précédente sous Windows

## Vérification locale sans installation

Le projet réutilise le lecteur de manifeste signé et les contrôles du paquet de production. Le mode de vérification des garde-fous s’appuie exclusivement sur des données synthétiques en mémoire et la clé publique intégrée. Il ne consulte ni l’installation locale ni les préférences du poste.

```powershell
dotnet build tests/MultiPlatform/Windows/InfiniteGPU.RollbackCheck.csproj -c Release
dotnet tests/MultiPlatform/Windows/bin/Release/net11.0-windows/InfiniteGPU.RollbackCheck.dll --verify-guards
```

Un succès dans ce mode valide les refus de versions non croissantes, signatures invalides, préférences altérées et comptes rendus incohérents. La preuve du retour à la version précédente exige une exécution distincte dans un invité jetable.

## Scénario G5 dans un invité jetable

Utiliser exclusivement un invité Windows 11 x64 de test, sous Hyper-V, VMware ou VirtualBox. Un échec ou une interruption du programme peut laisser l’invité dans un état incomplet. Conserver un point de contrôle et détruire ou réinitialiser l’invité à la fin, quel que soit le résultat.

1. Préparer dans l’invité un compte de test administrateur et le runtime .NET correspondant. Installer dans cet invité la version de référence 2.0.0.0, démarrer l’application et enregistrer un choix réel de partage. Fermer l’application et ses processus. Ne jamais copier le profil de l’hôte.
2. Sur le disque système de l’invité, prévoir un dossier par version. Chacun doit contenir `release.json`, `release.json.sig` et le MSI x64 d’origine conforme au manifeste signé. La nouvelle version doit augmenter l’une des trois premières composantes, par exemple 2.0.1.0. Le banc n’a besoin d’aucune clé privée.
3. Copier la sortie de compilation dans un troisième dossier du disque système. Désactiver les partages avec l’hôte et déconnecter les interfaces réseau. Créer le point de contrôle de l’invité.
4. Dans cet invité uniquement, créer le marqueur d’autorisation en texte ASCII à l’emplacement `%ProgramData%\InfiniteGPU-G5.disposable`. Sa ligne unique doit contenir `G5-ROLLBACK ` suivi du GUID local de l’invité au format D en minuscules, fourni par la valeur `MachineGuid` de `HKLM\SOFTWARE\Microsoft\Cryptography`. Ne pas exporter cette information.
5. Avec le même compte interactif, dans un terminal élevé dans l’invité et depuis le dossier du banc, exécuter la commande suivante une seule fois.

```powershell
.\InfiniteGPU.RollbackCheck.exe --rollback-in-disposable-vm --from C:\G5\reference --to C:\G5\candidate
```

Le banc exige une seule inscription initiale du produit et vérifie les deux publications. Il ouvre une [transaction MSI](https://learn.microsoft.com/en-us/windows/win32/api/msi/nf-msi-msibegintransactionw), installe le paquet candidat, compare ses fichiers et contrôle les choix de partage. Un refus simulé du contrôle de santé entraîne [l’annulation de la transaction](https://learn.microsoft.com/en-us/windows/win32/api/msi/nf-msi-msiendtransaction). Le banc n’offre aucun chemin de validation définitive de la transaction.

Accepter uniquement le code de sortie zéro et le rapport JSON `Passed=true` avec `Stage=complete`. Les preuves avant et après doivent être identiques, celle du candidat doit être distincte, et les préférences de partage doivent retrouver exactement leurs octets d’origine. Le rapport agrégé exclut le contenu des profils et les identifiants de machine. Il ne valide ni une panne de courant réelle ni un échec du réseau de distribution.
