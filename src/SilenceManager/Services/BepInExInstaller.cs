using System.Diagnostics;
using System.Net.Http;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SilenceManager.Services;

public sealed class BepInExInstaller
{
    private const string ReleasesApi = "https://api.github.com/repos/BepInEx/BepInEx/releases?per_page=50";
    private const long MaxArchiveBytes = 150L * 1024 * 1024;
    private readonly HttpClient _http = new();

    public BepInExInstaller()
    {
        _http.Timeout = TimeSpan.FromMinutes(2);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SilenceManager/1.0 (+https://github.com/SilenceFNYT/Silence-Manager)");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    public async Task<string> InstallLatestAsync(string gamePath, Action<string> progress, CancellationToken cancellationToken = default)
    {
        if (!GameLocator.IsGameFolder(gamePath))
            throw new InvalidOperationException("Select a valid Gorilla Tag PC installation folder first.");
        if (Process.GetProcessesByName("Gorilla Tag").Length > 0)
            throw new InvalidOperationException("Close Gorilla Tag before installing or updating BepInEx.");

        progress("Checking the latest stable BepInEx 5 release…");
        using HttpResponseMessage releasesResponse = await _http.GetAsync(ReleasesApi, cancellationToken);
        releasesResponse.EnsureSuccessStatusCode();
        await using Stream responseStream = await releasesResponse.Content.ReadAsStreamAsync(cancellationToken);
        using JsonDocument releases = await JsonDocument.ParseAsync(responseStream, cancellationToken: cancellationToken);

        JsonElement? stable = null;
        foreach (JsonElement item in releases.RootElement.EnumerateArray())
        {
            string tag = item.TryGetProperty("tag_name", out JsonElement tagValue) ? tagValue.GetString() ?? "" : "";
            bool prerelease = item.TryGetProperty("prerelease", out JsonElement pre) && pre.GetBoolean();
            bool draft = item.TryGetProperty("draft", out JsonElement dr) && dr.GetBoolean();
            if (!prerelease && !draft && tag.StartsWith("v5.", StringComparison.OrdinalIgnoreCase))
            {
                stable = item;
                break;
            }
        }
        if (stable is null)
            throw new InvalidDataException("GitHub did not return a stable BepInEx 5 release.");

        JsonElement release = stable.Value;
        string version = release.TryGetProperty("tag_name", out JsonElement versionElement) ? versionElement.GetString() ?? "unknown" : "unknown";
        if (!release.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The BepInEx release did not include downloadable assets.");

        JsonElement? asset = null;
        foreach (JsonElement candidate in assets.EnumerateArray())
        {
            string name = candidate.TryGetProperty("name", out JsonElement nameElement) ? nameElement.GetString() ?? "" : "";
            if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && name.Contains("win_x64", StringComparison.OrdinalIgnoreCase))
            {
                asset = candidate;
                break;
            }
        }
        if (asset is null || !asset.Value.TryGetProperty("browser_download_url", out JsonElement urlElement))
            throw new InvalidDataException("The stable BepInEx release did not contain a Windows x64 ZIP package.");

        string downloadUrl = urlElement.GetString() ?? "";
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && !uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) && !uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GitHub returned an unexpected BepInEx download address. The download was blocked.");

        progress($"Downloading BepInEx {version}…");
        using HttpResponseMessage packageResponse = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        packageResponse.EnsureSuccessStatusCode();
        if (packageResponse.Content.Headers.ContentLength is long size && (size <= 0 || size > MaxArchiveBytes))
            throw new InvalidDataException("The BepInEx package is empty or larger than the 150 MB safety limit.");

        await using Stream input = await packageResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var memory = new MemoryStream();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (memory.Length + read > MaxArchiveBytes)
                throw new InvalidDataException("The BepInEx package exceeded the 150 MB safety limit.");
            await memory.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        progress("Installing BepInEx files…");
        ExtractOfficialPackage(memory.ToArray(), gamePath);
        Directory.CreateDirectory(Path.Combine(gamePath, "BepInEx", "plugins"));
        Directory.CreateDirectory(Path.Combine(gamePath, "BepInEx", "config"));
        progress($"BepInEx {version} is installed. Launch Gorilla Tag once to finish initializing its folders.");
        return version;
    }

    private static void ExtractOfficialPackage(byte[] bytes, string destinationRoot)
    {
        string root = Path.GetFullPath(destinationRoot);
        string prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var memory = new MemoryStream(bytes);
        using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
        if (archive.Entries.Count > 2000)
            throw new InvalidDataException("The BepInEx package contains an unexpected number of files.");

        long expandedTotal = 0;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string normalized = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(normalized) || normalized.StartsWith('/') || normalized.Contains(':') || normalized.Split('/').Any(x => x == ".."))
                throw new InvalidDataException("The BepInEx package contains an unsafe path.");

            string target = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !string.Equals(target, root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The BepInEx package attempted to write outside the game folder.");

            string relative = Path.GetRelativePath(root, target).Replace('\\', '/');
            if (relative.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase) || relative.StartsWith("BepInEx/plugins/", StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            if (entry.Length < 0 || entry.Length > MaxArchiveBytes || expandedTotal + entry.Length > MaxArchiveBytes * 2)
                throw new InvalidDataException("The BepInEx package expands beyond the 300 MB safety limit.");
            expandedTotal += entry.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string temp = target + ".silence-installing";
            using (Stream source = entry.Open())
            using (FileStream file = new(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                source.CopyTo(file);
            File.Move(temp, target, overwrite: true);
        }
    }
}
