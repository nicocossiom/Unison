using System;
using System.Collections.Specialized;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Unison.Protocol;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// Drag and drop without the mouse: the drop target's events raised in the app itself, as Windows' drag and drop
/// (OLE) raises them for a drop from another program, and drags the app starts itself (<c>DoDragDrop</c>) taken over
/// while posted mouse input is handled, so that they drop where that input ends rather than where the person's cursor is.
/// </summary>
internal static class Dropping
{
    /// <summary>The keyboard and button state of a drag with the left button held (<c>MK_LBUTTON</c>).</summary>
    public const int LeftButton = 1;

    private const DragDropEffects Every = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link;

    /// <summary>The data of a drop from another program: files as Explorer drags them, text, the app's own formats.</summary>
    public static DataObject DataOf(DropData drop)
    {
        DataObject data = new();
        if (drop.Files is { Count: > 0 } files)
        {
            StringCollection list = [];
            foreach (string file in files)
                list.Add(file);
            data.SetFileDropList(list);
        }
        if (drop.Text is { } text)
            data.SetText(text);
        if (drop.Formats is { } formats)
        {
            foreach (System.Collections.Generic.KeyValuePair<string, string> format in formats)
                data.SetData(format.Key, format.Value);
        }
        return data;
    }

    /// <summary>
    /// The control a drop at a point of a control (in its pixels) goes to: the control under the point, or the nearest
    /// around it that takes drops and is enabled, as Windows finds the window registered for drops. None when no control
    /// there takes drops.
    /// </summary>
    public static (Control Target, Point Screen)? TargetAt(Control control, Point at)
    {
        (Control under, Point local) = Input.Under(control, at);
        Point screen = under.PointToScreen(local);
        for (Control? each = under; each is not null; each = each.Parent)
        {
            if (each.AllowDrop && each.Enabled)
                return (each, screen);
        }
        return null;
    }

    /// <summary>
    /// A drop on a control at a point on the screen, as Windows raises it: the drag enters the control and moves over it;
    /// when the control then takes it, it drops, else the drag leaves. The effect the control chose, none when it did
    /// not take the drop. On the UI thread.
    /// </summary>
    public static DragDropEffects Drop(Control target, Point screen, IDataObject data, DragDropEffects allowed, int keys)
    {
        IDropTarget drop = target;
        VirtualMouse.Place(screen);
        DragEventArgs enter = new(data, keys, screen.X, screen.Y, allowed, DragDropEffects.None);
        drop.OnDragEnter(enter);
        DragDropEffects effect = enter.Effect & allowed;
        DragEventArgs over = new(data, keys, screen.X, screen.Y, allowed, effect);
        drop.OnDragOver(over);
        effect = over.Effect & allowed;
        if (effect == DragDropEffects.None)
        {
            drop.OnDragLeave(EventArgs.Empty);
            return DragDropEffects.None;
        }
        DragEventArgs dropped = new(data, keys, screen.X, screen.Y, allowed, effect);
        drop.OnDragDrop(dropped);
        return dropped.Effect & allowed;
    }

    /// <summary>A drop from another program on a point of a control, which must take it. On the UI thread.</summary>
    public static void DropFromOutside(Control control, Point at, DropData drop)
    {
        VirtualMouse.Install();
        (Control target, Point screen) =
            TargetAt(control, at)
            ?? throw AutomationException.NotSupported($"Nothing at {Elements.PathOf(control)} ({at.X}, {at.Y}) takes drops.");
        try
        {
            if (Drop(target, screen, DataOf(drop), Every, LeftButton) == DragDropEffects.None)
                throw AutomationException.NotSupported($"{Elements.PathOf(target)} does not take this drop.");
        }
        finally
        {
            VirtualMouse.Release();
        }
    }
}

/// <summary>
/// While posted mouse input is handled, a drag the app starts (<c>DoDragDrop</c>, which would follow the person's own
/// cursor and buttons) is dropped where that input ends instead: ole32's <c>DoDragDrop</c> jumps here for the time.
/// </summary>
/// <remarks>
/// The first bytes of <c>DoDragDrop</c> are replaced by a jump for as long as the input lasts, and put back after: the
/// original is never called meanwhile, as every drag on the UI thread is the input's. On x64 and x86 only; on other
/// processors a drag the app starts runs as Windows does it.
/// </remarks>
internal sealed class DragTakeover : IDisposable
{
    private const int DropDone = 0x00040100;
    private const int DropCancelled = 0x00040101;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int DoDragDropCall(IntPtr data, IntPtr source, int allowed, IntPtr effect);

    private static readonly DoDragDropCall Hook = OnDoDragDrop;
    private static DragTakeover? _active;

