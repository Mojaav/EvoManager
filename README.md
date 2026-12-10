# EvoManager

Gestionnaire de contenus **Windows natif et 100 % autonome** pour Assetto Corsa EVO (WPF / .NET 10). L’application fonctionne seule sur le bureau, sans aucune application auxiliaire externe.

## Fonctionnalités actuelles

- Dépôt de fichiers `.zip`, `.rar`, `.7z` ou `.kspkg` par glisser-déposer sur la fenêtre.
- Extraction des packages `.kspkg` trouvés dans une archive et installation automatique dans `%USERPROFILE%\Saved Games\ACE\mods`.
- Refus des chemins d’archive dangereux et des remplacements de packages existants ; l’installation est mise en attente si le jeu est ouvert.
- Bibliothèque locale avec recherche, catégories, import manuel, installation et désinstallation suivie par empreintes.
- Pages « Voitures » et « Circuits » sous forme de cartes, avec recherche, filtres et sélection de session.
- **Catalogue 100 % local** : catalogue embarqué de 79 voitures et 20 circuits (`Assets\game-catalog.json`, issu d’EVO 0.10 avec identifiants `gameId` / `gameFolder` natifs) enrichi automatiquement par l’analyse des packages `.kspkg` présents dans `%USERPROFILE%\Saved Games\ACE\mods`.
- **Lancement natif de session (Practice)** : choisis une voiture (d’usine ou mod `.kspkg`) et un circuit, puis « Lancer la session » réécrit localement les fichiers protobuf de session du joueur dans `%USERPROFILE%\Saved Games\ACE` (`GameModes\GameModeType_PRACTICE.gamemodesave`, `GameModes\gamemode.lastgamemode`, `last_season.seasondefinition`) après création systématique de sauvegardes `.evomanager-bak` et vérification par relecture, puis lance directement `AssettoCorsaEVO.exe -no_intro` (avec repli `steam://run/3058630`).
- **Convertisseur AC1 → EVO** : sélectionne un dossier de voiture Assetto Corsa 1 ou une archive ZIP/RAR/7z, vérifie sa fiche, choisis un identifiant `ks_…` et lance la conversion. Le package `.kspkg` est contrôlé (`check-car`) puis copié dans le dossier des mods.
- Détection automatique du dossier Steam et mémorisation du chemin manuel en solution de repli.
- Catalogue et archives gérés localement dans `%LOCALAPPDATA%\EvoManager`.

> **Convertisseur AC1 (phase 1 & phase 2)** : en phase 1, la conversion invoque localement le binaire embarqué `Tools\aceconv.exe` (GPLv3) et génère une seule fois son modèle donneur depuis ton propre `content.kspkg` (~125 Mo, avec adaptation automatique de trois références pneumatiques pour EVO 0.10). Les modèles `.kn5` protégés par leur auteur (marqueur CSP) sont refusés : demande une version non protégée. La **phase 2** prévoit le portage natif C# du pipeline de conversion afin de supprimer également `aceconv.exe`. Crédits et licence GPLv3 : `Tools\aceconv-CREDITS.md`.

## Développement

Prérequis : Windows et SDK .NET 10.

```powershell
dotnet build EvoManager.csproj
dotnet run --project EvoManager.csproj
```
