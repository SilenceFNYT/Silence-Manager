using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
    private readonly KitStore _kitStore;
    private readonly BepInExInstaller _bepInEx = new();
    private readonly ObservableCollection<ModEntry> _allMods = [];
    private readonly ObservableCollection<ModEntry> _visibleMods = [];
    private readonly ObservableCollection<InstalledMod> _installedMods = [];
    private readonly ObservableCollection<KitDefinition> _kits = [];
    private readonly ObservableCollection<KitModRow> _kitDetails = [];
    private readonly ObservableCollection<KitModRow> _kitEditorMods = [];
    private readonly Dictionary<int, List<ModEntry>> _catalogPageCache = [];
    private readonly HashSet<string> _installedDiskNames = new(StringComparer.OrdinalIgnoreCase);
    private List<ModEntry> _bundledCatalog = [];
    private List<ModEntry> _bundledLocalMods = [];
    private List<ModEntry> _localMods = [];
    private AppSettings _settings;
    private ModEntry? _selectedMod;
    private InstalledMod? _selectedInstalled;
    private KitDefinition? _selectedKit;
    private string? _editingKitId;
    private int _catalogPage = 1;
    private int _catalogPageCount = 3;
    private int _catalogTotalAvailable = 30;
    private bool _loading;
    private bool _catalogPageLoading;
    private bool _kitCatalogLoading;

    public MainWindow()
    {
        InitializeComponent();
        _settings = _store.LoadSettings();
        _forge = new MonkeForgeClient();
        _installer = new ModInstaller(_forge, _store, SetProgress);
        _localModCatalog = new LocalModCatalogService(_store.Root);
        _kitStore = new KitStore(_store.Root);
        ModListBox.ItemsSource = _visibleMods;
        InstalledListBox.ItemsSource = _installedMods;
        KitListBox.ItemsSource = _kits;
        KitDetailsListBox.ItemsSource = _kitDetails;
        KitEditorModsListBox.ItemsSource = _kitEditorMods;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        GamePathTextBox.Text = _settings.GamePath ?? "";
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
            LoadKits();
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
        KitsPage.Visibility = page == "Kits" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;

        foreach (Button nav in FindVisualChildren<Button>(this).Where(x => x.Tag is string tag && new[] { "Mods", "Kits", "Installed", "Settings" }.Contains(tag)))
        {
            bool active = string.Equals(nav.Tag as string, page, StringComparison.Ordinal);
            nav.Background = active ? new SolidColorBrush(Color.FromRgb(27, 47, 67)) : Brushes.Transparent;
            nav.BorderBrush = active ? new SolidColorBrush(Color.FromRgb(50, 140, 183)) : Brushes.Transparent;
        }

        if (page == "Installed")
            _ = RefreshInstalledAsync();
        else if (page == "Kits")
        {
            RefreshKitSelection();
            _ = EnsureKitCatalogPagesLoadedAsync();
        }
    }


    private void LoadKits()
    {
        _kits.Clear();
        _kits.Add(new KitDefinition
        {
            Id = "builtin-quality-of-life",
            Name = "Quality Of Life",
            Description = "Small comfort and utility additions for everyday play.",
            IsBuiltIn = true,
            ModNames = ["Gorilla Notifications", "BingusNametags++", "Utilla", "Whats The Time", "Hatred For Stick Drift", "Old Mods"]
        });
        _kits.Add(new KitDefinition
        {
            Id = "builtin-performance",
            Name = "Performance",
            Description = "A focused collection of performance and stability helpers.",
            IsBuiltIn = true,
            ModNames = ["Gorilla Notifications", "Gorilla Optimizer", "Hatred For Stick Drift"]
        });
        _kits.Add(new KitDefinition
        {
            Id = "builtin-silence-choice",
            Name = "Silence's Choice",
            Description = "A hand-picked mix of useful utilities and quality-of-life mods.",
            IsBuiltIn = true,
            ModNames = ["BingusNametags++", "Gorilla Optimizer", "OldModes", "Utilla", "Whats The Time?", "Gorilla Notifications"]
        });

        foreach (KitDefinition kit in _kitStore.LoadCustomKits().OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            kit.IsBuiltIn = false;
            if (!_kits.Any(x => string.Equals(x.Id, kit.Id, StringComparison.OrdinalIgnoreCase)))
                _kits.Add(kit);
        }

        if (_kits.Count > 0)
            KitListBox.SelectedIndex = 0;
        else
            RefreshKitSelection();
    }

    private async Task EnsureKitCatalogPagesLoadedAsync()
    {
        if (_kitCatalogLoading)
            return;

        _kitCatalogLoading = true;
        try
        {
            int pageCount = Math.Max(1, (int)Math.Ceiling(_catalogTotalAvailable / 12d));
            for (int page = 2; page <= pageCount; page++)
            {
                if (_catalogPageCache.ContainsKey(page))
                    continue;

                try
                {
                    SetProgress($"Checking the full mod catalog for kit items (page {page} of {pageCount})…");
                    ModCatalogPage result = await _forge.LoadCatalogPageAsync(page);
                    _catalogPageCache[page] = result.Mods;
                    _catalogTotalAvailable = result.TotalAvailable;
                    pageCount = Math.Max(pageCount, (int)Math.Ceiling(_catalogTotalAvailable / (double)Math.Max(1, result.Limit)));
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
                {
                    SetProgress($"Some catalog pages could not be loaded. Kits will show items that are not available yet.");
                }
            }
        }
        finally
        {
            _kitCatalogLoading = false;
            RefreshKitSelection();
        }
    }

    private IEnumerable<ModEntry> GetKnownMods()
    {
        return _allMods
            .Concat(_bundledCatalog)
            .Concat(_bundledLocalMods)
            .Concat(_localMods)
            .Concat(_catalogPageCache.Values.SelectMany(x => x))
            .Where(x => !string.IsNullOrWhiteSpace(x.Name))
            .GroupBy(x => NormalizeInstalledName(string.IsNullOrWhiteSpace(x.Guid) ? x.Name : x.Guid),
                StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First())
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizeKitName(string? value) =>
        string.Concat((value ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant));

    private ModEntry? FindKitMod(string requestedName)
    {
        string normalized = NormalizeKitName(requestedName);
        string[] aliases = normalized is "oldmods" or "oldmodes" ? ["oldmods", "oldmodes"] : [normalized];
        return GetKnownMods().FirstOrDefault(mod =>
            aliases.Contains(NormalizeKitName(mod.Name), StringComparer.OrdinalIgnoreCase));
    }

    private string GetKitModStatus(ModEntry? mod)
    {
        if (mod == null) return "Not in catalog";
        if (IsInstalled(mod)) return "Installed";
        if (mod.IsLocalMod && !mod.HasLocalPackage) return "Import ZIP first";
        if (!mod.CanInstall) return "Manual install";
        return "Ready";
    }

    private void KitListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedKit = KitListBox.SelectedItem as KitDefinition;
        RefreshKitSelection();
    }

    private void RefreshKitSelection()
    {
        _selectedKit = KitListBox.SelectedItem as KitDefinition;
        if (KitEditorPanel != null && KitEditorPanel.Visibility == Visibility.Visible)
            return;

        if (_selectedKit == null)
        {
            KitSelectedName.Text = "Choose a kit";
            KitSelectedDescription.Text = "Select a kit to see which mods it includes.";
            KitSelectedType.Text = "";
            KitModCountText.Text = "0 mods";
            KitInfoStatusText.Text = "Choose a kit to get started.";
            _kitDetails.Clear();
            InstallKitButton.IsEnabled = false;
            EditKitButton.IsEnabled = false;
            DeleteKitButton.IsEnabled = false;
            return;
        }

        KitSelectedName.Text = _selectedKit.Name;
        KitSelectedDescription.Text = _selectedKit.Description;
        KitSelectedType.Text = _selectedKit.TypeLabel;
        KitModCountText.Text = $"{_selectedKit.ModNames.Count} mods";
        _kitDetails.Clear();

        int found = 0, ready = 0, installed = 0;
        foreach (string name in _selectedKit.ModNames)
        {
            ModEntry? mod = FindKitMod(name);
            string status = GetKitModStatus(mod);
            if (mod != null) found++;
            if (status == "Ready") ready++;
            if (status == "Installed") installed++;
            _kitDetails.Add(new KitModRow
            {
                Name = name,
                DetailText = mod == null ? "Not found in the loaded catalog" : $"{mod.Author} · {mod.Version}",
                StatusLabel = status
            });
        }

        KitInfoStatusText.Text = $"{found} of {_selectedKit.ModNames.Count} mods found · {installed} already installed · {ready} ready to install.";
        EditKitButton.IsEnabled = !_selectedKit.IsBuiltIn;
        DeleteKitButton.IsEnabled = !_selectedKit.IsBuiltIn;
        InstallKitButton.IsEnabled = GameLocator.IsGameFolder(_settings.GamePath)
            && _selectedKit.ModNames.Any(name =>
            {
                ModEntry? mod = FindKitMod(name);
                return mod != null && mod.CanInstall && !IsInstalled(mod);
            });
    }

    private void CreateCustomKit_Click(object sender, RoutedEventArgs e) => OpenKitEditor(null);

    private void EditCustomKit_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedKit is { IsBuiltIn: false })
            OpenKitEditor(_selectedKit);
    }

    private void OpenKitEditor(KitDefinition? existing)
    {
        _editingKitId = existing?.Id;
        KitEditorTitle.Text = existing == null ? "Create a custom kit" : $"Edit {existing.Name}";
        KitEditorNameBox.Text = existing?.Name ?? "";
        var chosen = (existing?.ModNames ?? []).Select(NormalizeKitName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _kitEditorMods.Clear();

        foreach (ModEntry mod in GetKnownMods())
        {
            _kitEditorMods.Add(new KitModRow
            {
                Name = mod.Name,
                DetailText = $"{mod.Author} · {mod.Version}",
                IsSelected = chosen.Contains(NormalizeKitName(mod.Name))
            });
        }
        KitInfoPanel.Visibility = Visibility.Collapsed;
        KitEditorPanel.Visibility = Visibility.Visible;
        KitEditorNameBox.Focus();
    }

    private void CancelKitEdit_Click(object sender, RoutedEventArgs e)
    {
        _editingKitId = null;
        KitEditorPanel.Visibility = Visibility.Collapsed;
        KitInfoPanel.Visibility = Visibility.Visible;
        RefreshKitSelection();
    }

    private void SaveCustomKit_Click(object sender, RoutedEventArgs e)
    {
        string name = KitEditorNameBox.Text.Trim();
        List<string> modNames = _kitEditorMods.Where(x => x.IsSelected)
            .Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show(this, "Enter a name for your kit.", "Kit name required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (modNames.Count == 0)
        {
            MessageBox.Show(this, "Choose at least one mod for your kit.", "No mods selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        List<KitDefinition> custom = _kitStore.LoadCustomKits();
        if (custom.Any(x => !string.Equals(x.Id, _editingKitId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "A custom kit with that name already exists.", "Duplicate kit name", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_kits.Any(x => x.IsBuiltIn && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "That name is already used by a built-in kit.", "Reserved kit name", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        KitDefinition? kit = custom.FirstOrDefault(x => string.Equals(x.Id, _editingKitId, StringComparison.OrdinalIgnoreCase));
        if (kit == null)
        {
            kit = new KitDefinition { Id = Guid.NewGuid().ToString("N") };
            custom.Add(kit);
        }
        kit.Name = name;
        kit.Description = "Custom collection created on this PC.";
        kit.IsBuiltIn = false;
        kit.ModNames = modNames;

        try
        {
            _kitStore.SaveCustomKits(custom);
            string savedId = kit.Id;
            KitEditorPanel.Visibility = Visibility.Collapsed;
            KitInfoPanel.Visibility = Visibility.Visible;
            _editingKitId = null;
            LoadKits();
            KitListBox.SelectedItem = _kits.FirstOrDefault(x => x.Id == savedId);
            RefreshKitSelection();
            SetProgress($"Saved custom kit {name} locally.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Could not save custom kit", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void DeleteCustomKit_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedKit is not { IsBuiltIn: false } kit)
            return;
        if (MessageBox.Show(this, $"Delete the custom kit '{kit.Name}' from this PC?", "Delete custom kit",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            List<KitDefinition> custom = _kitStore.LoadCustomKits();
            custom.RemoveAll(x => string.Equals(x.Id, kit.Id, StringComparison.OrdinalIgnoreCase));
            _kitStore.SaveCustomKits(custom);
            _selectedKit = null;
            LoadKits();
            SetProgress($"Deleted custom kit {kit.Name}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Could not delete custom kit", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void InstallKit_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedKit == null) return;
        if (!GameLocator.IsGameFolder(_settings.GamePath))
        {
            MessageBox.Show(this, "Choose your Gorilla Tag folder in Settings first.", "Game folder required",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string kitName = _selectedKit.Name;
        var installed = new List<string>();
        var alreadyInstalled = new List<string>();
        var unavailable = new List<string>();
        var failed = new List<string>();
        SetBusy(true);

        try
        {
            foreach (string requested in _selectedKit.ModNames
                         .GroupBy(NormalizeKitName, StringComparer.OrdinalIgnoreCase)
                         .Select(group => group.First()))
            {
                ModEntry? mod = FindKitMod(requested);
                if (mod == null)
                {
                    unavailable.Add($"{requested}: not in loaded catalog");
                    continue;
                }
                if (IsInstalled(mod))
                {
                    alreadyInstalled.Add(mod.Name);
                    continue;
                }
                if (!mod.CanInstall)
                {
                    unavailable.Add($"{mod.Name}: {GetKitModStatus(mod)}");
                    continue;
                }

                try
                {
                    await _installer.InstallAsync(mod, _settings.GamePath!);
                    installed.Add(mod.Name);
                    await RefreshInstalledAsync();
                }
                catch (Exception ex)
                {
                    failed.Add($"{mod.Name}: {ex.Message}");
                    if (ex.Message.Contains("Close Gorilla Tag", StringComparison.OrdinalIgnoreCase))
                        break;
                }
            }
        }
        finally
        {
            SetBusy(false);
        }

        RefreshKitSelection();
        var summary = new List<string>
        {
            $"Installed: {installed.Count}",
            $"Already installed: {alreadyInstalled.Count}",
            $"Unavailable: {unavailable.Count}",
            $"Failed: {failed.Count}"
        };
        if (installed.Count > 0) summary.Add("\nInstalled\n• " + string.Join("\n• ", installed));
        if (unavailable.Count > 0) summary.Add("\nUnavailable\n• " + string.Join("\n• ", unavailable));
        if (failed.Count > 0) summary.Add("\nFailed\n• " + string.Join("\n• ", failed));
        MessageBox.Show(this, string.Join("\n", summary), $"Kit install: {kitName}",
            MessageBoxButton.OK, installed.Count > 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        SetProgress($"Kit {kitName}: installed {installed.Count}, unavailable {unavailable.Count}, failed {failed.Count}.");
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
        CatalogPageText.Text = $"Page {_catalogPage} of {_catalogPageCount}";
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
            ? $"Local package · {_selectedMod.LocalDllNames.Count} DLL(s) install directly into BepInEx/plugins."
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
            InstallStatusText.Text = $"{_selectedMod.LocalDllNames.Count} DLL(s) will be installed directly into BepInEx/plugins.";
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
                $"Imported {_localMods.Count} mods containing {dllCount} DLL files. Each mod's DLLs will be installed directly into BepInEx/plugins.\n\n{summary}\n\nThe ZIP was copied into Silence Manager's local app data, so it will stay available next time.",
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
        RefreshKitSelection();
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
            InstalledSelectedName.Text = "Choose an installed mod";
            InstalledSelectedMeta.Text = "Enable, disable, or remove a mod.";
            InstalledFilesText.Text = "Managed files are stored in BepInEx/plugins.";
            ToggleInstalledButton.IsEnabled = false;
            UninstallButton.IsEnabled = false;
            return;
        }

        InstalledSelectedName.Text = _selectedInstalled.Name;
        InstalledSelectedMeta.Text = $"Version {_selectedInstalled.Version}  ·  {(_selectedInstalled.Enabled ? "Enabled" : "Disabled")}";
        string fileLocation = _selectedInstalled.FilesInPluginsRoot
            ? "Files: " + string.Join(", ", _selectedInstalled.Files)
            : $"Folder: BepInEx/plugins/{_selectedInstalled.FolderName}";
        InstalledFilesText.Text = $"{fileLocation}\nFiles tracked: {_selectedInstalled.Files.Count}\nInstalled: {_selectedInstalled.InstalledAt.ToLocalTime():g}";
        ToggleInstalledButton.Content = _selectedInstalled.Enabled ? "Disable selected" : "Enable selected";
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
        HeaderStatusText.Text = valid ? "PCVR mod manager · Ready" : "Set your game folder in Settings";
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
        }
        RefreshCatalogButton.IsEnabled = !busy;
        ImportModsButton.IsEnabled = !busy;
        InstallBepInExButton.IsEnabled = !busy;
        InstallKitButton.IsEnabled = !busy && _selectedKit != null
            && GameLocator.IsGameFolder(_settings.GamePath)
            && _selectedKit.ModNames.Any(name => FindKitMod(name) is ModEntry mod && mod.CanInstall && !IsInstalled(mod));
    }
}