    private readonly IntPtr _entry;
    private readonly byte[] _saved;
    private readonly Func<(Control Target, Point Screen)?> _end;
    private readonly int _keys;
    private readonly Action _mouseTaken;

    private DragTakeover(IntPtr entry, byte[] saved, Func<(Control Target, Point Screen)?> end, int keys, Action mouseTaken)
    {
        _entry = entry;
        _saved = saved;
        _end = end;
        _keys = keys;
        _mouseTaken = mouseTaken;
    }

    /// <summary>An exception a drop target's handler threw, to fail the input with.</summary>
    public Exception? Error { get; private set; }

    /// <summary>
    /// Takes over the drags started until disposed. <paramref name="end"/> says where the input ends, <paramref name="keys"/>
    /// the buttons it holds, and <paramref name="mouseTaken"/> is told when a drag started (the rest of the input's mouse
    /// messages are the drag's). Null where it cannot. On the UI thread.
    /// </summary>
    public static DragTakeover? Start(Func<(Control Target, Point Screen)?> end, int keys, Action mouseTaken)
    {
        if (_active is not null || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.X86))
            return null;
        IntPtr ole32 = GetModuleHandle("ole32.dll");
        if (ole32 == IntPtr.Zero)
            ole32 = LoadLibrary("ole32.dll");
        IntPtr entry = ole32 == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(ole32, "DoDragDrop");
        if (entry == IntPtr.Zero)
            return null;
        byte[] jump = Jump(Marshal.GetFunctionPointerForDelegate(Hook));
        byte[] saved = new byte[jump.Length];
        Marshal.Copy(entry, saved, 0, saved.Length);
        if (!Write(entry, jump))
            return null;
        _active = new DragTakeover(entry, saved, end, keys, mouseTaken);
        return _active;
    }

    /// <summary><c>mov rax, target; jmp rax</c> on x64, <c>mov eax, target; jmp eax</c> on x86.</summary>
    private static byte[] Jump(IntPtr target)
    {
        if (IntPtr.Size == 8)
        {
            byte[] code = new byte[12];
            code[0] = 0x48;
            code[1] = 0xB8;
            BitConverter.GetBytes(target.ToInt64()).CopyTo(code, 2);
            code[10] = 0xFF;
            code[11] = 0xE0;
            return code;
        }
        byte[] short32 = new byte[7];
        short32[0] = 0xB8;
        BitConverter.GetBytes(target.ToInt32()).CopyTo(short32, 1);
        short32[5] = 0xFF;
        short32[6] = 0xE0;
        return short32;
    }

    private static bool Write(IntPtr at, byte[] code)
    {
        if (!VirtualProtect(at, (UIntPtr)code.Length, 0x40, out uint old))
            return false;
        Marshal.Copy(code, 0, at, code.Length);
        VirtualProtect(at, (UIntPtr)code.Length, old, out _);
        FlushInstructionCache(GetCurrentProcess(), at, (UIntPtr)code.Length);
        return true;
    }

    public void Dispose()
    {
        if (!ReferenceEquals(_active, this))
            return;
        Write(_entry, _saved);
        _active = null;
    }

    private static int OnDoDragDrop(IntPtr data, IntPtr source, int allowed, IntPtr effect)
    {
        DragTakeover? active = _active;
        if (effect != IntPtr.Zero)
            Marshal.WriteInt32(effect, 0);
        if (active is null)
            return DropCancelled;
        try
        {
            // Windows' drag takes the mouse until the drop: the rest of the input's moves and its release are the drag's.
            ReleaseCapture();
            active._mouseTaken();
            DragDropEffects result = DragDropEffects.None;
            if (active._end() is { } end)
                result = Dropping.Drop(end.Target, end.Screen, DataObjectOf(data), (DragDropEffects)allowed, active._keys);
            if (effect != IntPtr.Zero)
                Marshal.WriteInt32(effect, (int)result);
            return result == DragDropEffects.None ? DropCancelled : DropDone;
        }
#pragma warning disable CA1031 // An exception must not cross into the app's native caller; the input fails with it.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            active.Error = exception;
            return DropCancelled;
        }
    }

    /// <summary>The data object the app passed to <c>DoDragDrop</c>, as Windows Forms hands a drop target its own.</summary>
    private static IDataObject DataObjectOf(IntPtr data)
    {
        object? managed = null;
#if NET
        if (ComWrappers.TryGetObject(data, out object? wrapped))
            managed = wrapped;
#endif
        managed ??= Marshal.GetObjectForIUnknown(data);
        return managed as IDataObject ?? new DataObject(managed);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibrary(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, BestFitMapping = false)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("kernel32.dll")]
    private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protection, out uint old);

    [DllImport("kernel32.dll")]
    private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
}
