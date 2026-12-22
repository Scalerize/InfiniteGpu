using System.Runtime.InteropServices;

namespace InfiniteGPU.Updater;

/// <summary>The desktop window has been destroyed by the time Attachment Manager is invoked.</summary>
internal static partial class InstallerWindow
{
    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint data);

    [LibraryImport("user32.dll")]
    private static partial int DestroyWindow(nint window);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    private static partial nint GetModuleHandle(nint name);

    private static nint CreateOwner()
    {
        nint owner = CreateWindowEx(0, "STATIC", "InfiniteGPU update", 0, int.MinValue, int.MinValue, 0, 0, 0, 0, GetModuleHandle(0), 0);
        if (owner == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        return owner;
    }

    // A window on this STA thread gives any Windows permission prompt a live owner.
    // STATIC is a built-in window class. The owner itself is never shown or activated.
    internal static int Invoke(Func<nint, int> execute)
    {
        var owner = CreateOwner();
        try { return execute(owner); }
        finally { DestroyWindow(owner); }
    }
}
