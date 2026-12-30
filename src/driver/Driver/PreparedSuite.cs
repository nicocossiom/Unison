using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Driver;

internal sealed class TemporaryFolder : IDisposable
{
    internal string Path { get; } = Directory.CreateTempSubdirectory("unison-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(e.Message);
        }
    }
}

public sealed record PreparedApp(string Name, string Executable, string WorkingDirectory);

public sealed record PreparedDependency(string Name, string Sha256);

[JsonSerializable(typeof(PreparedSuite))]
internal partial class PreparationJson : JsonSerializerContext;

public sealed record PreparedSuite(int Version, List<PreparedApp> Apps, List<PreparedDependency> Dependencies)
{
    public const string FileName = "unison-prepared.json";
    internal static readonly AsyncLocal<PreparedSuite?> Current = new();

    [JsonIgnore]
    internal string Root { get; private set; } = "";

    public static void ValidateRelative(string relative)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relative);
        string path = relative.Replace('\\', '/');
        if (
            path.StartsWith('/')
            || path.IndexOfAny([':', '*', '?', '"', '<', '>', '|', '\0']) >= 0
            || path.Split('/').Any(part => part != "." && (part.TrimEnd(' ', '.').Length == 0 || part.EndsWith(' ') || part.EndsWith('.')))
        )
            throw new InvalidDataException($"Invalid relative path: {relative}");
    }

    public static string Inside(string root, string relative)
    {
        ValidateRelative(relative);
        string path = relative.Replace('\\', '/');
        string full = Path.GetFullPath(root);
        foreach (string part in path.Split('/'))
        {
            if (part == ".")
                continue;
            full = Path.Combine(full, part);
            if ((Directory.Exists(full) || File.Exists(full)) && File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"Link in prepared path: {relative}");
        }
        return full;
    }

    public static void ValidateName(string name)
    {
        if (
            string.IsNullOrWhiteSpace(name)
            || name is "." or ".."
            || name.EndsWith('.')
            || name.EndsWith(' ')
            || name.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '_' or '.' or ' '))
        )
            throw new InvalidDataException($"Invalid preparation name: {name}");
    }

    internal PreparedApp? Find(string name) => Apps.Find(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public string Folder(string name) => Inside(Root, "apps/" + name);

    public static PreparedSuite Read(string root)
    {
        PreparedSuite suite =
            JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(root, FileName)), PreparationJson.Default.PreparedSuite)
            ?? throw new InvalidDataException("Empty preparation manifest.");
        suite.Root = Path.GetFullPath(root);
        suite.Validate();
        return suite;
    }

    private void Validate()
    {
        if (Version != 1 || Apps == null || Dependencies == null)
            throw new InvalidDataException("Invalid preparation manifest or version.");
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (PreparedApp app in Apps)
        {
            ValidateName(app.Name);
            string folder = Folder(app.Name);
            if (
                !names.Add(app.Name)
                || !File.Exists(Inside(folder, app.Executable))
                || !Directory.Exists(Inside(folder, app.WorkingDirectory))
            )
                throw new InvalidDataException($"Duplicate or incomplete app {app.Name}: {app.Executable}, {app.WorkingDirectory}");
        }
        names.Clear();
        foreach (PreparedDependency dependency in Dependencies)
        {
            ValidateName(dependency.Name);
            if (!names.Add(dependency.Name) || Digest(Inside(Root, "dependencies/" + dependency.Name)) != dependency.Sha256)
                throw new InvalidDataException($"Invalid dependency: {dependency.Name}");
        }
    }

    internal static string Digest(string file)
    {
        using Stream stream = File.OpenRead(file);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    internal static IEnumerable<MethodInfo> Hooks<T>(Assembly assembly, Type parameter)
        where T : Attribute
    {
        foreach (Type type in assembly.GetTypes().OrderBy(t => t.FullName, StringComparer.Ordinal))
        foreach (
            MethodInfo method in type.GetMethods(
                    BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic
                )
                .Where(m => m.IsDefined(typeof(T)))
        )
        {
            if (
                !method.IsStatic
                || method.ContainsGenericParameters
                || method.ReturnType != typeof(Task)
                || method.GetParameters() is not [{ ParameterType: var p }]
                || p != parameter
            )
                throw new InvalidOperationException($"{type.Name}.{method.Name} must be static Task ({parameter.Name}).");
            yield return method;
        }
    }

    internal static async Task<PreparedSuite> PrepareAsync(Assembly assembly, string root, string? runtime, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException($"Preparation requires an empty directory: {root}");
        PreparedSuite suite = new(1, [], []) { Root = Directory.CreateDirectory(root).FullName };
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToList();
        string[] settings =
            metadata.FirstOrDefault(x => x.Key == "Unison.Preparation")?.Value?.Split('|') ?? [AppContext.BaseDirectory, "Debug", "AnyCPU"];
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        UnisonAppContext Create(string name)
        {
            ValidateName(name);
            if (!names.Add(name))
                throw new InvalidDataException($"Duplicate app: {name}");
            return new(settings[0], suite.Folder(name), settings[1], settings[2], runtime, token);
        }
        void Add(string name, UnisonAppContext app)
        {
            string exe = Path.GetRelativePath(
                    app.Root,
                    Inside(app.Root, app.Executable ?? throw new InvalidDataException($"Set Executable for {name}."))
                )
                .Replace('\\', '/');
            string? working = app.WorkingDirectory ?? Path.GetDirectoryName(exe);
            File.WriteAllText(Inside(app.Root, ".unison-app"), exe);
            suite.Apps.Add(new(name, exe, string.IsNullOrEmpty(working) ? "." : working.Replace('\\', '/')));
        }
        foreach (var item in metadata.Where(x => x.Key == "Unison.App"))
        {
            string[] fields = item.Value!.Split('|');
            if (fields.Length != 9)
                throw new InvalidDataException("Invalid UnisonApp metadata.");
            string name = fields[0],
                project = fields[1],
                source = fields[2],
                exe = fields[3];
            if (
                project == ""
                && source == ""
                && (name.EndsWith("proj", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            )
            {
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    source = Path.GetDirectoryName(Path.GetFullPath(name, settings[0]))!;
                    exe = Path.GetFileName(name);
                }
                else
                    project = name;
                name = fields[8] != "" ? fields[8] : Path.GetFileNameWithoutExtension(name);
            }
            if ((project == "") == (source == ""))
                throw new InvalidDataException($"Give {name} either Project or SourceDirectory.");
            UnisonAppContext app = Create(name);
            if (exe != "")
                app.Executable = exe;
            if (fields[4] != "")
                app.WorkingDirectory = fields[4];
            if (fields[5] != "")
                app.Framework = fields[5];
            if (fields[6] != "")
                app.Platform = fields[6];
            if (fields[7] != "")
                app.Configuration = fields[7];
            if (source != "")
                app.CopyDirectory(source);
            else
                await app.PublishAsync(project);
            Add(name, app);
        }
        foreach (MethodInfo method in Hooks<UnisonPrepareAppAttribute>(assembly, typeof(UnisonAppContext)))
        {
            token.ThrowIfCancellationRequested();
            string name = method.GetCustomAttribute<UnisonPrepareAppAttribute>()!.Name;
            UnisonAppContext app = Create(name);
            await method.CreateDelegate<Func<UnisonAppContext, Task>>()(app);
            Add(name, app);
        }
        foreach (
            string source in Hooks<UnisonPrepareComputerAttribute>(assembly, typeof(UnisonComputerContext))
                .SelectMany(m => m.GetCustomAttribute<UnisonPrepareComputerAttribute>()!.Dependencies)
                .Distinct()
        )
        {
            string name = Path.GetFileName(source);
            ValidateName(name);
            string file = Inside(root, "dependencies/" + name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.Copy(Path.GetFullPath(source, settings[0]), file);
            suite.Dependencies.Add(new(name, Digest(file)));
        }
        token.ThrowIfCancellationRequested();
        suite.Validate();
        string temporary = Path.Combine(root, FileName + ".tmp");
        File.WriteAllText(temporary, JsonSerializer.Serialize(suite, PreparationJson.Default.PreparedSuite));
        File.Move(temporary, Path.Combine(root, FileName));
        return suite;
    }
}
