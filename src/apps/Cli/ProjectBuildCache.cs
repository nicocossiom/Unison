using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Unison.Cli;

internal static partial class RenderForm
{
    internal sealed record BuildInfo(string TargetPath, string Mode, long ElapsedMs, bool RestoreSkipped, bool ProjectRefsSkipped);

    // Bounded in-memory cache for MSBuild evaluation and incremental build state
    // within a CLI/MCP/--stdin/--watch host process. Never persists to disk.
    private static class ProjectBuildCache
    {
        private const int MaxEntries = 8;

        private static readonly string[] AncestorFiles =
        [
            "Directory.Build.props",
            "Directory.Build.targets",
            "Directory.Packages.props",
            "Directory.Build.rsp",
            "global.json",
            "nuget.config",
            "NuGet.Config",
            "packages.lock.json",
        ];

        private sealed record CacheKey(string ProjectPath, string Framework, string Configuration);

        private readonly record struct FileStamp(string Path, bool Exists, long Length, long LastWriteUtcTicks)
        {
            public static FileStamp Capture(string path)
            {
                try
                {
                    var info = new FileInfo(path);
                    return info.Exists
                        ? new FileStamp(path, true, info.Length, info.LastWriteTimeUtc.Ticks)
                        : new FileStamp(path, false, 0, 0);
                }
                catch (IOException)
                {
                    return new FileStamp(path, false, -1, -1);
                }
                catch (UnauthorizedAccessException)
                {
                    return new FileStamp(path, false, -1, -1);
                }
            }

            public bool MatchesCurrent()
            {
                var current = Capture(Path);
                return Exists == current.Exists && Length == current.Length && LastWriteUtcTicks == current.LastWriteUtcTicks;
            }
        }

        private readonly record struct DirSnapshot(string Root, int FileCount, long Hash)
        {
            public static DirSnapshot Capture(string root)
            {
                if (!Directory.Exists(root))
                    return new DirSnapshot(root, -1, -1);
                int count = 0;
                long hash = 1469598103934665603L;
                void Walk(string dir)
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                    {
                        string name = Path.GetFileName(sub);
                        if (
                            name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                            || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                            || name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                            || name.Equals(".vs", StringComparison.OrdinalIgnoreCase)
                        )
                            continue;
                        // Junctions may point back into this tree. Let MSBuild
                        // decide freshness when traversal cannot be bounded.
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("Cannot snapshot a linked project directory.");
                        Walk(sub);
                    }
                    foreach (var file in Directory.EnumerateFiles(dir))
                    {
                        string ext = Path.GetExtension(file);
                        if (
                            ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".resx", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".props", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".targets", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".config", StringComparison.OrdinalIgnoreCase)
                            || (ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
                                && !file.EndsWith(".layout.json", StringComparison.OrdinalIgnoreCase))
                            || ext.Equals(".settings", StringComparison.OrdinalIgnoreCase)
                        )
                        {
                            var info = new FileInfo(file);
                            count++;
                            long entry = HashCode.Combine(
                                StringComparer.OrdinalIgnoreCase.GetHashCode(file),
                                info.Exists ? info.Length : -1L,
                                info.Exists ? info.LastWriteTimeUtc.Ticks : -1L
                            );
                            hash = unchecked(hash + entry * 1099511628211L);
                        }
                    }
                }
                try
                {
                    Walk(root);
                    return new DirSnapshot(root, count, hash);
                }
                catch (IOException)
                {
                    return new DirSnapshot(root, -1, -1);
                }
                catch (UnauthorizedAccessException)
                {
                    return new DirSnapshot(root, -1, -1);
                }
            }

