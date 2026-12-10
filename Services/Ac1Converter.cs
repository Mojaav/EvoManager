using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace EvoManager.Services;

public sealed record Ac1CarInfo(
    string Name,
    string Brand,
    string CarClass,
    string Year,
    string Power,
    string Weight,
    string Torque,
    string Author,
    string Folder,
    string SourceRoot,
    int Skins,
    bool HasSound,
    string SuggestedId,
    bool ModelIsProtected);

public sealed record Ac1ConversionResult(
    bool Success,
    string Message,
    string? PackagePath,
    IReadOnlyList<string> Log);

/// <summary>
/// Converts Assetto Corsa 1 car mods to EVO packages with the bundled aceconv tool.
/// The donor template comes from EvoForge (its sample mod and material templates),
/// which keeps the conversion working when the game content package changes.
/// </summary>
public sealed class Ac1Converter
{
    private static readonly Regex IdPattern = new("^ks_[a-z0-9_]{10,34}$", RegexOptions.Compiled);
    private static readonly Regex JsonStringPattern = new("\"([A-Za-z0-9_]+)\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"", RegexOptions.Compiled);

    public string ConverterPath { get; } = Path.Combine(AppContext.BaseDirectory, "Tools", "aceconv.exe");

    public Ac1CarInfo Analyze(string sourcePath)
    {
        ValidateSource(sourcePath);

        var staged = StageSource(sourcePath, out var ownsStaging);
        try
        {
            var carRoot = FindCarRoot(staged) ?? throw new InvalidDataException(
                "Aucune voiture Assetto Corsa reconnue : le dossier doit contenir ui/ui_car.json et le modèle .kn5.");
            return ReadCarInfo(carRoot);
        }
        finally
        {
            if (ownsStaging) TryDelete(staged);
        }
    }

    public async Task<Ac1ConversionResult> ConvertAsync(
        string sourcePath,
        string modId,
        bool install,
        string? gameDirectory,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default)
    {
        var log = new List<string>();
        void Report(string line)
        {
            lock (log) log.Add(line);
            progress?.Report(line);
        }

        try
        {
            if (!IdPattern.IsMatch(modId))
                throw new InvalidDataException("L’identifiant doit commencer par ks_, ne contenir que des minuscules, chiffres et _, et faire 13 à 37 caractères.");
            if (!File.Exists(ConverterPath))
                throw new FileNotFoundException("Le convertisseur aceconv.exe est absent de l’installation EvoManager.", ConverterPath);

            var contentPackage = FindContentPackage(gameDirectory);
            var compatibleConverter = EnsureCompatibleConverter();
            var (donorZip, refmats) = await EnsureDonorAsync(contentPackage, compatibleConverter, Report, cancellationToken);

            Report("Préparation du mod source…");
            var ownsStaging = false;
            var staged = await Task.Run(() => StageSource(sourcePath, out ownsStaging), cancellationToken);
            try
            {
                var carRoot = FindCarRoot(staged) ?? throw new InvalidDataException(
                    "Aucune voiture Assetto Corsa reconnue dans ce mod (ui/ui_car.json introuvable).");
                var info = ReadCarInfo(carRoot);
                if (info.ModelIsProtected)
                    throw new InvalidDataException("Ce modèle est chiffré par son auteur (protection CSP) : demande une version non protégée à l’auteur.");

                var convertedRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EvoManager", "Converted");
                var outDirectory = Path.Combine(convertedRoot, $"{modId}-{DateTime.Now:yyyyMMdd-HHmmss}");
                Directory.CreateDirectory(outDirectory);
                var packagePath = Path.Combine(outDirectory, modId + ".kspkg");
                var manifestPath = Path.Combine(outDirectory, modId + ".json");

                Report($"Conversion de {info.Name} → {modId}");
                Report($"Donneur : {donorZip}");

                var threads = Math.Max(2, Environment.ProcessorCount - 1).ToString();
                var arguments = new List<string>
                {
                    "car", carRoot, outDirectory,
                    "--id", modId,
                    "--donor", donorZip,
                    "--refmats", refmats,
                    "--content", contentPackage
                };

                var exitCode = await RunConverterAsync(compatibleConverter, arguments, outDirectory, threads, contentPackage, Report, cancellationToken);
                if (exitCode != 0)
                    return new Ac1ConversionResult(false, $"Le convertisseur a échoué (code {exitCode}).", null, Snapshot(log));
                if (!File.Exists(packagePath))
                    return new Ac1ConversionResult(false, "Le convertisseur n’a pas produit de package .kspkg.", null, Snapshot(log));

                Report("Vérification du package converti…");
                var check = await RunConverterAsync(
                    compatibleConverter, ["check-car", packagePath, contentPackage], outDirectory, "1", contentPackage, Report, cancellationToken);
                if (check != 0)
                {
                    Report("Le package a échoué au contrôle avant installation.");
                    return new Ac1ConversionResult(false,
                        "Le package converti a échoué au contrôle EVO. Il est conservé pour analyse.",
                        packagePath, Snapshot(log));
                }

                if (!install)
                {
                    Report("Conversion terminée (installation ignorée).");
                    return new Ac1ConversionResult(true, "Conversion terminée. Le package n’a pas été installé.", packagePath, Snapshot(log));
                }

                var modsDirectory = GamePathDetector.GetModsDirectory();
                Directory.CreateDirectory(modsDirectory);
                var target = Path.Combine(modsDirectory, Path.GetFileName(packagePath));
                if (File.Exists(target))
                    return new Ac1ConversionResult(false,
                        $"Un package nommé {Path.GetFileName(target)} existe déjà dans le dossier mods. Choisis un autre identifiant.",
                        packagePath, Snapshot(log));

                File.Copy(packagePath, target);
                if (File.Exists(manifestPath))
                    File.Copy(manifestPath, Path.Combine(modsDirectory, Path.GetFileName(manifestPath)), true);
                Report($"Installé dans {target}");
                Report("Terminé. EvoForge détectera la voiture au prochain rafraîchissement.");
                return new Ac1ConversionResult(true, $"Voiture convertie et installée : {target}", target, Snapshot(log));
            }
            finally
            {
                if (ownsStaging) TryDelete(staged);
            }
        }
        catch (OperationCanceledException)
        {
            return new Ac1ConversionResult(false, "Conversion annulée.", null, Snapshot(log));
        }
        catch (Exception ex)
        {
            Report("! " + ex.Message);
            return new Ac1ConversionResult(false, ex.Message, null, Snapshot(log));
        }

        static IReadOnlyList<string> Snapshot(List<string> lines)
        {
            lock (lines) return lines.ToArray();
        }
    }

    private static async Task<int> RunConverterAsync(
        string converter,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string threads,
        string contentPackage,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = converter,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        startInfo.Environment["ACECONV_THREADS"] = threads;
        startInfo.Environment["ACECONV_GAME_CONTENT"] = contentPackage;

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) report(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) report("! " + e.Data); };
        if (!process.Start()) throw new InvalidOperationException("Impossible de démarrer le convertisseur.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var registration = cancellationToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });

        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }

