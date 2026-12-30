using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Design;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
#if !NETFRAMEWORK
using System.Numerics;
using System.Runtime.Loader;
#endif
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Design.Behavior;

namespace Unison.FormRenderer;

internal static class Program
{
    // Pipe message tags shared with Cli/PreviewSession.cs.
    private const byte PipeError = 0;
    private const byte PipeReport = 1;
    private const byte PipeStage = 2;

    // A compatible bounded batch shares only the
    // process configuration and loaded type. Each frame creates a fresh root.
    [STAThread]
    private static int Main(string[] args)
    {
        string? pipeName = Environment.GetEnvironmentVariable("UNISON_PREVIEW_PIPE");
        Environment.SetEnvironmentVariable("UNISON_PREVIEW_PIPE", null);
        bool stageStderr = Environment.GetEnvironmentVariable("UNISON_PREVIEW_STAGE_STDERR") == "1";
        Environment.SetEnvironmentVariable("UNISON_PREVIEW_STAGE_STDERR", null);
        using var session = pipeName == null ? null : new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        try
        {
            session?.Connect(5000);
#if !NETFRAMEWORK
            if (args[9] == "vs")
            {
                VisualStudioCapture.Run(args);
                return 0;
            }
#endif
            if (args[9] == "displays")
            {
                NativeCapture.EnableNativeDpi();
                var displays = NativeCapture.Displays();
                using var output = File.Create(args[8]);
                using var writer = new Utf8JsonWriter(output);
                writer.WriteStartObject();
                writer.WriteStartArray("displays");
                for (int i = 0; i < displays.Length; i++)
                    WriteDisplay(writer, displays[i]);
                writer.WriteEndArray();
                writer.WriteEndObject();
                return 0;
            }
            if (args[9] is "list" or "describe")
            {
                ControlCatalog.DiscoverToFile(LoadTarget(args[0]), args[9] == "list" ? null : args[1], args[8]);
                return 0;
            }
            using var processOptions = JsonDocument.Parse(args[11]);
            string ProcessOption(string key) =>
                processOptions.RootElement.TryGetProperty(key, out var value) ? value.GetString()! : "";
            bool nativeDpi = ProcessOption("--native-dpi") != "";
            if (nativeDpi)
                NativeCapture.EnableNativeDpi();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Application.SetCompatibleTextRenderingDefault(false);
            CultureInfo culture = CultureInfo.GetCultureInfo(args[6]);
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = culture;
            bool surface = args[9] == "surface";
            bool designer = surface || args[9] == "designer";
            if (designer)
                LicenseManager.CurrentContext = new System.ComponentModel.Design.DesigntimeLicenseContext();
            var fontConverter = new FontConverter();
            if (ProcessOption("--font") is string { Length: > 0 } fontName)
            {
                var font = (Font)fontConverter.ConvertFromInvariantString(fontName)!;
#if !NETFRAMEWORK
                Application.SetDefaultFont(font);
#else
                if (!designer)
                    throw new NotSupportedException("For Framework use --set Font=... on the target.");
                // Framework has no Application.SetDefaultFont. Set the ambient font in
                // this disposable worker before even the monitor probes create controls.
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                var field = typeof(Control).GetField("defaultFont", flags);
                if (
                    field?.FieldType != typeof(Font)
                    || field.IsInitOnly
                    || typeof(Control).GetField("defaultFontHandleWrapper", flags)?.GetValue(null) != null
                )
                    throw new NotSupportedException("Cannot set the Framework default font before control creation.");
                field.SetValue(null, font);
                if (!font.Equals(Control.DefaultFont))
                    throw new NotSupportedException("Framework did not accept the requested default font.");
#endif
            }
            // Color mode initialization can create a window. Set the default font first.
            string theme = args[7];
            if (theme != "classic")
                Application.EnableVisualStyles();
#if NETFRAMEWORK
            if (theme is "light" or "dark")
                throw new NotSupportedException("Use system or classic on .NET Framework.");
#else
            if (theme != "classic")
            {
#pragma warning disable WFO5001
                var mode = theme switch
                {
                    "dark" => SystemColorMode.Dark,
                    "light" => SystemColorMode.Classic,
                    _ => SystemColorMode.System,
                };
                Application.SetColorMode(mode);
                if (mode != SystemColorMode.System && Application.ColorMode != mode)
                    throw new NotSupportedException("Requested color mode unavailable on this desktop.");
#pragma warning restore WFO5001
            }
#endif
            string unisonTheme = ProcessOption("--unison-theme");
            if (unisonTheme.Length > 0)
            {
                if (!File.Exists(unisonTheme))
                    throw new FileNotFoundException("Missing Unison theme file.", unisonTheme);
                var manager = Assembly
                    .LoadFrom(Path.Combine(Path.GetDirectoryName(args[0])!, "Unison.Theme.dll"))
                    .GetType("Unison.Theme.ThemeManager", true)!;
                manager.GetProperty("ApplyTheme")!.SetValue(null, true);
                manager.GetMethod("ApplyThemeFile")!.Invoke(null, new object[] { unisonTheme, false });
            }
            int requestedDpi = int.Parse(args[3], CultureInfo.InvariantCulture);
            string displayName = ProcessOption("--display");
            string scaleOpt = ProcessOption("--scale");
            var display = nativeDpi ? NativeCapture.SelectDisplay(displayName, requestedDpi) : null;
            bool batch = processOptions.RootElement.TryGetProperty("--batch", out var manifest);
            var png = new PreviewPng(cacheEnabled: session != null);
            var originalWrite = batch ? File.GetLastWriteTimeUtc(args[0]) : default;
            Type type = LoadTarget(args[0], designer ? args[1] : null, surface, scaleOpt == "fixed")
                .GetType(args[1], throwOnError: true)!;
            if (!typeof(Control).IsAssignableFrom(type))
                throw new NotSupportedException($"{type} has no WinForms Control surface. Render its owning control instead.");
            var initialize = surface
                ? type.GetMethod(
                    "InitializeComponent",
                    BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                    null,
                    Type.EmptyTypes,
                    null
                )
                : null;
            string typeKind = ControlCatalog.Kind(type);
            string? cachedDefaultFont = null;
            // Avoid overlapping a large Cecil fallback object graph and assembly buffers
            // with the first design surface. Leave small workers to the runtime.
            if (designer && GC.GetTotalMemory(false) > 16 * 1024 * 1024)
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            using var reportBuffer = session != null ? new MemoryStream(8192) : null;
            if (batch)
            {
                using var frames = JsonDocument.Parse(File.ReadAllBytes(manifest.GetString()!));
                int frameCount = frames.RootElement.GetArrayLength();
                int index = 0;
                foreach (var frame in frames.RootElement.EnumerateArray())
                {
                    if (index >= 8 || !designer)
                        throw new InvalidOperationException("Invalid preview batch.");
                    var settingsEl = frame.GetProperty("settings");
                    var item = new string[12 + settingsEl.GetArrayLength()];
                    Array.Copy(args, item, 12);
                    int sIdx = 12;
                    foreach (var s in settingsEl.EnumerateArray())
                        item[sIdx++] = s.GetString()!;
                    item[2] = args[2] + "." + index.ToString(CultureInfo.InvariantCulture);
                    item[8] = item[2] + ".json";
                    item[4] = frame.GetProperty("width").GetRawText();
                    item[5] = frame.GetProperty("height").GetRawText();
                    try
                    {
                        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = culture;
                        Render(item, processOptions.RootElement);
                        if (File.GetLastWriteTimeUtc(args[0]) != originalWrite)
                            throw new InvalidOperationException("The assembly changed during rendering. Retry with the new build.");
                        if (Application.OpenForms.Count > 0)
                            throw new InvalidOperationException("A form remained open after cleanup. Use isolated rendering.");
                    }
                    catch (Exception e)
                    {
                        throw new InvalidOperationException($"Batch stopped at image {index + 1}.", e);
                    }
                    index++;
                    // A small managed wrapper can keep a large native GDI resource
                    // alive. Collect short-lived wrappers after Render has unwound.
                    if (index < frameCount)
                        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
                }
            }
            else if (session != null)
            {
                using var input = new StreamReader(session, Encoding.UTF8, false, 1024, true);
                for (int frame = 0; frame < 8; frame++)
                {
                    if (frame > 0)
                    {
                        string? line = input.ReadLine();
                        if (line == null)
                            return 0;
                        args = ParseStringArray(line);
                        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = culture;
                        if (nativeDpi)
                            display = NativeCapture.SelectDisplay(displayName, requestedDpi);
                    }
                    using var frameOptions = frame == 0 ? null : JsonDocument.Parse(args[11]);
                    Render(args, frameOptions?.RootElement ?? processOptions.RootElement);
                    if (Application.OpenForms.Count != 0)
                        throw new InvalidOperationException("A form remained open after cleanup. Use --isolate.");
                    GC.Collect(0, GCCollectionMode.Forced, blocking: true);
                    WritePipeFrame(session, PipeReport, reportBuffer!.GetBuffer(), (int)reportBuffer.Length);
                    if (reportBuffer.Capacity > 128 * 1024)
                        reportBuffer.SetLength(0);
                }
            }
            else
                Render(args, processOptions.RootElement);
            return 0;

            void Render(string[] args, JsonElement frameOpts)
            {
                string FrameOption(string key) => frameOpts.TryGetProperty(key, out var value) ? value.GetString()! : "";
                void ReportStage(string name)
                {
                    if (session != null)
                    {
                        byte[] utf8 = Encoding.UTF8.GetBytes(name);
                        byte[] header = [PipeStage, (byte)utf8.Length, (byte)(utf8.Length >> 8)];
                        session.Write(header, 0, 3);
                        session.Write(utf8, 0, utf8.Length);
                        session.Flush();
                    }
                    else if (stageStderr)
                    {
                        Console.Error.WriteLine("STAGE:" + name);
                        Console.Error.Flush();
                    }
                    else
                        WriteErrorJson(args[8], "Stopped during " + name);
                }

                int dpi = requestedDpi;
                int count = int.Parse(args[10], CultureInfo.InvariantCulture);
                List<string> warnings = [];
                using var lifetime = new PreviewLifetime(warnings);
                Control target;
                if (surface)
                {
                    warnings.Add(
                        "DesignSurface preview. Root OnLayout, OnLoad, OnVisibleChanged, OnGotFocus and Dispose overrides are detached. Child designers and events may run."
                    );
                    ReportStage("DesignSurface.BeginLoad");
                    var design = lifetime.Surface = new DesignSurface();
                    design.BeginLoad(type);
                    if (!design.IsLoaded)
                        throw new InvalidOperationException(string.Join("\n", design.LoadErrors.Cast<object>()));
                    var services = (IDesignerHost)design.GetService(typeof(IDesignerHost))!;
                    target = (Control)services.RootComponent!;
                    // This is a read-only preview. Selection handles can otherwise
                    // remain at the empty root's original bounds after it resizes.
                    if (services.GetService(typeof(BehaviorService)) is BehaviorService behavior)
                        foreach (Adorner adorner in behavior.Adorners)
                            adorner.Enabled = false;
                    ReportStage("InitializeComponent");
                    // Site the empty root first. Otherwise the design host classifies its
                    // child controls as inherited and paints inheritance glyphs on them.
                    initialize!.Invoke(target, null);
                    void SiteChildren(Control parent)
                    {
                        int n = parent.Controls.Count;
                        if (n == 0)
                            return;
                        var children = new Control[n];
                        parent.Controls.CopyTo(children, 0);
                        for (int ci = 0; ci < n; ci++)
                        {
                            var child = children[ci];
                            if (child.Site == null && child.Name.Length > 0 && services.Container.Components[child.Name] == null)
                                services.Container.Add(child, child.Name);
                            if (child is not UserControl)
                                SiteChildren(child);
                        }
                    }
                    ReportStage("siting controls");
                    target.SuspendLayout();
                    try
                    {
                        SiteChildren(target);
                    }
                    finally
                    {
                        target.ResumeLayout();
                    }
                    ReportStage("surface layout");
                }
                else
                    target = lifetime.Target = ControlCatalog.Create(type, args.Skip(12).Take(count));
                bool layoutOnly = designer || args[9] == "layout";
                int settingCount = args.Length - (12 + count);
                if (settingCount > 0)
                {
                    Dictionary<Control, PropertyDescriptorCollection>? propCache = settingCount > 1 ? [] : null;
                    if (settingCount > 1)
                        target.SuspendLayout();
                    try
                    {
                        for (int i = 12 + count; i < args.Length; i++)
                            SetProperty(target, args[i], propCache);
                    }
                    finally
                    {
                        if (settingCount > 1)
                            target.ResumeLayout(false);
                    }
                }
                int width = int.Parse(args[4], CultureInfo.InvariantCulture);
                int height = int.Parse(args[5], CultureInfo.InvariantCulture);
                var host = lifetime.Host = new NativeCapture.PreviewHost
                {
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    Location = new Point(-30000, -30000),
                    FormBorderStyle = FormBorderStyle.None,
                    AutoScaleMode = AutoScaleMode.None,
                    Opacity = 0,
                };
                if (target is Form form)
                {
                    form.TopLevel = false;
                    form.FormBorderStyle = FormBorderStyle.None;
                }
                // Auto-sized roots normally negotiate width with a parent layout panel.
                // Preserve the designer size when embedding them directly in a form.
                if (target.AutoSize && target is not Form)
                    target.AutoSize = false;
                if (width > 0 && height > 0 && designer)
                    target.Size = new Size(width, height);
                else if (width > 0 || height > 0)
                {
                    if (width > 0)
                        target.Width = width;
                    if (height > 0)
                        target.Height = height;
                }
                // Leave space for the design view's margins and component tray.
                Size HostSize(Size client) => surface ? client + new Size(100, 120) : client;
                host.ClientSize = HostSize(target.Size);
                if (display != null)
                    host.Location = display.Position(host.Size);
                if (!surface)
                {
                    host.Controls.Add(target);
                    target.Location = Point.Empty;
                }
                else
                {
                    var view = (Control)lifetime.Surface!.View;
                    view.Dock = DockStyle.Fill;
                    host.Controls.Add(view);
                }
                if (layoutOnly)
                {
                    _ = host.Handle;
                    CreateHandles(target, surface);
                }
                else
                {
                    host.Show();
                    target.Show();
                }
                Application.DoEvents();
                // The desktop's DeviceDpi cannot be changed per process. Scale the layout and fonts.
                int deviceDpi = target.DeviceDpi;
                if (nativeDpi)
                {
                    uint actual = NativeCapture.GetDpiForWindow(target.Handle);
                    if (!Screen.FromHandle(target.Handle).DeviceName.EndsWith("\\" + display!.name, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"The target window could not be placed on {display.name}.");
                    if (dpi == 0)
                        dpi = deviceDpi;
                    if (actual != dpi || deviceDpi != dpi)
                        throw new InvalidOperationException(
                            $"Requested native {dpi} DPI but the window reports {actual} and WinForms reports {deviceDpi}. No scaling applied."
                        );
                }
                if (dpi != deviceDpi)
                {
                    float factor = (float)dpi / deviceDpi;
                    ScaleFonts(target, factor);
                    target.Scale(new SizeF(factor, factor));
                }
                Size size = new(width == 0 ? target.Width : width, height == 0 ? target.Height : height);
                if (size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height > 32000000)
                    throw new ArgumentException($"Unsupported image size {size} (limit 32 million pixels).");
                if (target.Size != size)
                    target.Size = size;
                if (host.ClientSize != HostSize(size))
                    host.ClientSize = HostSize(size);
                if (surface)
                {
                    // Custom controls can paint only on WM_PAINT. Load the real view
                    // on the transparent, nonactivating host before requesting pixels.
                    host.Show();
                }
                target.PerformLayout();
                if (surface)
                    NativeCapture.SuppressPendingPaint(host);
                Application.DoEvents();
                if ((!layoutOnly && !target.Visible) || target.IsDisposed || target.Size != size)
                    throw new InvalidOperationException($"Target closed, hidden or constrained to {target.Size}, requested {size}.");
                if (designer)
                    warnings.Add(
                        "Designer preview skipped the target constructor and field initializers. Base and child constructors and InitializeComponent ran."
                    );
                if (layoutOnly && !surface)
                    warnings.Add("Layout preview without showing the control. Load-time data and behavior may be missing.");
                List<ListView>? lists = null;
                bool hasButtons = false, hasRichText = false;
                Validate(target, layoutOnly, surface, ref lists, ref hasButtons, ref hasRichText);
                using var bitmap = new Bitmap(size.Width, size.Height);
                bitmap.SetResolution(dpi, dpi);
                bool printed = surface && NativeCapture.PrintClient(target.Handle, bitmap) && !IsUniform(bitmap);
                if (printed && lists != null)
                    for (int li = 0; li < lists.Count; li++)
                        NativeCapture.CheckListFrame(target, lists[li], bitmap, warnings);
                if (surface && !printed)
                    warnings.Add("PrintWindow failed or returned a uniform image. Used DrawToBitmap instead.");
                if (!printed)
                    target.DrawToBitmap(bitmap, new Rectangle(Point.Empty, size));
                int richTextPainted = (printed && hasButtons) || hasRichText
                    ? NativeCapture.PaintChildren(target, bitmap, layoutOnly, printed, warnings)
                    : 0;
                if (FrameOption("--open") is string { Length: > 0 } popup)
                    DropDownPreview.Capture(target, popup, bitmap);
                if ((!printed || richTextPainted > 0) && IsUniform(bitmap))
                    warnings.Add("All pixels are the same color. The control may be empty or unsupported.");
                bool verifying = frameOpts.TryGetProperty("--expect", out var expectations);
                string annotate = FrameOption("--annotate");
                bool detailed = FrameOption("--inspect") != "" || annotate.Length > 0;
                string baseline = FrameOption("--baseline");
                var comparison = baseline.Length == 0 ? null : Inspection.Compare(bitmap, baseline, args[2] + ".diff");
                // Give the encoder exclusive access to the completed pixels while
                // the STA inspects and releases the control tree. Never queue frames.
                bool pngReused = false;
                void Encode() => pngReused = png.Save(bitmap, args[2], detailed);
                var encoding = surface && size.Width * size.Height >= 32 * 1024 && Environment.ProcessorCount > 1
                    ? Task.Run(Encode)
                    : null;
                Inspection? inspection;
                Inspection.CheckResult[]? checks = null;
                string? site;
                string rootFont, title;
                string? scalingMode = null;
                float scalingW = 0, scalingH = 0;
                try
                {
                    inspection = verifying || detailed ? new Inspection(target, layoutOnly, detailed) : null;
                    if (verifying)
                    {
                        checks = new Inspection.CheckResult[expectations.GetArrayLength()];
                        int ci = 0;
                        foreach (var e in expectations.EnumerateArray())
                            checks[ci++] = inspection!.Check(e.GetString()!);
                    }
                    site = target.Site?.GetType().FullName;
                    rootFont = fontConverter.ConvertToInvariantString(target.Font)!;
                    cachedDefaultFont ??= fontConverter.ConvertToInvariantString(Control.DefaultFont)!;
                    if (target is ContainerControl cc)
                    {
                        scalingMode = cc.AutoScaleMode.ToString();
                        scalingW = cc.AutoScaleDimensions.Width;
                        scalingH = cc.AutoScaleDimensions.Height;
                    }
                    if (surface)
                        ReportStage("disposal");
                    title = target.Text;
                    lifetime.Dispose();
                }
                finally
                {
                    encoding?.GetAwaiter().GetResult();
                }
                if ((batch || session != null) && lifetime.CleanupFailed)
                    throw new InvalidOperationException(string.Join(Environment.NewLine, warnings));
                if (encoding == null)
                    Encode();
                var layoutChanges = detailed ? inspection!.Snapshot(args[2], baseline, png.ImageId) : null;
                if (annotate.Length > 0)
                    inspection!.Annotate(bitmap, args[2] + ".overlay", annotate);

                void WriteReport(Stream targetStream)
                {
                    using var w = new Utf8JsonWriter(targetStream);
                    w.WriteStartObject();
                    w.WriteNumber("width", bitmap.Width);
                    w.WriteNumber("height", bitmap.Height);
                    w.WriteNumber("dpi", dpi);
                    w.WriteNumber("deviceDpi", deviceDpi);
                    w.WriteBoolean("nativeDpi", nativeDpi);
                    w.WriteString("capture", printed ? "PrintWindow" : "DrawToBitmap");
                    w.WriteBoolean("pngReused", pngReused);
                    w.WriteString("defaultFont", cachedDefaultFont);
                    w.WritePropertyName("display");
                    if (display != null)
                        WriteDisplay(w, display);
                    else
                        w.WriteNullValue();
                    w.WriteNumber("richTextPainted", richTextPainted);
                    w.WriteBoolean("simulatedDpi", dpi != deviceDpi);
                    w.WriteString("culture", culture.Name);
                    w.WriteString("theme", theme);
                    w.WriteString("mode", args[9]);
                    w.WriteString("title", title);
                    w.WriteString("site", site);
                    w.WriteString("scale", scaleOpt);
                    w.WriteString("unisonTheme", unisonTheme);
                    w.WriteString("rootFont", rootFont);
                    w.WritePropertyName("scaling");
                    if (scalingMode != null)
                    {
                        w.WriteStartObject();
                        w.WriteString("mode", scalingMode);
                        w.WriteNumber("width", scalingW);
                        w.WriteNumber("height", scalingH);
                        w.WriteEndObject();
                    }
                    else
                        w.WriteNullValue();
                    w.WritePropertyName("controls");
                    if (detailed)
                        inspection!.WriteTree(w);
                    else
                        w.WriteNullValue();
                    w.WritePropertyName("checks");
                    if (checks != null)
                        Inspection.WriteChecks(w, checks);
                    else
                        w.WriteNullValue();
                    w.WritePropertyName("layoutChanges");
                    if (layoutChanges != null)
                        Inspection.WriteLayoutChanges(w, layoutChanges);
                    else
                        w.WriteNullValue();
                    w.WritePropertyName("issues");
                    if (inspection != null)
                        inspection.WriteIssues(w);
                    else
                        w.WriteNullValue();
                    w.WritePropertyName("comparison");
                    if (comparison != null)
                        Inspection.WriteComparison(w, comparison);
                    else
                        w.WriteNullValue();
                    w.WriteString("kind", typeKind);
                    w.WriteStartArray("warnings");
                    for (int wi = 0; wi < warnings.Count; wi++)
                        w.WriteStringValue(warnings[wi]);
                    w.WriteEndArray();
                    w.WriteEndObject();
                }

                if (reportBuffer != null)
                {
                    reportBuffer.SetLength(0);
                    WriteReport(reportBuffer);
                }
                else
                {
                    using var output = OpenWriteWithRetry(args[8], 16384);
                    WriteReport(output);
                }
            }
        }
        catch (Exception error)
        {
            string text = error.ToString();
            if (session != null && session.IsConnected)
            {
                try
                {
                    byte[] utf8 = Encoding.UTF8.GetBytes(text);
                    WritePipeFrame(session, PipeError, utf8, utf8.Length);
                    return 1;
                }
                catch (IOException) { }
            }
            WriteErrorJson(args[8], text);
            return 1;
        }
    }

    private static void WritePipeFrame(Stream pipe, byte tag, byte[] data, int length)
    {
        byte[] header =
        [
            tag,
            (byte)length,
            (byte)(length >> 8),
            (byte)(length >> 16),
            (byte)(length >> 24),
        ];
        pipe.Write(header, 0, 5);
        pipe.Write(data, 0, length);
        pipe.Flush();
    }

    private static string[] ParseStringArray(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement;
        var result = new string[arr.GetArrayLength()];
        int i = 0;
        foreach (var item in arr.EnumerateArray())
            result[i++] = item.GetString()!;
        return result;
    }

    private static void WriteDisplay(Utf8JsonWriter w, NativeCapture.Display d)
    {
        w.WriteStartObject();
        w.WriteString("name", d.name);
        w.WriteBoolean("primary", d.primary);
        w.WriteNumber("dpi", d.dpi);
        w.WritePropertyName("bounds");
        Inspection.WriteBounds(w, d.bounds);
        w.WriteEndObject();
    }

    private static FileStream OpenWriteWithRetry(string path, int bufferSize)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize);
            }
            catch (IOException) when (attempt < 5)
            {
                System.Threading.Thread.Sleep(10 << attempt);
            }
        }
    }

    internal static void WriteErrorJson(string path, string message)
    {
        using var output = OpenWriteWithRetry(path, 4096);
        using var w = new Utf8JsonWriter(output);
        w.WriteStartObject();
        w.WriteString("error", message);
        w.WriteEndObject();
    }

    // The host owns the embedded control. Don't dispose it twice, or let a cleanup
    // exception mask a render failure or discard an already captured designer image.
    private sealed class PreviewLifetime(List<string> warnings) : IDisposable
    {
        internal Control? Target;
        internal Form? Host;
        internal DesignSurface? Surface;
        internal bool CleanupFailed { get; private set; }

        public void Dispose()
        {
            var host = Host;
            // Hide the host window before tearing down the DesignSurface so child
            // HWND destruction doesn't trigger repaint/relayout cascades.
            NativeCapture.HideFast(host);
            if (Surface != null)
            {
                Release(Surface);
                Surface = null;
            }
            var target = Target;
            Host = null;
            Target = null;
            if (target != null && (host == null || target.Parent != host))
                Release(target);
            if (host != null)
                Release(host);
        }

        private void Release(IDisposable control)
        {
            try
            {
                control.Dispose();
            }
            catch (Exception error)
            {
                CleanupFailed = true;
                warnings.Add($"Cleanup failed: {error}");
            }
        }
    }

    // WM_PRINT needs child HWNDs even when the parent has never been shown.
    private static void CreateHandles(Control control, bool surface)
    {
        _ = control.Handle;
        if (control.HasChildren)
            foreach (Control child in control.Controls)
                CreateHandles(child, surface);
        // Visible design surfaces lay out leaf controls on Show. Hidden previews
        // still need the explicit pass, including for owner-drawn controls.
        if (!surface || control.HasChildren)
            control.PerformLayout();
    }

    internal static bool IsUniform(Bitmap bitmap) => IsUniform(bitmap, new Rectangle(Point.Empty, bitmap.Size));

    internal static unsafe bool IsUniform(Bitmap bitmap, Rectangle area)
    {
        var data = bitmap.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte* basePtr = (byte*)data.Scan0;
            int width = area.Width;
            int height = area.Height;
            int stride = data.Stride;
            int first = *(int*)basePtr;
            if (((int*)basePtr)[width - 1] != first || ((int*)(basePtr + (long)(height >> 1) * stride))[width >> 1] != first)
                return false;
#if !NETFRAMEWORK
            bool simd = Vector.IsHardwareAccelerated;
            int vecLen = Vector<int>.Count;
            var expected = simd ? new Vector<int>(first) : default;
#endif
            for (int y = 0; y < height; y++)
            {
                int* row = (int*)(basePtr + (long)y * stride);
                int x = 0;
#if !NETFRAMEWORK
                if (simd && width >= vecLen)
                {
                    int limit = width - vecLen;
                    for (; x <= limit; x += vecLen)
                        if (!Vector.EqualsAll(*(Vector<int>*)(row + x), expected))
                            return false;
                }
#endif
                for (; x < width; x++)
                    if (row[x] != first)
                        return false;
            }
            return true;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static void SetProperty(Control root, string setting, Dictionary<Control, PropertyDescriptorCollection>? propCache)
    {
        int split = setting.IndexOf('=');
        string key = setting.Substring(0, split);
        int dot = key.IndexOf('.');
        Control control = root;
        if (dot >= 0)
        {
            string name = key.Substring(0, dot);
            var matches = root.Controls.Find(name, true);
            if (matches.Length != 1)
                throw new ArgumentException($"Expected one child named '{name}', found {matches.Length}.");
            control = matches[0];
        }
        string propName = key.Substring(dot + 1);
        if (propName == "Items" && control is ListBox or ComboBox)
        {
            using var items = JsonDocument.Parse(setting.Substring(split + 1));
            var arr = items.RootElement;
            var values = new object[arr.GetArrayLength()];
            int idx = 0;
            foreach (var x in arr.EnumerateArray())
                values[idx++] = x.ToString();
            if (control is ComboBox combo)
            {
                combo.Items.Clear();
                combo.Items.AddRange(values);
            }
            else if (control is ListBox list)
            {
                list.Items.Clear();
                list.Items.AddRange(values);
            }
            return;
        }
        PropertyDescriptorCollection props;
        if (propCache == null)
            props = TypeDescriptor.GetProperties(control);
        else if (!propCache.TryGetValue(control, out props!))
            propCache[control] = props = TypeDescriptor.GetProperties(control);
        var property = props[propName];
        if (property == null || property.IsReadOnly || !property.Converter.CanConvertFrom(typeof(string)))
            throw new ArgumentException($"Unknown, read-only or unsupported property '{key}' on {control.GetType()}.");
        property.SetValue(control, property.Converter.ConvertFromInvariantString(setting.Substring(split + 1)));
    }

    private static void ScaleFonts(Control control, float factor)
    {
        if (control.HasChildren)
            foreach (Control child in control.Controls)
                ScaleFonts(child, factor);
        if (control.Parent == null || control.Font != control.Parent.Font || control.Parent is Form { TopLevel: true })
        {
            var font = control.Font;
            control.Font = new Font(font.FontFamily, font.Size * factor, font.Style, font.Unit, font.GdiCharSet);
        }
    }

    private static void Validate(
        Control control,
        bool layoutOnly,
        bool surface,
        ref List<ListView>? lists,
        ref bool hasButtons,
        ref bool hasRichText
    )
    {
        if (!layoutOnly && !control.Visible)
            return;
        if (control is AxHost or WebBrowser)
            throw new NotSupportedException($"DrawToBitmap cannot reliably capture {control.GetType()} ({control.Name}).");
        if (surface && control is ListView list)
            (lists ??= []).Add(list);
        if (!hasButtons && surface && control is Button { Text.Length: > 0, Region: null })
            hasButtons = true;
        if (!hasRichText && control is RichTextBox { TextLength: > 0 })
            hasRichText = true;
        if (control.HasChildren)
            foreach (Control child in control.Controls)
                Validate(child, layoutOnly, surface, ref lists, ref hasButtons, ref hasRichText);
    }

    private static Assembly LoadTarget(string path, string? type = null, bool surface = false, bool fixedScale = false)
    {
        byte[]? preview = type == null ? null : DesignerPreview.Build(path, type, surface, fixedScale);
#if NETFRAMEWORK
        Assembly? loaded = null;
        string baseDir = Path.GetDirectoryName(path)!;
        AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
        {
            var name = new AssemblyName(args.Name);
            if (loaded?.FullName == args.Name)
                return loaded;
            string file = Path.Combine(baseDir, name.CultureName ?? "", name.Name + ".dll");
            if (!File.Exists(file))
                file = Path.ChangeExtension(file, ".exe");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        return loaded = preview == null ? Assembly.LoadFrom(path) : Assembly.Load(preview);
#else
        var resolver = new AssemblyDependencyResolver(path);
        string baseDir = Path.GetDirectoryName(path)!;
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            string? file = resolver.ResolveAssemblyToPath(name);
            if (file == null && name.Name != null)
                file = Path.Combine(baseDir, name.CultureName ?? "", name.Name + ".dll");
            return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
        };
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
            resolver.ResolveUnmanagedDllToPath(name) is string file ? System.Runtime.InteropServices.NativeLibrary.Load(file) : IntPtr.Zero;
        if (preview == null)
            return AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
        using var stream = new MemoryStream(preview, writable: false);
        return AssemblyLoadContext.Default.LoadFromStream(stream);
#endif
    }
}
