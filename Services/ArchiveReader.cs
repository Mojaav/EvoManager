using System.IO;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace EvoManager.Services;

public sealed record ArchiveEntryInfo(string Key, string Name, long Length, bool IsDirectory, IArchiveEntry Source);

/// <summary>Reads any supported archive (ZIP, RAR, 7z, TAR) through SharpCompress.</summary>
public sealed class ArchiveContents : IDisposable
{
    private readonly IArchive _archive;

    private ArchiveContents(IArchive archive)
    {
        _archive = archive;
        Entries = archive.Entries
            .Select(entry => new ArchiveEntryInfo(
                entry.Key ?? "",
                Path.GetFileName(entry.Key ?? ""),
                entry.Size,
                entry.IsDirectory,
                entry))
            .Where(entry => !string.IsNullOrEmpty(entry.Key))
            .ToList();
    }

    public IReadOnlyList<ArchiveEntryInfo> Entries { get; }

    public static ArchiveContents Open(string path) => new(ArchiveFactory.OpenArchive(path));

    public Stream OpenEntry(ArchiveEntryInfo entry) => entry.Source.OpenEntryStream();

    public void Dispose() => _archive.Dispose();
}

public static class ArchiveFormats
{
    private static readonly string[] Extensions = [".zip", ".rar", ".7z"];

    public static bool IsArchive(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static bool IsPackage(string path) =>
        Path.GetExtension(path).Equals(".kspkg", StringComparison.OrdinalIgnoreCase);

    public static bool IsSupported(string path) => IsArchive(path) || IsPackage(path);

    public static string DialogFilter =>
        "Contenus EVO (*.zip;*.rar;*.7z;*.kspkg)|*.zip;*.rar;*.7z;*.kspkg|" +
        "Archives (*.zip;*.rar;*.7z)|*.zip;*.rar;*.7z|" +
        "Packages EVO (*.kspkg)|*.kspkg";
}
