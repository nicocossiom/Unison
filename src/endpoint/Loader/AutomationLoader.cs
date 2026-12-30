using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
#if !NET48
using System.Runtime.Loader;
#endif

namespace Unison.Loader;

public sealed class AutomationLoaderOptions
{
    public string? AppName { get; set; }
    public string RuntimeDirectory { get; set; } = "Automation";
    public Action<Exception>? OnError { get; set; }
}

public static class AutomationLoader
{
    private const string Runtime = "Unison.Runtime.WinForms";
    private static readonly object Gate = new();
    private static bool started;

    public static bool TryStart() => TryStart(new AutomationLoaderOptions());
    public static bool TryStart(string appName) => TryStart(new AutomationLoaderOptions { AppName = appName });

    public static bool TryStart(AutomationLoaderOptions options)
    {
        try
        {
            lock (Gate)
            {
                if (started)
                    return true;

                string path = options.RuntimeDirectory;
                if (Path.IsPathRooted(path) && (Path.GetPathRoot(path)?.Length ?? 0) < 3)
                    throw new ArgumentException("Use an absolute or application-relative runtime directory.");

                string directory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
                string entry = Path.Combine(directory, Runtime + ".dll");
                if (!Directory.Exists(directory))
                    return false;

                // Check the whole distribution before the endpoint installs deferred UI callbacks.
                var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in File.ReadAllLines(Path.Combine(directory, "runtime.sha256")))
                {
                    string file = line.Substring(66);
                    if (!IsLeaf(file) || !files.Add(file))
                        throw new InvalidDataException("Invalid runtime manifest.");
                    using var stream = File.OpenRead(Path.Combine(directory, file));
                    using var hash = SHA256.Create();
                    if (BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "") != line.Substring(0, 64))
                        throw new InvalidDataException("Damaged automation runtime file: " + file);
                }

                if (!files.Contains(Runtime + ".dll"))
                    throw new InvalidDataException("Missing runtime entry in manifest.");

#if NET48
                Assembly? Resolve(object sender, ResolveEventArgs args)
                {
                    Assembly? owner = args.RequestingAssembly;
                    // The Framework JIT can omit RequestingAssembly for indirect references.
                    // Only accept the first caller outside the CLR and this loader.
                    if (owner == null)
                    {
                        foreach (var frame in new System.Diagnostics.StackTrace().GetFrames() ?? [])
                        {
                            owner = frame.GetMethod()?.Module.Assembly;
                            if (owner != typeof(object).Assembly && owner != typeof(AutomationLoader).Assembly)
                                break;
                        }
                    }
                    if (owner == null || owner.IsDynamic ||
                        !string.Equals(Path.GetDirectoryName(owner.Location), Path.GetDirectoryName(entry), StringComparison.OrdinalIgnoreCase))
                        return null;
                    string? dependency = Dependency(directory, files, new AssemblyName(args.Name));
                    return dependency == null ? null : Assembly.LoadFrom(dependency);
                }

                AppDomain.CurrentDomain.AssemblyResolve += Resolve;
                try
                {
                    Start(Assembly.LoadFile(entry), options.AppName);
                }
                catch
                {
                    AppDomain.CurrentDomain.AssemblyResolve -= Resolve;
                    throw;
                }
#else
                Start(new RuntimeContext(directory, files).LoadFromAssemblyPath(entry), options.AppName);
#endif
                return started = true;
            }
        }
        catch (Exception error)
        {
            try
            {
                options?.OnError?.Invoke(error is TargetInvocationException { InnerException: { } cause } ? cause : error);
            }
            catch { /* Diagnostics must never prevent application startup. */ }
            return false;
        }
    }

    private static void Start(Assembly assembly, string? appName)
    {
        Type type = assembly.GetType(Runtime + ".Bootstrap", true)!;
        MethodInfo? method = type.GetMethod("Start", BindingFlags.Public | BindingFlags.Static, null, [typeof(string)], null);
        if (method?.ReturnType != typeof(bool) || method.Invoke(null, [appName]) is not true)
            throw new InvalidOperationException("The automation runtime did not start.");
    }

    private static bool IsLeaf(string name) =>
        name.Length > 0 && name != "." && name != ".." && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static string? Dependency(string directory, HashSet<string> files, AssemblyName requested)
    {
        if (requested.Name is not { } name || !IsLeaf(name) || !string.IsNullOrEmpty(requested.CultureName))
            return null;
        string path = Path.Combine(directory, name + ".dll");
        if (!files.Contains(name + ".dll") || !File.Exists(path))
            return null;
        AssemblyName found = AssemblyName.GetAssemblyName(path);
        // NuGet unifies transitive versions. Only redirect upwards within the same signing identity.
        return string.Equals(name, found.Name, StringComparison.OrdinalIgnoreCase)
            && BitConverter.ToString(requested.GetPublicKeyToken() ?? []) == BitConverter.ToString(found.GetPublicKeyToken() ?? [])
            && found.Version >= requested.Version ? path : null;
    }

#if !NET48
    private sealed class RuntimeContext(string directory, HashSet<string> files) : AssemblyLoadContext
    {
        protected override Assembly? Load(AssemblyName name) =>
            Dependency(directory, files, name) is { } path ? LoadFromAssemblyPath(path) : null;
    }
#endif
}
