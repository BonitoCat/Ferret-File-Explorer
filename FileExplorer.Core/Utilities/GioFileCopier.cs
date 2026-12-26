using System.Runtime.InteropServices;
using FileExplorer.Core.Models;

namespace FileExplorer.Core.Utilities;

public sealed class GioCopyException : IOException
{
    public bool IsPermissionDenied { get; }

    public GioCopyException(string message, bool isPermissionDenied = false) : base(message)
    {
        IsPermissionDenied = isPermissionDenied;
    }
}

public static class GioFileCopier
{
    private const string Library = "libgio-2.0.so.0";
    private const int CopyOverwrite = 1;
    private const int ErrorCodeOffset = 4;
    private const int ErrorMessageOffset = 8;
    private const int IoErrorPermissionDenied = 14;
    private const int IoErrorCancelled = 19;
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(1);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ProgressCallback(long currentBytes, long totalBytes, IntPtr userData);

    [DllImport(Library)]
    private static extern IntPtr g_file_new_for_path([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library)]
    private static extern bool g_file_copy(IntPtr source, IntPtr destination, int flags, IntPtr cancellable, ProgressCallback? progress, IntPtr userData, out IntPtr error);

    [DllImport(Library)]
    private static extern bool g_file_delete(IntPtr file, IntPtr cancellable, out IntPtr error);

    [DllImport(Library)]
    private static extern IntPtr g_cancellable_new();

    [DllImport(Library)]
    private static extern void g_cancellable_cancel(IntPtr cancellable);

    [DllImport(Library)]
    private static extern void g_object_unref(IntPtr instance);

    [DllImport(Library)]
    private static extern void g_error_free(IntPtr error);

    public static bool IsGvfsPath(string path)
    {
        return path.StartsWith("/run/user/", StringComparison.Ordinal) && path.Contains("/gvfs/", StringComparison.Ordinal);
    }

    public static bool ShouldUse(string sourcePath, string destinationPath)
    {
        return OperatingSystem.IsLinux() && (IsGvfsPath(sourcePath) || IsGvfsPath(destinationPath)) && GioFileLister.IsAvailable;
    }

    public static void Copy(string sourcePath, string destinationPath, Action<long>? progress, CancellationToken token, TransferPause? pause = null)
    {
        if (pause == null)
        {
            CopyOnce(sourcePath, destinationPath, progress, token);
            return;
        }

        if (CanHoldCopy(sourcePath) && CanHoldCopy(destinationPath))
        {
            CopyOnce(sourcePath, destinationPath, copied =>
            {
                progress?.Invoke(copied);
                try
                {
                    pause.Wait(token);
                }
                catch (OperationCanceledException)
                {
                }
            }, token);
            return;
        }

        bool canInterrupt = !IsWebDavPath(destinationPath);
        pause.CurrentFileEffect = canInterrupt ? PauseEffect.RestartFile : PauseEffect.FinishFile;
        try
        {
            if (canInterrupt)
            {
                CopyWithRestarts(sourcePath, destinationPath, progress, token, pause);
                return;
            }

            CopyOnce(sourcePath, destinationPath, progress, token);
        }
        finally
        {
            pause.CurrentFileEffect = PauseEffect.Hold;
        }
    }

    // gvfs does not pass cancellation on to WebDAV uploads, an interrupted one would continue in the background.
    private static bool IsWebDavPath(string path)
    {
        return IsGvfsPath(path) && path.Contains("/gvfs/dav", StringComparison.Ordinal);
    }

    // Everything but SMB is copied inside the gvfs daemon or over a connection that times out when idle,
    // so holding back the progress callback would not pause it.
    private static bool CanHoldCopy(string path)
    {
        return !IsGvfsPath(path) || path.Contains("/gvfs/smb-share:", StringComparison.Ordinal);
    }

    private static void CopyWithRestarts(string sourcePath, string destinationPath, Action<long>? progress, CancellationToken token, TransferPause pause)
    {
        bool restarted = false;
        while (true)
        {
            pause.Wait(token);
            using CancellationTokenSource interrupt = CancellationTokenSource.CreateLinkedTokenSource(token, pause.PauseRequested);
            try
            {
                CopyOnce(sourcePath, destinationPath, progress, interrupt.Token);
                break;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                restarted = true;
                progress?.Invoke(0);
                // The daemon may still be deleting the partial file.
                token.WaitHandle.WaitOne(RestartDelay);
            }
        }

        if (restarted && !HasSameSize(sourcePath, destinationPath))
        {
            throw new GioCopyException($"\"{Path.GetFileName(destinationPath)}\" was not copied completely.");
        }
    }

    private static bool HasSameSize(string sourcePath, string destinationPath)
    {
        FileInfo source = new(sourcePath);
        FileInfo destination = new(destinationPath);
        return destination.Exists && source.Length == destination.Length;
    }

    private static void CopyOnce(string sourcePath, string destinationPath, Action<long>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        IntPtr source = g_file_new_for_path(sourcePath);
        IntPtr destination = g_file_new_for_path(destinationPath);
        IntPtr cancellable = g_cancellable_new();
        ProgressCallback? callback = progress == null ? null : (current, _, _) => progress(current);

        try
        {
            using CancellationTokenRegistration registration = token.Register(() => g_cancellable_cancel(cancellable));
            if (g_file_copy(source, destination, CopyOverwrite, cancellable, callback, IntPtr.Zero, out IntPtr error))
            {
                return;
            }

            (int code, string message) = ReadError(error);
            if (code == IoErrorCancelled || token.IsCancellationRequested)
            {
                g_file_delete(destination, IntPtr.Zero, out IntPtr deleteError);
                ReadError(deleteError);
                throw new OperationCanceledException(token);
            }

            throw new GioCopyException(message, code == IoErrorPermissionDenied);
        }
        finally
        {
            GC.KeepAlive(callback);
            g_object_unref(cancellable);
            g_object_unref(destination);
            g_object_unref(source);
        }
    }

    private static (int Code, string Message) ReadError(IntPtr error)
    {
        if (error == IntPtr.Zero)
        {
            return (0, "");
        }

        int code = Marshal.ReadInt32(error, ErrorCodeOffset);
        string message = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, ErrorMessageOffset)) ?? "";
        g_error_free(error);
        return (code, message);
    }
}
