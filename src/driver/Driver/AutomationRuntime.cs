using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading.Tasks;

namespace Unison.Driver;

public sealed partial class UnisonAppContext
{
    private static readonly HttpClient Downloads = new();
    private const string RuntimeVersion = "0.1.0";

    /// <summary>Stage the pinned WinForms runtime beside the selected Loader-enabled executable.</summary>
    public async Task IncludeAutomationDependenciesAsync()
    {
        Cancellation.ThrowIfCancellationRequested();
        var (framework, hash, destination) = ResolveAutomationRuntime();
        await InstallRuntimeAsync(framework, hash, destination);
    }

    internal (string Framework, string Hash, string Destination) ResolveAutomationRuntime()
    {
        if (string.IsNullOrWhiteSpace(Executable))
            throw new InvalidOperationException("Set Executable before including automation dependencies.");
        string file = PreparedSuite.Inside(Root, Executable);
        if (!File.Exists(file))
            throw new FileNotFoundException("Stage the selected executable before including automation dependencies.", file);
        if (!executableFrameworks.TryGetValue(file, out string? target))
            target = Framework ?? throw new InvalidOperationException($"Set Framework for the copied executable '{Executable}'.");

        string destination = Path.GetRelativePath(Root, Path.GetDirectoryName(file)!);
        // SHA-256 values from deploy/pack-runtime.ps1, updated together with RuntimeVersion.
        return target.ToLowerInvariant() switch
        {
            "v4.8" or "net48" => ("net48", "ADCEE2DF59E0B8F173062CFD533F25C6386DB874D12C76D3026548F2CCE0EFA5", destination),
            "net10.0-windows" => ("net10.0-windows", "6170B55BA41F2BCEB115B2699C58C2A6B8EFC1F800E2508677B3659477289FAF", destination),
            _ => throw new NotSupportedException($"No WinForms automation runtime for '{target}' ({Executable})."),
        };
    }

    /// <summary>Install the pinned Loader distribution beside an executable. Source is a ZIP, directory or HTTPS URL.</summary>
    public async Task InstallRuntimeAsync(string framework, string sha256, string destination = ".", string? source = null)
    {
        if (framework is not ("net48" or "net10.0-windows"))
            throw new ArgumentException("Expected net48 or net10.0-windows.", nameof(framework));
        string hash = Convert.ToHexString(Convert.FromHexString(sha256));
        if (hash.Length != 64)
            throw new ArgumentException("Expected SHA-256.", nameof(sha256));
        string name = $"Unison.Runtime.WinForms.{RuntimeVersion}.{framework}.zip";
        string cache = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Unison",
            "Automation",
            "runtime",
            hash
        );
        Directory.CreateDirectory(cache);
        string file = Path.Combine(cache, name);
        Cancellation.ThrowIfCancellationRequested();
        if (!File.Exists(file) || PreparedSuite.Digest(file) != hash)
        {
            source ??=
                Environment.GetEnvironmentVariable("UNISON_RUNTIME_SOURCE")
                ?? throw new InvalidOperationException("Set UNISON_RUNTIME_SOURCE or specify the trusted ZIP source.");
            string temp = Path.Combine(cache, Guid.NewGuid().ToString("N"));
            try
            {
                if (Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) && !uri.IsFile)
                {
                    if (uri.Scheme != Uri.UriSchemeHttps)
                        throw new ArgumentException("Runtime downloads require HTTPS.");
                    using Stream input = await Downloads.GetStreamAsync(
                        uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                            ? uri
                            : new Uri(source.TrimEnd('/') + "/" + name),
                        Cancellation
                    );
                    using Stream output = File.Create(temp);
                    await input.CopyToAsync(output, Cancellation);
                }
                else
                {
                    string path = Path.GetFullPath(source, ProjectDirectory);
                    File.Copy(Directory.Exists(path) ? Path.Combine(path, name) : path, temp);
                }
                if (PreparedSuite.Digest(temp) != hash)
                    throw new InvalidDataException($"Wrong SHA-256 for {name}.");
                File.Move(temp, file, true);
            }
            finally
            {
                File.Delete(temp);
            }
        }
        using TemporaryFolder extracted = new();
        using ZipArchive archive = ZipFile.OpenRead(file);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            Cancellation.ThrowIfCancellationRequested();
            string path = entry.FullName.Replace('\\', '/');
            if (!path.StartsWith("Automation/", StringComparison.Ordinal))
                throw new InvalidDataException($"Unexpected runtime entry: {path}");
            if (path.EndsWith('/'))
            {
                Directory.CreateDirectory(PreparedSuite.Inside(extracted.Path, path.TrimEnd('/')));
                continue;
            }
            string target = PreparedSuite.Inside(extracted.Path, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target);
        }
        string runtime = Path.Combine(extracted.Path, "Automation");
        if (
            !File.Exists(Path.Combine(runtime, "runtime.sha256"))
            || !File.Exists(Path.Combine(runtime, "Unison.Runtime.WinForms.dll"))
        )
            throw new InvalidDataException("Incomplete runtime distribution.");
        CopyDirectory(extracted.Path, destination);
    }
}
