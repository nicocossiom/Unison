using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Cli;

internal static partial class RenderForm
{
    private sealed record Request(
        string Type,
        string Output,
        int Dpi,
        int Width,
        int Height,
        string Culture,
        string Theme,
        string Mode,
        List<string> Arguments,
        List<string> Settings,
        JsonObject? Extras = null
    );

    private static string[] WinForms(string[] args)
    {
        if (args is [_, "displays"])
            return ["render-form", "--displays"];
        if (args is [_, "render", "--stdin"])
            return ["render-form", "--stdin"];
        if (args.Length < 3)
            throw new ArgumentException("Expected winforms displays, list, describe, render or reference with an input.");
        var global = new List<string>();
        var rest = new List<string>();
        bool watch = false;
        int first = args[1] == "describe" ? 4 : 3;
        for (int i = first; i < args.Length; i++)
        {
            if (args[i] == "--watch")
                watch = true;
            else if (args[i] is "--no-build" or "--no-restore")
                global.Add(args[i]);
            else if (args[i] is "--framework" or "--configuration" or "--jobs")
            {
                if (i + 1 == args.Length)
                    throw new ArgumentException("Missing value for " + args[i]);
                global.Add(args[i]);
                global.Add(args[++i]);
            }
            else
            {
                rest.Add(args[i]);
                if (args[i] is not ("--inspect" or "--native-dpi" or "--all" or "--reuse" or "--isolate") && i + 1 < args.Length)
                    rest.Add(args[++i]);
            }
        }
        int jobs = global.IndexOf("--jobs");
        if (jobs >= 0)
        {
            global.AddRange(global.GetRange(jobs, 2));
            global.RemoveRange(jobs, 2);
        }
        List<string> command = ["render-form", args[2], .. global];
        switch (args[1])
        {
            case "list" when rest.Count == 0 && !watch:
                command.Add("--list");
                break;
            case "describe" when args.Length >= 4 && rest.Count == 0 && !watch:
                command.AddRange(["--describe", args[3]]);
                break;
            case "reference" when !watch:
                command.AddRange(["--mode", "vs", .. rest]);
                break;
            case "render":
                command.AddRange(rest);
                if (watch)
                    command.Add("--watch");
                break;
            default:
                throw new ArgumentException("Invalid winforms command or options.");
        }
        return command.ToArray();
    }

    public static async Task<int> RunAsync(string[] args)
    {
        if (args[0] == "winforms")
        {
            try
            {
                args = WinForms(args);
            }
            catch (ArgumentException e)
            {
                Console.WriteLine(new JsonObject { ["success"] = false, ["error"] = e.Message }.ToJsonString());
                return 1;
            }
        }
        if (args.Length > 2 && args[^1] == "--watch")
        {
            if (!args[1].EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("--watch requires a source file.");
            var directory = Directory.GetParent(Path.GetFullPath(args[1]));
            while (directory != null && !directory.EnumerateFiles("*.csproj").Any())
                directory = directory.Parent;
            if (directory == null)
                throw new ArgumentException("Cannot locate source project.");
            using var changed = new AutoResetEvent(false);
            using var watch = new FileSystemWatcher(directory.FullName)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            // Remember just the most recently edited file. Editors frequently
            // send a second notification after the first build has started.
            string? pending = null;
            string? previous = Path.GetFullPath(args[1]);
            string? digest = FileDigest(previous);
            static string? FileDigest(string? file)
            {
                if (!File.Exists(file))
                    return null;
                try
                {
                    using var stream = File.OpenRead(file);
                    return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
                }
                catch (IOException) { return null; }
                catch (UnauthorizedAccessException) { return null; }
            }
            void Queue(string file)
            {
                lock (changed)
                    pending = pending == null || pending == file ? file : "";
                changed.Set();
            }
            void Refresh(object sender, FileSystemEventArgs e)
            {
                if (
                    Path.GetRelativePath(directory.FullName, e.FullPath)
                        .Split(Path.DirectorySeparatorChar)
                        .Any(x => x.ToLowerInvariant() is "bin" or "obj" or ".git")
                )
                    return;
                if (Path.GetExtension(e.FullPath).ToLowerInvariant() is ".cs" or ".resx" or ".csproj" or ".props" or ".targets")
                    Queue(e is RenamedEventArgs ? "" : e.FullPath);
            }
            watch.Changed += Refresh;
            watch.Created += Refresh;
            watch.Renamed += Refresh;
            watch.Deleted += Refresh;
            watch.Error += (_, _) => Queue("");
            watch.EnableRaisingEvents = true;
            try
            {
                while (true)
                {
                    var response = await ExecuteAsync(args[..^1], persistent: true);
                    Console.WriteLine(response.ToJsonString());
                    if (response["success"]?.GetValue<bool>() != true)
                        digest = null;
                    while (true)
                    {
                        changed.WaitOne();
                        while (changed.WaitOne(250)) { }
                        string? file;
                        lock (changed)
                        {
                            file = pending;
                            pending = null;
                        }
                        var current = FileDigest(file);
                        if (current != null && previous == file && digest == current)
                            continue;
                        previous = file;
                        digest = current;
                        break;
                    }
                }
            }
            finally
            {
                PreviewSession.Clear();
                ProjectBuildCache.Clear();
            }
        }
        if (args.Length == 2 && args[1] == "--stdin")
        {
            try
            {
                while (Console.ReadLine() is string line)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;
                    try
                    {
                        var values = JsonNode.Parse(line)!.AsArray().Select(v => v!.GetValue<string>());
                        Console.WriteLine((await ExecuteAsync(["render-form", .. values], persistent: true)).ToJsonString());
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine(new JsonObject { ["success"] = false, ["error"] = e.Message }.ToJsonString());
                    }
                }
            }
            finally
            {
                PreviewSession.Clear();
                ProjectBuildCache.Clear();
            }
            return 0;
        }
        var result = await ExecuteAsync(args);
        Console.WriteLine(result.ToJsonString());
        return result["success"]!.GetValue<bool>() ? 0 : 1;
    }

