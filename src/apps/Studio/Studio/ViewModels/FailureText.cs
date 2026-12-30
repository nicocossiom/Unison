using System.Text.RegularExpressions;

namespace Unison.Studio.ViewModels;

/// <summary>Formats test failures for the History view.</summary>
internal static partial class FailureText
{
    // Only split an unambiguous text expectation. Other failures keep their original wording.
    [GeneratedRegex("""\ATimed out after (?<duration>[\d.,]+ [a-z]+) waiting for "(?<control>[^"\r\n]+)" to say "(?<expected>[^"\r\n]*)"; it says "(?<actual>[^"\r\n]*)"\.\z""")]
    private static partial Regex TextExpectation();

    /// <summary>Extracts the expected and observed control text from a timeout.</summary>
    /// <param name="error">Original diagnostic from the driver.</param>
    /// <returns>A comparison, the first diagnostic line, or an empty string.</returns>
    internal static string Summary(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return "";
        Match match = TextExpectation().Match(error);
        if (!match.Success)
            return error.Split(['\r', '\n'], 2)[0];
        if (System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es")
            return $"{match.Groups["control"].Value} · Tiempo agotado tras {match.Groups["duration"].Value}\n"
                + $"Esperado   \"{match.Groups["expected"].Value}\"\n"
                + $"Obtenido   \"{match.Groups["actual"].Value}\"";
        return $"{match.Groups["control"].Value} · Timed out after {match.Groups["duration"].Value}\n"
            + $"Expected   \"{match.Groups["expected"].Value}\"\n"
            + $"Actual     \"{match.Groups["actual"].Value}\"";
    }
}
