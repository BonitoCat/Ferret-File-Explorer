using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FileExplorer.Core.Services;
using FileExplorer.Core.Utilities;

namespace FileExplorer.Gui.Services;

public sealed record StartupLocation(string? Folder, IReadOnlyList<string> SelectPaths, bool ShowProperties)
{
    private const string SelectFlag = "--select";
    private const string PropertiesFlag = "--properties";

    private static readonly StartupLocation Default = new(null, [], false);

    public static StartupLocation Parse(string[]? args)
    {
        if (args == null || args.Length == 0)
        {
            return Default;
        }

        bool showProperties = args.Contains(PropertiesFlag);
        if (!showProperties && !args.Contains(SelectFlag))
        {
            return Open(args[0]);
        }

        List<StartupLocation> targets = args
            .Where(a => a is not (SelectFlag or PropertiesFlag))
            .Select(Reveal)
            .Where(t => t.Folder != null)
            .ToList();
        if (targets.Count == 0)
        {
            return Default;
        }

        // A window shows one folder, so only the items next to the first one can be selected.
        string? folder = targets[0].Folder;
        return new(folder, targets.Where(t => t.Folder == folder).SelectMany(t => t.SelectPaths).ToList(), showProperties);
    }

    private static StartupLocation Open(string arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            return Default;
        }

        string location = LocationResolver.Resolve(arg);
        if (location.Contains("://", StringComparison.Ordinal))
        {
            return new(location, [], false);
        }

        try
        {
            string resolved = Path.GetFullPath(location);
            if (Directory.Exists(resolved))
            {
                return new(KdeConnectService.IsMountRoot(resolved) ? KdeConnectService.GetBrowsePath(resolved) : resolved, [], false);
            }

            if (File.Exists(resolved))
            {
                return Reveal(resolved);
            }
        }
        catch
        {
        }

        return Default;
    }

    private static StartupLocation Reveal(string arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            return Default;
        }

        string location = LocationResolver.Resolve(arg);
        int scheme = location.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            string trimmed = location.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            return new(slash > scheme + 2 ? trimmed[..slash] : location, [], false);
        }

        try
        {
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
            string? folder = Path.GetDirectoryName(path);
            if (folder == null)
            {
                return new(path, [], false);
            }

            return Directory.Exists(folder) ? new(folder, [path], false) : Default;
        }
        catch
        {
            return Default;
        }
    }
}
