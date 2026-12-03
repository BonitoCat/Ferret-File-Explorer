using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input;
using Avalonia.Platform;

namespace FileExplorer.Gui.Services;

public static class GrabCursors
{
    private const string LibXcursor = "libXcursor.so.1";
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly string[] OpenHandNames = ["grab", "openhand", "hand1"];
    private static readonly string[] ClosedHandNames = ["grabbing", "closedhand", "dnd-move", "fleur"];

    private static Cursor? _openHand;
    private static Cursor? _closedHand;

    public static Cursor OpenHand => _openHand ??= LoadSystemCursor(OpenHandNames) ?? new(StandardCursorType.Hand);

    public static Cursor ClosedHand => _closedHand ??= LoadSystemCursor(ClosedHandNames) ?? new(StandardCursorType.SizeAll);

    [DllImport(LibXcursor)]
    private static extern IntPtr XcursorLibraryLoadCursor(IntPtr display, string name);

    private static Cursor? LoadSystemCursor(string[] names)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        object? locator = typeof(AvaloniaLocator).GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
        object? cursorFactory = locator?.GetType().GetMethod("GetService", [typeof(Type)])?.Invoke(locator, [typeof(ICursorFactory)]);
        Type? factoryType = cursorFactory?.GetType();
        Type? implType = factoryType?.Assembly.GetType("Avalonia.X11.CursorImpl");
        ConstructorInfo? implCtor = implType?.GetConstructor(AnyInstance, [typeof(IntPtr)]);
        ConstructorInfo? cursorCtor = typeof(Cursor).GetConstructor(AnyInstance, [typeof(ICursorImpl), typeof(string)]);
        if (factoryType?.GetField("_display", AnyInstance)?.GetValue(cursorFactory) is not IntPtr display || display == IntPtr.Zero || implCtor == null || cursorCtor == null)
        {
            return null;
        }

        try
        {
            foreach (string name in names)
            {
                IntPtr handle = XcursorLibraryLoadCursor(display, name);
                if (handle == IntPtr.Zero)
                {
                    continue;
                }

                return cursorCtor.Invoke([implCtor.Invoke([handle]), name]) as Cursor;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or TargetInvocationException)
        {
        }

        return null;
    }
}
