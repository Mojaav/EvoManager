// Native C# donor car and reference material builder for Assetto Corsa EVO.
// Derived from ACECM (Assetto Corsa EVO Content Manager) `src/donor.rs`,
// `src/donor_layout.tsv`, and `src/donor_local.tsv` by WhoaThatCombo,
// licensed under the GNU General Public License v3.0 (GPL-3.0-or-later).

using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace EvoManager.Services;

public sealed record BuiltDonor(
    IReadOnlyList<(string ArchivePath, byte[] Data)> Files,
    IReadOnlyList<(string FileName, byte[] Data)> Refmats,
    byte[] ElectronicsTemplate,
    IReadOnlyList<string> DynamicResolutions);

/// <summary>
/// Builds the <c>ks_modded_car</c> donor archive, the four PBR reference materials (<c>refmats\*.material</c>),
/// and the electronics template directly in C# from the player's own <c>content.kspkg</c>,
/// replacing <c>aceconv make-donor</c> without any external binary execution.
/// </summary>
public static class NativeDonorBuilder
{
    public const string DonorZipFileName = "ks_modded_car.zip";
    public const string StampPrefix = "v2-native";

    private const string DonorCarPrefix = @"content\cars\ks_modded_car\";
    private const string StockCarPrefix = @"content\cars\ks_abarth_695_biposto\";
    private const string StockElectronicsPath = @"content\cars\ks_audi_r8_lms_gt4_evo\data\ks_audi_r8_lms_gt4_evo_elec.carelectronics";
    private const string StockTyreRoad2Path = @"content\cars\common_assets\parts\tyres\textures\road_2\tyre_road_2.tyretextures";
    private const string StockCarsLocPath = @"uiresources\localization\en.cars.loc";

    private const string LayoutResourceName = "donor_layout.tsv";
    private const string LocalResourceName = "donor_local.tsv";

    private static readonly string[] BinaryExtensions = [".texturemips", ".bank", ".ttf", ".otf"];
    private static readonly string[] TextExtensions = [".html", ".js", ".css", ".less", ".loc"];

    private static readonly float[] Off = [0.0f];
    private static readonly float[] On = [1.0f];

    private static readonly (string Name, float[] Values)[] SingleLayerSwitches =
    [
        ("Red_Enable", Off), ("Green_Enable", Off), ("Blue_Enable", Off), ("Scuff_Enable", Off),
        ("Splatmap_UseConstant", Off), ("Splatmap_Constant", [0.0f, 0.0f, 0.0f, 0.0f]),
        ("Base_HasBaseColorMap", On), ("Base_HasNormalMap", Off), ("Base_HasRoughnessMap", Off),
        ("Base_HasMetalnessMap", Off), ("Base_HasAmbientOcclusionMap", Off), ("Base_HasOpacityMap", Off),
        ("Base_HasClearCoatMap", Off), ("Base_HasClearCoatNormalMap", Off), ("Base_HasClearCoatRoughnessMap", Off),
        ("Base_HasAnisotropyMap", Off), ("Base_HasHeightMap", Off), ("Base_Triplanar", Off),
        ("Base_Basecolor", [1.0f, 1.0f, 1.0f, 1.0f]), ("Base_NormalScale", Off), ("Base_ClearCoatNormalScale", On),
        ("Modulation_BaseBaseColor", Off)
    ];

    private static readonly (string Name, float[] Values)[] MultiMapSwitches =
    [
        ("Red_Enable", On), ("Splatmap_UseConstant", On), ("Splatmap_Constant", [1.0f, 0.0f, 0.0f, 0.0f]),
        ("Red_HasBaseColorMap", On), ("Red_HasNormalMap", Off), ("Red_HasRoughnessMap", Off),
        ("Red_HasMetalnessMap", Off), ("Red_HasAmbientOcclusionMap", Off), ("Red_HasOpacityMap", Off),
        ("Red_HasClearCoatMap", Off), ("Red_HasClearCoatNormalMap", Off), ("Red_HasAnisotropyMap", Off),
        ("Red_Basecolor", [1.0f, 1.0f, 1.0f]), ("Red_UVscale", [1.0f, 1.0f]),
        ("RedOverrideMultiply_BaseColor", On), ("RedOverrideReplace_BaseColor", Off),
        ("RedOverrideReplace_Roughness", On), ("RedOverrideReplace_Metalness", On),
        ("RedOverrideReplace_Reflectance", On), ("RedOverrideReplace_ClearCoat", Off),
        ("RedOverrideReplace_AmbientOcclusion", Off), ("RedOverrideMultiply_AmbientOcclusion", Off)
    ];

    private static readonly (string Name, float[] Values)[] EmissiveSwitches =
    [
        ("Base_HasBaseColorMap", On), ("Base_HasNormalMap", Off), ("Base_NormalScale", Off),
        ("Base_EmissiveIsBaseColorAndEmissiveMapMasks", On), ("Base_EmissiveIntensity", On),
        ("Base_Basecolor", [0.0f, 0.0f, 0.0f, 1.0f]), ("Base_UVscale", [1.0f, 1.0f]), ("Base_UVscaleNormal", [1.0f, 1.0f])
    ];

    // Official Direct3D 11 / Khronos BC7 4-bit interpolation weights (mode 6).
    private static readonly int[] Bc7Weights4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    public static string ComputeStamp(string contentPackagePath)
    {
        var info = new FileInfo(contentPackagePath);
        return $"{StampPrefix} {info.Length} {info.LastWriteTimeUtc.Ticks}";
    }

    public static BuiltDonor BuildToDirectory(
        string contentPackagePath,
        string outputDirectory,
        Action<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        var donor = Build(contentPackagePath, report, cancellationToken);
        Write(donor, outputDirectory, cancellationToken);
        return donor;
    }

    public static BuiltDonor Build(
        string contentPackagePath,
        Action<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        using var archive = KspkgArchive.Open(contentPackagePath);
        var resolver = new StockPathResolver(archive);
        var renamer = new Renamer(ReadEmbeddedText(LocalResourceName), resolver);
        var layoutText = ReadEmbeddedText(LayoutResourceName);

        var files = new List<(string ArchivePath, byte[] Data)>(480);
        (byte[] Header, byte[] Mips)? cachedBadge = null;
        (byte[] Header, byte[] Mips)? cachedLogo = null;

        foreach (var rawLine in layoutText.Split('\n'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrEmpty(line)) continue;

            var parts = line.Split('\t');
            var rel = parts[0];
            var kind = parts.Length > 1 ? parts[1] : "";
            var src = parts.Length > 2 ? parts[2] : "";

            byte[] data = kind switch
            {
                "copy" => resolver.ReadStockBytes(src),
                "ren" when rel.EndsWith(".tyretextures", StringComparison.OrdinalIgnoreCase) =>
                    BuildTyreTextures(archive, resolver, renamer, rel, src),
                "ren" => Transform(renamer, rel, resolver.ReadStockBytes(src)),
                "gen" => GenerateFile(archive, resolver, rel, ref cachedBadge, ref cachedLogo),
                _ => throw new InvalidDataException($"Type d’entrée inconnu '{kind}' pour '{rel}' dans donor_layout.tsv.")
            };

            files.Add((DonorCarPrefix + rel.Replace('/', '\\'), data));
        }

        var refmats = BuildRefmats(resolver);
        var elec = resolver.ReadStockBytes(StockElectronicsPath);

        if (report is not null)
        {
            foreach (var note in resolver.Resolutions)
                report($"Résolution stock dynamique : {note}");
        }

        return new BuiltDonor(files, refmats, elec, resolver.Resolutions);
    }

