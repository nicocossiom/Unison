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
using Unison.Driver;
using Unison.Protocol;

namespace Unison.Client;

/// <summary>
/// A suite's bundle: a zip of a built test project with <c>run.json</c> (<see cref="BundleManifest"/>) and
/// <c>tests.json</c> (<see cref="TestManifest"/>) at its root.
/// </summary>
public static class SuiteBundle
{
    /// <summary>The metadata key the build writes a project's manifest under.</summary>
    public const string MetadataKey = "Unison.Tests";

    /// <summary>
    /// Zips a folder with its manifests into a stream, and each app the suite carries (<see cref="BundleManifest.Apps"/>)
    /// from its folder into <c>apps/&lt;name&gt;/</c>.
    /// </summary>
    /// <param name="folder">The built test project.</param>
    /// <param name="run">How it runs.</param>
    /// <param name="tests">Its tests.</param>
    /// <param name="into">The bundle.</param>
    /// <param name="appFolders">Each carried app's folder, by its name.</param>
    public static void Write(
        string folder,
        BundleManifest run,
        TestManifest tests,
        Stream into,
        IReadOnlyDictionary<string, string>? appFolders = null
    )
    {
        ValidateApps(run);
        using ZipArchive zip = new(into, ZipArchiveMode.Create, true);
        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            string name = Path.GetRelativePath(folder, file).Replace('\\', '/');
            if (name is not ("run.json" or "tests.json") && !name.StartsWith(BundleApp.Folder + "/", StringComparison.OrdinalIgnoreCase))
                zip.CreateEntryFromFile(file, name, CompressionLevel.Fastest);
        }
        foreach (BundleApp app in run.Apps ?? [])
        {
            string from =
                appFolders?.GetValueOrDefault(app.Name) ?? throw new ArgumentException($"No folder was given for the app {app.Name}.");
            if (!File.Exists(Path.Combine(from, app.Executable)))
                throw new FileNotFoundException($"The app {app.Name} has no {app.Executable} in {from}.");
            foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
                zip.CreateEntryFromFile(
                    file,
                    $"{BundleApp.Folder}/{app.Name}/{Path.GetRelativePath(from, file).Replace('\\', '/')}",
                    CompressionLevel.Fastest
                );
        }
        using (StreamWriter writer = new(zip.CreateEntry("run.json").Open()))
            writer.Write(JsonSerializer.Serialize(run, ClientJson.Default.BundleManifest));
        using (StreamWriter writer = new(zip.CreateEntry("tests.json").Open()))
            writer.Write(JsonSerializer.Serialize(tests, ClientJson.Default.TestManifest));
    }

    /// <summary>Reads a bundle's manifests; a bundle without <c>tests.json</c> is a plain program, its one test the program.</summary>
    public static (BundleManifest Run, TestManifest Tests) Read(string bundle)
    {
        using ZipArchive zip = ZipFile.OpenRead(bundle);
        ZipArchiveEntry entry = zip.GetEntry("run.json") ?? throw new InvalidDataException("The bundle has no run.json.");
        BundleManifest run;
        using (Stream content = entry.Open())
            run =
                JsonSerializer.Deserialize(content, ClientJson.Default.BundleManifest)
                ?? throw new InvalidDataException("The bundle's run.json is empty.");
        ValidateApps(run);
        foreach (BundleApp app in run.Apps ?? [])
        {
            string entryName = $"apps/{app.Name}/{app.Executable.Replace('\\', '/')}";
            if (zip.GetEntry(entryName) == null)
                throw new InvalidDataException($"Missing application executable: {entryName}");
        }
        TestManifest? tests = null;
        if (zip.GetEntry("tests.json") is { } listed)
        {
            using Stream content = listed.Open();
            tests = Checked(JsonSerializer.Deserialize(content, ClientJson.Default.TestManifest));
        }
        return (run, tests ?? ProgramManifest(run));
    }

    private static void ValidateApps(BundleManifest run)
    {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (BundleApp app in run.Apps ?? [])
        {
            PreparedSuite.ValidateName(app.Name);
            if (!names.Add(app.Name))
                throw new InvalidDataException($"Duplicate app: {app.Name}");
            PreparedSuite.ValidateRelative(app.Executable);
        }
    }

    private static TestManifest? Checked(TestManifest? manifest) =>
        manifest?.Kind == "library"
            ? throw new InvalidDataException(
                "A bundle of xUnit, NUnit or MSTest tests is not supported; write the tests as [UnisonTest] in a program (dotnet new unison-uitest) and bundle that."
            )
            : manifest;

    /// <summary>The manifest of a plain program: one test, the program itself, on whatever computers it is given.</summary>
    public static TestManifest ProgramManifest(BundleManifest run) => new(SuiteKinds.Program, [new TestInfo(run.Program, run.Name)]);

    /// <summary>
    /// The manifest the build wrote into an assembly (<c>AssemblyMetadata</c> named <see cref="MetadataKey"/>), read
    /// without loading it; null when it has none.
    /// </summary>
    public static TestManifest? ReadAssembly(string assembly)
    {
        using FileStream file = File.OpenRead(assembly);
        using PEReader pe = new(file);
        if (!pe.HasMetadata)
            return null;
        MetadataReader reader = pe.GetMetadataReader();
        foreach (CustomAttributeHandle handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            CustomAttribute attribute = reader.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference)
                continue;
            MemberReference constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (
                constructor.Parent.Kind != HandleKind.TypeReference
                || reader.GetString(reader.GetTypeReference((TypeReferenceHandle)constructor.Parent).Name) != "AssemblyMetadataAttribute"
            )
                continue;
            CustomAttributeValue<string> value = attribute.DecodeValue(new NameProvider());
            if (value.FixedArguments is [{ Value: MetadataKey }, { Value: string json }])
                return Checked(JsonSerializer.Deserialize(json, ClientJson.Default.TestManifest));
        }
        return null;
    }

    /// <summary>Enough of a type provider to read attributes whose arguments are strings.</summary>
    private sealed class NameProvider : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetSystemType() => "System.Type";

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeDefinition(handle).Name);

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeReference(handle).Name);

        public string GetTypeFromSerializedName(string name) => name;

        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;

        public bool IsSystemType(string type) => type == "System.Type";
    }
}