    internal static async Task<JsonObject> ExecuteAsync(string[] args, bool persistent = false)
    {
        JsonArray results = [];
        JsonObject report = new() { ["results"] = results };
        bool success = true;
        try
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Rendering requires Windows.");
            if (args is [_, "--displays"])
            {
                var query = new Request("", "", 0, 0, 0, "", "system", "displays", [], []);
                var inventory = await RenderAsync("net10.0-windows", Path.Combine(AppContext.BaseDirectory, "unison.exe"), query);
                inventory["success"] = true;
                return inventory;
            }
            if (args.Length < 3)
                throw new ArgumentException(
                    "Expected winforms render INPUT --form Namespace.Type --output file.png, winforms list INPUT or winforms describe INPUT Namespace.Type"
                );
            string assembly = Path.GetFullPath(args[1]);
            bool reference = args.Zip(args.Skip(1)).Any(pair => pair.First == "--mode" && pair.Second == "vs");
            List<Request> requests = [];
            if (reference)
            {
                if (!assembly.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Visual Studio reference capture requires a .cs input.");
                if (assembly.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
                    assembly = assembly[..^12] + ".cs";
            }
            string? source = null;
            if (assembly.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                source = assembly;
                if (!File.Exists(source))
                    throw new FileNotFoundException(source);
                var dir = Directory.GetParent(source);
                while (dir != null && !dir.EnumerateFiles("*.csproj").Any())
                    dir = dir.Parent;
                var projects = dir?.GetFiles("*.csproj");
                if (projects?.Length != 1)
                    throw new ArgumentException("Expected one containing project. Supply a .csproj instead.");
                assembly = projects[0].FullName;
            }
            int index = 2;
            if (assembly.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var options = new Dictionary<string, string>();
                while (index < args.Length && args[index] is "--framework" or "--configuration" or "--no-build" or "--no-restore")
                {
                    string key = args[index++];
                    if (key is "--no-build" or "--no-restore")
                    {
                        options.Add(key, "true");
                        continue;
                    }
                    if (index == args.Length || !options.TryAdd(key, args[index++]))
                        throw new ArgumentException($"Missing or repeated {key}.");
                }
                if (reference && options.Count != 0)
                    throw new ArgumentException("Visual Studio uses the project's active configuration.");
                if (!reference)
                {
                    bool build = source != null && !options.Remove("--no-build");
                    bool restore = !options.Remove("--no-restore");
                    if (options.ContainsKey("--no-build") || (!restore && !build))
                        throw new ArgumentException("Build switches require source input and cannot be combined.");
                    await Workers.WaitAsync(Cancellation.Value);
                    try
                    {
                        var buildInfo = await ProjectBuildCache.ResolveAsync(assembly, options, build, restore, persistent);
                        assembly = buildInfo.TargetPath;
                        report["build"] = new JsonObject
                        {
                            ["mode"] = buildInfo.Mode,
                            ["ms"] = buildInfo.ElapsedMs,
                            ["restoreSkipped"] = buildInfo.RestoreSkipped,
                            ["projectRefsSkipped"] = buildInfo.ProjectRefsSkipped,
                        };
                    }
                    finally
                    {
                        Workers.Release();
                    }
                }
            }
            int jobs = 1;
            if (index < args.Length && args[index] == "--jobs")
            {
                if (++index >= args.Length || !int.TryParse(args[index++], out jobs) || jobs is < 1 or > 8)
                    throw new ArgumentException("--jobs must be between 1 and 8.");
            }
            bool isolate = false, requireReuse = false;
            while (index < args.Length && args[index] is "--isolate" or "--reuse")
            {
                if (args[index++] == "--isolate")
                    isolate = true;
                else
                    requireReuse = true;
            }
            var metadata = reference ? null : MetadataFor(assembly, source, persistent);
            string runtime = metadata?.Runtime ?? "net10.0-windows";
            if (reference)
            {
                if (
                    source == null
                    || index != 2
                    || (args.Length - 2) % 2 != 0
                    || args.Skip(2)
                        .Where((_, i) => i % 2 == 0)
                        .Any(k => k is not ("--mode" or "--output" or "--baseline" or "--diff" or "--max-changed-pixels"))
                )
                    throw new ArgumentException(
                        "Use winforms reference File.cs --output file.png [--baseline before.png --diff delta.png]."
                    );
                var capture = Parse(["render-form", source, "--control", source, .. args[2..]], 2).Single();
                requests.Add(capture);
                report["project"] = assembly;
                report["source"] = source;
            }
            else
            {
                report["runtime"] = runtime;
                report["assembly"] = assembly;
                if (
                    source != null
                    && index < args.Length
                    && args[index] is not ("--form" or "--control" or "--list" or "--all" or "--describe")
                )
                {
                    string shortName = Path.GetFileNameWithoutExtension(source).Split('.')[0];
                    // Most files have one top-level match. Read its name directly
                    // from the PE and let the render worker validate the base type.
                    string[] matches = metadata!.Matches;
                    if (matches.Length != 1)
                    {
                        var catalog = await RenderAsync(runtime, assembly, new Request("", "", 96, 0, 0, "", "system", "list", [], []));
                        matches = catalog["controls"]!
                            .AsArray()
                            .Select(c => c!["type"]!.GetValue<string>())
                            .Where(n => n.Split('.').Last().Equals(shortName, StringComparison.OrdinalIgnoreCase))
                            .ToArray();
                    }
                    if (matches.Length != 1)
                    {
                        string detail = matches.Length > 1 ? $" Candidates: {string.Join(", ", matches)}." : "";
                        throw new ArgumentException($"Cannot infer a unique type from the file name.{detail} Use --list and --control.");
                    }
                    args = [.. args[..index], "--control", matches[0], .. args[index..]];
                }
                if (args[index..] is ["--list"] or ["--describe", _] or ["--all", "--output-dir", _])
                {
                    bool describe = args[index] == "--describe";
                    var query = new Request(
                        describe ? args[index + 1] : "",
                        "",
                        96,
                        0,
                        0,
                        "",
                        "system",
                        describe ? "describe" : "list",
                        [],
                        []
                    );
                    var catalog = await RenderAsync(runtime, assembly, query);
                    report["discovery"] = catalog;
                    if (catalog["loaderErrors"]!.AsArray().Count > 0)
                        success = false;
                    if (args[index] == "--all")
                    {
                        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
                        foreach (var item in catalog["controls"]!.AsArray())
                        {
                            string name = item!["type"]!.GetValue<string>();
                            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !paths.Add(name))
                                throw new ArgumentException($"Cannot create a unique PNG filename for {name}.");
                            string output = Path.GetFullPath(Path.Combine(args[index + 2], name + ".png"));
                            requests.Add(query with { Type = name, Output = output, Mode = "layout" });
                        }
                    }
                }
                else
                    requests = Parse(args, index);
            }
            if (requests.Count > 256)
                throw new ArgumentException("At most 256 images per batch.");
            ValidatePaths(requests);
            Task<JsonObject>? shared = null;
            // Worker policy applies to the whole invocation, never to the control itself.
            foreach (var request in requests)
            {
                isolate |= request.Extras?.Remove("--isolate") == true;
                requireReuse |= request.Extras?.Remove("--reuse") == true;
            }
            if (isolate && requireReuse)
                throw new ArgumentException("Cannot combine --isolate and --reuse.");
            string? sessionKey = null;
            if (persistent && !isolate && jobs == 1 && requests.Count == 1
                && requests[0] is { Mode: "surface" or "designer", Arguments.Count: 0 } candidate
                && candidate.Extras?["--unison-theme"] == null)
            {
                // Key only on process-level worker options; per-frame flags
                // (--inspect, --annotate, --baseline, --diff, --expect) can vary freely.
                sessionKey = new JsonArray(
                    assembly,
                    metadata!.Length,
                    metadata.LastWriteUtcTicks,
                    metadata.Digest,
                    candidate.Type,
                    candidate.Mode,
                    candidate.Culture,
                    candidate.Dpi,
                    candidate.Theme,
                    candidate.Extras?["--native-dpi"]?.GetValue<string>(),
                    candidate.Extras?["--display"]?.GetValue<string>(),
                    candidate.Extras?["--font"]?.GetValue<string>(),
                    candidate.Extras?["--scale"]?.GetValue<string>()
                ).ToJsonString();
            }
            else if (persistent)
                PreviewSession.Clear();
            if (!isolate && jobs == 1 && requests.Count is >= 2 and <= 8 && requests[0].Mode is "surface" or "designer")
            {
                var first = requests[0];
                if (requests.All(r =>
                        r.Type == first.Type
                        && r.Mode == first.Mode
                        && r.Arguments.Count == 0
                        && r.Culture == first.Culture
                        && r.Theme == first.Theme
                        && r.Dpi == first.Dpi
                        && JsonNode.DeepEquals(first.Extras, r.Extras)
                    )
                )
                    shared = RenderAsync(runtime, assembly, first, requests);
            }
            if (requireReuse && shared == null)
                throw new ArgumentException(
                    "--reuse requires 2–8 surface or designer previews of one type with identical options except size, state and output, and --jobs 1."
                );
            report["sharedWorker"] = shared != null;
            using var slots = new SemaphoreSlim(jobs);
            async Task<JsonObject> Capture(Request request, int index)
            {
                JsonObject result = new() { ["form"] = request.Type, ["output"] = request.Output };
                await slots.WaitAsync();
                try
                {
                    if (shared == null)
                        result["render"] = await RenderAsync(runtime, assembly, request, sessionKey: sessionKey);
                    else
                    {
                        var frames = await shared;
                        string key = index.ToString(CultureInfo.InvariantCulture);
                        var frame = frames[key];
                        frames.Remove(key);
                        result["render"] = frame;
                    }
                    result["success"] = true;
                    if (request.Extras?["--expect"] != null)
                        result["expectationsMet"] = result["render"]!["checks"]!.AsArray().All(c => c!["passed"]!.GetValue<bool>());
                    if (request.Extras?["--max-changed-pixels"] is JsonNode threshold)
                        result["withinTolerance"] =
                            result["render"]!["comparison"]!["changedPixels"]!.GetValue<int>()
                            <= int.Parse(threshold.GetValue<string>(), CultureInfo.InvariantCulture);
                }
                catch (Exception error)
                {
                    result["success"] = false;
                    result["error"] = error.Message;
                }
                finally
                {
                    slots.Release();
                }
                return result;
            }
            foreach (var result in await Task.WhenAll(requests.Select(Capture)))
            {
                results.Add((JsonNode)result);
                if (
                    !result["success"]!.GetValue<bool>()
                    || result["withinTolerance"]?.GetValue<bool>() == false
                    || result["expectationsMet"]?.GetValue<bool>() == false
                )
                    success = false;
            }
        }
        catch (Exception error)
        {
            report["error"] = error.Message;
            success = false;
        }
        report["success"] = success;
        return report;
    }

