using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using FileExplorer.Core.Entries;
using FileExplorer.Core.Interfaces;
using FileExplorer.Core.Utilities;
using FileExplorer.Gui.Controls;
using FileExplorer.Gui.Services;

namespace FileExplorer.Gui.ViewModels;

public class FileItemViewModel : ViewModelBase, INamedItem
{
    private bool _isCut;
    private Bitmap? _thumbnail;
    private IImage? _icon;
    private FileItemDecoration? _decoration;
    private FileMetadata? _metadata;
    private static readonly IBrush DefaultBadgeBrush = new SolidColorBrush(Color.Parse("#607D8B"));
    private static readonly IBrush GridNameBrush = Brushes.White;

    private bool? _isArchive;
    private CancellationToken? _pendingThumbnail;

    public required IFileSystemEntry Entry { get; init; }
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required bool IsDirectory { get; init; }
    public bool IsSymlink { get; init; }
    public bool IsBrokenLink { get; init; }
    public required string SizeString { get; init; }
    public required string TypeString { get; init; }
    public required string ModifiedString { get; init; }
    public long FileSize { get; init; }
    public DateTime ModifiedTime { get; init; }
    public required bool IsHidden { get; init; }
    public required bool IsAccessDenied { get; init; }
    public FileType FileType { get; init; }
    public bool IsArchive => _isArchive ??= !IsDirectory && (FileType == FileType.Archive || MainWindowViewModel.IsArchiveFile(FullPath));
    public string? MimeType { get; init; }
    public IImage? Icon
    {
        get
        {
            RequestPendingThumbnail();
            IImage? icon = _decoration?.Icon ?? _icon ?? Thumbnail ?? IconService.GetForEntry(IsDirectory, FileType, FullPath);
            return DisplayOpacity < 1 ? IconService.GetRasterized(icon) : icon;
        }
        init => _icon = value;
    }
    public static bool LoadsMetadata { get; set; }

    public string CreatedString => FormatTime(Metadata?.Created);
    public string AccessedString => FormatTime(Metadata?.Accessed);
    public string PermissionsString => Metadata?.Permissions ?? "";
    public string OwnerString => Metadata?.Owner ?? "";
    public string GroupString => Metadata?.Group ?? "";
    public string MimeTypeString => IsDirectory ? "inode/directory" : MimeType ?? "";

    // While searching subfolders the location is relative, and empty for matches in the searched folder itself.
    public string LocationString => SearchRoot == null ? FolderPath : IsInSubfolder ? Path.GetRelativePath(SearchRoot, FolderPath) : "";

    public string? SearchRoot { get; set; }
    public bool IsInSubfolder => SearchRoot != null && FolderPath != SearchRoot;
    private string FolderPath => Path.GetDirectoryName(FullPath) ?? "";

    private FileMetadata? Metadata => LoadsMetadata && !IsBrokenLink ? _metadata ??= FileMetadata.Read(FullPath) : null;

    public void RefreshMetadata()
    {
        OnPropertyChanged(nameof(CreatedString));
        OnPropertyChanged(nameof(AccessedString));
        OnPropertyChanged(nameof(PermissionsString));
        OnPropertyChanged(nameof(OwnerString));
        OnPropertyChanged(nameof(GroupString));
    }

    private static string FormatTime(DateTime? time)
    {
        return time?.ToString("yyyy-MM-dd HH:mm") ?? "";
    }

    public string IconSvg { get; init; } = "";
    public string IconColor { get; init; } = "";

    public double DisplayOpacity => IsCut || IsBrokenLink ? 0.5 : 1.0;
    public bool HasThumbnail => Thumbnail != null && _decoration?.Icon == null;

    public FileItemDecoration? Decoration
    {
        get => _decoration;
        set
        {
            if (!SetProperty(ref _decoration, value))
            {
                return;
            }

            OnPropertyChanged(nameof(Icon));
            OnPropertyChanged(nameof(HasThumbnail));
            OnPropertyChanged(nameof(NameForeground));
            OnPropertyChanged(nameof(GridNameForeground));
            OnPropertyChanged(nameof(HasNameForeground));
            OnPropertyChanged(nameof(DecorationBackground));
            OnPropertyChanged(nameof(IconBackground));
            OnPropertyChanged(nameof(NameBackground));
            OnPropertyChanged(nameof(Tooltip));
            OnPropertyChanged(nameof(HasBadge));
            OnPropertyChanged(nameof(HasBadgeDot));
            OnPropertyChanged(nameof(BadgeIcon));
            OnPropertyChanged(nameof(BadgeText));
            OnPropertyChanged(nameof(HasBadgeText));
            OnPropertyChanged(nameof(BadgeBrush));
            OnPropertyChanged(nameof(BadgeHorizontalAlignment));
            OnPropertyChanged(nameof(BadgeVerticalAlignment));
        }
    }

    public IBrush? NameForeground => _decoration?.Foreground;
    public IBrush GridNameForeground => _decoration?.Foreground ?? GridNameBrush;
    public bool HasNameForeground => _decoration?.Foreground != null;
    public IBrush? DecorationBackground => _decoration?.Background;
    public IBrush? IconBackground => _decoration?.IconBackground;
    public IBrush? NameBackground => _decoration?.NameBackground;
    public string? Tooltip
    {
        get
        {
            string? tooltip = _decoration?.Tooltip;
            if (SearchRoot == null)
            {
                return tooltip;
            }

            return tooltip == null ? FolderPath : $"{FolderPath}\n{tooltip}";
        }
    }

