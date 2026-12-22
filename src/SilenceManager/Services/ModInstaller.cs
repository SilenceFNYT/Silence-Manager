using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using SilenceManager.Models;

namespace SilenceManager.Services;

public sealed class ModInstaller(MonkeForgeClient forge, AppDataStore store, Action<string> progress)
{
    private const long MaxExpandedBytes = 200L * 1024 * 1024;
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".cfg", ".json", ".png", ".jpg", ".jpeg", ".webp", ".bundle", ".assetbundle", ".dat", ".bytes", ".txt", ".xml", ".manifest"
    };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public List<InstalledMod> ListInstalled() => store.LoadInstalled()
        .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    public async Task<InstalledMod> InstallAsync(ModEntry mod, string gamePath, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        string? stage = null;
        try
        {
            EnsureReady(gamePath);
            DownloadedMod? package = null;
            if (!mod.IsLocalMod)
            {
                progress($"Checking {mod.Name} on MonkeForge…");
                package = await forge.DownloadLatestAsync(mod, cancellationToken);
            }
            string plugins = Path.Combine(gamePath, "BepInEx", "plugins");
            Directory.CreateDirectory(plugins);
            string folderName = SafeSegment(mod.IsLocalMod ? mod.InstallFolderName : mod.Guid);
            string target = Path.Combine(plugins, folderName);
            List<InstalledMod> previousRecords = store.LoadInstalled();
            bool folderIsManaged = previousRecords.Any(x => string.Equals(x.Guid, mod.Guid, StringComparison.OrdinalIgnoreCase));
            if (Directory.Exists(target) && !folderIsManaged)
                throw new InvalidOperationException($"A folder named {folderName} already exists in BepInEx/plugins but is not tracked by Silence Manager. Move or rename it yourself before installing this mod so no files are overwritten.");
            stage = Path.Combine(plugins, ".silence-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);

            string installedVersion = mod.IsLocalMod ? mod.Version : package!.Version;
            progress($"Preparing {mod.Name} {installedVersion}…");
            List<string> relativeFiles = mod.IsLocalMod
                ? ExtractLocalModDlls(mod, stage)
                : package!.Kind.Equals("zip", StringComparison.OrdinalIgnoreCase) || package!.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    ? ExtractPluginArchive(package.Bytes, stage)
                    : await WriteSingleDllAsync(package!, stage, cancellationToken);

            if (!relativeFiles.Any(x => x.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The package did not contain a plugin DLL. It was not installed.");

            if (IsGameRunning())
                throw new InvalidOperationException("Close Gorilla Tag before installing or updating plugins.");

            if (mod.IsLocalMod)
            {
                InstalledMod localRecord = InstallLocalDllsToPluginsRoot(mod, stage, plugins, previousRecords, installedVersion);
                stage = null;
                progress($"Installed {mod.Name} {installedVersion}.");
                return localRecord;
            }

            progress($"Installing {mod.Name}…");
            string? backup = null;
            if (Directory.Exists(target))
            {
                backup = target + ".silence-backup-" + Guid.NewGuid().ToString("N");
                Directory.Move(target, backup);
            }

            try
            {
                Directory.Move(stage, target);
                stage = null;
                InstalledMod? previous = previousRecords.FirstOrDefault(x => string.Equals(x.Guid, mod.Guid, StringComparison.OrdinalIgnoreCase));
                bool wasEnabled = previous?.Enabled ?? true;
                if (!wasEnabled)
                {
                    foreach (string dll in Directory.EnumerateFiles(target, "*.dll", SearchOption.AllDirectories).ToList())
                    {
                        if (!File.Exists(dll + ".disabled"))
                            File.Move(dll, dll + ".disabled");
                    }
                }
                var record = new InstalledMod
                {
                    Guid = mod.Guid,
                    Name = mod.Name,
                    Version = installedVersion,
                    FolderName = folderName,
                    Enabled = wasEnabled,
                    InstalledAt = DateTimeOffset.UtcNow,
                    Files = relativeFiles
                };
                List<InstalledMod> installed = previousRecords;
                installed.RemoveAll(x => string.Equals(x.Guid, mod.Guid, StringComparison.OrdinalIgnoreCase));
                installed.Add(record);
                store.SaveInstalled(installed);
                if (backup != null && Directory.Exists(backup))
                {
                    try { Directory.Delete(backup, recursive: true); }
                    catch (IOException) { progress($"Installed {mod.Name}; an old backup folder could not be cleaned up."); }
                    catch (UnauthorizedAccessException) { progress($"Installed {mod.Name}; an old backup folder could not be cleaned up."); }
                }
                progress($"Installed {mod.Name} {installedVersion}.");
                return record;
            }
            catch
            {
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
                if (backup != null && Directory.Exists(backup))
                    Directory.Move(backup, target);
                throw;
            }
        }
        finally
        {
            if (stage != null && Directory.Exists(stage))
                Directory.Delete(stage, recursive: true);
            _gate.Release();
        }
    }

    public async Task SetEnabledAsync(InstalledMod mod, string gamePath, bool enabled, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureReady(gamePath);
            if (IsGameRunning())
                throw new InvalidOperationException("Close Gorilla Tag before enabling or disabling plugins.");

            string plugins = Path.GetFullPath(Path.Combine(gamePath, "BepInEx", "plugins"));
            if (mod.FilesInPluginsRoot)
            {
                foreach (string file in mod.Files)
                {
                    string path = ResolveManagedFile(plugins, file);
                    string disabledPath = path + ".disabled";
                    if (!enabled && File.Exists(path))
                        File.Move(path, disabledPath);
                    else if (enabled && File.Exists(disabledPath) && !File.Exists(path))
                        File.Move(disabledPath, path);
                }
            }
            else
            {
                string folder = ResolveManagedFolder(plugins, mod.FolderName);
                if (!Directory.Exists(folder))
                    throw new DirectoryNotFoundException($"The managed plugin folder for {mod.Name} no longer exists.");

                foreach (string path in Directory.EnumerateFiles(folder, "*.dll", SearchOption.AllDirectories).ToList())
                {
                    string disabledPath = path + ".disabled";
                    if (!enabled && !File.Exists(disabledPath))
                        File.Move(path, disabledPath);
                }
                if (enabled)
                {
                    foreach (string path in Directory.EnumerateFiles(folder, "*.dll.disabled", SearchOption.AllDirectories).ToList())
                    {
                        string enabledPath = path[..^".disabled".Length];
                        if (!File.Exists(enabledPath))
                            File.Move(path, enabledPath);
                    }
                }
            }

            List<InstalledMod> installed = store.LoadInstalled();
            InstalledMod? stored = installed.FirstOrDefault(x => string.Equals(x.Guid, mod.Guid, StringComparison.OrdinalIgnoreCase));
            if (stored != null)
            {
                stored.Enabled = enabled;
                store.SaveInstalled(installed);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UninstallAsync(InstalledMod mod, string gamePath, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureReady(gamePath);
            if (IsGameRunning())
                throw new InvalidOperationException("Close Gorilla Tag before removing plugins.");

            string plugins = Path.GetFullPath(Path.Combine(gamePath, "BepInEx", "plugins"));
            if (mod.FilesInPluginsRoot)
            {
                foreach (string file in mod.Files)
                {
                    string path = ResolveManagedFile(plugins, file);
                    if (File.Exists(path)) File.Delete(path);
                    if (File.Exists(path + ".disabled")) File.Delete(path + ".disabled");
                }
            }
            else
            {
                string folder = ResolveManagedFolder(plugins, mod.FolderName);
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
            List<InstalledMod> installed = store.LoadInstalled();
            installed.RemoveAll(x => string.Equals(x.Guid, mod.Guid, StringComparison.OrdinalIgnoreCase));
            store.SaveInstalled(installed);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void EnsureReady(string gamePath)
    {
        if (!GameLocator.IsGameFolder(gamePath))
            throw new InvalidOperationException("Select a valid Gorilla Tag PC installation folder in Settings first.");
        if (!Directory.Exists(Path.Combine(gamePath, "BepInEx", "plugins")))
            throw new InvalidOperationException("BepInEx 5 is not set up yet. Open Settings and use Install BepInEx 5 first.");
    }

    private static bool IsGameRunning() => Process.GetProcessesByName("Gorilla Tag").Length > 0;

    private static string SafeSegment(string value)
    {
        string cleaned = new(value.Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or ' ').ToArray());
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..")
            throw new InvalidDataException("The mod supplied an invalid identifier.");
        return cleaned.Length > 90 ? cleaned[..90] : cleaned;
    }

    private static string ResolveManagedFolder(string pluginsRoot, string folderName)
    {
        string safeName = SafeSegment(folderName);
        string path = Path.GetFullPath(Path.Combine(pluginsRoot, safeName));
        string prefix = pluginsRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The stored plugin folder path is invalid.");
        return path;
    }

    private static string ResolveManagedFile(string pluginsRoot, string fileName)
    {
        string safeName = Path.GetFileName(fileName);
        if (!safeName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(safeName, fileName, StringComparison.Ordinal))
            throw new InvalidDataException("The stored plugin file name is invalid.");
        string path = Path.GetFullPath(Path.Combine(pluginsRoot, safeName));
        string prefix = pluginsRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The stored plugin file path is invalid.");
        return path;
    }

    private InstalledMod InstallLocalDllsToPluginsRoot(ModEntry mod, string stage, string plugins,
        List<InstalledMod> previousRecords, string installedVersion)
    {
        string[] stagedDlls = Directory.GetFiles(stage, "*.dll", SearchOption.AllDirectories);
        if (stagedDlls.Length == 0)
            throw new InvalidDataException($"No DLL files were found for {mod.Name}.");

        string[] names = stagedDlls.Select(Path.GetFileName).Select(x => x!).ToArray();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new InvalidDataException($"The {mod.Name} package contains multiple DLLs with the same file name.");

        InstalledMod? previous = previousRecords.FirstOrDefault(x => string.Equals(x.Guid, mod.Guid, StringComparison.OrdinalIgnoreCase));
        var previousOwned = new HashSet<string>(previous?.Files ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            string destination = ResolveManagedFile(plugins, name);
            bool belongsToThisMod = previous?.FilesInPluginsRoot == true && previousOwned.Contains(name);
            if ((File.Exists(destination) || File.Exists(destination + ".disabled")) && !belongsToThisMod)
                throw new IOException($"A plugin file named {name} already exists in BepInEx/plugins and is not managed by this mod. Move it before installing {mod.Name}.");
        }

        var backups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var written = new List<string>();
        try
        {
            foreach (string name in names)
            {
                string destination = ResolveManagedFile(plugins, name);
                string source = stagedDlls.First(x => string.Equals(Path.GetFileName(x), name, StringComparison.OrdinalIgnoreCase));
                string? existing = File.Exists(destination) ? destination : File.Exists(destination + ".disabled") ? destination + ".disabled" : null;
                if (existing != null)
                {
                    string backup = existing + ".silence-backup-" + Guid.NewGuid().ToString("N");
                    File.Move(existing, backup);
                    backups[name] = backup;
                }
                File.Copy(source, destination, overwrite: false);
                written.Add(destination);
            }

            bool wasEnabled = previous?.Enabled ?? true;
            if (!wasEnabled)
                foreach (string destination in written)
                    File.Move(destination, destination + ".disabled");

            var record = new InstalledMod
            {
                Guid = mod.Guid,
                Name = mod.Name,
                Version = installedVersion,
                FolderName = "",
                FilesInPluginsRoot = true,
                Enabled = wasEnabled,
                InstalledAt = DateTimeOffset.UtcNow,
                Files = names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
            };
            previousRecords.RemoveAll(x => string.Equals(x.Guid, mod.Guid, StringComparison.OrdinalIgnoreCase));
            previousRecords.Add(record);
            store.SaveInstalled(previousRecords);

            if (previous != null && !previous.FilesInPluginsRoot)
            {
                string oldFolder = ResolveManagedFolder(plugins, previous.FolderName);
                if (Directory.Exists(oldFolder))
                    Directory.Delete(oldFolder, recursive: true);
            }
            foreach (string backup in backups.Values)
                if (File.Exists(backup)) File.Delete(backup);
            return record;
        }
        catch
        {
            foreach (string destination in written)
            {
                if (File.Exists(destination)) File.Delete(destination);
                if (File.Exists(destination + ".disabled")) File.Delete(destination + ".disabled");
            }
            foreach (var pair in backups)
            {
                string destination = ResolveManagedFile(plugins, pair.Key);
                if (File.Exists(pair.Value))
                    File.Move(pair.Value, destination);
            }
            throw;
        }
    }

    private static List<string> ExtractLocalModDlls(ModEntry mod, string stage)
    {
        if (string.IsNullOrWhiteSpace(mod.LocalArchivePath) || !File.Exists(mod.LocalArchivePath))
            throw new FileNotFoundException($"The local package for {mod.Name} is missing. Import SilenceMods.zip again.");

        if (string.IsNullOrWhiteSpace(mod.LocalArchiveFolder))
            throw new InvalidDataException($"The local package folder for {mod.Name} is not set.");

        using ZipArchive archive = ZipFile.OpenRead(mod.LocalArchivePath);
        string prefix = mod.LocalArchiveFolder.TrimEnd('/') + "/";
        long expanded = 0;
        var files = new List<string>();

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string normalized = entry.FullName.Replace('\\', '/');
            if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(entry.Name) ||
                !Path.GetExtension(normalized).Equals(".dll", StringComparison.OrdinalIgnoreCase))
                continue;

            string relative = normalized[prefix.Length..];
            if (relative.StartsWith('/') || relative.Contains(':') || relative.Split('/').Any(part => part is "" or "." or ".."))
                throw new InvalidDataException($"The {mod.Name} package contains an unsafe DLL path.");

            if (entry.Length < 0 || entry.Length > MaxExpandedBytes || expanded + entry.Length > MaxExpandedBytes)
                throw new InvalidDataException($"The {mod.Name} package exceeds the 200 MB extraction limit.");
            expanded += entry.Length;

            string destination = Path.GetFullPath(Path.Combine(stage, relative.Replace('/', Path.DirectorySeparatorChar)));
            string stagePrefix = Path.GetFullPath(stage).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!destination.StartsWith(stagePrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The {mod.Name} package attempted to write outside its mod folder.");

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using Stream source = entry.Open();
            using FileStream target = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(target);
            files.Add(Path.GetRelativePath(stage, destination));
        }

        if (files.Count == 0)
            throw new InvalidDataException($"No DLL files were found for {mod.Name}. Reimport SilenceMods.zip.");
        return files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task<List<string>> WriteSingleDllAsync(DownloadedMod package, string stage, CancellationToken cancellationToken)
    {
        string fileName = Path.GetFileName(package.FileName);
        if (!fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MonkeForge returned a single-file package that is not a DLL.");
        string path = Path.Combine(stage, fileName);
        await File.WriteAllBytesAsync(path, package.Bytes, cancellationToken);
        return [fileName];
    }

    private static List<string> ExtractPluginArchive(byte[] bytes, string stage)
    {
        using var memory = new MemoryStream(bytes);
        using var archive = new ZipArchive(memory, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count > 1024)
            throw new InvalidDataException("The mod archive contains too many entries.");

        long expanded = 0;
        var files = new List<string>();
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;
            string normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith('/') || normalized.Contains(':') || normalized.Split('/').Any(part => part == ".."))
                throw new InvalidDataException("The mod archive contains an unsafe file path; extraction was stopped.");

            string relative = normalized;
            const string pluginPrefix = "BepInEx/plugins/";
            if (relative.StartsWith(pluginPrefix, StringComparison.OrdinalIgnoreCase))
                relative = relative[pluginPrefix.Length..];
            else if (relative.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase))
                continue;

            string extension = Path.GetExtension(relative);
            if (!AllowedExtensions.Contains(extension))
                continue;

            if (entry.Length < 0 || entry.Length > MaxExpandedBytes || expanded + entry.Length > MaxExpandedBytes)
                throw new InvalidDataException("The mod archive expands beyond the 200 MB extraction limit.");
            expanded += entry.Length;

            string destination = Path.GetFullPath(Path.Combine(stage, relative.Replace('/', Path.DirectorySeparatorChar)));
            string stagePrefix = Path.GetFullPath(stage).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!destination.StartsWith(stagePrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The mod archive attempted to write outside its plugin folder.");

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using Stream source = entry.Open();
            using FileStream target = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(target);
            files.Add(Path.GetRelativePath(stage, destination));
        }
        return files;
    }
}
