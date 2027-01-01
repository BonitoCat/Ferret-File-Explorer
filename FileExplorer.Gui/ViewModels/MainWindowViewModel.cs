using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using FileExplorer.Core.Addons;
using FileExplorer.Core.Entries;
using FileExplorer.Core.Interfaces;
using FileExplorer.Core.Models;
using FileExplorer.Core.Rules;
using FileExplorer.Core.Services;
using FileExplorer.Core.States;
using FileExplorer.Core.Utilities;
using FileExplorer.Gui.Models;
using FileExplorer.Gui.Services;
using LoggerLib;

namespace FileExplorer.Gui.ViewModels;

public class MainWindowViewModel : ViewModelBase, IDisposable
{
    private readonly FileSystemService _fileService = new();
    private readonly FileOperationService _operationService = new();
    private FileUndoService? _undoHistory;
    private readonly FileExecutionService _executionService = new();
    private readonly BookmarkService _bookmarkService = new();
    private readonly NetworkService _networkService = new();
    private readonly HashSet<string> _connectingShares = new(StringComparer.OrdinalIgnoreCase);
    private readonly NetworkBookmarkService _networkBookmarkService = new();
    private readonly string _associationsPath;

    private string _searchQuery = "";
    private bool _searchSubfolders = GuiSettings.SearchSubfolders;
    private string? _remoteSubfolderSearchPath;
    private bool _isNetworkPath;
    private DispatcherTimer? _searchTimer;
    private bool _showHiddenFiles = GuiSettings.ShowHiddenFiles;
    private int _gridNameLines = NormalizeGridNameLines(GuiSettings.GridNameLines);
    private FileItemComparer _sortComparer = new(Enum.TryParse(GuiSettings.SortColumn, out SortColumn column) ? column : SortColumn.Name, GuiSettings.SortDescending);
    private string _statusText = "";
    private DateTime _statusHoldUntil;
    private bool _isGridView = GuiSettings.GridView;
    private bool _isDualPane;
    private bool _isTriplePane;
    private double _colNameWidth = 260;
    private const string NameColumnId = "name";
    private const double NameColumnMinWidth = 100;
    public event Action<string>? ScriptOpenRequested;
    public event Action<NetworkConnectionInfo>? NetworkLoginRequested;
    public event Action<PaneViewModel, string, bool>? NetworkServerLoginRequested;
    public event Action<string>? AccessDenied;
    public event Action<string>? DirectoryAccessDenied;
    public event Action<string>? BrokenLinkOpened;
    public event Action<string, IReadOnlyList<string>>? TransferCompleted;

    public FileUndoService UndoHistory => _undoHistory ??= new(_operationService);
    public Func<TransferConflict, Task<ConflictResolution>>? ConflictResolver { get; set; }
    public Func<string, Task<bool>>? ElevationConfirm { get; set; }
    public Func<string, Task<string?>>? PasswordPrompt { get; set; }
    public Func<string, Task<bool>>? PermanentDeleteConfirm { get; set; }
    public Func<string, Task<bool>>? BringConfirm { get; set; }
    private bool _isPathEditing;
    private PaneViewModel _activePane;
    private OperationProgressViewModel? _selectedOperation;
    private bool _showAllOperations = GuiSettings.OperationsExpanded;
    private int _externalLoadingCount;
    private int _addonErrorCount;


    public bool IsGridView
    {
        get => _isGridView;
        set
        {
            if (SetProperty(ref _isGridView, value))
            {
                GuiSettings.GridView = value;
                OnPropertyChanged(nameof(IsListView));
            }
        }
    }

    public bool IsListView
    {
        get => !_isGridView;
        set
        {
            if (value != !_isGridView)
            {
                IsGridView = !value;
            }
        }
    }

    public double ColNameWidth
    {
        get => _colNameWidth;
        set => SetProperty(ref _colNameWidth, value);
    }

    public ListColumns Columns { get; } = new();

    public double ColSizeWidth
    {
        get => Columns.Size.Width;
        set => Columns.Size.Width = value;
    }

    public double ColTypeWidth
    {
        get => Columns.Type.Width;
        set => Columns.Type.Width = value;
    }

    public double ColModifiedWidth
    {
        get => Columns.Modified.Width;
        set => Columns.Modified.Width = value;
    }

    public void SaveColumnWidths()
    {
        IEnumerable<string> widths = Columns.All.Select(c => $"{c.Id}={c.Width.ToString(CultureInfo.InvariantCulture)}");
        GuiSettings.ColumnWidths = string.Join(',', widths.Prepend($"{NameColumnId}={ColNameWidth.ToString(CultureInfo.InvariantCulture)}"));
    }

    private void LoadColumnWidths()
    {
        string? saved = GuiSettings.ColumnWidths;
        if (saved == null)
        {
            return;
        }

        foreach (string entry in saved.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int separator = entry.IndexOf('=');
            if (separator <= 0 || !double.TryParse(entry[(separator + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double width))
            {
                continue;
            }

            string id = entry[..separator];
            if (id == NameColumnId)
            {
                _colNameWidth = Math.Max(NameColumnMinWidth, width);
                continue;
            }

            ListColumn? column = Columns.Find(id);
            if (column != null)
            {
                column.Width = Math.Max(column.MinWidth, width);
            }
        }
    }

    public ObservableCollection<OperationProgressViewModel> Operations { get; } = new();

    public ObservableCollection<AddonStatusItemViewModel> AddonStatusItems { get; } = new();

    public OperationProgressViewModel? SelectedOperation
    {
        get => _selectedOperation;
        set
        {
            if (!SetProperty(ref _selectedOperation, value))
            {
                return;
            }

            foreach (OperationProgressViewModel operation in Operations)
            {
                operation.IsSelected = operation == value;
            }
        }
    }

    public bool IsOperationInProgress => Operations.Count > 0;

    public bool HasMultipleOperations => Operations.Count > 1;

    public bool ShowAllOperations
    {
        get => _showAllOperations;
        set
        {
            if (SetProperty(ref _showAllOperations, value))
            {
                GuiSettings.OperationsExpanded = value;
                OnPropertyChanged(nameof(ShowOperationList));
            }
        }
    }

    public bool ShowOperationList => ShowAllOperations && HasMultipleOperations;

    public string OperationCountText => LocalizationService.Format("OperationCount", Operations.Count);

    public string OperationPosition => SelectedOperation == null ? "" : $"{Operations.IndexOf(SelectedOperation) + 1} / {Operations.Count}";

    public int AddonErrorCount
    {
        get => _addonErrorCount;
        set
        {
            if (SetProperty(ref _addonErrorCount, value))
            {
                OnPropertyChanged(nameof(HasAddonErrors));
            }
        }
    }

    public bool HasAddonErrors => AddonErrorCount > 0;

    public void AddOperation(OperationProgressViewModel operation)
    {
        Operations.Add(operation);
        SelectedOperation = operation;
        NotifyOperationsChanged();
    }

    public void RemoveOperation(OperationProgressViewModel operation)
    {
        int index = Operations.IndexOf(operation);
        if (index < 0)
        {
            return;
        }

        Operations.RemoveAt(index);
        if (SelectedOperation == operation)
        {
            SelectedOperation = Operations.Count == 0 ? null : Operations[Math.Min(index, Operations.Count - 1)];
        }

        NotifyOperationsChanged();
    }

    public void CycleOperation(int offset)
    {
        if (Operations.Count == 0)
        {
            return;
        }

        int index = SelectedOperation == null ? 0 : Operations.IndexOf(SelectedOperation);
        SelectedOperation = Operations[((index + offset) % Operations.Count + Operations.Count) % Operations.Count];
        OnPropertyChanged(nameof(OperationPosition));
    }

    public void SelectOperation(OperationProgressViewModel operation)
    {
        if (!Operations.Contains(operation))
        {
            return;
        }

        SelectedOperation = operation;
        OnPropertyChanged(nameof(OperationPosition));
    }

    public void SetExternalLoading(bool loading)
    {
        _externalLoadingCount = Math.Max(0, _externalLoadingCount + (loading ? 1 : -1));
        foreach (PaneViewModel pane in Panes)
        {
            pane.IsExternalLoading = _externalLoadingCount > 0;
        }
    }

    private void NotifyOperationsChanged()
    {
        OnPropertyChanged(nameof(IsOperationInProgress));
        OnPropertyChanged(nameof(HasMultipleOperations));
        OnPropertyChanged(nameof(ShowOperationList));
        OnPropertyChanged(nameof(OperationCountText));
        OnPropertyChanged(nameof(OperationPosition));
    }

    public PaneViewModel Pane1 { get; }
    public PaneViewModel Pane2 { get; }
    public PaneViewModel Pane3 { get; }
    public IEnumerable<PaneViewModel> Panes => [Pane1, Pane2, Pane3];

    public IReadOnlyList<PaneViewModel> VisiblePanes
    {
        get
        {
            if (IsTriplePane)
            {
                return [Pane1, Pane2, Pane3];
            }

            return IsDualPane ? [Pane1, Pane2] : [Pane1];
        }
    }

    private static readonly TimeSpan TransferSettleTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan StatusMessageHold = TimeSpan.FromSeconds(4);
    public IEnumerable<FileItemViewModel> AllItems => Pane1.Items.Concat(Pane2.Items).Concat(Pane3.Items);

    public PaneViewModel ActivePane
    {
        get => _activePane;
        set
        {
            if (_activePane == value)
            {
                return;
            }

            RunPendingSearch();
            _activePane.IsActive = false;
            _activePane = value;
            _activePane.IsActive = true;
            OnPropertyChanged(nameof(ActivePane));
            OnActivePathChanged();
            SetProperty(ref _searchQuery, value.SearchPattern ?? "", nameof(SearchQuery));
        }
    }

    public bool IsDualPane
    {
        get => _isDualPane;
        set
        {
            if (_isDualPane == value)
            {
                return;
            }

            if (!value)
            {
                IsTriplePane = false;
                ActivePane = Pane1;
                Pane2.Close();
            }

            _isDualPane = value;
            OnPropertyChanged(nameof(IsDualPane));
            OnPropertyChanged(nameof(SecondaryPaneMinWidth));
            OnPropertyChanged(nameof(CanAddPane));

            if (value && !Pane2.IsOpen)
            {
                Pane2.NavigateTo(Pane1.CurrentPath);
            }
        }
    }

    public double SecondaryPaneMinWidth => IsDualPane ? 200 : 0;

    public bool IsTriplePane
    {
        get => _isTriplePane;
        private set
        {
            if (_isTriplePane == value)
            {
                return;
            }

            if (!value)
            {
                if (ActivePane == Pane3)
                {
                    ActivePane = Pane2;
                }

                Pane3.Close();
            }

            _isTriplePane = value;
            OnPropertyChanged(nameof(IsTriplePane));
            OnPropertyChanged(nameof(TertiaryPaneMinWidth));
            OnPropertyChanged(nameof(CanAddPane));

            if (value && !Pane3.IsOpen)
            {
                Pane3.NavigateTo(ActivePane.CurrentPath);
            }
        }
    }

    public double TertiaryPaneMinWidth => IsTriplePane ? 200 : 0;

    public bool CanAddPane => !IsTriplePane;

    public bool IsPathEditing
    {
        get => _isPathEditing;
        set => SetProperty(ref _isPathEditing, value);
    }

    public static bool IsArchiveFile(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext == ".zip" || ext == ".7z" || ext == ".tar" || ext == ".gz" || ext == ".xz" || ext == ".bz2" || ext == ".zst" || ext == ".rar" || ext == ".deb" || ext == ".tgz";
    }

    public void ResetPlacesOrder()
    {
        _sidebarOrder.ResetLayout();
        _sectionOrder = new(DefaultSectionOrder);
        LoadPlaces();
    }

    public ObservableCollection<PlaceItem> Places { get; } = new();
    public ObservableCollection<BreadcrumbItem> Breadcrumbs { get; } = new();

    public string CurrentPath => ActivePane.CurrentPath;

    private const string AppTitle = "Ferret";

    public string CurrentLocationName
    {
        get
        {
            string path = CurrentPath;
            if (string.IsNullOrEmpty(path))
            {
                return AppTitle;
            }

            if (PathManager.IsSameOrAncestor(LocationResolver.TrashFilesDir, path))
            {
                return LocalizationService.Get("Trash");
            }

            string? name = Breadcrumbs.FirstOrDefault(c => c.IsCurrent)?.Name ?? BuildBreadcrumbs(path).LastOrDefault()?.Name;
            return string.IsNullOrWhiteSpace(name) ? AppTitle : name;
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                ScheduleSearch();
            }
        }
    }

    // Every subfolder on a network drive is a slow request, so there it has to be turned on for each folder.
    public bool SearchSubfolders
    {
        get => _isNetworkPath ? _remoteSubfolderSearchPath == CurrentPath : _searchSubfolders;
        set
        {
            if (SearchSubfolders == value)
            {
                return;
            }

            if (_isNetworkPath)
            {
                _remoteSubfolderSearchPath = value ? CurrentPath : null;
            }
            else
            {
                _searchSubfolders = value;
                GuiSettings.SearchSubfolders = value;
            }

            OnPropertyChanged(nameof(SearchSubfolders));
            if (!string.IsNullOrEmpty(SearchQuery))
            {
                RunSearch();
            }
        }
    }

    public bool CanSearchSubfolders => !ActivePane.IsVirtual;

    private void ScheduleSearch()
    {
        if (string.IsNullOrEmpty(SearchQuery))
        {
            RunSearch();
            return;
        }

        ActivePane.StopSearch();
        _searchTimer ??= new(SearchDelay, DispatcherPriority.Normal, (_, _) => RunSearch());
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void RunSearch()
    {
        _searchTimer?.Stop();
        ActivePane.Reload(SearchQuery, SearchSubfolders);
    }

    public void RunPendingSearch()
    {
        if (_searchTimer?.IsEnabled == true)
        {
            RunSearch();
        }
    }

    private void ClearSearchAfterNavigation()
    {
        if (ActivePane.SearchPattern == null && !string.IsNullOrEmpty(SearchQuery))
        {
            _searchTimer?.Stop();
            SetProperty(ref _searchQuery, "", nameof(SearchQuery));
        }
    }

    public bool ShowHiddenFiles
    {
        get => _showHiddenFiles;
        set
        {
            if (SetProperty(ref _showHiddenFiles, value))
            {
                GuiSettings.ShowHiddenFiles = value;
                Logger.LogI($"Toggled hidden files: {value}");
                ReloadPanes(true);
            }
        }
    }

    public int GridNameLines
    {
        get => _gridNameLines;
        set
        {
            if (SetProperty(ref _gridNameLines, NormalizeGridNameLines(value)))
            {
                GuiSettings.GridNameLines = _gridNameLines;
            }
        }
    }

    public SortColumn SortColumn => _sortComparer.Column;
    public bool SortDescending => _sortComparer.Descending;
    public bool IsSortedByName => SortColumn == SortColumn.Name;
    public bool IsSortedBySize => SortColumn == SortColumn.Size;
    public bool IsSortedByType => SortColumn == SortColumn.Type;
    public bool IsSortedByModified => SortColumn == SortColumn.Modified;
    public IImage? SortArrowIcon => IconService.Get(SortDescending ? "arrow-down" : "arrow-up");

    public void ToggleSort(SortColumn column)
    {
        SetSort(column, column == SortColumn && !SortDescending);
    }

    public void SetSort(SortColumn column, bool descending)
    {
        if (column == SortColumn && descending == SortDescending)
        {
            return;
        }

        _sortComparer = new(column, descending);
        GuiSettings.SortColumn = column.ToString();
        GuiSettings.SortDescending = descending;
        Logger.LogI($"Sorting by {column} ({(descending ? "descending" : "ascending")})");

        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortDescending));
        OnPropertyChanged(nameof(IsSortedByName));
        OnPropertyChanged(nameof(IsSortedBySize));
        OnPropertyChanged(nameof(IsSortedByType));
        OnPropertyChanged(nameof(IsSortedByModified));
        OnPropertyChanged(nameof(SortArrowIcon));

        foreach (PaneViewModel pane in Panes)
        {
            pane.ApplySort(_sortComparer);
        }
    }

