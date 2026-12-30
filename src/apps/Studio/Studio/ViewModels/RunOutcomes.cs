using System.Collections.Generic;
using System.Linq;
using Unison.Client;

namespace Unison.Studio.ViewModels;

/// <summary>How the tests of a run went, in numbers and words, and the run that repeats the ones that did not pass.</summary>
public static class RunOutcomes
{
    /// <summary>How a run that ended went: "3 passed (1 on retry) · 1 failed · 2 skipped".</summary>
    /// <param name="tests">The tests in this run.</param>
    /// <returns>A localized breakdown of outcomes, or an empty string for an empty run.</returns>
    public static string Summary(IReadOnlyList<RunTest> tests)
    {
        if (tests.Count == 0)
            return "";
        int passed = tests.Count(test => test.Outcome == "Passed");
        int onRetry = tests.Count(test => test.Outcome == "Passed" && test.Attempt > 1);
        int failed = tests.Count(test => test.Outcome == "Failed");
        int notRun = tests.Count(test => test.Outcome == "NotRun");
        int skipped = tests.Count(test => test.Outcome == "Skipped");
        if (System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es")
            return string.Join(" · ", new[]
            {
                onRetry > 0 ? $"Superadas: {passed} (tras reintento: {onRetry})" : $"Superadas: {passed}",
                failed > 0 ? $"Fallidas: {failed}" : null,
                notRun > 0 ? $"Sin ejecutar: {notRun}" : null,
                skipped > 0 ? $"Omitidas: {skipped}" : null,
            }.Where(each => each is not null));
        return string.Join(
            " · ",
            new[]
            {
                onRetry > 0 ? $"{passed} passed ({onRetry} on retry)" : $"{passed} passed",
                failed > 0 ? $"{failed} failed" : null,
                notRun > 0 ? $"{notRun} not run" : null,
                skipped > 0 ? $"{skipped} skipped" : null,
            }.Where(each => each is not null)
        );
    }

    /// <summary>How a run going on goes: "2 of 5 done · 1 passed · 1 failed".</summary>
    /// <param name="tests">The tests in this run.</param>
    /// <returns>The number of finished, passed and failed tests.</returns>
    public static string Progress(IReadOnlyList<RunTest> tests)
    {
        int passed = tests.Count(test => test.Outcome == "Passed");
        int failed = tests.Count(test => test.Outcome == "Failed");
        int done = tests.Count(test => test.Outcome is not "Pending" and not "Running");
        if (System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es")
            return $"Completadas: {done} de {tests.Count} · Superadas: {passed}" + (failed > 0 ? $" · Fallidas: {failed}" : "");
        return $"{done} of {tests.Count} done · {passed} passed{(failed > 0 ? $" · {failed} failed" : "")}";
    }

    /// <summary>Whether a run has tests a rerun would run again.</summary>
    /// <param name="tests">The tests in this run.</param>
    /// <returns>True if a test failed or did not run.</returns>
    public static bool HasUnpassed(IReadOnlyList<RunTest> tests) => tests.Any(test => test.Outcome is "Failed" or "NotRun");

    /// <summary>The request that runs the tests of an earlier run that failed or did not run.</summary>
    /// <param name="suite">The test suite name.</param>
    /// <param name="version">The source version, if specified.</param>
    /// <param name="runId">Identifier of the earlier run.</param>
    /// <returns>A request that reuses the saved run settings and includes failed and unexecuted tests.</returns>
    public static RunRequest Rerun(string suite, string? version, string runId) => new(suite, version, RerunFailed: runId, ReuseRunSettings: true);
}
