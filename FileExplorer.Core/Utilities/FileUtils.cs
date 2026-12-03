using System.Runtime.InteropServices;

namespace FileExplorer.Core.Utilities;

public static partial class FileUtils
{
    private const int XOk = 1;
    private static readonly string[] CompoundExtensions = [".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst"];

    [LibraryImport("libc.so.6", EntryPoint = "access", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LinuxAccess(string pathname, int mode);

    [LibraryImport("libSystem.dylib", EntryPoint = "access", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MacAccess(string pathname, int mode);

    [LibraryImport("libc.so.6", EntryPoint = "statvfs", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LinuxStatVfs(string path, out StatVfs buffer);

    [LibraryImport("libc.so.6", EntryPoint = "stat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LinuxStat(string path, [Out] byte[] buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct StatVfs
    {
        public ulong BlockSize;
        public ulong FragmentSize;
        public ulong Blocks;
        public ulong BlocksFree;
        public ulong BlocksAvailable;
        public ulong Files;
        public ulong FilesFree;
        public ulong FilesAvailable;
        public ulong FileSystemId;
        public ulong Flags;
        public ulong MaxNameLength;
        public ulong Spare0;
        public ulong Spare1;
        public ulong Spare2;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetBinaryTypeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetBinaryType(string applicationName, out uint binaryType);

    public static bool CanRead(string path, bool isDir)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (OperatingSystem.IsLinux())
        {
            int mode = isDir ? 5 : 4;
            return LinuxAccess(path, mode) == 0;
        }

        return true;
    }

    public static bool HasAccess(string path, bool read, bool write, bool execute)
    {
        if (string.IsNullOrWhiteSpace(path) || !OperatingSystem.IsLinux())
        {
            return false;
        }

        int mode = (read ? 4 : 0) | (write ? 2 : 0) | (execute ? 1 : 0);
        return LinuxAccess(path, mode) == 0;
    }

    public static bool IsFileExecutable(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxAccess(path, XOk) == 0;
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacAccess(path, XOk) == 0;
        }

        if (OperatingSystem.IsWindows())
        {
            if (GetBinaryType(path, out _))
            {
                return true;
            }

            string extension = Path.GetExtension(path);
            return extension.Equals(".bat", StringComparison.OrdinalIgnoreCase)
                   || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                   || extension.Equals(".ps1", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static long? GetAvailableFreeSpace(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (OperatingSystem.IsLinux() && Environment.Is64BitProcess)
        {
            if (LinuxStatVfs(path, out StatVfs stat) != 0 || stat.Blocks == 0)
            {
                return null;
            }

            return (long) (stat.BlocksAvailable * stat.FragmentSize);
        }

        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            return root == null ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    public static double? GetUsedFraction(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (OperatingSystem.IsLinux() && Environment.Is64BitProcess)
        {
            if (LinuxStatVfs(path, out StatVfs stat) != 0 || stat.Blocks == 0)
            {
                return null;
            }

            return Math.Clamp(1.0 - (double) stat.BlocksAvailable / stat.Blocks, 0.0, 1.0);
        }

        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (root == null)
            {
                return null;
            }

            DriveInfo drive = new(root);
            if (!drive.IsReady || drive.TotalSize <= 0)
            {
                return null;
            }

            return Math.Clamp(1.0 - (double) drive.AvailableFreeSpace / drive.TotalSize, 0.0, 1.0);
        }
        catch
        {
            return null;
        }
    }

    public static bool AreOnSameFileSystem(string path, string otherPath)
    {
        if (!OperatingSystem.IsLinux())
        {
            return string.Equals(Path.GetPathRoot(Path.GetFullPath(path)), Path.GetPathRoot(Path.GetFullPath(otherPath)), StringComparison.OrdinalIgnoreCase);
        }

        ulong? device = GetDeviceId(path);
        return device != null && device == GetDeviceId(otherPath);
    }

    private static ulong? GetDeviceId(string path)
    {
        byte[] buffer = new byte[256];
        try
        {
            return LinuxStat(path, buffer) == 0 ? BitConverter.ToUInt64(buffer, 0) : null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    public static bool IsLaunchableProgram(string path)
    {
        if (!IsFileExecutable(path))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            using FileStream stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[4];
            int read = stream.Read(header);
            if (read >= 2 && header[0] == '#' && header[1] == '!')
            {
                return true;
            }

            if (read < 4)
            {
                return false;
            }

            uint magic = BitConverter.ToUInt32(header);
            return magic is 0x464C457F or 0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE or 0xBEBAFECA;
        }
        catch
        {
            return false;
        }
    }

    public static int GetNameLength(string fileName)
    {
        string? compound = CompoundExtensions.FirstOrDefault(e => fileName.EndsWith(e, StringComparison.OrdinalIgnoreCase) && fileName.Length > e.Length);
        if (compound != null)
        {
            return fileName.Length - compound.Length;
        }

        int dot = fileName.LastIndexOf('.');
        return dot > 0 ? dot : fileName.Length;
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024.0:F1} KB";
        }

        if (bytes < 1024 * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        }

        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
        {
            return "-- KB/s";
        }

        return $"{FormatSize((long) bytesPerSecond)}/s";
    }

    public static string FormatEta(TimeSpan? eta)
    {
        if (!eta.HasValue || eta.Value.TotalSeconds <= 0)
        {
            return "almost done";
        }

        int seconds = (int) Math.Ceiling(eta.Value.TotalSeconds);
        if (seconds < 5)
        {
            return "a few seconds remaining";
        }

        if (seconds < 60)
        {
            return $"about {seconds} seconds remaining";
        }

        int minutes = seconds / 60;
        int remSec = seconds % 60;
        if (minutes < 60)
        {
            return remSec == 0 ? $"about {minutes} minutes remaining" : $"about {minutes}m {remSec}s remaining";
        }

        int hours = minutes / 60;
        int remMin = minutes % 60;
        return $"about {hours}h {remMin}m remaining";
    }
}