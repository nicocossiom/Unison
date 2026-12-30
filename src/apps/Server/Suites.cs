using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Unison.Client;
using Unison.Driver;
using Unison.Protocol;

namespace Unison.Server;

/// <summary>
/// The suites a server keeps: <c>suites/&lt;name&gt;/&lt;version&gt;/</c> in its folder, each version's bundle and what
/// it says of itself.
/// </summary>
public sealed class SuiteStore(string folder)
{
    private readonly object _lock = new();

    internal sealed record Stored(SuiteVersion Version, TestManifest Tests, BundleManifest Run);

    private string Root => Path.Combine(folder, "suites");

    /// <summary>Every suite, by name.</summary>
    public IReadOnlyList<ServerSuite> List()
    {
        lock (_lock)
        {
            if (!Directory.Exists(Root))
                return [];
            return
            [
                .. Directory
                    .GetDirectories(Root)
                    .Select(suite => new ServerSuite(Unsafe(Path.GetFileName(suite)), [.. Versions(suite).Select(each => each.Version)]))
                    .Where(suite => suite.Versions.Count > 0)
                    .OrderBy(suite => suite.Name, StringComparer.OrdinalIgnoreCase),
            ];
        }
    }

    private static int Maximum(TestManifest manifest) => manifest.Tests.Select(test => test.ComputersUsable).DefaultIfEmpty().Max();

    private static int Minimum(TestManifest manifest) => manifest.Tests.Select(test => test.ComputersNeeded).DefaultIfEmpty().Max();

    private static IEnumerable<Stored> Versions(string suite) =>
        Directory
            .GetDirectories(suite)
            .Select(version => Path.Combine(version, "suite.json"))
            .Where(File.Exists)
            .Select(file => JsonSerializer.Deserialize(File.ReadAllText(file), ServerJson.Default.Stored))
            .Where(each => each is not null)
            .Select(each => each!)
            // Older versions persisted a sum of per-role minima. Recompute from the stored actors.
            .Select(each =>
                each with
                {
                    Version = each.Version with { ComputersNeeded = Minimum(each.Tests), ComputersUsable = Maximum(each.Tests) },
                }
            )
            .OrderBy(each => each.Version.Added);

