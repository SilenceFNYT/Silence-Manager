using System.Text.Json;
using SilenceManager.Models;

namespace SilenceManager.Services;

public sealed class KitStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string path;

    public KitStore(string appDataRoot)
    {
        Directory.CreateDirectory(appDataRoot);
        path = Path.Combine(appDataRoot, "custom-kits.json");
    }

    public List<KitDefinition> LoadCustomKits()
    {
        try
        {
            if (!File.Exists(path))
                return [];
            return JsonSerializer.Deserialize<List<KitDefinition>>(File.ReadAllText(path))?
                .Where(x => !string.IsNullOrWhiteSpace(x.Name) && x.ModNames.Count > 0)
                .Select(x =>
                {
                    x.IsBuiltIn = false;
                    return x;
                })
                .ToList() ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public void SaveCustomKits(IEnumerable<KitDefinition> kits)
    {
        List<KitDefinition> custom = kits
            .Where(x => !x.IsBuiltIn)
            .Select(x => new KitDefinition
            {
                Id = x.Id,
                Name = x.Name.Trim(),
                Description = x.Description,
                IsBuiltIn = false,
                ModNames = x.ModNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            })
            .ToList();
        File.WriteAllText(path, JsonSerializer.Serialize(custom, JsonOptions));
    }
}