    private static List<Request> Parse(string[] args, int i)
    {
        List<Request> requests = [];
        HashSet<string> outputs = new(StringComparer.OrdinalIgnoreCase);
        if (i == args.Length)
            throw new ArgumentException("Expected --list, --describe, --all or a render target.");
        while (i < args.Length)
        {
            if (args[i++] is not ("--form" or "--control") || i >= args.Length)
                throw new ArgumentException("Expected --form or --control Namespace.Type.");
            string type = args[i++];
            Dictionary<string, string> options = [];
            List<string> settings = [];
            JsonArray expectations = [];
            List<string> arguments = [];
            while (i < args.Length && args[i] is not ("--form" or "--control"))
            {
                string key = args[i++];
                if (key == "--expect" && i < args.Length && args[i].IndexOf('=') > 0)
                {
                    expectations.Add((JsonNode)JsonValue.Create(args[i++])!);
                    continue;
                }
                if (key is "--set" or "--arg" && i < args.Length && args[i].IndexOf('=') > 0)
                {
                    (key == "--set" ? settings : arguments).Add(args[i++]);
                    continue;
                }
                if (key is "--inspect" or "--native-dpi" or "--reuse" or "--isolate")
                {
                    options[key] = "true";
                    continue;
                }
                if (
                    key
                        is not (
                            "--output"
                            or "--dpi"
                            or "--display"
                            or "--width"
                            or "--height"
                            or "--culture"
                            or "--theme"
                            or "--mode"
                            or "--matrix"
                            or "--state"
                            or "--annotate"
                            or "--diff"
                            or "--baseline"
                            or "--max-changed-pixels"
                            or "--scale"
                            or "--font"
                            or "--unison-theme"
                            or "--open"
                        )
                    || i == args.Length
                    || args[i].StartsWith("--", StringComparison.Ordinal)
                    || !options.TryAdd(key, args[i++])
                )
                    throw new ArgumentException($"Unknown, missing or repeated option {key}.");
            }

            int Number(string key, int fallback, int max)
            {
                if (!options.TryGetValue(key, out string? value))
                    return fallback;
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1 || n > max)
                    throw new ArgumentException($"{key} must be between 1 and {max}.");
                return n;
            }

            string output = Path.GetFullPath(options.GetValueOrDefault("--output") ?? throw new ArgumentException("Missing --output."));
            if (!output.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || !outputs.Add(output))
                throw new ArgumentException($"Each form needs a distinct .png output. Check {output}.");
            string theme = options.GetValueOrDefault("--theme", "system");
            if (theme is not ("system" or "classic" or "light" or "dark"))
                throw new ArgumentException("Expected --theme system|classic|light|dark.");
            string mode = options.GetValueOrDefault("--mode", "runtime");
            if (mode is not ("layout" or "runtime" or "designer" or "surface" or "vs"))
                throw new ArgumentException("Expected --mode runtime|layout|designer|surface or use File.cs --mode vs.");
            if (mode is "designer" or "surface" && arguments.Count > 0)
                throw new ArgumentException("Designer mode skips the target constructor and cannot take --arg.");
            var extras = new JsonObject();
            if (expectations.Count > 0)
                extras["--expect"] = expectations;
            // A standalone designer should use the IDE's native metrics by default.
            // Explicit DPI and matrix sweeps keep their simulation semantics.
            if (
                options.ContainsKey("--display") || (mode == "surface" && !options.ContainsKey("--dpi") && !options.ContainsKey("--matrix"))
            )
                options["--native-dpi"] = "true";
            foreach (
                var key in new[]
                {
                    "--inspect",
                    "--annotate",
                    "--diff",
                    "--baseline",
                    "--scale",
                    "--font",
                    "--unison-theme",
                    "--open",
                    "--native-dpi",
                    "--reuse",
                    "--isolate",
                    "--display",
                    "--max-changed-pixels",
                }
            )
                if (options.TryGetValue(key, out var v))
                    extras[key] = key is "--baseline" or "--diff" or "--unison-theme" ? Path.GetFullPath(v) : v;
            if (options.TryGetValue("--scale", out var scale) && (scale != "fixed" || mode is not ("surface" or "designer")))
                throw new ArgumentException("--scale fixed requires designer or surface mode.");
            if (options.TryGetValue("--annotate", out var flags) && flags.Split(',').Any(f => f is not ("names" or "issues" or "bounds")))
                throw new ArgumentException("Expected --annotate bounds,names,issues");
            if (options.ContainsKey("--diff") != options.ContainsKey("--baseline"))
                throw new ArgumentException("Specify both --baseline and --diff.");
            if (options.GetValueOrDefault("--font") == "auto")
                throw new ArgumentException("PNG-based font trials were removed. Omit --font for the default or specify a font and size.");
            if (
                options.TryGetValue("--max-changed-pixels", out var threshold)
                && (!options.ContainsKey("--baseline") || !int.TryParse(threshold, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            )
                throw new ArgumentException("--max-changed-pixels requires a nonnegative integer and --baseline with --diff.");
            if (options.ContainsKey("--open") && mode != "runtime")
                throw new ArgumentException("--open requires runtime mode.");
            if (options.TryGetValue("--state", out var state))
                settings.AddRange(State(JsonNode.Parse(File.ReadAllText(state))!));
            var request = new Request(
                type,
                output,
                Number("--dpi", options.ContainsKey("--native-dpi") ? 0 : 96, 768),
                Number("--width", 0, 16384),
                Number("--height", 0, 16384),
                options.GetValueOrDefault("--culture", CultureInfo.CurrentUICulture.Name),
                theme,
                mode,
                arguments,
                settings,
                extras
            );
            if (options.TryGetValue("--matrix", out var matrix))
                requests.AddRange(Matrix(request, matrix));
            else
                requests.Add(request);
        }
        return requests;
    }

    private static IEnumerable<string> State(JsonNode state) => state.AsObject().Select(kv => kv.Key + "=" + (kv.Value?.ToString() ?? ""));

    private static IEnumerable<Request> Matrix(Request request, string file)
    {
        var matrix = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        if (matrix.Any(kv => kv.Key is not ("dpi" or "themes" or "cultures" or "sizes" or "states")))
            throw new ArgumentException("Unknown matrix axis.");
        IEnumerable<JsonNode?> Axis(string key)
        {
            if (!matrix.TryGetPropertyValue(key, out var node))
                return new JsonNode?[] { null };
            if (node is not JsonArray { Count: > 0 } values || values.Any(value => value == null))
                throw new ArgumentException($"Expected nonempty matrix axis {key}.");
            return values;
        }
        if (request.Extras!.ContainsKey("--baseline"))
            throw new ArgumentException("Compare one matrix output at a time.");
        int index = 0;
        foreach (var dpi in Axis("dpi"))
        foreach (var theme in Axis("themes"))
        foreach (var culture in Axis("cultures"))
        foreach (var size in Axis("sizes"))
        foreach (var state in Axis("states"))
        {
            if (++index > 256)
                throw new ArgumentException("Limit each matrix to 256 previews.");
            if (size != null && (size is not JsonArray { Count: 2 } || size[0]!.GetValue<int>() < 1 || size[1]!.GetValue<int>() < 1))
                throw new ArgumentException("Each size must be [width,height] in pixels.");
            var extras = request.Extras.DeepClone().AsObject();
            string themeName = theme?.GetValue<string>() ?? request.Theme;
            if (themeName.EndsWith(".theme", StringComparison.OrdinalIgnoreCase))
            {
                extras["--unison-theme"] = Path.GetFullPath(themeName, Path.GetDirectoryName(Path.GetFullPath(file))!);
                themeName = "system";
            }
            var r = request with
            {
                Extras = extras,
                Dpi = dpi?.GetValue<int>() ?? request.Dpi,
                Theme = themeName,
                Culture = culture?.GetValue<string>() ?? request.Culture,
                Width = size?[0]?.GetValue<int>() ?? request.Width,
                Height = size?[1]?.GetValue<int>() ?? request.Height,
                Settings = state == null ? request.Settings : [.. request.Settings, .. State(state)],
                Output = request.Output[..^4] + $"-{index:D3}.png",
            };
            if (
                (r.Dpi < 1 && (dpi != null || extras["--native-dpi"] == null))
                || r.Dpi > 768
                || r.Width is < 0 or > 16384
                || r.Height is < 0 or > 16384
                || r.Theme is not ("system" or "classic" or "light" or "dark")
            )
                throw new ArgumentException("Invalid matrix settings.");
            if (index > 256)
                throw new ArgumentException("At most 256 images per batch.");
            yield return r;
        }
    }

    private static IEnumerable<(string, string)> Sidecars(Request r)
    {
        if (r.Extras?["--inspect"] != null || r.Extras?["--annotate"] != null)
            yield return (".layout", r.Output + ".layout.json");
        if (r.Extras?["--annotate"] != null)
            yield return (".overlay", r.Output[..^4] + ".annotated.png");
        if (r.Extras?["--diff"] is JsonNode diff)
            yield return (".diff", diff.GetValue<string>());
    }

    private static void ValidatePaths(List<Request> requests)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var request in requests)
            if (request.Extras?["--baseline"] is JsonNode baseline)
                used.Add(baseline.GetValue<string>());
        foreach (var r in requests)
        foreach (string path in Sidecars(r).Where(x => x.Item1 != ".layout").Select(x => x.Item2).Append(r.Output))
            if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || !used.Add(path))
                throw new ArgumentException($"Expected distinct PNG outputs: {path}");
    }

    private sealed record Metadata(string FullPath, long Length, long LastWriteUtcTicks, string Digest, string? Name, string Runtime, string[] Matches);
    private static Metadata? lastMetadata;

    private static Metadata MetadataFor(string assembly, string? source, bool persistent)
    {
        var shortName = source == null ? null : Path.GetFileNameWithoutExtension(source).Split('.')[0];
        var info = new FileInfo(assembly);
        if (!info.Exists)
            throw new FileNotFoundException(assembly);
        long length = info.Length;
        long writeTicks = info.LastWriteTimeUtc.Ticks;
        if (persistent)
        {
            var cached = Volatile.Read(ref lastMetadata);
            if (
                cached != null
                && cached.Length == length
                && cached.LastWriteUtcTicks == writeTicks
                && cached.Name == shortName
                && string.Equals(cached.FullPath, assembly, StringComparison.OrdinalIgnoreCase)
                && PreviewSession.HasCleanWatcherForDirectory(Path.GetDirectoryName(assembly)!)
            )
                return cached;
        }
        using var stream = new FileStream(assembly, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        string digest = "";
        if (persistent)
        {
            digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
            var cached = Volatile.Read(ref lastMetadata);
            if (cached?.Digest == digest && cached.Name == shortName)
            {
                var updated = cached with { FullPath = assembly, Length = length, LastWriteUtcTicks = writeTicks };
                Volatile.Write(ref lastMetadata, updated);
                return updated;
            }
            stream.Position = 0;
        }
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata)
            throw new ArgumentException("Expected a managed assembly. For modern .NET use the DLL beside the EXE.");
        var metadata = pe.GetMetadataReader();
        var result = new Metadata(assembly, length, writeTicks, digest, shortName, Runtime(metadata), shortName == null ? [] : SourceTypes(metadata, shortName));
        if (persistent)
            Volatile.Write(ref lastMetadata, result);
        return result;
    }

    private static string[] SourceTypes(MetadataReader metadata, string shortName)
    {
        return metadata
            .TypeDefinitions.Select(handle => metadata.GetTypeDefinition(handle))
            .Where(type => !type.IsNested && metadata.GetString(type.Name).Equals(shortName, StringComparison.OrdinalIgnoreCase))
            .Select(type =>
                type.Namespace.IsNil
                    ? metadata.GetString(type.Name)
                    : metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name)
            )
            .ToArray();
    }

    private static string Runtime(MetadataReader metadata)
    {
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference)
                continue;
            var parent = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference)
                continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)parent);
            if (
                !metadata.StringComparer.Equals(type.Name, "TargetFrameworkAttribute")
                || !metadata.StringComparer.Equals(type.Namespace, "System.Runtime.Versioning")
            )
                continue;
            var blob = metadata.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1)
                continue;
            var target = blob.ReadSerializedString();
            if (target?.StartsWith(".NETFramework,", StringComparison.Ordinal) == true)
                return "net48";
            if (target?.StartsWith(".NETCoreApp,", StringComparison.Ordinal) == true)
                return "net10.0-windows";
        }
        return metadata.AssemblyReferences.Any(reference => metadata.GetString(metadata.GetAssemblyReference(reference).Name) == "mscorlib")
            ? "net48"
            : "net10.0-windows";
    }

    private static readonly SemaphoreSlim Workers = new(2, 2);
    private static readonly SemaphoreSlim VisualStudio = new(1, 1);
    internal static readonly AsyncLocal<CancellationToken> Cancellation = new();

    private static async Task<JsonObject> RenderAsync(string runtime, string assembly, Request request, List<Request>? batch = null, string? sessionKey = null)
    {
        bool vs = request.Mode == "vs";
        var token = Cancellation.Value;
        if (vs)
            await VisualStudio.WaitAsync(token);
        try
        {
            await Workers.WaitAsync(token);
            try
            {
                return await RunWorkerAsync(runtime, assembly, request, batch, sessionKey);
            }
            finally
            {
                Workers.Release();
            }
        }
        finally
        {
            if (vs)
                VisualStudio.Release();
        }
    }

    private static async Task<string> DrainStderrAsync(StreamReader reader, Action<string> onStage, CancellationToken token)
    {
        var text = new System.Text.StringBuilder();
        while (await reader.ReadLineAsync(token) is string line)
        {
            if (line.StartsWith("STAGE:", StringComparison.Ordinal))
            {
                onStage(line.Substring(6));
                continue;
            }
            if (text.Length < 65536)
            {
                if (text.Length > 0)
                    text.AppendLine();
                int take = Math.Min(line.Length, 65536 - text.Length);
                text.Append(line, 0, take);
            }
        }
        return text.ToString();
    }

    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken token)
    {
        char[] buffer = new char[4096];
        var text = new System.Text.StringBuilder();
        int n;
        while ((n = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
            if (text.Length < 65536)
                text.Append(buffer, 0, Math.Min(n, 65536 - text.Length));
        return text.ToString();
    }

    private static Process Start(ProcessStartInfo start)
    {
        start.Environment.Remove("UNISON_PASSWORD");
        start.RedirectStandardInput = true;
        var child = Process.Start(start) ?? throw new InvalidOperationException("Failed to start renderer or build.");
        child.StandardInput.Close();
        return child;
    }

    private static async Task<JsonObject> RunWorkerAsync(string runtime, string assembly, Request request, List<Request>? batch, string? sessionKey)
    {
        bool discovery = request.Mode is "list" or "describe" or "displays";
        string directory = discovery ? Path.GetTempPath() : Path.GetDirectoryName(request.Output)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, Path.GetRandomFileName());
        string report = temporary + ".json";
        var extras = request.Extras;
        if (batch != null)
        {
            extras = (JsonObject)extras!.DeepClone();
            extras["--batch"] = temporary + ".batch";
        }
        var executable = runtime == "net48" && request.Extras?["--native-dpi"] != null ? "NativeRenderer.exe" : "FormRenderer.exe";
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "renderer", runtime, executable))
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(assembly)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ArgumentList =
            {
                assembly,
                request.Type,
                temporary,
                request.Dpi.ToString(CultureInfo.InvariantCulture),
                request.Width.ToString(CultureInfo.InvariantCulture),
                request.Height.ToString(CultureInfo.InvariantCulture),
                request.Culture,
                request.Theme,
                report,
                request.Mode,
                request.Arguments.Count.ToString(CultureInfo.InvariantCulture),
                extras?.ToJsonString() ?? "{}",
            },
        };
        if (batch == null)
            foreach (string setting in request.Arguments.Concat(request.Settings))
                start.ArgumentList.Add(setting);
        bool sessionSucceeded = false;
        try
        {
            if (batch != null)
            {
                JsonArray frames = [];
                foreach (var frame in batch)
                {
                    JsonArray settings = [];
                    foreach (var setting in frame.Settings)
                        settings.Add((JsonNode)JsonValue.Create(setting)!);
                    frames.Add(
                        (JsonNode)
                            new JsonObject
                            {
                                ["settings"] = settings,
                                ["width"] = frame.Width,
                                ["height"] = frame.Height,
                            }
                    );
                }
                await File.WriteAllTextAsync(temporary + ".batch", frames.ToJsonString(), Cancellation.Value);
            }
            if (sessionKey != null)
            {
                var frame = await PreviewSession.CaptureAsync(sessionKey, start, report, 1);
                Publish(request, temporary, directory, frame);
                sessionSucceeded = true;
                return frame;
            }
            if (request.Mode != "vs")
                start.Environment["UNISON_PREVIEW_STAGE_STDERR"] = "1";
            using var worker = Start(start);
            using var ownership = RendererJob.Attach(worker);
            int seconds = request.Mode == "vs" ? 150 : 30;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation.Value);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            string? lastStage = null;
            var stdout = worker.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            var stderr = DrainStderrAsync(worker.StandardError, s => Volatile.Write(ref lastStage, s), timeout.Token);
            try
            {
                await worker.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(stdout, stderr);
            }
            catch (OperationCanceledException)
            {
                if (!worker.HasExited)
                {
                    worker.Kill(entireProcessTree: true);
                    await worker.WaitForExitAsync();
                }
                ownership.Dispose();
                string? observedStage = Volatile.Read(ref lastStage);
                string stage = File.Exists(report)
                    ? File.ReadAllText(report)
                    : observedStage != null
                        ? $"Stopped during {observedStage}."
                        : "Check for modal dialogs or blocking initialization.";
                Cancellation.Value.ThrowIfCancellationRequested();
                throw new TimeoutException($"Renderer timed out after {seconds} seconds. {stage}");
            }
            if (batch != null && worker.ExitCode == 0)
            {
                JsonObject reports = new();
                for (int i = 0; i < batch.Count; i++)
                {
                    string key = i.ToString(CultureInfo.InvariantCulture);
                    string path = temporary + "." + key;
                    await using var stream = File.OpenRead(path + ".json");
                    var item = (await JsonNode.ParseAsync(stream, cancellationToken: Cancellation.Value))!.AsObject();
                    if (item.ContainsKey("error"))
                        throw new InvalidOperationException(item["error"]!.ToString());
                    Publish(batch[i], path, directory, item);
                    reports[key] = item;
                }
                return reports;
            }
            if (!File.Exists(report))
                throw new InvalidOperationException($"Renderer exited without a report (0x{worker.ExitCode:X8}). {await stderr}");
            await using var resultStream = File.OpenRead(report);
            var details = (await JsonNode.ParseAsync(resultStream, cancellationToken: Cancellation.Value))!.AsObject();
            if (worker.ExitCode != 0 || details.ContainsKey("error"))
                throw new InvalidOperationException(details["error"]?.ToString() ?? $"Renderer exited with {worker.ExitCode}.");
            if (!discovery)
                Publish(request, temporary, directory, details);
            return details;

            static void Publish(Request request, string temporary, string preparedDir, JsonObject details)
            {
                string outputDir = Path.GetDirectoryName(request.Output)!;
                if (!string.Equals(outputDir, preparedDir, StringComparison.OrdinalIgnoreCase))
                    Directory.CreateDirectory(outputDir);
                foreach (var (suffix, dest) in Sidecars(request))
                {
                    string destDir = Path.GetDirectoryName(dest)!;
                    if (!string.Equals(destDir, outputDir, StringComparison.OrdinalIgnoreCase))
                        Directory.CreateDirectory(destDir);
                    MoveWithRetry(temporary + suffix, dest);
                    details[suffix.Substring(1)] = dest;
                }
                MoveWithRetry(temporary, request.Output);
            }

            static void MoveWithRetry(string source, string destination)
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Move(source, destination, overwrite: true);
                        return;
                    }
                    catch (Exception ex) when (attempt < 5 && ex is UnauthorizedAccessException or IOException)
                    {
                        Thread.Sleep(15 << attempt);
                    }
                }
            }
        }
        finally
        {
            Cleanup(temporary, request, sessionSucceeded);
            if (batch != null)
            {
                File.Delete(temporary + ".batch");
                for (int i = 0; i < batch.Count; i++)
                    Cleanup(temporary + "." + i.ToString(CultureInfo.InvariantCulture), batch[i], false);
            }
            static void Cleanup(string path, Request req, bool skipReport)
            {
                if (!skipReport)
                {
                    File.Delete(path);
                    File.Delete(path + ".json");
                    foreach (var (suffix, _) in Sidecars(req))
                        File.Delete(path + suffix);
                }
            }
        }
    }
}
