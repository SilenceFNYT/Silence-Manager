using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using Microsoft.Win32;
using SilenceManager.Models;
using SilenceManager.Services;

namespace SilenceManager;

public partial class MainWindow : Window
{
    private readonly AppDataStore _store = new();
    private readonly MonkeForgeClient _forge;
    private readonly ModInstaller _installer;
    private readonly LocalModCatalogService _localModCatalog;
    private readonly BepInExInstaller _bepInEx = new();
    private readonly ObservableCollection<ModEntry> _allMods = [];
    private readonly ObservableCollection<ModEntry> _visibleMods = [];
    private readonly ObservableCollection<InstalledMod> _installedMods = [];
    private readonly ObservableCollection<string> _configFiles = [];
    private readonly Dictionary<int, List<ModEntry>> _catalogPageCache = [];
    private readonly HashSet<string> _installedDiskNames = new(StringComparer.OrdinalIgnoreCase);
    private List<ModEntry> _bundledCatalog = [];
    private List<ModEntry> _bundledLocalMods = [];
    private List<ModEntry> _localMods = [];
    private AppSettings _settings;
    private ModEntry? _selectedMod;
    private InstalledMod? _selectedInstalled;
    private int _catalogPage = 1;
    private int _catalogPageCount = 3;
    private int _catalogTotalAvailable = 30;
    private bool _loading;
    private bool _catalogPageLoading;

