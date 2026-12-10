# EvoManager

Gestionnaire de contenus **Windows natif** pour Assetto Corsa EVO (WPF / .NET 10). Ce projet est une application de bureau.

## Fonctionnalités actuelles

- Dépôt de fichiers `.zip` ou `.kspkg` par glisser-déposer sur la fenêtre.
- Extraction des packages `.kspkg` trouvés dans un ZIP et installation automatique dans `%USERPROFILE%\\Saved Games\\ACE\\mods`.
- Refus des chemins ZIP dangereux et des remplacements de packages existants ; l’installation est mise en attente si le jeu est ouvert.
- Bibliothèque locale avec recherche, catégories, import manuel, installation et désinstallation suivie par empreintes.
- Pages « Voitures » et « Circuits » sous forme de cartes, avec recherche, filtres et sélection de session.
- Catalogue de base embarqué de 79 voitures et 20 circuits, issu de la liste publique EVO 0.10 ; les voitures `.kspkg` installées localement sont ajoutées à la page Voitures.
- Détection automatique du dossier Steam et mémorisation du chemin manuel en solution de repli.
- Catalogue et archives gérés localement dans `%LOCALAPPDATA%\\EvoManager`.

> Le bouton « Lancer EVO » démarre le jeu via Steam, mais EVO s’ouvre actuellement sur son menu : le choix voiture/circuit n’est pas encore transmis à une session. Le jeu n’expose pas de paramètre de lancement confirmé pour cela. Le chargeur communautaire trouvé est construit pour EVO 0.9.1, alors que le jeu installé est en 0.10 ; je ne l’installe donc pas dans ce dossier incompatible.

## Développement

Prérequis : Windows et SDK .NET 10.

```powershell
dotnet build EvoManager.csproj
dotnet run --project EvoManager.csproj
```
