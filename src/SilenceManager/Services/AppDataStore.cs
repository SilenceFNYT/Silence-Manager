using System.Text.Json;
using SilenceManager.Models;

namespace SilenceManager.Services;

public sealed class AppDataStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public string Root { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SilenceManager");
    public string SettingsPath => Path.Combine(Root, "settings.json");
    public string InstalledPath => Path.Combine(Root, "installed.json");

    public AppDataStore() => Directory.CreateDirectory(Root);

    public AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new AppSettings();
    }

    public void SaveSettings(AppSettings settings) =>
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions));

    public List<InstalledMod> LoadInstalled()
    {
        try
        {
            if (File.Exists(InstalledPath))
                return JsonSerializer.Deserialize<List<InstalledMod>>(File.ReadAllText(InstalledPath)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return [];
    }

    public void SaveInstalled(List<InstalledMod> installed) =>
        File.WriteAllText(InstalledPath, JsonSerializer.Serialize(installed, JsonOptions));
}
