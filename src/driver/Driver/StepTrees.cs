using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>
/// The controls of an app as they were at the end of a step: every window's tree, as compact JSON in gzip, in the test's
/// folder beside the step's screenshot. A step's trees are found by their names: <c>step-NN-app.tree.json.gz</c>, NN
/// the step's number in its test.
/// </summary>
public static class StepTrees
{
    /// <summary>How the name of a tree file ends.</summary>
    public const string Suffix = ".tree.json.gz";

    /// <summary>The name of the tree file of a step and an app, both as the session writes them in file names.</summary>
    public static string FileName(string step, string app) => $"{step}-{app}{Suffix}";

    /// <summary>How the names of a step's tree files begin, by the step's number in its test.</summary>
    public static string PrefixOf(int step) => FormattableString.Invariant($"step-{step:00}-");

    /// <summary>The app's part of a tree file's name, from a name made by <see cref="FileName"/>; empty when it is not one.</summary>
    public static string AppOf(string fileName)
    {
        string name = Path.GetFileName(fileName);
        if (!name.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) || !name.StartsWith("step-", StringComparison.Ordinal))
            return "";
        int dash = name.IndexOf('-', "step-".Length);
        return dash < 0 ? "" : name.Substring(dash + 1, name.Length - dash - 1 - Suffix.Length);
    }

    /// <summary>Writes a tree.</summary>
    public static void Write(IReadOnlyList<ControlNode> tree, Stream file)
    {
        using GZipStream zipped = new(file, CompressionLevel.Optimal, leaveOpen: true);
        JsonSerializer.Serialize(zipped, tree, DriverJson.Default.IReadOnlyListControlNode);
    }

    /// <summary>Reads a tree written by <see cref="Write"/>.</summary>
    public static IReadOnlyList<ControlNode> Read(Stream file)
    {
        using GZipStream unzipped = new(file, CompressionMode.Decompress, leaveOpen: true);
        return JsonSerializer.Deserialize(unzipped, DriverJson.Default.ListControlNode) ?? [];
    }
}
