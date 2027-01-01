using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FileExplorer.Core.Entries;
using FileExplorer.Core.Interfaces;
using FileExplorer.Core.Utilities;

namespace FileExplorer.Core.Services;

public sealed partial class FolderSearcher
{
    public const int MaxMatches = 5000;

    private const int WorkerCount = 4;
    private const int BufferSize = 256;
    private const int MaxBatchSize = 1000;
    private const int FirstBatchMs = 20;
    private const int BatchMs = 100;
    private const int IdleWaitMs = 50;
    private const int DirentTypeOffset = 18;
    private const int DirentNameOffset = 19;
    private const int ErrorNotFound = 2;
    private const int ErrorNotAFolder = 20;
    private const byte TypeUnknown = 0;
    private const byte TypeFolder = 4;
    private const byte TypeLink = 10;
    private static readonly HashSet<string> VirtualFolders = new(StringComparer.Ordinal) { "dev", "proc", "run", "sys" };

    private readonly string _root;
    private readonly NameMatcher _matcher;
    private readonly bool _showHidden;
    private readonly Func<string, bool>? _fileFilter;
    private readonly bool _isRemote;

    private readonly object _lock = new();
    private readonly Stack<string> _pending = new();
    private readonly BlockingCollection<IFileSystemEntry> _found = new(BufferSize);
    private HashSet<string> _skippedMounts = new();
    private int _activeWorkers;
    private int _waitingWorkers;
    private int _runningWorkers;
    private int _matchCount;
    private int _unreadableCount;
    private volatile bool _limitReached;

