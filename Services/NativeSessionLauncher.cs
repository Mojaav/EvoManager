using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using EvoManager.Models;

namespace EvoManager.Services;

public enum NativeLaunchStatus
{
    Success,
    GameRunning,
    Failed
}

public sealed record NativeLaunchResult(
    NativeLaunchStatus Status,
    string Message,
    IReadOnlyList<string> WrittenFiles,
    IReadOnlyList<string> Details);

/// <summary>
/// Prepares Assetto Corsa EVO's local PRACTICE session files directly in
/// <c>%USERPROFILE%\Saved Games\ACE</c> using the player's own files as protobuf
/// templates, backs up every modified file to <c>.evomanager-bak</c>, verifies
/// the rewritten files by re-parsing them, and launches the game without any
/// external helper application.
/// </summary>
public sealed class NativeSessionLauncher
{
    public const string SteamAppId = "3058630";
    public const string BackupExtension = ".evomanager-bak";
    private const int PracticeGameModeType = 10; // GameModeType_PRACTICE
    private const int PracticeDurationSeconds = 600; // 10 minutes
    private const int PracticeHour = 14;
    private const int PracticeMinute = 0;
    private const int ClearWeatherIndex = 0;
    private const int KspkgTableBytes = 64 * 1024 * 1024;
    private const int KspkgBucketBytes = 256;

    private static readonly byte[] KspkgXorKey = [0xc1, 0x35, 0x11, 0x7d, 0xa9, 0x21, 0x97, 0x9f];
    private static readonly Regex CarPathRegex = new(@"^content\\cars\\([^\\]+)\\", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TrackPathRegex = new(@"^content\\tracks\\([^\\]+)(?:\\|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record TrackDescriptor(
        string Folder,
        string GameName,
        string NationIso3,
        string Continent,
        string DefaultLayout,
        string SceneFile);

    private sealed record CarPackageFiles(
        string CarId,
        string CarDataPath,
        string ActorPath,
        string MechPresetPath,
        string VisualPresetPath,
        string? PaintPath);

    // Official track names, ISO-3166 alpha-3 codes, continents, default Time Attack layouts,
    // and root scene descriptors verified from EVO 0.10 content.kspkg.
    private static readonly Dictionary<string, TrackDescriptor> KnownTracks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mount_panorama"] = new("mount_panorama", "Mount Panorama", "AUS", "Oceania", "GP", "mount_panorama.scene"),
        ["brands_hatch"] = new("brands_hatch", "Brands Hatch", "GBR", "Europe", "GP", "brands_hatch.scene"),
        ["cota"] = new("cota", "Circuit Of The Americas", "USA", "North America", "GP", "cota.scene"),
        ["donington"] = new("donington", "Donington Park", "GBR", "Europe", "GP", "donington.scene"),
        ["fuji"] = new("fuji", "Fuji Speedway", "JPN", "Asia", "GP", "fuji.scene"),
        ["imola"] = new("imola", "Imola", "ITA", "Europe", "GP", "imola.scene"),
        ["kyalami"] = new("kyalami", "Kyalami", "ZAF", "Africa", "GP", "kyalami.scene"),
        ["laguna_seca"] = new("laguna_seca", "Laguna Seca", "USA", "North America", "GP", "laguna_seca.scene"),
        ["monza"] = new("monza", "Monza", "ITA", "Europe", "GP", "monza.scene"),
        ["nurburgring"] = new("nurburgring", "Nurburgring", "DEU", "Europe", "Gp Strecke", "nurburgring.scene"),
        ["oulton_park"] = new("oulton_park", "Oulton Park", "GBR", "Europe", "International", "oulton_park.scene"),
        ["paul_ricard"] = new("paul_ricard", "Paul Ricard", "FRA", "Europe", "Layout 1C-V2", "paul_ricard.scene"),
        ["redbull_ring"] = new("redbull_ring", "Red Bull Ring", "AUT", "Europe", "GP", "redbull_ring.scene"),
        ["road_atlanta"] = new("road_atlanta", "Road Atlanta", "USA", "North America", "GP", "road_atlanta.scene"),
        ["sebring"] = new("sebring", "Sebring International Raceway", "USA", "North America", "GP", "sebring.scene"),
        ["spa"] = new("spa", "Circuit de Spa Francorchamps", "BEL", "Europe", "GP", "spa_francorchamps.scene"),
        ["suzuka"] = new("suzuka", "Suzuka", "JPN", "Asia", "GP", "suzuka.scene"),
        ["watkins_glen"] = new("watkins_glen", "Watkins Glen International", "USA", "North America", "GP", "watkins_glen.scene"),
        ["eifel"] = new("eifel", "Eifel", "DEU", "Europe", "Freeroam", "eifel.scene")
    };

    public static string GetSavedGamesAceDirectory()
    {
        var modsDirectory = GamePathDetector.GetModsDirectory();
        return Path.GetDirectoryName(modsDirectory)
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games", "ACE");
    }