    /// <summary>A version of a suite (the newest when null): what it is, its tests, how it runs and its bundle's path.</summary>
    public (SuiteVersion Version, TestManifest Tests, BundleManifest Run, string Bundle) Get(string suite, string? version)
    {
        lock (_lock)
        {
            string path = Path.Combine(Root, Safe(suite));
            List<Stored> versions = Directory.Exists(path) ? [.. Versions(path)] : [];
            if (versions.Count == 0)
                throw new ArgumentException($"The server has no suite \"{suite}\"{Known()}.");
            Stored found = version is null
                ? versions[^1]
                : versions.FirstOrDefault(each => string.Equals(each.Version.Version, version, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException(
                        $"{suite} has no version \"{version}\"; it has: {string.Join(", ", versions.Select(each => each.Version.Version))}."
                    );
            return (found.Version, found.Tests, found.Run, Path.Combine(path, Safe(found.Version.Version), "bundle.zip"));
        }
    }

    private string Known()
    {
        IReadOnlyList<ServerSuite> all = List();
        return all.Count == 0 ? "; it has none yet" : $"; it has: {string.Join(", ", all.Select(each => each.Name))}";
    }

    /// <summary>
    /// Keeps a bundle file as a new version of its suite (moving it), unless the newest version is the same bundle; the
    /// suite's name and the version kept.
    /// </summary>
    public (string Suite, SuiteVersion Version) Add(string bundle, string sha256, string user)
    {
        (BundleManifest run, TestManifest tests) = SuiteBundle.Read(bundle);
        if (run.Name.Trim().Length == 0)
            throw new InvalidDataException("The bundle's run.json names no suite.");
        lock (_lock)
        {
            string suite = Path.Combine(Root, Safe(run.Name));
            List<Stored> versions = Directory.Exists(suite) ? [.. Versions(suite)] : [];
            if (versions.Count > 0 && string.Equals(versions[^1].Version.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(bundle);
                return (run.Name, versions[^1].Version);
            }
            string number =
                run.Version is { Length: > 0 } given
                && versions.All(each => !string.Equals(each.Version.Version, given, StringComparison.OrdinalIgnoreCase))
                    ? given
                    : NextNumber(versions);
            SuiteVersion version = new(
                number,
                tests.Kind,
                run.Source,
                DateTimeOffset.Now,
                user,
                tests.Tests.Count,
                sha256.ToUpperInvariant(),
                Minimum(tests),
                Maximum(tests)
            );
            string target = Path.Combine(suite, Safe(number));
            Directory.CreateDirectory(target);
            File.Move(bundle, Path.Combine(target, "bundle.zip"), true);
            string suiteFile = Path.Combine(target, "suite.json");
            string suiteTemp = suiteFile + ".tmp";
            File.WriteAllText(suiteTemp, JsonSerializer.Serialize(new Stored(version, tests, run), ServerJson.Default.Stored));
            File.Move(suiteTemp, suiteFile, true);
            return (run.Name, version);
        }
    }

    private static string NextNumber(List<Stored> versions)
    {
        int highest = versions.Select(each => int.TryParse(each.Version.Version, out int n) ? n : 0).DefaultIfEmpty(0).Max();
        return (Math.Max(highest, versions.Count) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Ensures a suite version's <c>bundle.zip</c> is extracted once into a shared read-only cache folder beside it,
    /// returning that folder so repeated runs do not re-extract or leak per-run copies.
    /// </summary>
    public string Unpacked(string suite, string version)
    {
        lock (_lock)
        {
            string versionFolder = Path.Combine(Root, Safe(suite), Safe(version));
            string zip = Path.Combine(versionFolder, "bundle.zip");
            if (!File.Exists(zip))
                throw new FileNotFoundException($"The bundle for {suite} {version} is missing.", zip);
            string unpacked = Path.Combine(versionFolder, "unpacked");
            string marker = Path.Combine(unpacked, ".ready");
            if (File.Exists(marker))
                return unpacked;
            string staging = Path.Combine(versionFolder, $"unpacked-{Guid.NewGuid():N}");
            try
            {
                ZipFile.ExtractToDirectory(zip, staging, true);
                File.WriteAllText(Path.Combine(staging, ".ready"), "");
                if (Directory.Exists(unpacked))
                    Directory.Delete(unpacked, true);
                Directory.Move(staging, unpacked);
            }
            catch
            {
                try
                {
                    if (Directory.Exists(staging))
                        Directory.Delete(staging, true);
                }
                catch
                {
                    // Best-effort cleanup.
                }
                throw;
            }
            return unpacked;
        }
    }

    /// <summary>Deletes a version of a suite, or all of it.</summary>
    public void Delete(string suite, string? version)
    {
        lock (_lock)
        {
            string path = Path.Combine(Root, Safe(suite));
            if (!Directory.Exists(path))
                throw new ArgumentException($"The server has no suite \"{suite}\".");
            if (version is null)
            {
                Directory.Delete(path, true);
                return;
            }
            string one = Path.Combine(path, Safe(version));
            if (!Directory.Exists(one))
                throw new ArgumentException($"{suite} has no version \"{version}\".");
            Directory.Delete(one, true);
            if (Directory.GetDirectories(path).Length == 0)
                Directory.Delete(path, true);
        }
    }

    /// <summary>A name made safe as a folder's: anything else than letters, digits, '.', '-' and '_' is written as %XX.</summary>
    private static string Safe(string name)
    {
        System.Text.StringBuilder safe = new();
        foreach (char each in name.Trim())
        {
            if (char.IsAsciiLetterOrDigit(each) || each is '.' or '-' or '_')
                safe.Append(each);
            else
                foreach (byte part in System.Text.Encoding.UTF8.GetBytes(each.ToString()))
                    safe.Append('%').Append(part.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        string written = safe.ToString();
        return written is "" or "." or ".." ? "%2E" + written : written;
    }

    private static string Unsafe(string folder) => Uri.UnescapeDataString(folder);

    /// <summary>The SHA-256 of a file, in hexadecimal.</summary>
    public static string Hash(string file)
    {
        using FileStream stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
