# EvoManager

Gestionnaire de contenus **Windows natif** pour Assetto Corsa EVO (WPF / .NET 10). Ce projet est une application de bureau, pas un site web.

## Fonctionnalités actuelles

- Import et catalogage local d’archives ZIP.
- Recherche dans la bibliothèque et filtre par catégorie.
- Déploiement d’une archive dans un dossier choisi, en conservant sa structure interne.
- Refus des chemins d’archive sortant du dossier cible et des remplacements de fichiers existants.
- Désinstallation suivie par manifeste ; les fichiers modifiés depuis l’installation sont conservés.
- Catalogue et archives stockés dans `%LOCALAPPDATA%\\EvoManager`.

> Les formats et chemins de mods pouvant évoluer avec Assetto Corsa EVO, choisissez un dossier cible adapté au contenu importé et vérifiez sa compatibilité avant déploiement. La détection automatique du jeu et les formats d’archives autres que ZIP ne sont pas encore pris en charge.

## Développement

Prérequis : Windows et SDK .NET 10.

```powershell
dotnet build EvoManager.csproj
dotnet run --project EvoManager.csproj
```
