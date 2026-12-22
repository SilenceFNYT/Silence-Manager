using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using SilenceManager.Models;

namespace SilenceManager.Services;

public sealed class MonkeForgeClient : IDisposable
{
    public const string BaseAddress = "https://monkeforge.org/api/v1/";
    private const long MaxModDownloadBytes = 200L * 1024 * 1024;
    private readonly HttpClient _http;

    public MonkeForgeClient()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SilenceManager/1.0 (+https://github.com/SilenceFNYT/Silence-Manager)");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<List<ModEntry>> LoadBundledCatalogAsync(CancellationToken cancellationToken = default)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "mods.json");
        if (!File.Exists(path))
            throw new FileNotFoundException("The bundled mods.json catalog is missing.", path);

        await using FileStream stream = File.OpenRead(path);
        CatalogFile? catalog = await JsonSerializer.DeserializeAsync<CatalogFile>(stream, cancellationToken: cancellationToken);
        return catalog?.Mods ?? [];
    }

    public async Task<ModCatalogPage> LoadCatalogPageAsync(int page, CancellationToken cancellationToken = default)
    {
        if (page is < 1 or > 50)
            throw new ArgumentOutOfRangeException(nameof(page), "Catalog page must be between 1 and 50.");

        string cacheDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SilenceManager",
            "catalog");
        string cachePath = Path.Combine(cacheDirectory, $"page-{page}.json");
        string json;

        try
        {
            var requestUri = new Uri(new Uri(BaseAddress), $"mods?sort=newest&page={page}&limit=12");
            using HttpResponseMessage response = await _http.GetAsync(requestUri, cancellationToken);
            response.EnsureSuccessStatusCode();
            json = await response.Content.ReadAsStringAsync(cancellationToken);

            Directory.CreateDirectory(cacheDirectory);
            await File.WriteAllTextAsync(cachePath, json, cancellationToken);
        }
        catch (Exception ex) when (
            !cancellationToken.IsCancellationRequested &&
            File.Exists(cachePath) &&
            ex is HttpRequestException or TaskCanceledException)
        {
            json = await File.ReadAllTextAsync(cachePath, cancellationToken);
        }

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("MonkeForge returned a catalog response without an items array.");

        var mods = new List<ModEntry>(items.GetArrayLength());
        foreach (JsonElement item in items.EnumerateArray())
        {
            string guid = ReadString(item, "guid") ?? "";
            if (string.IsNullOrWhiteSpace(guid))
                continue;

            string? itemId = ReadString(item, "id");
            string? itemUrl = ReadString(item, "url");
            string? sourceUrl = ReadString(item, "source_url");
            string authorName = item.TryGetProperty("author", out JsonElement author)
                ? ReadString(author, "name") ?? "Unknown"
                : "Unknown";

            var loaders = new List<string>();
            if (item.TryGetProperty("loaders", out JsonElement loaderArray) && loaderArray.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement loader in loaderArray.EnumerateArray())
                {
                    if (loader.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(loader.GetString()))
                        loaders.Add(loader.GetString()!);
                }
            }

