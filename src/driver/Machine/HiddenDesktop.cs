using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Unison.Machine;

/// <summary>Owns one desktop for a computer's headless launches. Created on first use, never switched to.</summary>
internal sealed class HiddenDesktop : IDisposable
{
    private readonly object _gate = new();
    private readonly string _name = "UnisonAutomation-" + Guid.NewGuid().ToString("N");
    private DesktopHandle? _handle;
    private bool _disposed;

    internal SafeHandle Handle => _handle ?? throw new InvalidOperationException("No headless app has launched.");

    internal Process Launch(Func<string, Process> start)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new PlatformNotSupportedException("Headless app launches require Windows.");
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(HiddenDesktop));
            if (_handle is null)
            {
                const uint createWindow = 0x0002;
                const uint readObjects = 0x0001;
                DesktopHandle handle = CreateDesktopW(_name, IntPtr.Zero, IntPtr.Zero, 0, createWindow | readObjects, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new Win32Exception(error, "Could not create the headless Windows desktop.");
                }
                _handle = handle;
            }
            return start(_name);
        }
    }

    /// <summary>Release the desktop once launches have finished. Windows keeps it while apps use it.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _handle?.Dispose();
        }
    }

    private sealed class DesktopHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public DesktopHandle() : base(true) { }

        protected override bool ReleaseHandle() => CloseDesktop(handle);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern DesktopHandle CreateDesktopW(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr attributes);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);
}
