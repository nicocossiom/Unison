using System;
using System.IO;
using Unison.Protocol;
using Unison.Studio.ViewModels;
using Xunit;

namespace Unison.Tests;

[Trait("Speed", "Fast")]
public sealed class TestDraftTests
{
    [Fact]
    public void Exports_a_check_and_edited_value_without_overwriting_user_changes()
    {
        using var folder = new TempProject();
        var action = TestDraft.Update(new RecordedAction(default, "set", "name", "", ""), "Ada \"A\"");
        TestDraft draft = new("Welcome", "sample", [action, RecordingCheck.Create("label", "Hello")]);
        string file = draft.WriteProjectFile(folder.Project);
        Assert.Contains("public static class Recorded_Welcome", File.ReadAllText(file));
        Assert.Equal(file, draft.WriteProjectFile(folder.Project));
        File.WriteAllText(file, "// user edits");
        Assert.Throws<IOException>(() => draft.WriteProjectFile(folder.Project));
        Assert.Equal("// user edits", File.ReadAllText(file));
    }

    [Fact]
    public void Rejects_extra_statements_from_an_endpoint()
    {
        using var folder = new TempProject();
        TestDraft draft = new("Bad", "sample", [new RecordedAction(default, "click", "ok", null, "await app.Ui.ClickAsync(\"ok\"); Extra();")]);
        Assert.Throws<ArgumentException>(() => draft.WriteProjectFile(folder.Project));
    }

    private sealed class TempProject : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
        public string Project { get; }

        public TempProject()
        {
            Project = Path.Combine(_dir.FullName, "Sample.csproj");
            File.WriteAllText(Project, "<Project />");
        }

        public void Dispose() => _dir.Delete(true);
    }
}