            public bool MatchesCurrent()
            {
                if (FileCount < 0)
                    return false;
                var current = Capture(Root);
                return FileCount == current.FileCount && Hash == current.Hash;
            }
        }

        private sealed class CacheEntry
        {
            public required string TargetPath { get; init; }
            public required string? AssetsFile { get; init; }
            public required FileStamp TargetStamp { get; init; }
            public required FileStamp? AssetsStamp { get; init; }
            public required FileStamp[] RestoreInputs { get; init; }
            public required FileStamp[] BuildInputs { get; init; }
            public required FileStamp[] SatelliteOutputs { get; init; }
            public required DirSnapshot ProjectDir { get; init; }
            public required DirSnapshot[] RefProjectDirs { get; init; }
            public required bool TrackedAllRefs { get; init; }
            public required bool HasProjectRefs { get; init; }
            public required bool BuiltSuccessfully { get; init; }
            public long LastUsedTicks { get; set; }
        }

        private static readonly object Gate = new();
        private static readonly Dictionary<CacheKey, CacheEntry> Entries = new();

        internal static void Clear()
        {
            lock (Gate)
                Entries.Clear();
        }

        internal static async Task<BuildInfo> ResolveAsync(
            string projectPath,
            Dictionary<string, string> options,
            bool build,
            bool restore,
            bool persistent
        )
        {
            var sw = Stopwatch.StartNew();
            string fullProject = Path.GetFullPath(projectPath);
            string framework = options.GetValueOrDefault("--framework", "");
            string configuration = options.GetValueOrDefault("--configuration", "");
            var key = new CacheKey(fullProject.ToUpperInvariant(), framework, configuration);

            foreach (var (optKey, optValue) in options)
            {
                if (optValue.Length == 0 || optValue.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or ' ')))
                    throw new ArgumentException($"Invalid {optKey}.");
            }

            CacheEntry? cached = null;
            lock (Gate)
            {
                if (Entries.TryGetValue(key, out cached))
                    cached.LastUsedTicks = Stopwatch.GetTimestamp();
            }

            // Evaluation-only (--no-build or .csproj input): reuse cached TargetPath if project/imports are unchanged.
            if (!build)
            {
                if (
                    cached != null
                    && File.Exists(cached.TargetPath)
                    && AllMatch(cached.RestoreInputs)
                )
                {
                    sw.Stop();
                    return new BuildInfo(cached.TargetPath, "eval-cached", sw.ElapsedMilliseconds, RestoreSkipped: true, ProjectRefsSkipped: true);
                }
                var eval = await RunMsBuildAsync(fullProject, options, build: false, restore: false, skipProjectRefs: false);
                if (persistent)
                    StoreEntry(key, fullProject, eval, builtSuccessfully: false);
                sw.Stop();
                return new BuildInfo(eval.TargetPath, "eval", sw.ElapsedMilliseconds, RestoreSkipped: true, ProjectRefsSkipped: true);
            }

            // Fast path 1 (persistent sessions): if nothing affecting restore, project refs, or build inputs changed
            // and outputs match their recorded stamps, skip MSBuild entirely.
            if (
                persistent
                && cached is { BuiltSuccessfully: true, TrackedAllRefs: true }
                && cached.TargetStamp.MatchesCurrent()
                && (cached.AssetsStamp == null || (cached.AssetsStamp.Value.Exists && cached.AssetsStamp.Value.MatchesCurrent()))
                && AllMatch(cached.SatelliteOutputs)
                && AllMatch(cached.RestoreInputs)
                && AllMatch(cached.BuildInputs)
                && cached.ProjectDir.MatchesCurrent()
                && AllDirsMatch(cached.RefProjectDirs)
            )
            {
                sw.Stop();
                return new BuildInfo(cached.TargetPath, "up-to-date", sw.ElapsedMilliseconds, RestoreSkipped: true, ProjectRefsSkipped: true);
            }

            // Determine if NuGet restore can safely be skipped.
            bool canSkipRestore = !restore;
            if (!canSkipRestore)
            {
                if (
                    cached != null
                    && cached.AssetsStamp is { Exists: true } assetsStamp
                    && assetsStamp.MatchesCurrent()
                    && AllMatch(cached.RestoreInputs)
                )
                    canSkipRestore = true;
                else if (cached == null)
                    canSkipRestore = CanSkipRestoreCold(fullProject);
            }

            // Determine if ProjectReference builds can safely be skipped (only when we previously built them
            // in this host and verified every transitive project reference directory is unchanged).
            bool canSkipProjectRefs =
                cached is { BuiltSuccessfully: true, TrackedAllRefs: true, HasProjectRefs: true }
                && canSkipRestore
                && AllMatch(cached.SatelliteOutputs)
                && AllMatch(cached.RestoreInputs)
                && AllDirsMatch(cached.RefProjectDirs);

            try
            {
                // Loaded dependency and satellite DLLs can be locked until the
                // idle worker exits. Release them before MSBuild copies outputs.
                // Unchanged requests have already returned above.
                if (persistent)
                    PreviewSession.Clear();
                // A save during compilation must not pair the new input stamps
                // with a DLL produced from the previous source.
                var before = persistent ? SnapshotProjects(fullProject) : null;
                MsBuildResult result;
                bool didRestore = false;
                if (!canSkipRestore)
                {
                    // When --framework is specified, restore WITHOUT -p:TargetFramework so multi-targeted
                    // projects and netstandard2.0 ProjectReferences keep all targets in project.assets.json.
                    if (framework.Length > 0)
                    {
                        await RunRestoreOnlyAsync(fullProject, configuration);
                        result = await RunMsBuildAsync(fullProject, options, build: true, restore: false, skipProjectRefs: false);
                    }
                    else
                        result = await RunMsBuildAsync(fullProject, options, build: true, restore: true, skipProjectRefs: false);
                    didRestore = true;
                }
                else
                {
                    try
                    {
                        result = await RunMsBuildAsync(fullProject, options, build: true, restore: false, skipProjectRefs: canSkipProjectRefs);
                    }
                    catch (InvalidOperationException ex) when (restore && LooksLikeMissingRestore(ex.Message))
                    {
                        // Assets file was missing the target framework or out of date; fall back to full restore + build.
                        if (framework.Length > 0)
                        {
                            await RunRestoreOnlyAsync(fullProject, configuration);
                            result = await RunMsBuildAsync(fullProject, options, build: true, restore: false, skipProjectRefs: false);
                        }
                        else
                            result = await RunMsBuildAsync(fullProject, options, build: true, restore: true, skipProjectRefs: false);
                        didRestore = true;
                        canSkipProjectRefs = false;
                    }
                }

                if (before != null)
                    StoreEntry(key, fullProject, result, builtSuccessfully: true, before);
                sw.Stop();
                return new BuildInfo(
                    result.TargetPath,
                    didRestore ? "restore-build" : "incremental",
                    sw.ElapsedMilliseconds,
                    RestoreSkipped: !didRestore,
                    ProjectRefsSkipped: canSkipProjectRefs
                );
            }
            catch
            {
                // Never keep stale cache state after a build failure or cancellation.
                lock (Gate)
                    Entries.Remove(key);
                throw;
            }
        }

        private static bool LooksLikeMissingRestore(string message) =>
            message.Contains("NETSDK1004", StringComparison.OrdinalIgnoreCase)
            || message.Contains("NETSDK1005", StringComparison.OrdinalIgnoreCase)
            || message.Contains("NETSDK1064", StringComparison.OrdinalIgnoreCase)
            || message.Contains("NETSDK1047", StringComparison.OrdinalIgnoreCase)
            || message.Contains("project.assets.json", StringComparison.OrdinalIgnoreCase);

        // Conservative cold check for single-shot CLI calls: skip -restore only when
        // obj/project.assets.json already exists and is strictly newer than the project,
        // ancestor build/package files, and all statically resolved transitive ProjectReferences.
        private static bool CanSkipRestoreCold(string fullProject)
        {
            string projectDir = Path.GetDirectoryName(fullProject)!;
            string assetsPath = Path.Combine(projectDir, "obj", "project.assets.json");
            var assetsInfo = new FileInfo(assetsPath);
            if (!assetsInfo.Exists || assetsInfo.Length == 0)
                return false;
            long assetsTicks = assetsInfo.LastWriteTimeUtc.Ticks;

            var (refProjects, allResolved) = CollectTransitiveProjectRefs(fullProject);
            if (!allResolved)
                return false;

            foreach (string proj in refProjects.Prepend(fullProject))
            {
                var pInfo = new FileInfo(proj);
                if (!pInfo.Exists || pInfo.LastWriteTimeUtc.Ticks >= assetsTicks)
                    return false;
                string refAssets = Path.Combine(Path.GetDirectoryName(proj)!, "obj", "project.assets.json");
                var raInfo = new FileInfo(refAssets);
                if (!raInfo.Exists || raInfo.Length == 0 || pInfo.LastWriteTimeUtc.Ticks >= raInfo.LastWriteTimeUtc.Ticks)
                    return false;
                foreach (var ancestor in EnumerateAncestorFiles(Path.GetDirectoryName(proj)!))
                {
                    var aInfo = new FileInfo(ancestor);
                    if (aInfo.Exists && aInfo.LastWriteTimeUtc.Ticks >= assetsTicks)
                        return false;
                }
            }
            return true;
        }

        private static (List<string> Projects, bool AllResolved) CollectTransitiveProjectRefs(string rootProject)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(rootProject) };
            var result = new List<string>();
            var queue = new Queue<string>();
            queue.Enqueue(Path.GetFullPath(rootProject));
            bool allResolved = true;

            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                string dir = Path.GetDirectoryName(current)!;
                try
                {
                    var doc = XDocument.Load(current);
                    foreach (var elem in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
                    {
                        string? include = elem.Attribute("Include")?.Value;
                        if (string.IsNullOrWhiteSpace(include) || include.Contains("$(") || include.Contains("@("))
                        {
                            allResolved = false;
                            continue;
                        }
                        string refPath = Path.GetFullPath(Path.Combine(dir, include.Replace('\\', Path.DirectorySeparatorChar)));
                        if (!File.Exists(refPath))
                        {
                            allResolved = false;
                            continue;
                        }
                        if (visited.Add(refPath))
                        {
                            result.Add(refPath);
                            queue.Enqueue(refPath);
                        }
                    }
                }
                catch
                {
                    allResolved = false;
                }
            }
            return (result, allResolved);
        }

        private static IEnumerable<string> EnumerateAncestorFiles(string startDir)
        {
            var dir = new DirectoryInfo(startDir);
            while (dir != null)
            {
                foreach (string name in AncestorFiles)
                    yield return Path.Combine(dir.FullName, name);
                dir = dir.Parent;
            }
        }

        private static DirSnapshot[] SnapshotProjects(string project) =>
            CollectTransitiveProjectRefs(project).Projects.Prepend(project)
                .Select(p => DirSnapshot.Capture(Path.GetDirectoryName(p)!)).ToArray();

        private static void StoreEntry(CacheKey key, string fullProject, MsBuildResult result, bool builtSuccessfully, DirSnapshot[]? before = null)
        {
            var (refProjects, allResolved) = CollectTransitiveProjectRefs(fullProject);
            // Also verify MSBuild's own ProjectReference items are covered.
            foreach (string msbRef in result.ProjectReferences)
            {
                if (!refProjects.Contains(msbRef, StringComparer.OrdinalIgnoreCase))
                {
                    allResolved = false;
                    refProjects.Add(msbRef);
                }
            }

            var restoreSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fullProject };
            foreach (string p in refProjects)
                restoreSet.Add(p);
            foreach (string p in refProjects.Prepend(fullProject))
                foreach (string a in EnumerateAncestorFiles(Path.GetDirectoryName(p)!))
                    restoreSet.Add(a);
            string objDir = Path.Combine(Path.GetDirectoryName(fullProject)!, "obj") + Path.DirectorySeparatorChar;
            foreach (string imported in result.AllProjects)
            {
                if (string.IsNullOrWhiteSpace(imported))
                    continue;
                // Skip SDK/NuGet global cache files and generated obj/*.g.props files that restore writes.
                if (
                    imported.StartsWith(objDir, StringComparison.OrdinalIgnoreCase)
                    || imported.Contains($"{Path.DirectorySeparatorChar}dotnet{Path.DirectorySeparatorChar}sdk{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                    || imported.Contains($"{Path.DirectorySeparatorChar}.nuget{Path.DirectorySeparatorChar}packages{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                )
                    continue;
                restoreSet.Add(imported);
            }

            var buildSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in result.CompileFiles)
                buildSet.Add(f);
            foreach (string f in result.EmbeddedResources)
                buildSet.Add(f);
            foreach (string f in result.AdditionalFiles)
                buildSet.Add(f);
            foreach (string f in result.ReferenceHints)
                buildSet.Add(f);

            var outputs = new List<FileStamp>();
            string? outDir = Path.GetDirectoryName(result.TargetPath);
            string stem = Path.GetFileNameWithoutExtension(result.TargetPath);
            if (outDir != null && Directory.Exists(outDir))
            {
                try
                {
                    foreach (string dll in Directory.EnumerateFiles(outDir, "*.dll", SearchOption.TopDirectoryOnly))
                        outputs.Add(FileStamp.Capture(dll));
                    foreach (string sat in Directory.EnumerateFiles(outDir, stem + ".resources.dll",
                        new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                        outputs.Add(FileStamp.Capture(sat));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            var entry = new CacheEntry
            {
                TargetPath = result.TargetPath,
                AssetsFile = result.ProjectAssetsFile,
                TargetStamp = FileStamp.Capture(result.TargetPath),
                AssetsStamp = string.IsNullOrEmpty(result.ProjectAssetsFile) ? null : FileStamp.Capture(result.ProjectAssetsFile),
                RestoreInputs = restoreSet.Select(FileStamp.Capture).ToArray(),
                BuildInputs = buildSet.Select(FileStamp.Capture).ToArray(),
                SatelliteOutputs = outputs.ToArray(),
                ProjectDir = DirSnapshot.Capture(Path.GetDirectoryName(fullProject)!),
                RefProjectDirs = refProjects.Select(p => DirSnapshot.Capture(Path.GetDirectoryName(p)!)).ToArray(),
                TrackedAllRefs = allResolved,
                HasProjectRefs = refProjects.Count > 0,
                BuiltSuccessfully = builtSuccessfully,
                LastUsedTicks = Stopwatch.GetTimestamp(),
            };

            lock (Gate)
            {
                if (before != null && !before.SequenceEqual(entry.RefProjectDirs.Prepend(entry.ProjectDir)))
                {
                    Entries.Remove(key);
                    return;
                }
                if (!Entries.ContainsKey(key) && Entries.Count >= MaxEntries)
                {
                    var oldest = Entries.OrderBy(kv => kv.Value.LastUsedTicks).First().Key;
                    Entries.Remove(oldest);
                }
                Entries[key] = entry;
            }
        }

        private static bool AllMatch(FileStamp[] stamps)
        {
            for (int i = 0; i < stamps.Length; i++)
                if (!stamps[i].MatchesCurrent())
                    return false;
            return true;
        }

        private static bool AllDirsMatch(DirSnapshot[] dirs)
        {
            for (int i = 0; i < dirs.Length; i++)
                if (!dirs[i].MatchesCurrent())
                    return false;
            return true;
        }

        private sealed record MsBuildResult(
            string TargetPath,
            string? ProjectAssetsFile,
            string[] AllProjects,
            string[] CompileFiles,
            string[] EmbeddedResources,
            string[] AdditionalFiles,
            string[] ProjectReferences,
            string[] ReferenceHints
        );

        private static async Task RunRestoreOnlyAsync(string fullProject, string configuration)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = Path.GetDirectoryName(fullProject)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                ArgumentList = { "msbuild", fullProject, "-nologo", "-nr:false", "-target:Restore", "-verbosity:quiet" },
            };
            if (configuration.Length > 0)
                start.ArgumentList.Add($"-p:Configuration={configuration}");

            using var process = Start(start);
            var output = DrainAsync(process.StandardOutput, Cancellation.Value);
            var errors = DrainAsync(process.StandardError, Cancellation.Value);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation.Value);
            timeout.CancelAfter(TimeSpan.FromSeconds(180));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(true);
                Cancellation.Value.ThrowIfCancellationRequested();
                throw new TimeoutException("MSBuild restore timed out.");
            }
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{await errors} {await output}");
            await Task.WhenAll(output, errors);
        }

        private static async Task<MsBuildResult> RunMsBuildAsync(
            string fullProject,
            Dictionary<string, string> options,
            bool build,
            bool restore,
            bool skipProjectRefs
        )
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = Path.GetDirectoryName(fullProject)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                ArgumentList =
                {
                    "msbuild",
                    fullProject,
                    "-nologo",
                    "-nr:false",
                    "-getProperty:TargetPath,TargetFrameworks,ProjectAssetsFile,MSBuildAllProjects",
                    "-getItem:Compile,EmbeddedResource,AdditionalFiles,ProjectReference,Reference",
                },
            };
            foreach (var (key, value) in options)
                start.ArgumentList.Add($"-p:{(key == "--framework" ? "TargetFramework" : "Configuration")}={value}");
            if (build)
            {
                if (restore)
                    start.ArgumentList.Add("-restore");
                if (skipProjectRefs)
                    start.ArgumentList.Add("-p:BuildProjectReferences=false");
                start.ArgumentList.Add("-p:EnableSourceControlManagerQueries=false");
                start.ArgumentList.Add("-target:Build");
                start.ArgumentList.Add("-verbosity:quiet");
            }
            string resultPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            start.ArgumentList.Add("-getResultOutputFile:" + resultPath);
            try
            {
                using var process = Start(start);
                var output = DrainAsync(process.StandardOutput, Cancellation.Value);
                var errors = DrainAsync(process.StandardError, Cancellation.Value);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation.Value);
                timeout.CancelAfter(TimeSpan.FromSeconds(build ? 180 : 30));
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    process.Kill(true);
                    Cancellation.Value.ThrowIfCancellationRequested();
                    throw new TimeoutException("MSBuild project evaluation timed out.");
                }
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"{await errors} {await output}");
                await Task.WhenAll(output, errors);
                if (!File.Exists(resultPath))
                    throw new InvalidOperationException($"MSBuild did not return TargetPath. {await output}");
                var root = JsonNode.Parse(await File.ReadAllTextAsync(resultPath))!;
                var properties = root["Properties"]!;
                string target = properties["TargetPath"]!.ToString();
                if (target.Length == 0)
                    throw new ArgumentException($"Select --framework from {properties["TargetFrameworks"]} or supply a built assembly.");
                if (!File.Exists(target))
                    throw new FileNotFoundException($"Build the project first. Expected {target}.");

                string? assetsFile = properties["ProjectAssetsFile"]?.ToString();
                if (string.IsNullOrWhiteSpace(assetsFile))
                    assetsFile = null;
                string[] allProjects = (properties["MSBuildAllProjects"]?.ToString() ?? "")
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                var items = root["Items"];
                static string[] ExtractFullPaths(JsonNode? itemsNode, string itemName)
                {
                    if (itemsNode?[itemName] is not JsonArray arr)
                        return [];
                    var paths = new List<string>(arr.Count);
                    foreach (var item in arr)
                    {
                        string? p = item?["FullPath"]?.ToString();
                        if (!string.IsNullOrEmpty(p))
                            paths.Add(p);
                    }
                    return paths.ToArray();
                }

                var refHints = new List<string>();
                if (items?["Reference"] is JsonArray refArr)
                {
                    string projDir = Path.GetDirectoryName(fullProject)!;
                    foreach (var item in refArr)
                    {
                        string? hint = item?["HintPath"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(hint))
                            refHints.Add(Path.GetFullPath(Path.Combine(projDir, hint.Replace('\\', Path.DirectorySeparatorChar))));
                    }
                }

                return new MsBuildResult(
                    target,
                    assetsFile,
                    allProjects,
                    ExtractFullPaths(items, "Compile"),
                    ExtractFullPaths(items, "EmbeddedResource"),
                    ExtractFullPaths(items, "AdditionalFiles"),
                    ExtractFullPaths(items, "ProjectReference"),
                    refHints.ToArray()
                );
            }
            finally
            {
                File.Delete(resultPath);
            }
        }
    }
}
