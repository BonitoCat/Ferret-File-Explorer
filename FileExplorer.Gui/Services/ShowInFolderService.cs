using System;
using System.Diagnostics;
using System.IO;

namespace FileExplorer.Gui.Services;

/// <summary>
/// Decides whether Ferret answers "Show in folder" requests (org.freedesktop.FileManager1) from other apps.
/// Several file managers can install a service for that name, only a service in the user's own directory reliably wins.
/// </summary>
public static class ShowInFolderService
{
    // Outside of the D-Bus search path, otherwise Ferret could be picked even when this is turned off.
    private const string SystemServicePath = "/usr/share/ferret/ferret.FileManager1.service";
    private const string UserServiceName = "org.freedesktop.FileManager1.service";
    private const string BackupSuffix = ".ferret-backup";

    public static bool IsInstalled => File.Exists(SystemServicePath);

    public static bool IsEnabled => new FileInfo(UserServicePath).LinkTarget == SystemServicePath;

    private static string UserServicePath
    {
        get
        {
            string? dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrEmpty(dataHome))
            {
                dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            }

            return Path.Combine(dataHome, "dbus-1", "services", UserServiceName);
        }
    }

    public static void SetEnabled(bool enabled)
    {
        if (enabled == IsEnabled)
        {
            return;
        }

        string path = UserServicePath;
        string backup = path + BackupSuffix;
        if (enabled)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) || new FileInfo(path).LinkTarget != null)
            {
                File.Move(path, backup, true);
            }

            // A link instead of a copy, so D-Bus falls back to other file managers once Ferret is uninstalled.
            File.CreateSymbolicLink(path, SystemServicePath);
        }
        else
        {
            File.Delete(path);
            if (File.Exists(backup))
            {
                File.Move(backup, path);
            }
        }

        ReloadBus();
    }

    private static void ReloadBus()
    {
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = "gdbus",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string argument in new[]
                     {
                         "call", "--session",
                         "--dest", "org.freedesktop.DBus",
                         "--object-path", "/org/freedesktop/DBus",
                         "--method", "org.freedesktop.DBus.ReloadConfig",
                     })
            {
                psi.ArgumentList.Add(argument);
            }

            Process.Start(psi)?.Dispose();
        }
        catch
        {
        }
    }
}
