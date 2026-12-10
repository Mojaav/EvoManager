using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EvoManager.Models;

namespace EvoManager.Services;

public enum ForgeLaunchStatus
{
    Success,
    GameRunning,
    Unavailable,
    Failed
}

public sealed record ForgeLaunchResult(ForgeLaunchStatus Status, string Message, IReadOnlyList<string> Details);

/// <summary>Bridge to EvoForge's local WebSocket backend: catalogue discovery and direct race launch.</summary>
public sealed class EvoForgeBridge
{
    private static readonly Uri LocalSocket = new("ws://127.0.0.1:4639");
    private const int MaximumMessageBytes = 8 * 1024 * 1024;

    public async Task<GameCatalog?> TryLoadCatalogAsync(CancellationToken cancellationToken = default)
    {
        var installDirectory = FindRunningInstallDirectory();
        if (installDirectory is null) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        using var socket = CreateSocket();

        try
        {
            await socket.ConnectAsync(LocalSocket, timeout.Token);
            using var message = new MemoryStream();
            var buffer = new byte[32 * 1024];
            while (!timeout.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var root = await ReadJsonAsync(socket, message, buffer, timeout.Token);
                if (root is null) break;
                if (!TryGetString(root.Value, "type", out var type) || type != "init") continue;
                return ParseCatalog(root.Value, Path.Combine(installDirectory, "cache", "thumbs"));
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (HttpRequestException) { }
        catch (JsonException) { }
        catch (IOException) { }
        finally
        {
            await CloseQuietlyAsync(socket);
        }

        return null;
    }

    public async Task<bool> WaitUntilAvailableAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (FindRunningInstallDirectory() is not null)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attempt.CancelAfter(TimeSpan.FromSeconds(2));
                using var socket = CreateSocket();
                try
                {
                    await socket.ConnectAsync(LocalSocket, attempt.Token);
                    return true;
                }
                catch (OperationCanceledException) { }
                catch (WebSocketException) { }
                catch (HttpRequestException) { }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(700), cancellationToken);
        }
        return false;
    }

    public async Task<ForgeLaunchResult> LaunchAsync(
        string? carId,
        string carName,
        string? trackId,
        string trackName,
        string mode = "PRACTICE",
        CancellationToken cancellationToken = default)
    {
        if (FindRunningInstallDirectory() is null)
            return new ForgeLaunchResult(ForgeLaunchStatus.Unavailable, "EvoForge n’est pas démarré : impossible de préparer la session directe.", []);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var socket = CreateSocket();
        var details = new List<string>();

        try
        {
            await socket.ConnectAsync(LocalSocket, timeout.Token);
            using var message = new MemoryStream();
            var buffer = new byte[32 * 1024];

            JsonElement? init = null;
            while (!timeout.IsCancellationRequested)
            {
                var root = await ReadJsonAsync(socket, message, buffer, timeout.Token);
                if (root is null) break;
                if (TryGetString(root.Value, "type", out var type) && type == "init") { init = root; break; }
            }
            if (init is null) return Failure("EvoForge n’a pas envoyé son catalogue à temps.");
            if (!init.Value.TryGetProperty("library", out var library) || library.ValueKind != JsonValueKind.Object)
                return Failure("Le catalogue EvoForge est indisponible.");

            var car = FindLibraryEntry(library, "cars", carId, carName);
            if (car is null) return Failure($"Voiture introuvable dans EvoForge : {carName}.");
            var track = FindLibraryEntry(library, "tracks", trackId, trackName);
            if (track is null) return Failure($"Circuit introuvable dans EvoForge : {trackName}.");

            var sheet = BuildSheet(car.Value, track.Value, mode);
            var engineCar = TryGetString(car.Value, "name", out var foundCarName) ? foundCarName : carName;
            var engineTrack = TryGetString(track.Value, "name", out var foundTrackName) ? foundTrackName : trackName;

            await SendAsync(socket, "race_prepare", new { sheet, direct = true }, timeout.Token);

            JsonElement? prepared = null;
            while (!timeout.IsCancellationRequested)
            {
                var root = await ReadJsonAsync(socket, message, buffer, timeout.Token);
                if (root is null) break;
                if (!TryGetString(root.Value, "type", out var type)) continue;
                if (type == "race_prepared") { prepared = root; break; }
                if (type == "game_state" && ReadBoolean(root.Value, "running")) 
                    return new ForgeLaunchResult(ForgeLaunchStatus.GameRunning, "Assetto Corsa EVO est déjà en cours d’exécution.", details);
            }
            if (prepared is null) return Failure("EvoForge n’a pas répondu à la préparation de la session.");

            details.AddRange(ReadStepLines(prepared.Value));
            if (!ReadBoolean(prepared.Value, "ok"))
            {
                var reason = ReadReason(prepared.Value);
                if (reason == "game_running")
                    return new ForgeLaunchResult(ForgeLaunchStatus.GameRunning, "Assetto Corsa EVO est déjà en cours d’exécution.", details);
                return new ForgeLaunchResult(ForgeLaunchStatus.Failed, $"Préparation refusée par EvoForge : {reason}", details);
            }

            await SendAsync(socket, "race_launch", new { skipIntro = true, direct = true, launch = "desktop" }, timeout.Token);

            while (!timeout.IsCancellationRequested)
            {
                var root = await ReadJsonAsync(socket, message, buffer, timeout.Token);
                if (root is null) break;
                if (!TryGetString(root.Value, "type", out var type)) continue;
                if (type == "race_launched")
                {
                    if (!ReadBoolean(root.Value, "ok"))
                        return new ForgeLaunchResult(ForgeLaunchStatus.Failed, $"Lancement refusé par EvoForge : {ReadReason(root.Value)}", details);
                    var how = TryGetString(root.Value, "how", out var launchHow) ? $" ({launchHow})" : "";
                    return new ForgeLaunchResult(ForgeLaunchStatus.Success, $"EVO démarre directement sur {engineCar} — {engineTrack}{how}.", details);
                }
            }

            return new ForgeLaunchResult(ForgeLaunchStatus.Failed, "EvoForge n’a pas confirmé le lancement du jeu.", details);
        }
        catch (OperationCanceledException)
        {
            return new ForgeLaunchResult(ForgeLaunchStatus.Failed, "EvoForge n’a pas répondu dans le délai imparti.", details);
        }
        catch (WebSocketException ex)
        {
            return new ForgeLaunchResult(ForgeLaunchStatus.Unavailable, $"Connexion à EvoForge impossible : {ex.Message}", details);
        }
        catch (HttpRequestException ex)
        {
            return new ForgeLaunchResult(ForgeLaunchStatus.Unavailable, $"Connexion à EvoForge impossible : {ex.Message}", details);
        }
        catch (JsonException ex)
        {
            return new ForgeLaunchResult(ForgeLaunchStatus.Failed, $"Réponse EvoForge illisible : {ex.Message}", details);
        }
        catch (IOException ex)
        {
            return new ForgeLaunchResult(ForgeLaunchStatus.Failed, $"Échange avec EvoForge interrompu : {ex.Message}", details);
        }
        finally
        {
            await CloseQuietlyAsync(socket);
        }

        static ForgeLaunchResult Failure(string message) => new(ForgeLaunchStatus.Failed, message, []);
    }

    private static ClientWebSocket CreateSocket()
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", "http://127.0.0.1:4639");
        return socket;
    }

    private static async Task<JsonElement?> ReadJsonAsync(ClientWebSocket socket, MemoryStream message, byte[] buffer, CancellationToken token)
    {
        while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (message.Length + result.Count > MaximumMessageBytes) throw new InvalidDataException("Message EvoForge trop volumineux.");
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            using var document = JsonDocument.Parse(message.ToArray());
            message.SetLength(0);
            return document.RootElement.Clone();
        }
        return null;
    }

    private static async Task SendAsync(ClientWebSocket socket, string type, object payload, CancellationToken token)
    {
        var json = JsonSerializer.Serialize(new { type, payload });
        var bytes = Encoding.UTF8.GetBytes(json);
        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token);
    }

    private static async Task CloseQuietlyAsync(ClientWebSocket socket)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); }
            catch (WebSocketException) { }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
        socket.Dispose();
    }

    private static GameCatalog? ParseCatalog(JsonElement root, string thumbnailDirectory)
    {
        if (!root.TryGetProperty("library", out var library) || library.ValueKind != JsonValueKind.Object)
            return null;

        var catalog = new GameCatalog
        {
            GameVersion = TryGetString(root, "app_version", out var version) ? version : "EVO",
            Source = "EvoForge",
            SourceUrl = "http://127.0.0.1:4639"
        };

        if (library.TryGetProperty("cars", out var cars) && cars.ValueKind == JsonValueKind.Array)
        {
            foreach (var car in cars.EnumerateArray())
            {
                if (!TryGetString(car, "id", out var id) || !IsSafeId(id) || !TryGetString(car, "name", out var name)) continue;
                var brand = TryGetString(car, "brand", out var carBrand) ? carBrand : "";
                var origin = TryGetString(car, "origin", out var carOrigin) ? carOrigin : "factory";
                var year = TryGetString(car, "year", out var carYear) ? carYear : "";
                var tags = ReadStringArray(car, "cats");
                var category = !origin.Equals("factory", StringComparison.OrdinalIgnoreCase)
                    ? "Mod"
                    : IsRacingCar(id, tags) ? "Course" : "Route";
                var thumbnail = ReadBoolean(car, "thumb") ? FindThumbnail(thumbnailDirectory, $"car-{id}-*.png") : "";
                catalog.Cars.Add(new CarCatalogEntry
                {
                    Id = id,
                    Name = name,
                    Brand = brand,
                    Year = year,
                    Category = category,
                    ThumbnailPath = thumbnail
                });
            }
        }

        if (library.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array)
        {
            foreach (var track in tracks.EnumerateArray())
            {
                if (!TryGetString(track, "id", out var id) || !IsSafeId(id) || !TryGetString(track, "name", out var name)) continue;
                var country = TryGetString(track, "nation", out var nation) ? nation : "";
                var layouts = track.TryGetProperty("layouts", out var layoutArray) && layoutArray.ValueKind == JsonValueKind.Array ? layoutArray.GetArrayLength() : 0;
                var thumbnail = ReadBoolean(track, "map") ? FindThumbnail(thumbnailDirectory, $"trk-map-{id}-*.png") : "";
                catalog.Tracks.Add(new TrackCatalogEntry
                {
                    Id = id,
                    Name = name,
                    Country = country,
                    LayoutCount = layouts,
                    ThumbnailPath = thumbnail
                });
            }
        }

        return catalog.Cars.Count > 0 && catalog.Tracks.Count > 0 ? catalog : null;
    }

    private static JsonElement? FindLibraryEntry(JsonElement library, string collection, string? id, string name)
    {
        if (!library.TryGetProperty(collection, out var entries) || entries.ValueKind != JsonValueKind.Array) return null;
        var wantedName = NameKey(name);
        var wantedId = IdKey(id ?? "");
        var wantedModId = ModIdKey(id ?? "");
        JsonElement? nameMatch = null;
        foreach (var entry in entries.EnumerateArray())
        {
            if (TryGetString(entry, "id", out var entryId))
            {
                var entryKey = IdKey(entryId);
                if (entryKey == wantedId || ModIdKey(entryId) == wantedModId) return entry;
            }
            if (!TryGetString(entry, "name", out var entryName)) continue;
            if (NameKey(entryName) == wantedName) return entry;
            if (nameMatch is null && (NameKey(entryName).Contains(wantedName, StringComparison.Ordinal) || wantedName.Contains(NameKey(entryName), StringComparison.Ordinal)))
                nameMatch = entry;
        }
        return nameMatch;
    }

    private static Dictionary<string, object?> BuildSheet(JsonElement car, JsonElement track, string mode)
    {
        var safeMode = mode is "INSTANT_RACE" or "RACE_WEEKEND" or "PRACTICE" or "HOTLAP" or "HOTSTINT" ? mode : "PRACTICE";
        var modeKey = safeMode switch
        {
            "PRACTICE" or "HOTLAP" => "timeAttack",
            "HOTSTINT" => "hotStint",
            _ => "race"
        };

        var trackId = TryGetString(track, "id", out var trackIdValue) ? trackIdValue : "";
        var trackName = TryGetString(track, "name", out var trackNameValue) ? trackNameValue : trackId;
        var nation = TryGetString(track, "nation", out var nationValue) ? nationValue : "";
        var continent = TryGetString(track, "continent", out var continentValue) ? continentValue : "";

        JsonElement layout = default;
        var hasLayout = false;
        if (track.TryGetProperty("layouts", out var layouts) && layouts.ValueKind == JsonValueKind.Array && layouts.GetArrayLength() > 0)
        {
            foreach (var candidate in layouts.EnumerateArray())
            {
                if (!hasLayout) { layout = candidate; hasLayout = true; }
                if (ReadBoolean(candidate, "def")) { layout = candidate; break; }
            }
        }

        var layoutName = hasLayout && TryGetString(layout, "layout", out var layoutValue) ? layoutValue : "";
        var lengthM = hasLayout ? ReadInt(layout, "lengthM") : 0;
        var eventName = hasLayout && TryGetString(layout, "event", out var eventValue) ? eventValue : "";
        var pits = hasLayout ? ReadInt(layout, "pits") : 0;
        if (hasLayout && layout.TryGetProperty("byMode", out var byMode) && byMode.ValueKind == JsonValueKind.Object && byMode.TryGetProperty(modeKey, out var modeLayout))
        {
            if (TryGetString(modeLayout, "event", out var modeEvent) && !string.IsNullOrWhiteSpace(modeEvent)) eventName = modeEvent;
            var modePits = ReadInt(modeLayout, "pits");
            if (modePits > 0) pits = modePits;
        }

        var carId = TryGetString(car, "id", out var carIdValue) ? carIdValue : "";
        var carName = TryGetString(car, "name", out var carNameValue) ? carNameValue : carId;
        var carBrand = TryGetString(car, "brand", out var carBrandValue) ? carBrandValue : "";
        var carOrigin = TryGetString(car, "origin", out var carOriginValue) ? carOriginValue : "factory";

        var now = DateTime.Now;
        return new Dictionary<string, object?>
        {
            ["mode"] = safeMode,
            ["track"] = new Dictionary<string, object?>
            {
                ["id"] = trackId,
                ["name"] = trackName,
                ["nation"] = nation,
                ["continent"] = continent,
                ["layout"] = layoutName,
                ["event"] = eventName,
                ["lengthM"] = lengthM,
                ["maxDrivers"] = pits
            },
            ["durationType"] = safeMode == "PRACTICE" ? 0 : 2,
            ["duration"] = 10,
            ["timeOfDay"] = new Dictionary<string, object?>
            {
                ["year"] = now.Year,
                ["month"] = now.Month,
                ["day"] = now.Day,
                ["hour"] = 14,
                ["minute"] = 0,
                ["multiplier"] = 1
            },
            ["weather"] = 0,
            ["numOpponents"] = safeMode == "INSTANT_RACE" ? 1 : 0,
            ["minStrength"] = 85,
            ["maxStrength"] = 95,
            ["aggression"] = 5,
            ["singleMake"] = false,
            ["opponentCars"] = Array.Empty<string>(),
            ["opponentDrivers"] = Array.Empty<string>(),
            ["startingPosition"] = 0,
            ["pitstops"] = 0,
            ["weekend"] = null,
            ["penalties"] = "kunos",
            ["pitWindowS"] = 0,
            ["pitRefuel"] = false,
            ["pitTyres"] = false,
            ["minPi"] = 0,
            ["maxPi"] = 0,
            ["car"] = new Dictionary<string, object?>
            {
                ["id"] = carId,
                ["name"] = carName,
                ["brand"] = carBrand,
                ["thumb"] = ReadBoolean(car, "thumb"),
                ["kind"] = "car",
                ["origin"] = carOrigin,
                ["variant"] = null
            }
        };
    }

    private static IEnumerable<string> ReadStepLines(JsonElement prepared)
    {
        if (!prepared.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array) yield break;
        foreach (var step in steps.EnumerateArray())
        {
            if (!TryGetString(step, "label", out var label)) continue;
            yield return (ReadBoolean(step, "ok") ? "✓ " : "✕ ") + label;
        }
    }

    private static string ReadReason(JsonElement element)
    {
        if (TryGetString(element, "reason", out var reason) && !string.IsNullOrWhiteSpace(reason)) return reason;
        if (TryGetString(element, "message", out var message) && !string.IsNullOrWhiteSpace(message)) return message;
        if (element.TryGetProperty("checks", out var checks) && checks.ValueKind == JsonValueKind.Array)
        {
            foreach (var check in checks.EnumerateArray())
            {
                if (ReadBoolean(check, "ok")) continue;
                if (TryGetString(check, "actual", out var actual) && !string.IsNullOrWhiteSpace(actual)) return actual;
            }
        }
        return "raison inconnue";
    }

    private static bool IsRacingCar(string id, IReadOnlyCollection<string> tags)
    {
        if (tags.Any(tag => Regex.IsMatch(tag, @"^(gt[234]|cup|formula|prototype|touring|race)$", RegexOptions.IgnoreCase))) return true;
        return Regex.IsMatch(id, @"(?:_gt[234]|_gt3|_cup|_f[12]_|_f2004|_sf_25|_lms|_trofeo|_challenge|_racing|_x_bow|_lms_)", RegexOptions.IgnoreCase);
    }

    private static bool TryGetString(JsonElement element, string property, out string value)
    {
        value = "";
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var item)) return false;
        if (item.ValueKind == JsonValueKind.String) value = item.GetString() ?? "";
        else if (item.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False) value = item.ToString();
        else return false;
        return !string.IsNullOrWhiteSpace(value);
    }

    private static bool ReadBoolean(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.True;

    private static int ReadInt(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var item)) return 0;
        if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number)) return number;
        if (item.ValueKind == JsonValueKind.String && int.TryParse(item.GetString(), out number)) return number;
        return 0;
    }

    private static string[] ReadStringArray(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array) return [];
        return values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString() ?? "").ToArray();
    }

    private static bool IsSafeId(string value) => value.Length is > 0 and <= 160 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static string IdKey(string value) => value.Replace('-', '_').ToLowerInvariant();

    /// <summary>Older EvoManager builds prefixed mod ids with "mod-"; EvoForge uses the package stem.</summary>
    private static string ModIdKey(string value)
    {
        var key = IdKey(value);
        if (key.StartsWith("mod_", StringComparison.Ordinal)) key = key[4..];
        if (key.EndsWith("_kspkg", StringComparison.Ordinal)) key = key[..^6];
        return key;
    }

    private static string NameKey(string value)
    {
        var withoutParentheses = Regex.Replace(value, @"\([^)]*\)", " ");
        var normalized = withoutParentheses.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            builder.Append(char.IsLetterOrDigit(character) ? char.ToLowerInvariant(character) : ' ');
        }
        return Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
    }

    private static string FindThumbnail(string directory, string pattern)
    {
        try
        {
            if (!Directory.Exists(directory)) return "";
            return Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault() ?? "";
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    private static string? FindRunningInstallDirectory()
    {
        var processes = Process.GetProcessesByName("EvoForge");
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    var executable = process.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(executable)) return Path.GetDirectoryName(Path.GetFullPath(executable));
                }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
        return null;
    }
}