    public static bool IsGameRunning()
    {
        var processes = Process.GetProcessesByName("AssettoCorsaEVO");
        try { return processes.Length > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public static string ResolveCarGameId(CarCatalogEntry car)
    {
        if (!string.IsNullOrWhiteSpace(car.GameId)) return car.GameId.Trim();
        var id = car.Id.Trim();
        if (id.EndsWith(".kspkg", StringComparison.OrdinalIgnoreCase))
            id = Path.GetFileNameWithoutExtension(id);
        return id;
    }

    /// <summary>
    /// Rewrites the three PRACTICE session files from the player's existing templates,
    /// creates <c>.evomanager-bak</c> backups first, and verifies all three files by re-parsing them.
    /// </summary>
    public NativeLaunchResult PrepareSession(
        CarCatalogEntry car,
        TrackCatalogEntry track,
        string? gameDirectory = null,
        string? savedGamesAceDirectory = null)
    {
        var details = new List<string>();
        var written = new List<string>();

        try
        {
            var aceDir = string.IsNullOrWhiteSpace(savedGamesAceDirectory)
                ? GetSavedGamesAceDirectory()
                : Path.GetFullPath(savedGamesAceDirectory);

            var practiceSavePath = Path.Combine(aceDir, "GameModes", "GameModeType_PRACTICE.gamemodesave");
            var lastGameModePath = Path.Combine(aceDir, "GameModes", "gamemode.lastgamemode");
            var lastSeasonPath = Path.Combine(aceDir, "last_season.seasondefinition");

            foreach (var required in new[] { practiceSavePath, lastGameModePath, lastSeasonPath })
            {
                if (!File.Exists(required))
                {
                    return new NativeLaunchResult(
                        NativeLaunchStatus.Failed,
                        $"Fichier gabarit introuvable : {required}. Lance une première session manuelle dans Assetto Corsa EVO pour initialiser ton profil.",
                        written,
                        details);
                }
            }

            var resolvedGameDir = ResolveGameDirectory(gameDirectory);
            var carId = ResolveCarGameId(car);
            if (string.IsNullOrWhiteSpace(carId))
                return new NativeLaunchResult(NativeLaunchStatus.Failed, $"Identifiant de voiture invalide pour « {car.Name} ».", written, details);

            var carFiles = ResolveCarPackageFiles(carId, aceDir, resolvedGameDir);
            var (trackInfo, layoutName, eventName) = ResolveTrackTarget(track);

            details.Add($"Voiture cible : {carFiles.CarId} ({Path.GetFileName(carFiles.MechPresetPath)})");
            details.Add($"Circuit cible : {trackInfo.GameName} · {layoutName} ({eventName}) · {trackInfo.NationIso3}/{trackInfo.Continent}");

            // 1. GameModes\GameModeType_PRACTICE.gamemodesave
            var practiceBytes = RewritePracticeSave(File.ReadAllBytes(practiceSavePath), trackInfo, layoutName, eventName);
            BackupAndWrite(practiceSavePath, practiceBytes);
            VerifyFile(practiceSavePath, [
                "Practice",
                trackInfo.GameName,
                layoutName,
                eventName,
                trackInfo.Continent,
                trackInfo.NationIso3
            ]);
            written.Add(practiceSavePath);
            details.Add($"✓ {Path.GetFileName(practiceSavePath)} réécrit et vérifié ({practiceBytes.Length} octets)");

            // 2. GameModes\gamemode.lastgamemode
            var lastModeBytes = RewriteLastGameMode(File.ReadAllBytes(lastGameModePath));
            BackupAndWrite(lastGameModePath, lastModeBytes);
            VerifyParseOnly(lastGameModePath, expectedFirstFieldNumber: 1, expectedFirstVarint: PracticeGameModeType);
            written.Add(lastGameModePath);
            details.Add($"✓ {Path.GetFileName(lastGameModePath)} réécrit et vérifié ({lastModeBytes.Length} octets)");

            // 3. last_season.seasondefinition
            var seasonBytes = RewriteSeasonDefinition(
                File.ReadAllBytes(lastSeasonPath),
                aceDir,
                carFiles,
                trackInfo,
                layoutName,
                eventName);
            BackupAndWrite(lastSeasonPath, seasonBytes);
            VerifyFile(lastSeasonPath, [
                "Practice",
                carFiles.CarId,
                carFiles.ActorPath,
                carFiles.MechPresetPath,
                carFiles.VisualPresetPath,
                trackInfo.GameName,
                $"content\\tracks\\{trackInfo.Folder}",
                eventName,
                layoutName
            ]);
            written.Add(lastSeasonPath);
            details.Add($"✓ {Path.GetFileName(lastSeasonPath)} réécrit et vérifié ({seasonBytes.Length} octets)");

            return new NativeLaunchResult(
                NativeLaunchStatus.Success,
                $"Session Practice préparée : {car.Name} ({carFiles.CarId}) sur {trackInfo.GameName} ({layoutName}).",
                written,
                details);
        }
        catch (Exception ex)
        {
            details.Add("! " + ex.Message);
            return new NativeLaunchResult(
                NativeLaunchStatus.Failed,
                $"Échec de la préparation native de la session : {ex.Message}",
                written,
                details);
        }
    }

    /// <summary>
    /// Guards against an already running game instance, prepares the three PRACTICE session files,
    /// and starts <c>AssettoCorsaEVO.exe -no_intro</c> directly (or falls back to <c>steam://run/3058630</c>).
    /// </summary>
    public NativeLaunchResult LaunchSession(
        CarCatalogEntry car,
        TrackCatalogEntry track,
        string? gameDirectory = null)
    {
        if (IsGameRunning())
        {
            return new NativeLaunchResult(
                NativeLaunchStatus.GameRunning,
                "Assetto Corsa EVO est déjà ouvert. Ferme-le avant de lancer une nouvelle session depuis EvoManager.",
                [],
                []);
        }

        var prepared = PrepareSession(car, track, gameDirectory);
        if (prepared.Status != NativeLaunchStatus.Success)
            return prepared;

        var details = new List<string>(prepared.Details);
        var resolvedGameDir = ResolveGameDirectory(gameDirectory);
        var exePath = !string.IsNullOrWhiteSpace(resolvedGameDir)
            ? Path.Combine(resolvedGameDir, "AssettoCorsaEVO.exe")
            : null;

        try
        {
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "-no_intro",
                    WorkingDirectory = Path.GetDirectoryName(exePath)!,
                    UseShellExecute = false
                };
                // Required so SteamAPI_Init binds directly to the running Steam client for EVO
                // without triggering a restart popup that would drop -no_intro.
                startInfo.Environment["SteamAppId"] = SteamAppId;
                startInfo.Environment["SteamGameId"] = SteamAppId;

                using var process = Process.Start(startInfo);
                details.Add($"✓ Exécutable lancé : {exePath} -no_intro");
                return new NativeLaunchResult(
                    NativeLaunchStatus.Success,
                    $"Session Practice préparée ({car.Name} · {track.Name}). Assetto Corsa EVO démarre en mode natif (-no_intro).",
                    prepared.WrittenFiles,
                    details);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = $"steam://run/{SteamAppId}",
                UseShellExecute = true
            });
            details.Add($"✓ Repli Steam lancé : steam://run/{SteamAppId}");
            return new NativeLaunchResult(
                NativeLaunchStatus.Success,
                $"Session Practice préparée ({car.Name} · {track.Name}). Démarrage demandé via Steam.",
                prepared.WrittenFiles,
                details);
        }
        catch (Exception ex)
        {
            details.Add("! " + ex.Message);
            return new NativeLaunchResult(
                NativeLaunchStatus.Failed,
                $"La session a été préparée, mais le lancement d’Assetto Corsa EVO a échoué : {ex.Message}",
                prepared.WrittenFiles,
                details);
        }
    }

    private static byte[] RewritePracticeSave(
        byte[] templateBytes,
        TrackDescriptor track,
        string layoutName,
        string eventName)
    {
        var root = ProtobufWire.Parse(templateBytes);

        // Ensure top-level mode type = 10 (PRACTICE)
        SetOrAddVarint(root, 2, PracticeGameModeType);

        var sessionMsg = root.FirstOrDefault(field => field.Number == 3 && field.Children is not null);
        if (sessionMsg?.Children is not null)
        {
            var children = sessionMsg.Children;
            // PRACTICE 10 min (600 s), 14:00, weather 0, 0 opponents (matching BuildSheet)
            SetOrAddVarint(children, 2, PracticeDurationSeconds);
            SetOrAddVarint(children, 6, ClearWeatherIndex);
            SetOrAddVarint(children, 7, 0);

            var timeMsg = children.FirstOrDefault(field => field.Number == 4 && field.Children is not null);
            if (timeMsg?.Children is not null)
            {
                var now = DateTime.Now;
                SetOrAddVarint(timeMsg.Children, 1, (ulong)now.Year);
                SetOrAddVarint(timeMsg.Children, 2, (ulong)now.Month);
                SetOrAddVarint(timeMsg.Children, 3, (ulong)now.Day);
                SetOrAddVarint(timeMsg.Children, 4, PracticeHour);
                SetOrAddVarint(timeMsg.Children, 5, PracticeMinute);
            }

            // Deduce old track strings directly from sub-message 3.5 in the player's template
            var trackMsg = children.FirstOrDefault(field => field.Number == 5 && field.Children is not null);
            if (trackMsg?.Children is not null)
            {
                var oldNation = FindText(trackMsg.Children, 1);
                var oldName = FindText(trackMsg.Children, 2);
                var oldLayout = FindText(trackMsg.Children, 3);
                var oldEvent = FindText(trackMsg.Children, 6);
                var oldContinent = FindText(trackMsg.Children, 8);

                // Replace each sub-field by field number if present, and also run ReplaceText with deduced map
                var map = BuildReplacementMap(
                    (oldNation, track.NationIso3),
                    (oldName, track.GameName),
                    (oldLayout, layoutName),
                    (oldEvent, eventName),
                    (oldContinent, track.Continent));

                SetTextIfPresent(trackMsg.Children, 1, track.NationIso3);
                SetTextIfPresent(trackMsg.Children, 2, track.GameName);
                SetTextIfPresent(trackMsg.Children, 3, layoutName);
                SetTextIfPresent(trackMsg.Children, 6, eventName);
                SetTextIfPresent(trackMsg.Children, 8, track.Continent);

                ProtobufWire.ReplaceText(root, current =>
                    string.Equals(current, "Free Roam", StringComparison.OrdinalIgnoreCase) ? "Practice" :
                    map.TryGetValue(current, out var replacement) ? replacement : current);
            }
        }

        SetTextIfPresent(sessionMsg?.Children, 1, "Practice");
        return ProtobufWire.Serialize(root);
    }

    private static byte[] RewriteLastGameMode(byte[] templateBytes)
    {
        var root = ProtobufWire.Parse(templateBytes);
        // Field 1 = GameModeType_PRACTICE (10), Field 2 = Weather (0 = Clear)
        SetOrAddVarint(root, 1, PracticeGameModeType);
        SetOrAddVarint(root, 2, ClearWeatherIndex);
        ProtobufWire.ReplaceText(root, static current => current);
        return ProtobufWire.Serialize(root);
    }

    private static byte[] RewriteSeasonDefinition(
        byte[] templateBytes,
        string aceDir,
        CarPackageFiles carFiles,
        TrackDescriptor track,
        string layoutName,
        string eventName)
    {
        var root = ProtobufWire.Parse(templateBytes);

        // Deduce old car id and old track folder/strings by scanning the template's own text fields.
        string? oldCarId = null;
        string? oldTrackFolder = null;
        foreach (var text in ProtobufWire.EnumerateText(root))
        {
            if (oldCarId is null)
            {
                var carMatch = CarPathRegex.Match(text);
                if (carMatch.Success) oldCarId = carMatch.Groups[1].Value;
            }
            if (oldTrackFolder is null)
            {
                var trackMatch = TrackPathRegex.Match(text);
                if (trackMatch.Success) oldTrackFolder = trackMatch.Groups[1].Value;
            }
        }

        // Ensure top-level season flags represent SinglePlayer Practice rather than MultiPlayer FreeRoam.
        SetTextIfPresent(root, 2, "Practice");
        root.RemoveAll(field => field.Number is 667 or 670); // 667=MultiPlayer, 670=cycle
        SetOrAddVarint(root, 669, 1); // no_leaderboard = true
        SetOrAddVarint(root, 671, PracticeGameModeType); // GameModeType_PRACTICE = 10

        // Deduce old track metadata from 10.2.4.2.21 in the template
        var eventEntry = ProtobufWire.Find(root, 10, 2);
        SetTextIfPresent(eventEntry?.Children, 2, "Practice");

        var sessionEntry = ProtobufWire.Find(root, 10, 2, 4, 2);
        SetTextIfPresent(sessionEntry?.Children, 2, "Practice");

        var specialization = ProtobufWire.Find(root, 10, 2, 4, 2, 25);
        SetTextIfPresent(specialization?.Children, 1, "type.googleapis.com/TimeAttack.Specialization");

        var weatherTime = ProtobufWire.Find(root, 10, 2, 4, 2, 40, 1);
        if (weatherTime?.Children is not null)
        {
            var now = DateTime.Now;
            SetOrAddVarint(weatherTime.Children, 1, (ulong)now.Year);
            SetOrAddVarint(weatherTime.Children, 2, (ulong)now.Month);
            SetOrAddVarint(weatherTime.Children, 3, (ulong)now.Day);
            SetOrAddVarint(weatherTime.Children, 4, PracticeHour);
        }

        string? oldTrackName = null;
        string? oldNation = null;
        string? oldContinent = null;
        string? oldEvent = null;
        string? oldLayout = null;
        string? oldScenePath = null;
        string? oldTrackDataPath = null;

        var sceneMsg = ProtobufWire.Find(root, 10, 2, 4, 2, 21);
        if (sceneMsg?.Children is not null)
        {
            oldEvent = FindText(sceneMsg.Children, 5);
            oldLayout = FindText(sceneMsg.Children, 11);

            var trackContentData = sceneMsg.Children.FirstOrDefault(field => field.Number == 1 && field.Children is not null);
            if (trackContentData?.Children is not null)
            {
                oldTrackName = FindText(trackContentData.Children, 1);
                if (oldTrackFolder is null)
                {
                    var folderText = FindText(trackContentData.Children, 3);
                    if (!string.IsNullOrWhiteSpace(folderText))
                    {
                        var match = TrackPathRegex.Match(folderText);
                        if (match.Success) oldTrackFolder = match.Groups[1].Value;
                    }
                }
                oldScenePath = FindText(trackContentData.Children, 4);
                oldNation = FindText(trackContentData.Children, 5);
                oldTrackDataPath = FindText(trackContentData.Children, 8);
                oldContinent = FindText(trackContentData.Children, 13);

                // Remove optional 2-letter country code if track changed so it doesn't contradict NationIso3
                if (!string.Equals(oldNation, track.NationIso3, StringComparison.OrdinalIgnoreCase))
                    trackContentData.Children.RemoveAll(field => field.Number == 2 && field.IsText);

                SetTextIfPresent(trackContentData.Children, 1, track.GameName);
                SetTextIfPresent(trackContentData.Children, 3, $@"content\tracks\{track.Folder}");
                SetTextIfPresent(trackContentData.Children, 4, $@"content\tracks\{track.Folder}\{track.SceneFile}");
                SetTextIfPresent(trackContentData.Children, 5, track.NationIso3);
                SetTextIfPresent(trackContentData.Children, 8, $@"content\tracks\{track.Folder}\{track.Folder}.track");
                SetTextIfPresent(trackContentData.Children, 13, track.Continent);
            }

            SetTextIfPresent(sceneMsg.Children, 5, eventName);
            SetTextIfPresent(sceneMsg.Children, 11, layoutName);

            // If the template was from another track (e.g. Eifel Freeroam with cross-track containers),
            // replace the container list with standard Time Attack containers for the target track.
            if (!string.IsNullOrWhiteSpace(oldTrackFolder) &&
                !string.Equals(oldTrackFolder, track.Folder, StringComparison.OrdinalIgnoreCase))
            {
                ReplaceTrackContainers(sceneMsg.Children, track.Folder, layoutName);
            }
        }

        // If the player's last session was MultiPlayer / FreeRoam, field 25 (Player Team & Car) is empty.
        // Populate a SinglePlayer Player Team entry using the player's own ProfileData GUID so car paths exist.
        var participantsField = root.FirstOrDefault(field => field.Number == 25);
        if (oldCarId is null || participantsField?.Children is null || participantsField.Children.Count == 0)
        {
            EnsureSinglePlayerParticipant(root, aceDir, carFiles);
            oldCarId = carFiles.CarId;
        }

        var map = BuildReplacementMap(
            (oldTrackName, track.GameName),
            (oldNation, track.NationIso3),
            (oldContinent, track.Continent),
            (oldEvent, eventName),
            (oldLayout, layoutName),
            (oldScenePath, $@"content\tracks\{track.Folder}\{track.SceneFile}"),
            (oldTrackDataPath, $@"content\tracks\{track.Folder}\{track.Folder}.track"),
            (oldTrackFolder is not null ? $@"content\tracks\{oldTrackFolder}" : null, $@"content\tracks\{track.Folder}"));

        var oldStem = StripKsPrefix(oldCarId);
        var newStem = StripKsPrefix(carFiles.CarId);
        var layoutSlug = ToLayoutSlug(layoutName);

        ProtobufWire.ReplaceText(root, current =>
        {
            if (string.IsNullOrEmpty(current)) return current;
            if (string.Equals(current, "Free Roam", StringComparison.OrdinalIgnoreCase)) return "Practice";
            if (map.TryGetValue(current, out var direct)) return direct;

            // Rewrite every car asset path (CarData.car, .actor, .mechanicalcarpreset, .visualcarpreset, skins, materials)
            if (current.StartsWith(@"content\cars\", StringComparison.OrdinalIgnoreCase))
                return RewriteCarAssetPath(current, oldCarId, oldStem, newStem, carFiles);

            // Rewrite any remaining track container paths
            if (!string.IsNullOrWhiteSpace(oldTrackFolder) &&
                current.StartsWith(@"content\tracks\", StringComparison.OrdinalIgnoreCase))
            {
                var updated = Regex.Replace(
                    current,
                    @"^content\\tracks\\[^\\]+\\",
                    $@"content\tracks\{track.Folder}\",
                    RegexOptions.IgnoreCase);
                updated = Regex.Replace(
                    updated,
                    @"\\layout_[^\\.]+\.scene$",
                    $@"\layout_{layoutSlug}.scene",
                    RegexOptions.IgnoreCase);
                return updated;
            }

            if (!string.IsNullOrWhiteSpace(oldCarId) &&
                string.Equals(current, oldCarId, StringComparison.OrdinalIgnoreCase))
            {
                return carFiles.CarId;
            }

            return current;
        });

        // If the car changed, strip optional OEM skin/rim override blocks (field 3 on sub-message 10, and sub-message 20)
        // when they reference paint/rim files specific to another car that might not exist on the target car.
        if (!string.Equals(oldCarId, carFiles.CarId, StringComparison.OrdinalIgnoreCase))
        {
            PruneForeignCarCustomizationIfNeeded(root, carFiles);
        }

        return ProtobufWire.Serialize(root);
    }

    private static string RewriteCarAssetPath(
        string current,
        string? oldCarId,
        string oldStem,
        string newStem,
        CarPackageFiles carFiles)
    {
        if (current.EndsWith(".car", StringComparison.OrdinalIgnoreCase))
            return carFiles.CarDataPath;
        if (current.EndsWith(".actor", StringComparison.OrdinalIgnoreCase))
            return carFiles.ActorPath;
        if (current.EndsWith(".mechanicalcarpreset", StringComparison.OrdinalIgnoreCase))
            return carFiles.MechPresetPath;
        if (current.EndsWith(".visualcarpreset", StringComparison.OrdinalIgnoreCase) ||
            current.EndsWith(".visualcar", StringComparison.OrdinalIgnoreCase))
            return carFiles.VisualPresetPath;
        if (current.EndsWith(".oemmultilayercolor", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(carFiles.PaintPath))
            return carFiles.PaintPath;

        var updated = Regex.Replace(
            current,
            @"^content\\cars\\[^\\]+\\",
            $@"content\cars\{carFiles.CarId}\",
            RegexOptions.IgnoreCase);

        if (!string.IsNullOrWhiteSpace(oldCarId))
            updated = updated.Replace(oldCarId, carFiles.CarId, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(oldStem) && !string.Equals(oldStem, newStem, StringComparison.OrdinalIgnoreCase))
            updated = updated.Replace(oldStem, newStem, StringComparison.OrdinalIgnoreCase);

        return updated;
    }

    private static void PruneForeignCarCustomizationIfNeeded(List<ProtoField> root, CarPackageFiles carFiles)
    {
        var carDef = ProtobufWire.Find(root, 25, 5, 3);
        if (carDef?.Children is null) return;

        // Rim customization (field 20) references car-specific .compatiblerim/.design files;
        // omitting it lets EVO apply the visual preset's default wheels cleanly (critical for mods too).
        carDef.Children.RemoveAll(field => field.Number == 20);

        if (string.IsNullOrWhiteSpace(carFiles.PaintPath))
        {
            var presetMsg = carDef.Children.FirstOrDefault(field => field.Number == 10 && field.Children is not null);
            presetMsg?.Children?.RemoveAll(field => field.Number == 3);
        }
    }

    private static void ReplaceTrackContainers(List<ProtoField> sceneChildren, string trackFolder, string layoutName)
    {
        var firstIdx = sceneChildren.FindIndex(field => field.Number == 4);
        if (firstIdx < 0) firstIdx = sceneChildren.Count;
        sceneChildren.RemoveAll(field => field.Number == 4);

        var slug = ToLayoutSlug(layoutName);
        var containers = new[]
        {
            $@"content\tracks\{trackFolder}\containers\camera_sequence_practice.scene",
            $@"content\tracks\{trackFolder}\containers\layout_{slug}.scene",
            $@"content\tracks\{trackFolder}\containers\pitlane_race.scene",
            $@"content\tracks\{trackFolder}\containers\spawnpoints_pitlane.scene",
            $@"content\tracks\{trackFolder}\containers\timelines.scene"
        };

        for (var i = 0; i < containers.Length; i++)
        {
            sceneChildren.Insert(firstIdx + i, MakeTextField(4, containers[i]));
        }
    }

    private static void EnsureSinglePlayerParticipant(List<ProtoField> root, string aceDir, CarPackageFiles carFiles)
    {
        var (driverGuid, driverName, driverNation, steamId) = ReadPlayerIdentity(aceDir);
        var entryId = $"{steamId}4f909b4b3e15d31d-dee1fb632e188fb3";

        var presetChildren = new List<ProtoField>
        {
            MakeTextField(1, carFiles.MechPresetPath),
            MakeTextField(2, carFiles.VisualPresetPath),
            MakeTextField(100, "4f909b4b-3e15-d31d-dee1-fb632e188fb3")
        };

        var carDefChildren = new List<ProtoField>
        {
            MakeTextField(1, carFiles.CarDataPath),
            MakeTextField(2, carFiles.ActorPath),
            new() { Number = 10, WireType = 2, Children = presetChildren },
            MakeTextField(51, "")
        };

        var participantChildren = new List<ProtoField>
        {
            new()
            {
                Number = 4,
                WireType = 2,
                Children =
                [
                    MakeTextField(1, driverGuid),
                    MakeTextField(2, "Player Team")
                ]
            },
            new()
            {
                Number = 5,
                WireType = 2,
                Children =
                [
                    MakeTextField(1, driverGuid),
                    MakeTextField(2, entryId),
                    new() { Number = 3, WireType = 2, Children = carDefChildren }
                ]
            },
            new()
            {
                Number = 6,
                WireType = 2,
                Children =
                [
                    MakeTextField(1, driverGuid),
                    MakeTextField(2, driverName),
                    MakeTextField(4, driverName),
                    MakeTextField(5, driverName),
                    MakeTextField(8, driverNation)
                ]
            }
        };

        var existingIdx = root.FindIndex(field => field.Number == 25);
        var participantField = new ProtoField { Number = 25, WireType = 2, Children = participantChildren };
        if (existingIdx >= 0) root[existingIdx] = participantField;
        else root.Add(participantField);

        // Replace multi-player roster in field 101 with single-player driver mapping
        var singleRoster = new ProtoField
        {
            Number = 101,
            WireType = 2,
            Children =
            [
                MakeVarintField(1, 0),
                new()
                {
                    Number = 2,
                    WireType = 2,
                    Children =
                    [
                        new()
                        {
                            Number = 1,
                            WireType = 2,
                            Children =
                            [
                                MakeTextField(1, entryId),
                                MakeVarintField(3, ulong.MaxValue)
                            ]
                        },
                        new()
                        {
                            Number = 3,
                            WireType = 2,
                            Children =
                            [
                                MakeVarintField(1, 0),
                                new()
                                {
                                    Number = 2,
                                    WireType = 2,
                                    Children =
                                    [
                                        new()
                                        {
                                            Number = 1,
                                            WireType = 2,
                                            Children =
                                            [
                                                MakeTextField(1, entryId),
                                                MakeTextField(2, driverGuid)
                                            ]
                                        }
                                    ]
                                }
                            ]
                        }
                    ]
                }
            ]
        };

        var rosterIdx = root.FindIndex(field => field.Number == 101);
        if (rosterIdx >= 0) root[rosterIdx] = singleRoster;
        else root.Add(singleRoster);
    }

    private static (string DriverGuid, string DriverName, string DriverNation, string SteamId) ReadPlayerIdentity(string aceDir)
    {
        var driverGuid = "4deecc9b-e525-860f-73fc-2050586618b2";
        var driverName = "Player";
        var driverNation = "FRA";
        var steamId = "76561199000000000";

        try
        {
            var accountFile = Path.Combine(aceDir, "account.printabledriveraccount");
            if (File.Exists(accountFile))
            {
                var accountFields = ProtobufWire.Parse(File.ReadAllBytes(accountFile));
                var foundSteam = FindText(accountFields, 1);
                if (!string.IsNullOrWhiteSpace(foundSteam)) steamId = foundSteam;
            }

            var profileRoot = Path.Combine(aceDir, "ProfileData");
            if (Directory.Exists(profileRoot))
            {
                var dir = Directory.EnumerateDirectories(profileRoot).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    driverGuid = Path.GetFileName(dir);
                    var profilePath = Path.Combine(dir, "profile.printabledriverprofile");
                    if (File.Exists(profilePath))
                    {
                        var profileFields = ProtobufWire.Parse(File.ReadAllBytes(profilePath));
                        var name = FindText(profileFields, 2);
                        var nation = FindText(profileFields, 6);
                        if (!string.IsNullOrWhiteSpace(name)) driverName = name;
                        if (!string.IsNullOrWhiteSpace(nation)) driverNation = nation;
                    }
                }
            }
        }
        catch (Exception)
        {
            // Keep safe defaults if optional profile files cannot be parsed.
        }

        return (driverGuid, driverName, driverNation, steamId);
    }

    private static CarPackageFiles ResolveCarPackageFiles(string carId, string aceDir, string? gameDirectory)
    {
        var prefix = $@"content\cars\{carId}\";
        var packageEntries = new List<string>();

        // 1. Check installed mod package first (%USERPROFILE%\Saved Games\ACE\mods\<carId>.kspkg)
        var modPkg = Path.Combine(aceDir, "mods", carId + ".kspkg");
        if (File.Exists(modPkg))
            packageEntries.AddRange(TryListKspkgEntriesWithPrefix(modPkg, prefix));

        // 2. Otherwise check stock content.kspkg in the game installation directory
        if (packageEntries.Count == 0 && !string.IsNullOrWhiteSpace(gameDirectory))
        {
            var contentPkg = Path.Combine(gameDirectory, "content.kspkg");
            if (File.Exists(contentPkg))
                packageEntries.AddRange(TryListKspkgEntriesWithPrefix(contentPkg, prefix));
        }

        var stem = StripKsPrefix(carId);
        var carData = packageEntries.FirstOrDefault(path => path.EndsWith(@"\cardata.car", StringComparison.OrdinalIgnoreCase))
            ?? $@"content\cars\{carId}\data\CarData.car";
        var actor = packageEntries.FirstOrDefault(path => path.EndsWith($@"\{carId}.actor", StringComparison.OrdinalIgnoreCase))
            ?? packageEntries.FirstOrDefault(path => path.EndsWith(".actor", StringComparison.OrdinalIgnoreCase))
            ?? $@"content\cars\{carId}\{carId}.actor";

        var mechPresets = packageEntries
            .Where(path => path.EndsWith(".mechanicalcarpreset", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path.EndsWith("_mech_1.mechanicalcarpreset", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var mech = mechPresets.FirstOrDefault()
            ?? $@"content\cars\{carId}\presets\preset_{stem}_mech_1.mechanicalcarpreset";

        var visualPresets = packageEntries
            .Where(path => path.EndsWith(".visualcarpreset", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path.EndsWith("_visual_1.visualcarpreset", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var visual = visualPresets.FirstOrDefault()
            ?? $@"content\cars\{carId}\presets\preset_{stem}_visual_1.visualcarpreset";

        var paint = packageEntries
            .Where(path => path.EndsWith(".oemmultilayercolor", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path.EndsWith("_paint_1.oemmultilayercolor", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        return new CarPackageFiles(carId, carData, actor, mech, visual, paint);
    }

    private static List<string> TryListKspkgEntriesWithPrefix(string packagePath, string wantedPrefix)
    {
        var matches = new List<string>();
        try
        {
            using var stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < KspkgTableBytes) return matches;

            stream.Seek(-KspkgTableBytes, SeekOrigin.End);
            var table = new byte[KspkgTableBytes];
            stream.ReadExactly(table);
            XorKspkgBuffer(table);

            for (var offset = 0; offset < table.Length; offset += KspkgBucketBytes)
            {
                var bucket = table.AsSpan(offset, KspkgBucketBytes);
                if (bucket[0] == 0) continue;
                var kind = BitConverter.ToUInt16(bucket.Slice(228, 2));
                if (kind == 1) continue; // directory entry

                var nameSlice = bucket[..228];
                var zeroIdx = nameSlice.IndexOf((byte)0);
                var length = zeroIdx < 0 ? 228 : zeroIdx;
                if (length < wantedPrefix.Length) continue;

                // Fast ASCII case-insensitive prefix filter before allocating a string
                if ((nameSlice[0] | 0x20) != 'c') continue;
                var entryPath = Encoding.UTF8.GetString(nameSlice[..length]);
                if (entryPath.StartsWith(wantedPrefix, StringComparison.OrdinalIgnoreCase))
                    matches.Add(entryPath);
            }
        }
        catch (Exception)
        {
            // Package inspection is a best-effort enrichment; fall back to standard naming on I/O errors.
        }
        return matches;
    }

    private static void XorKspkgBuffer(Span<byte> buffer)
    {
        var keyWord = BitConverter.ToUInt64(KspkgXorKey);
        var words = MemoryMarshal.Cast<byte, ulong>(buffer);
        for (var i = 0; i < words.Length; i++)
            words[i] ^= keyWord;

        for (var i = words.Length * 8; i < buffer.Length; i++)
            buffer[i] ^= KspkgXorKey[i & 7];
    }

    private static (TrackDescriptor Track, string Layout, string Event) ResolveTrackTarget(TrackCatalogEntry entry)
    {
        var folder = !string.IsNullOrWhiteSpace(entry.GameFolder)
            ? entry.GameFolder.Trim()
            : entry.Id.Trim().Replace('-', '_').ToLowerInvariant();

        if (!KnownTracks.TryGetValue(folder, out var descriptor))
        {
            var nation = GuessNationIso3(entry.Country);
            var continent = GuessContinent(entry.Country);
            var name = string.IsNullOrWhiteSpace(entry.Name) ? folder : entry.Name.Trim();
            descriptor = new TrackDescriptor(folder, name, nation, continent, "GP", $"{folder}.scene");
        }

        var layout = !string.IsNullOrWhiteSpace(entry.LayoutHint)
            ? entry.LayoutHint.Trim()
            : descriptor.DefaultLayout;

        var eventName = string.Equals(layout, "Freeroam", StringComparison.OrdinalIgnoreCase)
            ? "Freeroam"
            : $"{layout} Time Attack";

        return (descriptor, layout, eventName);
    }

    private static void BackupAndWrite(string targetPath, byte[] newContent)
    {
        var backupPath = targetPath + BackupExtension;
        File.Copy(targetPath, backupPath, overwrite: true);
        if (!File.Exists(backupPath))
            throw new IOException($"La sauvegarde préalable {backupPath} n’a pas pu être créée.");

        var tempPath = targetPath + ".evomanager-tmp";
        File.WriteAllBytes(tempPath, newContent);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static void VerifyFile(string path, IReadOnlyList<string> expectedSubstrings)
    {
        var diskBytes = File.ReadAllBytes(path);
        var reparsed = ProtobufWire.Parse(diskBytes);
        var roundTrip = ProtobufWire.Serialize(reparsed);
        if (!diskBytes.AsSpan().SequenceEqual(roundTrip))
            throw new InvalidDataException($"La vérification aller-retour protobuf a échoué pour {Path.GetFileName(path)}.");

        var allTexts = ProtobufWire.EnumerateText(reparsed).ToList();
        foreach (var expected in expectedSubstrings)
        {
            if (string.IsNullOrWhiteSpace(expected)) continue;
            if (!allTexts.Any(text => text.Contains(expected, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException(
                    $"Chaîne attendue « {expected} » absente après relecture de {Path.GetFileName(path)}.");
            }
        }
    }

    private static void VerifyParseOnly(string path, int expectedFirstFieldNumber, ulong expectedFirstVarint)
    {
        var diskBytes = File.ReadAllBytes(path);
        var reparsed = ProtobufWire.Parse(diskBytes);
        var roundTrip = ProtobufWire.Serialize(reparsed);
        if (!diskBytes.AsSpan().SequenceEqual(roundTrip))
            throw new InvalidDataException($"La vérification aller-retour protobuf a échoué pour {Path.GetFileName(path)}.");

        var first = reparsed.FirstOrDefault(field => field.Number == expectedFirstFieldNumber && field.WireType == 0);
        if (first is null || DecodeVarint(first.Scalar) != expectedFirstVarint)
            throw new InvalidDataException($"Le mode PRACTICE attendu est absent de {Path.GetFileName(path)}.");
    }

    private static string? ResolveGameDirectory(string? candidate)
    {
        if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
            return Path.GetFullPath(candidate);

        var saved = new TargetPathStore().Load();
        if (!string.IsNullOrWhiteSpace(saved) && Directory.Exists(saved))
            return saved;

        return GamePathDetector.Detect();
    }

    private static Dictionary<string, string> BuildReplacementMap(params (string? OldValue, string NewValue)[] pairs)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (oldValue, newValue) in pairs)
        {
            if (string.IsNullOrWhiteSpace(oldValue) || string.IsNullOrWhiteSpace(newValue)) continue;
            map[oldValue] = newValue;
        }
        return map;
    }

    private static string StripKsPrefix(string? carId)
    {
        if (string.IsNullOrWhiteSpace(carId)) return "";
        return carId.StartsWith("ks_", StringComparison.OrdinalIgnoreCase) ? carId[3..] : carId;
    }

    private static string ToLayoutSlug(string layoutName) =>
        Regex.Replace(layoutName.Trim().ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');

    private static string? FindText(IEnumerable<ProtoField> fields, int number) =>
        fields.FirstOrDefault(field => field.Number == number && field.WireType == 2 && field.IsText)?.Text;

    private static void SetTextIfPresent(IList<ProtoField>? fields, int number, string value)
    {
        if (fields is null) return;
        var field = fields.FirstOrDefault(item => item.Number == number && item.WireType == 2);
        if (field is null) return;
        field.Children = null;
        field.IsText = true;
        field.Payload = Encoding.UTF8.GetBytes(value);
    }

    private static void SetOrAddVarint(IList<ProtoField> fields, int number, ulong value)
    {
        var encoded = EncodeVarint(value);
        var existing = fields.FirstOrDefault(item => item.Number == number && item.WireType == 0);
        if (existing is not null)
        {
            existing.Scalar = encoded;
            return;
        }
        fields.Add(new ProtoField { Number = number, WireType = 0, Scalar = encoded });
    }

    private static ProtoField MakeTextField(int number, string value) => new()
    {
        Number = number,
        WireType = 2,
        IsText = true,
        Payload = Encoding.UTF8.GetBytes(value)
    };

    private static ProtoField MakeVarintField(int number, ulong value) => new()
    {
        Number = number,
        WireType = 0,
        Scalar = EncodeVarint(value)
    };

    private static byte[] EncodeVarint(ulong value)
    {
        using var stream = new MemoryStream(10);
        while (value >= 0x80)
        {
            stream.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
        return stream.ToArray();
    }

    private static ulong DecodeVarint(ReadOnlySpan<byte> bytes)
    {
        ulong result = 0;
        var shift = 0;
        foreach (var current in bytes)
        {
            result |= (ulong)(current & 0x7f) << shift;
            if ((current & 0x80) == 0) break;
            shift += 7;
        }
        return result;
    }

    private static string GuessNationIso3(string country) => country.Trim().ToLowerInvariant() switch
    {
        "australia" => "AUS",
        "austria" => "AUT",
        "belgium" => "BEL",
        "france" => "FRA",
        "germany" => "DEU",
        "italy" => "ITA",
        "japan" => "JPN",
        "south africa" => "ZAF",
        "united kingdom" or "uk" or "great britain" => "GBR",
        "united states" or "usa" => "USA",
        _ when country.Trim().Length >= 3 => country.Trim()[..3].ToUpperInvariant(),
        _ => "EUR"
    };

    private static string GuessContinent(string country) => country.Trim().ToLowerInvariant() switch
    {
        "australia" => "Oceania",
        "japan" => "Asia",
        "south africa" => "Africa",
        "united states" or "usa" or "canada" => "North America",
        _ => "Europe"
    };
}