    public FolderSearcher(string root, NameMatcher matcher, bool showHidden, Func<string, bool>? fileFilter = null)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _matcher = matcher;
        _showHidden = showHidden;
        _fileFilter = fileFilter;
        _isRemote = PathManager.IsRemote(_root);
    }

    public bool LimitReached => _limitReached;
    public int UnreadableCount => Volatile.Read(ref _unreadableCount);

    // Can only be enumerated once. The folder itself comes first, its subfolders follow in no particular order.
    public IEnumerable<List<IFileSystemEntry>> Search(CancellationToken token)
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            Start(stop.Token);

            int batchMs = FirstBatchMs;
            while (_found.TryTake(out IFileSystemEntry? first, Timeout.Infinite, token))
            {
                List<IFileSystemEntry> batch = [first];
                Stopwatch elapsed = Stopwatch.StartNew();
                while (batch.Count < MaxBatchSize)
                {
                    int remaining = Math.Max(0, batchMs - (int) elapsed.ElapsedMilliseconds);
                    if (!_found.TryTake(out IFileSystemEntry? next, remaining, token))
                    {
                        break;
                    }

                    batch.Add(next);
                }

                batchMs = BatchMs;
                yield return batch;
            }
        }
        finally
        {
            stop.Cancel();
        }
    }

    private void Start(CancellationToken token)
    {
        _pending.Push(_root);
        int workers = WorkerCount;
        if (!_isRemote)
        {
            _skippedMounts = MountTable.GetMountsToSkip();
            workers = MountTable.IsOnHardDisk(_root) ? 1 : Math.Min(WorkerCount, Environment.ProcessorCount);
        }

        _runningWorkers = workers;
        for (int i = 0; i < workers; i++)
        {
            Thread worker = new(() => Work(token))
            {
                IsBackground = true,
                Name = $"FolderSearch{i}",
            };
            worker.Start();
        }
    }

    // Lists only the given folders again. Folders that can't be read right now end up in unreadable.
    public List<IFileSystemEntry> Rescan(IEnumerable<string> folders, HashSet<string> unreadable, CancellationToken token)
    {
        List<IFileSystemEntry> found = new();
        List<string> subfolders = new();
        foreach (string folder in folders)
        {
            subfolders.Clear();
            try
            {
                Scan(folder, subfolders, found.Add, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                unreadable.Add(folder);
            }
        }

        return found;
    }

    private void Work(CancellationToken token)
    {
        List<string> folders = new();
        Action<IFileSystemEntry> add = entry => Add(entry, token);
        try
        {
            while (TryTakeFolder(out string folder, token))
            {
                folders.Clear();
                try
                {
                    Scan(folder, folders, add, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Interlocked.Increment(ref _unreadableCount);
                }
                finally
                {
                    FinishFolder(folders);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (Interlocked.Decrement(ref _runningWorkers) == 0)
            {
                _found.CompleteAdding();
            }
        }
    }

    private bool TryTakeFolder(out string folder, CancellationToken token)
    {
        lock (_lock)
        {
            while (_pending.Count == 0 && _activeWorkers > 0 && !token.IsCancellationRequested && !_limitReached)
            {
                _waitingWorkers++;
                Monitor.Wait(_lock, IdleWaitMs);
                _waitingWorkers--;
            }

            if (_pending.Count == 0 || token.IsCancellationRequested || _limitReached)
            {
                folder = "";
                return false;
            }

            folder = _pending.Pop();
            _activeWorkers++;
            return true;
        }
    }

    private void FinishFolder(List<string> folders)
    {
        lock (_lock)
        {
            foreach (string folder in folders)
            {
                _pending.Push(folder);
            }

            _activeWorkers--;
            if (_waitingWorkers > 0)
            {
                Monitor.PulseAll(_lock);
            }
        }
    }

    private void Scan(string folder, List<string> folders, Action<IFileSystemEntry> add, CancellationToken token)
    {
        if (_isRemote)
        {
            ScanRemote(folder, folders, add, token);
        }
        else if (OperatingSystem.IsLinux())
        {
            ScanLinux(folder, folders, add, token);
        }
        else
        {
            ScanGeneric(folder, folders, add, token);
        }
    }

    private unsafe void ScanLinux(string folder, List<string> folders, Action<IFileSystemEntry> add, CancellationToken token)
    {
        IntPtr directory = OpenDir(folder);
        if (directory == IntPtr.Zero)
        {
            if (Marshal.GetLastPInvokeError() is ErrorNotFound or ErrorNotAFolder)
            {
                return;
            }

            throw new IOException($"Folder could not be read: {folder}");
        }

        try
        {
            Span<char> buffer = stackalloc char[1024];
            while (!_limitReached)
            {
                token.ThrowIfCancellationRequested();
                byte* entry = (byte*) ReadDir(directory);
                if (entry == null)
                {
                    if (Marshal.GetLastPInvokeError() != 0)
                    {
                        throw new IOException($"Folder could not be read: {folder}");
                    }

                    return;
                }

                ReadOnlySpan<byte> bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(entry + DirentNameOffset);
                if (bytes.Length == 0 || bytes.Length > buffer.Length || (bytes[0] == '.' && (!_showHidden || bytes.SequenceEqual("."u8) || bytes.SequenceEqual(".."u8))))
                {
                    continue;
                }

                ReadOnlySpan<char> name = buffer[..Encoding.UTF8.GetChars(bytes, buffer)];
                byte type = entry[DirentTypeOffset];
                bool isMatch = _matcher.IsMatch(name);
                if (!isMatch && type != TypeFolder && type != TypeUnknown)
                {
                    continue;
                }

                string path = Path.Join(folder, name);
                bool isLink = type == TypeLink || (type == TypeUnknown && new FileInfo(path).LinkTarget != null);
                bool isFolder = type == TypeFolder || ((type == TypeUnknown || type == TypeLink) && Directory.Exists(path));
                if (isFolder && !isLink && !_skippedMounts.Contains(path))
                {
                    folders.Add(path);
                }

                if (isMatch && IsAllowed(name, isFolder))
                {
                    add(FileSystemService.CreateEntry(path, name.ToString(), isFolder, isLink, false));
                }
            }
        }
        finally
        {
            CloseDir(directory);
        }
    }

    private void ScanGeneric(string folder, List<string> folders, Action<IFileSystemEntry> add, CancellationToken token)
    {
        EnumerationOptions options = new() { IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (FileSystemInfo info in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
        {
            token.ThrowIfCancellationRequested();
            if (_limitReached)
            {
                return;
            }

            bool isFolder = info is DirectoryInfo;
            bool isLink = (info.Attributes & FileAttributes.ReparsePoint) != 0;
            if (!_showHidden && ((info.Attributes & FileAttributes.Hidden) != 0 || info.Name.StartsWith('.')))
            {
                continue;
            }

            if (isFolder && !isLink)
            {
                folders.Add(info.FullName);
            }

            if (_matcher.IsMatch(info.Name) && IsAllowed(info.Name, isFolder))
            {
                add(FileSystemService.CreateEntry(info.FullName, info.Name, isFolder, isLink, false));
            }
        }
    }

    private void ScanRemote(string folder, List<string> folders, Action<IFileSystemEntry> add, CancellationToken token)
    {
        List<IFileSystemEntry> entries = FileSystemService.ListRemoteFolder(folder, token);
        bool isServerRoot = IsServerRoot(folder, entries);
        foreach (IFileSystemEntry entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (_limitReached)
            {
                return;
            }

            if (!_showHidden && entry.IsHidden)
            {
                continue;
            }

            bool isFolder = entry is FolderEntry;
            if (isFolder && !entry.IsSymlink && !(isServerRoot && VirtualFolders.Contains(entry.FullName)))
            {
                folders.Add(entry.FullPath);
            }

            if (_matcher.IsMatch(entry.FullName) && IsAllowed(entry.FullName, isFolder))
            {
                add(entry);
            }
        }
    }

    // An SSH share can start at the root of the server, with its virtual folders inside.
    private static bool IsServerRoot(string folder, List<IFileSystemEntry> entries)
    {
        return Path.GetFileName(Path.GetDirectoryName(folder)) == "gvfs"
               && entries.Any(entry => entry.FullName == "proc")
               && entries.Any(entry => entry.FullName == "sys");
    }

    private bool IsAllowed(ReadOnlySpan<char> name, bool isFolder)
    {
        return isFolder || _fileFilter == null || _fileFilter(name.ToString());
    }

    private void Add(IFileSystemEntry entry, CancellationToken token)
    {
        if (Interlocked.Increment(ref _matchCount) > MaxMatches)
        {
            _limitReached = true;
            return;
        }

        _found.Add(entry, token);
    }

    [LibraryImport("libc.so.6", EntryPoint = "opendir", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial IntPtr OpenDir(string path);

    [LibraryImport("libc.so.6", EntryPoint = "readdir", SetLastError = true)]
    private static partial IntPtr ReadDir(IntPtr directory);

    [LibraryImport("libc.so.6", EntryPoint = "closedir")]
    private static partial int CloseDir(IntPtr directory);
}
