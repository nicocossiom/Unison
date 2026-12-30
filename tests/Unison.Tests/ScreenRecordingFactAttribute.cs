using System;
using Xunit;

namespace Unison.Tests;

/// <summary>
/// A test that records the real desktop: skipped unless <c>UNISON_TEST_RECORDINGS</c> is <c>1</c>, so that a
/// run on a computer someone is using does not capture their screen.
/// </summary>
public sealed class ScreenRecordingFactAttribute : FactAttribute
{
    /// <summary>The variable that lets these tests run.</summary>
    public const string Variable = "UNISON_TEST_RECORDINGS";

    public ScreenRecordingFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(Variable) != "1")
            Skip = $"Records the real desktop; set {Variable}=1 to run it.";
    }
}
