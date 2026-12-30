using System;
using System.Runtime.InteropServices;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// The DPI awareness a window was made with. Windows runs a hook's callback in the awareness the thread had when the hook
/// was set, so the endpoint, which sets its hook before the app sets its DPI mode, would make its own windows (and run the
/// calls that come through them) in another awareness than the app's: a window made during a call could then not be put
/// in the app's.
/// </summary>
internal static class DpiContext
{
    private static bool _missing;

    /// <summary>Runs the work with the calling thread in the awareness of a window; as it is when the system has none to give.</summary>
    public static void RunLike(IntPtr window, Action work)
    {
        IntPtr before = IntPtr.Zero;
        if (!_missing)
        {
            try
            {
                IntPtr context = GetWindowDpiAwarenessContext(window);
                if (context != IntPtr.Zero)
                    before = SetThreadDpiAwarenessContext(context);
            }
            catch (EntryPointNotFoundException)
            {
                // Before Windows 10 1607, which has one awareness for the whole process.
                _missing = true;
            }
        }
        try
        {
            work();
        }
        finally
        {
            if (before != IntPtr.Zero)
                SetThreadDpiAwarenessContext(before);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
}
