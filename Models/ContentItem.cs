namespace EvoManager.Models;

public sealed class ContentItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Category { get; set; } = "Mod";
    public string Version { get; set; } = "1.0";
    public string Author { get; set; } = "Inconnu";
    public string ArchivePath { get; set; } = "";
    public string ArchiveFileName { get; set; } = "";
    public DateTime ImportedAt { get; set; } = DateTime.Now;
    public string? InstalledRoot { get; set; }
    public List<InstalledFile> InstalledFiles { get; set; } = [];
    public bool IsInstalled => InstalledFiles.Count > 0;
}

public sealed class InstalledFile
{
    public string RelativePath { get; set; } = "";
    public string Sha256 { get; set; } = "";
}
