using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using FileExplorer.Core.Entries;
using FileExplorer.Core.Interfaces;
using FileExplorer.Core.Services;
using FileExplorer.Core.States;
using FileExplorer.Core.Utilities;
using FileExplorer.Gui.Models;
using FileExplorer.Gui.Services;

namespace FileExplorer.Gui.ViewModels;

public partial class PaneViewModel : ViewModelBase, IDisposable
{
    private readonly FileSystemService _fileService;
    private readonly NetworkBrowseService _networkBrowser = new();
    private readonly Func<bool> _showHiddenFiles;
    private const int MaxMoveSortCount = 3000;

    private NavigationState? _navigation;
    private string _currentPath = "";
    private string? _searchPattern;
    private bool _searchSubfolders;
    private bool _isSearching;
    private bool _isInFoundOrder;
    private FileItemViewModel? _selectedItem;
    private bool _isActive;
    private bool _isLoading;
    private bool _isExternalLoading;
    private CancellationTokenSource? _loadCts;
    private FileSystemWatcher? _watcher;
    private const int MinSilentRefreshGapMs = 1000;

    private DispatcherTimer? _debounceTimer;
    private int _silentRefreshScheduled;
    private long _lastSilentRefreshAt;

    private readonly HashSet<string> _foundFolders = new(StringComparer.Ordinal);

    public event Action<PaneViewModel>? BeforeLoad;
    public event Action<PaneViewModel>? ContentChanged;
    public event Action<PaneViewModel>? SelectionChanged;
    public event Action<PaneViewModel, string>? LoadFailed;
    public event Action<PaneViewModel, string, bool>? LoginRequired;

    public PaneViewModel(FileSystemService fileService, Func<bool> showHiddenFiles)
    {
        _fileService = fileService;
        _showHiddenFiles = showHiddenFiles;
    }

    public Func<string, bool>? FileFilter { get; set; }

    public FileItemComparer SortComparer { get; private set; } = FileItemComparer.Default;

    public BulkObservableCollection<FileItemViewModel> Items { get; } = new();
    public ObservableCollection<FileItemViewModel> SelectedItems { get; } = new();

    public string? BreadcrumbTrail { get; set; }

    public string CurrentPath => _currentPath;

