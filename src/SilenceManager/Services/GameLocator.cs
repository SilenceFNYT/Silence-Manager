using System.Text.RegularExpressions;

namespace SilenceManager.Services;

public static partial class GameLocator
{
    private const string GameExe = "Gorilla Tag.exe";

    [GeneratedRegex("\\\"path\\\"\\s+\\\"([^\\\"]+)\\\"", RegexOptions.IgnoreCase)]
    private static partial Regex SteamLibraryPathRegex();

    public static bool IsGameFolder(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(Path.Combine(path, GameExe)) && Directory.Exists(Path.Combine(path, "Gorilla Tag_Data"));

    public static string? Detect()
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "steamapps", "common", "Gorilla Tag"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Steam", "steamapps", "common", "Gorilla Tag"),
            @"C:\Program Files\Oculus\Software\Software\another-axiom-gorilla-tag",
            @"C:\Program Files\Oculus\Software\Software\Another-Axiom-Gorilla-Tag"
        };

        foreach (var steamRoot in GetSteamRoots())
        {
            var libraryFile = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(libraryFile))
                continue;

            try
            {
                string text = File.ReadAllText(libraryFile);
                foreach (Match match in SteamLibraryPathRegex().Matches(text))
                {
                    string root = match.Groups[1].Value.Replace("\\\\", "\\");
                    candidates.Add(Path.Combine(root, "steamapps", "common", "Gorilla Tag"));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return candidates.FirstOrDefault(IsGameFolder);
    }

    private static IEnumerable<string> GetSteamRoots()
    {
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Path.Combine(pf86, "Steam");
        if (!string.Equals(pf, pf86, StringComparison.OrdinalIgnoreCase))
            yield return Path.Combine(pf, "Steam");
    }
}
