using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FileExplorer.Core.Utilities;

namespace FileExplorer.Gui.Services;

public static class GuiSettings
{
    private static readonly string SettingsFile = Path.Combine(AppPaths.DataDir, "gui_settings");
    private static readonly object SaveLock = new();

    public static bool WindowMaximized
    {
        get => GetBool("window_maximized", false);
        set => SetBool("window_maximized", value);
    }

    public static int GridNameLines
    {
        get => GetInt("grid_name_lines", 3);
        set => SetString("grid_name_lines", value.ToString());
    }

    public static string? SortColumn
    {
        get => GetString("sort_column");
        set => SetString("sort_column", value);
    }

    public static bool SortDescending
    {
        get => GetBool("sort_descending", false);
        set => SetBool("sort_descending", value);
    }

    public static bool GridView
    {
        get => GetBool("grid_view", true);
        set => SetBool("grid_view", value);
    }

    public static bool ShowHiddenFiles
    {
        get => GetBool("show_hidden_files", true);
        set => SetBool("show_hidden_files", value);
    }

    public static bool OperationsExpanded
    {
        get => GetBool("operations_expanded", false);
        set => SetBool("operations_expanded", value);
    }

    public static string? ColumnWidths
    {
        get => GetString("column_widths");
        set => SetString("column_widths", value);
    }

    public static string? ListColumns
    {
        get => GetString("list_columns");
        set => SetString("list_columns", value);
    }

    public static string? PrimaryColor
    {
        get => GetString("primary_color");
        set => SetString("primary_color", value);
    }

    public static string? AccentColor
    {
        get => GetString("accent_color");
        set => SetString("accent_color", value);
    }

    public static string? SelectionColor
    {
        get => GetString("selection_color");
        set => SetString("selection_color", value);
    }

    private static string? GetString(string key)
    {
        lock (SaveLock)
        {
            return Load().TryGetValue(key, out string? value) && !string.IsNullOrEmpty(value) ? value : null;
        }
    }

    private static void SetString(string key, string? value)
    {
        lock (SaveLock)
        {
            Dictionary<string, string> values = Load();
            if (value == null)
            {
                values.Remove(key);
            }
            else
            {
                values[key] = value;
            }

            Save(values);
        }
    }

    private static int GetInt(string key, int fallback)
    {
        lock (SaveLock)
        {
            return Load().TryGetValue(key, out string? value) && int.TryParse(value, out int number) ? number : fallback;
        }
    }

    private static bool GetBool(string key, bool fallback)
    {
        lock (SaveLock)
        {
            return Load().TryGetValue(key, out string? value) ? value == "true" : fallback;
        }
    }

    private static void SetBool(string key, bool value)
    {
        lock (SaveLock)
        {
            Dictionary<string, string> values = Load();
            values[key] = value ? "true" : "false";
            Save(values);
        }
    }

    private static void Save(Dictionary<string, string> values)
    {
        try
        {
            AppPaths.EnsureDir(AppPaths.DataDir);
            File.WriteAllLines(SettingsFile, values.Select(pair => $"{pair.Key}={pair.Value}"));
        }
        catch
        {
        }
    }

    private static Dictionary<string, string> Load()
    {
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(SettingsFile))
            {
                return values;
            }

            foreach (string line in File.ReadAllLines(SettingsFile))
            {
                int separator = line.IndexOf('=');
                if (separator > 0)
                {
                    values[line[..separator].Trim()] = line[(separator + 1)..].Trim();
                }
            }
        }
        catch
        {
        }

        return values;
    }
}
