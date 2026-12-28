# Préparer l’APK Android stable

Cet outil .NET 11 vérifie un APK autonome signé et prépare les fichiers de la landing dans un dossier local. Il ne signe rien et ne publie rien. Le fichier AAB destiné à Google Play reste séparé.

## Préparation

Utiliser un dossier de préparation privé sous `output/` et conserver son contenu entre deux versions. Installer Java et les Android SDK Build Tools avec `aapt` et `lib/apksigner.jar`. Vérifier l’[empreinte du certificat de signature d’application](https://developer.android.com/studio/publish/app-signing) de la version distribuée par Google Play. Une clé d’importation distincte ne permet pas de signer des mises à jour compatibles. En cas de rotation de clé, vérifier séparément la compatibilité des appareils avant toute distribution. L’outil refuse un changement de certificat.

Renseigner dans l’environnement le chemin du fichier signé, le chemin du dossier Build Tools et l’empreinte publique SHA-256 du certificat de signature d’application. Indiquer aussi le code du nouveau build et le plus grand code déjà utilisé sur les canaux concernés. Utiliser zéro uniquement lors de la première diffusion. Les [règles Android de versionnement](https://developer.android.com/studio/publish/versioning) s’appliquent indépendamment du MSI.

```powershell
dotnet run -c Release --project tools/InfiniteGPU.AndroidRelease -- prepare `
  --root output/android-staging --apk $env:INFINITEGPU_SIGNED_APK `
  --build-tools $env:ANDROID_BUILD_TOOLS --certificate-sha256 $env:ANDROID_APP_CERT_SHA256 `
  --version 2.0.0.0 --version-name 2.0.0 --version-code $env:ANDROID_VERSION_CODE `
  --previous-version-code $env:ANDROID_PREVIOUS_VERSION_CODE
```

Le nom Android doit être celui de l’APK. La version publique a quatre composantes. La dernière peut être omise dans le nom Android si elle vaut zéro. L’outil vérifie le paquet `com.scalerize.infinitegpu`, les versions, les indicateurs de débogage et de test, la [signature APK](https://developer.android.com/tools/apksigner) et le certificat. Il calcule la taille et l’empreinte des octets vérifiés.

Le dossier `output/android-staging/releases/stable/` reçoit `InfiniteGPU.Android-2.0.0.0.apk` et `android.json`. Les APK déjà présents et `release.json` restent intacts. Le manifeste Android précédent est copié dans `output/android-staging/rollback/`. En cas d’interruption entre l’ajout de l’APK et le remplacement atomique du manifeste, l’ancien manifeste reste actif. Examiner l’APK isolé avant toute nouvelle préparation. Ne jamais synchroniser le dossier entier avec suppression des autres fichiers.

## Contrôle du proxy public après autorisation

Après transfert séparé du seul APK, contrôler son URL publique depuis l’origine HTTPS de la landing, sans jeton, chemin ni paramètres. La commande exige un statut 200, le type MIME `application/vnd.android.package-archive`, le nombre exact d’octets et la même empreinte. Les redirections sont refusées.

```powershell
dotnet run -c Release --project tools/InfiniteGPU.AndroidRelease -- verify-apk `
  --root output/android-staging --version 2.0.0.0 --origin $env:INFINITEGPU_PUBLIC_ORIGIN
```

Uniquement après ce succès et avec l’autorisation requise, rendre courant le manifeste `android.json` de type `application/json` et rafraîchir le cache du manifeste et des pages. Vérifier les deux fichiers à travers le proxy.

```powershell
dotnet run -c Release --project tools/InfiniteGPU.AndroidRelease -- verify-release `
  --root output/android-staging --version 2.0.0.0 --origin $env:INFINITEGPU_PUBLIC_ORIGIN
```

Un code de sortie non nul interrompt la procédure. En cas de retour arrière autorisé, rétablir les octets du manifeste précédent depuis `rollback/`, rafraîchir les caches et vérifier à nouveau avec une copie locale du canal précédent. Tester les téléchargements Android et Windows sur les trois pages. Le contrôle automatisé ne remplace ni l’installation sur téléphone ni la vérification d’une mise à jour depuis Google Play.

## Tests hors ligne

```powershell
dotnet run -c Release --project tests/InfiniteGPU.AndroidReleaseTests
dotnet run -c Release --project tests/InfiniteGPU.AndroidReleaseTests -- `
  --sdk $env:ANDROID_BUILD_TOOLS $env:ANDROID_PLATFORM_JAR
```

La première commande simule les réponses HTTP. La seconde ajoute un test réel des outils Android avec une application vide, une clé éphémère créée par `keytool` dans le dossier temporaire du système et des cas de refus. Elle nécessite le fichier `android.jar` d’une plateforme SDK. Aucun compte de distribution n’est utilisé.

### Contrôler les téléchargements de la landing

Avec les dépendances du frontend et Chromium ou Edge installés, exécuter depuis la racine du dépôt les commandes suivantes.

```powershell
./update-version.ps1 -Check
npm --prefix frontend run build:landing
dotnet run -c Release --project tests/InfiniteGPU.AndroidReleaseTests -- --landing frontend
dotnet run -c Release --project tests/InfiniteGPU.AndroidReleaseTests -- `
  --sdk $env:ANDROID_BUILD_TOOLS $env:ANDROID_PLATFORM_JAR --landing frontend
```

Le test Playwright sert en boucle locale les octets de `android.json` et de l’APK préparés par le code C#. La première variante utilise un fichier simulé et une version Android indépendante du MSI. La seconde utilise l’APK vide signé dans le dossier temporaire. Sur les trois pages, le test compare les octets téléchargés, vérifie le lien Windows et vérifie que le suivi d’acquisition reste limité au MSI avec consentement. Les demandes d’acquisition sont interceptées. Les scénarios Android, iOS et Windows utilisent un navigateur de bureau avec les profils correspondants. Aucun fichier n’est envoyé au stockage public.
