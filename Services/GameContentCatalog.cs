using System.IO;
using System.Text.Json;
using EvoManager.Models;

namespace EvoManager.Services;

public sealed class GameContentCatalog
{
    public GameCatalog Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "game-catalog.json");
        if (!File.Exists(path)) throw new FileNotFoundException("Le catalogue voitures/circuits n’a pas été trouvé.", path);
        var catalog = JsonSerializer.Deserialize<GameCatalog>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (catalog is null || catalog.Cars.Count == 0 || catalog.Tracks.Count == 0)
            throw new InvalidDataException("Le catalogue de jeu est vide ou invalide.");
        return catalog;
    }
}
