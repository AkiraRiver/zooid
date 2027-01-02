using System;
using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.Zooid.Services.Usage;

/// <summary>Gives memory the process no longer uses back to the machine.</summary>
public static class FreeMemory
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TrimCall(nuint pad);

    /// <summary>
    /// Clears what nothing uses, for Jellyfin and every plugin. Every thread waits meanwhile, so it is only for a server that is idle.
    /// </summary>
    public static void GiveBack()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        TrimNative();
    }

    /// <summary>Asks the C library to return the pages its own callers, such as SQLite and the image code, have freed.</summary>
    /// <returns><c>true</c> when this system's C library can do so.</returns>
    public static bool TrimNative()
    {
        // Only glibc keeps freed pages this way, and only it has the call.
        if (!OperatingSystem.IsLinux() || !NativeLibrary.TryLoad("libc.so.6", out var library))
        {
            return false;
        }

        try
        {
            if (!NativeLibrary.TryGetExport(library, "malloc_trim", out var address))
            {
                return false;
            }

            Marshal.GetDelegateForFunctionPointer<TrimCall>(address)(0);
            return true;
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }
}