    private static int NormalizeGridNameLines(int lines)
    {
        return lines is 0 or 2 or 3 ? lines : 3;
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public void ShowStatusMessage(string text)
    {
        _statusHoldUntil = DateTime.UtcNow + StatusMessageHold;
        StatusText = text;
    }

    public bool CanGoBack => ActivePane.CanGoBack;
    public bool CanGoForward => ActivePane.CanGoForward;
    public bool CanGoUp => ActivePane.CanGoUp;

    public FilePickerOptions? PickerOptions { get; }

    public bool IsPickerMode => PickerOptions != null && PickerOptions.Mode != PickerMode.None;
    public bool IsPrivilegedProcess => Environment.IsPrivilegedProcess || Environment.UserName == "root";

    public PickerMode PickerMode => PickerOptions?.Mode ?? PickerMode.None;

    public string PickerTargetLabel => PickerMode switch
    {
        PickerMode.Folder => LocalizationService.Get("PickerFolderLabel"),
        PickerMode.Save => LocalizationService.Get("PickerNameLabel"),
        _ => LocalizationService.Get("PickerFileLabel"),
    };

    public string PickerActionButtonText => PickerOptions?.ActionButtonText ?? PickerMode switch
    {
        PickerMode.Folder => LocalizationService.Get("SelectFolder"),
        PickerMode.Save => LocalizationService.Get("Save"),
        _ => LocalizationService.Get("Open"),
    };

    public IReadOnlyList<PickerFilter> PickerFilters => PickerOptions?.Filters ?? [];

    public bool HasPickerFilters => PickerFilters.Count > 0;

    private PickerFilter? _selectedPickerFilter;
    private List<Regex> _pickerFilterPatterns = new();

    public PickerFilter? SelectedPickerFilter
    {
        get => _selectedPickerFilter;
        set
        {
            if (!SetProperty(ref _selectedPickerFilter, value))
            {
                return;
            }

            _pickerFilterPatterns = value == null ? new() : value.Patterns.Select(GlobToRegex).ToList();
            ReloadPanes(true);
        }
    }

    public Func<string, Task<bool>>? OverwriteConfirmer { get; set; }

    private string _pickerSelectedName = string.Empty;

    public string PickerSelectedName
    {
        get => _pickerSelectedName;
        set => SetProperty(ref _pickerSelectedName, value);
    }

    public event Action<FilePickerResult>? PickerCompleted;

    public MainWindowViewModel() : this(null, null)
    {
    }

    public MainWindowViewModel(string? initialPath) : this(initialPath, null)
    {
    }

    public MainWindowViewModel(string? initialPath, FilePickerOptions? pickerOptions)
    {
        PickerOptions = pickerOptions;
        _selectedPickerFilter = pickerOptions?.Filters.FirstOrDefault();
        _pickerFilterPatterns = _selectedPickerFilter?.Patterns.Select(GlobToRegex).ToList() ?? new();
        _pickerSelectedName = pickerOptions?.InitialName ?? "";
        LoadColumnWidths();

        Pane1 = CreatePane();
        Pane2 = CreatePane();
        Pane3 = CreatePane();
        _activePane = Pane1;
        Pane1.IsActive = true;

        string configDir = AppPaths.DataDir;
        _associationsPath = Path.Combine(configDir, "associations.json");
        LoadSectionOrder();
        Task.Run(() =>
        {
            try
            {
                AppPaths.EnsureDir(configDir);
                MigrateLegacyAssociations();
            }
            catch
            {
            }
        });

        string startPath = LocationResolver.Resolve(initialPath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string? pendingNetworkPath = null;
        if (IsNetworkUri(startPath) && !NetworkBrowseService.IsBrowseLocation(startPath))
        {
            pendingNetworkPath = startPath;
            startPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (string.IsNullOrEmpty(startPath) || !PaneViewModel.IsNavigable(startPath))
        {
            startPath = "/";
        }

        _executionService.OnOpenTerminalForExecutable = path => RunInTerminal(path, [path], false);

        LoadPlaces();
        StartDeviceMonitoring();
        Pane1.NavigateTo(startPath);

        if (pendingNetworkPath != null)
        {
            NavigateTo(pendingNetworkPath);
        }
    }

    private PaneViewModel CreatePane()
    {
        PaneViewModel pane = new(_fileService, () => ShowHiddenFiles);
        pane.ApplySort(_sortComparer);
        if (PickerOptions?.Filters.Count > 0)
        {
            pane.FileFilter = MatchesPickerFilter;
        }

        pane.PropertyChanged += OnPanePropertyChanged;
        pane.ContentChanged += OnPaneContentChanged;
        pane.SelectionChanged += OnPaneContentChanged;
        pane.LoadFailed += OnPaneLoadFailed;
        pane.LoginRequired += OnPaneLoginRequired;
        return pane;
    }

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender != ActivePane)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(PaneViewModel.CurrentPath):
                ClearSearchAfterNavigation();
                OnActivePathChanged();
                break;

            case nameof(PaneViewModel.IsLoading):
                UpdateStatus();
                break;

            case nameof(PaneViewModel.SelectedItem):
                OnActiveSelectedItemChanged();
                break;
        }
    }

    private void OnPaneLoginRequired(PaneViewModel pane, string path, bool rejected)
    {
        NetworkServerLoginRequested?.Invoke(pane, path, rejected);
    }

    private void OnPaneLoadFailed(PaneViewModel pane, string error)
    {
        if (pane != ActivePane)
        {
            return;
        }

        StatusText = LocalizationService.Format(NetworkBrowseService.IsBrowseLocation(pane.CurrentPath) ? "NetworkBrowseFailed" : "FolderLoadFailed", error);
    }

    private void OnPaneContentChanged(PaneViewModel pane)
    {
        if (pane == ActivePane)
        {
            UpdateStatus();
        }
    }

