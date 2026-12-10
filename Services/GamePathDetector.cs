using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace EvoManager.Services;

public static class GamePathDetector
{
    private const string SteamAppId = "3058630";
    private static readonly Regex LibraryPathPattern = new(@"""path""\s+""((?:\\.|[^""])*)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex InstallDirectoryPattern = new(@"""installdir""\s+""((?:\\.|[^""])*)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Guid SavedGamesFolderId = new("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr memory);

    public static string GetModsDirectory()
    {
        var savedGames = GetSavedGamesDirectory();
        return Path.Combine(savedGames, "ACE", "mods");
    }

    private static string GetSavedGamesDirectory()
    {
        IntPtr path = IntPtr.Zero;
        try
        {
            var folderId = SavedGamesFolderId;
            if (SHGetKnownFolderPath(ref folderId, 0, IntPtr.Zero, out path) == 0 && path != IntPtr.Zero)
            {
                var value = Marshal.PtrToStringUni(path);
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        finally
        {
            if (path != IntPtr.Zero) CoTaskMemFree(path);
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games");
    }

    public static string? Detect()
    {
        foreach (var library in FindSteamLibraries())
        {
            var manifest = Path.Combine(library, "steamapps", $"appmanifest_{SteamAppId}.acf");
            if (!File.Exists(manifest)) continue;

            try
            {
                var text = File.ReadAllText(manifest);
                var match = InstallDirectoryPattern.Match(text);
                if (!match.Success) continue;

                var installDirectory = UnescapeVdf(match.Groups[1].Value);
                if (Path.IsPathRooted(installDirectory) || installDirectory.Split(['\\', '/']).Any(part => part == "..")) continue;

                var candidate = Path.GetFullPath(Path.Combine(library, "steamapps", "common", installDirectory));
                if (Directory.Exists(candidate)) return candidate;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return FindUninstallRegistryPath();
    }

    private static IEnumerable<string> FindSteamLibraries()
    {
        var roots = new List<string>();
        AddRoot(roots, ReadRegistryValue(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Valve\Steam", "SteamPath"));
        AddRoot(roots, ReadRegistryValue(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"));
        AddRoot(roots, ReadRegistryValue(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", "InstallPath"));
        AddRoot(roots, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"));
        AddRoot(roots, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam"));

        var libraries = new List<string>();
        foreach (var root in roots)
        {
            AddRoot(libraries, root);
            var libraryFolders = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(libraryFolders)) continue;

            try
            {
                foreach (Match match in LibraryPathPattern.Matches(File.ReadAllText(libraryFolders)))
                    AddRoot(libraries, UnescapeVdf(match.Groups[1].Value));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return libraries;
    }

    private static string? FindUninstallRegistryPath()
    {
        var uninstallKeys = new[]
        {
            (RegistryHive.CurrentUser, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32)
        };
        const string uninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        foreach (var (hive, view) in uninstallKeys)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstallKey = baseKey.OpenSubKey(uninstallPath);
                if (uninstallKey is null) continue;

                foreach (var subKeyName in uninstallKey.GetSubKeyNames())
                {
                    using var appKey = uninstallKey.OpenSubKey(subKeyName);
                    var displayName = appKey?.GetValue("DisplayName") as string;
                    if (displayName?.Contains("Assetto Corsa EVO", StringComparison.OrdinalIgnoreCase) != true) continue;
                    var installLocation = appKey?.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(installLocation) && Directory.Exists(installLocation)) return Path.GetFullPath(installLocation);
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
        }

        return null;
    }

    private static string? ReadRegistryValue(RegistryHive hive, RegistryView view, string keyPath, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(keyPath);
            return key?.GetValue(valueName) as string;
        }
        catch (UnauthorizedAccessException) { return null; }
        catch (System.Security.SecurityException) { return null; }
    }

    private static void AddRoot(ICollection<string> roots, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var fullPath = Path.GetFullPath(path.Trim());
        if (Directory.Exists(fullPath) && !roots.Contains(fullPath, StringComparer.OrdinalIgnoreCase)) roots.Add(fullPath);
    }

    private static string UnescapeVdf(string value) => value.Replace("\\\\", "\\", StringComparison.Ordinal).Replace("\\\"", "\"", StringComparison.Ordinal);
}
