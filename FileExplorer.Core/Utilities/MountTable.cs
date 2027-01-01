using System.Text;

namespace FileExplorer.Core.Utilities;

public static class MountTable
{
    private const string MountInfoPath = "/proc/self/mountinfo";
    private static readonly HashSet<string> DiskFileSystems = new(StringComparer.Ordinal)
    {
        "ext2", "ext3", "ext4", "btrfs", "xfs", "f2fs", "zfs", "bcachefs", "jfs", "reiserfs", "ntfs", "ntfs3", "vfat", "exfat",
    };
    private static readonly HashSet<string> NetworkFileSystems = new(StringComparer.Ordinal)
    {
        "nfs", "nfs4", "cifs", "smb3", "davfs", "fuse.davfs", "fuse.sshfs", "fuse.rclone", "fuse.curlftpfs",
    };
    private static readonly HashSet<string> SystemFolders = new(StringComparer.Ordinal)
    {
        "/boot", "/boot/efi", "/efi", "/home", "/opt", "/root", "/srv", "/usr", "/usr/local", "/var", "/var/cache", "/var/lib", "/var/log", "/var/tmp",
    };

    private readonly record struct Mount(string Path, string FileSystem, string Device);

    // Everything except partitions that belong to the system, such as a separate /home.
    public static HashSet<string> GetMountsToSkip()
    {
        return Read().Where(ShouldSkip).Select(mount => mount.Path).ToHashSet(StringComparer.Ordinal);
    }

    public static bool IsOnNetwork(string path)
    {
        return PathManager.IsRemote(path) || (Find(path) is Mount mount && NetworkFileSystems.Contains(mount.FileSystem));
    }

    public static bool IsOnHardDisk(string path)
    {
        Mount? best = Find(path);
        if (best == null || !best.Value.Device.StartsWith("/dev/", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            string device = new FileInfo(best.Value.Device).ResolveLinkTarget(true)?.FullName ?? best.Value.Device;
            string? sysPath = new DirectoryInfo($"/sys/class/block/{Path.GetFileName(device)}").ResolveLinkTarget(true)?.FullName;
            foreach (string? folder in new[] { sysPath, Path.GetDirectoryName(sysPath) })
            {
                string rotational = Path.Combine(folder ?? "", "queue/rotational");
                if (folder != null && File.Exists(rotational))
                {
                    return File.ReadAllText(rotational).Trim() == "1";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return false;
    }

    private static bool ShouldSkip(Mount mount)
    {
        if (mount.Path == "/tmp")
        {
            return false;
        }

        return !DiskFileSystems.Contains(mount.FileSystem) || !SystemFolders.Contains(mount.Path);
    }

    private static Mount? Find(string path)
    {
        Mount? best = null;
        foreach (Mount mount in Read())
        {
            if (IsInside(path, mount.Path) && (best == null || mount.Path.Length >= best.Value.Path.Length))
            {
                best = mount;
            }
        }

        return best;
    }

    private static bool IsInside(string path, string mountPath)
    {
        return mountPath == "/" || path == mountPath || path.StartsWith(mountPath + "/", StringComparison.Ordinal);
    }

    private static List<Mount> Read()
    {
        List<Mount> mounts = new();
        if (!OperatingSystem.IsLinux())
        {
            return mounts;
        }

        try
        {
            foreach (string line in File.ReadLines(MountInfoPath))
            {
                string[] parts = line.Split(' ');
                int separator = Array.IndexOf(parts, "-");
                if (separator < 5 || parts.Length < separator + 3)
                {
                    continue;
                }

                mounts.Add(new(Unescape(parts[4]), parts[separator + 1], Unescape(parts[separator + 2])));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return mounts;
    }

    private static string Unescape(string value)
    {
        if (!value.Contains('\\'))
        {
            return value;
        }

        StringBuilder result = new();
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 3 < value.Length)
            {
                result.Append((char) Convert.ToInt32(value.Substring(i + 1, 3), 8));
                i += 3;
                continue;
            }

            result.Append(value[i]);
        }

        return result.ToString();
    }
}
