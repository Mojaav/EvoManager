using System.IO;

namespace EvoManager.Services;

public sealed class TargetPathStore
{
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EvoManager",
        "target-path.txt");

    public string? Load()
    {
        if (!File.Exists(_settingsPath)) return null;
        var path = File.ReadAllText(_settingsPath).Trim();
        return Directory.Exists(path) ? Path.GetFullPath(path) : null;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, Path.GetFullPath(path));
    }
}
