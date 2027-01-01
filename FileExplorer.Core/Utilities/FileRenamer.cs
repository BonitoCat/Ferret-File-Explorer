using System.Runtime.InteropServices;

namespace FileExplorer.Core.Utilities;

public static partial class FileRenamer
{
    private const int CrossDeviceError = 18;

    [LibraryImport("libc", EntryPoint = "rename", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Rename(string source, string destination);

    // File.Move silently copies between disks, which can neither be paused nor cancelled and reports no progress.
    public static bool TryMoveWithinDisk(string source, string destination)
    {
        if (!OperatingSystem.IsLinux())
        {
            File.Move(source, destination);
            return true;
        }

        if (File.Exists(destination) || Directory.Exists(destination))
        {
            return false;
        }

        if (Rename(source, destination) == 0)
        {
            return true;
        }

        if (Marshal.GetLastPInvokeError() == CrossDeviceError)
        {
            return false;
        }

        File.Move(source, destination);
        return true;
    }

    public static void CopyAttributes(string source, string destination)
    {
        try
        {
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
