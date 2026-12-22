namespace SilenceManager.Models;

public sealed class AppSettings
{
    public string? GamePath { get; set; }
    public string PreferredLoader { get; set; } = "bepinex5";
}
