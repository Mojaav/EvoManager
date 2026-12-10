using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using EvoManager.Models;

namespace EvoManager.Services;

public sealed class ContentLibrary
{
    private readonly string _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EvoManager");
    private readonly string _archiveDirectory;
    private readonly string _databasePath;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public ContentLibrary()
    {
        _archiveDirectory = Path.Combine(_root, "Archives");
        _databasePath = Path.Combine(_root, "library.json");
        Directory.CreateDirectory(_archiveDirectory);
    }

    public List<ContentItem> Load()
    {
        if (!File.Exists(_databasePath)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<ContentItem>>(File.ReadAllText(_databasePath), JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            throw new InvalidDataException($"Le catalogue local est illisible : {_databasePath}");
        }
    }

    public void Save(IReadOnlyCollection<ContentItem> items)
    {
        Directory.CreateDirectory(_root);
        var temporaryPath = _databasePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(items, JsonOptions));
        File.Move(temporaryPath, _databasePath, true);
    }

    public ContentItem Import(string sourcePath, string name, string category, string version, string author)
    {
        using (var archive = ZipFile.OpenRead(sourcePath))
        {
            ValidateArchive(archive);
        }

        var item = new ContentItem
        {
            Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(sourcePath) : name.Trim(),
            Category = category,
            Version = string.IsNullOrWhiteSpace(version) ? "1.0" : version.Trim(),
            Author = string.IsNullOrWhiteSpace(author) ? "Inconnu" : author.Trim(),
            ArchivePath = Path.Combine(_archiveDirectory, $"{Guid.NewGuid():N}.zip")
        };
        File.Copy(sourcePath, item.ArchivePath);
        return item;
    }

    public int Install(ContentItem item, string destination)
    {
        if (!File.Exists(item.ArchivePath)) throw new FileNotFoundException("L’archive de ce contenu est introuvable.", item.ArchivePath);
        var root = Path.GetFullPath(destination);
        Directory.CreateDirectory(root);
        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var entriesToInstall = new List<(string EntryName, string Relative, string FullPath)>();

        using (var archive = ZipFile.OpenRead(item.ArchivePath))
        {
            ValidateArchive(archive);
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var relative = ValidateArchivePath(entry.FullName);
                var fullPath = Path.GetFullPath(Path.Combine(root, relative));
                if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Chemin d’archive refusé : {entry.FullName}");
                if (!seenPaths.Add(fullPath)) throw new InvalidDataException($"L’archive contient plusieurs fois le même chemin : {relative}");
                if (File.Exists(fullPath)) throw new IOException($"Installation annulée : le fichier existe déjà ({relative}). Aucun fichier n’a été remplacé.");
                EnsureNoReparsePoint(root, Path.GetDirectoryName(fullPath)!);
                entriesToInstall.Add((entry.FullName, relative, fullPath));
            }
        }

        if (entriesToInstall.Count == 0) throw new InvalidDataException("Aucun fichier installable n’a été trouvé dans cette archive.");
        var installed = new List<InstalledFile>();
        var createdPaths = new List<string>();
        try
        {
            using var archive = ZipFile.OpenRead(item.ArchivePath);
            foreach (var (entryName, relative, fullPath) in entriesToInstall)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                EnsureNoReparsePoint(root, Path.GetDirectoryName(fullPath)!);
                var entry = archive.GetEntry(entryName) ?? throw new InvalidDataException($"Entrée d’archive introuvable : {entryName}");
                using var input = entry.Open();
                using (var output = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    createdPaths.Add(fullPath);
                    input.CopyTo(output);
                    output.Flush();
                }
                installed.Add(new InstalledFile { RelativePath = relative, Sha256 = ComputeSha256(fullPath) });
            }
        }
        catch
        {
            foreach (var path in createdPaths)
                if (File.Exists(path)) File.Delete(path);
            throw;
        }

        item.InstalledRoot = root;
        item.InstalledFiles = installed;
        return installed.Count;
    }

    public (int Removed, int Changed) Uninstall(ContentItem item)
    {
        if (string.IsNullOrWhiteSpace(item.InstalledRoot)) throw new InvalidOperationException("Ce contenu n’a pas d’emplacement d’installation enregistré.");
        var root = Path.GetFullPath(item.InstalledRoot);
        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var removed = 0;
        var changed = 0;
        foreach (var file in item.InstalledFiles)
        {
            var path = Path.GetFullPath(Path.Combine(root, file.RelativePath));
            if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            EnsureNoReparsePoint(root, Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) continue;
            var currentHash = ComputeSha256(path);
            if (!string.Equals(currentHash, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                changed++;
                continue;
            }
            File.Delete(path);
            removed++;
            var directory = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(directory) && directory.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
                directory = Path.GetDirectoryName(directory);
            }
        }
        item.InstalledFiles.Clear();
        item.InstalledRoot = null;
        return (removed, changed);
    }

    public void Delete(ContentItem item)
    {
        if (File.Exists(item.ArchivePath)) File.Delete(item.ArchivePath);
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void ValidateArchive(ZipArchive archive)
    {
        const int maximumEntries = 10_000;
        const long maximumExpandedSize = 1L * 1024 * 1024 * 1024;
        if (archive.Entries.Count == 0) throw new InvalidDataException("Cette archive est vide.");
        if (archive.Entries.Count > maximumEntries) throw new InvalidDataException("Cette archive contient trop d’éléments (maximum 10 000).");

        long expandedSize = 0;
        foreach (var entry in archive.Entries)
        {
            ValidateArchivePath(entry.FullName);
            var unixFileType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixFileType == 0xA000) throw new InvalidDataException($"Les liens symboliques ne sont pas acceptés : {entry.FullName}");
            if (entry.Length > maximumExpandedSize - expandedSize)
                throw new InvalidDataException("La taille décompressée de l’archive dépasse la limite de 1 Gio.");
            expandedSize += entry.Length;
        }
    }

    private static string ValidateArchivePath(string archivePath)
    {
        var normalized = archivePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized) || normalized.Split(Path.DirectorySeparatorChar).Any(part => part == "..") || normalized.Contains(':'))
            throw new InvalidDataException($"Chemin d’archive non sécurisé : {archivePath}");
        return normalized;
    }

    private static void EnsureNoReparsePoint(string root, string directory)
    {
        var relative = Path.GetRelativePath(root, directory);
        var current = root;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Le dossier de destination est un lien système ; choisissez un dossier standard.");
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("L’installation a rencontré un lien système dans le dossier cible.");
        }
    }
}
