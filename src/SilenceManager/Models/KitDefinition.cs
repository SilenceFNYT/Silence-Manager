namespace SilenceManager.Models;

public sealed class KitDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool IsBuiltIn { get; set; }
    public List<string> ModNames { get; set; } = [];
    public int ModCount => ModNames.Count;
    public string TypeLabel => IsBuiltIn ? "BUILT-IN KIT" : "CUSTOM · SAVED LOCALLY";
}