    public static void Write(
        BuiltDonor donor,
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(donor);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var fullOut = Path.GetFullPath(outputDirectory);
        var refmatsDir = Path.Combine(fullOut, "refmats");
        Directory.CreateDirectory(refmatsDir);

        var zipPath = Path.Combine(fullOut, DonorZipFileName);
        var tempZipPath = zipPath + ".part";

        try
        {
            using (var fileStream = new FileStream(
                tempZipPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 256 * 1024))
            using (var zip = new ZipArchive(fileStream, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var (archivePath, data) in donor.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = zip.CreateEntry(archivePath.Replace('\\', '/'), CompressionLevel.Fastest);
                    using var entryStream = entry.Open();
                    entryStream.Write(data);
                }
            }

            File.Move(tempZipPath, zipPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }

        foreach (var (fileName, data) in donor.Refmats)
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.WriteAllBytes(Path.Combine(refmatsDir, fileName), data);
        }

        var elecDir = Path.Combine(fullOut, "templates", "ks_audi_r8_lms_gt4_evo_mod_mech_1", "data");
        Directory.CreateDirectory(elecDir);
        File.WriteAllBytes(Path.Combine(elecDir, "ks_audi_r8_lms_gt4_evo_elec.carelectronics"), donor.ElectronicsTemplate);
    }

    // --------------------------------------------------- donor ID cloning --

    /// <summary>
    /// Clones a donor file's identifiers: replaces every <c>(From, To)</c> pair case-insensitively
    /// (longest <c>From</c> first) across all leaf payloads of a protobuf asset (rebuilding length varints)
    /// or directly in text files, leaving binary payloads (<c>.texturemips</c>, banks, fonts) untouched.
    /// </summary>
    public static byte[] RenameContent(string path, byte[] data, IReadOnlyList<(string From, string To)> pairs)
    {
        var low = path.ToLowerInvariant();
        if (pairs.Count == 0 || BinaryExtensions.Any(ext => low.EndsWith(ext, StringComparison.Ordinal)))
            return (byte[])data.Clone();

        var (regex, map) = BuildPairReplacer(pairs);
        byte[] ReplaceBlob(byte[] bytes) => ApplyByteRegex(bytes, regex, match =>
            map.TryGetValue(ToAsciiLower(match.Value), out var target) ? target : match.Value);

        if (!TextExtensions.Any(ext => low.EndsWith(ext, StringComparison.Ordinal)))
        {
            if (ProtobufWire.TryParseAssetTree(data, out var tree))
            {
                ProtobufWire.MapLeafPayloads(tree, ReplaceBlob);
                return ProtobufWire.Serialize(tree);
            }

            if (pairs.All(static pair => pair.From.Length == pair.To.Length))
                return ReplaceBlob(data);

            return (byte[])data.Clone();
        }

        return ReplaceBlob(data);
    }

    public static string RenamePath(string path, IReadOnlyList<(string From, string To)> pairs)
    {
        if (pairs.Count == 0) return path;
        var (regex, map) = BuildPairReplacer(pairs);
        return regex.Replace(path, match =>
            map.TryGetValue(ToAsciiLower(match.Value), out var target) ? target : match.Value);
    }

    // -------------------------------------- dynamic stock path resolution --

