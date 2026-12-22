using System.Text.Json.Serialization;

namespace SilenceManager.Models;

public sealed class ModEntry
{
    [JsonPropertyName("guid")] public string Guid { get; set; } = "";
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "Unknown";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("category")] public string Category { get; set; } = "Other";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("monkeForgeUrl")] public string? MonkeForgeUrl { get; set; }
    [JsonPropertyName("sourceUrl")] public string? SourceUrl { get; set; }
    [JsonPropertyName("loaders")] public List<string> Loaders { get; set; } = [];
    [JsonPropertyName("downloads")] public int Downloads { get; set; }
    [JsonPropertyName("priceCents")] public int PriceCents { get; set; }
    [JsonPropertyName("gated")] public bool Gated { get; set; }
    [JsonPropertyName("owned")] public bool Owned { get; set; }
    [JsonPropertyName("usesInjector")] public bool UsesInjector { get; set; }
    [JsonPropertyName("dependencies")] public List<string> Dependencies { get; set; } = [];
    [JsonPropertyName("status")] public string Status { get; set; } = "unknown";
    [JsonPropertyName("updatedAt")] public string? UpdatedAt { get; set; }

    [JsonIgnore]
    public bool CanInstall => Loaders.Contains("bepinex5", StringComparer.OrdinalIgnoreCase) && !Gated && !UsesInjector;

    [JsonIgnore]
    public string PriceLabel => PriceCents <= 0 ? "Free" : $"${PriceCents / 100m:0.00}";

    [JsonIgnore]
    public string LoaderLabel => string.Join(" · ", Loaders.Select(x => x.ToUpperInvariant()));
}
