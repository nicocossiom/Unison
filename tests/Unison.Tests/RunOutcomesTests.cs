using System.Collections.Generic;
using Unison.Client;
using Unison.Studio.ViewModels;
using Xunit;

namespace Unison.Tests;

/// <summary>How the Studio words the outcome of a run and asks for a rerun of what failed.</summary>
[Trait("Speed", "Fast")]
public sealed class RunOutcomesTests
{
    private static RunTest Test(string outcome, int attempt = 1) => new("id", "name", outcome, Attempt: attempt);

    [Fact]
    public void Summary_counts_skipped_and_passed_on_retry()
    {
        List<RunTest> tests = [Test("Passed"), Test("Passed", attempt: 2), Test("Failed"), Test("NotRun"), Test("Skipped")];

        Assert.Equal("2 passed (1 on retry) · 1 failed · 1 not run · 1 skipped", RunOutcomes.Summary(tests));
    }

    [Fact]
    public void Summary_leaves_out_what_did_not_happen()
    {
        Assert.Equal("1 passed", RunOutcomes.Summary([Test("Passed")]));
        Assert.Equal("", RunOutcomes.Summary([]));
    }

    [Fact]
    public void Progress_counts_skipped_as_done()
    {
        Assert.Equal("2 of 3 done · 1 passed", RunOutcomes.Progress([Test("Passed"), Test("Skipped"), Test("Running")]));
    }

    [Fact]
    public void Only_failed_or_not_run_tests_can_be_rerun()
    {
        Assert.False(RunOutcomes.HasUnpassed([Test("Passed"), Test("Skipped")]));
        Assert.True(RunOutcomes.HasUnpassed([Test("Passed"), Test("NotRun")]));
        Assert.True(RunOutcomes.HasUnpassed([Test("Failed")]));
    }

    [Fact]
    public void Rerun_names_the_earlier_run()
    {
        RunRequest request = RunOutcomes.Rerun("suite", "3", "run-7");

        Assert.Equal("suite", request.Suite);
        Assert.Equal("3", request.Version);
        Assert.Equal("run-7", request.RerunFailed);
        Assert.True(request.ReuseRunSettings);
    }
}
