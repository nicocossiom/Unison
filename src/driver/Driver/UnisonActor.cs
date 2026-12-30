using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Driver;

public sealed class UnisonActor
{
    private readonly CancellationToken _token;
    private readonly Dictionary<string, Task<string>> _roots = new(StringComparer.OrdinalIgnoreCase);
    public Computer Computer { get; }

    internal UnisonActor(Computer computer, CancellationToken token) => (Computer, _token) = (computer, token);

    /// <summary>Reuse this actor's files within the test attempt. Reset selects a fresh copy for future launches.</summary>
    public Task<string> DirectoryAsync(string app, bool reset = false)
    {
        _token.ThrowIfCancellationRequested();
        lock (_roots)
        {
            if (reset || !_roots.TryGetValue(app, out Task<string>? root))
                _roots[app] = root = CopyAsync(app);
            return root;
        }
    }

    private async Task<string> CopyAsync(string name)
    {
        PreparedSuite suite = PreparedSuite.Current.Value ?? throw new InvalidOperationException("No prepared suite.");
        PreparedApp app = suite.Find(name) ?? throw new ArgumentException($"No prepared app {name}.");
        if (Computer.Host is { } host)
            return await host.CreateInstanceAsync(app.Name, app.Executable, _token).ConfigureAwait(false);
        TemporaryFolder instance = new();
        lock (Computer.Instances)
            Computer.Instances.Add(instance);
        UnisonAppContext copy = new(suite.Root, instance.Path, "", "", null, _token);
        copy.CopyDirectory(suite.Folder(app.Name));
        return instance.Path;
    }

    public async Task<AutomatedApp> LaunchAsync(string app, LaunchOptions? options = null, bool reset = false)
    {
        string root = await DirectoryAsync(app, reset).ConfigureAwait(false);
        PreparedApp info = PreparedSuite.Current.Value!.Find(app)!;
        string PathOnComputer(string path) =>
            Computer.Host == null ? PreparedSuite.Inside(root, path) : root + "\\" + path.Replace('/', '\\');
        options ??= new();
        return await Computer
            .LaunchAsync(
                PathOnComputer(info.Executable),
                options with
                {
                    WorkingDirectory = options.WorkingDirectory ?? PathOnComputer(info.WorkingDirectory),
                },
                _token
            )
            .ConfigureAwait(false);
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class UnisonPrepareComputerAttribute(params string[] dependencies) : Attribute
{
    public string[] Dependencies { get; } = dependencies;
}

public sealed class UnisonComputerContext
{
    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly AutomationSession _session;
    public Computer Computer { get; }
    public CancellationToken Cancellation { get; }

    public string Dependency(string name) => _files[name];

    public void Log(string message) => _session.Note($"{Computer.Name}: {message}");

    private UnisonComputerContext(Computer computer, AutomationSession session, CancellationToken cancellation) =>
        (Computer, _session, Cancellation) = (computer, session, cancellation);

    internal static async Task InitializeAsync(
        Assembly assembly,
        IEnumerable<string> addresses,
        Func<string, CancellationToken, Task<Computer>> connect,
        AutomationSession session,
        CancellationToken token
    )
    {
        var hooks = PreparedSuite.Hooks<UnisonPrepareComputerAttribute>(assembly, typeof(UnisonComputerContext)).ToList();
        if (hooks.Count == 0)
            return;
        PreparedSuite suite =
            PreparedSuite.Current.Value ?? throw new InvalidOperationException("Computer setup requires a prepared suite.");
        foreach (string address in addresses.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Computer computer = await connect(address, token).ConfigureAwait(false);
            UnisonComputerContext context = new(computer, session, token);
            if (computer.Host is { } host)
                await host.SetupCacheAsync("", "", null, token).ConfigureAwait(false);
            else if (Environment.GetEnvironmentVariable("UNISON_ALLOW_COMPUTER_SETUP") != "1")
                throw new UnauthorizedAccessException("Local setup requires UNISON_ALLOW_COMPUTER_SETUP=1.");
            foreach (PreparedDependency dependency in suite.Dependencies)
            {
                string file = PreparedSuite.Inside(suite.Root, "dependencies/" + dependency.Name);
                if (computer.Host is { } remote)
                {
                    string cached = await remote.SetupCacheAsync(dependency.Name, dependency.Sha256, null, token);
                    if (cached.Length == 0)
                    {
                        string upload = Guid.NewGuid().ToString("N");
                        using Stream content = File.OpenRead(file);
                        await computer.WriteFileAsync("setup/" + upload, content, token);
                        cached = await remote.SetupCacheAsync(dependency.Name, dependency.Sha256, upload, token);
                    }
                    file = cached;
                }
                context._files.Add(dependency.Name, file);
            }
            foreach (MethodInfo method in hooks)
            {
                token.ThrowIfCancellationRequested();
                context.Log($"Running {method.DeclaringType?.Name}.{method.Name}");
                await method.CreateDelegate<Func<UnisonComputerContext, Task>>()(context).ConfigureAwait(false);
            }
        }
    }
}
