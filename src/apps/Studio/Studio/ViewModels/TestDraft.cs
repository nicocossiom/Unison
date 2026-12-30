using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Unison.Protocol;
using Unison.Driver;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>A snapshot of a recorded test, independent of the live application session.</summary>
/// <param name="Name">The user-facing test name.</param>
/// <param name="App">The application alias declared by the test project.</param>
/// <param name="Steps">Recorded actions and verification steps in execution order.</param>
internal sealed partial record TestDraft(string Name, string App, List<RecordedAction> Steps)
{
    /// <summary>Compares draft content across serialization boundaries.</summary>
    /// <param name="other">The snapshot to compare.</param>
    /// <returns>True when the name, alias and ordered steps are identical.</returns>
    internal bool Matches(TestDraft other) => Name == other.Name && App == other.App && Steps.SequenceEqual(other.Steps);

    /// <summary>Rebuilds an editable step with a new literal value.</summary>
    /// <param name="step">The action or check being changed.</param>
    /// <param name="value">The new input or expected text.</param>
    /// <returns>The updated action with escaped C# source.</returns>
    internal static RecordedAction Update(RecordedAction step, string value)
    {
        if (step.Kind == "verifyText")
            return RecordingCheck.Create(step.Target, value);
        string method = step.Kind switch
        {
            "set" => "SetAsync",
            "select" => "SelectAsync",
            "node" => "SelectNodeAsync",
            _ => throw new ArgumentException(UiText.SelectAnEditableStep),
        };
        string code = $"await app.Ui.{method}({RecordingCheck.Literal(step.Target)}, {RecordingCheck.Literal(value)});";
        return step with { Code = code, Value = value };
    }

    // Only allow the recorder's literal calls in a project. Endpoint text must not introduce extra statements.
    private const string Literal = @"""(?:[^""\\\r\n]|\\.)*""";
    private const string Argument = "(?:" + Literal + @"|-?\d+|true|false|null)";

    [GeneratedRegex(@"\Aawait app\.Ui\.(?:(?:Click|Check|Uncheck|Set|Select|SelectNode|SetCell|SelectRow|CheckItem|Open|Menu|OpenMenu|Keys|Answer|ChooseFile)Async\(" + Argument + "(?:, " + Argument + @")*|Expect\(" + Literal + @"\)\.ToSayAsync\(" + Literal + @")\);\z", RegexOptions.None, 500)]
    private static partial Regex RecordedCall();

    /// <summary>Writes the recorded test beside the project without overwriting different source code.</summary>
    /// <param name="project">Path to an existing C# project file.</param>
    /// <returns>The absolute path of the new or identical source file.</returns>
    /// <exception cref="ArgumentException">The project or the draft cannot be exported.</exception>
    /// <exception cref="IOException">A different file already exists or writing failed.</exception>
    internal string WriteProjectFile(string project)
    {
        if (!File.Exists(project) || !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(UiText.ChooseALocalCTestProject);
        if (string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(App) || Steps.Count == 0)
            throw new ArgumentException(UiText.EnterATestNameAndProjectApp);
        if ((Name + App).IndexOfAny(['\r', '\n', '\u0085', '\u2028', '\u2029']) >= 0 ||
            Steps.Any(step => !RecordedCall().IsMatch(step.Code)))
            throw new ArgumentException(UiText.ReviewTheDraftOnlyRecordedUiActions);
        string method = RecordedTest.ToCode(Name, Steps, App);
        string id = new(Name.Select(c => char.IsLetterOrDigit(c) ? c : '_').Take(80).ToArray());
        string type = "Recorded_" + id;
        string path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(project))!, type + ".cs");
        string code = "using System.Threading.Tasks;\nusing Unison.Driver;\n\npublic static class " + type
            + "\n{\n    " + method.ReplaceLineEndings("\n").TrimEnd().Replace("\n", "\n    ") + "\n}\n";
        byte[] bytes = Encoding.UTF8.GetBytes(code);
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(bytes);
        }
        catch (IOException) when (File.Exists(path))
        {
            if (!File.ReadAllBytes(path).SequenceEqual(bytes))
                throw new IOException(UiText.Spanish ? $"Ya existe «{Path.GetFileName(path)}». Elige otro nombre de prueba para conservar ambas." : $"{Path.GetFileName(path)} already exists. Choose another test name to keep both tests.");
        }
        return path;
    }
}
