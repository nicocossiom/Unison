using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Unison.Driver;
using Microsoft.Testing.Extensions;
using Microsoft.Testing.Platform.Builder;
using Microsoft.Testing.Platform.Capabilities.TestFramework;

namespace Unison.Testing;

/// <summary>
/// Runs a project's declared tests: its program's whole <c>Main</c> is <c>return await UnisonTestApp.RunAsync(args);</c>.
/// Started by a test explorer or <c>dotnet test</c> (the options of Microsoft.Testing.Platform, such as
/// <c>--server</c>, <c>--list-tests</c> or <c>--filter-uid</c>), the tests run on the platform; started otherwise
/// (no options, or those of <see cref="UnisonTests.RunAsync(string[], SessionOptions)"/>, as a server and the command line
/// start it), they run as <see cref="UnisonTests"/> runs them.
/// </summary>
public static class UnisonTestApp
{
    private static readonly string[] OwnOptions =
    [
        "--list",
        "--prepare",
        "--test",
        "--tag",
        "--exclude-tag",
        "--scenario",
        "--computer",
        "--actor",
        "--param",
        "--retries",
        "--test-timeout",
        "--fail-fast",
        "--profile",
    ];

    /// <summary>Lists or runs the declared tests of the program calling it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Task<int> RunAsync(string[] args, SessionOptions? options = null) =>
        RunAsync(Assembly.GetCallingAssembly(), args, options);

    /// <summary>Lists or runs the declared tests of an assembly.</summary>
    public static async Task<int> RunAsync(Assembly assembly, string[] args, SessionOptions? options = null)
    {
        if (!OnPlatform(args))
            return await UnisonTests.RunAsync(assembly, args, options).ConfigureAwait(false);
        if (UnisonTestSettings.Apply(args) is { } unusable)
        {
            Console.Error.WriteLine(unusable);
            return 2;
        }
        ITestApplicationBuilder builder = await TestApplication.CreateBuilderAsync(args).ConfigureAwait(false);
        builder.CommandLine.AddProvider(() => new UnisonCommandLine());
        builder.RegisterTestFramework(
            _ => new TestFrameworkCapabilities(new UnisonTrxCapability()),
            (capabilities, services) => new UnisonTestFramework(assembly, options, services)
        );
        builder.AddTrxReportProvider();
        using ITestApplication application = await builder.BuildAsync().ConfigureAwait(false);
        return await application.RunAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the arguments are the platform's: an option that is not one of the program's own. A test explorer and
    /// <c>dotnet test</c> always give <c>--server</c>.
    /// </summary>
    internal static bool OnPlatform(string[] args)
    {
        foreach (string argument in args)
        {
            if (argument == "--")
                return false;
            if (argument.StartsWith("--", StringComparison.Ordinal) && !OwnOptions.Contains(argument, StringComparer.Ordinal))
                return true;
        }
        return false;
    }
}
