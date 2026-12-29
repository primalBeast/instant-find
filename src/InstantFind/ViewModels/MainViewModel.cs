using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using InstantFind.Models;
using InstantFind.Services;
using Microsoft.Win32;

namespace InstantFind.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly AppSettings _settings;
    private readonly IndexDatabase _db;
    private readonly FileIndexer _indexer;
    private readonly FileWatcherService _watcher;
    private readonly SearchService _search;
    private readonly DispatcherTimer _debounce;
    private readonly Dispatcher _dispatcher;
    private string _query = string.Empty;
    private string _statusText = "Ready";
    private bool _isIndexing;
    private bool _isSearching;
    private FileEntry? _selected;
    private int _searchGeneration;
    private bool _matchCase;
    private bool _wholeWord;
    private bool _useRegex;
    private bool _isAndChecked = true;
    private bool _isOrChecked;
    private bool _syncingMode;
    private bool _isContextMenuOpen;
    private bool _silentRefreshPending;
    private bool _silentRefreshInFlight;
    private readonly SilentRefreshGate _silentRefreshGate = new();
    private CancellationTokenSource? _userSearchCts;
    private CancellationTokenSource? _silentSearchCts;
    private bool _powerEventsSubscribed;
    private bool _disposed;
    private int _resumeRefreshSerial;
    private bool _uiRefreshPaused;
    private bool _isOpening;
    private string? _statusBeforeOpening;
    private DispatcherTimer? _openingTimer;
    private FileEntry? _contextTarget;
    private bool _isFilterPopupOpen;
    private bool _suppressExcludeSync;
    private bool _showExtensionColumn;
    private bool _showAttributesColumn;
    private string _newFilterName = string.Empty;

    public MainViewModel()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _settingsService = new SettingsService();
        _settings = _settingsService.Load();
        // Crash mid-rebuild left index-rebuild.db — discard and keep previous live index
        IndexDatabase.DiscardStaleRebuildArtifacts(_settingsService.DatabasePath);
        _db = new IndexDatabase(_settingsService.DatabasePath);
        _db.Open();
        _indexer = new FileIndexer(_db, _settings);
        _watcher = new FileWatcherService(_db, _indexer, _settings);
        _search = new SearchService(_db, _settings);
        _watcher.IndexMutated += OnIndexMutated;

        Results = new ObservableCollection<FileEntry>();
        DriveChips = new ObservableCollection<DriveChip>();
        InitDriveChips();
        ApplyMatchModeFromSettings();
        _matchCase = _settings.MatchCase;
        _wholeWord = _settings.WholeWord;
        _useRegex = _settings.UseRegex;
        OpenWithFavorites = new ObservableCollection<OpenWithFavorite>(
            (_settings.OpenWithFavorites ?? new List<string>())
                .Select(p => new OpenWithFavorite(p)));
        SavedFilters = new ObservableCollection<SavedFilter>(
            _settings.SavedFilters ?? new List<SavedFilter>());
        CustomExcludePaths = new ObservableCollection<string>(
            _settings.CustomExcludePaths ?? new List<string>());
        var checkedIds = new HashSet<string>(
            _settings.CheckedCommonExcludeIds ?? new List<string>(),
            StringComparer.OrdinalIgnoreCase);
        CommonExcludes = new ObservableCollection<CommonExcludeItem>(
            ExcludePaths.CommonCatalog.Select(c =>
            {
                var item = new CommonExcludeItem(c.Id, c.Label, checkedIds.Contains(c.Id));
                item.Changed += (s, _) => OnCommonExcludeItemChanged(s as CommonExcludeItem);
                return item;
            }));
        _showExtensionColumn = _settings.ShowExtensionColumn;
        _showAttributesColumn = _settings.ShowAttributesColumn;

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            _ = RunSearchAsync();
        };

        SubscribePowerModeChanged();

        OpenCommand = new RelayCommand(_ => OpenSelected(), _ => ActionTarget is not null);
        OpenFolderCommand = new RelayCommand(_ => OpenContainingFolder(), _ => ActionTarget is not null);
        EditWithNotepadPpCommand = new RelayCommand(
            _ => EditWithNotepadPp(),
            _ => ActionTarget is not null && !ActionTarget.IsDirectory);
        OpenInCmdCommand = new RelayCommand(
            _ => OpenInCommandPrompt(),
            _ => ActionTarget is not null);
        OpenInGitBashCommand = new RelayCommand(
            _ => OpenInGitBash(),
            _ => ActionTarget is not null);
        OpenWithFavoriteCommand = new RelayCommand(
            p => OpenWithExe(p as string),
            p => ActionTarget is not null && !ActionTarget.IsDirectory
                 && p is string exe && !string.IsNullOrWhiteSpace(exe));
        ChooseOpenWithAppCommand = new RelayCommand(
            _ => ChooseOpenWithApp(),
            _ => ActionTarget is not null && !ActionTarget.IsDirectory);
        IndexButtonCommand = new RelayCommand(_ => OnIndexButton());
        ClearQueryCommand = new RelayCommand(_ => ClearQuery());
        ToggleFilterPopupCommand = new RelayCommand(_ => IsFilterPopupOpen = !IsFilterPopupOpen);
        ApplySizeFilterCommand = new RelayCommand(p => ApplySizeFilter(p as string));
        ApplyDateFilterCommand = new RelayCommand(p => ApplyDateFilter(p as string));
        ApplyTypeFilterCommand = new RelayCommand(p => ApplyTypeFilter(p as string));
        ClearStructuredFiltersCommand = new RelayCommand(_ => ClearStructuredFilters());
        SaveCurrentFilterCommand = new RelayCommand(_ => SaveCurrentFilter(), _ => !string.IsNullOrWhiteSpace(NewFilterName) && !string.IsNullOrWhiteSpace(Query));
        ActivateSavedFilterCommand = new RelayCommand(p => ActivateSavedFilter(p as SavedFilter));
        DeleteSavedFilterCommand = new RelayCommand(p => DeleteSavedFilter(p as SavedFilter));
        AddCustomExcludeCommand = new RelayCommand(_ => AddCustomExclude());
        RemoveCustomExcludeCommand = new RelayCommand(p => RemoveCustomExclude(p as string));
        CopyFullPathCommand = new RelayCommand(_ => CopyFullPath(), _ => ActionTarget is not null);
        CopyContainingPathCommand = new RelayCommand(_ => CopyContainingPath(), _ => ActionTarget is not null);
        ToggleExtensionColumnCommand = new RelayCommand(_ => ShowExtensionColumn = !ShowExtensionColumn);
        ToggleAttributesColumnCommand = new RelayCommand(_ => ShowAttributesColumn = !ShowAttributesColumn);

        var count = _db.Count();
        if (count > 0)
        {
            StatusText = $"Ready — {count:N0} items indexed";
            // Watchers stay on IndexedRoots — no new per-drive watchers when chips toggle
            _watcher.Start(DriveHelpers.FilterIndexableRoots(_settings.IndexedRoots));
        }
        else if (_settings.StartIndexingOnLaunch)
        {
            _ = RebuildIndexAsync();
        }
        else
        {
            StatusText = "No index yet. Click Rebuild Index.";
        }
    }

    public ObservableCollection<FileEntry> Results { get; }
    public ObservableCollection<DriveChip> DriveChips { get; }
    public ObservableCollection<OpenWithFavorite> OpenWithFavorites { get; }
    public ObservableCollection<SavedFilter> SavedFilters { get; }
    public ObservableCollection<CommonExcludeItem> CommonExcludes { get; }
    public ObservableCollection<string> CustomExcludePaths { get; }
    public IReadOnlyList<FileTypeMacros.TypeGroup> TypeFilterGroups { get; } = FileTypeMacros.Groups;

    public event Action? FocusSearchRequested;

    public string Query
    {
        get => _query;
        set
        {
            if (Set(ref _query, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasActiveFilters)));
                // Invalidate in-flight work immediately — do not wait for the 120 ms debounce.
                var generation = BumpSearchGeneration();
                // Show spinner as soon as the query changes / debounce starts
                if (!string.IsNullOrWhiteSpace(value))
                {
                    IsSearching = true;
                    StatusText = SearchStatusFormatter.Searching;
                }
                else
                {
                    IsSearching = false;
                    Results.Clear();
                    StatusText = "Ready";
                    _ = RefreshReadyStatusAsync(generation);
                }

                _debounce.Stop();
                _debounce.Start();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        set => Set(ref _statusText, value);
    }

    public bool IsIndexing
    {
        get => _isIndexing;
        set
        {
            if (Set(ref _isIndexing, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IndexButtonText)));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    /// <summary>Header button label: Rebuild Index when idle, Cancel while indexing.</summary>
    public string IndexButtonText => IsIndexing ? "Cancel" : "Rebuild Index";

    public bool IsSearching
    {
        get => _isSearching;
        set => Set(ref _isSearching, value);
    }

    /// <summary>
    /// True while an Open / Open with / editor shell handoff is in flight. Drives the centered
    /// Opening… overlay on the results area (separate from the search-bar IsSearching ring).
    /// </summary>
    public bool IsOpening
    {
        get => _isOpening;
        private set => Set(ref _isOpening, value);
    }

    public bool MatchCase
    {
        get => _matchCase;
        set
        {
            if (Set(ref _matchCase, value))
            {
                _settings.MatchCase = value;
                PersistSettings();
                ScheduleSearch();
            }
        }
    }

    public bool WholeWord
    {
        get => _wholeWord;
        set
        {
            if (Set(ref _wholeWord, value))
            {
                _settings.WholeWord = value;
                PersistSettings();
                ScheduleSearch();
            }
        }
    }

    /// <summary>Treat query as .NET regex against the filename. Persisted; off by default.</summary>
    public bool UseRegex
    {
        get => _useRegex;
        set
        {
            if (Set(ref _useRegex, value))
            {
                _settings.UseRegex = value;
                PersistSettings();
                ScheduleSearch();
            }
        }
    }

    /// <summary>And checkbox — mutual exclusive with Or; both off = LiteralWhitespace.</summary>
    public bool IsAndChecked
    {
        get => _isAndChecked;
        set
        {
            if (_syncingMode) { Set(ref _isAndChecked, value); return; }
            if (value)
            {
                _syncingMode = true;
                Set(ref _isAndChecked, true);
                Set(ref _isOrChecked, false);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOrChecked)));
                _syncingMode = false;
                SetMatchMode(MatchMode.And);
            }
            else
            {
                Set(ref _isAndChecked, false);
                if (!_isOrChecked)
                    SetMatchMode(MatchMode.LiteralWhitespace);
            }
        }
    }

    /// <summary>Or checkbox — mutual exclusive with And; both off = LiteralWhitespace.</summary>
    public bool IsOrChecked
    {
        get => _isOrChecked;
        set
        {
            if (_syncingMode) { Set(ref _isOrChecked, value); return; }
            if (value)
            {
                _syncingMode = true;
                Set(ref _isOrChecked, true);
                Set(ref _isAndChecked, false);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAndChecked)));
                _syncingMode = false;
                SetMatchMode(MatchMode.Or);
            }
            else
            {
                Set(ref _isOrChecked, false);
                if (!_isAndChecked)
                    SetMatchMode(MatchMode.LiteralWhitespace);
            }
        }
    }

    public FileEntry? SelectedItem
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// Row under the pointer when the context menu opens. Commands prefer this over
    /// SelectedItem so a silent refresh that clears selection cannot grey out the menu.
    /// </summary>
    public FileEntry? ContextTarget
    {
        get => _contextTarget;
        set
        {
            if (Set(ref _contextTarget, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>True while the results context menu is open — silent refresh is deferred.</summary>
    public bool IsContextMenuOpen
    {
        get => _isContextMenuOpen;
        set
        {
            if (!Set(ref _isContextMenuOpen, value)) return;
            if (!value && _silentRefreshPending)
            {
                // Keep pending until restore if the window is minimized / inactive.
                // Pending is cleared only when a refresh actually starts.
                if (_uiRefreshPaused)
                    return;
                if (!IsIndexing && !string.IsNullOrWhiteSpace(Query))
                    _ = RunSilentRefreshAsync();
            }
        }
    }

    /// <summary>
    /// Called from MainWindow when minimized or deactivated so watcher-driven silent refresh
    /// is deferred (no status flicker). One deferred refresh runs on restore/activate if needed.
    /// </summary>
    public void SetUiRefreshPaused(bool paused)
    {
        if (_uiRefreshPaused == paused)
            return;
        _uiRefreshPaused = paused;
        _watcher.SetUiRefreshPaused(paused);
        if (!paused && _silentRefreshPending)
        {
            // Pending is cleared only when a refresh actually starts.
            if (!IsIndexing && !string.IsNullOrWhiteSpace(Query))
                _ = RunSilentRefreshAsync();
        }
    }

    /// <summary>Target for Open / folder / editor / shell commands.</summary>
    private FileEntry? ActionTarget => ContextTarget ?? SelectedItem;

    public ICommand OpenCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand EditWithNotepadPpCommand { get; }
    public ICommand OpenInCmdCommand { get; }
    public ICommand OpenInGitBashCommand { get; }
    public ICommand OpenWithFavoriteCommand { get; }
    public ICommand ChooseOpenWithAppCommand { get; }
    public ICommand IndexButtonCommand { get; }
    public ICommand ClearQueryCommand { get; }
    public ICommand ToggleFilterPopupCommand { get; }
    public ICommand ApplySizeFilterCommand { get; }
    public ICommand ApplyDateFilterCommand { get; }
    public ICommand ApplyTypeFilterCommand { get; }
    public ICommand ClearStructuredFiltersCommand { get; }
    public ICommand SaveCurrentFilterCommand { get; }
    public ICommand ActivateSavedFilterCommand { get; }
    public ICommand DeleteSavedFilterCommand { get; }
    public ICommand AddCustomExcludeCommand { get; }
    public ICommand RemoveCustomExcludeCommand { get; }
    public ICommand CopyFullPathCommand { get; }
    public ICommand CopyContainingPathCommand { get; }
    public ICommand ToggleExtensionColumnCommand { get; }
    public ICommand ToggleAttributesColumnCommand { get; }

    public bool IsFilterPopupOpen
    {
        get => _isFilterPopupOpen;
        set => Set(ref _isFilterPopupOpen, value);
    }

    /// <summary>True when the query contains size:/dm:/type-macro tokens.</summary>
    public bool HasActiveFilters =>
        QueryFilterTokens.HasStructuredFilters(Query)
        || CommonExcludes.Any(c => c.IsChecked)
        || CustomExcludePaths.Count > 0;


    public bool ShowExtensionColumn
    {
        get => _showExtensionColumn;
        set
        {
            if (Set(ref _showExtensionColumn, value))
            {
                _settings.ShowExtensionColumn = value;
                PersistSettings();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExtensionColumnVisibility)));
            }
        }
    }

    public bool ShowAttributesColumn
    {
        get => _showAttributesColumn;
        set
        {
            if (Set(ref _showAttributesColumn, value))
            {
                _settings.ShowAttributesColumn = value;
                PersistSettings();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AttributesColumnVisibility)));
            }
        }
    }

    public System.Windows.Visibility ExtensionColumnVisibility =>
        ShowExtensionColumn ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public System.Windows.Visibility AttributesColumnVisibility =>
        ShowAttributesColumn ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public string NewFilterName
    {
        get => _newFilterName;
        set
        {
            if (Set(ref _newFilterName, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public string IndexedRootsDisplay =>
        _settings.IndexedRoots.Count == 0
            ? "(none)"
            : string.Join(", ", _settings.IndexedRoots);

    private void ApplyMatchModeFromSettings()
    {
        _syncingMode = true;
        switch (_settings.MatchMode)
        {
            case MatchMode.Or:
                _isAndChecked = false;
                _isOrChecked = true;
                break;
            case MatchMode.LiteralWhitespace:
                _isAndChecked = false;
                _isOrChecked = false;
                break;
            default:
                _isAndChecked = true;
                _isOrChecked = false;
                _settings.MatchMode = MatchMode.And;
                break;
        }
        _syncingMode = false;
    }

    private void SetMatchMode(MatchMode mode)
    {
        if (_settings.MatchMode == mode)
        {
            ScheduleSearch();
            return;
        }
        _settings.MatchMode = mode;
        PersistSettings();
        ScheduleSearch();
    }

    private void InitDriveChips()
    {
        // Letters come from saved IndexedRoots / EnabledDrives. Do not drop a letter
        // because the volume is temporarily unavailable (sleep/wake, late mount).
        // Settings load already pruned Network / cloud-mapped letters.
        var indexedLetters = DriveHelpers.GetDriveLetters(_settings.IndexedRoots);
        var letters = DriveChipPreferences.ChipLetters(indexedLetters, _settings.EnabledDrives);
        var savedEnabled = DriveChipPreferences.SavedEnabledOrDefault(_settings.EnabledDrives, letters);

        foreach (var letter in letters)
        {
            var chip = new DriveChip(letter, DriveChipPreferences.IsEnabled(letter, savedEnabled));
            chip.PropertyChanged += DriveChip_PropertyChanged;
            DriveChips.Add(chip);
        }

        // Keep the user's saved EnabledDrives. Do not rewrite it from whichever
        // chips happened to be created for currently readable volumes.
        if (_settings.EnabledDrives is null)
            _settings.EnabledDrives = savedEnabled;
    }

    private void DriveChip_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DriveChip.IsEnabled)) return;
        SyncEnabledDrivesFromChips();
        PersistSettings();
        // Instant filter — no watcher changes
        ScheduleSearch();
    }

    private void SyncEnabledDrivesFromChips()
    {
        _settings.EnabledDrives = DriveChips
            .Where(c => c.IsEnabled)
            .Select(c => c.Letter)
            .ToList();
    }

    private void OnIndexMutated()
    {
        // Ignore while full rebuild is running — avoids thrashing mid-index.
        if (IsIndexing) return;
        if (string.IsNullOrWhiteSpace(Query)) return;

        // Silent path: never ScheduleSearch (that sets spinner / "Searching…").
        // Watcher coalesce-flushes (~1.5s active / ~6s minimized); re-query off UI thread.
        // Defer while context menu is open so CanExecute / selection stay stable.
        _dispatcher.BeginInvoke(() =>
        {
            if (IsIndexing) return;
            if (string.IsNullOrWhiteSpace(Query)) return;
            if (IsContextMenuOpen || _uiRefreshPaused)
            {
                _silentRefreshPending = true;
                _silentRefreshGate.Defer();
                return;
            }
            _ = RunSilentRefreshAsync();
        });
    }

    private void ScheduleSearch()
    {
        BumpSearchGeneration();
        if (!string.IsNullOrWhiteSpace(Query))
        {
            IsSearching = true;
            StatusText = SearchStatusFormatter.Searching;
        }
        _debounce.Stop();
        _debounce.Start();
    }

    private void PersistSettings() => _settingsService.Save(_settings);

    public void ClearQuery()
    {
        Query = string.Empty;
        FocusSearchRequested?.Invoke();
    }

    private void ApplySizeFilter(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return;
        Query = QueryFilterTokens.UpsertSize(Query, spec);
        IsFilterPopupOpen = false;
        FocusSearchRequested?.Invoke();
    }

    private void ApplyDateFilter(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return;
        Query = QueryFilterTokens.UpsertDate(Query, spec);
        IsFilterPopupOpen = false;
        FocusSearchRequested?.Invoke();
    }

    private void ApplyTypeFilter(string? macroKey)
    {
        if (string.IsNullOrWhiteSpace(macroKey)) return;
        Query = QueryFilterTokens.UpsertTypeMacro(Query, macroKey);
        IsFilterPopupOpen = false;
        FocusSearchRequested?.Invoke();
    }

    private void ClearStructuredFilters()
    {
        Query = QueryFilterTokens.ClearStructured(Query);
        FocusSearchRequested?.Invoke();
    }

    private void SaveCurrentFilter()
    {
        var name = NewFilterName.Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrWhiteSpace(Query))
            return;
        var existing = SavedFilters.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            existing.Query = Query;
        else
            SavedFilters.Insert(0, new SavedFilter { Name = name, Query = Query });
        SyncSavedFiltersToSettings();
        PersistSettings();
        NewFilterName = string.Empty;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SavedFilters)));
    }

    private void ActivateSavedFilter(SavedFilter? filter)
    {
        if (filter is null || string.IsNullOrWhiteSpace(filter.Query)) return;
        Query = filter.Query;
        IsFilterPopupOpen = false;
        FocusSearchRequested?.Invoke();
    }

    private void DeleteSavedFilter(SavedFilter? filter)
    {
        if (filter is null) return;
        SavedFilters.Remove(filter);
        SyncSavedFiltersToSettings();
        PersistSettings();
    }

    private void OnCommonExcludeItemChanged(CommonExcludeItem? item)
    {
        if (_suppressExcludeSync || item is null)
            return;

        var catalog = ExcludePaths.CommonCatalog.FirstOrDefault(c => c.Id == item.Id);
        var prefix = catalog is null ? null : ExcludePaths.NormalizePrefix(catalog.PathTemplate);
        var owner = System.Windows.Application.Current?.MainWindow;

        if (item.IsChecked)
        {
            // Checking exclude → offer purge from index
            var choice = IndexSyncDialog.Show(owner,
                "Remove these folders from the index?\n\nYes — delete indexed paths under this folder.\nNo — hide them in results only.\nCancel — leave the checkbox unchanged.");
            if (choice == IndexSyncDialog.Choice.Cancel)
            {
                _suppressExcludeSync = true;
                try { item.SetCheckedSilent(false); }
                finally { _suppressExcludeSync = false; }
                return;
            }
            PersistCommonExcludes();
            if (choice == IndexSyncDialog.Choice.Yes && !string.IsNullOrEmpty(prefix))
            {
                try { _db.PurgePrefix(prefix); }
                catch (Exception ex) { ErrorLog.AppendFailure("PurgePrefix", ex, failedPath: prefix); }
            }
        }
        else
        {
            // Unchecking exclude → offer crawl into live index
            var choice = IndexSyncDialog.Show(owner,
                "Add these folders to the index now?\n\nYes — crawl into the existing index.\nNo — show them in results only if already indexed.\nCancel — leave the checkbox unchanged.");
            if (choice == IndexSyncDialog.Choice.Cancel)
            {
                _suppressExcludeSync = true;
                try { item.SetCheckedSilent(true); }
                finally { _suppressExcludeSync = false; }
                return;
            }
            PersistCommonExcludes();
            if (choice == IndexSyncDialog.Choice.Yes && !string.IsNullOrEmpty(prefix))
                StartCrawlIntoExisting(prefix);
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasActiveFilters)));
        ScheduleSearch();
    }

    private void PersistCommonExcludes()
    {
        _settings.CheckedCommonExcludeIds = CommonExcludes
            .Where(c => c.IsChecked)
            .Select(c => c.Id)
            .ToList();
        _settings.CommonExcludesInitialized = true;
        PersistSettings();
    }

    private void AddCustomExclude()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Exclude folder from Instant Find"
        };
        if (dlg.ShowDialog() != true)
            return;
        var path = dlg.FolderName?.Trim();
        if (string.IsNullOrWhiteSpace(path))
            return;
        if (CustomExcludePaths.Any(x => x.Equals(path, StringComparison.OrdinalIgnoreCase)))
            return;

        var owner = System.Windows.Application.Current?.MainWindow;
        var choice = IndexSyncDialog.Show(owner,
            "Remove these folders from the index?\n\nYes — delete indexed paths under this folder.\nNo — hide them in results only.\nCancel — do not add the exclude.");
        if (choice == IndexSyncDialog.Choice.Cancel)
            return;

        CustomExcludePaths.Add(path);
        SyncCustomExcludesToSettings();
        PersistSettings();
        if (choice == IndexSyncDialog.Choice.Yes)
        {
            try { _db.PurgePrefix(path); }
            catch (Exception ex) { ErrorLog.AppendFailure("PurgePrefix", ex, failedPath: path); }
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasActiveFilters)));
        ScheduleSearch();
    }

    private void RemoveCustomExclude(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        var match = CustomExcludePaths.FirstOrDefault(x => x.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return;

        var owner = System.Windows.Application.Current?.MainWindow;
        var choice = IndexSyncDialog.Show(owner,
            "Add these folders to the index now?\n\nYes — crawl into the existing index.\nNo — show them in results only if already indexed.\nCancel — keep the exclude.");
        if (choice == IndexSyncDialog.Choice.Cancel)
            return;

        CustomExcludePaths.Remove(match);
        SyncCustomExcludesToSettings();
        PersistSettings();
        if (choice == IndexSyncDialog.Choice.Yes)
            StartCrawlIntoExisting(match);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasActiveFilters)));
        ScheduleSearch();
    }

    /// <summary>
    /// Re-index a previously excluded folder into the live DB with status-strip progress.
    /// Cancel via the Index button (IsIndexing → Cancel → FileIndexer.Cancel).
    /// </summary>
    private void StartCrawlIntoExisting(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsIndexing)
            return;

        IsIndexing = true;
        StatusText = "0 items indexed - Indexing…";

        var progress = new Progress<IndexProgress>(p =>
        {
            if (p.Error is not null)
            {
                StatusText = p.Error;
                return;
            }
            if (!p.IsComplete && p.Message is not null)
                StatusText = p.Message;
            else if (!p.IsComplete)
                StatusText = $"{p.FilesIndexed:N0} items indexed - Indexing…";
        });

        _ = Task.Run(() =>
        {
            try
            {
                _indexer.CrawlIntoExisting(path, progress);
            }
            catch (OperationCanceledException)
            {
                /* reported via progress */
            }
            catch (Exception ex)
            {
                ErrorLog.AppendFailure("CrawlIntoExisting", ex, failedPath: path);
                _dispatcher.BeginInvoke(() =>
                {
                    StatusText = "Index failed: " + ex.Message;
                });
            }
            finally
            {
                _dispatcher.BeginInvoke(() =>
                {
                    IsIndexing = false;
                    // Drop "Indexing…" — restore Ready / results via search refresh
                    ScheduleSearch();
                });
            }
        });
    }

    private void CopyFullPath()
    {
        var target = ActionTarget;
        if (target is null) return;
        try { Clipboard.SetText(target.FullPath); }
        catch { /* clipboard busy */ }
    }

    private void CopyContainingPath()
    {
        var target = ActionTarget;
        if (target is null) return;
        try
        {
            var dir = target.IsDirectory
                ? target.FullPath
                : (Path.GetDirectoryName(target.FullPath) ?? target.FullPath);
            Clipboard.SetText(dir);
        }
        catch { /* clipboard busy */ }
    }

    private void SyncCustomExcludesToSettings()
    {
        _settings.CustomExcludePaths = CustomExcludePaths.ToList();
    }

    private void SyncSavedFiltersToSettings()
    {
        _settings.SavedFilters = SavedFilters.ToList();
    }

    private SearchOptions BuildSearchOptions()
    {
        return new SearchOptions
        {
            MatchMode = _settings.MatchMode,
            MatchCase = MatchCase,
            WholeWord = WholeWord,
            UseRegex = UseRegex,
            EnabledDrivePrefixes = DriveHelpers.ToPathPrefixes(_settings.EnabledDrives ?? new List<string>()),
            ExcludePathPrefixes = ExcludePaths.ResolveActivePrefixes(_settings)
        };
    }

    /// <summary>
    /// User-initiated search: shows spinner and "Searching…" status.
    /// </summary>
    private async Task RunSearchAsync()
    {
        var generation = 0;
        SearchOptions? options = null;
        var querySnapshot = string.Empty;
        CancellationToken token = default;
        try
        {
            querySnapshot = Query;
            // Own a generation for this user search so a silent refresh started
            // during debounce cannot apply over it. Query/filter changes already
            // bumped once; this bump is the search itself taking ownership.
            generation = Interlocked.Increment(ref _searchGeneration);
            try { _silentSearchCts?.Cancel(); } catch { /* ignore */ }
            token = ReplaceUserSearchCts();
            options = BuildSearchOptions();

            if (string.IsNullOrWhiteSpace(querySnapshot))
            {
                IsSearching = false;
                Results.Clear();
                StatusText = "Ready";
                await RefreshReadyStatusAsync(generation).ConfigureAwait(false);
                return;
            }

            IsSearching = true;
            StatusText = SearchStatusFormatter.Searching;

            if (options.EnabledDrivePrefixes.Count == 0)
            {
                await _dispatcher.InvokeAsync(() =>
                    ApplySearchResults(
                        Array.Empty<FileEntry>(),
                        generation,
                        querySnapshot,
                        options,
                        invalidRegex: false,
                        isUserSearch: true,
                        noDrivesSelected: true));
                return;
            }

            IReadOnlyList<FileEntry> hits;
            bool invalidRegex = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string route = "fts";
            hits = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var r = _search.Search(querySnapshot, options, out var inv);
                invalidRegex = inv;
                route = _db.LastSearchRoute;
                token.ThrowIfCancellationRequested();
                return r;
            }, token).ConfigureAwait(false);

            sw.Stop();
            var cancelled = token.IsCancellationRequested
                            || generation != Volatile.Read(ref _searchGeneration);
            var capped = !cancelled && hits.Count >= _settings.MaxResults;
            SearchTimingLog.Append(
                sw.Elapsed.TotalMilliseconds,
                cancelled ? 0 : hits.Count,
                capped,
                cancelled,
                route,
                querySnapshot,
                options.MatchCase,
                options.WholeWord,
                options.UseRegex,
                options.MatchMode.ToString(),
                options.EnabledDrivePrefixes.Count,
                options.ExcludePathPrefixes.Count);

            if (cancelled) return;

            await _dispatcher.InvokeAsync(() =>
                ApplySearchResults(hits, generation, querySnapshot, options, invalidRegex, isUserSearch: true));
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer query / filter / drive change.
        }
        catch (Exception ex)
        {
            ErrorLog.AppendFailure("RunSearchAsync", ex);
            await _dispatcher.InvokeAsync(() =>
            {
                if (generation == 0 || generation != _searchGeneration) return;
                IsSearching = false;
                StatusText = "Search error: " + ex.Message;
            });
        }
    }

    /// <summary>
    /// Watcher-driven refresh: re-query off UI thread, swap Results, update final
    /// status only. Never sets IsSearching or StatusText to "Searching…".
    /// Read-only: never prunes the index or drops rows because a path failed Exists.
    /// </summary>
    private async Task RunSilentRefreshAsync()
    {
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(() => { _ = RunSilentRefreshAsync(); });
            return;
        }

        if (_silentRefreshInFlight)
        {
            _silentRefreshPending = true;
            _silentRefreshGate.MarkNeeded();
            return;
        }

        var querySnapshot = Query;
        if (string.IsNullOrWhiteSpace(querySnapshot)) return;

        _silentRefreshInFlight = true;
        _silentRefreshPending = false;
        _silentRefreshGate.TryBegin();

        var generation = 0;
        SearchOptions? options = null;
        CancellationToken token = default;
        try
        {
            options = BuildSearchOptions();
            // Do not bump generation: that would orphan in-flight user searches and leave the spinner on.
            generation = Volatile.Read(ref _searchGeneration);
            token = ReplaceSilentSearchCts();

            if (options.EnabledDrivePrefixes.Count == 0)
            {
                ApplySearchResults(
                    Array.Empty<FileEntry>(),
                    generation,
                    querySnapshot,
                    options,
                    invalidRegex: false,
                    isUserSearch: false,
                    noDrivesSelected: true);
                return;
            }

            IReadOnlyList<FileEntry> hits;
            bool invalidRegex = false;
            hits = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var r = _search.Search(querySnapshot, options, out var inv);
                invalidRegex = inv;
                token.ThrowIfCancellationRequested();
                return r;
            }, token).ConfigureAwait(false);

            if (token.IsCancellationRequested) return;

            await _dispatcher.InvokeAsync(() =>
                ApplySearchResults(hits, generation, querySnapshot, options, invalidRegex, isUserSearch: false));
        }
        catch (OperationCanceledException)
        {
            // Superseded — keep prior results.
        }
        catch (Exception ex)
        {
            ErrorLog.AppendFailure("RunSilentRefreshAsync", ex);
            // Keep prior results/status on silent failure — no flicker.
        }
        finally
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                _silentRefreshInFlight = false;
                _silentRefreshGate.EndAndHasPending();
                if (_silentRefreshPending
                    && !_uiRefreshPaused
                    && !IsContextMenuOpen
                    && !IsIndexing
                    && !string.IsNullOrWhiteSpace(Query))
                {
                    _ = RunSilentRefreshAsync();
                }
            });
        }
    }

    private void ApplySearchResults(
        IReadOnlyList<FileEntry> hits,
        int generation,
        string querySnapshot,
        SearchOptions options,
        bool invalidRegex = false,
        bool isUserSearch = false,
        bool noDrivesSelected = false)
    {
        try
        {
            SearchOptions currentOptions;
            try
            {
                currentOptions = BuildSearchOptions();
            }
            catch (Exception ex)
            {
                ErrorLog.AppendFailure("ApplySearchResults.BuildSearchOptions", ex);
                if (isUserSearch && generation == _searchGeneration)
                    IsSearching = false;
                return;
            }

            // Ignore stale results if a newer search/refresh superseded this one,
            // or if the live query / options no longer match the captured request.
            if (!SearchRequestGuard.ShouldApply(
                    generation,
                    _searchGeneration,
                    querySnapshot,
                    Query,
                    options,
                    currentOptions))
            {
                return;
            }

            // Same ordered paths: keep row instances (selection / context menu).
            // Unchanged only if Size + ModifiedUtc also match; otherwise update in place
            // so SizeDisplay / ModifiedDisplay repaint without Clear().
            if (SameOrderedPaths(Results, hits))
            {
                if (!SameOrderedMetadata(Results, hits))
                    UpdateResultsMetadataInPlace(hits);

                if (isUserSearch)
                    IsSearching = false;
                UpdateResultsStatus(invalidRegex, noDrivesSelected);
                return;
            }

            var selectedPath = SelectedItem?.FullPath;
            var contextPath = ContextTarget?.FullPath;

            Results.Clear();
            foreach (var h in hits)
                Results.Add(h);

            // Preserve selection / context target when those paths still exist.
            if (selectedPath is not null)
            {
                SelectedItem = Results.FirstOrDefault(r =>
                    string.Equals(r.FullPath, selectedPath, StringComparison.OrdinalIgnoreCase));
            }

            if (contextPath is not null)
            {
                var stillThere = Results.FirstOrDefault(r =>
                    string.Equals(r.FullPath, contextPath, StringComparison.OrdinalIgnoreCase));
                if (stillThere is not null)
                    ContextTarget = stillThere;
                // else keep the captured ContextTarget so an open menu stays usable
            }

            // Only user searches may clear the spinner. Silent refresh never touched it.
            if (isUserSearch)
                IsSearching = false;
            UpdateResultsStatus(invalidRegex, noDrivesSelected);
        }
        catch (Exception ex)
        {
            ErrorLog.AppendFailure("ApplySearchResults", ex);
            if (isUserSearch && generation == _searchGeneration)
                IsSearching = false;
        }
    }

    private void UpdateResultsStatus(bool invalidRegex = false, bool noDrivesSelected = false)
    {
        if (string.IsNullOrWhiteSpace(Query))
        {
            var generation = Volatile.Read(ref _searchGeneration);
            StatusText = "Ready";
            _ = RefreshReadyStatusAsync(generation);
        }
        else
        {
            StatusText = SearchStatusFormatter.ForResults(
                Results.Count,
                _settings.MaxResults,
                invalidRegex,
                noDrivesSelected || NoDrivesSelected(),
                Query,
                _settings.MatchMode,
                UseRegex);
        }
    }

    private bool NoDrivesSelected()
        => (_settings.EnabledDrives?.Count ?? 0) == 0;

    private int BumpSearchGeneration()
    {
        CancelSearchWork();
        return Interlocked.Increment(ref _searchGeneration);
    }

    private void CancelSearchWork()
    {
        try { _userSearchCts?.Cancel(); } catch { /* already disposed */ }
        try { _silentSearchCts?.Cancel(); } catch { /* already disposed */ }
    }

    private CancellationToken ReplaceUserSearchCts()
    {
        var next = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _userSearchCts, next);
        try { prev?.Cancel(); } catch { /* ignore */ }
        try { prev?.Dispose(); } catch { /* ignore */ }
        return next.Token;
    }

    private CancellationToken ReplaceSilentSearchCts()
    {
        var next = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _silentSearchCts, next);
        try { prev?.Cancel(); } catch { /* ignore */ }
        try { prev?.Dispose(); } catch { /* ignore */ }
        return next.Token;
    }

    private async Task RefreshReadyStatusAsync(int generation)
    {
        long count;
        try
        {
            count = await Task.Run(() => _db.Count()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ErrorLog.AppendFailure("RefreshReadyStatusAsync", ex);
            return;
        }

        await _dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            if (generation != _searchGeneration) return;
            if (!string.IsNullOrWhiteSpace(Query)) return;
            StatusText = SearchStatusFormatter.ReadyIndexed(count);
        });
    }

    private void SubscribePowerModeChanged()
    {
        try
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _powerEventsSubscribed = true;
        }
        catch (Exception ex)
        {
            ErrorLog.AppendFailure("SubscribePowerModeChanged", ex);
        }
    }

    /// <summary>Unsubscribe sleep/wake notifications. Safe to call more than once.</summary>
    public void UnsubscribePowerModeChanged()
    {
        if (!_powerEventsSubscribed) return;
        try
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
        catch (Exception ex)
        {
            ErrorLog.AppendFailure("UnsubscribePowerModeChanged", ex);
        }
        finally
        {
            _powerEventsSubscribed = false;
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        if (_disposed) return;

        var serial = Interlocked.Increment(ref _resumeRefreshSerial);
        _dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                // Let drives / OneDrive settle after wake before re-querying.
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
                if (_disposed) return;
                if (serial != Volatile.Read(ref _resumeRefreshSerial)) return;
                OnSystemResumed();
            }
            catch (Exception ex)
            {
                ErrorLog.AppendFailure("OnPowerModeChanged", ex);
            }
        }));
    }

    /// <summary>
    /// Hook after system resume. Re-runs the current query without mutating the index.
    /// Indexer / watcher code can extend this later.
    /// </summary>
    public void OnSystemResumed()
    {
        if (_disposed) return;
        if (IsIndexing) return;
        if (string.IsNullOrWhiteSpace(Query)) return;
        if (IsContextMenuOpen || _uiRefreshPaused)
        {
            _silentRefreshPending = true;
            _silentRefreshGate.Defer();
            return;
        }
        _ = RunSilentRefreshAsync();
    }

    private static bool SameOrderedPaths(IList<FileEntry> current, IReadOnlyList<FileEntry> hits)
    {
        if (current.Count != hits.Count) return false;
        for (var i = 0; i < hits.Count; i++)
        {
            if (!string.Equals(current[i].FullPath, hits[i].FullPath, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static bool SameOrderedMetadata(IList<FileEntry> current, IReadOnlyList<FileEntry> hits)
    {
        for (var i = 0; i < hits.Count; i++)
        {
            if (current[i].Size != hits[i].Size) return false;
            if (current[i].ModifiedUtc != hits[i].ModifiedUtc) return false;
        }
        return true;
    }

    private void UpdateResultsMetadataInPlace(IReadOnlyList<FileEntry> hits)
    {
        for (var i = 0; i < hits.Count; i++)
        {
            var row = Results[i];
            var h = hits[i];
            row.Id = h.Id;
            row.Size = h.Size;
            row.ModifiedUtc = h.ModifiedUtc;
        }
    }

    private void OnIndexButton()
    {
        if (IsIndexing)
        {
            _indexer.Cancel();
            return;
        }

        var confirm = MessageBox.Show(
            "Rebuild the entire index? This can take a while.",
            "Instant Find",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        _ = RebuildIndexAsync();
    }

    public async Task RebuildIndexAsync()
    {
        if (IsIndexing) return;
        IsIndexing = true;
        StatusText = "Preparing rebuild…";
        // Pause watchers + wait for prune so index.db is not held during rebuild swap
        _watcher.PauseForRebuild();

        var progress = new Progress<IndexProgress>(p =>
        {
            StatusText = p.StatusText;
            if (p.IsComplete)
            {
                IsIndexing = false;
                if (p.Error is not null)
                    StatusText = p.Error;
                else
                    StatusText = p.RebuildCompleteStatus;

                // Always restart watchers — including cancel (previous index kept)
                _watcher.ResumeAfterRebuild(DriveHelpers.FilterIndexableRoots(_settings.IndexedRoots));

                if (p.Error is null)
                    _ = RunSearchAsync();
                else if (!string.IsNullOrWhiteSpace(Query))
                    _ = RunSilentRefreshAsync();
            }
        });

        try
        {
            await _indexer.RunFullIndexAsync(progress);
        }
        catch (Exception ex)
        {
            IsIndexing = false;
            ErrorLog.AppendFailure(
                "RebuildIndexAsync",
                ex,
                failedPath: _db.LastFailedFilePath ?? _db.DatabasePath,
                liveDbPath: _db.DatabasePath,
                rebuildDbPath: IndexDatabase.GetRebuildPath(_db.DatabasePath));
            StatusText = "Index failed: " + ex.Message
                         + $" See {ErrorLog.FileName} next to InstantFind.exe.";
            _watcher.ResumeAfterRebuild(DriveHelpers.FilterIndexableRoots(_settings.IndexedRoots));
        }
    }

    public void OpenSelected()
    {
        var target = ActionTarget;
        if (target is null) return;
        try
        {
            BeginOpening();
            var psi = new ProcessStartInfo
            {
                FileName = target.FullPath,
                UseShellExecute = true
            };
            Process.Start(psi);
            ScheduleEndOpening();
        }
        catch (Exception ex)
        {
            CancelOpening();
            MessageBox.Show("Could not open: " + ex.Message, "Instant Find", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void OpenContainingFolder()
    {
        var target = ActionTarget;
        if (target is null) return;
        try
        {
            BeginOpening();
            if (target.IsDirectory)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = target.FullPath,
                    UseShellExecute = true
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{target.FullPath}\"",
                    UseShellExecute = true
                });
            }
            ScheduleEndOpening();
        }
        catch (Exception ex)
        {
            CancelOpening();
            MessageBox.Show("Could not open folder: " + ex.Message, "Instant Find", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void EditWithNotepadPp()
    {
        var target = ActionTarget;
        if (target is null || target.IsDirectory) return;

        var npp = FindNotepadPp();
        if (npp is null)
        {
            MessageBox.Show(
                "Notepad++ was not found. Install it or add notepad++.exe to PATH.",
                "Instant Find",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        try
        {
            BeginOpening();
            Process.Start(new ProcessStartInfo
            {
                FileName = npp,
                Arguments = $"\"{target.FullPath}\"",
                UseShellExecute = false
            });
            ScheduleEndOpening();
        }
        catch (Exception ex)
        {
            CancelOpening();
            MessageBox.Show(
                "Could not start Notepad++: " + ex.Message,
                "Instant Find",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }


    private string? GetSelectedFolderPath()
    {
        var target = ActionTarget;
        if (target is null) return null;
        return target.IsDirectory
            ? target.FullPath
            : target.Directory;
    }

    public void OpenInCommandPrompt()
    {
        var folder = GetSelectedFolderPath();
        if (string.IsNullOrWhiteSpace(folder)) return;

        try
        {
            BeginOpening();
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/k cd /d \"{folder}\"",
                UseShellExecute = true
            });
            ScheduleEndOpening();
        }
        catch (Exception ex)
        {
            CancelOpening();
            MessageBox.Show(
                "Could not open Command Prompt: " + ex.Message,
                "Instant Find",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    public void OpenInGitBash()
    {
        var folder = GetSelectedFolderPath();
        if (string.IsNullOrWhiteSpace(folder)) return;

        var bash = FindGitBash();
        if (bash is null)
        {
            MessageBox.Show(
                "Git Bash was not found. Install Git for Windows or add bash.exe to PATH.",
                "Instant Find",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        try
        {
            BeginOpening();
            Process.Start(new ProcessStartInfo
            {
                FileName = bash,
                Arguments = $"--cd=\"{folder}\"",
                UseShellExecute = false
            });
            ScheduleEndOpening();
        }
        catch (Exception ex)
        {
            CancelOpening();
            MessageBox.Show(
                "Could not start Git Bash: " + ex.Message,
                "Instant Find",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    public void OpenWithExe(string? exePath)
    {
        var target = ActionTarget;
        if (target is null || target.IsDirectory) return;
        if (string.IsNullOrWhiteSpace(exePath)) return;

        if (!File.Exists(exePath))
        {
            MessageBox.Show(
                "Application not found:\n" + exePath,
                "Instant Find",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        try
        {
            BeginOpening();
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "\"" + target.FullPath + "\"",
                UseShellExecute = false
            });
            RememberOpenWithFavorite(exePath);
            ScheduleEndOpening();
        }
        catch (Exception ex)
        {
            CancelOpening();
            MessageBox.Show(
                "Could not open with that app: " + ex.Message,
                "Instant Find",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void BeginOpening()
    {
        if (!IsOpening)
            _statusBeforeOpening = StatusText;
        IsOpening = true;
        StatusText = "Opening…";
    }

    /// <summary>Process.Start returned — hold the overlay ~600ms, then restore status.</summary>
    private void ScheduleEndOpening()
    {
        _openingTimer?.Stop();
        _openingTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _openingTimer.Tick -= OpeningTimer_Tick;
        _openingTimer.Tick += OpeningTimer_Tick;
        _openingTimer.Start();
    }

    private void OpeningTimer_Tick(object? sender, EventArgs e)
    {
        _openingTimer?.Stop();
        EndOpeningRestoreStatus();
    }

    private void CancelOpening()
    {
        _openingTimer?.Stop();
        EndOpeningRestoreStatus();
    }

    private void EndOpeningRestoreStatus()
    {
        IsOpening = false;
        if (_statusBeforeOpening is not null)
        {
            StatusText = _statusBeforeOpening;
            _statusBeforeOpening = null;
        }
    }

    public void ChooseOpenWithApp()
    {
        var target = ActionTarget;
        if (target is null || target.IsDirectory) return;

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose an application",
            Filter = "Programs (*.exe)|*.exe|All files (*.*)|*.*",
            DefaultExt = ".exe",
            CheckFileExists = true
        };

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(pf) && Directory.Exists(pf))
            dlg.InitialDirectory = pf;

        if (dlg.ShowDialog() != true)
            return;

        OpenWithExe(dlg.FileName);
    }

    private void RememberOpenWithFavorite(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        exePath = exePath.Trim();

        // Move to front / insert
        for (var i = OpenWithFavorites.Count - 1; i >= 0; i--)
        {
            if (string.Equals(OpenWithFavorites[i].ExePath, exePath, StringComparison.OrdinalIgnoreCase))
                OpenWithFavorites.RemoveAt(i);
        }
        OpenWithFavorites.Insert(0, new OpenWithFavorite(exePath));
        while (OpenWithFavorites.Count > 8)
            OpenWithFavorites.RemoveAt(OpenWithFavorites.Count - 1);

        SyncOpenWithFavoritesToSettings();
        PersistSettings();
        CommandManager.InvalidateRequerySuggested();
    }

    private void SyncOpenWithFavoritesToSettings()
    {
        _settings.OpenWithFavorites = OpenWithFavorites.Select(f => f.ExePath).ToList();
    }

    private static string? FindGitBash()
    {
        var candidates = new List<string>();

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (!string.IsNullOrEmpty(pf))
            candidates.Add(Path.Combine(pf, "Git", "bin", "bash.exe"));
        if (!string.IsNullOrEmpty(pf86))
            candidates.Add(Path.Combine(pf86, "Git", "bin", "bash.exe"));
        if (!string.IsNullOrEmpty(local))
            candidates.Add(Path.Combine(local, "Programs", "Git", "bin", "bash.exe"));

        candidates.Add(@"C:\Program Files\Git\bin\bash.exe");
        candidates.Add(@"C:\Program Files (x86)\Git\bin\bash.exe");

        foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(c))
                return c;
        }

        try
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var full = Path.Combine(dir.Trim('"'), "bash.exe");
                    if (File.Exists(full))
                        return full;
                }
                catch { }
            }
        }
        catch { }

        return null;
    }

    private static string? FindNotepadPp()
    {
        var candidates = new List<string>();

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (!string.IsNullOrEmpty(pf))
            candidates.Add(Path.Combine(pf, "Notepad++", "notepad++.exe"));
        if (!string.IsNullOrEmpty(pf86))
            candidates.Add(Path.Combine(pf86, "Notepad++", "notepad++.exe"));
        if (!string.IsNullOrEmpty(local))
            candidates.Add(Path.Combine(local, "Programs", "Notepad++", "notepad++.exe"));

        // Common alternate install roots
        candidates.Add(@"C:\Program Files\Notepad++\notepad++.exe");
        candidates.Add(@"C:\Program Files (x86)\Notepad++\notepad++.exe");

        foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(c))
                return c;
        }

        // PATH lookup
        try
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var full = Path.Combine(dir.Trim('"'), "notepad++.exe");
                    if (File.Exists(full))
                        return full;
                }
                catch { }
            }
        }
        catch { }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _searchGeneration);
        Interlocked.Increment(ref _resumeRefreshSerial);
        CancelSearchWork();
        try { _userSearchCts?.Dispose(); } catch { /* ignore */ }
        try { _silentSearchCts?.Dispose(); } catch { /* ignore */ }
        _userSearchCts = null;
        _silentSearchCts = null;
        UnsubscribePowerModeChanged();
        _debounce.Stop();
        _openingTimer?.Stop();
        _watcher.IndexMutated -= OnIndexMutated;
        _watcher.Dispose();
        _indexer.Cancel();
        _db.Dispose();
        SyncEnabledDrivesFromChips();
        _settings.MatchCase = MatchCase;
        _settings.WholeWord = WholeWord;
        _settings.UseRegex = UseRegex;
        _settings.ShowExtensionColumn = ShowExtensionColumn;
        _settings.ShowAttributesColumn = ShowAttributesColumn;
        SyncOpenWithFavoritesToSettings();
        SyncSavedFiltersToSettings();
        _settingsService.Save(_settings);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Predicate<object?>? _canExecute;

    public RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}