    public bool HasBadge => _decoration?.HasBadge == true;
    public bool HasBadgeDot => _decoration?.BadgeIcon != null || _decoration?.BadgeBackground != null;
    public IImage? BadgeIcon => _decoration?.BadgeIcon;
    public string? BadgeText => _decoration?.BadgeText;
    public bool HasBadgeText => _decoration?.BadgeText != null;
    public IBrush BadgeBrush => _decoration?.BadgeBackground ?? (HasBadgeText ? DefaultBadgeBrush : Brushes.Transparent);
    public HorizontalAlignment BadgeHorizontalAlignment => _decoration?.BadgeHorizontalAlignment ?? HorizontalAlignment.Right;
    public VerticalAlignment BadgeVerticalAlignment => _decoration?.BadgeVerticalAlignment ?? VerticalAlignment.Top;

    public bool IsCut
    {
        get => _isCut;
        set
        {
            if (SetProperty(ref _isCut, value))
            {
                OnPropertyChanged(nameof(DisplayOpacity));
                OnPropertyChanged(nameof(Icon));
            }
        }
    }

    public Bitmap? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (SetProperty(ref _thumbnail, value))
            {
                OnPropertyChanged(nameof(HasThumbnail));
                OnPropertyChanged(nameof(Icon));
            }
        }
    }

    private bool _isDropTarget;

    public bool IsDropTarget
    {
        get => _isDropTarget;
        set => SetProperty(ref _isDropTarget, value);
    }

    public void RefreshIcon()
    {
        OnPropertyChanged(nameof(Icon));
    }

    public static FileItemViewModel FromEntry(IFileSystemEntry entry)
    {
        return FromEntry(entry, CancellationToken.None);
    }

    public static FileItemViewModel FromEntry(IFileSystemEntry entry, CancellationToken token, bool delayThumbnail = false)
    {
        bool isDir = entry is FolderEntry;
        bool isBrokenLink = entry is FolderEntry { IsBrokenLink: true } or FileEntry { IsBrokenLink: true };
        bool isAccessDenied = !isBrokenLink && CheckRequiresElevatedAccess(entry, isDir) && !Environment.IsPrivilegedProcess && Environment.UserName != "root";

        string sizeStr = "";
        long fileSize = 0;
        string typeStr = LocalizationService.Get(isDir ? "FolderType" : "FileType");
        FileType fileType = FileType.Unknown;

        if (entry is FileEntry file)
        {
            sizeStr = isBrokenLink ? "" : FormatFileSize(file.FileSize);
            fileSize = file.FileSize;
            typeStr = LocalizationService.Get($"FileType{file.FileType}");
            fileType = file.FileType;
        }

        string modifiedStr = "";
        DateTime modifiedTime = default;
        try
        {
            DateTime lastWrite = entry.LastWriteTime != default
                ? entry.LastWriteTime
                : (isDir && !isBrokenLink ? Directory.GetLastWriteTime(entry.FullPath) : File.GetLastWriteTime(entry.FullPath));
            modifiedStr = lastWrite.ToString("yyyy-MM-dd HH:mm");
            modifiedTime = lastWrite;
        }
        catch
        {
            modifiedStr = LocalizationService.Get("Unknown");
        }

        FileItemViewModel item = new()
        {
            Entry = entry,
            Name = entry.FullName,
            FullPath = entry.FullPath,
            IsDirectory = isDir,
            IsSymlink = entry.IsSymlink,
            IsBrokenLink = isBrokenLink,
            FileType = fileType,
            SizeString = sizeStr,
            TypeString = typeStr,
            ModifiedString = modifiedStr,
            FileSize = fileSize,
            ModifiedTime = modifiedTime,
            IsHidden = entry.IsHidden,
            IsAccessDenied = isAccessDenied,
            MimeType = isDir ? null : FileTypeIconService.GetMimeType(entry.FullPath),
        };

        if (!isDir && !isBrokenLink && entry is FileEntry && (fileType == FileType.Image || ThumbnailService.CanThumbnail(item.MimeType)))
        {
            if (delayThumbnail)
            {
                item._pendingThumbnail = token;
            }
            else
            {
                ThumbnailService.Request(item, entry.LastWriteTime, token);
            }
        }

        return item;
    }

    // Thumbnails of thousands of matches would fill the memory, so they are only loaded for items on screen.
    private void RequestPendingThumbnail()
    {
        if (_pendingThumbnail is not CancellationToken token)
        {
            return;
        }

        _pendingThumbnail = null;
        Dispatcher.UIThread.Post(() => ThumbnailService.Request(this, Entry.LastWriteTime, token), DispatcherPriority.Background);
    }

    private static string FormatFileSize(long bytes)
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

    private static bool CheckRequiresElevatedAccess(IFileSystemEntry entry, bool isDir)
    {
        string path = entry.FullPath;
        if (path.StartsWith("/run/user/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (OperatingSystem.IsLinux())
        {
            if (entry.UnixMode.HasValue && (entry.UnixMode.Value & UnixFileMode.OtherRead) != 0)
            {
                return false;
            }

            return !FileUtils.CanRead(path, isDir);
        }

        try
        {
            if (!isDir && File.Exists(path))
            {
                using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return false;
            }

            if (isDir && Directory.Exists(path))
            {
                using IEnumerator<string> e = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
                e.MoveNext();
            }

            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }
}
