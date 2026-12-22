using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SilenceManager.Models;

namespace SilenceManager.Services;

public sealed class LocalModCatalogService
{
    private const long MaxArchiveBytes = 200L * 1024 * 1024;
    private const int MaxEntries = 1024;
    private readonly string _archiveDirectory;

    public string ArchivePath => Path.Combine(_archiveDirectory, "SilenceMods.zip");

    public LocalModCatalogService(string appDataRoot)
    {
        _archiveDirectory = Path.Combine(appDataRoot, "LocalMods");
        Directory.CreateDirectory(_archiveDirectory);
    }

    public List<ModEntry> LoadImportedMods()
    {
        if (!File.Exists(ArchivePath))
            return [];
        return ReadCatalog(ArchivePath);
    }

    public List<ModEntry> ImportArchive(string sourcePath)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("The selected local mods ZIP could not be found.", sourcePath);

        string temporaryPath = ArchivePath + ".importing";
        try
        {
            File.Copy(sourcePath, temporaryPath, overwrite: true);
            List<ModEntry> mods = ReadCatalog(temporaryPath);
            if (mods.Count == 0)
                throw new InvalidDataException("No mod folders containing DLL files were found. Each mod must be a folder under SilenceMods with at least one .dll file.");

            File.Move(temporaryPath, ArchivePath, overwrite: true);
            return ReadCatalog(ArchivePath);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static List<ModEntry> ReadCatalog(string archivePath)
    {
        using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count > MaxEntries)
            throw new InvalidDataException($"The mod archive contains more than {MaxEntries} entries.");

        var groups = new Dictionary<string, List<ZipArchiveEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string path = entry.FullName.Replace('\\', '/');
            if (path.StartsWith('/') || path.Contains(':') || path.Split('/').Any(part => part == ".."))
                throw new InvalidDataException("The ZIP contains an unsafe path. Import was stopped.");

            string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || !string.Equals(parts[0], "SilenceMods", StringComparison.OrdinalIgnoreCase))
                continue;

            string modFolder = parts[1];
            if (string.IsNullOrWhiteSpace(modFolder) || modFolder is "." or "..")
                continue;

            if (!groups.TryGetValue(modFolder, out List<ZipArchiveEntry>? entries))
            {
                entries = [];
                groups.Add(modFolder, entries);
            }
            entries.Add(entry);
        }

        var mods = new List<ModEntry>();
        foreach ((string folderName, List<ZipArchiveEntry> entries) in groups.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            string prefix = "SilenceMods/" + folderName;
            List<ZipArchiveEntry> dllEntries = entries
                .Where(entry =>
                {
                    string path = entry.FullName.Replace('\\', '/');
                    return path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)
                        && Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(entry.Name);
                })
                .ToList();

            if (dllEntries.Count == 0)
                continue;

            if (dllEntries.Any(entry => entry.Length < 0 || entry.Length > MaxArchiveBytes) ||
                dllEntries.Sum(entry => entry.Length) > MaxArchiveBytes)
                throw new InvalidDataException($"The DLL files in {folderName} exceed the 200 MB import limit.");

            ZipArchiveEntry? authorEntry = entries.FirstOrDefault(entry =>
                string.Equals(Path.GetFileName(entry.FullName), "Author.txt", StringComparison.OrdinalIgnoreCase));
            ZipArchiveEntry? descriptionEntry = entries.FirstOrDefault(entry =>
                string.Equals(Path.GetFileName(entry.FullName), "Description.txt", StringComparison.OrdinalIgnoreCase));

            string author = folderName.Equals("Gorilla Shirts", StringComparison.OrdinalIgnoreCase)
                ? "developer9998"
                : ReadText(authorEntry);
            string description = ReadText(descriptionEntry);
            string safeId = CreateStableId(folderName);
            string archiveFolder = prefix;

            mods.Add(new ModEntry
            {
                Guid = "silence-local-" + safeId,
                Id = "silence-local-" + safeId,
                Name = folderName,
                Author = string.IsNullOrWhiteSpace(author) ? "Unknown" : author,
                Version = "Local",
                Category = folderName.Equals("Gorilla Shirts", StringComparison.OrdinalIgnoreCase) ? "Cosmetic" : "Utilities",
                Description = description,
                Loaders = ["bepinex5"],
                Dependencies = [],
                Status = "local",
                IsLocalMod = true,
                LocalArchivePath = archivePath,
                LocalArchiveFolder = archiveFolder,
                InstallFolderName = folderName,
                LocalDllNames = dllEntries
                    .Select(entry => entry.FullName.Replace('\\', '/')[ (archiveFolder.Length + 1).. ])
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList()
            });
        }

        return mods;
    }

    private static string ReadText(ZipArchiveEntry? entry)
    {
        if (entry == null)
            return "";
        if (entry.Length > 64 * 1024)
            throw new InvalidDataException($"{entry.Name} is unexpectedly large.");

        using Stream stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd().Trim();
    }

    private static string CreateStableId(string folderName)
    {
        string slug = string.Concat(folderName.ToLowerInvariant().Select(ch =>
            char.IsAsciiLetterOrDigit(ch) ? ch : '-'));
        while (slug.Contains("--", StringComparison.Ordinal))
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        slug = slug.Trim('-');
        if (slug.Length > 48)
            slug = slug[..48];

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(folderName));
        return slug + "-" + Convert.ToHexString(hash)[..10].ToLowerInvariant();
    }
}
