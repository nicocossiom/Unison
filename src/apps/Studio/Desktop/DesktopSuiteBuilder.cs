using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;

namespace Unison.Studio.Desktop;

/// <summary>Test projects built into suites with the .NET SDK, as the command line's <c>test</c> builds them.</summary>
internal sealed class DesktopSuiteBuilder : ISuiteBuilder
{
    private readonly TestProjects _projects = new();

    public async Task<IReadOnlyList<ProjectCheck>> CheckAsync(string project, CancellationToken cancellation) =>
        [
            .. (await _projects.CheckAsync(project, cancellation)).Select(check => new ProjectCheck(
                check.Subject,
                check.Passed,
                check.Message
            )),
        ];

    public async Task<Stream> BuildAsync(
        string project,
        string platform,
        Action<string> step,
        Action<string> output,
        CancellationToken cancellation,
        bool localFastPath = false
    ) =>
        (
            await _projects.BuildAsync(
                project,
                platform,
                step: step,
                output: output,
                cancellation: cancellation,
                localFastPath: localFastPath
            )
        ).Bundle;
}