    public bool IsOpen => !string.IsNullOrEmpty(_currentPath);

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(ShowLoadingBar));
            }
        }
    }

    public bool IsExternalLoading
    {
        get => _isExternalLoading;
        set
        {
            if (SetProperty(ref _isExternalLoading, value))
            {
                OnPropertyChanged(nameof(ShowLoadingBar));
            }
        }
    }

    public bool ShowLoadingBar => IsLoading || IsExternalLoading;

    public string? SearchPattern => string.IsNullOrEmpty(_searchPattern) ? null : _searchPattern;
    public bool IsSubfolderSearch => _searchSubfolders && SearchPattern != null;
    public bool SearchLimitReached { get; private set; }
    public int UnreadableFolderCount { get; private set; }

    public bool IsInTrash => IsOpen && _currentPath.Contains("/.local/share/Trash");
    public bool IsVirtual => NetworkBrowseService.IsBrowseLocation(_currentPath);
    public bool CanGoBack => _navigation?.CanGoBack ?? false;
    public bool CanGoForward => _navigation?.CanGoForward ?? false;
    public bool CanGoUp => IsOpen && (IsVirtual ? NetworkBrowseService.GetParent(_currentPath) != null : Path.GetDirectoryName(_currentPath) != null);

    public static bool IsNavigable(string? path)
    {
        return NetworkBrowseService.IsBrowseLocation(path) || PathManager.IsRemote(path) || Directory.Exists(path);
    }

    public FileItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (!SetProperty(ref _selectedItem, value))
            {
                return;
            }

            NotifySelectionProperties();
            SelectionChanged?.Invoke(this);
        }
    }

    public bool IsItemSelected => SelectedItem != null;
    public bool IsFolderSelected => SelectedItem?.IsDirectory == true;
    public bool IsFileSelected => IsItemSelected && !IsFolderSelected;
    public bool IsEmptySpaceSelected => !IsItemSelected;
    public bool CanBookmarkSelection => IsFolderSelected || IsEmptySpaceSelected;
    public bool CanOpenContainingFolder => IsItemSelected && IsSubfolderSearch;
    public bool CanCopyPath => true;
    public bool CanCreateNew => IsEmptySpaceSelected || IsFolderSelected;
    public bool CanColorSelection => IsFolderSelected;
    public bool CanExtractSelection => SelectedItem is FileItemViewModel item && (item.FileType == FileType.Archive || MainWindowViewModel.IsArchiveFile(item.FullPath));

    private void NotifySelectionProperties()
    {
        OnPropertyChanged(nameof(IsItemSelected));
        OnPropertyChanged(nameof(IsFolderSelected));
        OnPropertyChanged(nameof(IsFileSelected));
        OnPropertyChanged(nameof(IsEmptySpaceSelected));
        OnPropertyChanged(nameof(CanBookmarkSelection));
        OnPropertyChanged(nameof(CanOpenContainingFolder));
        OnPropertyChanged(nameof(CanCopyPath));
        OnPropertyChanged(nameof(CanCreateNew));
        OnPropertyChanged(nameof(CanColorSelection));
        OnPropertyChanged(nameof(CanExtractSelection));
    }

    private void NotifyPathProperties()
    {
        OnPropertyChanged(nameof(CurrentPath));
        OnPropertyChanged(nameof(IsOpen));
        OnPropertyChanged(nameof(IsInTrash));
        OnPropertyChanged(nameof(IsVirtual));
        OnPropertyChanged(nameof(IsSubfolderSearch));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(CanGoUp));
    }

    public List<FileItemViewModel> GetSelection()
    {
        if (SelectedItems.Count > 0)
        {
            return SelectedItems.ToList();
        }

        return SelectedItem != null ? [SelectedItem] : [];
    }

    public void SetSelection(IEnumerable<FileItemViewModel> selected, FileItemViewModel? primary)
    {
        SelectedItems.Clear();
        foreach (FileItemViewModel item in selected)
        {
            SelectedItems.Add(item);
        }

        SelectedItem = primary ?? SelectedItems.FirstOrDefault();
        SelectionChanged?.Invoke(this);
    }

    public void ClearSelection()
    {
        SelectedItems.Clear();
        SelectedItem = null;
        SelectionChanged?.Invoke(this);
    }

    public void NavigateTo(string path)
    {
        if (string.IsNullOrEmpty(path) || !IsNavigable(path))
        {
            return;
        }

        _navigation ??= new(path);
        _navigation.NavigateTo(path);
        Load(_navigation.CurrentPath);
    }

    public void GoBack()
    {
        if (_navigation == null || !_navigation.CanGoBack)
        {
            return;
        }

        _navigation.GoBack();
        Load(_navigation.CurrentPath);
    }

    public void GoForward()
    {
        if (_navigation == null || !_navigation.CanGoForward)
        {
            return;
        }

        _navigation.GoForward();
        Load(_navigation.CurrentPath);
    }

    public void GoUp()
    {
        if (IsVirtual)
        {
            string? virtualParent = NetworkBrowseService.GetParent(_currentPath);
            if (virtualParent != null)
            {
                NavigateTo(virtualParent);
            }

            return;
        }

        string? parent = Path.GetDirectoryName(_currentPath);
        if (string.IsNullOrEmpty(parent) || !IsNavigable(parent))
        {
            return;
        }

        NavigateTo(parent);
    }

    public void Reload(string? searchPattern = null, bool searchSubfolders = false)
    {
        if (searchSubfolders && TryNarrowSearch(searchPattern))
        {
            return;
        }

        Load(_currentPath, searchPattern, searchSubfolders);
    }

    public void Refresh(bool restartSearch = false)
    {
        if (IsSubfolderSearch ? restartSearch : IsLoading || Items.Count == 0 || IsVirtual)
        {
            Load(_currentPath, _searchPattern, _searchSubfolders);
            return;
        }

        CancelScheduledSilentRefresh();
        RefreshSilent();
    }

    public void TakeOver(PaneViewModel other)
    {
        NavigationState? navigation = other._navigation;
        if (navigation == null)
        {
            return;
        }

        string? trail = other.BreadcrumbTrail;
        other.Close();

        _navigation = navigation;
        BreadcrumbTrail = trail;
        Load(navigation.CurrentPath);
    }

    public void Close()
    {
        _loadCts?.Cancel();
        CancelScheduledSilentRefresh();
        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
        }

        _navigation = null;
        _currentPath = "";
        _searchPattern = null;
        _searchSubfolders = false;
        _isSearching = false;
        BreadcrumbTrail = null;

        BeforeLoad?.Invoke(this);
        ClearSelection();
        Items.Clear();
        IsLoading = false;
        NotifyPathProperties();
    }

    public void Load(string path, string? searchPattern = null, bool searchSubfolders = false)
    {
        if (string.IsNullOrEmpty(path) || !IsNavigable(path))
        {
            return;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        CancellationTokenSource cts = new();
        _loadCts = cts;
        CancellationToken token = cts.Token;

        _currentPath = path;
        _searchPattern = searchPattern;
        _searchSubfolders = searchSubfolders && !NetworkBrowseService.IsBrowseLocation(path);
        _isSearching = false;
        _foundFolders.Clear();
        SearchLimitReached = false;
        UnreadableFolderCount = 0;
        UpdateWatcher(path);

        BeforeLoad?.Invoke(this);
        ClearSelection();
        Items.Clear();
        IsLoading = true;
        NotifyPathProperties();

        if (NetworkBrowseService.IsBrowseLocation(path))
        {
            LoadNetworkLocation(path, searchPattern, cts);
            return;
        }

        if (IsSubfolderSearch)
        {
            SearchSubfolders(cts);
            return;
        }

        bool showHidden = _showHiddenFiles();
        Func<string, bool>? fileFilter = FileFilter;
        Func<string, bool>? nameFilter = CreateNameFilter();
        Task.Run(() =>
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            ClipboardMode clipMode = ClipboardMode.Copy;
            string[] clipPaths = [];
            try
            {
                ClipboardService.ReadPaths(out clipMode, out clipPaths);
            }
            catch
            {
            }

            List<FileItemViewModel> batch = new();
            Stopwatch stopwatch = Stopwatch.StartNew();
            string? error = null;
            int batchThreshold = 25;

            try
            {
                foreach (IFileSystemEntry entry in _fileService.EnumerateFolderEntries(path, nameFilter, token))
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    if (!showHidden && entry.IsHidden)
                    {
                        continue;
                    }

                    if (fileFilter != null && entry is FileEntry && !fileFilter(entry.FullName))
                    {
                        continue;
                    }

                    FileItemViewModel item = FileItemViewModel.FromEntry(entry, token);
                    if (clipMode == ClipboardMode.Cut && clipPaths.Contains(entry.FullPath))
                    {
                        item.IsCut = true;
                    }

                    batch.Add(item);

                    if (batch.Count >= batchThreshold || stopwatch.ElapsedMilliseconds >= 60)
                    {
                        PostBatch(batch, token);
                        batch = new();
                        if (batchThreshold < 120)
                        {
                            batchThreshold = Math.Min(batchThreshold * 2, 120);
                        }

                        stopwatch.Restart();
                        Thread.Sleep(10);
                    }
                }

                if (batch.Count > 0)
                {
                    PostBatch(batch, token);
                }
            }
            catch (Exception ex)
            {
                error = ex is OperationCanceledException ? null : ex.Message;
            }
            finally
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_loadCts != cts)
                    {
                        return;
                    }

                    IsLoading = false;
                    ContentChanged?.Invoke(this);

                    if (!string.IsNullOrEmpty(error) && PathManager.IsRemote(path))
                    {
                        LoadFailed?.Invoke(this, error);
                    }
                }, DispatcherPriority.Background);
            }
        }, token);
    }

    private Func<string, bool>? CreateNameFilter()
    {
        if (SearchPattern == null)
        {
            return null;
        }

        NameMatcher matcher = NameMatcher.Create(SearchPattern);
        return name => matcher.IsMatch(name);
    }

    private void LoadNetworkLocation(string path, string? searchPattern, CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        string filter = (searchPattern ?? "").Trim('*');
        Task.Run(async () =>
        {
            List<FileItemViewModel> items = new();
            string? error;
            bool needsLogin = false;
            bool loginRejected = false;
            try
            {
                NetworkBrowseResult result = await _networkBrowser.BrowseAsync(path, token);
                error = result.Error;
                needsLogin = result.NeedsCredentials;
                loginRejected = result.CredentialsRejected;
                items = result.Entries
                    .Where(e => filter.Length == 0 || e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .Select(CreateNetworkItem)
                    .ToList();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_loadCts != cts)
                {
                    return;
                }

                Items.AddRange(items);
                IsLoading = false;
                ContentChanged?.Invoke(this);

                if (needsLogin && LoginRequired != null)
                {
                    LoginRequired.Invoke(this, path, loginRejected);
                    return;
                }

                if (!string.IsNullOrEmpty(error))
                {
                    LoadFailed?.Invoke(this, error);
                }
            }, DispatcherPriority.Background);
        }, token);
    }

    private static FileItemViewModel CreateNetworkItem(NetworkBrowseEntry entry)
    {
        bool isContainer = entry.Kind == NetworkBrowseKind.Container;
        return new()
        {
            Entry = new FolderEntry { FullName = entry.Name, FullPath = entry.Uri },
            Name = entry.Name,
            FullPath = entry.Uri,
            IsDirectory = true,
            SizeString = "",
            TypeString = LocalizationService.Get(isContainer ? "NetworkServer" : "NetworkShare"),
            ModifiedString = "",
            IsHidden = false,
            IsAccessDenied = false,
            Icon = IconService.Get(isContainer ? "network" : "folder"),
        };
    }

    private void PostBatch(List<FileItemViewModel> batch, CancellationToken token)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            AddSorted(batch);
            ContentChanged?.Invoke(this);
        }, DispatcherPriority.Background);
    }

    private void AddSorted(List<FileItemViewModel> batch)
    {
        FileItemComparer comparer = SortComparer;
        batch.Sort(comparer);

        int next = 0;
        while (next < batch.Count && Items.Count > 0 && comparer.Compare(Items[^1], batch[next]) > 0)
        {
            Items.Insert(FindInsertIndex(batch[next], comparer), batch[next]);
            next++;
        }

        if (next < batch.Count)
        {
            Items.AddRange(batch.GetRange(next, batch.Count - next));
        }
    }

    private int FindInsertIndex(FileItemViewModel item, FileItemComparer comparer)
    {
        return FindInsertIndex(item, comparer, Items.Count);
    }

    private int FindInsertIndex(FileItemViewModel item, FileItemComparer comparer, int high)
    {
        int low = 0;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (comparer.Compare(Items[mid], item) <= 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    public void ApplySort(FileItemComparer comparer)
    {
        SortComparer = comparer;
        _isInFoundOrder = false;
        if (Items.Count < 2 || IsVirtual)
        {
            return;
        }

        List<FileItemViewModel> sorted = Items.Order(comparer).ToList();
        if (sorted.Count > MaxMoveSortCount)
        {
            Items.ReplaceAll(sorted);
            ContentChanged?.Invoke(this);
            return;
        }

        SyncFolderItems(Items, sorted);
        ContentChanged?.Invoke(this);
    }

    private void RefreshSilent()
    {
        if (!IsOpen)
        {
            return;
        }

        if (IsSubfolderSearch)
        {
            RefreshFound();
            return;
        }

        string path = _currentPath;
        string? search = SearchPattern;
        Func<string, bool>? nameFilter = CreateNameFilter();
        bool showHidden = _showHiddenFiles();
        Func<string, bool>? fileFilter = FileFilter;

        Task.Run(() =>
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            ClipboardMode clipMode = ClipboardMode.Copy;
            string[] clipPaths = [];
            try
            {
                ClipboardService.ReadPaths(out clipMode, out clipPaths);
            }
            catch
            {
            }

            FileItemComparer comparer = SortComparer;
            List<FileItemViewModel> allItems = new();
            try
            {
                foreach (IFileSystemEntry entry in _fileService.EnumerateFolderEntries(path, nameFilter, CancellationToken.None))
                {
                    if (!showHidden && entry.IsHidden)
                    {
                        continue;
                    }

                    if (fileFilter != null && entry is FileEntry && !fileFilter(entry.FullName))
                    {
                        continue;
                    }

                    FileItemViewModel item = FileItemViewModel.FromEntry(entry);
                    if (clipMode == ClipboardMode.Cut && clipPaths.Contains(entry.FullPath))
                    {
                        item.IsCut = true;
                    }

                    allItems.Add(item);
                }
            }
            catch
            {
                return;
            }

            List<FileItemViewModel> sortedItems = allItems.Order(comparer).ToList();

            Dispatcher.UIThread.Post(() =>
            {
                if (_currentPath != path || SearchPattern != search || IsSubfolderSearch)
                {
                    return;
                }

                if (SortComparer != comparer)
                {
                    sortedItems.Sort(SortComparer);
                }

                SyncFolderItems(Items, sortedItems);
                DeselectMissingItems();
                ContentChanged?.Invoke(this);
            });
        });
    }

    private void DeselectMissingItems()
    {
        HashSet<FileItemViewModel> remaining = new(Items);
        for (int i = SelectedItems.Count - 1; i >= 0; i--)
        {
            if (!remaining.Contains(SelectedItems[i]))
            {
                SelectedItems.RemoveAt(i);
            }
        }

        if (SelectedItem != null && !remaining.Contains(SelectedItem))
        {
            SelectedItem = null;
        }
    }

    private static void SyncFolderItems(ObservableCollection<FileItemViewModel> currentItems, List<FileItemViewModel> freshItems)
    {
        Dictionary<string, FileItemViewModel> freshMap = new(StringComparer.OrdinalIgnoreCase);
        foreach (FileItemViewModel item in freshItems)
        {
            freshMap[item.FullPath] = item;
        }

        for (int i = currentItems.Count - 1; i >= 0; i--)
        {
            if (!freshMap.ContainsKey(currentItems[i].FullPath))
            {
                currentItems.RemoveAt(i);
            }
        }

        for (int i = 0; i < freshItems.Count; i++)
        {
            FileItemViewModel fresh = freshItems[i];
            if (i >= currentItems.Count)
            {
                currentItems.Add(fresh);
            }
            else if (!string.Equals(currentItems[i].FullPath, fresh.FullPath, StringComparison.OrdinalIgnoreCase))
            {
                int existingIdx = -1;
                for (int j = i + 1; j < currentItems.Count; j++)
                {
                    if (string.Equals(currentItems[j].FullPath, fresh.FullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        existingIdx = j;
                        break;
                    }
                }

                if (existingIdx != -1)
                {
                    currentItems.Move(existingIdx, i);
                }
                else
                {
                    currentItems.Insert(i, fresh);
                }
            }
            else if (currentItems[i].SizeString != fresh.SizeString || currentItems[i].ModifiedString != fresh.ModifiedString)
            {
                currentItems[i] = fresh;
            }
            else if (currentItems[i].IsCut != fresh.IsCut)
            {
                currentItems[i].IsCut = fresh.IsCut;
            }
        }
    }

    private void UpdateWatcher(string path)
    {
        try
        {
            if (_watcher == null)
            {
                _watcher = new()
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    IncludeSubdirectories = false,
                };
                _watcher.Created += (s, e) => OnWatcherEvent(e);
                _watcher.Deleted += (s, e) => OnWatcherEvent(e);
                _watcher.Renamed += (s, e) => OnWatcherEvent(e);
                _watcher.Changed += (s, e) => OnWatcherEvent(e);
                _watcher.Error += (s, e) => ScheduleSilentRefresh(300);
            }

            _watcher.EnableRaisingEvents = false;
            if (PathManager.IsRemote(path))
            {
                FileSystemWatcher watcher = _watcher;
                Task.Run(() => AttachWatcher(watcher, path));
                return;
            }

            if (Directory.Exists(path))
            {
                _watcher.Path = path;
                _watcher.EnableRaisingEvents = true;
            }
        }
        catch
        {
            if (_watcher != null)
            {
                _watcher.EnableRaisingEvents = false;
            }
        }
    }

    private void AttachWatcher(FileSystemWatcher watcher, string path)
    {
        lock (watcher)
        {
            try
            {
                if (_currentPath != path || !Directory.Exists(path))
                {
                    return;
                }

                watcher.Path = path;
                watcher.EnableRaisingEvents = _currentPath == path;
            }
            catch
            {
                watcher.EnableRaisingEvents = false;
            }
        }
    }

    private void OnWatcherEvent(FileSystemEventArgs e)
    {
        if (ArchiveService.IsPartialArchive(e.FullPath))
        {
            return;
        }

        if (e.ChangeType == WatcherChangeTypes.Deleted)
        {
            Dispatcher.UIThread.Post(() => RemoveDeletedItem(e));
        }

        ScheduleSilentRefresh(200);
    }

    private void RemoveDeletedItem(FileSystemEventArgs e)
    {
        FileItemViewModel? item = IsSubfolderSearch
            ? Items.FirstOrDefault(i => i.FullPath == e.FullPath)
            : Items.FirstOrDefault(i => string.Equals(i.FullPath, e.FullPath, StringComparison.OrdinalIgnoreCase) || string.Equals(i.Name, e.Name, StringComparison.OrdinalIgnoreCase));
        if (item == null)
        {
            return;
        }

        Items.Remove(item);
        SelectedItems.Remove(item);
        if (SelectedItem == item)
        {
            SelectedItem = null;
        }

        ContentChanged?.Invoke(this);
    }

    private void ScheduleSilentRefresh(int delayMs)
    {
        if (Interlocked.Exchange(ref _silentRefreshScheduled, 1) == 1)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            long sinceLastRefresh = Environment.TickCount64 - _lastSilentRefreshAt;

            _debounceTimer?.Stop();
            _debounceTimer = new()
            {
                Interval = TimeSpan.FromMilliseconds(Math.Max(delayMs, MinSilentRefreshGapMs - sinceLastRefresh)),
            };
            _debounceTimer.Tick += (s, args) =>
            {
                _debounceTimer.Stop();
                Volatile.Write(ref _silentRefreshScheduled, 0);
                _lastSilentRefreshAt = Environment.TickCount64;
                RefreshSilent();
            };
            _debounceTimer.Start();
        });
    }

    private void CancelScheduledSilentRefresh()
    {
        _debounceTimer?.Stop();
        Volatile.Write(ref _silentRefreshScheduled, 0);
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
        _debounceTimer?.Stop();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
    }
}
