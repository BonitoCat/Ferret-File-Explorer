using System.Runtime.InteropServices;

namespace FileExplorer.Core.Utilities;

public static partial class MemoryTrimmer
{
    // Images live outside the managed heap. The garbage collector doesn't see how large they are, so it wouldn't run for them.
    public static void Release()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();

        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            TrimHeap(0);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
        }
    }

    [LibraryImport("libc.so.6", EntryPoint = "malloc_trim")]
    private static partial int TrimHeap(nuint keepBytes);
}
