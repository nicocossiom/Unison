using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Unison.Driver;
using Microsoft.Testing.Platform.CommandLine;
using Microsoft.Testing.Platform.Extensions;
using Microsoft.Testing.Platform.Extensions.CommandLine;

namespace Unison.Testing;

/// <summary>
/// The options of a run of declared tests on the platform: its computers, actors and parameters, retries, a test's
/// timeout, and whether it stops at the first failure.
/// </summary>
internal sealed class UnisonCommandLine : ICommandLineOptionsProvider
{
    internal const string Computer = "computer";
    internal const string Actor = "actor";
    internal const string Parameter = "param";
    internal const string Retries = "retries";
    internal const string TestTimeout = "test-timeout";
    internal const string FailFast = "fail-fast";
    internal const string Profile = "profile";

    private static readonly IReadOnlyCollection<CommandLineOption> Options =
    [
        new(
            Computer,
            "A computer to run the tests on, by its host's address; none runs every actor on the computer the tests run on.",
            ArgumentArity.OneOrMore,
            false
        ),
        new(Actor, "The computer of an actor: name=address.", ArgumentArity.OneOrMore, false),
        new(Parameter, "The value of a test parameter: name=value.", ArgumentArity.OneOrMore, false),
        new(Retries, "How many more times a failed test runs, instead of the tests' own.", ArgumentArity.ExactlyOne, false),
        new(TestTimeout, "How long a test may take, in seconds, instead of the tests' own.", ArgumentArity.ExactlyOne, false),
        new(FailFast, "Stops at the first test that fails.", ArgumentArity.Zero, false),
        new(Profile, "A profile of unisontest.json, over its other options.", ArgumentArity.ExactlyOne, false),
    ];

    public string Uid => nameof(UnisonCommandLine);

    public string Version => typeof(UnisonCommandLine).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    public string DisplayName => "Unison UI tests";

    public string Description => "Where declared tests run and with which parameters.";

    public Task<bool> IsEnabledAsync() => Task.FromResult(true);

    public IReadOnlyCollection<CommandLineOption> GetCommandLineOptions() => Options;

    public Task<ValidationResult> ValidateOptionArgumentsAsync(CommandLineOption commandOption, string[] arguments)
    {
        if (commandOption.Name is Actor or Parameter && arguments.FirstOrDefault(each => each.IndexOf('=') <= 0) is { } wrong)
            return ValidationResult.InvalidTask($"--{commandOption.Name} takes name=value: {wrong}");
        if (commandOption.Name is Retries or TestTimeout && arguments.FirstOrDefault(each => !each.All(char.IsAsciiDigit)) is { } nan)
            return ValidationResult.InvalidTask($"--{commandOption.Name} takes a whole number: {nan}");
        return ValidationResult.ValidTask;
    }

    public Task<ValidationResult> ValidateCommandLineOptionsAsync(ICommandLineOptions commandLineOptions) => ValidationResult.ValidTask;

    /// <summary>The options given, as the program's own arguments, which <see cref="UnisonRunSettings.Read"/> reads.</summary>
    internal static string[] Arguments(ICommandLineOptions given)
    {
        List<string> arguments = [];
        foreach (CommandLineOption option in Options)
        {
            if (!given.TryGetOptionArgumentList(option.Name, out string[]? values))
                continue;
            if (values.Length == 0)
                arguments.Add("--" + option.Name);
            foreach (string value in values)
                arguments.AddRange(["--" + option.Name, value]);
        }
        return [.. arguments];
    }
}
