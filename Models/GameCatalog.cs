using System.IO;

namespace EvoManager.Models;

public sealed class GameCatalog
{
    public string GameVersion { get; set; } = "";
    public string Source { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public List<CarCatalogEntry> Cars { get; set; } = [];
    public List<TrackCatalogEntry> Tracks { get; set; } = [];
}

public sealed class CarCatalogEntry
{
    public string Id { get; set; } = "";
    /// <summary>Folder id used by the game itself (content\cars\&lt;GameId&gt;); empty when unknown.</summary>
    public string GameId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Brand { get; set; } = "";
    public string Category { get; set; } = "";
    public string Year { get; set; } = "";
    public string YearLabel => string.IsNullOrWhiteSpace(Year) ? Category : $"{Year} · {Category}";
    public string ThumbnailPath { get; set; } = "";
    public bool HasThumbnail => !string.IsNullOrWhiteSpace(ThumbnailPath) && File.Exists(ThumbnailPath);
    public string Subtitle => string.Join(" · ", new[] { Brand, Year }.Where(value => !string.IsNullOrWhiteSpace(value)));
    public string Monogram => string.IsNullOrWhiteSpace(Brand) ? "EVO" : Brand[..Math.Min(3, Brand.Length)].ToUpperInvariant();
}

public sealed class TrackCatalogEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Country { get; set; } = "";
    /// <summary>Folder id used by the game itself (content\tracks\&lt;GameFolder&gt;); empty when unknown.</summary>
    public string GameFolder { get; set; } = "";
    /// <summary>Preferred layout name inside the game folder when several layouts exist (e.g. Nordschleife).</summary>
    public string LayoutHint { get; set; } = "";
    public int LayoutCount { get; set; }
    public string ThumbnailPath { get; set; } = "";
    public bool HasThumbnail => !string.IsNullOrWhiteSpace(ThumbnailPath) && File.Exists(ThumbnailPath);
    public string CountryCode => string.IsNullOrWhiteSpace(Country) ? "TRACK" : Country.Length == 3 ? Country.ToUpperInvariant() : Country[..Math.Min(3, Country.Length)].ToUpperInvariant();
    public string LayoutSummary => LayoutCount > 0 ? $"{Country} · {LayoutCount} tracé(s)" : Country;
}