    public MainWindow()
    {
        InitializeComponent();
        _settings = _store.LoadSettings();
        _forge = new MonkeForgeClient();
        _installer = new ModInstaller(_forge, _store, SetProgress);
        _localModCatalog = new LocalModCatalogService(_store.Root);
        ModListBox.ItemsSource = _visibleMods;
        InstalledListBox.ItemsSource = _installedMods;
        ConfigsListBox.ItemsSource = _configFiles;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        GamePathTextBox.Text = _settings.GamePath ?? "(Example):\\Folder\\Folder\\Folder";
        if (!GameLocator.IsGameFolder(_settings.GamePath))
        {
            string? detected = GameLocator.Detect();
            if (detected != null)
            {
                _settings.GamePath = detected;
                GamePathTextBox.Text = detected;
                SaveSettings();
            }
        }

        try
        {
            List<ModEntry> bundled = await _forge.LoadBundledCatalogAsync();
            _bundledLocalMods = bundled.Where(x => x.IsLocalMod).ToList();
            _bundledCatalog = FilterRemoteDuplicates(bundled.Where(x => !x.IsLocalMod).ToList(), _bundledLocalMods);
            _catalogPageCache[1] = _bundledCatalog;
            List<ModEntry> imported = _localModCatalog.LoadImportedMods();
            _localMods = imported.Count > 0 ? imported : _bundledLocalMods;
            foreach (ModEntry mod in _bundledCatalog.Concat(_localMods).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                _allMods.Add(mod);
            ApplyFilters();
            UpdateCatalogPager();
            CatalogCountText.Text = $"{_catalogTotalAvailable + _localMods.Count} catalog entries";
            await RefreshInstalledAsync();
            RefreshConfigs();
            UpdateGameStatus();
        }
        catch (Exception ex)
        {
            SetProgress("Could not load the bundled mod catalog.");
            MessageBox.Show(this, ex.Message, "Catalog error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _loading = false;
        }
    }

    private void Navigation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string page)
            return;

        ModsPage.Visibility = page == "Mods" ? Visibility.Visible : Visibility.Collapsed;
        InstalledPage.Visibility = page == "Installed" ? Visibility.Visible : Visibility.Collapsed;
        ConfigsPage.Visibility = page == "Configs" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;

        HeaderActionButtons.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        HeaderTitleText.Foreground = page == "Settings" ? Brushes.White : Brushes.Black;
        ConfigNavButton.Visibility = page == "Mods" ? Visibility.Visible : Visibility.Collapsed;

        foreach (Button nav in FindVisualChildren<Button>(this).Where(x => x.Tag is string tag && new[] { "Mods", "Installed", "Configs", "Settings" }.Contains(tag)))
        {
            bool active = string.Equals(nav.Tag as string, page, StringComparison.Ordinal);
            nav.Background = active ? new SolidColorBrush(Color.FromRgb(0, 74, 173)) : Brushes.Transparent;
            nav.BorderBrush = Brushes.Transparent;
            nav.Foreground = Brushes.Black;
        }

        if (page == "Installed")
            _ = RefreshInstalledAsync();
        else if (page == "Configs")
            RefreshConfigs();
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        foreach (object childObject in LogicalTreeHelper.GetChildren(parent))
        {
            if (childObject is not DependencyObject child)
                continue;
            if (child is T typed)
                yield return typed;
            foreach (T nested in FindVisualChildren<T>(child))
                yield return nested;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilters();
    private void CategoryCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
            ApplyFilters();
    }

    private void ApplyFilters()
    {
        string search = SearchBox.Text.Trim();
        string category = (CategoryCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All categories";
        IEnumerable<ModEntry> query = _allMods;
        if (!string.Equals(category, "All categories", StringComparison.OrdinalIgnoreCase))
            query = query.Where(x => string.Equals(x.Category, category, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(x => x.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || x.Author.Contains(search, StringComparison.OrdinalIgnoreCase)
                || x.Description.Contains(search, StringComparison.OrdinalIgnoreCase));

        foreach (ModEntry mod in _allMods)
            mod.IsInstalled = IsInstalled(mod);

        _visibleMods.Clear();
        foreach (ModEntry mod in query.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            _visibleMods.Add(mod);
        if (_selectedMod != null && !_visibleMods.Contains(_selectedMod))
            ClearSelectedMod();
    }

    private async void CatalogPage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !int.TryParse(button.Tag?.ToString(), out int direction))
            return;

        await LoadCatalogPageAsync(_catalogPage + direction);
    }

    private async Task LoadCatalogPageAsync(int page, bool refresh = false)
    {
        if (_catalogPageLoading || page < 1 || page > _catalogPageCount)
            return;

        _catalogPageLoading = true;
        UpdateCatalogPager();
        RefreshCatalogButton.IsEnabled = false;

        try
        {
            List<ModEntry> mods;
            if (page == 1 && !refresh)
            {
                mods = _bundledCatalog;
            }
            else if (!refresh && _catalogPageCache.TryGetValue(page, out List<ModEntry>? cached))
            {
                mods = cached;
            }
            else
            {
                SetProgress($"Loading MonkeForge catalog page {page}…");
                ModCatalogPage result = await _forge.LoadCatalogPageAsync(page);
                mods = result.Mods;
                _catalogPageCache[page] = mods;
                _catalogTotalAvailable = result.TotalAvailable;
                _catalogPageCount = Math.Max(3, result.TotalPages);

                if (page == 1)
                    _bundledCatalog = FilterRemoteDuplicates(mods, _localMods);
            }

            if (page == 1 && _localMods.Count > 0)
                mods = FilterRemoteDuplicates(mods, _localMods).Concat(_localMods).ToList();

            _catalogPage = page;
            ModListBox.SelectedIndex = -1;
            _selectedMod = null;
            _allMods.Clear();
            foreach (ModEntry mod in mods.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                _allMods.Add(mod);

            ApplyFilters();
            ClearSelectedMod();
            CatalogCountText.Text = $"{_catalogTotalAvailable + _localMods.Count} catalog entries";
            UpdateCatalogPager();
            SetProgress($"Loaded {mods.Count} mods from catalog page {page}.");
        }
        catch (Exception ex)
        {
            SetProgress($"Could not load catalog page {page}.");
            MessageBox.Show(
                this,
                $"MonkeForge page {page} could not be loaded. Check your internet connection and try again. Previously cached pages remain available.\n\n{ex.Message}",
                "Catalog page unavailable",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        finally
        {
            _catalogPageLoading = false;
            RefreshCatalogButton.IsEnabled = true;
            UpdateCatalogPager();
        }
    }

    private void UpdateCatalogPager()
    {
        CatalogPageText.Text = $"Page {_catalogPage}";
        PreviousCatalogPageButton.IsEnabled = !_catalogPageLoading && _catalogPage > 1;
        NextCatalogPageButton.IsEnabled = !_catalogPageLoading && _catalogPage < _catalogPageCount;
        RefreshCatalogButton.IsEnabled = !_catalogPageLoading;
    }

    private void ModListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_selectedMod != null)
            InstallSelected_Click(sender, e);
    }

    private void ModListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedMod = ModListBox.SelectedItem as ModEntry;
        if (_selectedMod == null)
        {
            ClearSelectedMod();
            return;
        }

        SelectedModPanel.Visibility = Visibility.Visible;
        SelectedModName.Text = _selectedMod.Name;
        SelectedModMeta.Text = $"by {_selectedMod.Author}  ·  v{_selectedMod.Version}  ·  {_selectedMod.Category}";
        SelectedDescription.Text = _selectedMod.Description;
        SelectedDependencies.Text = _selectedMod.IsLocalMod
            ? $"Local package · {_selectedMod.LocalDllNames.Count} DLL(s) install together in BepInEx/plugins/{_selectedMod.InstallFolderName}."
            : _selectedMod.Dependencies.Count == 0
                ? "BepInEx 5 · No additional dependencies are listed in the supplied catalog."
                : "BepInEx 5 · " + string.Join(" · ", _selectedMod.Dependencies);
        SelectedBadges.Children.Clear();
        AddBadge(_selectedMod.IsLocalMod ? "Local bundle" : _selectedMod.LoaderLabel);
        if (_selectedMod.IsLocalMod)
            AddBadge($"{_selectedMod.LocalDllNames.Count} DLLs");
        if (!string.IsNullOrWhiteSpace(_selectedMod.PriceLabel))
            AddBadge(_selectedMod.PriceLabel);
        if (IsInstalled(_selectedMod))
            AddBadge("Installed", "#24563B");
        if (_selectedMod.UsesInjector)
            AddBadge("Injector required", "#624A34");
        if (_selectedMod.Gated && !_selectedMod.Owned)
            AddBadge("Access required", "#624A34");

        bool managedInstalled = IsManagedInstalled(_selectedMod);
        bool detectedInstalled = IsInstalled(_selectedMod);
        if (managedInstalled)
            InstallStatusText.Text = "Installed and managed by Silence Manager. You can update it here.";
        else if (detectedInstalled)
            InstallStatusText.Text = "Detected in BepInEx/plugins. This copy is not managed by Silence Manager, so automatic updates are disabled to protect its files.";
        else if (_selectedMod.IsLocalMod && !_selectedMod.HasLocalPackage)
            InstallStatusText.Text = "This mod is included in the catalog. Click Import local ZIP and select SilenceMods.zip to enable its DLL installer.";
        else if (_selectedMod.IsLocalMod)
            InstallStatusText.Text = $"{_selectedMod.LocalDllNames.Count} DLL(s) will be installed together inside BepInEx/plugins/{_selectedMod.InstallFolderName}.";
        else if (!_selectedMod.CanInstall)
            InstallStatusText.Text = _selectedMod.UsesInjector
                ? "This entry uses an injector flow that this version of Silence Manager does not install."
                : _selectedMod.Gated && !_selectedMod.Owned
                    ? "This entry is access-gated on MonkeForge. Open its page to review access requirements."
                    : "This entry does not expose a standard BepInEx 5 install route.";
        else
            InstallStatusText.Text = "Ready. Close Gorilla Tag before installing or updating.";

        UpdateInstallActionState();
        OpenModPageButton.IsEnabled = IsSafeHttpsUrl(_selectedMod.MonkeForgeUrl);
        OpenSourceButton.IsEnabled = IsSafeHttpsUrl(_selectedMod.SourceUrl);
    }

    private void AddBadge(string text, string background = "#20364A")
    {
        var badge = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(background)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 6, 5),
            Child = new TextBlock { Text = text, FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(203, 229, 244)) }
        };
        SelectedBadges.Children.Add(badge);
    }