    /// <summary>
    /// Resolves stock paths in <c>content.kspkg</c> with a 3-tier fallback rule when game updates
    /// (such as EVO 0.10+) append load-index suffixes to stock tyres:
    /// <list type="number">
    ///   <item><b>Exact match</b>: direct case-insensitive binary search on the 64-bit FNV-1a table.</item>
    ///   <item><b>Same folder &amp; stem + load-index / variant suffix</b>: matches <c>&lt;stem&gt;_li&lt;digits&gt;&lt;ext&gt;</c>
    ///   first (e.g. <c>eco_215_35_18.tyre</c> → <c>eco_215_35_18_li84.tyre</c>), then any <c>&lt;stem&gt;_*&lt;ext&gt;</c>
    ///   in the same folder, ordered deterministically.</item>
    ///   <item><b>Closest dimension in the same compound family</b>: for <c>.tyre</c> files matching
    ///   <c>&lt;family&gt;_&lt;width&gt;_&lt;aspect&gt;_&lt;rim&gt;</c>, picks the tyre in the same family folder
    ///   minimising <c>|rim - targetRim| * 100 + |width - targetWidth| + |aspect - targetAspect|</c>.</item>
    /// </list>
    /// </summary>
    private sealed class StockPathResolver(KspkgArchive archive)
    {
        private static readonly Regex LoadIndexSuffixPattern = new(@"^_li\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex TyreStemPattern = new(@"^([a-z0-9]+)_(\d+)_(\d+)_(\d+)(?:_.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private Dictionary<string, List<KspkgEntry>>? _entriesByDirectory;
        private readonly Dictionary<string, KspkgEntry> _resolvedCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _resolutions = [];

        public IReadOnlyList<string> Resolutions => _resolutions;

        public byte[] ReadStockBytes(string requestedPath)
        {
            var entry = Resolve(requestedPath, recordResolution: true);
            return archive.ReadEntryBytes(entry);
        }

        public bool TryResolve(string requestedPath, out KspkgEntry entry, bool recordResolution)
        {
            var normalized = KspkgArchive.NormalizeArchivePath(requestedPath);
            if (archive.TryGetEntry(normalized, out entry) && !entry.IsDirectory)
                return true;

            if (_resolvedCache.TryGetValue(normalized, out entry))
                return true;

            var lastSep = normalized.LastIndexOf('\\');
            var directory = lastSep >= 0 ? normalized[..lastSep] : "";
            var fileName = lastSep >= 0 ? normalized[(lastSep + 1)..] : normalized;
            var ext = Path.GetExtension(fileName);
            var stem = Path.GetFileNameWithoutExtension(fileName);

            var byDir = EnsureDirectoryIndex();
            if (!byDir.TryGetValue(directory, out var folderEntries))
            {
                entry = default;
                return false;
            }

            var sameExt = folderEntries
                .Where(candidate => Path.GetExtension(candidate.Path).Equals(ext, StringComparison.OrdinalIgnoreCase))
                .ToList();

            // Tier 2A & 2B: exact stem + underscore suffix (prioritising _li<digits> load-index suffix)
            var prefix = stem + "_";
            var suffixMatches = sameExt
                .Select(candidate => (Entry: candidate, Stem: Path.GetFileNameWithoutExtension(candidate.Path)))
                .Where(item => item.Stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => LoadIndexSuffixPattern.IsMatch(item.Stem[stem.Length..]) ? 0 : 1)
                .ThenBy(item => item.Entry.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (suffixMatches.Count > 0)
            {
                entry = suffixMatches[0].Entry;
                CacheResolution(normalized, entry, recordResolution);
                return true;
            }

            // Tier 3: closest tyre size within the same compound family directory
            if (ext.Equals(".tyre", StringComparison.OrdinalIgnoreCase))
            {
                var targetMatch = TyreStemPattern.Match(stem);
                if (targetMatch.Success)
                {
                    var family = targetMatch.Groups[1].Value;
                    var width = int.Parse(targetMatch.Groups[2].Value);
                    var aspect = int.Parse(targetMatch.Groups[3].Value);
                    var rim = int.Parse(targetMatch.Groups[4].Value);

                    var geometricBest = sameExt
                        .Select(candidate => (Entry: candidate, Match: TyreStemPattern.Match(Path.GetFileNameWithoutExtension(candidate.Path))))
                        .Where(item => item.Match.Success && item.Match.Groups[1].Value.Equals(family, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(item =>
                        {
                            var candWidth = int.Parse(item.Match.Groups[2].Value);
                            var candAspect = int.Parse(item.Match.Groups[3].Value);
                            var candRim = int.Parse(item.Match.Groups[4].Value);
                            return Math.Abs(candRim - rim) * 100 + Math.Abs(candWidth - width) + Math.Abs(candAspect - aspect);
                        })
                        .ThenBy(item => item.Entry.Path, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();

                    if (geometricBest.Match is { Success: true })
                    {
                        entry = geometricBest.Entry;
                        CacheResolution(normalized, entry, recordResolution);
                        return true;
                    }
                }
            }

            entry = default;
            return false;
        }

        public KspkgEntry Resolve(string requestedPath, bool recordResolution)
        {
            if (TryResolve(requestedPath, out var entry, recordResolution))
                return entry;

            throw new FileNotFoundException(
                $"content.kspkg ne contient pas '{requestedPath}' (ni aucun équivalent dynamique compatible).",
                requestedPath);
        }

        private void CacheResolution(string requestedNormalized, KspkgEntry resolved, bool record)
        {
            if (_resolvedCache.TryAdd(requestedNormalized, resolved) && record)
            {
                _resolutions.Add($"{requestedNormalized} -> {resolved.Path}");
            }
        }

        private Dictionary<string, List<KspkgEntry>> EnsureDirectoryIndex()
        {
            if (_entriesByDirectory is not null) return _entriesByDirectory;

            var index = new Dictionary<string, List<KspkgEntry>>(StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in archive.FileEntries)
            {
                var sep = candidate.Path.LastIndexOf('\\');
                var dir = sep >= 0 ? candidate.Path[..sep] : "";
                if (!index.TryGetValue(dir, out var list))
                {
                    list = [];
                    index[dir] = list;
                }
                list.Add(candidate);
            }

            _entriesByDirectory = index;
            return index;
        }
    }

    // -------------------------------------------------- renaming & post() --

    private sealed class Renamer
    {
        private readonly Dictionary<string, string> _localMap;
        private readonly Regex _localRegex;
        private readonly Regex _texturesRegex;
        private readonly Regex _presetsRegex;
        private readonly Regex _dataRegex;

        public Renamer(string localTsv, StockPathResolver resolver)
        {
            _localMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rawLine in localTsv.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (string.IsNullOrEmpty(line)) continue;
                var tab = line.IndexOf('\t');
                if (tab <= 0) continue;

                var stockKey = line[..tab];
                var donorTarget = line[(tab + 1)..];
                _localMap[ToAsciiLower(stockKey)] = donorTarget;

                // If a stock asset in donor_local.tsv (such as eco_215_35_18.tyre) was renamed in EVO 0.10+
                // (e.g. eco_215_35_18_li84.tyre), map the resolved stock path to the car-local donor copy too.
                if (resolver.TryResolve(stockKey, out var resolved, recordResolution: false)
                    && !resolved.Path.Equals(stockKey, StringComparison.OrdinalIgnoreCase))
                {
                    _localMap[ToAsciiLower(resolved.Path)] = donorTarget;
                }
            }

            var orderedKeys = _localMap.Keys
                .OrderByDescending(static key => key.Length)
                .ThenBy(static key => key, StringComparer.Ordinal)
                .Select(Regex.Escape);

            _localRegex = new Regex(
                string.Join("|", orderedKeys),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

            _texturesRegex = new Regex(
                @"content\\cars\\ks_abarth_695_biposto\\textures\\",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

            _presetsRegex = new Regex(
                @"(preset|design|rim|tyres|rimdesign)_695b",
                RegexOptions.CultureInvariant | RegexOptions.Compiled);

            _dataRegex = new Regex(
                @"content\\cars\\ks_modded_car\\data\\[\x21-\x7e]*",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        }

        public byte[] Ren(byte[] bytes, bool lowerDataPaths)
        {
            if (bytes.Length == 0) return bytes;

            // Sound stays on the stock Abarth banks until the sound stage replaces it.
            if (bytes.AsSpan().StartsWith("event:/"u8) || bytes.AsSpan().StartsWith(@"content\sfx\"u8))
                return (byte[])bytes.Clone();

            // Kunos's actor names its own driver animations "abarth_965_..."
            var updated = ReplaceBytes(bytes, "abarth_965_biposto_driver_"u8, "abarth_695_biposto_driver_"u8);

            updated = ApplyByteRegex(updated, _localRegex, match =>
                _localMap.TryGetValue(ToAsciiLower(match.Value), out var mapped) ? mapped : match.Value);

            updated = ApplyByteRegex(updated, _texturesRegex, static _ => @"content\cars\ks_modded_car\texture\");
            updated = ReplaceBytes(updated, "ks_abarth_695_biposto"u8, "ks_modded_car"u8);
            updated = ReplaceBytes(updated, "abarth_695_biposto"u8, "modded_car"u8);
            updated = ApplyByteRegex(updated, _presetsRegex, static match => match.Groups[1].Value + "_modded_car");

            if (!lowerDataPaths)
                return updated;

            return ApplyByteRegex(updated, _dataRegex, static match => ToAsciiLower(match.Value));
        }
    }

    private static byte[] Transform(Renamer renamer, string rel, byte[] data)
    {
        var low = rel.ToLowerInvariant();
        if (BinaryExtensions.Any(ext => low.EndsWith(ext, StringComparison.Ordinal)))
            return data;

        if (!TextExtensions.Any(ext => low.EndsWith(ext, StringComparison.Ordinal))
            && ProtobufWire.TryParseAssetTree(data, out var tree))
        {
            var lowerDataPaths = !low.EndsWith(".carfinalstate", StringComparison.Ordinal);
            ProtobufWire.MapLeafPayloads(tree, payload => renamer.Ren(payload, lowerDataPaths));
            PostEdit(rel, tree);
            return ProtobufWire.Serialize(tree);
        }

        return renamer.Ren(data, lowerDataPaths: true);
    }

    private static byte[] BuildTyreTextures(
        KspkgArchive archive,
        StockPathResolver resolver,
        Renamer renamer,
        string rel,
        string src)
    {
        var transformed = Transform(renamer, rel, resolver.ReadStockBytes(src));
        var tree = ProtobufWire.ParseAssetTree(transformed);
        var road2 = ProtobufWire.ParseAssetTree(archive.ReadEntryBytes(StockTyreRoad2Path));

        ProtobufWire.SetString(tree, 2, "Generic Tyre");
        ProtobufWire.SetString(tree, 102, "modded_brand");
        ProtobufWire.Remove(tree, 4);
        tree.AddRange(road2.Where(static field => field.Number == 4));
        return ProtobufWire.Serialize(tree);
    }

    /// <summary>Deterministic post-rename edits matching the Kunos SDK sample mod (<c>donor.rs::post</c>).</summary>
    private static void PostEdit(string rel, List<ProtoField> tree)
    {
        var low = rel.ToLowerInvariant();

        if (low.EndsWith(".mechanicalcarpreset", StringComparison.Ordinal)
            || low.EndsWith(".visualcarpreset", StringComparison.Ordinal))
        {
            ProtobufWire.SetString(tree, 1, "modded_brand");
            RenameFieldStrings(tree, 2, NeutralName);
            if (low.EndsWith(".visualcarpreset", StringComparison.Ordinal))
            {
                ProtobufWire.Remove(tree, 19);
            }
            else
            {
                ProtobufWire.SetVarint(tree, 7, 5001);
                ProtobufWire.SetBytes(tree, 19, []);
            }
        }

        if (low.EndsWith(".oemmultilayercolor", StringComparison.Ordinal))
        {
            RenameFieldStrings(tree, 2, NeutralName);
        }

        if (low.EndsWith(".design", StringComparison.Ordinal) || low.EndsWith(".rimmesh", StringComparison.Ordinal))
        {
            ProtobufWire.SetString(tree, 102, "modded_brand");
        }

        if (low.EndsWith(".rimmesh", StringComparison.Ordinal))
        {
            RenameFieldStrings(tree, 11, static bytes => ReplaceBytes(bytes, " Biposto"u8, []));
        }

        if (low.EndsWith(".design", StringComparison.Ordinal))
        {
            foreach (var section in ProtobufWire.GetMessages(tree, 3))
            {
                var isExtCaliper = section.Any(static field =>
                    field.Number == 1 && field.IsText && field.Payload.AsSpan().SequenceEqual("EXT_CALIPER"u8));
                if (!isExtCaliper) continue;

                foreach (var c in ProtobufWire.GetMessages(section, 6))
                {
                    foreach (var f in ProtobufWire.GetMessages(c, 1))
                        ProtobufWire.Remove(f, 12);
                }
            }
        }

        if (low.EndsWith(".compatibletyres", StringComparison.Ordinal))
        {
            var idMap = new List<(ulong OldId, ulong NewId)>();
            foreach (var compound in ProtobufWire.GetMessages(tree, 2))
            {
                foreach (var field in compound)
                {
                    if (field.Number == 1 && field.WireType == 0)
                    {
                        var oldId = field.AsUInt64();
                        var newId = 5001UL + (ulong)idMap.Count;
                        idMap.Add((oldId, newId));
                        field.SetVarint(newId);
                    }
                }
            }

            foreach (var entry in ProtobufWire.GetMessages(tree, 3))
            {
                foreach (var field in entry)
                {
                    if (field.Number == 1 && field.WireType == 0)
                    {
                        var oldId = field.AsUInt64();
                        var mapped = idMap.FirstOrDefault(pair => pair.OldId == oldId);
                        if (mapped.NewId != 0)
                            field.SetVarint(mapped.NewId);
                    }
                }
                ProtobufWire.SetString(entry, 2, $@"{DonorCarPrefix}texture\tyre\tyre_road_1.tyretextures");
            }

            var trailingF1 = tree.Where(static field => field.Number == 1).ToList();
            ProtobufWire.Remove(tree, 1);
            tree.AddRange(trailingF1);
        }

        if (low is "data/cardata.car" or @"data\cardata.car")
        {
            foreach (var c in ProtobufWire.GetMessages(tree, 1))
                ProtobufWire.SetString(c, 2, "Modded Car");

            ProtobufWire.SetString(tree, 202, "Modded Car");

            string[] perfModes = ["SPORT", "NORMAL"];
            var modeIndex = 0;
            foreach (var mode in ProtobufWire.GetMessages(tree, 30))
            {
                if (modeIndex >= perfModes.Length) break;
                ProtobufWire.SetString(mode, 11, perfModes[modeIndex++]);
            }

            foreach (var m in ProtobufWire.GetMessages(tree, 4))
                ProtobufWire.Remove(m, 4);

            foreach (var x in ProtobufWire.GetMessages(tree, 25))
            {
                foreach (var m in ProtobufWire.GetMessages(x, 4))
                    ProtobufWire.Remove(m, 4);
            }
        }

        if (low.EndsWith(".carengine", StringComparison.Ordinal))
        {
            ProtobufWire.Remove(tree, 4);
        }

        if (low.EndsWith(".clutch", StringComparison.Ordinal))
        {
            foreach (var m in ProtobufWire.GetMessages(tree, 4))
                ProtobufWire.Remove(m, 4);
        }

        if (low.EndsWith(".actor", StringComparison.Ordinal))
        {
            foreach (var a in ProtobufWire.GetMessages(tree, 103))
                ProtobufWire.Remove(a, 510);
        }
    }

    private static void RenameFieldStrings(List<ProtoField> tree, int fieldNumber, Func<byte[], byte[]> transform)
    {
        foreach (var field in tree)
        {
            if (field.Number == fieldNumber && field.WireType == 2 && field.Children is null && field.IsText)
                field.Payload = transform(field.Payload);
        }
    }

    private static byte[] NeutralName(byte[] bytes)
    {
        ReadOnlySpan<byte> bipostoPrefix = "695 Biposto "u8;
        ReadOnlySpan<byte> abarthPrefix = "Abarth "u8;
        ReadOnlySpan<byte> rest;

        if (bytes.AsSpan().StartsWith(bipostoPrefix))
            rest = bytes.AsSpan(bipostoPrefix.Length);
        else if (bytes.AsSpan().StartsWith(abarthPrefix))
            rest = bytes.AsSpan(abarthPrefix.Length);
        else
            return bytes;

        ReadOnlySpan<byte> neutralPrefix = "modded_car "u8;
        var output = new byte[neutralPrefix.Length + rest.Length];
        neutralPrefix.CopyTo(output);
        for (var i = 0; i < rest.Length; i++)
        {
            var c = rest[i];
            output[neutralPrefix.Length + i] = c is >= (byte)'A' and <= (byte)'Z' ? (byte)(c + 32) : c;
        }
        return output;
    }

    // --------------------------------------------------- generated files --

    private static byte[] GenerateFile(
        KspkgArchive archive,
        StockPathResolver resolver,
        string rel,
        ref (byte[] Header, byte[] Mips)? cachedBadge,
        ref (byte[] Header, byte[] Mips)? cachedLogo)
    {
        return rel switch
        {
            "ks_modded_car.moddedcarcontent" => BuildModdedCarContent(),
            "uiresources/localization/en.loc" => "Modded car general description.\r\n"u8.ToArray(),
            "uiresources/localization/setup.en.loc" => "Modded car setup description."u8.ToArray(),
            "uiresources/localization/en.cars.loc" => BuildCarsLoc(Encoding.UTF8.GetString(resolver.ReadStockBytes(StockCarsLocPath))),
            _ when rel.StartsWith("uiresources/branding/oem/modded_brand/", StringComparison.Ordinal) =>
                GenerateBrandingTexture(rel, ref cachedBadge, ref cachedLogo),
            _ => throw new InvalidDataException($"Aucun générateur défini pour '{rel}'.")
        };
    }

    private static byte[] BuildModdedCarContent()
    {
        var tree = new List<ProtoField>
        {
            ProtoField.String(4, "Modded Car"),
            ProtoField.Varint(5, 2026),
            ProtoField.String(10, "modded_brand")
        };

        foreach (byte tag in (ReadOnlySpan<byte>)[0, 11, 21, 71])
        {
            tree.Add(ProtoField.Message(30, [ProtoField.Bytes(1, [tag])]));
        }

        return ProtobufWire.Serialize(tree);
    }

    private static byte[] BuildCarsLoc(string stockLoc)
    {
        var rows = new List<(string Key, string Value)>
        {
            ("brand_modded_brand", "Modded Brand"),
            ("design_1", "Design 1")
        };

        foreach (var rawLine in stockLoc.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var eq = line.IndexOf('=');
            if (eq < 0) continue;

            var k = line[..eq].Trim();
            var v = line[(eq + 1)..].Trim();

            string key;
            if (k.StartsWith("ks_abarth_695_biposto_", StringComparison.Ordinal))
            {
                key = "ks_modded_car_" + k["ks_abarth_695_biposto_".Length..].Replace("695_biposto", "modded_car", StringComparison.Ordinal);
            }
            else if (k.StartsWith("abarth_", StringComparison.Ordinal))
            {
                key = "modded_car_" + k["abarth_".Length..];
            }
            else if (k == "ultraleggera_biposto_rim")
            {
                key = k;
            }
            else
            {
                continue;
            }

            var val = key == "ks_modded_car_modded_car_base_preset" ? "Standard" : v;
            rows.Add((key, val));
        }

        // Stable sort by lowercased key (matching Rust's slice::sort_by_key) then case-insensitive dedup.
        var sorted = rows
            .OrderBy(static row => row.Key.ToLowerInvariant(), StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();
        string? previousKey = null;
        foreach (var (key, val) in sorted)
        {
            if (previousKey is not null && key.Equals(previousKey, StringComparison.OrdinalIgnoreCase))
                continue;

            previousKey = key;
            builder.Append(key).Append('=').Append(val).Append("\r\n");
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static byte[] GenerateBrandingTexture(
        string rel,
        ref (byte[] Header, byte[] Mips)? cachedBadge,
        ref (byte[] Header, byte[] Mips)? cachedLogo)
    {
        var isBadge = rel.Contains("/badge.", StringComparison.Ordinal);
        ref var cacheSlot = ref (isBadge ? ref cachedBadge : ref cachedLogo);
        cacheSlot ??= isBadge
            ? EncodeBrandTexture(1024, "badge.png")
            : EncodeBrandTexture(128, "logo.png");

        return rel.EndsWith(".texturemips", StringComparison.Ordinal)
            ? cacheSlot.Value.Mips
            : cacheSlot.Value.Header;
    }

    // ------------------------------------ neutral ring + BC7 Mode 6 mips --

    private static byte[] BuildBrandMarkRgba(int size)
    {
        var pixels = new byte[size * size * 4];
        var center = size / 2.0f;
        var outerRadius = size * 0.46f;
        var innerRadius = size * 0.36f;

        for (var y = 0; y < size; y++)
        {
            var dy = y + 0.5f - center;
            for (var x = 0; x < size; x++)
            {
                var dx = x + 0.5f - center;
                var distance = MathF.Sqrt(dx * dx + dy * dy);
                var alpha = Math.Clamp(outerRadius - distance, 0.0f, 1.0f) * Math.Clamp(distance - innerRadius, 0.0f, 1.0f);
                var offset = (y * size + x) * 4;
                pixels[offset] = 230;
                pixels[offset + 1] = 230;
                pixels[offset + 2] = 230;
                pixels[offset + 3] = (byte)MathF.Round(alpha * 255.0f, MidpointRounding.AwayFromZero);
            }
        }
        return pixels;
    }

    private static (byte[] Header, byte[] Mips) EncodeBrandTexture(int size, string sourceName)
    {
        const int TilePixels = 256;
        const int PageRowPitchBytes = (TilePixels / 4) * 16; // 64 BC7 blocks * 16 B = 1024 B
        const int PageBytes = (TilePixels / 4) * PageRowPitchBytes; // 64 rows * 1024 B = 65536 B

        // Build full RGBA mipmap chain down to 1x1
        var mips = new List<(int Width, int Height, byte[] Pixels)>();
        var currentW = size;
        var currentH = size;
        var currentPx = BuildBrandMarkRgba(size);
        mips.Add((currentW, currentH, currentPx));

        while (currentW > 1 || currentH > 1)
        {
            var nextW = Math.Max(1, currentW >> 1);
            var nextH = Math.Max(1, currentH >> 1);
            var nextPx = DownsampleBox2x2(currentPx, currentW, currentH, nextW, nextH);
            mips.Add((nextW, nextH, nextPx));
            currentW = nextW;
            currentH = nextH;
            currentPx = nextPx;
        }

        var pageStarts = new int[mips.Count];
        var pageCounts = new int[mips.Count];
        var totalPages = 0;
        for (var i = 0; i < mips.Count; i++)
        {
            var tilesX = Math.Max(1, (mips[i].Width + TilePixels - 1) / TilePixels);
            var tilesY = Math.Max(1, (mips[i].Height + TilePixels - 1) / TilePixels);
            pageStarts[i] = totalPages;
            pageCounts[i] = tilesX * tilesY;
            totalPages += pageCounts[i];
        }

        // Precompute the 16-byte BC7 Mode 6 block for transparent (230, 230, 230, 0)
        Span<byte> transparentPixels = stackalloc byte[16 * 4];
        for (var k = 0; k < 16; k++)
        {
            transparentPixels[k * 4] = 230;
            transparentPixels[k * 4 + 1] = 230;
            transparentPixels[k * 4 + 2] = 230;
            transparentPixels[k * 4 + 3] = 0;
        }
        Span<byte> transparentBc7Block = stackalloc byte[16];
        EncodeBc7Mode6Block(transparentPixels, transparentBc7Block);

        var mipsBuffer = new byte[totalPages * PageBytes];
        Span<byte> blockRgba = stackalloc byte[16 * 4];

        for (var mipIndex = 0; mipIndex < mips.Count; mipIndex++)
        {
            var (mipW, mipH, mipPx) = mips[mipIndex];
            var tilesX = Math.Max(1, (mipW + TilePixels - 1) / TilePixels);
            var tilesY = Math.Max(1, (mipH + TilePixels - 1) / TilePixels);
            var startPage = pageStarts[mipIndex];

            for (var ty = 0; ty < tilesY; ty++)
            {
                for (var tx = 0; tx < tilesX; tx++)
                {
                    var pageIndex = startPage + ty * tilesX + tx;
                    var pageSpan = mipsBuffer.AsSpan(pageIndex * PageBytes, PageBytes);

                    var tilePixelW = Math.Min(TilePixels, mipW - tx * TilePixels);
                    var tilePixelH = Math.Min(TilePixels, mipH - ty * TilePixels);
                    var blocksW = Math.Max(1, (tilePixelW + 3) / 4);
                    var blocksH = Math.Max(1, (tilePixelH + 3) / 4);

                    for (var by = 0; by < blocksH; by++)
                    {
                        var rowOffset = by * PageRowPitchBytes;
                        for (var bx = 0; bx < blocksW; bx++)
                        {
                            var baseX = tx * TilePixels + bx * 4;
                            var baseY = ty * TilePixels + by * 4;
                            var allTransparent = true;

                            for (var py = 0; py < 4; py++)
                            {
                                var sy = Math.Min(baseY + py, mipH - 1);
                                for (var px = 0; px < 4; px++)
                                {
                                    var sx = Math.Min(baseX + px, mipW - 1);
                                    var srcIdx = (sy * mipW + sx) * 4;
                                    var dstIdx = (py * 4 + px) * 4;
                                    blockRgba[dstIdx] = mipPx[srcIdx];
                                    blockRgba[dstIdx + 1] = mipPx[srcIdx + 1];
                                    blockRgba[dstIdx + 2] = mipPx[srcIdx + 2];
                                    var a = mipPx[srcIdx + 3];
                                    blockRgba[dstIdx + 3] = a;
                                    if (a != 0) allTransparent = false;
                                }
                            }

                            var dstBlock = pageSpan.Slice(rowOffset + bx * 16, 16);
                            if (allTransparent)
                            {
                                transparentBc7Block.CopyTo(dstBlock);
                            }
                            else
                            {
                                EncodeBc7Mode6Block(blockRgba, dstBlock);
                            }
                        }
                    }
                }
            }
        }

        var header = BuildBc7TextureHeader(size, size, mips.Count, sourceName, pageStarts, pageCounts, totalPages, PageRowPitchBytes);
        return (header, mipsBuffer);
    }

    private static byte[] DownsampleBox2x2(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        for (var y = 0; y < dstH; y++)
        {
            var y0 = Math.Min(y * 2, srcH - 1);
            var y1 = Math.Min(y * 2 + 1, srcH - 1);
            for (var x = 0; x < dstW; x++)
            {
                var x0 = Math.Min(x * 2, srcW - 1);
                var x1 = Math.Min(x * 2 + 1, srcW - 1);

                var i00 = (y0 * srcW + x0) * 4;
                var i10 = (y0 * srcW + x1) * 4;
                var i01 = (y1 * srcW + x0) * 4;
                var i11 = (y1 * srcW + x1) * 4;
                var outIdx = (y * dstW + x) * 4;

                for (var c = 0; c < 4; c++)
                {
                    dst[outIdx + c] = (byte)((src[i00 + c] + src[i10 + c] + src[i01 + c] + src[i11 + c] + 2) >> 2);
                }
            }
        }
        return dst;
    }

    /// <summary>
    /// Encodes a 4x4 RGBA8 block (64 bytes) into a 16-byte Direct3D 11 BC7 Mode 6 block
    /// (7-bit RGBA endpoints + 1 p-bit per endpoint + sixteen 4-bit indices).
    /// </summary>
    private static void EncodeBc7Mode6Block(ReadOnlySpan<byte> rgba64, Span<byte> outBlock16)
    {
        byte minR = 255, minG = 255, minB = 255, minA = 255;
        byte maxR = 0, maxG = 0, maxB = 0, maxA = 0;

        for (var i = 0; i < 16; i++)
        {
            var r = rgba64[i * 4];
            var g = rgba64[i * 4 + 1];
            var b = rgba64[i * 4 + 2];
            var a = rgba64[i * 4 + 3];
            if (r < minR) minR = r; if (r > maxR) maxR = r;
            if (g < minG) minG = g; if (g > maxG) maxG = g;
            if (b < minB) minB = b; if (b > maxB) maxB = b;
            if (a < minA) minA = a; if (a > maxA) maxA = a;
        }

        var bestError = int.MaxValue;
        uint bestR0 = 0, bestG0 = 0, bestB0 = 0, bestA0 = 0, bestP0 = 0;
        uint bestR1 = 0, bestG1 = 0, bestB1 = 0, bestA1 = 0, bestP1 = 0;
        Span<byte> bestIndices = stackalloc byte[16];
        Span<byte> trialIndices = stackalloc byte[16];

        for (var p0 = 0; p0 <= 1; p0++)
        {
            var r0 = Math.Clamp((minR - p0 + 1) >> 1, 0, 127);
            var g0 = Math.Clamp((minG - p0 + 1) >> 1, 0, 127);
            var b0 = Math.Clamp((minB - p0 + 1) >> 1, 0, 127);
            var a0 = Math.Clamp((minA - p0 + 1) >> 1, 0, 127);

            var eR0 = (r0 << 1) | p0;
            var eG0 = (g0 << 1) | p0;
            var eB0 = (b0 << 1) | p0;
            var eA0 = (a0 << 1) | p0;

            for (var p1 = 0; p1 <= 1; p1++)
            {
                var r1 = Math.Clamp((maxR - p1 + 1) >> 1, 0, 127);
                var g1 = Math.Clamp((maxG - p1 + 1) >> 1, 0, 127);
                var b1 = Math.Clamp((maxB - p1 + 1) >> 1, 0, 127);
                var a1 = Math.Clamp((maxA - p1 + 1) >> 1, 0, 127);

                var eR1 = (r1 << 1) | p1;
                var eG1 = (g1 << 1) | p1;
                var eB1 = (b1 << 1) | p1;
                var eA1 = (a1 << 1) | p1;

                var totalError = 0;
                for (var k = 0; k < 16; k++)
                {
                    int pr = rgba64[k * 4], pg = rgba64[k * 4 + 1], pb = rgba64[k * 4 + 2], pa = rgba64[k * 4 + 3];
                    var bestPixelErr = int.MaxValue;
                    byte bestIdx = 0;

                    for (var idx = 0; idx < 16; idx++)
                    {
                        var w = Bc7Weights4[idx];
                        var ir = ((64 - w) * eR0 + w * eR1 + 32) >> 6;
                        var ig = ((64 - w) * eG0 + w * eG1 + 32) >> 6;
                        var ib = ((64 - w) * eB0 + w * eB1 + 32) >> 6;
                        var ia = ((64 - w) * eA0 + w * eA1 + 32) >> 6;
                        int dr = pr - ir, dg = pg - ig, db = pb - ib, da = pa - ia;
                        var err = dr * dr + dg * dg + db * db + da * da;
                        if (err < bestPixelErr)
                        {
                            bestPixelErr = err;
                            bestIdx = (byte)idx;
                            if (err == 0) break;
                        }
                    }

                    trialIndices[k] = bestIdx;
                    totalError += bestPixelErr;
                }

                if (totalError < bestError)
                {
                    bestError = totalError;
                    bestR0 = (uint)r0; bestG0 = (uint)g0; bestB0 = (uint)b0; bestA0 = (uint)a0; bestP0 = (uint)p0;
                    bestR1 = (uint)r1; bestG1 = (uint)g1; bestB1 = (uint)b1; bestA1 = (uint)a1; bestP1 = (uint)p1;
                    trialIndices.CopyTo(bestIndices);
                }
            }
        }

        // BC7 Mode 6 anchor index 0 must have MSB == 0 (<= 7); swap endpoints and invert weights if >= 8.
        if (bestIndices[0] >= 8)
        {
            (bestR0, bestR1) = (bestR1, bestR0);
            (bestG0, bestG1) = (bestG1, bestG0);
            (bestB0, bestB1) = (bestB1, bestB0);
            (bestA0, bestA1) = (bestA1, bestA0);
            (bestP0, bestP1) = (bestP1, bestP0);
            for (var k = 0; k < 16; k++)
                bestIndices[k] = (byte)(15 - bestIndices[k]);
        }

        ulong lo = 0x40UL
            | ((ulong)bestR0 << 7) | ((ulong)bestR1 << 14)
            | ((ulong)bestG0 << 21) | ((ulong)bestG1 << 28)
            | ((ulong)bestB0 << 35) | ((ulong)bestB1 << 42)
            | ((ulong)bestA0 << 49) | ((ulong)bestA1 << 56)
            | ((ulong)bestP0 << 63);

        ulong hi = (ulong)bestP1 | (((ulong)bestIndices[0] & 0x7UL) << 1);
        for (var k = 1; k < 16; k++)
            hi |= ((ulong)bestIndices[k] & 0xFUL) << (4 + (k - 1) * 4);

        BinaryPrimitives.WriteUInt64LittleEndian(outBlock16[..8], lo);
        BinaryPrimitives.WriteUInt64LittleEndian(outBlock16.Slice(8, 8), hi);
    }

    private static byte[] BuildBc7TextureHeader(
        int width,
        int height,
        int mipCount,
        string sourceName,
        int[] pageStarts,
        int[] pageCounts,
        int totalPages,
        int pageRowPitchBytes)
    {
        static byte[] PackVarints(IEnumerable<int> values)
        {
            using var ms = new MemoryStream();
            foreach (var v in values)
                ProtobufWire.WriteVarintTo(ms, (ulong)v);
            return ms.ToArray();
        }

        const ulong Bc7FormatId = 34; // 0x22 in EVO .texture schema

        var tree = new List<ProtoField>
        {
            ProtoField.Varint(1, (ulong)width),
            ProtoField.Varint(2, (ulong)height),
            ProtoField.Varint(3, (ulong)mipCount),
            ProtoField.Varint(4, Bc7FormatId),
            ProtoField.Varint(6, 1),
            ProtoField.Message(10,
            [
                ProtoField.String(1, sourceName),
                ProtoField.Varint(2, (ulong)width),
                ProtoField.Varint(3, (ulong)height),
                ProtoField.Varint(4, 1),
                ProtoField.Varint(5, 1),
                ProtoField.Varint(6, 5)
            ]),
            ProtoField.Message(11,
            [
                ProtoField.Varint(9, 1),
                ProtoField.Fixed32(11, 0.5f)
            ]),
            ProtoField.Message(12,
            [
                ProtoField.Varint(1, 256),
                ProtoField.Varint(2, 256),
                ProtoField.Varint(3, 1),
                ProtoField.Bytes(4, PackVarints(pageStarts)),
                ProtoField.Bytes(5, PackVarints(pageCounts)),
                ProtoField.Bytes(7, PackVarints(Enumerable.Repeat(pageRowPitchBytes, totalPages)))
            ]),
            ProtoField.Varint(13, 1) // sRGB = true
        };

        return ProtobufWire.Serialize(tree);
    }

    // --------------------------------------------------------- refmats --

    public static List<ProtoField> BareMaterial(ReadOnlySpan<byte> stockMaterialBytes)
    {
        var mat = ProtobufWire.ParseAssetTree(stockMaterialBytes);
        ProtobufWire.Remove(mat, 20);
        ProtobufWire.Remove(mat, 22);

        var slotNames = ProtobufWire.GetMessages(mat, 5)
            .Select(static sub => ProtobufWire.GetString(sub, 1))
            .Where(static name => !string.IsNullOrEmpty(name))
            .Cast<string>()
            .ToList();

        foreach (var slot in slotNames)
            SetMaterialSlot(mat, slot, "");

        string[] extraLayerPrefixes = ["Red_", "Green_", "Blue_", "Scuff_", "Detail_", "Dirt_"];
        var propNames = ProtobufWire.GetMessages(mat, 4)
            .Select(static sub => ProtobufWire.GetString(sub, 1))
            .Where(static name => !string.IsNullOrEmpty(name))
            .Cast<string>()
            .ToList();

        foreach (var prop in propNames)
        {
            var isLayerEnable = extraLayerPrefixes.Any(prefix => prop.StartsWith(prefix, StringComparison.Ordinal))
                && prop.EndsWith("_Enable", StringComparison.Ordinal);

            if ((prop.Contains("Has", StringComparison.Ordinal) && prop.EndsWith("Map", StringComparison.Ordinal))
                || isLayerEnable
                || prop == "Splatmap_UseConstant")
            {
                SetMaterialProp(mat, prop, Off);
            }
        }

        return mat;
    }

    public static List<ProtoField> PlainMaterial(ReadOnlySpan<byte> stockMaterialBytes)
    {
        var mat = BareMaterial(stockMaterialBytes);
        ApplyMaterialSwitches(mat, SingleLayerSwitches);
        return mat;
    }

    public static void SetMaterialSlot(List<ProtoField> material, string slotName, string texturePath)
    {
        var valueField = string.IsNullOrEmpty(texturePath)
            ? ProtoField.Message(2, [])
            : ProtoField.Message(2, [ProtoField.String(2, texturePath)]);

        foreach (var sub in ProtobufWire.GetMessages(material, 5))
        {
            if (ProtobufWire.GetString(sub, 1) == slotName)
            {
                ProtobufWire.Set(sub, valueField);
                return;
            }
        }

        material.Add(ProtoField.Message(5, [ProtoField.String(1, slotName), valueField]));
    }

    public static void SetMaterialProp(List<ProtoField> material, string propName, ReadOnlySpan<float> values)
    {
        ProtoField valueField;
        if (values.Length == 1)
        {
            var inner = new List<ProtoField>();
            if (values[0] != 0.0f)
                inner.Add(ProtoField.Fixed32(1, values[0]));
            valueField = ProtoField.Message(2, inner);
        }
        else if (values.Length is >= 2 and <= 4)
        {
            var components = new List<ProtoField>(values.Length);
            for (var i = 0; i < values.Length; i++)
            {
                if (values[i] != 0.0f)
                    components.Add(ProtoField.Fixed32(i + 1, values[i]));
            }
            valueField = ProtoField.Message(2, [ProtoField.Message(values.Length, components)]);
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(values), $"Arité de propriété matériau non prise en charge : {values.Length}.");
        }

        foreach (var sub in ProtobufWire.GetMessages(material, 4))
        {
            if (ProtobufWire.GetString(sub, 1) == propName)
            {
                ProtobufWire.Set(sub, valueField);
                return;
            }
        }

        material.Add(ProtoField.Message(4, [ProtoField.String(1, propName), valueField]));
    }

    private static void ApplyMaterialSwitches(List<ProtoField> material, IEnumerable<(string Name, float[] Values)> switches)
    {
        foreach (var (name, values) in switches)
            SetMaterialProp(material, name, values);
    }

    private static IReadOnlyList<(string FileName, byte[] Data)> BuildRefmats(StockPathResolver resolver)
    {
        byte[] ReadStockMaterial(string name) => resolver.ReadStockBytes($@"{StockCarPrefix}materials\{name}");

        var simple = BareMaterial(ReadStockMaterial("ext_mech_blanking.material"));
        ApplyMaterialSwitches(simple, SingleLayerSwitches);

        var multi = ProtobufWire.CloneTree(simple);
        ApplyMaterialSwitches(multi, MultiMapSwitches);

        var led = BareMaterial(ReadStockMaterial("int_decals.material"));
        ApplyMaterialSwitches(led, EmissiveSwitches);

        var emi = BareMaterial(ReadStockMaterial("int_elec_blanking.material"));
        ApplyMaterialSwitches(emi, EmissiveSwitches);

        return
        [
            ("simple_refmat.material", ProtobufWire.Serialize(simple)),
            ("multimap_usedet_refmat.material", ProtobufWire.Serialize(multi)),
            ("led_refmat.material", ProtobufWire.Serialize(led)),
            ("emi_refmat.material", ProtobufWire.Serialize(emi))
        ];
    }

    // --------------------------------------------------- byte utilities --

    private static string ReadEmbeddedText(string logicalName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException($"Ressource embarquée introuvable : '{logicalName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static (Regex Pattern, Dictionary<string, string> Map) BuildPairReplacer(IReadOnlyList<(string From, string To)> pairs)
    {
        var map = new Dictionary<string, string>(pairs.Count, StringComparer.Ordinal);
        foreach (var (from, to) in pairs)
            map[ToAsciiLower(from)] = to;

        var orderedKeys = pairs
            .Select(static pair => pair.From)
            .OrderByDescending(static key => key.Length)
            .ThenBy(static key => key, StringComparer.Ordinal)
            .Select(Regex.Escape);

        var regex = new Regex(
            string.Join("|", orderedKeys),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        return (regex, map);
    }

    /// <summary>
    /// Runs an ASCII regex over arbitrary byte slices using Latin-1 (ISO-8859-1) 1:1 byte-to-char mapping
    /// so non-UTF-8 binary chunks inside leaf protobuf payloads round-trip without byte corruption.
    /// </summary>
    private static byte[] ApplyByteRegex(byte[] input, Regex regex, MatchEvaluator evaluator)
    {
        var text = Encoding.Latin1.GetString(input);
        if (!regex.IsMatch(text))
            return input;

        var replaced = regex.Replace(text, evaluator);
        return Encoding.Latin1.GetBytes(replaced);
    }

    private static byte[] ReplaceBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle, ReadOnlySpan<byte> replacement)
    {
        if (needle.IsEmpty || haystack.Length < needle.Length)
            return haystack.ToArray();

        var first = haystack.IndexOf(needle);
        if (first < 0)
            return haystack.ToArray();

        using var output = new MemoryStream(haystack.Length);
        var remaining = haystack;
        while (true)
        {
            var pos = remaining.IndexOf(needle);
            if (pos < 0)
            {
                output.Write(remaining);
                break;
            }
            output.Write(remaining[..pos]);
            output.Write(replacement);
            remaining = remaining[(pos + needle.Length)..];
        }
        return output.ToArray();
    }

    private static string ToAsciiLower(string value)
    {
        return string.Create(value.Length, value, static (span, src) =>
        {
            for (var i = 0; i < src.Length; i++)
            {
                var c = src[i];
                span[i] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
            }
        });
    }
}