    private static string FindContentPackage(string? gameDirectory)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(gameDirectory)) candidates.Add(gameDirectory);
        var detected = GamePathDetector.Detect();
        if (!string.IsNullOrWhiteSpace(detected)) candidates.Add(detected);

        foreach (var directory in candidates)
        {
            var package = Path.Combine(directory, "content.kspkg");
            if (File.Exists(package)) return package;
        }
        throw new FileNotFoundException("content.kspkg introuvable : sélectionne le dossier d’installation d’Assetto Corsa EVO.");
    }

    /// <summary>
    /// The converter's donor template has to be built from the player's own
    /// content.kspkg. Its stock tyre list predates EVO 0.10's load-index names,
    /// so a local copy of aceconv is patched to point those three templates at
    /// same-size stock tyres before the donor is generated.
    /// </summary>
    private static string EnsureCompatibleConverter()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Tools", "aceconv.exe");
        if (!File.Exists(source)) throw new FileNotFoundException("Le convertisseur aceconv.exe est absent de l’installation EvoManager.", source);

        var target = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EvoManager", "tools", "aceconv-compat.exe");
        if (File.Exists(target)
            && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(source)
            && new FileInfo(target).Length == new FileInfo(source).Length)
            return target;

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var bytes = File.ReadAllBytes(source);
        foreach (var (from, to) in TyreFallbacks)
        {
            var needle = Encoding.ASCII.GetBytes(from);
            var replacement = Encoding.ASCII.GetBytes(to);
            if (needle.Length != replacement.Length) continue;
            ReplaceAll(bytes, needle, replacement);
        }
        File.WriteAllBytes(target, bytes);
        return target;
    }

    private static readonly (string From, string To)[] TyreFallbacks =
    [
        (@"content\cars\common_phsx\tyres\eco\eco_215_35_18.tyre", @"content\cars\common_phsx\tyres\eco\eco_215_45_17.tyre"),
        (@"content\cars\common_phsx\tyres\road\road_215_35_18.tyre", @"content\cars\common_phsx\tyres\road\road_215_40_19.tyre"),
        (@"content\cars\common_phsx\tyres\supercar\supercar_215_35_18.tyre", @"content\cars\common_phsx\tyres\supercar\supercar_255_35_21.tyre")
    ];

    private static void ReplaceAll(byte[] bytes, byte[] needle, byte[] replacement)
    {
        for (var i = bytes.Length - needle.Length; i >= 0; i--)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (bytes[i + j] == needle[j]) continue;
                match = false;
                break;
            }
            if (match) replacement.CopyTo(bytes, i);
        }
    }

    private static async Task<(string DonorZip, string Refmats)> EnsureDonorAsync(
        string contentPackage,
        string converter,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        var donorRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EvoManager", "donor");
        var zip = Path.Combine(donorRoot, "ks_modded_car.zip");
        var refmats = Path.Combine(donorRoot, "refmats");
        var stampPath = Path.Combine(donorRoot, "stamp.txt");
        var stamp = DonorStamp(contentPackage);

        if (File.Exists(zip)
            && File.Exists(Path.Combine(refmats, "simple_refmat.material"))
            && File.Exists(stampPath)
            && File.ReadAllText(stampPath) == stamp)
            return (zip, refmats);

        report("Génération du modèle donneur depuis content.kspkg (une seule fois)…");
        var temporary = donorRoot + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(temporary);
            var code = await RunConverterAsync(
                converter, ["make-donor", contentPackage, temporary], temporary, "2", contentPackage, report, cancellationToken);
            if (code != 0) throw new InvalidOperationException($"La génération du donneur a échoué (code {code}).");
            if (!File.Exists(Path.Combine(temporary, "ks_modded_car.zip")))
                throw new InvalidOperationException("La génération du donneur n’a pas produit de modèle.");

            if (Directory.Exists(donorRoot)) Directory.Delete(donorRoot, true);
            Directory.Move(temporary, donorRoot);
            File.WriteAllText(stampPath, stamp);
            return (zip, refmats);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private static string DonorStamp(string contentPackage)
    {
        var info = new FileInfo(contentPackage);
        return $"v1 {info.Length} {info.LastWriteTimeUtc.Ticks}";
    }

    private static void ValidateSource(string sourcePath)
    {
        if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
            throw new FileNotFoundException("Le mod Assetto Corsa est introuvable.", sourcePath);
        if (File.Exists(sourcePath) && !ArchiveFormats.IsArchive(sourcePath))
            throw new InvalidDataException(
                "Ce fichier n’est pas une archive AC1 lisible. Choisis un dossier de voiture ou un ZIP/RAR/7z.");
    }

    private static string StageSource(string sourcePath, out bool ownsStaging)
    {
        if (Directory.Exists(sourcePath))
        {
            ownsStaging = false;
            return Path.GetFullPath(sourcePath);
        }

        var staging = Path.Combine(Path.GetTempPath(), "EvoManager", "source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        ownsStaging = true;

        using var archive = ArchiveContents.Open(sourcePath);
        const long maximumExpanded = 6L * 1024 * 1024 * 1024;
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.IsDirectory) continue;
            var relative = entry.Key.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Any(part => part == "..")) continue;
            if (relative.StartsWith("__MACOSX", StringComparison.OrdinalIgnoreCase)) continue;
            total += entry.Length;
            if (total > maximumExpanded) throw new InvalidDataException("Le mod décompressé dépasse 6 Gio.");
            var target = Path.GetFullPath(Path.Combine(staging, relative));
            if (!target.StartsWith(Path.GetFullPath(staging), StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = archive.OpenEntry(entry);
            using var output = File.Create(target);
            input.CopyTo(output);
        }
        return staging;
    }

    private static string? FindCarRoot(string root)
    {
        var best = EnumerateDirectories(root)
            .Where(directory => File.Exists(Path.Combine(directory, "ui", "ui_car.json")))
            .OrderBy(directory => directory.Length)
            .FirstOrDefault();
        if (best is not null) return best;

        return EnumerateDirectories(root)
            .Where(directory => Directory.Exists(Path.Combine(directory, "data"))
                && Directory.EnumerateFiles(directory, "*.kn5", SearchOption.TopDirectoryOnly).Any())
            .OrderBy(directory => directory.Length)
            .FirstOrDefault();
    }

    private static IEnumerable<string> EnumerateDirectories(string root)
    {
        yield return root;
        IEnumerable<string> children;
        try { children = Directory.EnumerateDirectories(root); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }
        foreach (var child in children)
        {
            if (Path.GetFileName(child).Equals("__MACOSX", StringComparison.OrdinalIgnoreCase)) continue;
            if (Path.GetRelativePath(root, child).Count(separator => separator == Path.DirectorySeparatorChar) > 3) continue;
            foreach (var nested in EnumerateDirectories(child)) yield return nested;
        }
    }

    private static Ac1CarInfo ReadCarInfo(string carRoot)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var tags = new List<string>();
        var jsonPath = Path.Combine(carRoot, "ui", "ui_car.json");
        if (File.Exists(jsonPath))
        {
            var text = File.ReadAllText(jsonPath);
            try
            {
                using var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                var root = document.RootElement;
                foreach (var property in root.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String) fields[property.Name] = property.Value.GetString() ?? "";
                    else if (property.Name.Equals("tags", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Array)
                        tags.AddRange(property.Value.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString() ?? ""));
                }
                if (root.TryGetProperty("specs", out var specs) && specs.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in specs.EnumerateObject())
                        if (property.Value.ValueKind == JsonValueKind.String) fields["spec:" + property.Name] = property.Value.GetString() ?? "";
                }
            }
            catch (JsonException)
            {
                foreach (Match match in JsonStringPattern.Matches(text)) fields.TryAdd(match.Groups[1].Value, match.Groups[2].Value);
            }
        }

        string Field(params string[] names) => names.Select(name => fields.GetValueOrDefault(name) ?? "").FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
        var folder = Path.GetFileName(carRoot);
        var name = Field("name");
        if (string.IsNullOrWhiteSpace(name)) name = Prettify(folder);
        var brand = Field("brand");
        if (string.IsNullOrWhiteSpace(brand)) brand = tags.FirstOrDefault(tag => tag.Length > 2) ?? "Assetto Corsa";
        var carClass = Field("class");
        var skins = CountSkins(carRoot);
        var sound = Directory.Exists(Path.Combine(carRoot, "sfx"));

        return new Ac1CarInfo(
            name.Trim(),
            brand.Trim(),
            carClass,
            Field("year"),
            Field("spec:bhp", "bhp", "power"),
            Field("spec:weight", "weight"),
            Field("spec:torque", "torque"),
            Field("author"),
            folder,
            carRoot,
            skins,
            sound,
            SuggestId(name, folder),
            IsModelProtected(carRoot));
    }

    private static int CountSkins(string carRoot)
    {
        var skins = Path.Combine(carRoot, "skins");
        if (!Directory.Exists(skins)) return 0;
        try { return Directory.EnumerateDirectories(skins).Count(); }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    private static readonly byte[] ProtectMarker = "__AC_SHADERS_PATCH_KN5ENC"u8.ToArray();

    private static bool IsModelProtected(string carRoot)
    {
        // CSP locks a model by stamping this marker at the start or the end of
        // the .kn5. Stock AC1 models carry only the usual "sc6969" header.
        var models = Directory.EnumerateFiles(carRoot, "*.kn5", SearchOption.TopDirectoryOnly)
            .Where(path => !Path.GetFileName(path).StartsWith("collider", StringComparison.OrdinalIgnoreCase));
        foreach (var model in models)
        {
            try
            {
                using var stream = File.OpenRead(model);
                var buffer = new byte[64 * 1024];
                var read = stream.Read(buffer, 0, buffer.Length);
                if (Contains(buffer, read)) return true;
                if (stream.Length <= buffer.Length) continue;
                stream.Seek(-buffer.Length, SeekOrigin.End);
                read = stream.Read(buffer, 0, buffer.Length);
                if (Contains(buffer, read)) return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return false;

        static bool Contains(byte[] buffer, int length) =>
            buffer.AsSpan(0, length).IndexOf(ProtectMarker) >= 0;
    }

    private static string SuggestId(string name, string folder)
    {
        static string Slug(string value) => Regex.Replace(value.ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
        var slug = Slug(name);
        if (slug.Length < 3) slug = Slug(folder);
        if (slug.Length < 3) slug = "car";
        var id = "ks_" + slug;
        if (id.Length > 37) id = id[..37].TrimEnd('_');
        if (id.Length < 13) id += "_evo";
        return id;
    }

    private static string Prettify(string folder)
    {
        var text = Regex.Replace(folder, "[_\\-]+", " ").Trim();
        return string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
    }

    private static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Locates EvoForge's install folder, which carries the local conversion donor.</summary>
public static class EvoForgeLocator
{
    public static IEnumerable<string> FindInstallDirectories()
    {
        var found = new List<string>();

        foreach (var process in Process.GetProcessesByName("EvoForge"))
        {
            try
            {
                var executable = process.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(executable)) Add(found, Path.GetDirectoryName(executable));
            }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); }
        }

        const string uninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var (hive, view) in new[]
                 {
                     (RegistryHive.CurrentUser, RegistryView.Registry64),
                     (RegistryHive.LocalMachine, RegistryView.Registry64),
                     (RegistryHive.LocalMachine, RegistryView.Registry32)
                 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstallKey = baseKey.OpenSubKey(uninstallPath);
                if (uninstallKey is null) continue;
                foreach (var name in uninstallKey.GetSubKeyNames())
                {
                    using var appKey = uninstallKey.OpenSubKey(name);
                    var displayName = appKey?.GetValue("DisplayName") as string;
                    if (displayName?.Contains("EvoForge", StringComparison.OrdinalIgnoreCase) != true) continue;
                    Add(found, appKey?.GetValue("InstallLocation") as string);
                    var icon = appKey?.GetValue("DisplayIcon") as string;
                    if (!string.IsNullOrWhiteSpace(icon)) Add(found, Path.GetDirectoryName(icon.Trim('"')));
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Add(found, Path.Combine(local, "Programs", "EvoForge"));
        Add(found, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EvoForge"));
        Add(found, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "EvoForge"));

        return found;

        static void Add(ICollection<string> list, string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try { full = Path.GetFullPath(path); } catch (ArgumentException) { return; }
            if (Directory.Exists(full) && !list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
        }
    }
}
