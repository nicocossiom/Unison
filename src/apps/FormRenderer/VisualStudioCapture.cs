#if !NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Unison.FormRenderer;

internal static class VisualStudioCapture
{
    private const string Designer = "{7651A702-06E5-11D1-8EBD-00A0C90F26EA}";

    [DllImport("ole32.dll")]
    private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);

    [DllImport("ole32.dll")]
    private static extern int CreateBindCtx(int reserved, out IBindCtx context);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, int access, IntPtr attributes);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Startup
    {
        internal int Size;
        internal IntPtr Reserved;
        internal string Desktop;
        internal IntPtr Title;
        internal int X,
            Y,
            Width,
            Height,
            Cols,
            Rows,
            Fill,
            Flags;
        internal short Show,
            Unused;
        internal IntPtr Reserved2,
            Input,
            Output,
            Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Started
    {
        internal IntPtr Process,
            Thread;
        internal int Id,
            ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(
        string app,
        StringBuilder command,
        IntPtr process,
        IntPtr thread,
        bool inherit,
        int flags,
        IntPtr env,
        string cwd,
        ref Startup startup,
        out Started result
    );

    private delegate bool Visitor(IntPtr window, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, Visitor callback, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder buffer, int length);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out Rectangle rect);

    internal static void Run(string[] args)
    {
        if (args.Length == 13)
        {
            Capture(args, args[12]);
            return;
        }
        string name = "UnisonPreview" + Guid.NewGuid().ToString("N");
        IntPtr desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x1ff, IntPtr.Zero);
        if (desktop == IntPtr.Zero)
            throw new Win32Exception();
        try
        {
            string exe = Environment.ProcessPath!;
            using var child = Launch(exe, System.Environment.CommandLine + " " + name, name);
            child.WaitForExit();
            if (!File.Exists(args[8]))
                throw new InvalidOperationException("Private renderer failed.");
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    static Process Launch(string exe, string command, string desktop)
    {
        var startup = new Startup { Size = Marshal.SizeOf<Startup>(), Desktop = desktop };
        if (
            !CreateProcess(
                exe,
                new StringBuilder(command),
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                0,
                IntPtr.Zero,
                Environment.CurrentDirectory,
                ref startup,
                out var started
            )
        )
            throw new Win32Exception();
        CloseHandle(started.Thread);
        CloseHandle(started.Process);
        return Process.GetProcessById(started.Id);
    }

    private static string Locate()
    {
        string tool = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio",
            "Installer",
            "vswhere.exe"
        );
        if (!File.Exists(tool))
            throw new FileNotFoundException("Visual Studio Installer vswhere.exe is required.", tool);
        var info = new ProcessStartInfo(
            tool,
            "-latest -products * -requires Microsoft.VisualStudio.Workload.ManagedDesktop -property productPath -utf8"
        )
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var search = Process.Start(info)!;
        string exe = search.StandardOutput.ReadToEnd().Trim();
        search.WaitForExit();
        if (!File.Exists(exe) || !Path.GetFileName(exe).Equals("devenv.exe", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("Install Visual Studio with the .NET desktop development workload.");
        return exe;
    }

    private static object? Connect(int pid)
    {
        Marshal.ThrowExceptionForHR(GetRunningObjectTable(0, out var table));
        Marshal.ThrowExceptionForHR(CreateBindCtx(0, out var context));
        table.EnumRunning(out var enumerator);
        try
        {
            var entry = new IMoniker[1];
            while (enumerator.Next(1, entry, IntPtr.Zero) == 0)
            {
                try
                {
                    entry[0].GetDisplayName(context, null, out string id);
                    if (id.StartsWith("!VisualStudio.DTE.", StringComparison.Ordinal) && id.EndsWith(":" + pid, StringComparison.Ordinal))
                    {
                        table.GetObject(entry[0], out var obj);
                        return obj;
                    }
                }
                catch (COMException) { }
                finally
                {
                    Marshal.ReleaseComObject(entry[0]);
                }
            }
            return null;
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
            Marshal.ReleaseComObject(context);
            Marshal.ReleaseComObject(table);
        }
    }

    private static void Capture(string[] args, string desktop)
    {
        NativeCapture.EnableNativeDpi();
        string project = args[0],
            source = args[1],
            exe = Locate();
        using var process = Launch(exe, $"\"{exe}\" \"{project}\" /NoSplash", desktop);
        dynamic? dte = null;
        dynamic? designerWindow = null;
        string stage = "";
        void Progress(string message)
        {
            stage = message;
            Program.WriteErrorJson(args[8], message);
        }
        try
        {
            Progress("Waiting for private IDE " + process.Id);
            var timer = Stopwatch.StartNew();
            Window? previous = null;
            while (timer.Elapsed.TotalSeconds < 110)
            {
                Thread.Sleep(500);
                if (process.HasExited)
                    throw new InvalidOperationException($"Visual Studio exited during {stage}");
                try
                {
                    dte ??= Connect(process.Id);
                    if (dte == null)
                        continue;
                    dte.SuppressUI = true;
                    if (designerWindow == null)
                    {
                        Progress("Waiting for project load");
                        if (!dte.Solution.IsOpen || dte.Solution.FindProjectItem(source) == null)
                            continue;
                        dte.MainWindow.Visible = true;
                        dynamic window = dte.ItemOperations.OpenFile(source, Designer);
                        window.Activate();
                        designerWindow = window;
                        Progress("Waiting for active designer");
                        continue;
                    }
                    if (
                        dte.ActiveDocument == null
                        || !source.Equals((string)dte.ActiveDocument.FullName, StringComparison.OrdinalIgnoreCase)
                    )
                        continue;
                    IntPtr main = (IntPtr)(int)dte.MainWindow.HWnd;
                    GetWindowThreadProcessId(main, out var pid);
                    if (pid != process.Id)
                        throw new InvalidOperationException("Unexpected IDE window owner.");
                    var windows = Children(main);
                    if (dte.ActiveWindow == null || dte.ActiveWindow.Caption != designerWindow.Caption)
                        continue;
                    var candidate = FindRoot(windows);
                    if (candidate == null || candidate != previous)
                    {
                        previous = candidate;
                        Progress(
                            "Waiting for one stable designer root in "
                                + (string)designerWindow.Caption
                                + ". Check for designer errors, unsupported window hierarchy or missing dependencies."
                        );
                        continue;
                    }
                    using var bitmap = Read(candidate);
                    if (Program.IsUniform(bitmap))
                    {
                        Progress("Designer produced a uniform client image.");
                        continue;
                    }
                    using var options = JsonDocument.Parse(args[11]);
                    Inspection.ComparisonResult? comparison = options.RootElement.TryGetProperty("--baseline", out var baseline)
                        ? Inspection.Compare(bitmap, baseline.GetString()!, args[2] + ".diff")
                        : null;
                    bitmap.Save(args[2], ImageFormat.Png);
                    using (var output = File.Create(args[8]))
                    using (var writer = new Utf8JsonWriter(output))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("mode", "vs");
                        writer.WriteString("source", source);
                        writer.WriteString("project", project);
                        writer.WriteString("version", (string)dte.Version);
                        writer.WriteNumber("width", bitmap.Width);
                        writer.WriteNumber("height", bitmap.Height);
                        writer.WriteNumber("dpi", NativeCapture.GetDpiForWindow(candidate.Handle));
                        writer.WritePropertyName("comparison");
                        if (comparison != null)
                            Inspection.WriteComparison(writer, comparison);
                        else
                            writer.WriteNullValue();
                        writer.WriteString("designerCaption", (string)designerWindow.Caption);
                        writer.WriteEndObject();
                    }
                    return;
                }
                catch (COMException e)
                {
                    Progress("IDE busy: " + e.Message);
                }
            }
            throw new TimeoutException(stage);
        }
        finally
        {
            try
            {
                // vsSaveChangesNo. Avoid restoring the designer during the next IDE startup.
                if (designerWindow != null)
                    designerWindow.Close(2);
            }
            catch (COMException) { }
            try
            {
                if (dte != null)
                    dte.Quit();
            }
            catch (COMException) { }
            if (!process.WaitForExit(8000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
        }
    }

    // The designer overlays a canvas-sized adorner window on the root control.
    // Only accept one sibling of that overlay within a WinForms document pane.
    static Window? FindRoot(List<Window> windows)
    {
        bool Panel(Window w) => w.Class.StartsWith("WindowsForms10.Window.", StringComparison.Ordinal);
        var roots = new List<Window>();
        foreach (var pane in windows.Where(w => w.Class == "GenericPane"))
        {
            // A component tray can be a sibling of the canvas host.
            var level = new[] { pane };
            for (int depth = 0; depth < 3; depth++)
                level = windows.Where(w => Panel(w) && level.Any(parent => parent.Handle == w.Parent)).ToArray();
            foreach (var host in level)
            {
                var siblings = windows.Where(w => w.Parent == host.Handle && Panel(w)).ToArray();
                if (siblings.Length == 2 && siblings.Count(w => w.Size == host.Size) == 1)
                    roots.Add(siblings.Single(w => w.Size != host.Size));
            }
        }
        return roots.Count == 1 ? roots[0] : null;
    }

    private sealed record Window(IntPtr Handle, IntPtr Parent, string Class, Size Size);

    private static List<Window> Children(IntPtr parent)
    {
        List<Window> result = [];
        EnumChildWindows(
            parent,
            (hwnd, _) =>
            {
                if (IsWindowVisible(hwnd) && GetClientRect(hwnd, out var rect) && rect.Width > 0 && rect.Height > 0)
                {
                    var cls = new StringBuilder(256);
                    GetClassName(hwnd, cls, cls.Capacity);
                    result.Add(new Window(hwnd, GetParent(hwnd), cls.ToString().Split(".app.")[0], rect.Size));
                }
                return true;
            },
            IntPtr.Zero
        );
        return result;
    }

    private static Bitmap Read(Window window)
    {
        var bitmap = new Bitmap(window.Size.Width, window.Size.Height, PixelFormat.Format24bppRgb);
        if (!NativeCapture.PrintClient(window.Handle, bitmap, renderFullContent: true))
        {
            bitmap.Dispose();
            throw new InvalidOperationException("PrintWindow failed.");
        }
        return bitmap;
    }
}
#endif
