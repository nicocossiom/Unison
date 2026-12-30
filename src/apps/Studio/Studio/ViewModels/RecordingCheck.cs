using System;
using System.Text.Json;
using Unison.Protocol;

namespace Unison.Studio.ViewModels;

/// <summary>Generates literal text checks for recorded C# tests.</summary>
internal static class RecordingCheck
{
    /// <summary>Escapes control characters and delimiters for generated source.</summary>
    /// <param name="value">The original user input.</param>
    /// <returns>A quoted C# string literal.</returns>
    internal static string Literal(string value) => "\"" + JsonEncodedText.Encode(value) + "\"";

    /// <summary>Creates a recorded text assertion.</summary>
    /// <param name="target">The stable control selector.</param>
    /// <param name="expected">Text the control should display.</param>
    /// <returns>The action and its generated C# statement.</returns>
    internal static RecordedAction Create(string target, string expected)
    {
        string code = $"await app.Ui.Expect({Literal(target)}).ToSayAsync({Literal(expected)});";
        return new(DateTimeOffset.UtcNow, "verifyText", target, expected, code);
    }
}
