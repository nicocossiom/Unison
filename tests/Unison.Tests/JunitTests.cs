using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Unison.Server;
using Xunit;

namespace Unison.Tests;

[Trait("Speed", "Fast")]
public sealed class JunitTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "junit-tests-" + Guid.NewGuid().ToString("N"));

    public JunitTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, true);

    private static XElement Case(XElement root, string name) =>
        root.Descendants("testcase").Single(each => (string?)each.Attribute("name") == name);

    [Fact]
    public void Writes_passed_failed_skipped_not_run_outcomes_and_totals()
    {
        string run = Path.Combine(_folder, "run");
        Directory.CreateDirectory(run);
        File.WriteAllText(
            Path.Combine(run, "results.json"),
            """
            {
              "title": "Sample",
              "tests": [
                { "name": "passes", "outcome": "Passed", "durationMs": 10 },
                { "name": "breaks", "outcome": "Failed", "durationMs": 20, "error": "It broke." },
                { "name": "waits", "outcome": "Skipped", "durationMs": 0, "error": "Not today." },
                { "name": "lacks", "outcome": "NotRun", "durationMs": 0, "error": "Needs 2 computers, 1 available." }
              ]
            }
            """
        );
        string path = Path.Combine(_folder, "junit.xml");
        (int tests, int failures) = Junit.Write(run, path);
        Assert.Equal(4, tests);
        Assert.Equal(1, failures);

        XElement root = XDocument.Load(path).Root!;
        Assert.Empty(Case(root, "passes").Elements());

        XElement failure = Case(root, "breaks").Element("failure")!;
        Assert.Equal("It broke.", (string?)failure.Attribute("message"));

        XElement skipped = Case(root, "waits").Element("skipped")!;
        Assert.Equal("Not today.", (string?)skipped.Attribute("message"));

        XElement notRunCase = Case(root, "lacks");
        XElement error = notRunCase.Element("error")!;
        Assert.Equal("Not run: Needs 2 computers, 1 available.", (string?)error.Attribute("message"));
        Assert.Equal("NotRun", (string?)error.Attribute("type"));
        Assert.Null(notRunCase.Element("failure"));
        Assert.Null(notRunCase.Element("skipped"));

        XElement suite = root.Element("testsuite")!;
        foreach (XElement element in new[] { root, suite })
        {
            Assert.Equal("4", (string?)element.Attribute("tests"));
            Assert.Equal("1", (string?)element.Attribute("failures"));
            Assert.Equal("1", (string?)element.Attribute("errors"));
            Assert.Equal("1", (string?)element.Attribute("skipped"));
        }
    }

    [Fact]
    public void Counts_a_retried_test_once_by_its_last_attempt_and_says_how_many_it_took()
    {
        string run = Path.Combine(_folder, "retried");
        Directory.CreateDirectory(run);
        File.WriteAllText(
            Path.Combine(run, "results.json"),
            """
            {
              "title": "Retries",
              "tests": [
                { "id": "T.Flaky", "name": "flaky", "outcome": "Failed", "durationMs": 10, "error": "Once.", "attempt": 1 },
                { "id": "T.Broken", "name": "broken", "outcome": "Failed", "durationMs": 10, "error": "Always.", "attempt": 1 },
                { "id": "T.Flaky", "name": "flaky", "outcome": "Passed", "durationMs": 10, "attempt": 2 },
                { "id": "T.Broken", "name": "broken", "outcome": "Failed", "durationMs": 10, "error": "Always.", "attempt": 2 }
              ]
            }
            """
        );
        string path = Path.Combine(_folder, "retried.xml");
        (int tests, int failures) = Junit.Write(run, path);
        Assert.Equal(2, tests);
        Assert.Equal(1, failures);

        XElement root = XDocument.Load(path).Root!;
        XElement flaky = Case(root, "flaky");
        Assert.Null(flaky.Element("failure"));
        Assert.Equal("Passed on attempt 2.", (string?)flaky.Element("system-out"));
        Assert.Equal("Failed after 2 attempts.", (string?)Case(root, "broken").Element("system-out"));
    }
}
