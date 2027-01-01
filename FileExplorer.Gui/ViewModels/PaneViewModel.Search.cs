using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using FileExplorer.Core.Interfaces;
using FileExplorer.Core.Services;
using FileExplorer.Core.Utilities;

namespace FileExplorer.Gui.ViewModels;

public partial class PaneViewModel
{
    public void StopSearch()
    {
        if (_isSearching)
        {
            _loadCts?.Cancel();
        }
    }

    private void SearchSubfolders(CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        string root = GetSearchRoot();
        FolderSearcher searcher = CreateSearcher(root);
        _isSearching = true;
        _isInFoundOrder = SortComparer.IsDefault;

        Task.Run(() =>
        {
            string? error = null;
            try
            {
                HashSet<string> cutPaths = ReadCutPaths();
                foreach (List<IFileSystemEntry> found in searcher.Search(token))
                {
                    List<FileItemViewModel> batch = found.Select(entry => CreateFoundItem(entry, root, cutPaths, token)).ToList();
                    Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested)
                        {
                            return;
                        }

                        AddFound(batch);
                        ContentChanged?.Invoke(this);
                    }, DispatcherPriority.Background).GetTask().Wait(token);
                }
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
                if (_loadCts != cts || token.IsCancellationRequested)
                {
                    return;
                }

                _isSearching = false;
                SearchLimitReached = searcher.LimitReached;
                UnreadableFolderCount = searcher.UnreadableCount;
                IsLoading = false;
                ContentChanged?.Invoke(this);

                if (error != null)
                {
                    LoadFailed?.Invoke(this, error);
                }
            }, DispatcherPriority.Background);
        }, token);
    }

    // Every match of a longer text is already among the matches of the shorter one.
    private bool TryNarrowSearch(string? searchPattern)
    {
        string? current = SearchPattern;
        if (!IsSubfolderSearch || _isSearching || IsLoading || SearchLimitReached || current == null || searchPattern == null)
        {
            return false;
        }

        if (searchPattern.Length <= current.Length
            || !searchPattern.Contains(current, StringComparison.OrdinalIgnoreCase)
            || !NameMatcher.IsPlainText(current)
            || !NameMatcher.IsPlainText(searchPattern))
        {
            return false;
        }

        NameMatcher matcher = NameMatcher.Create(searchPattern);
        List<FileItemViewModel> remaining = Items.Where(item => matcher.IsMatch(item.Name)).ToList();

        _searchPattern = searchPattern;
        BeforeLoad?.Invoke(this);
        ClearSelection();
        Items.ReplaceAll(remaining);
        ContentChanged?.Invoke(this);
        return true;
    }

    // Looks only at folders with matches, a file change must not start the whole search again.
    private void RefreshFound()
    {
        if (_isSearching || _loadCts == null)
        {
            ScheduleSilentRefresh(MinSilentRefreshGapMs);
            return;
        }

        CancellationTokenSource cts = _loadCts;
        CancellationToken token = cts.Token;
        string? search = SearchPattern;
        string root = GetSearchRoot();
        FolderSearcher searcher = CreateSearcher(root);
        List<string> folders = _foundFolders.Append(root).Distinct().ToList();

        Task.Run(() =>
        {
            HashSet<string> unreadable = new(StringComparer.Ordinal);
            Dictionary<string, FileItemViewModel> fresh = new(StringComparer.Ordinal);
            try
            {
                HashSet<string> cutPaths = ReadCutPaths();
                foreach (IFileSystemEntry entry in searcher.Rescan(folders, unreadable, token))
                {
                    fresh[entry.FullPath] = CreateFoundItem(entry, root, cutPaths, token);
                }
            }
            catch
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_loadCts != cts || SearchPattern != search)
                {
                    return;
                }

                SyncFound(fresh, unreadable);
                DeselectMissingItems();
                ContentChanged?.Invoke(this);
            });
        }, token);
    }

    private void SyncFound(Dictionary<string, FileItemViewModel> fresh, HashSet<string> unreadable)
    {
        List<int> missing = new();
        for (int i = 0; i < Items.Count; i++)
        {
            FileItemViewModel item = Items[i];
            if (!fresh.Remove(item.FullPath, out FileItemViewModel? current))
            {
                if (!unreadable.Contains(PathManager.GetParent(item.FullPath)))
                {
                    missing.Add(i);
                }

                continue;
            }

            if (item.SizeString != current.SizeString || item.ModifiedString != current.ModifiedString || item.IsDirectory != current.IsDirectory)
            {
                Items[i] = current;
                continue;
            }

            item.IsCut = current.IsCut;
        }

        Dictionary<string, Queue<FileItemViewModel>> added = fresh.Values
            .GroupBy(item => PathManager.GetParent(item.FullPath))
            .ToDictionary(group => group.Key, group => new Queue<FileItemViewModel>(group));
        for (int i = missing.Count - 1; i >= 0; i--)
        {
            // A renamed item keeps its place.
            string folder = PathManager.GetParent(Items[missing[i]].FullPath);
            if (_isInFoundOrder && added.TryGetValue(folder, out Queue<FileItemViewModel>? candidates) && candidates.TryDequeue(out FileItemViewModel? renamed))
            {
                Items[missing[i]] = renamed;
                continue;
            }

            Items.RemoveAt(missing[i]);
        }

        if (!SearchLimitReached)
        {
            AddFound(added.Values.SelectMany(items => items).ToList());
        }
    }

    private void AddFound(List<FileItemViewModel> batch)
    {
        foreach (FileItemViewModel item in batch)
        {
            _foundFolders.Add(PathManager.GetParent(item.FullPath));
        }

        if (!_isInFoundOrder)
        {
            AddSorted(batch);
            return;
        }

        // Matches in the current folder stay above those in subfolders.
        int directCount = Items.TakeWhile(item => !item.IsInSubfolder).Count();
        batch.Sort(SortComparer);
        foreach (FileItemViewModel item in batch.Where(item => !item.IsInSubfolder))
        {
            Items.Insert(FindInsertIndex(item, SortComparer, directCount), item);
            directCount++;
        }

        Items.AddRange(batch.Where(item => item.IsInSubfolder).ToList());
    }

    private string GetSearchRoot()
    {
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(_currentPath));
    }

    private FolderSearcher CreateSearcher(string root)
    {
        return new(root, NameMatcher.Create(SearchPattern ?? ""), _showHiddenFiles(), FileFilter);
    }

    private static FileItemViewModel CreateFoundItem(IFileSystemEntry entry, string root, HashSet<string> cutPaths, CancellationToken token)
    {
        FileItemViewModel item = FileItemViewModel.FromEntry(entry, token, true);
        item.SearchRoot = root;
        item.IsCut = cutPaths.Contains(entry.FullPath);
        return item;
    }

    private static HashSet<string> ReadCutPaths()
    {
        try
        {
            ClipboardService.ReadPaths(out ClipboardMode mode, out string[] paths);
            return mode == ClipboardMode.Cut ? paths.ToHashSet(StringComparer.Ordinal) : new();
        }
        catch
        {
            return new();
        }
    }
}