    private void ClearSelectedMod()
    {
        _selectedMod = null;
        SelectedModPanel.Visibility = Visibility.Collapsed;
        SelectedModName.Text = "Choose a mod";
        SelectedModMeta.Text = "Select an entry to see its details.";
        SelectedDescription.Text = "The mod description will appear here.";
        SelectedDependencies.Text = "BepInEx 5";
        SelectedBadges.Children.Clear();
        InstallStatusText.Text = "Select a mod to get started.";
        UpdateInstallActionState();
        OpenModPageButton.IsEnabled = false;
        OpenSourceButton.IsEnabled = false;
    }

    private async void RefreshCatalog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            List<ModEntry> imported = _localModCatalog.LoadImportedMods();
            _localMods = imported.Count > 0 ? imported : _bundledLocalMods;
            await RefreshInstalledAsync();
            await LoadCatalogPageAsync(_catalogPage, refresh: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not refresh local mod pack", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ImportLocalMods_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select your SilenceMods ZIP",
            Filter = "ZIP archives|*.zip",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            _localMods = _localModCatalog.ImportArchive(dialog.FileName);
            await LoadCatalogPageAsync(1);
            int dllCount = _localMods.Sum(mod => mod.LocalDllNames.Count);
            string summary = string.Join(Environment.NewLine, _localMods.Select(mod => $"• {mod.Name} — {mod.Author} — {mod.LocalDllNames.Count} DLL(s)"));
            MessageBox.Show(
                this,
                $"Imported {_localMods.Count} mods containing {dllCount} DLL files. Each mod's DLLs will be installed together into its own BepInEx/plugins folder.\n\n{summary}\n\nThe ZIP was copied into Silence Manager's local app data, so it will stay available next time.",
                "Local mods imported",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            SetProgress($"Imported {_localMods.Count} local mods ({dllCount} DLL files).");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not import local mods", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void InstallSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMod == null)
            return;
        if (_selectedMod.IsLocalMod && !_selectedMod.HasLocalPackage)
        {
            ImportLocalMods_Click(sender, e);
            return;
        }
        if (!GameLocator.IsGameFolder(_settings.GamePath))
        {
            MessageBox.Show(this, "Choose your Gorilla Tag folder in Settings first.", "Game folder required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!_selectedMod.CanInstall)
        {
            OpenModPage_Click(sender, e);
            return;
        }

        SetBusy(true);
        try
        {
            InstalledMod installed = await _installer.InstallAsync(_selectedMod, _settings.GamePath!);
            await RefreshInstalledAsync();
            SetProgress($"Installed {installed.Name} {installed.Version}.");
            MessageBox.Show(this, $"{installed.Name} {installed.Version} was installed.\n\nLaunch Gorilla Tag to load it.", "Install complete", MessageBoxButton.OK, MessageBoxImage.Information);
            InstallSelectedButton.Content = "Update selected";
        }
        catch (Exception ex)
        {
            SetProgress("Install did not complete.");
            MessageBox.Show(this, ex.Message, "Install failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OpenModPage_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMod?.MonkeForgeUrl is string url && IsSafeHttpsUrl(url))
            OpenUrl(url);
    }

    private void OpenSource_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMod?.SourceUrl is string url && IsSafeHttpsUrl(url))
            OpenUrl(url);
    }

    private async Task RefreshInstalledAsync()
    {
        _installedMods.Clear();
        foreach (InstalledMod mod in _installer.ListInstalled())
            _installedMods.Add(mod);

        RefreshInstalledDiskIndex();
        ModEntry? previouslySelected = _selectedMod;
        ApplyFilters();
        if (previouslySelected != null && _visibleMods.Contains(previouslySelected))
            ModListBox.SelectedItem = previouslySelected;

        if (_selectedInstalled != null)
        {
            _selectedInstalled = _installedMods.FirstOrDefault(x => x.Guid == _selectedInstalled.Guid);
            ShowInstalledSelection();
        }
        await Task.CompletedTask;
    }

    private void RefreshInstalledDiskIndex()
    {
        _installedDiskNames.Clear();
        if (!GameLocator.IsGameFolder(_settings.GamePath))
            return;

        string pluginsRoot = Path.Combine(_settings.GamePath!, "BepInEx", "plugins");
        if (!Directory.Exists(pluginsRoot))
            return;

        try
        {
            foreach (string directory in Directory.EnumerateDirectories(pluginsRoot, "*", SearchOption.AllDirectories))
                AddInstalledDiskName(Path.GetFileName(directory));

            foreach (string file in Directory.EnumerateFiles(pluginsRoot, "*.dll", SearchOption.AllDirectories))
                AddInstalledDiskName(Path.GetFileNameWithoutExtension(file));

            foreach (string file in Directory.EnumerateFiles(pluginsRoot, "*.dll.disabled", SearchOption.AllDirectories))
            {
                string fileName = Path.GetFileName(file);
                const string disabledSuffix = ".dll.disabled";
                if (fileName.EndsWith(disabledSuffix, StringComparison.OrdinalIgnoreCase))
                    AddInstalledDiskName(fileName[..^disabledSuffix.Length]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetProgress("Some plugin files could not be scanned for installed mods.");
        }
    }

    private void AddInstalledDiskName(string? value)
    {
        string normalized = NormalizeInstalledName(value);
        if (normalized.Length > 0)
            _installedDiskNames.Add(normalized);
    }

    private static string NormalizeInstalledName(string? value) =>
        string.Concat((value ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant));

    private void InstalledListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedInstalled = InstalledListBox.SelectedItem as InstalledMod;
        ShowInstalledSelection();
    }

    private void ShowInstalledSelection()
    {
        if (_selectedInstalled == null)
        {
            InstalledSelectedName.Text = "Mod Name";
            InstalledSelectedMeta.Text = "";
            InstalledFilesText.Text = "";
            ToggleInstalledButton.Content = "Enabled Or Disabled";
            ToggleInstalledButton.IsEnabled = false;
            UninstallButton.IsEnabled = false;
            return;
        }

        InstalledSelectedName.Text = _selectedInstalled.Name;
        InstalledSelectedMeta.Text = "";
        InstalledFilesText.Text = "";
        ToggleInstalledButton.Content = _selectedInstalled.Enabled ? "Enabled" : "Disabled";
        ToggleInstalledButton.IsEnabled = true;
        UninstallButton.IsEnabled = true;
    }

    private async void ToggleInstalled_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedInstalled == null || !GameLocator.IsGameFolder(_settings.GamePath))
            return;
        try
        {
            await _installer.SetEnabledAsync(_selectedInstalled, _settings.GamePath!, !_selectedInstalled.Enabled);
            await RefreshInstalledAsync();
            SetProgress($"{_selectedInstalled?.Name ?? "Plugin"} state updated.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not change plugin state", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void UninstallSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedInstalled == null || !GameLocator.IsGameFolder(_settings.GamePath))
            return;
        MessageBoxResult answer = MessageBox.Show(this, $"Remove { _selectedInstalled.Name } and its managed files?", "Confirm uninstall", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;

        try
        {
            string name = _selectedInstalled.Name;
            await _installer.UninstallAsync(_selectedInstalled, _settings.GamePath!);
            _selectedInstalled = null;
            await RefreshInstalledAsync();
            ShowInstalledSelection();
            SetProgress($"Removed {name}.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not uninstall plugin", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RefreshConfigs()
    {
        _configFiles.Clear();
        if (!GameLocator.IsGameFolder(_settings.GamePath))
            return;
        string root = Path.Combine(_settings.GamePath!, "BepInEx", "config");
        if (!Directory.Exists(root))
            return;
        try
        {
            foreach (string file in Directory.EnumerateFiles(root, "*.cfg", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                _configFiles.Add(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetProgress("Some configuration files could not be listed.");
        }
    }

    private void ConfigsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ConfigsListBox.SelectedItem is not string path || !File.Exists(path))
            return;
        try
        {
            var start = new ProcessStartInfo("notepad.exe") { UseShellExecute = true };
            start.ArgumentList.Add(path);
            Process.Start(start);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(this, ex.Message, "Could not open config", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AutoDetect_Click(object sender, RoutedEventArgs e)
    {
        string? detected = GameLocator.Detect();
        if (detected == null)
        {
            MessageBox.Show(this, "Silence Manager could not find Gorilla Tag automatically. Use Browse and select Gorilla Tag.exe.", "Game not found", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        SetGamePath(detected);
    }

    private void BrowseGame_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Gorilla Tag.exe",
            Filter = "Gorilla Tag executable|Gorilla Tag.exe|Executable files|*.exe",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            string folder = Path.GetDirectoryName(dialog.FileName)!;
            if (!GameLocator.IsGameFolder(folder))
            {
                MessageBox.Show(this, "That folder does not look like a Gorilla Tag PC installation. Make sure Gorilla Tag.exe and Gorilla Tag_Data are both present.", "Invalid game folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SetGamePath(folder);
        }
    }

    private void SetGamePath(string path)
    {
        _settings.GamePath = path;
        GamePathTextBox.Text = path;
        SaveSettings();
        UpdateGameStatus();
        _ = RefreshInstalledAsync();
        RefreshConfigs();
        SetProgress("Gorilla Tag folder saved.");
    }

    private async void InstallBepInEx_Click(object sender, RoutedEventArgs e)
    {
        if (!GameLocator.IsGameFolder(_settings.GamePath))
        {
            MessageBox.Show(this, "Choose a valid Gorilla Tag folder first.", "Game folder required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SetBusy(true);
        try
        {
            string version = await _bepInEx.InstallLatestAsync(_settings.GamePath!, message => Dispatcher.Invoke(() =>
            {
                SettingsStatusText.Text = message;
                SetProgress(message);
            }));
            UpdateGameStatus();
            RefreshConfigs();
            MessageBox.Show(this, $"BepInEx {version} has been extracted into your Gorilla Tag folder.\n\nLaunch Gorilla Tag once, then close it, so BepInEx can create its first-run files.", "BepInEx setup complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = "BepInEx setup did not complete.";
            MessageBox.Show(this, ex.Message, "BepInEx setup failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void LaunchGame_Click(object sender, RoutedEventArgs e)
    {
        if (!GameLocator.IsGameFolder(_settings.GamePath))
        {
            MessageBox.Show(this, "Choose your Gorilla Tag folder in Settings first.", "Game folder required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            string executable = Path.Combine(_settings.GamePath!, "Gorilla Tag.exe");
            Process.Start(new ProcessStartInfo(executable) { WorkingDirectory = _settings.GamePath!, UseShellExecute = true });
            SetProgress("Launching Gorilla Tag…");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(this, ex.Message, "Could not launch Gorilla Tag", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenPlugins_Click(object sender, RoutedEventArgs e)
    {
        if (!GameLocator.IsGameFolder(_settings.GamePath))
        {
            MessageBox.Show(this, "Choose your Gorilla Tag folder in Settings first.", "Game folder required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string folder = Path.Combine(_settings.GamePath!, "BepInEx", "plugins");
        Directory.CreateDirectory(folder);
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(this, ex.Message, "Could not open folder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SaveSettings()
    {
        try { _store.SaveSettings(_settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Could not save settings", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateGameStatus()
    {
        bool valid = GameLocator.IsGameFolder(_settings.GamePath);
        GameStatusText.Text = valid ? "Gorilla Tag folder ready" : "Game folder not selected";
        GameStatusDot.Fill = valid ? new SolidColorBrush(Color.FromRgb(91, 204, 141)) : new SolidColorBrush(Color.FromRgb(216, 156, 78));
        HeaderStatusText.Text = valid ? _settings.GamePath : "Gorilla Tag mod manager";
    }

    private bool IsManagedInstalled(ModEntry mod) =>
        _installedMods.Any(x => string.Equals(x.Guid, mod.Guid, StringComparison.OrdinalIgnoreCase));

    private bool IsInstalled(ModEntry mod)
    {
        if (IsManagedInstalled(mod))
            return true;

        return new[] { mod.Guid, mod.Id, mod.Name }
            .Select(NormalizeInstalledName)
            .Any(name => name.Length > 0 && _installedDiskNames.Contains(name));
    }

    private static List<ModEntry> FilterRemoteDuplicates(IEnumerable<ModEntry> remoteMods, IEnumerable<ModEntry> localMods)
    {
        HashSet<string> localNames = localMods
            .Select(mod => NormalizeInstalledName(mod.Name))
            .Where(name => name.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return remoteMods
            .Where(mod => !localNames.Contains(NormalizeInstalledName(mod.Name)))
            .ToList();
    }

    private void UpdateInstallActionState()
    {
        bool hasSelection = _selectedMod != null;
        bool managedInstalled = hasSelection && IsManagedInstalled(_selectedMod!);
        bool detectedInstalled = hasSelection && IsInstalled(_selectedMod!);
        bool needsLocalImport = hasSelection && _selectedMod!.IsLocalMod && !_selectedMod.HasLocalPackage;
        bool canInstall = hasSelection
            && (needsLocalImport || (_selectedMod!.CanInstall
                && GameLocator.IsGameFolder(_settings.GamePath)
                && (!detectedInstalled || managedInstalled)));

        InstallSelectedButton.Content = needsLocalImport ? "Import local ZIP" : managedInstalled ? "Update selected" : detectedInstalled ? "Installed" : "Install selected";
        InstallSelectedButton.IsEnabled = canInstall;
        FooterInstallButton.Content = needsLocalImport ? "Import local ZIP" : managedInstalled ? "Update Selected" : detectedInstalled ? "Installed" : "Install / Update Selected";
        FooterInstallButton.IsEnabled = canInstall;
    }

    private static bool IsSafeHttpsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps;

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(ex.Message, "Could not open link", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SetProgress(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetProgress(message));
            return;
        }
        FooterStatusText.Text = message;
    }

    private void SetBusy(bool busy)
    {
        UpdateInstallActionState();
        if (busy)
        {
            InstallSelectedButton.IsEnabled = false;
            FooterInstallButton.IsEnabled = false;
        }
        RefreshCatalogButton.IsEnabled = !busy;
        ImportModsButton.IsEnabled = !busy;
        InstallBepInExButton.IsEnabled = !busy;
    }
}
