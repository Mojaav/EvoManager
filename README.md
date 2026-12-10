# EvoManager

Gestionnaire de contenus **Windows natif** pour Assetto Corsa EVO (WPF / .NET 10). Ce projet est une application de bureau, pas un site web.

## Fonctionnalités actuelles

- Import et catalogage local d’archives ZIP.
- Recherche dans la bibliothèque et filtre par catégorie.
- Détection automatique du dossier de jeu dans les bibliothèques Steam et le registre Windows, avec mémorisation du chemin choisi.
- Sélection manuelle conservée comme solution de repli.
- Déploiement d’une archive dans le dossier du jeu ou un dossier choisi, en conservant sa structure interne.
- Refus des chemins d’archive sortant du dossier cible et des remplacements de fichiers existants.
- Désinstallation suivie par manifeste ; les fichiers modifiés depuis l’installation sont conservés.
- Catalogue et archives stockés dans `%LOCALAPPDATA%\\EvoManager`.

> La détection recherche l’installation Steam d’Assetto Corsa EVO (AppID 3058630), puis le registre Windows. Si le jeu n’est pas trouvé, sélectionnez son dossier une fois : ce chemin sera mémorisé. Vérifiez la compatibilité des fichiers importés avant déploiement ; les formats d’archives autres que ZIP ne sont pas encore pris en charge.

## Développement

Prérequis : Windows et SDK .NET 10.

```powershell
dotnet build EvoManager.csproj
dotnet run --project EvoManager.csproj
```
