# EvoManager

Gestionnaire de contenus **Windows natif** pour Assetto Corsa EVO (WPF / .NET 10). Ce projet est une application de bureau.

## Fonctionnalités actuelles

- Dépôt de fichiers `.zip`, `.rar`, `.7z` ou `.kspkg` par glisser-déposer sur la fenêtre.
- Extraction des packages `.kspkg` trouvés dans une archive et installation automatique dans `%USERPROFILE%\\Saved Games\\ACE\\mods`.
- Refus des chemins d’archive dangereux et des remplacements de packages existants ; l’installation est mise en attente si le jeu est ouvert.
- Bibliothèque locale avec recherche, catégories, import manuel, installation et désinstallation suivie par empreintes.
- Pages « Voitures » et « Circuits » sous forme de cartes, avec recherche, filtres et sélection de session.
- Catalogue de base embarqué de 79 voitures et 20 circuits, issu de la liste publique EVO 0.10 ; les voitures `.kspkg` installées localement sont ajoutées à la page Voitures.
- Catalogue et vignettes enrichis automatiquement depuis EvoForge quand il est ouvert.
- **Lancement direct** : choisis une voiture et un circuit, puis « Lancer EVO » prépare la session via le backend local d’EvoForge et démarre EVO directement dans la voiture sur le circuit, voiture moddée comprise.
- **Convertisseur AC1 → EVO** : sélectionne un dossier de voiture Assetto Corsa 1 ou une archive ZIP/RAR/7z, vérifie sa fiche, choisis un identifiant `ks_…` et lance la conversion. Le package `.kspkg` est contrôlé (`check-car`) puis copié dans le dossier des mods. La conversion tourne entièrement en local avec `aceconv` (ACECM, GPLv3) et un modèle donneur généré depuis ton propre `content.kspkg`.
- Détection automatique du dossier Steam et mémorisation du chemin manuel en solution de repli.
- Catalogue et archives gérés localement dans `%LOCALAPPDATA%\\EvoManager`.

> Le lancement direct nécessite **EvoForge** (testé avec la version 1.1.64) en cours d’exécution. Si EvoForge n’est pas démarré, EvoManager tente de l’ouvrir via `evoforge://open`. En cas d’échec, un repli propose le lancement Steam classique, qui ouvre le menu du jeu. La voiture est transmise à la session ; le circuit et le tracé par défaut sont écrits dans la session EVO, et EvoForge pilote l’enchaînement des écrans du jeu.

> Le convertisseur AC1 n’utilise pas le service de conversion payant d’EvoForge : il invoque localement `Tools\aceconv.exe`. Au premier lancement, EvoManager construit un modèle donneur à partir de ton `content.kspkg` (environ 125 Mo, une seule fois) et applique au binaire une copie de travail qui pointe trois pneumatiques donneur vers leurs équivalents EVO 0.10. Les modèles `.kn5` protégés par leur auteur (marqueur CSP) sont refusés : demande une version non protégée. Crédits, licence GPLv3 et détail de la modification : `Tools\aceconv-CREDITS.md`.

## Développement

Prérequis : Windows et SDK .NET 10.

```powershell
dotnet build EvoManager.csproj
dotnet run --project EvoManager.csproj
```