    private void OnActivePathChanged()
    {
        _isNetworkPath = MountTable.IsOnNetwork(CurrentPath);
        if (_remoteSubfolderSearchPath != CurrentPath)
        {
            _remoteSubfolderSearchPath = null;
        }

        UpdateActiveBreadcrumbs();
        OnPropertyChanged(nameof(CurrentPath));
        OnPropertyChanged(nameof(SearchSubfolders));
        OnPropertyChanged(nameof(CanSearchSubfolders));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(CanGoUp));
        UpdateStatus();
        GuiInstanceRegistry.Update(Environment.ProcessId, CurrentPath);
    }

    private void OnActiveSelectedItemChanged()
    {
        FileItemViewModel? selected = ActivePane.SelectedItem;

        if (!IsPickerMode || selected == null)
        {
            return;
        }

        if (((PickerMode is PickerMode.File or PickerMode.Save) && !selected.IsDirectory) || (PickerMode == PickerMode.Folder && selected.IsDirectory))
        {
            PickerSelectedName = ActivePane.IsSubfolderSearch ? Path.GetRelativePath(CurrentPath, selected.FullPath) : selected.Name;
        }
    }

    public void UpdateActiveBreadcrumbs()
    {
        string current = CurrentPath;
        string? trail = ActivePane.BreadcrumbTrail;
        if (trail == null || !PathManager.IsSameOrAncestor(current, trail) || !(PathManager.IsRemote(trail) || Directory.Exists(trail)))
        {
            trail = current;
        }

        List<BreadcrumbItem> crumbs = BuildBreadcrumbs(trail);
        if (!crumbs.Any(c => PathManager.AreEqual(c.FullPath, current)))
        {
            trail = current;
            crumbs = BuildBreadcrumbs(trail);
        }

        foreach (BreadcrumbItem crumb in crumbs)
        {
            crumb.IsCurrent = PathManager.AreEqual(crumb.FullPath, current);
        }

        ActivePane.BreadcrumbTrail = trail;

        Breadcrumbs.Clear();
        foreach (BreadcrumbItem crumb in crumbs)
        {
            Breadcrumbs.Add(crumb);
        }

        OnPropertyChanged(nameof(CurrentLocationName));
    }

    private void ResetActiveBreadcrumbTrail()
    {
        ActivePane.BreadcrumbTrail = null;
    }

    public void SetGridView(bool grid)
    {
        IsGridView = grid;
        Logger.LogI($"Set grid view: {grid}");
    }

    public void ToggleDualPane()
    {
        if (IsDualPane && ActivePane != Pane1 && ActivePane.IsOpen)
        {
            Pane1.TakeOver(ActivePane);
        }

        IsDualPane = !IsDualPane;
        Logger.LogI($"Toggled dual pane: {IsDualPane}");
    }

    public void OpenInOtherPane(FileItemViewModel item)
    {
        if (!item.IsDirectory || TryReportBrokenLink(item))
        {
            return;
        }

        PaneViewModel source = ActivePane;
        if (!IsDualPane)
        {
            Pane2.NavigateTo(item.FullPath);
            IsDualPane = true;
            return;
        }

        IReadOnlyList<PaneViewModel> visible = VisiblePanes;
        PaneViewModel other = visible[(IndexOfPane(visible, source) + 1) % visible.Count];
        other.NavigateTo(item.FullPath);
    }

    private static int IndexOfPane(IReadOnlyList<PaneViewModel> panes, PaneViewModel pane)
    {
        for (int i = 0; i < panes.Count; i++)
        {
            if (panes[i] == pane)
            {
                return i;
            }
        }

        return 0;
    }

    public void AddPane()
    {
        if (IsTriplePane)
        {
            return;
        }

        if (!IsDualPane)
        {
            IsDualPane = true;
            Logger.LogI("Added secondary pane");
            return;
        }

        IsTriplePane = true;
        Logger.LogI("Added third pane");
    }

    public void SwitchToNextPane()
    {
        IReadOnlyList<PaneViewModel> visible = VisiblePanes;
        if (visible.Count < 2)
        {
            return;
        }

        ActivePane = visible[(IndexOfPane(visible, ActivePane) + 1) % visible.Count];
    }

    public void CloseActivePane()
    {
        if (!IsDualPane)
        {
            return;
        }

        if (IsTriplePane)
        {
            CloseActivePaneOfThree();
            return;
        }

        if (ActivePane == Pane2 || !Pane2.IsOpen)
        {
            IsDualPane = false;
            Logger.LogI("Closed secondary pane");
            return;
        }

        Pane1.TakeOver(Pane2);
        IsDualPane = false;

        Logger.LogI("Closed primary pane, promoted secondary pane");
    }

    private void CloseActivePaneOfThree()
    {
        if (ActivePane == Pane3 || !Pane3.IsOpen)
        {
            IsTriplePane = false;
            Logger.LogI("Closed third pane");
            return;
        }

        if (ActivePane == Pane1)
        {
            Pane1.TakeOver(Pane2);
        }

        Pane2.TakeOver(Pane3);
        IsTriplePane = false;

        Logger.LogI("Closed pane, shifted remaining panes");
    }

    public void TogglePathEditing()
    {
        IsPathEditing = !IsPathEditing;
    }

    private readonly HashSet<PlaceCategory> _collapsedCategories = new();
    private static readonly PlaceCategory[] DefaultSectionOrder = [PlaceCategory.Places, PlaceCategory.Bookmarks, PlaceCategory.Devices, PlaceCategory.Network, PlaceCategory.Addons];
    private readonly HashSet<string> _collapsedAddonSections = new(StringComparer.Ordinal);
    private readonly SidebarOrderService _sidebarOrder = new();
    private List<PlaceCategory> _sectionOrder = new(DefaultSectionOrder);

    private void LoadSectionOrder()
    {
        _sectionOrder = _sidebarOrder.GetSectionOrder()
            .Select(k => (PlaceCategory) k)
            .ToList();
    }

    private void SaveSectionOrder()
    {
        _sidebarOrder.SetSectionOrder(_sectionOrder.Select(c => (PlaceKind) c));
    }

    private void SaveItemOrder(PlaceCategory category)
    {
        _sidebarOrder.SetItemOrder((PlaceKind) category, Places
            .Where(p => p.Category == category && !p.IsHeader)
            .Select(GetPlaceKey));
    }

    private static string GetPlaceKey(PlaceItem place)
    {
        return SidebarOrderService.GetKey(place.Path, place.RemoteUri, place.DevicePath);
    }

    public void MoveSection(PlaceCategory source, PlaceCategory target, bool insertAbove)
    {
        if (source == target)
        {
            return;
        }

        _sectionOrder.Remove(source);
        int targetIndex = _sectionOrder.IndexOf(target);
        _sectionOrder.Insert(insertAbove ? targetIndex : targetIndex + 1, source);

        SaveSectionOrder();
        ApplySectionOrder();
        Logger.LogI($"Moved sidebar section {source} {(insertAbove ? "above" : "below")} {target}");
    }

    public void SetAddonPlaces(IReadOnlyList<AddonPlaceEntry> entries)
    {
        List<PlaceItem> items = new();
        int index = 0;
        foreach (IGrouping<string, AddonPlaceEntry> section in entries.GroupBy(e => e.SectionKey))
        {
            bool isCollapsed = _collapsedAddonSections.Contains(section.Key);
            items.Add(new PlaceItem
            {
                Name = section.First().Section,
                Path = "",
                IsHeader = true,
                Category = PlaceCategory.Addons,
                SectionKey = section.Key,
                SortIndex = index++,
                IsCollapsed = isCollapsed,
            });

            foreach (AddonPlaceEntry entry in section)
            {
                items.Add(new PlaceItem
                {
                    Name = entry.Name,
                    Path = entry.Path,
                    Icon = entry.Icon,
                    Category = PlaceCategory.Addons,
                    SectionKey = section.Key,
                    SortIndex = index++,
                    IsVisible = !isCollapsed,
                });
            }
        }

        SyncPlaces(Places
            .Where(p => p.Category != PlaceCategory.Addons)
            .Concat(items)
            .ToList());
    }

    public void ToggleAddonSectionCollapse(string sectionKey)
    {
        if (!_collapsedAddonSections.Remove(sectionKey))
        {
            _collapsedAddonSections.Add(sectionKey);
        }

        bool isCollapsed = _collapsedAddonSections.Contains(sectionKey);
        foreach (PlaceItem item in Places.Where(p => p.Category == PlaceCategory.Addons && p.SectionKey == sectionKey))
        {
            if (item.IsHeader)
            {
                item.IsCollapsed = isCollapsed;
            }
            else
            {
                item.IsVisible = !isCollapsed;
            }
        }
    }

    private int GetPlaceSortIndex(PlaceItem place)
    {
        if (place.Category == PlaceCategory.Addons)
        {
            return place.SortIndex;
        }

        return place.IsHeader ? -1 : _sidebarOrder.GetItemIndex((PlaceKind) place.Category, GetPlaceKey(place));
    }

    private void SyncPlaces(List<PlaceItem> target)
    {
        foreach (IGrouping<PlaceCategory, PlaceItem> group in target.Where(p => !p.IsHeader && p.Category != PlaceCategory.Addons).GroupBy(p => p.Category))
        {
            _sidebarOrder.AppendMissing((PlaceKind) group.Key, group.Select(GetPlaceKey));
        }

        List<PlaceItem> resolved = target
            .OrderBy(p => _sectionOrder.IndexOf(p.Category))
            .ThenBy(GetPlaceSortIndex)
            .Select(t => Places.FirstOrDefault(p => IsSamePlace(p, t)) ?? t)
            .ToList();

        for (int i = Places.Count - 1; i >= 0; i--)
        {
            if (!resolved.Contains(Places[i]))
            {
                Places.RemoveAt(i);
            }
        }

        for (int i = 0; i < resolved.Count; i++)
        {
            int current = Places.IndexOf(resolved[i]);
            if (current < 0)
            {
                Places.Insert(i, resolved[i]);
            }
            else if (current != i)
            {
                Places.Move(current, i);
            }
        }
    }

    private static bool HasDriveUsage(PlaceItem place)
    {
        if (place.IsHeader || !place.IsMounted || !Path.IsPathRooted(place.Path) || place.Path.StartsWith("/dev/"))
        {
            return false;
        }

        return place.Category switch
        {
            PlaceCategory.Places => PathManager.IsRoot(place.Path),
            PlaceCategory.Devices or PlaceCategory.Network => true,
            _ => false,
        };
    }

    private void RefreshDriveUsage()
    {
        foreach (PlaceItem place in Places)
        {
            if (!HasDriveUsage(place))
            {
                place.UsedFraction = null;
                continue;
            }

            string path = place.Path;
            Task.Run(() => FileUtils.GetUsedFraction(path)).ContinueWith(t =>
            {
                double? fraction = t.IsCompletedSuccessfully ? t.Result : null;
                Dispatcher.UIThread.Post(() =>
                {
                    if (place.Path != path)
                    {
                        return;
                    }

                    place.UsedFraction = fraction;
                });
            });
        }
    }

    private static bool IsSamePlace(PlaceItem a, PlaceItem b)
    {
        return a.Category == b.Category
            && a.SectionKey == b.SectionKey
            && a.IsHeader == b.IsHeader
            && a.Path == b.Path
            && a.Name == b.Name
            && a.IsMounted == b.IsMounted
            && a.IsNetworkBookmark == b.IsNetworkBookmark
            && a.DevicePath == b.DevicePath;
    }

    private void ApplySectionOrder()
    {
        List<PlaceItem> ordered = Places
            .OrderBy(p => _sectionOrder.IndexOf(p.Category))
            .ToList();

        for (int i = 0; i < ordered.Count; i++)
        {
            int current = Places.IndexOf(ordered[i]);
            if (current != i)
            {
                Places.Move(current, i);
            }
        }
    }

    public void ToggleCategoryCollapse(PlaceCategory category)
    {
        if (_collapsedCategories.Contains(category))
        {
            _collapsedCategories.Remove(category);
        }
        else
        {
            _collapsedCategories.Add(category);
        }

        bool isCollapsed = _collapsedCategories.Contains(category);
        foreach (PlaceItem item in Places)
        {
            if (item.Category != category)
            {
                continue;
            }

            if (item.IsHeader)
            {
                item.IsCollapsed = isCollapsed;
            }
            else
            {
                item.IsVisible = !isCollapsed;
            }
        }
    }

    public void LoadPlaces()
    {
        _sidebarOrder.Reload();
        LoadSectionOrder();

        List<PlaceItem> placesSection = new();

        string userProfile = UserDirs.Home;
        string desktop = UserDirs.Desktop;
        string documents = UserDirs.Documents;
        string downloads = UserDirs.Downloads;
        string music = UserDirs.Music;
        string pictures = UserDirs.Pictures;
        string videos = UserDirs.Videos;

        bool placesCollapsed = _collapsedCategories.Contains(PlaceCategory.Places);
        placesSection.Add(new PlaceItem
        {
            Name = LocalizationService.Get("Places"),
            Path = "",
            IsHeader = true,
            Category = PlaceCategory.Places,
            IsCollapsed = placesCollapsed,
        });

        bool placesVisible = !placesCollapsed;

        if (Directory.Exists(userProfile))
        {
            placesSection.Add(new PlaceItem
            {
                Name = LocalizationService.Get("Home"),
                Path = userProfile,
                Icon = IconService.Get("home"),
                Category = PlaceCategory.Places,
                IsVisible = placesVisible,
            });
        }

        if (Directory.Exists(desktop))
        {
            placesSection.Add(new PlaceItem
            {
                Name = Path.GetFileName(desktop),
                Path = desktop,
                Icon = IconService.Get("desktop"),
                Category = PlaceCategory.Places,
                IsVisible = placesVisible,
            });
        }

        if (Directory.Exists(documents))
        {
            placesSection.Add(new PlaceItem
            {
                Name = Path.GetFileName(documents),
                Path = documents,
                Icon = IconService.Get("documents"),
                Category = PlaceCategory.Places,
                IsVisible = placesVisible,
            });
        }

        if (Directory.Exists(downloads))
        {
            placesSection.Add(new PlaceItem
            {
                Name = Path.GetFileName(downloads),
                Path = downloads,
                Icon = IconService.Get("downloads"),
                Category = PlaceCategory.Places,
                IsVisible = placesVisible,
            });
        }

        if (Directory.Exists(music))
        {
            placesSection.Add(new PlaceItem
            {
                Name = Path.GetFileName(music),
                Path = music,
                Icon = IconService.Get("music"),
                Category = PlaceCategory.Places,
                IsVisible = placesVisible,
            });
        }

        if (Directory.Exists(pictures))
        {
            placesSection.Add(new PlaceItem
            {
                Name = Path.GetFileName(pictures),
                Path = pictures,
                Icon = IconService.Get("pictures"),
                Category = PlaceCategory.Places,
                IsVisible = placesVisible,
            });
        }

        if (Directory.Exists(videos))
        {
            placesSection.Add(new PlaceItem
            {
                Name = Path.GetFileName(videos),
                Path = videos,
                Icon = IconService.Get("videos"),
                Category = PlaceCategory.Places,
                IsVisible = placesVisible,
            });
        }

        placesSection.Add(new PlaceItem
        {
            Name = LocalizationService.Get("Root"),
            Path = "/",
            Icon = IconService.Get("disk"),
            Category = PlaceCategory.Places,
            IsVisible = placesVisible,
        });

        string trashDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "Trash", "files");
        try
        {
            Directory.CreateDirectory(trashDir);
        }
        catch { }

        placesSection.Add(new PlaceItem
        {
            Name = LocalizationService.Get("Trash"),
            Path = trashDir,
            Icon = IconService.Get("trash"),
            Category = PlaceCategory.Places,
            IsVisible = placesVisible,
        });

        SyncPlaces(placesSection
            .Concat(Places.Where(p => p.Category != PlaceCategory.Places))
            .ToList());

        LoadDevicesAndNetworkPlacesAsync();
    }

    private void LoadDevicesAndNetworkPlacesAsync()
    {
        int version = Interlocked.Increment(ref _placesVersion);
        Task.Run(() =>
        {
            List<PlaceItem> extraPlaces = new();

            bool bookmarksCollapsed = _collapsedCategories.Contains(PlaceCategory.Bookmarks);
            IEnumerable<string> bookmarks = _bookmarkService.GetBookmarks();
            List<string> bookmarkList = bookmarks.ToList();

            if (bookmarkList.Count > 0)
            {
                extraPlaces.Add(new PlaceItem
                {
                    Name = LocalizationService.Get("Bookmarks"),
                    Path = "",
                    IsHeader = true,
                    Category = PlaceCategory.Bookmarks,
                    IsCollapsed = bookmarksCollapsed,
                });

                foreach (string bm in bookmarkList)
                {
                    string resolvedPath = BookmarkService.ResolveTarget(bm);
                    extraPlaces.Add(new PlaceItem
                    {
                        Name = PathManager.IsRoot(resolvedPath) ? LocalizationService.Get("Root") : BookmarkService.GetDisplayName(resolvedPath),
                        Path = resolvedPath,
                        Icon = IconService.GetLazy("bookmark"),
                        IsBookmark = true,
                        IsMounted = !PathManager.IsRemote(resolvedPath) || GvfsPath.IsMounted(resolvedPath),
                        Category = PlaceCategory.Bookmarks,
                        IsVisible = !bookmarksCollapsed,
                    });
                }
            }

            bool devicesCollapsed = _collapsedCategories.Contains(PlaceCategory.Devices);
            extraPlaces.Add(new PlaceItem
            {
                Name = LocalizationService.Get("Devices"),
                Path = "",
                IsHeader = true,
                Category = PlaceCategory.Devices,
                IsCollapsed = devicesCollapsed,
            });

            HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);

            if (OperatingSystem.IsLinux())
            {
                try
                {
                    ProcessStartInfo psi = new()
                    {
                        FileName = "lsblk",
                        Arguments = $"-J -b -o {BlockDeviceFilter.LsblkColumns}",
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };

                    using Process process = new() { StartInfo = psi };
                    process.Start();
                    string json = process.StandardOutput.ReadToEnd();
                    process.WaitForExit();

                    if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(json))
                    {
                        using JsonDocument doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("blockdevices", out JsonElement bdevs) && bdevs.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement dev in bdevs.EnumerateArray())
                            {
                                ParseBlockDevices(dev, extraPlaces, seenPaths, !devicesCollapsed);
                            }
                        }
                    }
                }
                catch { }
            }

            try
            {
                DriveInfo[] drives = DriveInfo.GetDrives();
                foreach (DriveInfo drive in drives)
                {
                    string mount = drive.RootDirectory.FullName;
                    if (seenPaths.Contains(mount) || mount == "/" || mount == "/boot" || mount.StartsWith("/boot/"))
                    {
                        continue;
                    }

                    if (mount.StartsWith("/snap") || mount.StartsWith("/var/lib/snapd") || mount.Contains("/snap/"))
                    {
                        continue;
                    }

                    if (!mount.StartsWith("/media") && !mount.StartsWith("/run/media") && !mount.StartsWith("/mnt"))
                    {
                        continue;
                    }

                    if (!drive.IsReady)
                    {
                        continue;
                    }

                    seenPaths.Add(mount);

                    string name = drive.VolumeLabel;
                    if (string.IsNullOrWhiteSpace(name) || name.Contains('/'))
                    {
                        name = PathManager.GetName(mount);
                    }

                    if (string.IsNullOrWhiteSpace(name) || name.Contains('/'))
                    {
                        name = PathManager.GetName(drive.Name);
                    }

                    if (string.IsNullOrWhiteSpace(name))
                    {
                        name = LocalizationService.Get("Drive");
                    }

                    extraPlaces.Add(new()
                    {
                        Name = name,
                        Path = mount,
                        Icon = IconService.GetLazy("disk"),
                        Category = PlaceCategory.Devices,
                        IsMounted = true,
                        IsVisible = !devicesCollapsed,
                    });
                }
            }
            catch { }

            foreach (KdeConnectDevice phone in KdeConnectService.GetDevices())
            {
                string phonePath = phone.IsMounted ? KdeConnectService.GetBrowsePath(phone.MountPoint) : KdeConnectService.ToUri(phone.Id);
                if (!seenPaths.Add(phonePath))
                {
                    continue;
                }

                extraPlaces.Add(new()
                {
                    Name = string.IsNullOrEmpty(phone.Name) ? LocalizationService.Get("AndroidDevice") : phone.Name,
                    Path = phonePath,
                    DevicePath = KdeConnectService.ToUri(phone.Id),
                    Icon = IconService.Get("phone") ?? IconService.Get("disk"),
                    Category = PlaceCategory.Devices,
                    IsMounted = phone.IsMounted,
                    IsVisible = !devicesCollapsed,
                });
            }

            List<PlaceItem> localPlaces = extraPlaces.ToList();
            Dispatcher.UIThread.Post(() =>
            {
                if (version != _placesVersion)
                {
                    return;
                }

                SyncPlaces(Places
                    .Where(p => p.Category is PlaceCategory.Places or PlaceCategory.Addons)
                    .Concat(localPlaces)
                    .Concat(Places.Where(p => p.Category == PlaceCategory.Network))
                    .ToList());

                RefreshDriveUsage();
            });

            List<NetworkBookmark> savedBookmarks = _networkBookmarkService.GetBookmarks();
            List<PlaceItem> networkPlaces = new();
            HashSet<string> matchedBookmarkUris = new(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (string gvfsMount in GvfsPath.GetMountRoots())
                {
                    string dirName = Path.GetFileName(gvfsMount);
                    string displayName = GetGvfsFastName(gvfsMount);
                    PlaceItem placeItem;

                    if (dirName.StartsWith("mtp:", StringComparison.OrdinalIgnoreCase) ||
                        dirName.StartsWith("afc:", StringComparison.OrdinalIgnoreCase))
                    {
                        placeItem = new()
                        {
                            Name = displayName,
                            Path = gvfsMount,
                            Icon = IconService.Get("phone") ?? IconService.Get("disk"),
                            Category = PlaceCategory.Devices,
                            IsVisible = !devicesCollapsed,
                        };
                        extraPlaces.Add(placeItem);
                    }
                    else if (dirName.StartsWith("gphoto2:", StringComparison.OrdinalIgnoreCase))
                    {
                        placeItem = new()
                        {
                            Name = displayName,
                            Path = gvfsMount,
                            Icon = IconService.Get("camera") ?? IconService.Get("disk"),
                            Category = PlaceCategory.Devices,
                            IsVisible = !devicesCollapsed,
                        };
                        extraPlaces.Add(placeItem);
                    }
                    else if (dirName.StartsWith("cdda:", StringComparison.OrdinalIgnoreCase))
                    {
                        placeItem = new()
                        {
                            Name = displayName,
                            Path = gvfsMount,
                            Icon = IconService.GetLazy("disk"),
                            Category = PlaceCategory.Devices,
                            IsVisible = !devicesCollapsed,
                        };
                        extraPlaces.Add(placeItem);
                    }
                    else
                    {
                        NetworkBookmark? matchedBookmark = savedBookmarks.FirstOrDefault(b =>
                        {
                            try
                            {
                                Uri u = new(b.Uri);
                                return dirName.Contains(u.Host, StringComparison.OrdinalIgnoreCase);
                            }
                            catch
                            {
                                return false;
                            }
                        });

                        if (matchedBookmark != null)
                        {
                            matchedBookmarkUris.Add(matchedBookmark.Uri);
                        }

                        placeItem = new()
                        {
                            Name = matchedBookmark?.Name ?? displayName,
                            Path = gvfsMount,
                            RemoteUri = matchedBookmark?.Uri,
                            Icon = IconService.GetLazy("network"),
                            Category = PlaceCategory.Network,
                            IsNetworkBookmark = matchedBookmark != null,
                            IsMounted = true,
                        };
                        networkPlaces.Add(placeItem);
                    }

                    if (placeItem.IsNetworkBookmark)
                    {
                        continue;
                    }

                    string mountToResolve = gvfsMount;
                    PlaceItem itemToUpdate = placeItem;
                    Task.Run(() => ResolveGvfsDisplayNameAsync(mountToResolve, itemToUpdate));
                }
            }
            catch { }

            bool networkCollapsed = _collapsedCategories.Contains(PlaceCategory.Network);
            foreach (NetworkBookmark bm in savedBookmarks)
            {
                if (matchedBookmarkUris.Contains(bm.Uri))
                {
                    continue;
                }

                networkPlaces.Add(new PlaceItem
                {
                    Name = bm.Name,
                    Path = bm.Uri,
                    RemoteUri = bm.Uri,
                    Icon = IconService.GetLazy("network"),
                    Category = PlaceCategory.Network,
                    IsNetworkBookmark = true,
                    IsMounted = false,
                    IsVisible = !networkCollapsed,
                });
            }

            if (GioFileLister.IsAvailable)
            {
                networkPlaces.Add(new PlaceItem
                {
                    Name = LocalizationService.Get("NetworkBrowse"),
                    Path = NetworkBrowseService.NetworkRoot,
                    Icon = IconService.GetLazy("network"),
                    Category = PlaceCategory.Network,
                    IsMounted = true,
                    IsVisible = !networkCollapsed,
                });
            }

            extraPlaces.Add(new PlaceItem
            {
                Name = LocalizationService.Get("Network"),
                Path = "",
                IsHeader = true,
                Category = PlaceCategory.Network,
                IsCollapsed = networkCollapsed,
            });

            foreach (PlaceItem netPlace in networkPlaces)
            {
                netPlace.IsVisible = !networkCollapsed;
                extraPlaces.Add(netPlace);
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (version != _placesVersion)
                {
                    return;
                }

                SyncPlaces(Places
                    .Where(p => p.Category is PlaceCategory.Places or PlaceCategory.Addons)
                    .Concat(extraPlaces)
                    .ToList());
                UpdateActiveBreadcrumbs();
                RefreshDriveUsage();
            });
        });
    }

    private CancellationTokenSource? _reloadPlacesCts;
    private int _placesVersion;
    private readonly List<IDisposable> _deviceWatchers = new();
    private Process? _udisksMonitorProcess;

    private static void ParseBlockDevices(JsonElement elem, List<PlaceItem> extraPlaces, HashSet<string> seenPaths, bool isVisible)
    {
        if (elem.TryGetProperty("children", out JsonElement children) && children.ValueKind == JsonValueKind.Array && children.GetArrayLength() > 0)
        {
            foreach (JsonElement child in children.EnumerateArray())
            {
                ParseBlockDevices(child, extraPlaces, seenPaths, isVisible);
            }

            return;
        }

        string? type = elem.TryGetProperty("type", out JsonElement typeElem) ? typeElem.GetString() : null;
        if (string.Equals(type, "loop", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? path = elem.TryGetProperty("path", out JsonElement pathElem) ? pathElem.GetString() : null;
        if (string.IsNullOrEmpty(path) || path.StartsWith("/dev/loop", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? fstype = elem.TryGetProperty("fstype", out JsonElement fsElem) ? fsElem.GetString() : null;
        if (string.Equals(fstype, "squashfs", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? mountpoint = elem.TryGetProperty("mountpoint", out JsonElement mpElem) ? mpElem.GetString() : null;
        if (!string.IsNullOrEmpty(mountpoint) && (mountpoint.StartsWith("/snap") || mountpoint.StartsWith("/var/lib/snapd") || mountpoint.Contains("/snap/")))
        {
            return;
        }

        if (!BlockDeviceFilter.ShouldList(elem))
        {
            return;
        }

        string? label = elem.TryGetProperty("label", out JsonElement lblElem) ? lblElem.GetString() : null;
        string? partlabel = elem.TryGetProperty("partlabel", out JsonElement plblElem) ? plblElem.GetString() : null;
        string? model = elem.TryGetProperty("model", out JsonElement mdlElem) ? mdlElem.GetString() : null;
        long size = elem.TryGetProperty("size", out JsonElement szElem) && szElem.TryGetInt64(out long s) ? s : 0;

        if (!string.IsNullOrEmpty(mountpoint))
        {
            if (mountpoint == "/" || mountpoint == "/boot" || mountpoint.StartsWith("/boot/"))
            {
                return;
            }

            if (seenPaths.Contains(mountpoint) || seenPaths.Contains(path))
            {
                return;
            }

            seenPaths.Add(mountpoint);
            seenPaths.Add(path);

            string name = !string.IsNullOrWhiteSpace(label) ? label : (!string.IsNullOrWhiteSpace(partlabel) ? partlabel : (!string.IsNullOrWhiteSpace(model) ? model : PathManager.GetName(mountpoint)));
            if (string.IsNullOrWhiteSpace(name))
            {
                name = LocalizationService.Get("Drive");
            }

            extraPlaces.Add(new()
            {
                Name = name,
                Path = mountpoint,
                DevicePath = path,
                Icon = IconService.GetLazy("disk"),
                Category = PlaceCategory.Devices,
                IsMounted = true,
                IsVisible = isVisible,
            });
            return;
        }

        if (!string.IsNullOrEmpty(fstype) && fstype != "swap" && fstype != "squashfs")
        {
            if (partlabel == "Microsoft reserved partition" || (size > 0 && size < 10 * 1024 * 1024))
            {
                return;
            }

            if (seenPaths.Contains(path))
            {
                return;
            }

            seenPaths.Add(path);

            string name = !string.IsNullOrWhiteSpace(label)
                ? label
                : (!string.IsNullOrWhiteSpace(partlabel)
                    ? partlabel
                    : (!string.IsNullOrWhiteSpace(model)
                        ? $"{model} ({FormatDeviceSize(size)})"
                        : (!string.IsNullOrEmpty(FormatDeviceSize(size)) ? $"{FormatDeviceSize(size)} Volume" : Path.GetFileName(path))));

            extraPlaces.Add(new()
            {
                Name = name,
                Path = path,
                DevicePath = path,
                Icon = IconService.Get("disk"),
                Category = PlaceCategory.Devices,
                IsMounted = false,
                IsVisible = isVisible,
            });
        }
    }

    private static string FormatDeviceSize(long bytes)
    {
        if (bytes <= 0)
        {
            return "";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double len = (double) bytes;
        int order = 0;
        while (len >= 1000 && order < units.Length - 1)
        {
            order++;
            len /= 1000;
        }

        return $"{len:0.#} {units[order]}";
    }

    public async Task<string?> MountDeviceAsync(string devPath)
    {
        if (KdeConnectService.IsDeviceUri(devPath))
        {
            string? phonePath = await KdeConnectService.MountAsync(devPath);
            StatusText = phonePath == null
                ? LocalizationService.Format("MountFailedWithError", LocalizationService.Get("PhoneMountFailed"))
                : LocalizationService.Format("MountedAt", phonePath);
            return phonePath;
        }

        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = "udisksctl",
                Arguments = $"mount -b \"{devPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using Process process = new() { StartInfo = psi };
            process.Start();

            string stdout = await process.StandardOutput.ReadToEndAsync();
            string stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            string combined = stdout + " " + stderr;

            string marker1 = " at `";
            int idx1 = combined.IndexOf(marker1, StringComparison.Ordinal);
            if (idx1 >= 0)
            {
                int endIdx = combined.IndexOf('\'', idx1 + marker1.Length);
                if (endIdx > idx1)
                {
                    string mountPoint = combined.Substring(idx1 + marker1.Length, endIdx - (idx1 + marker1.Length)).Trim();
                    if (Directory.Exists(mountPoint))
                    {
                        StatusText = LocalizationService.Format("MountedAt", mountPoint);
                        return mountPoint;
                    }
                }
            }

            string marker2 = " at ";
            int idx2 = combined.IndexOf(marker2, StringComparison.Ordinal);
            if (idx2 >= 0)
            {
                string rest = combined.Substring(idx2 + marker2.Length).Trim();
                string mountPoint = rest.Split(['\r', '\n', '.'])[0].Trim().Trim('\'', '`', '"');
                if (Directory.Exists(mountPoint))
                {
                    StatusText = LocalizationService.Format("MountedAt", mountPoint);
                    return mountPoint;
                }
            }

            if (process.ExitCode != 0)
            {
                StatusText = LocalizationService.Format("MountFailedWithError", stderr.Trim());
            }
        }
        catch (Exception ex)
        {
            StatusText = LocalizationService.Format("MountFailedWithError", ex.Message);
        }

        return null;
    }

    private void DebouncedReloadPlaces()
    {
        _reloadPlacesCts?.Cancel();
        CancellationTokenSource cts = new();
        _reloadPlacesCts = cts;

        Task.Delay(300, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled)
            {
                Dispatcher.UIThread.Post(LoadPlaces);
            }
        });
    }

    private const string UdisksMonitorScript = "udisksctl monitor & monitor=$!; read _; kill $monitor";

    private static readonly TimeSpan DevicePollInterval = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _phoneMonitorCts = new();

    private async Task MonitorDevicesAsync(CancellationToken token)
    {
        string last = GetPhoneSignature();
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(DevicePollInterval, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // Unmounting a share outside of Ferret sends no file system event.
            ThumbnailService.ForgetUnmountedShares();

            string current = GetPhoneSignature();
            if (current == last)
            {
                continue;
            }

            last = current;
            DebouncedReloadPlaces();
        }
    }

    private static string GetPhoneSignature()
    {
        return string.Join('|', KdeConnectService.GetDevices().Select(phone => $"{phone.Id}:{phone.IsMounted}"));
    }

    private void StartDeviceMonitoring()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        Task.Run(() =>
        {
            AddMountRootWatchers("/media");
            AddMountRootWatchers("/run/media");
            AddDeviceWatcher(GvfsPath.MountDirectory);
        });

        _ = Task.Run(() => MonitorDevicesAsync(_phoneMonitorCts.Token));

        Task.Run(async () =>
        {
            try
            {
                ProcessStartInfo psi = new()
                {
                    FileName = "sh",
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(UdisksMonitorScript);

                _udisksMonitorProcess = new() { StartInfo = psi };
                _udisksMonitorProcess.Start();

                while (!_udisksMonitorProcess.HasExited)
                {
                    string? line = await _udisksMonitorProcess.StandardOutput.ReadLineAsync();
                    if (line is null)
                    {
                        break;
                    }

                    if (!line.Contains("Monitoring the udisks daemon"))
                    {
                        DebouncedReloadPlaces();
                    }
                }
            }
            catch { }
        });
    }

    private void AddMountRootWatchers(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        AddDeviceWatcher(root);

        try
        {
            foreach (string userDir in Directory.EnumerateDirectories(root))
            {
                AddDeviceWatcher(userDir);
            }
        }
        catch { }
    }

    private void AddDeviceWatcher(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            FileSystemWatcher watcher = new(path)
            {
                NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName,
                IncludeSubdirectories = false,
            };
            watcher.Created += (_, _) => DebouncedReloadPlaces();
            watcher.Deleted += (_, _) => DebouncedReloadPlaces();
            watcher.Renamed += (_, _) => DebouncedReloadPlaces();
            watcher.EnableRaisingEvents = true;

            lock (_deviceWatchers)
            {
                _deviceWatchers.Add(watcher);
            }
        }
        catch { }
    }

    public void MovePlaceUp(PlaceItem item)
    {
        if (item.IsHeader)
        {
            return;
        }

        int index = Places.IndexOf(item);
        if (index <= 0)
        {
            return;
        }

        int prevIndex = -1;
        for (int i = index - 1; i >= 0; i--)
        {
            if (Places[i].Category == item.Category && !Places[i].IsHeader)
            {
                prevIndex = i;
                break;
            }
        }

        if (prevIndex >= 0)
        {
            Places.Move(index, prevIndex);
            SaveItemOrder(item.Category);
        }
    }

    public void MovePlaceDown(PlaceItem item)
    {
        if (item.IsHeader)
        {
            return;
        }

        int index = Places.IndexOf(item);
        if (index < 0 || index >= Places.Count - 1)
        {
            return;
        }

        int nextIndex = -1;
        for (int i = index + 1; i < Places.Count; i++)
        {
            if (Places[i].Category == item.Category && !Places[i].IsHeader)
            {
                nextIndex = i;
                break;
            }
        }

        if (nextIndex >= 0)
        {
            Places.Move(index, nextIndex);
            SaveItemOrder(item.Category);
        }
    }

    public void ReorderPlace(PlaceItem source, PlaceItem target, bool insertAbove)
    {
        if (source == target || source.IsHeader || target.IsHeader)
        {
            return;
        }

        if (source.Category != target.Category)
        {
            return;
        }

        int oldIndex = Places.IndexOf(source);
        int targetIndex = Places.IndexOf(target);
        if (oldIndex < 0 || targetIndex < 0)
        {
            return;
        }

        int newIndex = insertAbove ? targetIndex : targetIndex + 1;
        if (oldIndex < newIndex)
        {
            newIndex--;
        }

        if (newIndex >= 0 && newIndex < Places.Count && newIndex != oldIndex)
        {
            Places.Move(oldIndex, newIndex);
            SaveItemOrder(source.Category);
        }
    }

    public void TransferItemsTo(IEnumerable<string> paths, string destinationDirectory, bool isCopy, bool applyRules = true)
    {
        _ = TransferItemsToAsync(paths, destinationDirectory, isCopy, applyRules);
    }

    public async Task<bool> TransferItemsToAsync(IEnumerable<string> paths, string destinationDirectory, bool isCopy, bool applyRules = true)
    {
        if (string.IsNullOrEmpty(destinationDirectory) || !Directory.Exists(destinationDirectory))
        {
            return false;
        }

        string normDest = Path.GetFullPath(destinationDirectory).TrimEnd(Path.DirectorySeparatorChar);
        List<string> pathList = new();

        foreach (string p in paths)
        {
            if (!File.Exists(p) && !Directory.Exists(p))
            {
                continue;
            }

            string normSrc = Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar);

            if (string.Equals(normSrc, normDest, StringComparison.OrdinalIgnoreCase) ||
                normDest.StartsWith(normSrc + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!isCopy)
            {
                string? srcParent = Path.GetDirectoryName(normSrc);
                if (srcParent != null && string.Equals(Path.GetFullPath(srcParent).TrimEnd(Path.DirectorySeparatorChar), normDest, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            pathList.Add(p);
        }

        if (pathList.Count == 0)
        {
            return false;
        }

        List<BringItem> bring = applyRules ? await Task.Run(() => FerretBring.Plan(pathList, destinationDirectory)) : new();
        if (bring.Count > 0 && !await ConfirmBringAsync(bring))
        {
            return false;
        }

        if (!await TransferPathsAsync(pathList, destinationDirectory, isCopy, applyRules))
        {
            return false;
        }

        foreach (BringItem item in bring)
        {
            await BringAlongAsync(item);
        }

        return true;
    }

    private async Task<bool> ConfirmBringAsync(List<BringItem> items)
    {
        string list = string.Join("\n", items.Select(item =>
            $"• {item.Source} → {item.Target}" + (item.NeedsElevation ? LocalizationService.Get("BringNeedsAdmin") : "")));
        return BringConfirm != null && await BringConfirm(LocalizationService.Format("BringConfirm", list));
    }

    private async Task BringAlongAsync(BringItem item)
    {
        string parent = Path.GetDirectoryName(item.Target) ?? "/";
        if (!item.NeedsElevation)
        {
            try
            {
                Directory.CreateDirectory(parent);
                await TransferPathsAsync([item.Source], parent, true, true);
                return;
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        string message = LocalizationService.Format("ElevateBring", $"“{PathManager.GetName(item.Source)}”", parent);
        if (!await ConfirmElevationAsync(message))
        {
            return;
        }

        List<TransferStep> steps;
        try
        {
            steps = await _operationService.PlanTransferAsync(parent, ClipboardMode.Copy, [item.Source], ConflictResolver);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return;
        }

        ElevatedScript script = new ElevatedScript().CreateFolder(parent);
        foreach (TransferStep step in steps)
        {
            script.Transfer(step, true);
        }

        if (steps.Count > 0 && await RunElevatedScriptAsync(script))
        {
            StatusText = LocalizationService.Get("CopyCompleted");
        }
    }

    private async Task<bool> TransferPathsAsync(List<string> pathList, string destinationDirectory, bool isCopy, bool applyRules)
    {
        if (ElevatedFileService.NeedsElevation(destinationDirectory) || (!isCopy && ElevatedFileService.NeedsElevation(pathList)))
        {
            return await TransferElevatedAsync(pathList, destinationDirectory, isCopy);
        }

        using CancellationTokenSource cts = new();
        CancellationToken token = cts.Token;
        TransferPause pause = new();
        List<string> undeleted = new();

        string destName = PathManager.GetName(destinationDirectory);
        if (string.IsNullOrEmpty(destName))
        {
            destName = destinationDirectory;
        }

        string operation = isCopy ? "Copy" : "Move";
        OperationProgressViewModel progressView = new()
        {
            Title = LocalizationService.Format(pathList.Count == 1 ? $"{operation}TitleOne" : $"{operation}TitleMany", pathList.Count, destName),
            Text = LocalizationService.Format($"{operation}Progress", 0, pathList.Count),
            Status = LocalizationService.Get("Calculating"),
            Icon = IconService.Get(isCopy ? "copy" : "cut"),
            CancelAction = () => cts.Cancel(),
            Pause = pause,
        };
        AddOperation(progressView);

        Progress<FileTransferProgress> progress = new(p =>
        {
            progressView.Value = p.Percent;
            string sizeText = p.TotalBytes > 0
                ? LocalizationService.Format("TransferSizeProgress", FileUtils.FormatSize(p.TransferredBytes), FileUtils.FormatSize(p.TotalBytes))
                : "";
            progressView.Text = LocalizationService.Format($"{operation}Progress", p.TransferredItems, p.TotalItems) + sizeText;
            progressView.Status = $"{FileUtils.FormatSpeed(p.BytesPerSecond)} — {FormatEta(p.EstimatedRemaining)}";
            progressView.Item = p.CurrentItemName;
        });

        try
        {
            ClipboardMode mode = isCopy ? ClipboardMode.Copy : ClipboardMode.Cut;
            List<TransferStep> steps = new();
            List<string> targets = await Task.Run(() => _operationService.TransferAsync(destinationDirectory, mode, pathList, ConflictResolver, steps, progress, token, applyRules, undeleted, pause), token);
            RecordTransfer(steps, isCopy);
            progressView.Pause = null;
            progressView.Status = LocalizationService.Get("FinishingTransfer");
            progressView.Item = "";
            await WaitForTargetsAsync(targets, token);
            StatusText = LocalizationService.Get($"{operation}Completed");
            TransferCompleted?.Invoke(destinationDirectory, targets);
            _ = DeleteUndeletedSourcesAsync(undeleted);
            return true;
        }
        catch (OperationCanceledException)
        {
            StatusText = LocalizationService.Get($"{operation}Cancelled");
            return false;
        }
        catch (Exception ex) when (CanElevateTransfer(ex, pathList, destinationDirectory))
        {
        }
        catch (Exception ex)
        {
            StatusText = LocalizationService.Format($"{operation}Failed", ex.Message);
            return false;
        }
        finally
        {
            progressView.CancelAction = null;
            progressView.Pause = null;
            RemoveOperation(progressView);
            Refresh();
        }

        return await TransferElevatedAsync(pathList, destinationDirectory, isCopy);
    }

    private static bool CanElevateTransfer(Exception ex, List<string> sources, string destinationDirectory)
    {
        if (PathManager.IsRemote(destinationDirectory) && !RemoteElevatedService.Supports(destinationDirectory))
        {
            return false;
        }

        return ElevatedFileService.IsPermissionError(ex, destinationDirectory) || sources.Any(source => ElevatedFileService.IsPermissionError(ex, source));
    }

    private async Task DeleteUndeletedSourcesAsync(List<string> undeleted)
    {
        List<string> remaining = await Task.Run(() => undeleted
            .Where(path => RemoteElevatedService.Supports(path) && !undeleted.Any(other => path.StartsWith(other + "/", StringComparison.Ordinal)) && EntryExists(path))
            .ToList());
        await DeleteElevatedAsync(remaining, true);
    }

    public async Task<(bool Success, string Error)> CompressItemsAsync(IReadOnlyList<string> paths, string destinationPath, string format, string? password)
    {
        using CancellationTokenSource cts = new();
        CancellationToken token = cts.Token;

        OperationProgressViewModel progressView = new()
        {
            Title = LocalizationService.Format("CompressTitle", PathManager.GetName(destinationPath)),
            Status = LocalizationService.Get("Calculating"),
            IsIndeterminate = true,
            Icon = IconService.Get("archive"),
            CancelAction = () => cts.Cancel(),
        };
        AddOperation(progressView);

        Progress<FileTransferProgress> progress = new(p =>
        {
            progressView.IsIndeterminate = false;
            progressView.Value = p.Percent;
            progressView.Text = LocalizationService.Format("CompressProgress", FileUtils.FormatSize(p.TransferredBytes), FileUtils.FormatSize(p.TotalBytes));
            progressView.Status = $"{FileUtils.FormatSpeed(p.BytesPerSecond)} — {FormatEta(p.EstimatedRemaining)}";
            progressView.Item = p.CurrentItemName;
        });

        try
        {
            ArchiveService archiveService = new();
            (bool success, string error) = await Task.Run(() => archiveService.CompressAsync(paths, destinationPath, format, password, token, progress), token);
            StatusText = LocalizationService.Get(success ? "CompressCompleted" : "CompressionFailed");
            return (success, error);
        }
        catch (OperationCanceledException)
        {
            StatusText = LocalizationService.Get("CompressCancelled");
            return (false, "");
        }
        finally
        {
            progressView.CancelAction = null;
            RemoveOperation(progressView);
            Refresh();
        }
    }

    private void RecordTransfer(List<TransferStep> steps, bool isCopy)
    {
        if (steps.Count == 0 || steps.Any(step => step.ReplaceExisting))
        {
            return;
        }

        if (!isCopy && steps.Any(step => EntryExists(step.Source)))
        {
            return;
        }

        if (isCopy)
        {
            UndoHistory.Record(FileUndoKind.Copy, steps.Select(step => (step.Target, "")));
            return;
        }

        if (steps.All(step => AddonRunner.IsTempPath(step.Source)))
        {
            UndoHistory.Record(FileUndoKind.Create, steps.Select(step => (step.Target, "")));
            return;
        }

        UndoHistory.Record(FileUndoKind.Move, steps.Select(step => (step.Source, step.Target)));
    }

    private async Task<bool> TransferElevatedAsync(List<string> paths, string destinationDirectory, bool isCopy)
    {
        string operation = isCopy ? "Copy" : "Move";
        string message = LocalizationService.Format($"Elevate{operation}", DescribeTargets(paths), PathManager.GetName(destinationDirectory));
        if (!await ConfirmElevationAsync(message))
        {
            return false;
        }

        List<TransferStep> steps;
        try
        {
            steps = await _operationService.PlanTransferAsync(destinationDirectory, isCopy ? ClipboardMode.Copy : ClipboardMode.Cut, paths, ConflictResolver);
        }
        catch (OperationCanceledException)
        {
            StatusText = LocalizationService.Get($"{operation}Cancelled");
            return false;
        }
        catch (IOException ex)
        {
            StatusText = LocalizationService.Format($"{operation}Failed", ex.Message);
            return false;
        }

        if (!await RunElevatedTransferAsync(steps, destinationDirectory, isCopy))
        {
            return false;
        }

        foreach (TransferStep step in steps.Where(step => Directory.Exists(step.Target)))
        {
            if (isCopy)
            {
                FolderColorStore.Copy(step.Source, step.Target);
            }
            else
            {
                FolderColorStore.Move(step.Source, step.Target);
            }
        }

        StatusText = LocalizationService.Get($"{operation}Completed");
        TransferCompleted?.Invoke(destinationDirectory, steps.Select(step => step.Target).ToList());
        return true;
    }

    private async Task<bool> RunElevatedTransferAsync(List<TransferStep> steps, string destinationDirectory, bool isCopy)
    {
        if (steps.Count == 0)
        {
            return false;
        }

        if (RemoteElevatedService.GetCommonSide(steps.Select(step => step.Source).Append(destinationDirectory)) != null)
        {
            ElevatedScript script = new();
            foreach (TransferStep step in steps)
            {
                script.Transfer(step, isCopy);
            }

            return await RunElevatedScriptAsync(script);
        }

        Dictionary<string, RemoteSession> sessions = new(StringComparer.Ordinal);
        List<string> stagingDirectories = new();
        try
        {
            return await RunStagedTransferAsync(steps, destinationDirectory, isCopy, sessions, stagingDirectories);
        }
        catch (OperationCanceledException)
        {
            StatusText = LocalizationService.Get(isCopy ? "CopyCancelled" : "MoveCancelled");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = LocalizationService.Format(isCopy ? "CopyFailed" : "MoveFailed", ex.Message);
            return false;
        }
        finally
        {
            await Task.Run(() => DeleteStaging(stagingDirectories));
            Refresh();
        }
    }

    private async Task<bool> RunStagedTransferAsync(List<TransferStep> steps, string destinationDirectory, bool isCopy, Dictionary<string, RemoteSession> sessions, List<string> stagingDirectories)
    {
        string? staging = await CreateStagingAsync(destinationDirectory, sessions, stagingDirectories);
        if (staging == null)
        {
            return false;
        }

        bool elevatePlacement = PathManager.IsRemote(destinationDirectory) || ElevatedFileService.NeedsElevation(destinationDirectory);
        string destinationName = PathManager.GetName(destinationDirectory);
        ElevatedScript placement = new();
        for (int i = 0; i < steps.Count; i++)
        {
            TransferStep step = steps[i];
            string slot = Path.Combine(staging, i.ToString());
            string? staged = await StageAsync(step.Source, slot, destinationName, sessions, stagingDirectories);
            if (staged == null)
            {
                return false;
            }

            placement.Transfer(step with { Source = staged }, elevatePlacement);
        }

        bool placed = elevatePlacement
            ? await RunElevatedScriptAsync(placement, sessions)
            : await RunElevatedOperationAsync(token => ElevatedFileService.RunUnprivilegedAsync(placement, token));
        if (!placed)
        {
            return false;
        }

        return isCopy || await DeleteTransferredSourcesAsync(steps.Select(step => step.Source).ToList(), sessions);
    }

    private async Task<string?> StageAsync(string source, string slot, string destinationName, Dictionary<string, RemoteSession> sessions, List<string> stagingDirectories)
    {
        string staged = Path.Combine(slot, PathManager.GetName(source));
        try
        {
            await CopyToStagingAsync(source, slot, destinationName);
            return staged;
        }
        catch (Exception ex) when (ElevatedFileService.IsPermissionError(ex, source))
        {
        }

        string? sourceStaging = await CreateStagingAsync(source, sessions, stagingDirectories);
        if (sourceStaging == null)
        {
            return null;
        }

        string readable = Path.Combine(sourceStaging, PathManager.GetName(source));
        if (!await RunElevatedScriptAsync(new ElevatedScript().Copy(source, readable), sessions))
        {
            return null;
        }

        await Task.Run(() => DeleteStaging([slot]));
        await CopyToStagingAsync(readable, slot, destinationName);
        return staged;
    }

    private async Task CopyToStagingAsync(string source, string slot, string destinationName)
    {
        using CancellationTokenSource cts = new();
        CancellationToken token = cts.Token;
        TransferPause pause = new();
        OperationProgressViewModel progressView = new()
        {
            Title = LocalizationService.Format("CopyTitleOne", 1, destinationName),
            Text = PathManager.GetName(source),
            Status = LocalizationService.Get("Calculating"),
            Icon = IconService.Get("copy"),
            CancelAction = () => cts.Cancel(),
            Pause = pause,
        };
        AddOperation(progressView);

        Progress<FileTransferProgress> progress = new(p =>
        {
            progressView.Value = p.Percent;
            progressView.Status = $"{FileUtils.FormatSpeed(p.BytesPerSecond)} — {FormatEta(p.EstimatedRemaining)}";
            progressView.Item = p.CurrentItemName;
        });

        try
        {
            await Task.Run(async () =>
            {
                Directory.CreateDirectory(slot);
                await _operationService.TransferAsync(slot, ClipboardMode.Copy, [source], null, null, progress, token, pause: pause);
            }, token);
        }
        finally
        {
            progressView.CancelAction = null;
            progressView.Pause = null;
            RemoveOperation(progressView);
        }
    }

    private async Task<string?> CreateStagingAsync(string path, Dictionary<string, RemoteSession> sessions, List<string> stagingDirectories)
    {
        string side = RemoteElevatedService.GetSide(path);
        if (side.Length == 0)
        {
            string local = Directory.CreateTempSubdirectory("ferret-").FullName;
            stagingDirectories.Add(local);
            return local;
        }

        RemoteSession? session = await GetRemoteSessionAsync(side, sessions);
        if (session == null)
        {
            return null;
        }

        (string? remote, string error) = await RemoteElevatedService.CreateStagingAsync(session);
        if (remote == null)
        {
            StatusText = LocalizationService.Format("ElevatedOperationFailed", error);
            return null;
        }

        stagingDirectories.Add(remote);
        return remote;
    }

    private async Task<bool> DeleteTransferredSourcesAsync(List<string> sources, Dictionary<string, RemoteSession> sessions)
    {
        try
        {
            await Task.Run(() => _operationService.Delete(sources, true));
            return true;
        }
        catch (Exception ex) when (sources.Any(source => ElevatedFileService.IsPermissionError(ex, source)))
        {
        }

        ElevatedScript script = new();
        foreach (string source in sources)
        {
            script.Delete(source);
        }

        return await RunElevatedScriptAsync(script, sessions);
    }

    private void DeleteStaging(List<string> directories)
    {
        foreach (string directory in directories)
        {
            try
            {
                _operationService.Delete([directory], true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _ = Logger.LogW($"Could not remove staging directory {directory}: {ex.Message}");
            }
        }
    }

    private static async Task WaitForTargetsAsync(List<string> targets, CancellationToken token)
    {
        try
        {
            await Task.Run(() =>
            {
                foreach (string target in targets)
                {
                    token.ThrowIfCancellationRequested();
                    _ = File.Exists(target) || Directory.Exists(target);
                }
            }, token).WaitAsync(TransferSettleTimeout, token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
        }
    }

    public void MoveItemsTo(IEnumerable<string> paths, string destinationDirectory)
    {
        TransferItemsTo(paths, destinationDirectory, false);
    }

    public void CopyItemsTo(IEnumerable<string> paths, string destinationDirectory)
    {
        TransferItemsTo(paths, destinationDirectory, true);
    }

    public void EmptyTrash()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "gio",
                Arguments = "trash --empty",
                UseShellExecute = false,
            })?.WaitForExit();
        }
        catch { }

        string trashBase = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "Trash");
        string filesDir = Path.Combine(trashBase, "files");
        string infoDir = Path.Combine(trashBase, "info");

        FolderColorService.Remove(filesDir);

        if (Directory.Exists(filesDir))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(filesDir))
            {
                try
                {
                    if (Directory.Exists(entry))
                    {
                        Directory.Delete(entry, true);
                    }
                    else
                    {
                        File.Delete(entry);
                    }
                }
                catch { }
            }
        }

        if (Directory.Exists(infoDir))
        {
            foreach (string entry in Directory.EnumerateFiles(infoDir))
            {
                try
                {
                    File.Delete(entry);
                }
                catch { }
            }
        }

        Refresh();
    }

    public void NavigateTo(string path)
    {
        path = LocationResolver.Resolve(path);
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        if (NetworkBrowseService.IsBrowseLocation(path))
        {
            Logger.LogI("Navigated to network location");
            ActivePane.NavigateTo(path);
            return;
        }

        if (IsNetworkUri(path))
        {
            _ = OpenNetworkUriAsync(path);
            return;
        }

        if (PathManager.IsRemote(path))
        {
            Logger.LogI("Navigated to remote directory");
            ActivePane.NavigateTo(path);
            return;
        }

        if (!Directory.Exists(path))
        {
            return;
        }

        if (!CanOpenDirectory(path) && DirectoryAccessDenied != null)
        {
            Logger.LogI("Directory access denied");
            DirectoryAccessDenied.Invoke(path);
            return;
        }

        Logger.LogI("Navigated to directory");
        ActivePane.NavigateTo(path);
    }

    private static bool CanOpenDirectory(string path)
    {
        if (Environment.IsPrivilegedProcess || Environment.UserName == "root")
        {
            return true;
        }

        return FileUtils.CanRead(path, true);
    }

    private const int MaxUnmountRetries = 5;

    private static readonly TimeSpan UnmountRetryDelay = TimeSpan.FromMilliseconds(300);

    private async Task<(bool Success, string Error)> UnmountWithoutPreviewsAsync(string path)
    {
        bool isShare = GvfsPath.TryGetMountRoot(path, out string mountRoot);
        string folder = isShare ? mountRoot : path;
        try
        {
            bool stoppedPreviews = await ThumbnailService.StopLoadingAsync(folder);
            (bool success, string error) = await _networkService.UnmountAsync(path);

            // A share stays busy for a moment after its files were closed.
            for (int retry = 0; !success && isShare && stoppedPreviews && retry < MaxUnmountRetries; retry++)
            {
                await Task.Delay(UnmountRetryDelay);
                (success, error) = await _networkService.UnmountAsync(path);
            }

            return (success, error);
        }
        finally
        {
            ThumbnailService.AllowLoading(folder);
        }
    }

    public async Task DismountPlaceAsync(PlaceItem item)
    {
        if (item.IsHeader || string.IsNullOrEmpty(item.Path) || PathManager.IsRoot(item.Path))
        {
            return;
        }

        string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (PaneViewModel pane in Panes)
        {
            if (pane.CurrentPath.StartsWith(item.Path, StringComparison.OrdinalIgnoreCase))
            {
                pane.NavigateTo(userHome);
            }
        }

        (bool success, string error) = await UnmountWithoutPreviewsAsync(item.Path);
        LoadPlaces();

        if (success)
        {
            ThumbnailService.Forget(item.Path);
            StatusText = LocalizationService.Format("DismountedNamed", item.Name);
        }
        else
        {
            StatusText = LocalizationService.Format("DismountFailedWithError", error);
        }
    }

    public bool TryBeginConnecting(string uri)
    {
        return _connectingShares.Add(GetShareKey(uri));
    }

    public void EndConnecting(string uri)
    {
        _connectingShares.Remove(GetShareKey(uri));
    }

    private static string GetShareKey(string uri)
    {
        return Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) ? $"{parsed.Scheme}://{parsed.Authority}{parsed.AbsolutePath}".TrimEnd('/') : uri;
    }

    private async Task<(NetworkMountResult? Result, string Error)> ConnectAsync(Func<Task<NetworkMountResult>> connect)
    {
        SetExternalLoading(true);
        try
        {
            return await Task.Run(async () =>
            {
                NetworkMountResult result = await connect();
                bool isOpen = result.Success && Directory.Exists(result.MountPath);
                return (result with { Success = isOpen }, result.ErrorMessage);
            });
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
        finally
        {
            SetExternalLoading(false);
        }
    }

    private async Task OpenNetworkUriAsync(string uri)
    {
        if (!TryBeginConnecting(uri))
        {
            return;
        }

        StatusText = LocalizationService.Get("Connecting");
        (NetworkMountResult? result, string error) = await ConnectAsync(() => _networkService.ConnectUriAsync(uri, GetNetworkPassword(uri)));
        EndConnecting(uri);

        if (result is { Success: true })
        {
            LoadPlaces();
            NavigateTo(result.MountPath);
        }
        else if (result is { NeedsCredentials: true } && NetworkLoginRequested != null)
        {
            StatusText = LocalizationService.Format("NetworkLoginRequired", result.DisplayName);
            NetworkLoginRequested.Invoke(result.Info);
        }
        else
        {
            StatusText = LocalizationService.Format("ConnectionFailedWithError", error);
        }
    }

    private async Task OpenNetworkShareAsync(FileItemViewModel item)
    {
        string uri = item.FullPath;
        string name = item.Name;
        if (!TryBeginConnecting(uri))
        {
            return;
        }

        StatusText = LocalizationService.Format("ConnectingTo", name);
        (NetworkMountResult? result, string error) = await ConnectAsync(() => _networkService.ConnectBrowsedShareAsync(uri));
        EndConnecting(uri);

        if (result is { NeedsCredentials: true } && NetworkLoginRequested != null)
        {
            StatusText = LocalizationService.Format("NetworkLoginRequired", name);
            NetworkLoginRequested.Invoke(result.Info);
        }
        else if (result is { Success: true })
        {
            OpenMountedShare(result.MountPath);
        }
        else
        {
            StatusText = LocalizationService.Format("NetworkShareMountFailed", name, error);
        }
    }

    public void OpenMountedShare(string mountPath)
    {
        LoadPlaces();
        ResetActiveBreadcrumbTrail();
        NavigateTo(mountPath);
    }

    public NetworkBookmark? GetNetworkBookmark(string uri)
    {
        return _networkBookmarkService.GetBookmarks().FirstOrDefault(b => string.Equals(b.Uri, uri, StringComparison.OrdinalIgnoreCase));
    }

    public void AddNetworkBookmark(NetworkBookmark bookmark)
    {
        _networkBookmarkService.AddBookmark(bookmark);
        LoadPlaces();
    }

    public void RenameNetworkBookmark(string uri, string name)
    {
        if (!_networkBookmarkService.RenameBookmark(uri, name))
        {
            return;
        }

        Logger.LogI("Renamed network connection");
        LoadPlaces();
    }

    public void RemoveNetworkBookmark(string uri)
    {
        _networkBookmarkService.RemoveBookmark(uri);
        LoadPlaces();
    }

    public string? GetNetworkPassword(string uri)
    {
        return _networkBookmarkService.GetPassword(uri);
    }

    public void SetNetworkPassword(string uri, string password)
    {
        _networkBookmarkService.SetPassword(uri, password);
    }

    public async Task<(bool Success, string MountPath, string Error)> MountNetworkBookmarkAsync(string uri, string? password = null, CancellationToken cancellationToken = default)
    {
        return await _networkService.MountUriAsync(uri, password, cancellationToken);
    }

    public string? FindSavedNetworkUri(string path)
    {
        return _networkBookmarkService.FindUri(path);
    }

    public static bool IsMountableUri(string uri)
    {
        return IsNetworkUri(uri);
    }

    private static bool IsNetworkUri(string path)
    {
        return path.StartsWith("sftp://", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("smb://", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("dav://", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("davs://", StringComparison.OrdinalIgnoreCase);
    }

    public void GoBack()
    {
        Logger.LogI("Navigated back");
        ActivePane.GoBack();
    }

    public void GoForward()
    {
        Logger.LogI("Navigated forward");
        ActivePane.GoForward();
    }

    public void GoUp()
    {
        Logger.LogI("Navigated up");
        ActivePane.GoUp();
    }

    public void Refresh(bool restartSearch = false)
    {
        Logger.LogI("Refreshed directory");
        InvalidateFreeSpace();

        ReloadPanes(restartSearch);
        LoadPlaces();
        UpdateActiveBreadcrumbs();
    }

    // Only for this window, the saved setting stays as it is.
    public void RevealHiddenFiles()
    {
        if (SetProperty(ref _showHiddenFiles, true, nameof(ShowHiddenFiles)))
        {
            ReloadPanes(true);
        }
    }

    private void ReloadPanes(bool restartSearch)
    {
        RunPendingSearch();
        foreach (PaneViewModel pane in Panes)
        {
            pane.Refresh(restartSearch);
        }
    }

    private bool MatchesPickerFilter(string fileName)
    {
        List<Regex> patterns = _pickerFilterPatterns;
        return patterns.Count == 0 || patterns.Any(p => p.IsMatch(fileName));
    }

    private static Regex GlobToRegex(string glob)
    {
        StringBuilder pattern = new("^");
        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*')
            {
                pattern.Append(".*");
                continue;
            }

            if (c == '?')
            {
                pattern.Append('.');
                continue;
            }

            int close = c == '[' ? glob.IndexOf(']', i + 1) : -1;
            if (close <= i + 1)
            {
                pattern.Append(Regex.Escape(c.ToString()));
                continue;
            }

            string set = glob[(i + 1)..close].Replace("\\", "\\\\").Replace("[", "\\[");
            if (set.StartsWith('!'))
            {
                set = "^" + set[1..];
            }

            pattern.Append('[').Append(set).Append(']');
            i = close;
        }

        pattern.Append('$');
        return new(pattern.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public async Task<bool> TryCompletePickerAsync(string path)
    {
        bool isValid = PickerMode switch
        {
            PickerMode.File => File.Exists(path),
            PickerMode.Folder => Directory.Exists(path),
            PickerMode.Save => !Directory.Exists(path) && Directory.Exists(Path.GetDirectoryName(path)),
            _ => false,
        };
        if (!isValid)
        {
            return false;
        }

        if (PickerMode == PickerMode.Save && File.Exists(path) && OverwriteConfirmer != null && !await OverwriteConfirmer(path))
        {
            return true;
        }

        PickerCompleted?.Invoke(FilePickerResult.Selected(path));
        return true;
    }

    private async Task ConfirmSaveAsync()
    {
        string name = PickerSelectedName.Trim();
        if (name.Length == 0)
        {
            return;
        }

        string candidate = Path.IsPathRooted(name) ? name : Path.Combine(CurrentPath, name);
        if (Directory.Exists(candidate))
        {
            PickerSelectedName = "";
            NavigateTo(candidate);
            return;
        }

        string? directory = Path.GetDirectoryName(candidate);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        if (File.Exists(candidate) && OverwriteConfirmer != null && !await OverwriteConfirmer(candidate))
        {
            return;
        }

        PickerCompleted?.Invoke(FilePickerResult.Selected(candidate));
    }

    public void ConfirmCurrentPicker()
    {
        if (!IsPickerMode)
        {
            return;
        }

        if (PickerMode == PickerMode.Save)
        {
            _ = ConfirmSaveAsync();
            return;
        }

        FileItemViewModel? selected = ActivePane.SelectedItem;
        if (PickerOptions?.AllowMultiple == true)
        {
            List<FileItemViewModel> targets = ActivePane.GetSelection();

            if (PickerMode == PickerMode.File)
            {
                List<string> filePaths = targets.Where(t => !t.IsDirectory).Select(t => t.FullPath).ToList();
                if (filePaths.Count > 0)
                {
                    PickerCompleted?.Invoke(FilePickerResult.Selected(filePaths));
                    return;
                }
            }
            else if (PickerMode == PickerMode.Folder)
            {
                List<string> folderPaths = targets.Where(t => t.IsDirectory).Select(t => t.FullPath).ToList();
                if (folderPaths.Count > 0)
                {
                    PickerCompleted?.Invoke(FilePickerResult.Selected(folderPaths));
                    return;
                }
            }
        }

        if (PickerMode == PickerMode.File)
        {
            if (selected != null && !selected.IsDirectory)
            {
                PickerCompleted?.Invoke(FilePickerResult.Selected(selected.FullPath));
                return;
            }

            if (!string.IsNullOrWhiteSpace(PickerSelectedName))
            {
                string candidate = Path.IsPathRooted(PickerSelectedName)
                    ? PickerSelectedName
                    : Path.Combine(CurrentPath, PickerSelectedName);

                if (File.Exists(candidate))
                {
                    PickerCompleted?.Invoke(FilePickerResult.Selected(candidate));
                    return;
                }

                if (Directory.Exists(candidate))
                {
                    NavigateTo(candidate);
                    return;
                }
            }

            return;
        }

        if (PickerMode == PickerMode.Folder)
        {
            if (selected != null && selected.IsDirectory)
            {
                PickerCompleted?.Invoke(FilePickerResult.Selected(selected.FullPath));
                return;
            }

            if (!string.IsNullOrWhiteSpace(PickerSelectedName))
            {
                string candidate = Path.IsPathRooted(PickerSelectedName)
                    ? PickerSelectedName
                    : Path.Combine(CurrentPath, PickerSelectedName);

                if (Directory.Exists(candidate))
                {
                    PickerCompleted?.Invoke(FilePickerResult.Selected(candidate));
                    return;
                }
            }

            if (Directory.Exists(CurrentPath))
            {
                PickerCompleted?.Invoke(FilePickerResult.Selected(CurrentPath));
                return;
            }
        }
    }

    public void CancelPicker()
    {
        PickerCompleted?.Invoke(FilePickerResult.Cancelled());
    }

    public void OpenEntry(FileItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (TryReportBrokenLink(item))
        {
            return;
        }

        if (IsPickerMode)
        {
            if (item.IsDirectory)
            {
                ResetActiveBreadcrumbTrail();
                NavigateTo(item.FullPath);
                return;
            }

            if (PickerMode == PickerMode.File && PickerOptions?.AllowMultiple == true)
            {
                ConfirmCurrentPicker();
                return;
            }

            if (PickerMode == PickerMode.File)
            {
                PickerCompleted?.Invoke(FilePickerResult.Selected(item.FullPath));
                return;
            }

            if (PickerMode == PickerMode.Save)
            {
                PickerSelectedName = item.Name;
                _ = ConfirmSaveAsync();
                return;
            }

            return;
        }

        Logger.LogI(item.IsDirectory ? "Opened directory" : "Opened file");

        if (ActivePane.IsVirtual && !NetworkBrowseService.IsBrowseLocation(item.FullPath))
        {
            _ = OpenNetworkShareAsync(item);
            return;
        }

        if (item.IsDirectory)
        {
            ResetActiveBreadcrumbTrail();
            NavigateTo(item.FullPath);
            return;
        }

        if (IsScriptFile(item.FullPath) && ScriptOpenRequested != null)
        {
            ScriptOpenRequested.Invoke(item.FullPath);
            return;
        }

        _executionService.Execute(item.Entry);
    }

    private bool TryReportBrokenLink(FileItemViewModel item)
    {
        if (!item.IsSymlink || BrokenLinkOpened == null || !FileSystemService.IsBrokenLink(item.FullPath))
        {
            return false;
        }

        Logger.LogI("Opened broken symlink");
        BrokenLinkOpened.Invoke(item.FullPath);
        return true;
    }

    private static readonly string[] ScriptExtensions = [".sh", ".bash"];

    public static bool IsScriptFile(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        if (ScriptExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()))
        {
            return true;
        }

        if (!FileUtils.IsFileExecutable(path))
        {
            return false;
        }

        try
        {
            using FileStream stream = File.OpenRead(path);
            return stream.ReadByte() == '#' && stream.ReadByte() == '!';
        }
        catch
        {
            return false;
        }
    }

    private static string[] GetScriptCommand(string path)
    {
        if (FileUtils.IsFileExecutable(path))
        {
            return [path];
        }

        return ["bash", path];
    }

    public void RunScript(string path, bool inTerminal)
    {
        string[] command = GetScriptCommand(path);
        Logger.LogI(inTerminal ? "Running script in terminal" : "Running script");

        if (inTerminal)
        {
            RunInTerminal(path, command);
            return;
        }

        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = command[0],
                WorkingDirectory = PathManager.GetParent(path),
                UseShellExecute = false,
            };
            foreach (string arg in command.Skip(1))
            {
                psi.ArgumentList.Add(arg);
            }

            ProcessUtils.StartDetached(psi);
        }
        catch (Exception ex)
        {
            StatusText = LocalizationService.Format("RunScriptFailed", ex.Message);
        }
    }

    public void ShowFileContent(string path)
    {
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = "gio",
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("open");
            psi.ArgumentList.Add(path);
            StartupNotification.Apply(psi);
            ProcessUtils.StartDetached(psi);
        }
        catch (Exception ex)
        {
            StatusText = LocalizationService.Format("OpenFileFailed", ex.Message);
        }
    }

    public void RunInTerminal(string path, string[] command, bool keepOpenOnSuccess = true)
    {
        RunInTerminalAt(PathManager.GetParent(path), command, null, null, keepOpenOnSuccess);
    }

    public void RunInTerminalAt(string dir, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? environment = null)
    {
        RunInTerminalAt(dir, command, environment, null);
    }

    public void RunInTerminalAt(string dir, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? environment, IReadOnlyDictionary<string, string>? hiddenEnvironment, bool keepOpenOnSuccess = true)
    {
        string quoted = string.Join(" ", command.Select(QuoteForShell));
        string exports = string.Concat((environment ?? new Dictionary<string, string>()).Select(v => $"export {v.Key}={QuoteForShell(v.Value)}; "));
        string pause = keepOpenOnSuccess
            ? "echo; read -n 1 -s -r -p \"[Process finished - press any key to close]\""
            : "status=$?; if [ $status -ne 0 ]; then echo; read -n 1 -s -r -p \"[Process exited with code $status - press any key to close]\"; fi";
        string shellScript = $"{exports}{quoted}; {pause}";
        string[] candidates = ["x-terminal-emulator", "gnome-terminal", "kitty", "alacritty", "konsole", "xfce4-terminal", "xterm"];
        HashSet<IntPtr> existingWindows = X11WindowHelper.GetClientWindows();

        foreach (string candidate in candidates)
        {
            try
            {
                ProcessStartInfo psi = new()
                {
                    FileName = candidate,
                    WorkingDirectory = dir,
                    UseShellExecute = false,
                };
                string? separator = candidate switch
                {
                    "gnome-terminal" => "--",
                    "kitty" => null,
                    _ => "-e",
                };
                if (separator != null)
                {
                    psi.ArgumentList.Add(separator);
                }

                foreach (KeyValuePair<string, string> variable in hiddenEnvironment ?? new Dictionary<string, string>())
                {
                    psi.Environment[variable.Key] = variable.Value;
                }

                psi.ArgumentList.Add("bash");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(shellScript);
                StartupNotification.Apply(psi);

                if (ProcessUtils.StartDetached(psi) != null)
                {
                    X11WindowHelper.ActivateNextNewWindow(existingWindows);
                    return;
                }
            }
            catch
            {
            }
        }

        StatusText = LocalizationService.Get("NoTerminalFound");
    }

    private static string QuoteForShell(string value)
    {
        return "'" + value.Replace("'", "'\\''") + "'";
    }

    public void OpenWith(FileItemViewModel item, string program, bool always)
    {
        if (TryReportBrokenLink(item))
        {
            return;
        }

        if (always && OperatingSystem.IsLinux())
        {
            string path = item.FullPath;
            Task.Run(() => MimeService.SetDefaultApplication(path, program));
        }

        try
        {
            FileExecutionService.OpenWith(program, item.FullPath);
        }
        catch { }
    }

    private List<FileItemViewModel> ResolveTargets(IEnumerable<FileItemViewModel>? selection)
    {
        if (ActivePane.IsVirtual)
        {
            return new();
        }

        List<FileItemViewModel> targets = selection?.ToList() ?? new();
        return targets.Count > 0 ? targets : ActivePane.GetSelection();
    }

    public void CopySelected(IEnumerable<FileItemViewModel>? selection = null)
    {
        List<FileItemViewModel> targets = ResolveTargets(selection);
        if (targets.Count == 0)
        {
            return;
        }

        WriteClipboardPaths(ClipboardMode.Copy, targets.Select(t => t.FullPath).ToList());
    }

    public void CutSelected(IEnumerable<FileItemViewModel>? selection = null)
    {
        List<FileItemViewModel> targets = ResolveTargets(selection);
        if (targets.Count == 0)
        {
            return;
        }

        WriteClipboardPaths(ClipboardMode.Cut, targets.Select(t => t.FullPath).ToList());
    }

    public void WriteClipboardPaths(ClipboardMode mode, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        try
        {
            ClipboardService.WritePaths(mode, paths);
            ClipboardService.Copy(string.Join(Environment.NewLine, paths));
            Logger.LogI($"{(mode == ClipboardMode.Cut ? "Cut" : "Copied")} {paths.Count} items to clipboard");
        }
        catch { }

        foreach (FileItemViewModel item in AllItems)
        {
            item.IsCut = mode == ClipboardMode.Cut && paths.Contains(item.FullPath);
        }
    }

    public void Paste(string? targetDirectory = null)
    {
        string dir = targetDirectory ?? CurrentPath;
        if (NetworkBrowseService.IsBrowseLocation(dir))
        {
            return;
        }

        ClipboardMode mode = ClipboardMode.Copy;
        string[] paths = [];
        try
        {
            ClipboardService.ReadPaths(out mode, out paths);
        }
        catch
        {
            return;
        }

        if (paths == null || paths.Length == 0)
        {
            return;
        }

        TransferItemsTo(paths, dir, mode == ClipboardMode.Copy);
        if (mode == ClipboardMode.Cut)
        {
            ClipboardService.ClearPaths();
        }
    }

    public static bool HasPasteContent()
    {
        ClipboardService.ReadPaths(out _, out string[] paths);
        return paths.Any(p => File.Exists(p) || Directory.Exists(p));
    }

    public async Task<List<string>> PasteAsSymlinksAsync(string? targetDirectory = null)
    {
        if (ActivePane.IsVirtual)
        {
            return [];
        }

        ClipboardService.ReadPaths(out _, out string[] paths);
        return await CreateSymlinksAsync(paths, targetDirectory ?? CurrentPath);
    }

    public async Task<List<string>> CreateSymlinksAsync(IEnumerable<string> paths, string dir)
    {
        if (NetworkBrowseService.IsBrowseLocation(dir) || !Directory.Exists(dir))
        {
            return [];
        }

        if (ElevatedFileService.NeedsElevation(dir))
        {
            return await CreateSymlinksElevatedAsync(paths.ToList(), dir);
        }

        List<string> denied = new();
        (List<string> created, List<string> errors) = await _operationService.CreateSymlinksAsync(dir, paths, ConflictResolver, denied);
        UndoHistory.Record(FileUndoKind.Link, created.Select(link => (Path: link, Other: new FileInfo(link).LinkTarget ?? "")).Where(link => link.Other.Length > 0));
        if (errors.Count > 0)
        {
            StatusText = LocalizationService.Format("SymlinkFailed", errors[0]);
        }
        else if (created.Count > 0)
        {
            Logger.LogI($"Created {created.Count} symlinks in {dir}");
            StatusText = LocalizationService.Format("SymlinksCreated", created.Count);
        }

        Refresh();
        if (denied.Count > 0)
        {
            created.AddRange(await CreateSymlinksElevatedAsync(denied, dir));
        }

        return created;
    }

    private async Task<List<string>> CreateSymlinksElevatedAsync(List<string> paths, string dir)
    {
        List<string> sources = paths.Where(EntryExists).Select(path => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar)).ToList();
        if (sources.Count == 0 || !await ConfirmElevationAsync(LocalizationService.Format("ElevateSymlink", PathManager.GetName(dir))))
        {
            return [];
        }

        List<TransferStep> steps;
        try
        {
            steps = await _operationService.PlanTransferAsync(dir, ClipboardMode.Copy, sources, ConflictResolver, false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return [];
        }

        ElevatedScript script = new();
        foreach (TransferStep step in steps)
        {
            if (step.ReplaceExisting)
            {
                script.Delete(step.Target);
            }

            script.Symlink(step.Source, step.Target);
        }

        if (!await RunElevatedScriptAsync(script))
        {
            return [];
        }

        StatusText = LocalizationService.Format("SymlinksCreated", steps.Count);
        return steps.Select(step => step.Target).ToList();
    }

    public void DeleteSelected(IEnumerable<FileItemViewModel>? selection = null, bool permanent = false)
    {
        List<FileItemViewModel> targets = ResolveTargets(selection);
        if (targets.Count == 0)
        {
            return;
        }

        List<string> paths = targets.Select(t => t.FullPath).ToList();
        _ = DeletePathsAsync(paths, permanent);
    }

    private async Task DeletePathsAsync(List<string> paths, bool permanent)
    {
        if (ElevatedFileService.NeedsElevation(paths))
        {
            await DeleteElevatedAsync(paths, permanent);
            return;
        }

        bool retryElevated = false;
        using CancellationTokenSource cts = new();
        CancellationToken token = cts.Token;

        string operation = permanent ? "Delete" : "Trash";
        OperationProgressViewModel progressView = new()
        {
            Title = paths.Count == 1
                ? LocalizationService.Format($"{operation}TitleOne", PathManager.GetName(paths[0]))
                : LocalizationService.Format($"{operation}TitleMany", paths.Count),
            Status = LocalizationService.Get("Calculating"),
            IsIndeterminate = true,
            Icon = IconService.Get(permanent ? "delete-forever" : "trash"),
            CancelAction = () => cts.Cancel(),
        };
        AddOperation(progressView);

        Progress<FileTransferProgress> progress = new(p =>
        {
            progressView.IsIndeterminate = false;
            progressView.Value = p.Percent;
            progressView.Text = LocalizationService.Format($"{operation}Progress", p.TransferredItems, p.TotalItems);
            progressView.Status = "";
            progressView.Item = p.CurrentItemName;
        });

        List<TrashedItem> trashed = new();
        try
        {
            Task deletion = Task.Run(() => _operationService.Delete(paths, permanent, progress, token, trashed), token);
            await (permanent ? deletion.WaitAsync(token) : deletion);
        }
        catch (OperationCanceledException)
        {
            StatusText = LocalizationService.Get($"{operation}Cancelled");
        }
        catch (Exception ex) when (ElevatedFileService.IsPermissionError(ex, paths[0]))
        {
            retryElevated = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportFileError($"{operation}Failed", ex);
        }
        finally
        {
            progressView.CancelAction = null;
            RemoveOperation(progressView);
            RecordTrash(trashed);
            Refresh();
        }

        if (retryElevated)
        {
            await DeleteElevatedAsync(paths.Where(EntryExists).ToList(), permanent);
            return;
        }

        if (!permanent && !token.IsCancellationRequested)
        {
            await DeleteUntrashableAsync(paths);
        }
    }

    private async Task DeleteUntrashableAsync(List<string> paths)
    {
        List<string> remaining = await Task.Run(() => paths.Where(path => PathManager.IsRemote(path) && EntryExists(path)).ToList());
        if (remaining.Count == 0 || PermanentDeleteConfirm == null)
        {
            return;
        }

        if (await PermanentDeleteConfirm(LocalizationService.Format("RemoteTrashUnsupported", DescribeTargets(remaining))))
        {
            await DeletePathsAsync(remaining, true);
        }
    }

    private async Task DeleteElevatedAsync(List<string> paths, bool permanent)
    {
        if (paths.Count == 0)
        {
            return;
        }

        ElevatedScript script = new();
        foreach (string path in paths)
        {
            script.Delete(path);
        }

        string message = LocalizationService.Format(permanent ? "ElevateDelete" : "ElevateTrash", DescribeTargets(paths));
        await RunElevatedAsync(message, script);
    }

    public async Task<int> TrashPathsAsync(IEnumerable<string> paths)
    {
        List<string> existing = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (existing.Count == 0)
        {
            return 0;
        }

        List<TrashedItem> trashed = new();
        await Task.Run(() => _operationService.Delete(existing, false, null, CancellationToken.None, trashed));
        RecordTrash(trashed);
        Refresh();
        return existing.Count;
    }

    private void RecordTrash(List<TrashedItem> trashed)
    {
        UndoHistory.Record(FileUndoKind.Trash, trashed.Select(item => (item.OriginalPath, item.TrashedPath)));
    }

    public void RestoreSelectedFromTrash(PaneViewModel pane)
    {
        List<FileItemViewModel> targets = pane.GetSelection();
        if (targets.Count == 0)
        {
            return;
        }

        List<string> paths = targets
            .Select(t => t.FullPath)
            .ToList();
        _operationService.RestoreFromTrash(paths);
        Refresh();
    }

    public void RenameSelected(FileItemViewModel item, string newName)
    {
        if (ActivePane.IsVirtual || string.IsNullOrWhiteSpace(newName) || item.Name == newName)
        {
            return;
        }

        try
        {
            _operationService.Rename(item.FullPath, newName);
            UndoHistory.Record(FileUndoKind.Rename, [(item.FullPath, Path.Combine(PathManager.GetParent(item.FullPath), newName))]);
        }
        catch (Exception ex) when (ElevatedFileService.IsPermissionError(ex, item.FullPath))
        {
            _ = RenameElevatedAsync(item.FullPath, newName);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportFileError("RenameFailed", ex);
        }

        Refresh();
    }

    private async Task RenameElevatedAsync(string path, string newName)
    {
        string target = Path.Combine(PathManager.GetParent(path), newName);
        if (EntryExists(target))
        {
            StatusText = LocalizationService.Format("NameAlreadyExists", newName);
            return;
        }

        bool isDirectory = Directory.Exists(path);
        if (await RunElevatedAsync(LocalizationService.Format("ElevateRename", DescribeTargets([path])), new ElevatedScript().Rename(path, target)) && isDirectory)
        {
            FolderColorStore.Move(path, target);
        }
    }

    public void BulkRename(IReadOnlyList<BulkRenameEntry> renames)
    {
        if (ActivePane.IsVirtual || renames.Count == 0)
        {
            return;
        }

        if (ElevatedFileService.NeedsElevation(renames.Select(rename => rename.Path)))
        {
            _ = BulkRenameElevatedAsync(renames);
            return;
        }

        HashSet<string> sourcePaths = new(renames.Select(rename => rename.Path), StringComparer.Ordinal);
        List<(string TempPath, string OriginalName, string NewName)> staged = new();
        List<BulkRenameEntry> direct = new();
        List<(string From, string To)> done = new();
        foreach (BulkRenameEntry rename in renames)
        {
            string directory = Path.GetDirectoryName(rename.Path) ?? "";
            if (!sourcePaths.Contains(Path.Combine(directory, rename.NewName)))
            {
                direct.Add(rename);
                continue;
            }

            string tempName = $".fe-rename-{Guid.NewGuid():N}";
            try
            {
                _operationService.Rename(rename.Path, tempName);
                staged.Add((Path.Combine(directory, tempName), Path.GetFileName(rename.Path), rename.NewName));
            }
            catch (Exception ex) when (staged.Count == 0 && ElevatedFileService.IsPermissionError(ex, rename.Path))
            {
                _ = BulkRenameElevatedAsync(renames);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportFileError("RenameFailed", ex);
            }
        }

        foreach (BulkRenameEntry rename in direct)
        {
            try
            {
                _operationService.Rename(rename.Path, rename.NewName);
                done.Add((rename.Path, Path.Combine(Path.GetDirectoryName(rename.Path) ?? "", rename.NewName)));
            }
            catch (Exception ex) when (staged.Count == 0 && done.Count == 0 && ElevatedFileService.IsPermissionError(ex, rename.Path))
            {
                _ = BulkRenameElevatedAsync(renames);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportFileError("RenameFailed", ex);
            }
        }

        foreach ((string tempPath, string originalName, string newName) in staged)
        {
            string directory = Path.GetDirectoryName(tempPath) ?? "";
            try
            {
                _operationService.Rename(tempPath, newName);
                done.Add((Path.Combine(directory, originalName), Path.Combine(directory, newName)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportFileError("RenameFailed", ex);
                TryRestoreStagedRename(tempPath, originalName);
            }
        }

        UndoHistory.Record(FileUndoKind.Rename, done);
        Refresh();
    }

    private async Task BulkRenameElevatedAsync(IReadOnlyList<BulkRenameEntry> renames)
    {
        HashSet<string> sourcePaths = new(renames.Select(rename => rename.Path), StringComparer.Ordinal);
        ElevatedScript script = new();
        List<(string TempPath, string TargetPath)> staged = new();
        List<BulkRenameEntry> direct = new();
        foreach (BulkRenameEntry rename in renames)
        {
            string directory = PathManager.GetParent(rename.Path);
            string targetPath = Path.Combine(directory, rename.NewName);
            if (!sourcePaths.Contains(targetPath))
            {
                direct.Add(rename);
                continue;
            }

            string tempPath = Path.Combine(directory, $".fe-rename-{Guid.NewGuid():N}");
            script.Rename(rename.Path, tempPath);
            staged.Add((tempPath, targetPath));
        }

        foreach (BulkRenameEntry rename in direct)
        {
            script.Rename(rename.Path, Path.Combine(PathManager.GetParent(rename.Path), rename.NewName));
        }

        foreach ((string tempPath, string targetPath) in staged)
        {
            script.Rename(tempPath, targetPath);
        }

        await RunElevatedAsync(LocalizationService.Format("ElevateRename", DescribeTargets(renames.Select(rename => rename.Path).ToList())), script);
    }

    private void TryRestoreStagedRename(string tempPath, string originalName)
    {
        try
        {
            _operationService.Rename(tempPath, originalName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = Logger.LogI($"Could not restore {tempPath} to {originalName}");
        }
    }

    public void DuplicateSelected(IEnumerable<FileItemViewModel>? selection = null)
    {
        List<FileItemViewModel> targets = ResolveTargets(selection);
        if (targets.Count == 0)
        {
            return;
        }

        List<string> paths = targets.Select(target => target.FullPath).ToList();
        if (ElevatedFileService.NeedsElevation(paths))
        {
            _ = DuplicateElevatedAsync(paths);
            return;
        }

        List<string> created = new();
        for (int i = 0; i < paths.Count; i++)
        {
            try
            {
                string? copy = _operationService.Duplicate(paths[i]);
                if (copy != null)
                {
                    created.Add(copy);
                }
            }
            catch (Exception ex) when (ElevatedFileService.IsPermissionError(ex, paths[i]))
            {
                _ = DuplicateElevatedAsync(paths.Skip(i).ToList());
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportFileError("DuplicateFailed", ex);
                break;
            }
        }

        UndoHistory.Record(FileUndoKind.Copy, created.Select(path => (path, "")));
        Refresh();
    }

    private async Task DuplicateElevatedAsync(List<string> paths)
    {
        ElevatedScript script = new();
        List<(string Source, string Target)> copies = new();
        foreach (string path in paths)
        {
            string? target = FileOperationService.GetDuplicatePath(path);
            if (target == null)
            {
                continue;
            }

            script.Copy(path, target);
            copies.Add((path, target));
        }

        if (!await RunElevatedAsync(LocalizationService.Format("ElevateDuplicate", DescribeTargets(paths)), script))
        {
            return;
        }

        foreach ((string source, string target) in copies.Where(copy => Directory.Exists(copy.Target)))
        {
            FolderColorStore.Copy(source, target);
        }
    }

    public Task UndoAsync()
    {
        return ApplyUndoAsync(true);
    }

    public Task RedoAsync()
    {
        return ApplyUndoAsync(false);
    }

    private async Task ApplyUndoAsync(bool isUndo)
    {
        FileUndoEntry? entry = isUndo ? UndoHistory.NextUndo : UndoHistory.NextRedo;
        if (entry == null)
        {
            StatusText = LocalizationService.Get(isUndo ? "NothingToUndo" : "NothingToRedo");
            return;
        }

        FileUndoResult result = isUndo ? await UndoHistory.UndoAsync() : await UndoHistory.RedoAsync();
        Refresh();
        string direction = isUndo ? "Undo" : "Redo";
        if (!result.Success)
        {
            StatusText = result.Error == null
                ? ""
                : LocalizationService.Format(result.IsConflict ? $"{direction}Conflict" : $"{direction}Failed", PathManager.GetName(result.Error));
            return;
        }

        StatusText = LocalizationService.Format($"{direction}Done", DescribeUndo(entry));
        string? folder = result.Paths.Count == 0 ? null : Path.GetDirectoryName(result.Paths[0]);
        if (folder != null)
        {
            TransferCompleted?.Invoke(folder, result.Paths.Where(path => Path.GetDirectoryName(path) == folder).ToList());
        }
    }

    public static string GetUndoKindName(FileUndoKind kind)
    {
        return LocalizationService.Get($"UndoKind{kind}");
    }

    public static string GetUndoTitle(FileUndoEntry entry)
    {
        return entry.Title ?? GetUndoKindName(entry.Kind);
    }

    private static string DescribeUndo(FileUndoEntry entry)
    {
        if (entry.Title != null)
        {
            return entry.Title;
        }

        string targets = entry.Steps.Count == 1 ? $"“{entry.FirstName}”" : LocalizationService.Plural("ConflictItems", entry.Steps.Count);
        return $"{GetUndoKindName(entry.Kind)} ({targets})";
    }

    public async Task<bool> ConfirmElevationAsync(string message)
    {
        return ElevationConfirm != null && await ElevationConfirm(message);
    }

    private async Task<bool> RunElevatedAsync(string message, ElevatedScript script)
    {
        return !script.IsEmpty && await ConfirmElevationAsync(message) && await RunElevatedScriptAsync(script);
    }

    private async Task<bool> RunElevatedScriptAsync(ElevatedScript script, Dictionary<string, RemoteSession>? sessions = null)
    {
        if (script.IsEmpty)
        {
            return false;
        }

        string? side = RemoteElevatedService.GetCommonSide(script.Arguments);
        if (side == "")
        {
            return await RunElevatedOperationAsync(token => ElevatedFileService.RunAsync(script, token));
        }

        RemoteSession? session = await GetRemoteSessionAsync(side, sessions ?? new());
        return session != null && await RunElevatedOperationAsync(token => RemoteElevatedService.RunAsync(session, script, token));
    }

    private async Task<RemoteSession?> GetRemoteSessionAsync(string? side, Dictionary<string, RemoteSession> sessions)
    {
        if (side == null || !RemoteElevatedService.Supports(side))
        {
            StatusText = LocalizationService.Format("ElevatedOperationFailed", LocalizationService.Get("ElevationUnsupportedLocation"));
            return null;
        }

        if (sessions.TryGetValue(side, out RemoteSession? existing))
        {
            return existing;
        }

        (RemoteSession? session, string? error) = await RemoteElevationPrompt.RequestAsync(side, _networkBookmarkService, PasswordPrompt);
        if (error != null)
        {
            StatusText = LocalizationService.Format("ElevatedOperationFailed", error);
            _ = Logger.LogW($"Remote elevation failed: {error}");
        }

        if (session != null)
        {
            sessions[side] = session;
        }

        return session;
    }

    private async Task<bool> RunElevatedOperationAsync(Func<CancellationToken, Task<ElevatedResult>> operation)
    {
        using CancellationTokenSource cts = new();
        OperationProgressViewModel progressView = new()
        {
            Title = LocalizationService.Get("ElevatedOperationTitle"),
            Status = LocalizationService.Get("WaitingForAuthentication"),
            IsIndeterminate = true,
            Icon = IconService.Get("shield"),
            CancelAction = () => cts.Cancel(),
        };
        AddOperation(progressView);

        ElevatedResult result;
        try
        {
            result = await operation(cts.Token);
        }
        catch (OperationCanceledException)
        {
            result = new(ElevatedStatus.Cancelled, "");
        }
        finally
        {
            progressView.CancelAction = null;
            RemoveOperation(progressView);
            Refresh();
        }

        if (result.Status == ElevatedStatus.Failed)
        {
            StatusText = LocalizationService.Format("ElevatedOperationFailed", result.Error);
            _ = Logger.LogW($"Elevated file operation failed: {result.Error}");
        }

        return result.IsSuccess;
    }

    private static string DescribeTargets(IReadOnlyList<string> paths)
    {
        return paths.Count == 1 ? $"“{PathManager.GetName(paths[0])}”" : LocalizationService.Plural("ConflictItems", paths.Count);
    }

    private static bool EntryExists(string path)
    {
        return File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget != null;
    }

    private void ReportFileError(string key, Exception ex)
    {
        string message = LocalizationService.Format(key, ex.Message);
        if (ex is UnauthorizedAccessException && AccessDenied != null)
        {
            AccessDenied.Invoke(message);
            return;
        }

        StatusText = message;
    }

    public string? CreateFolder(string folderName)
    {
        if (ActivePane.IsVirtual || string.IsNullOrWhiteSpace(folderName))
        {
            return null;
        }

        string baseDir = CurrentPath;
        string fullPath = Path.Combine(baseDir, folderName);
        try
        {
            _operationService.CreateFolder(fullPath);
            UndoHistory.Record(FileUndoKind.Create, [(fullPath, "")]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportFileError("CreateFolderFailed", ex);
            return null;
        }

        Refresh();
        return fullPath;
    }

    public string? CreateFile(string fileName)
    {
        if (ActivePane.IsVirtual || string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        string baseDir = CurrentPath;
        string fullPath = Path.Combine(baseDir, fileName);
        try
        {
            _operationService.CreateFile(fullPath);
            UndoHistory.Record(FileUndoKind.Create, [(fullPath, "")]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportFileError("CreateFileFailed", ex);
            return null;
        }

        Refresh();
        return fullPath;
    }

    public async Task<string?> CreateFromTemplateAsync(string template, string name)
    {
        if (ActivePane.IsVirtual || string.IsNullOrWhiteSpace(name) || !File.Exists(template))
        {
            return null;
        }

        string baseDir = CurrentPath;
        string fullPath = Path.Combine(baseDir, name);
        if (EntryExists(fullPath))
        {
            StatusText = LocalizationService.Format("NameAlreadyExists", name);
            return null;
        }

        if (ElevatedFileService.NeedsElevation(baseDir))
        {
            string message = LocalizationService.Format("ElevateCreateFile", name, PathManager.GetName(baseDir));
            return await RunElevatedAsync(message, new ElevatedScript().Copy(template, fullPath)) ? fullPath : null;
        }

        try
        {
            await Task.Run(() => File.Copy(template, fullPath));
            UndoHistory.Record(FileUndoKind.Create, [(fullPath, "")]);
        }
        catch (Exception ex) when (PathManager.IsRemote(baseDir) && ElevatedFileService.IsPermissionError(ex, baseDir))
        {
            string message = LocalizationService.Format("ElevateCreateFile", name, PathManager.GetName(baseDir));
            return await ConfirmElevationAsync(message) && await RunElevatedTransferAsync([new(template, fullPath, false)], baseDir, true) ? fullPath : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportFileError("CreateFileFailed", ex);
            return null;
        }

        Refresh();
        return fullPath;
    }

    public Task<string?> CreateFolderAsync(string folderName)
    {
        return CreateEntryAsync(folderName, true);
    }

    public Task<string?> CreateFileAsync(string fileName)
    {
        return CreateEntryAsync(fileName, false);
    }

    private async Task<string?> CreateEntryAsync(string name, bool isFolder)
    {
        if (ActivePane.IsVirtual || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string baseDir = CurrentPath;
        string fullPath = Path.Combine(baseDir, name);
        if (RemoteElevatedService.Supports(baseDir))
        {
            try
            {
                await Task.Run(() => CreateEntry(fullPath, isFolder));
                UndoHistory.Record(FileUndoKind.Create, [(fullPath, "")]);
                Refresh();
                return fullPath;
            }
            catch (Exception ex) when (ElevatedFileService.IsPermissionError(ex, fullPath))
            {
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportFileError(isFolder ? "CreateFolderFailed" : "CreateFileFailed", ex);
                return null;
            }
        }
        else if (!ElevatedFileService.NeedsElevation(baseDir))
        {
            return isFolder ? CreateFolder(name) : CreateFile(name);
        }

        ElevatedScript script = isFolder ? new ElevatedScript().CreateFolder(fullPath) : new ElevatedScript().CreateFile(fullPath);
        string message = LocalizationService.Format(isFolder ? "ElevateCreateFolder" : "ElevateCreateFile", name, PathManager.GetName(baseDir));
        return await RunElevatedAsync(message, script) ? fullPath : null;
    }

    private void CreateEntry(string fullPath, bool isFolder)
    {
        if (isFolder)
        {
            _operationService.CreateFolder(fullPath);
            return;
        }

        _operationService.CreateFile(fullPath);
    }

    public void ToggleBookmark(string path)
    {
        _bookmarkService.AddOrRemoveBookmark(path);
        LoadPlaces();
    }

    public void RemoveBookmark(string path)
    {
        _bookmarkService.RemoveBookmark(path);
        LoadPlaces();
    }

    public void OpenAsRoot(string? targetPath = null)
    {
        string path = targetPath ?? CurrentPath;
        Logger.LogI("Opened directory as root");
        FileExecutionService.OpenAsRoot(path);
    }

    public string CommandDirectory => Directory.Exists(CurrentPath) ? CurrentPath : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static bool IsProgramAvailable(string name, string workingDir)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        if (name.Contains('/'))
        {
            string candidate = Path.GetFullPath(Path.Combine(workingDir, name));
            return File.Exists(candidate) && FileUtils.IsFileExecutable(candidate);
        }

        string[] searchDirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries);
        return searchDirs.Any(dir => File.Exists(Path.Combine(dir, name)) && FileUtils.IsFileExecutable(Path.Combine(dir, name)));
    }

    public bool RunShellCommand(string workingDir, string commandLine)
    {
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = "sh",
                WorkingDirectory = workingDir,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(commandLine);

            using Process? process = Process.Start(psi);
            Logger.LogI("Ran path bar command");
            return process != null;
        }
        catch (Exception ex)
        {
            StatusText = LocalizationService.Format("CommandFailed", commandLine, ex.Message);
            return false;
        }
    }

    public void OpenTerminal(string? workingDir = null, string? command = null)
    {
        string dir = workingDir ?? CurrentPath;
        if (string.IsNullOrEmpty(command) && TryOpenRemoteTerminal(dir))
        {
            return;
        }

        string[] candidates = ["x-terminal-emulator", "gnome-terminal", "kitty", "alacritty", "konsole", "xfce4-terminal", "xterm"];
        HashSet<IntPtr> existingWindows = X11WindowHelper.GetClientWindows();

        foreach (string candidate in candidates)
        {
            try
            {
                ProcessStartInfo psi = new()
                {
                    FileName = candidate,
                    WorkingDirectory = dir,
                    UseShellExecute = false,
                };

                if (!string.IsNullOrEmpty(command))
                {
                    psi.Arguments = candidate == "gnome-terminal" ? $"-- {command}" : $"-e {command}";
                }

                StartupNotification.Apply(psi);
                Process? proc = ProcessUtils.StartDetached(psi);
                if (proc != null)
                {
                    X11WindowHelper.ActivateNextNewWindow(existingWindows);
                    Logger.LogI("Opened terminal");
                    return;
                }
            }
            catch
            {
                continue;
            }
        }
    }

    private bool TryOpenRemoteTerminal(string dir)
    {
        if (!PathManager.IsRemote(dir))
        {
            return false;
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? password = _networkBookmarkService.FindPassword(dir);
        RemoteTerminalSession? session = RemoteTerminalCommand.BuildSession(dir, password, program => IsProgramAvailable(program, home), out string? missingProgram);
        if (session == null && missingProgram != null)
        {
            StatusText = LocalizationService.Format("RemoteTerminalClientMissing", missingProgram);
        }

        if (session == null)
        {
            return false;
        }

        RunInTerminalAt(home, session.Command, null, session.Environment);
        Logger.LogI("Opened remote terminal session");
        return true;
    }

    private List<BreadcrumbItem> BuildBreadcrumbs(string path)
    {
        List<BreadcrumbItem> crumbs = new();
        if (string.IsNullOrEmpty(path))
        {
            return crumbs;
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (NetworkBrowseService.IsBrowseLocation(path))
        {
            bool isRoot = NetworkBrowseService.IsNetworkRoot(path);
            crumbs.Add(new BreadcrumbItem { Name = LocalizationService.Get("NetworkBrowse"), FullPath = NetworkBrowseService.NetworkRoot, IsLast = isRoot });
            if (!isRoot)
            {
                crumbs.Add(new BreadcrumbItem { Name = NetworkBrowseService.GetLocationName(path), FullPath = path, IsLast = true });
            }

            return crumbs;
        }

        string root = PathManager.GetRoot(path);
        if (PathManager.IsRoot(path))
        {
            crumbs.Add(new BreadcrumbItem { Name = GetRootCrumbName(root), FullPath = root, IsLast = true });
            return crumbs;
        }

        if (TryGetMountCrumb(path, out string mountPath, out string mountName))
        {
            AddRootedCrumbs(crumbs, mountPath, mountName, path);
            return crumbs;
        }

        if (path.Equals(userProfile, StringComparison.OrdinalIgnoreCase))
        {
            crumbs.Add(new BreadcrumbItem { Name = LocalizationService.Get("Home"), FullPath = userProfile, IsLast = true });
            return crumbs;
        }

        if (path.StartsWith(userProfile + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            AddRootedCrumbs(crumbs, userProfile, LocalizationService.Get("Home"), path);
            return crumbs;
        }

        crumbs.Add(new BreadcrumbItem { Name = GetRootCrumbName(root), FullPath = root, IsLast = false });
        string[] rootParts = PathManager.GetSegments(path);
        string currentAccum = root;

        for (int i = 0; i < rootParts.Length; i++)
        {
            currentAccum = Path.Combine(currentAccum, rootParts[i]);
            crumbs.Add(new BreadcrumbItem
            {
                Name = rootParts[i],
                FullPath = currentAccum,
                IsLast = i == rootParts.Length - 1,
            });
        }

        return crumbs;
    }

    private static string GetRootCrumbName(string root)
    {
        return root == PathManager.RootPath && !PathManager.IsWindows ? LocalizationService.Get("Root") : PathManager.TrimEnd(root).TrimEnd(PathManager.Separators);
    }

    private static void AddRootedCrumbs(List<BreadcrumbItem> crumbs, string rootPath, string rootName, string path)
    {
        string relative = path.Substring(rootPath.Length).TrimStart(Path.DirectorySeparatorChar);
        string[] parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        crumbs.Add(new BreadcrumbItem { Name = rootName, FullPath = rootPath, IsLast = parts.Length == 0 });

        string accum = rootPath;
        for (int i = 0; i < parts.Length; i++)
        {
            accum = Path.Combine(accum, parts[i]);
            crumbs.Add(new BreadcrumbItem
            {
                Name = parts[i],
                FullPath = accum,
                IsLast = i == parts.Length - 1,
            });
        }
    }

    private bool TryGetMountCrumb(string path, out string mountPath, out string name)
    {
        mountPath = "";
        name = "";

        string gvfsRoot = GvfsPath.MountDirectory + "/";
        if (path.StartsWith(gvfsRoot, StringComparison.Ordinal))
        {
            string mountDir = path[gvfsRoot.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (mountDir.Length == 0)
            {
                return false;
            }

            mountPath = gvfsRoot + mountDir;
            string mount = mountPath;
            PlaceItem? place = Places.FirstOrDefault(p => !p.IsHeader && PathManager.AreEqual(p.Path, mount));
            name = place?.Name ?? GetGvfsFastName(mountPath);
            return true;
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        PlaceItem? device = Places
            .Where(p => !p.IsHeader && p.Category == PlaceCategory.Devices && p.IsMounted && Path.IsPathRooted(p.Path))
            .Where(p => !PathManager.IsRoot(p.Path) && !PathManager.IsSameOrAncestor(p.Path, userProfile))
            .Where(p => PathManager.IsSameOrAncestor(p.Path, path))
            .OrderByDescending(p => PathManager.TrimEnd(p.Path).Length)
            .FirstOrDefault();
        if (device == null)
        {
            return false;
        }

        mountPath = PathManager.TrimEnd(device.Path);
        name = device.Name;
        return true;
    }

    private static string FormatEta(TimeSpan? eta)
    {
        if (!eta.HasValue)
        {
            return LocalizationService.Get("Calculating");
        }

        if (eta.Value.TotalSeconds <= 0)
        {
            return LocalizationService.Get("EtaAlmostDone");
        }

        int seconds = (int) Math.Ceiling(eta.Value.TotalSeconds);
        if (seconds < 5)
        {
            return LocalizationService.Get("EtaFewSeconds");
        }

        if (seconds < 60)
        {
            return LocalizationService.Format("EtaSeconds", seconds);
        }

        int minutes = seconds / 60;
        int remSec = seconds % 60;
        if (minutes < 60)
        {
            return remSec == 0 ? LocalizationService.Format("EtaMinutes", minutes) : LocalizationService.Format("EtaMinutesSeconds", minutes, remSec);
        }

        return LocalizationService.Format("EtaHoursMinutes", minutes / 60, minutes % 60);
    }

    private void UpdateStatus()
    {
        TimeSpan hold = _statusHoldUntil - DateTime.UtcNow;
        if (hold > TimeSpan.Zero)
        {
            DispatcherTimer.RunOnce(UpdateStatus, hold);
            return;
        }

        PaneViewModel pane = ActivePane;
        if (pane.IsLoading && pane.IsSubfolderSearch)
        {
            StatusText = LocalizationService.Format("StatusSearching", pane.Items.Count);
            return;
        }

        if (pane.IsLoading)
        {
            StatusText = pane.Items.Count > 0 ? LocalizationService.Format("StatusItemsLoading", pane.Items.Count) : LocalizationService.Get("LoadingEllipsis");
            return;
        }

        List<FileItemViewModel> selection = pane.GetSelection();
        long selectedBytes = 0;
        int filesWithBytes = 0;
        foreach (FileItemViewModel item in selection)
        {
            if (item.Entry is FileEntry file)
            {
                selectedBytes += file.FileSize;
                filesWithBytes++;
            }
        }

        string freeSpace = GetFreeDiskSpace(pane.CurrentPath);
        string freeStr = !string.IsNullOrEmpty(freeSpace) ? LocalizationService.Format("StatusFreeSpace", freeSpace) : "";
        if (pane.UnreadableFolderCount > 0)
        {
            freeStr = LocalizationService.Format("StatusUnreadableFolders", pane.UnreadableFolderCount) + freeStr;
        }

        if (selection.Count > 0)
        {
            string selected = filesWithBytes > 0
                ? LocalizationService.Format("StatusItemsSelectedSize", pane.Items.Count, selection.Count, FileUtils.FormatSize(selectedBytes))
                : LocalizationService.Format("StatusItemsSelected", pane.Items.Count, selection.Count);
            StatusText = selected + freeStr;
        }
        else if (pane.SearchLimitReached)
        {
            StatusText = LocalizationService.Format("StatusSearchLimit", FolderSearcher.MaxMatches);
        }
        else
        {
            StatusText = LocalizationService.Format("StatusItems", pane.Items.Count) + freeStr;
        }
    }

    private void MigrateLegacyAssociations()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(_associationsPath))
        {
            return;
        }

        try
        {
            string json = File.ReadAllText(_associationsPath);
            Dictionary<string, string>? data = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            foreach (KeyValuePair<string, string> kvp in data ?? new())
            {
                string ext = kvp.Key.StartsWith('.') ? kvp.Key : "." + kvp.Key;
                MimeService.SetDefaultApplication(ext, kvp.Value);
            }

            File.Move(_associationsPath, _associationsPath + ".migrated", true);
            Logger.LogI($"Migrated {data?.Count ?? 0} legacy file associations to MIME defaults");
        }
        catch { }
    }

    private static string GetGvfsFastName(string mountPath)
    {
        string rawName = Path.GetFileName(mountPath);
        if (rawName.StartsWith("mtp:host=", StringComparison.OrdinalIgnoreCase))
        {
            string hostPart = rawName["mtp:host=".Length..];
            string[] parts = hostPart.Split('_', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
            {
                return string.Join(" ", parts.Take(Math.Min(2, parts.Length)));
            }

            return LocalizationService.Get("AndroidDevice");
        }

        if (rawName.StartsWith("afc:host=", StringComparison.OrdinalIgnoreCase))
        {
            return LocalizationService.Get("AppleDevice");
        }

        if (rawName.StartsWith("gphoto2:host=", StringComparison.OrdinalIgnoreCase))
        {
            return LocalizationService.Get("DigitalCamera");
        }

        foreach ((string prefix, string label) in new[] { ("sftp:host=", "SFTP"), ("ftp:host=", "FTP"), ("dav:host=", "WebDAV"), ("davs:host=", "WebDAV"), ("smb-share:server=", "SMB") })
        {
            if (!rawName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string hostPart = rawName[prefix.Length..];
            int commaIdx = hostPart.IndexOf(',');
            string host = commaIdx >= 0 ? hostPart[..commaIdx] : hostPart;
            return $"{host} ({label})";
        }

        return rawName;
    }

    private const int GvfsNameTimeoutMs = 3000;

    private static void ResolveGvfsDisplayNameAsync(string mountPath, PlaceItem item)
    {
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = "gio",
                Arguments = $"info -a standard::display-name \"{mountPath}\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using Process? process = Process.Start(psi);
            if (process == null)
            {
                return;
            }

            Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(GvfsNameTimeoutMs))
            {
                process.Kill(true);
                return;
            }

            string output = outputTask.GetAwaiter().GetResult();
            string[] lines = output.Split('\n');
            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("display name:", StringComparison.OrdinalIgnoreCase))
                {
                    string val = trimmed["display name:".Length..].Trim();
                    if (!string.IsNullOrEmpty(val) && val != item.Name)
                    {
                        Dispatcher.UIThread.Post(() => item.Name = val);
                        return;
                    }
                }

                if (trimmed.StartsWith("standard::display-name:", StringComparison.OrdinalIgnoreCase))
                {
                    string val = trimmed["standard::display-name:".Length..].Trim();
                    if (!string.IsNullOrEmpty(val) && val != item.Name)
                    {
                        Dispatcher.UIThread.Post(() => item.Name = val);
                        return;
                    }
                }
            }
        }
        catch
        {
        }
    }

    private string _freeSpacePath = "";
    private string _freeSpaceText = "";

    private string GetFreeDiskSpace(string path)
    {
        if (path == _freeSpacePath)
        {
            return _freeSpaceText;
        }

        _freeSpacePath = path;
        _freeSpaceText = "";
        if (string.IsNullOrEmpty(path) || NetworkBrowseService.IsBrowseLocation(path))
        {
            return "";
        }

        Task.Run(() => FileUtils.GetAvailableFreeSpace(path)).ContinueWith(t =>
        {
            long? available = t.IsCompletedSuccessfully ? t.Result : null;
            Dispatcher.UIThread.Post(() =>
            {
                if (_freeSpacePath != path || available == null)
                {
                    return;
                }

                _freeSpaceText = FormatBytes(available.Value);
                UpdateStatus();
            });
        });

        return "";
    }

    private void InvalidateFreeSpace()
    {
        _freeSpacePath = "";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        double size = bytes;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int unitIndex = 0;

        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }

        return $"{size:0.##} {units[unitIndex]}";
    }

    public void Dispose()
    {
        _reloadPlacesCts?.Dispose();
        _phoneMonitorCts.Cancel();
        lock (_deviceWatchers)
        {
            foreach (IDisposable w in _deviceWatchers)
            {
                w.Dispose();
            }

            _deviceWatchers.Clear();
        }

        try
        {
            if (_udisksMonitorProcess != null && !_udisksMonitorProcess.HasExited)
            {
                _udisksMonitorProcess.Kill(true);
            }
        }
        catch { }
        _udisksMonitorProcess?.Dispose();
        _udisksMonitorProcess = null;

        Pane1.Dispose();
        Pane2.Dispose();
        Pane3.Dispose();
        foreach (OperationProgressViewModel operation in Operations.ToList())
        {
            operation.Cancel();
        }
    }
}
