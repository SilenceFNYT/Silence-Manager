namespace SilenceManager.Models;

public sealed class InstalledMod
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string FolderName { get; set; } = "";
    public bool FilesInPluginsRoot { get; set; } = false;
    public bool Enabled { get; set; } = true;
    public string StatusLabel => Enabled ? "Enabled" : "Disabled";
    public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.UtcNow;
    public List<string> Files { get; set; } = [];
}