            var dependencies = new List<string>();
            if (item.TryGetProperty("dependencies", out JsonElement dependencyArray) && dependencyArray.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement dependency in dependencyArray.EnumerateArray())
                {
                    string? dependencyName = dependency.ValueKind == JsonValueKind.String
                        ? dependency.GetString()
                        : ReadString(dependency, "name");
                    if (!string.IsNullOrWhiteSpace(dependencyName))
                        dependencies.Add(dependencyName);
                }
            }

            mods.Add(new ModEntry
            {
                Guid = guid,
                Id = itemId ?? guid,
                Name = ReadString(item, "name") ?? guid,
                Author = authorName,
                Version = ReadString(item, "current_version") ?? "Unknown",
                Category = ReadString(item, "category") ?? "Other",
                Description = ReadString(item, "description") ?? "",
                MonkeForgeUrl = itemUrl ?? $"https://monkeforge.org/view/{Uri.EscapeDataString(itemId ?? guid)}",
                SourceUrl = sourceUrl,
                Loaders = loaders,
                Downloads = ReadInt(item, "downloads", 0),
                PriceCents = ReadInt(item, "price_cents", 0),
                Gated = ReadBool(item, "gated", false),
                Owned = ReadBool(item, "owned", false),
                UsesInjector = ReadBool(item, "uses_injector", false),
                Dependencies = dependencies,
                Status = ReadString(item, "status") ?? "unknown",
                UpdatedAt = ReadString(item, "updated_at")
            });
        }

        int totalAvailable = ReadInt(root, "total", mods.Count);
        int responsePage = ReadInt(root, "page", page);
        int limit = Math.Max(1, ReadInt(root, "limit", 12));
        return new ModCatalogPage(mods, totalAvailable, responsePage, limit);
    }

    public async Task<List<ModEntry>> RefreshCatalogAsync(List<ModEntry> current, CancellationToken cancellationToken = default)
    {
        using HttpResponseMessage response = await _http.GetAsync(new Uri(new Uri(BaseAddress), "mods?sort=newest&page=1&limit=12"), cancellationToken);
        response.EnsureSuccessStatusCode();
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("MonkeForge returned a catalog response without an items array.");

        var byGuid = current.ToDictionary(x => x.Guid, StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement item in items.EnumerateArray())
        {
            string guid = ReadString(item, "guid") ?? "";
            if (guid.Length == 0 || !byGuid.TryGetValue(guid, out ModEntry? existing))
                continue;

            existing.Name = ReadString(item, "name") ?? existing.Name;
            existing.Version = ReadString(item, "current_version") ?? existing.Version;
            existing.Description = ReadString(item, "description") ?? existing.Description;
            existing.Category = ReadString(item, "category") ?? existing.Category;
            existing.Author = item.TryGetProperty("author", out JsonElement author)
                ? ReadString(author, "name") ?? existing.Author
                : existing.Author;
            existing.SourceUrl = ReadString(item, "source_url") ?? existing.SourceUrl;
            existing.Downloads = ReadInt(item, "downloads", existing.Downloads);
            existing.Gated = ReadBool(item, "gated", existing.Gated);
            existing.Owned = ReadBool(item, "owned", existing.Owned);
            existing.UsesInjector = ReadBool(item, "uses_injector", existing.UsesInjector);
        }

        return current.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<DownloadedMod> DownloadLatestAsync(ModEntry mod, CancellationToken cancellationToken = default)
    {
        if (mod.Gated && !mod.Owned)
            throw new InvalidOperationException($"{mod.Name} is marked as a paid/gated mod. Open its MonkeForge page to check access requirements.");
        if (mod.UsesInjector)
            throw new InvalidOperationException($"{mod.Name} is delivered through an injector and cannot be installed as a normal plugin DLL/ZIP by Silence Manager.");
        if (!mod.Loaders.Contains("bepinex5", StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{mod.Name} does not list BepInEx 5 as a supported loader.");

        string escapedGuid = Uri.EscapeDataString(mod.Guid);
        var detailsUri = new Uri(new Uri(BaseAddress), $"mods/{escapedGuid}?channel=stable");
        using HttpResponseMessage detailsResponse = await _http.GetAsync(detailsUri, cancellationToken);
        detailsResponse.EnsureSuccessStatusCode();
        await using Stream detailsStream = await detailsResponse.Content.ReadAsStreamAsync(cancellationToken);
        using JsonDocument details = await JsonDocument.ParseAsync(detailsStream, cancellationToken: cancellationToken);

        JsonElement root = details.RootElement;
        if (ReadBool(root, "gated", mod.Gated) && !ReadBool(root, "owned", mod.Owned))
            throw new InvalidOperationException($"{mod.Name} requires access from MonkeForge before it can be downloaded.");
        if (ReadBool(root, "uses_injector", mod.UsesInjector))
            throw new InvalidOperationException($"{mod.Name} requires the MonkeForge injector. Injector installation is not supported in this release of Silence Manager.");

        if (!root.TryGetProperty("releases", out JsonElement releases) || releases.ValueKind != JsonValueKind.Array || releases.GetArrayLength() == 0)
            throw new InvalidDataException($"MonkeForge does not list a stable release for {mod.Name}.");

        JsonElement release = releases[0];
        string version = ReadString(release, "version") ?? mod.Version;
        JsonElement download = FindBepInEx5Download(release);
        string? downloadUrl = ReadString(download, "url");
        string? fileName = ReadString(download, "filename");
        string? kind = ReadString(download, "kind");

        if (string.IsNullOrWhiteSpace(downloadUrl))
            throw new InvalidDataException($"No public BepInEx 5 download is listed for {mod.Name}. It may require an injector or a different account/loader.");
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps || !string.Equals(uri.Host, "monkeforge.org", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MonkeForge returned a download address outside its official HTTPS domain; the download was blocked.");

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        using HttpResponseMessage downloadResponse = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        downloadResponse.EnsureSuccessStatusCode();
        if (downloadResponse.Content.Headers.ContentLength is long length && (length <= 0 || length > MaxModDownloadBytes))
            throw new InvalidDataException("The mod download is empty or larger than the 200 MB safety limit.");

        await using Stream input = await downloadResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > MaxModDownloadBytes)
                throw new InvalidDataException("The mod download exceeded the 200 MB safety limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        if (output.Length == 0)
            throw new InvalidDataException("MonkeForge returned an empty mod download.");

        string safeName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? mod.Name + (kind == "zip" ? ".zip" : ".dll") : fileName);
        return new DownloadedMod(output.ToArray(), safeName, version, kind ?? Path.GetExtension(safeName).TrimStart('.').ToLowerInvariant());
    }

    private static JsonElement FindBepInEx5Download(JsonElement release)
    {
        if (release.TryGetProperty("downloads_by_loader", out JsonElement byLoader) &&
            byLoader.TryGetProperty("bepinex5", out JsonElement loaderFiles) &&
            loaderFiles.ValueKind == JsonValueKind.Array && loaderFiles.GetArrayLength() > 0)
            return loaderFiles[0];

        if (release.TryGetProperty("downloads", out JsonElement downloads) && downloads.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement file in downloads.EnumerateArray())
            {
                string? loader = ReadString(file, "loader");
                if (string.Equals(loader, "bepinex5", StringComparison.OrdinalIgnoreCase))
                    return file;
            }
        }
        throw new InvalidDataException("The latest MonkeForge release has no BepInEx 5 download.");
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int ReadInt(JsonElement element, string name, int fallback) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.TryGetInt32(out int result) ? result : fallback;

    private static bool ReadBool(JsonElement element, string name, bool fallback) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;

    public void Dispose() => _http.Dispose();

    private sealed class CatalogFile
    {
        [JsonPropertyName("mods")] public List<ModEntry> Mods { get; set; } = [];
    }
}

public sealed record ModCatalogPage(List<ModEntry> Mods, int TotalAvailable, int Page, int Limit)
{
    public int TotalPages => Math.Max(1, (int)Math.Ceiling(TotalAvailable / (double)Math.Max(1, Limit)));
}

public sealed record DownloadedMod(byte[] Bytes, string FileName, string Version, string Kind);
