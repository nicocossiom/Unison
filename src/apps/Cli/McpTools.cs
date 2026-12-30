using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Cli;

/// <summary>
/// The tools <c>unison mcp</c> offers: runs (suites, setups, starting a run, following it, its files), computers
/// (getting a virtual machine, a desktop's picture) and apps (their controls as compact text, a control, a picture,
/// recording what a person does as test code, starting an app on a computer and acting on it). Nothing that changes the server
/// (people, configuration, lab computers, deleting suites) nor taking control of a desktop: those stay with a person in
/// the Studio. Runs started here are marked as started through an assistant.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class McpTools(string[] args) : IDisposable
{
    private const string Via = "assistant";
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private readonly Dictionary<(string Computer, int Port), string> _views = [];
    private ServerClient? _client;

    private sealed record Tool(string Name, string Description, string Schema, Func<JsonElement, Task<Answer>> Call);

    /// <summary>A tool's answer: text, an image or both; an error the assistant reads and can act on.</summary>
    private sealed record Answer(string? Text, byte[]? Png = null, bool Failed = false);

    private IReadOnlyList<Tool> Tools =>
        [
            new(
                "render_displays",
                "List active local displays, bounds and native DPI for render_form. Does not change desktop settings.",
                Schema(""),
                async _ =>
                {
                    var report = await RenderForm.ExecuteAsync(["render-form", "--displays"]);
                    return new Answer(report.ToJsonString(), Failed: !report["success"]!.GetValue<bool>());
                }
            ),
            new(
                "render_form",
                "Preview trusted local WinForms code on Windows. Input is an absolute assembly, project or .cs path (.cs runs incremental MSBuild skipping unchanged restore/ProjectReferences and skips MSBuild when up to date; --mode vs opens a private Visual Studio designer for a reference PNG). Check build.mode/build.ms in JSON. For multi-target projects put [\"--framework\",\"net48\"] first in options. Use --mode surface for a standalone design view at native DPI. Omit --font for the default or supply a specific font and size. Pass winforms render options as tokens, e.g. [\"--list\"], [\"--describe\",\"App.Dialog\"] or [\"--control\",\"App.Dialog\",\"--mode\",\"surface\",\"--inspect\",\"--output\",\"preview.png\"]. Compatible batches of 2–8 designer or surface variants share a worker by default. Matching single designer or surface requests reuse one worker for 8 frames or 10 idle seconds. Add --isolate for a fresh process per image. Returns JSON and the first successful PNG. Executes code with local permissions.",
                Schema(
                    """{"input":{"type":"string"},"options":{"type":"array","items":{"type":"string"}},"image":{"enum":["preview","overlay","diff","none"]}}""",
                    "input",
                    "options"
                ),
                RenderFormAsync
            ),
            new(
                "server_info",
                "The automation server in use: its name, version, platform, the person signed in and their role, its setups and virtual machine pools.",
                Schema(""),
                _ => ServerInfoAsync()
            ),
            new(
                "list_computers",
                "The computers runs can use: this computer, lab computers and virtual machines, with their state and who uses them. Their names are what the app and computer tools take.",
                Schema(""),
                _ => ComputersAsync()
            ),
            new(
                "list_suites",
                "The test suites the server keeps, with their latest version and how many tests and computers they need.",
                Schema(""),
                _ => SuitesAsync()
            ),
            new(
                "list_tests",
                "The tests of a suite kept on the server: names, tags, scenario, the computers (actors) they need, their parameters, and whether a test is skipped (with the reason), explicit (runs only when named), has its own retries or timeout, or is a case of a test.",
                Schema("""{"suite":{"type":"string"},"version":{"type":"string"}}""", "suite"),
                ListTestsAsync
            ),
            new("list_setups", "The saved setups: named sets of computers runs can use.", Schema(""), _ => SetupsAsync()),
            new(
                "run_tests",
                "Starts a run and returns its id at once; follow it with run_status. Give a test project (a .csproj, built and sent as a new version of its suite) or a suite kept on the server; and a saved setup, or computers: this_computer, vms (pool or pool:count), computers (lab computers). Optionally tests (ids, names or patterns with * and ?; a test marked explicit runs only when named by id or name), tags, exclude_tags, scenarios, parameters, speed (full, watchable, slow), retries (more runs of a failed test), test_timeout_seconds, fail_fast (stop at the first failure); or rerun_failed, an earlier run whose failed and not run tests run again instead of the tests chosen.",
                Schema(
                    """
                    {"project":{"type":"string","description":"Path of a test project (.csproj) to build and run"},
                     "suite":{"type":"string","description":"A suite kept on the server, instead of a project"},
                     "version":{"type":"string"},
                     "setup":{"type":"string","description":"A saved setup's name"},
                     "this_computer":{"type":"boolean"},
                     "vms":{"type":"array","items":{"type":"string"}},
                     "computers":{"type":"array","items":{"type":"string"}},
                     "tests":{"type":"array","items":{"type":"string"},"description":"Ids or names; * and ? stand for any text and one character"},
                     "tags":{"type":"array","items":{"type":"string"}},
                     "exclude_tags":{"type":"array","items":{"type":"string"},"description":"Leaves out tests with any of these tags"},
                     "scenarios":{"type":"array","items":{"type":"string"}},
                     "retries":{"type":"integer","description":"How many more times a failed test runs"},
                     "test_timeout_seconds":{"type":"integer"},
                     "fail_fast":{"type":"boolean","description":"Stops the run at the first failed test"},
                     "rerun_failed":{"type":"string","description":"An earlier run's id: runs its failed and not run tests again, instead of tests, tags and scenarios"},
                     "parameters":{"type":"object","additionalProperties":{"type":"string"}},
                     "speed":{"type":"string","enum":["full","watchable","slow"]}}
                    """
                ),
                RunTestsAsync
            ),
            new(
                "run_status",
                "A run's state and each test's outcome, with the failure of each failed test (the call, the target, what was expected and what was there). wait_seconds (up to 600) waits for the run to end first.",
                Schema("""{"run":{"type":"string"},"wait_seconds":{"type":"integer"}}""", "run"),
                RunStatusAsync
            ),
            new(
                "list_runs",
                "The latest runs, newest first: id, state, suite, setup and who started them.",
                Schema("""{"limit":{"type":"integer"}}"""),
                ListRunsAsync
            ),
            new(
                "list_run_files",
                "A run's files: each test's folder with failure.txt, step screenshots (step-NN-app.png), control trees (step-NN-app.tree.json.gz), logs and the report.",
                Schema("""{"run":{"type":"string"}}""", "run"),
                RunFilesAsync
            ),
            new(
                "read_run_file",
                "One of a run's files: a picture comes back as an image, a control tree (.tree.json.gz) as compact text, other files as text.",
                Schema("""{"run":{"type":"string"},"path":{"type":"string"}}""", "run", "path"),
                ReadRunFileAsync
            ),
            new("cancel_run", "Cancels a queued or running run.", Schema("""{"run":{"type":"string"}}""", "run"), CancelAsync),
            new(
                "get_computer",
                "Gets a virtual machine from a pool to use by hand, with its host running; it is thrown away when given back or after its hours.",
                Schema("""{"pool":{"type":"string"},"hours":{"type":"number"}}""", "pool"),
                GetComputerAsync
            ),
            new(
                "release_computer",
                "Gives back a virtual machine got by hand; it is thrown away.",
                Schema("""{"computer":{"type":"string"}}""", "computer"),
                ReleaseAsync
            ),
            new(
                "screenshot",
                "A picture of a computer's desktop (one in a run, got by hand, or this computer).",
                Schema(
                    """{"computer":{"type":"string","description":"A computer's name from list_computers; this computer when left out"}}"""
                ),
                ScreenshotAsync
            ),
            new(
                "list_apps",
                "The apps with an automation endpoint running on a computer: name, process and the endpoint's port the app tools take.",
                Schema(
                    """{"computer":{"type":"string","description":"A computer's name from list_computers; this computer when left out"}}"""
                ),
                ListAppsAsync
            ),
            new(
                "launch_app",
                "Starts an app with its automation endpoint on a computer whose host is up (one got with get_computer, one of a run, or this computer when computer is left out) and leaves it running; its port is for the app tools, and act close closes it. app is a name of the host's catalogue, an executable on that computer, or with folder a path within folder: a folder on the computer this tool runs on, such as an app's build output, copied there first (once for each content). front starts it in front instead of behind the window in front. Needs the tester role.",
                Schema(
                    """{"computer":{"type":"string"},"app":{"type":"string"},"folder":{"type":"string"},"arguments":{"type":"array","items":{"type":"string"}},"front":{"type":"boolean"}}""",
                    "app"
                ),
                LaunchAppAsync
            ),
            new(
                "app_tree",
                "An app's windows and controls as compact text, one control per line: its target (name path), type, text, value and state. find keeps only the controls whose name, type or text contain it, each with its full target: the quick way to a control. target narrows it to a control's subtree, depth limits it (0, the default: all). Controls on a tab not shown are [hidden]: select their tab first (act select, target the tab control, item the tab's text). computer: this computer when left out.",
                Schema(
                    """{"computer":{"type":"string"},"port":{"type":"integer"},"find":{"type":"string"},"target":{"type":"string"},"depth":{"type":"integer"}}""",
                    "port"
                ),
                AppTreeAsync
            ),
            new(
                "describe_control",
                "One control of an app: what it is, its text, value and state, its capabilities and properties, and every target that finds it, the most stable first. The way to read a control back. computer: this computer when left out.",
                Schema("""{"computer":{"type":"string"},"port":{"type":"integer"},"target":{"type":"string"}}""", "port", "target"),
                DescribeAsync
            ),
            new(
                "app_picture",
                "A picture of an app's window, or of one of its controls.",
                Schema("""{"computer":{"type":"string"},"port":{"type":"integer"},"target":{"type":"string"}}""", "port"),
                AppPictureAsync
            ),
            new(
                "start_recording",
                "Starts recording what a person does in an app, as test steps; stop_recording gives them as test code.",
                Schema("""{"computer":{"type":"string"},"port":{"type":"integer"}}""", "port"),
                StartRecordingAsync
            ),
            new(
                "stop_recording",
                "Stops recording an app and gives what was done as a C# test method named as given.",
                Schema("""{"computer":{"type":"string"},"port":{"type":"integer"},"name":{"type":"string"}}""", "port"),
                StopRecordingAsync
            ),
            new(
                "act",
                "Acts on an app of any computer whose host is up (this one when computer is left out), through the server, as `unison app` does on its own computer; it needs the tester role. call is the endpoint's method without Async: invoke (a click), setValue (target, value), setChecked, select (target, item: an item's text), keys (target, keys like \"Ctrl+S\"), type, menu (path \"File/Open\"), answer (button, for a dialog), dialogs, errors, get (target, property: a .NET property name such as Text, case-sensitive), close; or an app service's prefix.Method. Parameters are named. After an action on a target, the answer ends with that control's state. A wrong call answers with the valid ones.",
                Schema(
                    """{"computer":{"type":"string"},"port":{"type":"integer"},"call":{"type":"string"},"parameters":{"type":"object"}}""",
                    "port",
                    "call"
                ),
                ActAsync
            ),
        ];

    public void List(Utf8JsonWriter writer)
    {
        writer.WriteStartArray("tools");
        foreach (Tool tool in Tools)
        {
            writer.WriteStartObject();
            writer.WriteString("name", tool.Name);
            writer.WriteString("description", tool.Description);
            writer.WritePropertyName("inputSchema");
            // Written again rather than as it is: a message is one line, and a schema may span several.
            using JsonDocument schema = JsonDocument.Parse(tool.Schema);
            schema.RootElement.WriteTo(writer);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    public async Task<Action<Utf8JsonWriter>> CallAsync(JsonElement parameters)
    {
        string name = parameters.GetProperty("name").GetString() ?? "";
        JsonElement arguments = parameters.TryGetProperty("arguments", out JsonElement given) ? given : default;
        Tool tool = Tools.FirstOrDefault(each => each.Name == name) ?? throw new KeyNotFoundException($"No tool {name}.");
        Answer answer;
        try
        {
            answer = await tool.Call(arguments);
        }
        catch (Exception exception)
            when (exception
                    is ArgumentException
                        or InvalidOperationException
                        or IOException
                        or TimeoutException
                        or UnauthorizedAccessException
                        or KeyNotFoundException
                        or StreamJsonRpc.RemoteRpcException
                        or StreamJsonRpc.ConnectionLostException
                        or ObjectDisposedException
                        or System.Net.Sockets.SocketException
                        or System.Net.WebSockets.WebSocketException
            )
        {
            if (exception is StreamJsonRpc.ConnectionLostException or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
                Forget();
            answer = new Answer(exception.Message, Failed: true);
        }
        return writer =>
        {
            writer.WriteStartArray("content");
            if (answer.Text is { } text)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "text");
                writer.WriteString("text", text);
                writer.WriteEndObject();
            }
            if (answer.Png is { } png)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "image");
                writer.WriteString("mimeType", "image/png");
                writer.WriteBase64String("data", png);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteBoolean("isError", answer.Failed);
        };
    }

    private static async Task<Answer> RenderFormAsync(JsonElement arguments)
    {
        var report = await RenderForm.ExecuteAsync([
            "render-form",
            arguments.GetProperty("input").GetString()!,
            .. Texts(arguments, "options"),
        ], persistent: true);
        var results = report["results"]!.AsArray();
        // Keep large batch replies useful to agents without serializing every
        // control and changed tile. Single renders retain normal detail.
        int remaining = 1000;
        foreach (var result in results)
        {
            if (result?["render"] is not System.Text.Json.Nodes.JsonObject render)
                continue;
            foreach (string field in new[] { "controls", "issues", "layoutChanges", "regions" })
            {
                var parent = field == "regions" ? render["comparison"]?.AsObject() : render;
                if (parent?[field] is not System.Text.Json.Nodes.JsonArray items)
                    continue;
                if (items.Count > remaining)
                {
                    parent[field + "Omitted"] = items.Count;
                    parent.Remove(field);
                    report["compact"] = true;
                }
                else
                    remaining -= items.Count;
            }
        }
        var first = results.FirstOrDefault(r => r!["success"]!.GetValue<bool>());
        var path = Text(arguments, "image") switch
        {
            "none" => null,
            "diff" => first?["render"]?["diff"],
            "overlay" => first?["render"]?["overlay"],
            _ => first?["output"],
        };
        if (path != null && new FileInfo(path.GetValue<string>()).Length > 8 * 1024 * 1024)
        {
            report["imageOmitted"] = "Image exceeds 8 MiB. Open the reported local file.";
            path = null;
        }
        return new Answer(
            report.ToJsonString(),
            path == null ? null : await File.ReadAllBytesAsync(path.GetValue<string>(), RenderForm.Cancellation.Value),
            !report["success"]!.GetValue<bool>()
        );
    }

    // ---- The server ---------------------------------------------------------------------------------------------------

    /// <summary>The server, signed in to once and again after a lost connection, as the command line would.</summary>
    private async Task<IAutomationServer> ServerAsync()
    {
        await _connecting.WaitAsync();
        try
        {
            _client ??= await Program.SignInAsync(WithEnvironment(args));
            return _client.Server;
        }
        finally
        {
            _connecting.Release();
        }
    }

    /// <summary>
    /// The command line's own options, else the server from the environment, as a plugin's settings cannot say it:
    /// <c>UNISON_SERVER</c>, <c>UNISON_USER</c>, <c>UNISON_FINGERPRINT</c> (the password is read
    /// from <c>UNISON_PASSWORD</c> as always). With none, this computer's own server.
    /// </summary>
    private static string[] WithEnvironment(string[] given)
    {
        if (
            Array.IndexOf(given, "--server") >= 0
            || Environment.GetEnvironmentVariable("UNISON_SERVER") is not { Length: > 0 } server
        )
            return given;
        List<string> args = [.. given, "--server", server];
        if (Environment.GetEnvironmentVariable("UNISON_USER") is { Length: > 0 } user)
            args.AddRange(["--user", user]);
        if (Environment.GetEnvironmentVariable("UNISON_FINGERPRINT") is { Length: > 0 } fingerprint)
            args.AddRange(["--fingerprint", fingerprint]);
        return [.. args];
    }

    private void Forget()
    {
        _client?.Dispose();
        _client = null;
        lock (_views)
            _views.Clear();
    }

    private async Task<Answer> ServerInfoAsync()
    {
        ServerInfo info = await (await ServerAsync()).InfoAsync();
        StringBuilder text = new();
        text.AppendLine(
            $"{info.Name} {info.Version} ({(info.Local ? "this computer's own" : "shared")}), {info.Platform}; signed in as {info.User} ({info.Role})"
        );
        text.AppendLine($"Setups: {(info.Setups.Count == 0 ? "none" : string.Join(", ", info.Setups))}");
        foreach (ServerPool pool in info.Pools)
            text.AppendLine(
                $"Pool {pool.Name}: {pool.Os}, {pool.Running}/{pool.Max} running, {pool.MemoryMb} MB, {pool.Cpus} processors{(pool.RunsOnly ? ", runs only" : "")}"
            );
        return new Answer(text.ToString().TrimEnd());
    }

    private async Task<Answer> ComputersAsync()
    {
        IReadOnlyList<ServerComputer> computers = await (await ServerAsync()).ComputersAsync();
        return new Answer(
            string.Join(
                "\n",
                computers.Select(computer =>
                    $"{computer.Name}  {computer.Kind}  {computer.State}{(computer.UsedBy is { } user ? $"  used by {user}" : "")}{(computer.Pool is { } pool ? $"  pool {pool}" : "")}{(computer.Until is { } until ? $"  until {until:yyyy-MM-dd HH:mm}" : "")}"
                )
            )
        );
    }

    private async Task<Answer> SuitesAsync()
    {
        IReadOnlyList<ServerSuite> suites = await (await ServerAsync()).SuitesAsync();
        return new Answer(
            suites.Count == 0
                ? "No suites yet."
                : string.Join(
                    "\n",
                    suites.Select(suite =>
                        suite.Latest is { } latest
                            ? $"{suite.Name}  version {latest.Version}  {latest.Tests} tests, {ActorPlan.Computers(latest.ComputersNeeded, latest.ComputersUsable)}  added {latest.Added:yyyy-MM-dd HH:mm} by {latest.AddedBy}"
                            : suite.Name
                    )
                )
        );
    }

    private async Task<Answer> ListTestsAsync(JsonElement arguments)
    {
        IReadOnlyList<TestInfo> tests = await (await ServerAsync()).TestsAsync(Text(arguments, "suite")!, Text(arguments, "version"));
        return new Answer(string.Join("\n", tests.Select(Describe)));
    }

    private static string Describe(TestInfo test)
    {
        StringBuilder line = new(test.Name);
        if (test.Id != test.Name)
            line.Append($"  ({test.Id})");
        if ((test.Tags ?? []).Count > 0)
            line.Append($"  [{string.Join(", ", test.Tags!)}]");
        if (test.Scenario is { } scenario)
            line.Append($"  scenario {scenario}");
        if (test.Case is { } testCase)
            line.Append($"  case {testCase}");
        if (test.Skip is { } skip)
            line.Append($"  skipped: {skip}");
        if (test.Explicit)
            line.Append("  explicit (runs only when named)");
        if (test.Retries is { } retries)
            line.Append($"  retries {retries.ToString(CultureInfo.InvariantCulture)}");
        if (test.TimeoutSeconds is { } timeout)
            line.Append($"  timeout {timeout.ToString(CultureInfo.InvariantCulture)} s");
        if ((test.Actors ?? []).Count > 0)
            line.Append($"  needs {ActorPlan.Describe(test.Actors!)}");
        foreach (TestParameter parameter in test.Parameters ?? [])
            line.Append(
                $"\n    parameter {parameter.Name} = {parameter.Default}{((parameter.Choices ?? []).Count > 0 ? $" (one of {string.Join(", ", parameter.Choices!)})" : "")}"
            );
        return line.ToString();
    }

    private async Task<Answer> SetupsAsync()
    {
        IReadOnlyList<ServerSetup> setups = await (await ServerAsync()).SetupsAsync();
        return new Answer(
            setups.Count == 0
                ? "No saved setups."
                : string.Join(
                    "\n",
                    setups.Select(setup =>
                        $"{setup.Name}: {string.Join(", ", setup.Slots())}{(setup.Owner is { } owner ? $"  (by {owner})" : "")}"
                    )
                )
        );
    }

    private async Task<Answer> RunTestsAsync(JsonElement arguments)
    {
        IAutomationServer server = await ServerAsync();
        string? project = Text(arguments, "project");
        string? suite = Text(arguments, "suite");
        string? version = Text(arguments, "version");
        if (project is not null)
        {
            ServerInfo info = await server.InfoAsync();
            BuiltSuite built = await new TestProjects().BuildAsync(
                Path.GetFullPath(project),
                info.Platform.Length > 0 ? info.Platform : "win-x64",
                [],
                120,
                Console.Error.WriteLine
            );
            await using (built.Bundle)
            {
                ServerSuite kept = await _client!.AddSuiteAsync(built.Bundle);
                (suite, version) = (kept.Name, kept.Latest!.Version);
            }
        }
        if (suite is null)
            throw new ArgumentException("Give a project (a .csproj) or a suite.");
        List<string> vms = Texts(arguments, "vms");
        List<string> computers = Texts(arguments, "computers");
        bool here =
            arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("this_computer", out JsonElement flag)
            && flag.GetBoolean();
        string? setup = Text(arguments, "setup");
        ServerSetup? chosen =
            setup is null && (here || vms.Count > 0 || computers.Count > 0)
                ? new ServerSetup(
                    "",
                    here,
                    vms.Count > 0
                        ?
                        [
                            .. vms.Select(vm =>
                                vm.LastIndexOf(':') is > 0 and var colon
                                    ? new SetupVms(vm[..colon], int.Parse(vm[(colon + 1)..], CultureInfo.InvariantCulture))
                                    : new SetupVms(vm, 1)
                            ),
                        ]
                        : null,
                    computers.Count > 0 ? computers : null
                )
                : null;
        if (setup is null && chosen is null)
            throw new ArgumentException("Give a setup, or computers: this_computer, vms or computers.");
        TestFilter filter = new(
            Texts(arguments, "tests"),
            Texts(arguments, "tags"),
            Texts(arguments, "exclude_tags"),
            Texts(arguments, "scenarios")
        );
        Dictionary<string, string>? values =
            arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("parameters", out JsonElement given)
            && given.ValueKind == JsonValueKind.Object
                ? given.EnumerateObject().ToDictionary(each => each.Name, each => each.Value.ToString())
                : null;
        RunRequest request = new(
            suite,
            version,
            filter.All ? null : filter,
            setup,
            chosen,
            Parameters: values,
            Speed: Text(arguments, "speed") is { } speed
                ? Pace.Parse(speed) ?? throw new ArgumentException("speed is full, watchable or slow.")
                : RunSpeed.Full,
            Via: Via,
            Retries: Number(arguments, "retries"),
            TestTimeoutSeconds: Number(arguments, "test_timeout_seconds"),
            FailFast: Flag(arguments, "fail_fast"),
            RerunFailed: Text(arguments, "rerun_failed")
        );
        RunPlan plan = await server.PlanAsync(request);
        if (plan.Problem is not null)
            return new Answer($"It cannot run: {plan.Problem}", Failed: true);
        ServerRun run = await server.StartRunAsync(request);
        return new Answer(
            $"Run {run.Id}: {run.State}. {plan.Tests.Count} tests of {plan.Suite} {plan.Version} on {plan.Setup} ({string.Join(", ", plan.Computers)}). Follow it with run_status."
        );
    }

    private async Task<Answer> RunStatusAsync(JsonElement arguments)
    {
        IAutomationServer server = await ServerAsync();
        string id = Text(arguments, "run")!;
        int wait = Math.Clamp(Number(arguments, "wait_seconds") ?? 0, 0, 600);
        DateTime until = DateTime.UtcNow.AddSeconds(wait);
        ServerRun run;
        while (true)
        {
            run = (await server.RunsAsync()).FirstOrDefault(each => each.Id == id) ?? throw new ArgumentException($"No run {id}.");
            if (run.Finished || DateTime.UtcNow >= until)
                break;
            await Task.Delay(2000);
        }
        StringBuilder text = new($"Run {run.Id}: {run.State}");
        if (run.Message is { } message)
            text.Append($" ({message})");
        text.AppendLine($", {run.Suite} {run.Version} on {run.Setup}");
        IReadOnlyList<RunTest> results = await server.RunTestsAsync(id);
        text.AppendLine(string.Join(", ", results.GroupBy(test => test.Outcome).Select(group => $"{group.Count()} {group.Key}")));
        foreach (RunTest test in results)
        {
            text.Append($"  {test.Outcome, -8} {test.Name}");
            if (test.Attempt > 1)
                text.Append($"  on attempt {test.Attempt.ToString(CultureInfo.InvariantCulture)}");
            if (test.DurationMs > 0)
                text.Append($"  {(test.DurationMs / 1000).ToString("0.0", CultureInfo.InvariantCulture)} s");
            if (test.Intervened)
                text.Append("  (taken over)");
            if (test.Folder is { } folder)
                text.Append($"  files: {folder}");
            text.AppendLine();
            if (test.Error is { } error)
                text.AppendLine(
                    $"           {(test.Outcome == "Skipped" ? "skipped: " : "")}{error.Trim().Replace("\n", "\n           ", StringComparison.Ordinal)}"
                );
        }
        return new Answer(text.ToString().TrimEnd());
    }

    private async Task<Answer> ListRunsAsync(JsonElement arguments)
    {
        int limit = Math.Clamp(Number(arguments, "limit") ?? 10, 1, 100);
        IReadOnlyList<ServerRun> runs = await (await ServerAsync()).RunsAsync();
        return new Answer(
            runs.Count == 0
                ? "No runs yet."
                : string.Join(
                    "\n",
                    runs.Take(limit)
                        .Select(run =>
                            $"{run.Id}  {run.State, -11} {run.Suite} {run.Version}  on {run.Setup}  by {run.User}{(run.Via is { } via ? $" ({via})" : "")}  {run.Submitted:yyyy-MM-dd HH:mm}"
                        )
                )
        );
    }

    private async Task<Answer> RunFilesAsync(JsonElement arguments)
    {
        IReadOnlyList<HostFile> files = await (await ServerAsync()).RunFilesAsync(Text(arguments, "run")!);
        return new Answer(string.Join("\n", files.Select(file => $"{file.Path}  {file.Length:N0} bytes")));
    }

    private async Task<Answer> ReadRunFileAsync(JsonElement arguments)
    {
        IAutomationServer server = await ServerAsync();
        string run = Text(arguments, "run")!;
        string path = Text(arguments, "path")!;
        using MemoryStream content = new();
        while (true)
        {
            byte[] part = await server.ReadRunFileAsync(run, path, content.Length, 1 << 20);
            content.Write(part);
            if (part.Length < 1 << 20 || content.Length > 32 << 20)
                break;
        }
        byte[] bytes = content.ToArray();
        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return new Answer(null, bytes);
        if (path.EndsWith(".tree.json.gz", StringComparison.OrdinalIgnoreCase))
        {
            using GZipStream unzipped = new(new MemoryStream(bytes), CompressionMode.Decompress);
            using JsonDocument trees = JsonDocument.Parse(unzipped);
            StringBuilder text = new();
            foreach (JsonElement window in trees.RootElement.EnumerateArray())
                Compact(window, 0, text);
            return new Answer(Limited(text.ToString()));
        }
        return new Answer(Limited(Encoding.UTF8.GetString(bytes)));
    }

    private async Task<Answer> CancelAsync(JsonElement arguments)
    {
        ServerRun run = await (await ServerAsync()).CancelAsync(Text(arguments, "run")!);
        return new Answer($"Run {run.Id}: {run.State}");
    }

    private async Task<Answer> GetComputerAsync(JsonElement arguments)
    {
        ServerComputer computer = await (await ServerAsync()).GetComputerAsync(
            Text(arguments, "pool")!,
            false,
            Number(arguments, "hours") ?? 2,
            null
        );
        return new Answer(
            $"{computer.Name}: {computer.State}, until {computer.Until:yyyy-MM-dd HH:mm}. Give it back with release_computer."
        );
    }

    private async Task<Answer> ReleaseAsync(JsonElement arguments)
    {
        string computer = Text(arguments, "computer")!;
        await (await ServerAsync()).ReleaseComputerAsync(computer);
        return new Answer($"{computer} given back.");
    }

    private async Task<Answer> ScreenshotAsync(JsonElement arguments) =>
        new(null, await (await ServerAsync()).ScreenshotAsync(await ComputerOfAsync(arguments)));

    // ---- Apps ---------------------------------------------------------------------------------------------------------

    private async Task<Answer> ListAppsAsync(JsonElement arguments)
    {
        IReadOnlyList<RunningApp> apps = await (await ServerAsync()).ComputerAppsAsync(await ComputerOfAsync(arguments));
        return new Answer(
            apps.Count == 0
                ? "No app with an automation endpoint runs there."
                : string.Join("\n", apps.Select(app => $"{app.App}  port {app.Port}  process {app.ProcessId}  {app.Executable}"))
        );
    }

    private async Task<Answer> LaunchAppAsync(JsonElement arguments)
    {
        IAutomationServer server = await ServerAsync();
        string computer = await ComputerOfAsync(arguments);
        string app = Text(arguments, "app") ?? throw new ArgumentException("Give the app.");
        AppLaunch launch = new(
            app,
            Texts(arguments, "arguments"),
            Front: arguments.TryGetProperty("front", out JsonElement front) && front.ValueKind == JsonValueKind.True
        );
        if (Text(arguments, "folder") is { Length: > 0 } folder)
        {
            string full = Path.GetFullPath(folder);
            if (!File.Exists(Path.Combine(full, app)))
                throw new ArgumentException($"{app} is not in {full}.");
            string zip = Path.Combine(Path.GetTempPath(), $"unison-{Guid.NewGuid():N}.zip");
            try
            {
                ZipFile.CreateFromDirectory(full, zip, CompressionLevel.Fastest, false);
                await using FileStream bundle = File.OpenRead(zip);
                (string upload, string sha256) = await _client!.UploadAsync(bundle);
                launch = launch with { Upload = upload, Sha256 = sha256 };
            }
            finally
            {
                File.Delete(zip);
            }
        }
        RunningApp running = await server.LaunchAppAsync(computer, launch);
        return new Answer($"{running.App} runs on {computer}: port {running.Port}, process {running.ProcessId}. act close closes it.");
    }

    /// <summary>An app's view on the server, opened once per app and again when the server has closed it.</summary>
    private async Task<T> OnAppAsync<T>(JsonElement arguments, Func<IAutomationServer, string, Task<T>> call)
    {
        IAutomationServer server = await ServerAsync();
        (string Computer, int Port) app = (
            await ComputerOfAsync(arguments),
            Number(arguments, "port") ?? throw new ArgumentException("Give the app's port.")
        );
        for (int attempt = 0; ; attempt++)
        {
            string? view;
            lock (_views)
                _views.TryGetValue(app, out view);
            if (view is null)
            {
                view = await server.OpenAppAsync(app.Computer, app.Port);
                lock (_views)
                    _views[app] = view;
            }
            try
            {
                return await call(server, view);
            }
            catch (StreamJsonRpc.RemoteInvocationException expired)
                when (attempt == 0 && expired.Message.StartsWith("No such app view", StringComparison.Ordinal))
            {
                // The server closes a view unused for five minutes: open it again once.
                lock (_views)
                    _views.Remove(app);
            }
        }
    }

    private async Task<Answer> AppTreeAsync(JsonElement arguments)
    {
        IReadOnlyList<ControlNode> tree = await OnAppAsync(
            arguments,
            (server, view) => server.AppTreeAsync(view, Text(arguments, "target"), Number(arguments, "depth") ?? 0)
        );
        StringBuilder text = new();
        if (Text(arguments, "find") is { Length: > 0 } find)
        {
            // Only the controls that match, each on a line of its own with its full target.
            void Search(ControlNode node)
            {
                ControlInfo control = node.Control;
                if (
                    control.Name.Contains(find, StringComparison.OrdinalIgnoreCase)
                    || control.Type.Contains(find, StringComparison.OrdinalIgnoreCase)
                    || control.Text.Contains(find, StringComparison.OrdinalIgnoreCase)
                )
                    text.AppendLine(Line(control));
                foreach (ControlNode child in node.Children)
                    Search(child);
            }
            foreach (ControlNode node in tree)
                Search(node);
            return new Answer(text.Length == 0 ? $"No control's name, type or text contains \"{find}\"." : Limited(text.ToString()));
        }
        foreach (ControlNode node in tree)
            Compact(node, 0, text);
        return new Answer(Limited(text.ToString()));
    }

    /// <summary>The computer asked for, or the server's own when none is given or it is called "this".</summary>
    private async Task<string> ComputerOfAsync(JsonElement arguments)
    {
        if (Text(arguments, "computer") is { Length: > 0 } given && !given.Equals("this", StringComparison.OrdinalIgnoreCase))
            return given;
        IReadOnlyList<ServerComputer> computers = await (await ServerAsync()).ComputersAsync();
        return computers.FirstOrDefault(each => each.Kind == "this")?.Name
            ?? throw new ArgumentException("This server does not use its own computer: give a computer from list_computers.");
    }

    private async Task<Answer> DescribeAsync(JsonElement arguments)
    {
        ControlInfo control = await OnAppAsync(arguments, (server, view) => server.AppDescribeAsync(view, Text(arguments, "target")!));
        StringBuilder text = new();
        text.AppendLine(Line(control));
        if (control.Capabilities.Count > 0)
            text.AppendLine($"Can: {string.Join(", ", control.Capabilities)}");
        foreach (TargetChoice target in control.Targets ?? [])
            text.AppendLine($"Target: {target.Target}");
        foreach ((string name, string value) in control.Properties.Take(60))
            text.AppendLine($"  {name} = {value}");
        return new Answer(text.ToString().TrimEnd());
    }

    private async Task<Answer> AppPictureAsync(JsonElement arguments)
    {
        Picture picture = await OnAppAsync(arguments, (server, view) => server.AppPictureAsync(view, Text(arguments, "target")));
        return new Answer(null, picture.Png);
    }

    private async Task<Answer> StartRecordingAsync(JsonElement arguments)
    {
        await OnAppAsync(
            arguments,
            async (server, view) =>
            {
                await server.StartAppRecordingAsync(view);
                return 0;
            }
        );
        return new Answer("Recording. Ask the person to do the steps in the app, then call stop_recording.");
    }

    private async Task<Answer> StopRecordingAsync(JsonElement arguments)
    {
        RecordedTestCode recorded = await OnAppAsync(
            arguments,
            (server, view) => server.StopAppRecordingAsync(view, Text(arguments, "name") ?? "Recorded_steps")
        );
        return new Answer(recorded.Actions.Count == 0 ? "Nothing was recorded." : recorded.Code);
    }

    private async Task<Answer> ActAsync(JsonElement arguments)
    {
        Dictionary<string, JsonElement> parameters =
            arguments.TryGetProperty("parameters", out JsonElement given) && given.ValueKind == JsonValueKind.Object
                ? given.EnumerateObject().ToDictionary(each => each.Name, each => each.Value.Clone())
                : [];
        string call = Text(arguments, "call")!;
        AppCalls.Check(call, parameters.Keys);
        string? answer;
        try
        {
            answer = await OnAppAsync(arguments, (server, view) => server.AppCallAsync(view, call, Json(parameters)));
        }
        catch (StreamJsonRpc.RemoteInvocationException failed)
            when (failed.Message.Contains("No method by the name", StringComparison.Ordinal))
        {
            return new Answer(
                $"The app has no call {call}. Its UI calls: {string.Join(", ", Commands.List().Select(each => each.Split(' ')[0]))}; and its own services' prefix.Method.",
                Failed: true
            );
        }
        string text = answer is { } value ? Limited(value) : "Done.";
        // After an action on a control, its state now, so that a value set or an item chosen shows what it became.
        if (
            parameters.TryGetValue("target", out JsonElement target)
            && target.ValueKind == JsonValueKind.String
            && !call.Equals("describe", StringComparison.OrdinalIgnoreCase)
            && !call.Equals("get", StringComparison.OrdinalIgnoreCase)
            && !call.Equals("close", StringComparison.OrdinalIgnoreCase)
        )
        {
            try
            {
                ControlInfo now = await OnAppAsync(arguments, (server, view) => server.AppDescribeAsync(view, target.GetString()!));
                text += Environment.NewLine + "Now: " + Line(now);
            }
            catch (StreamJsonRpc.RemoteRpcException)
            {
                // The control may be gone with the action (a dialog closed): the action's answer is enough.
            }
        }
        return new Answer(text);
    }

    private static string Json(Dictionary<string, JsonElement> parameters)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            foreach ((string name, JsonElement value) in parameters)
            {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // ---- Compact text -------------------------------------------------------------------------------------------------

    /// <summary>One control as a line: its path, type, text and value, and what is unusual about its state.</summary>
    private static string Line(ControlInfo control)
    {
        StringBuilder line = new(control.Path.Length > 0 ? control.Path : control.Name);
        line.Append($" ({control.Type})");
        if (control.Text.Length > 0)
            line.Append($" \"{Short(control.Text)}\"");
        if (control.Value is { } value && value != control.Text)
            line.Append($" = \"{Short(value)}\"");
        if (control.Checked is { } isChecked)
            line.Append(isChecked ? " [checked]" : " [unchecked]");
        if (!control.Enabled)
            line.Append(" [disabled]");
        if (!control.Visible)
            line.Append(" [hidden]");
        if (control.Focused)
            line.Append(" [focused]");
        return line.ToString();
    }

    private static void Compact(ControlNode node, int depth, StringBuilder text)
    {
        text.Append(' ', depth * 2).AppendLine(Line(node.Control));
        foreach (ControlNode child in node.Children)
            Compact(child, depth + 1, text);
    }

    /// <summary>A step's saved tree (camel-case JSON of <see cref="ControlNode"/>), as compact as a live one.</summary>
    private static void Compact(JsonElement node, int depth, StringBuilder text)
    {
        JsonElement control = node.GetProperty("control");
        string Of(string name) =>
            control.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        bool Is(string name) => control.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;
        StringBuilder line = new(Of("path").Length > 0 ? Of("path") : Of("name"));
        line.Append($" ({Of("type")})");
        if (Of("text").Length > 0)
            line.Append($" \"{Short(Of("text"))}\"");
        if (Of("value") is { Length: > 0 } value && value != Of("text"))
            line.Append($" = \"{Short(value)}\"");
        if (control.TryGetProperty("enabled", out _) && !Is("enabled"))
            line.Append(" [disabled]");
        if (control.TryGetProperty("visible", out _) && !Is("visible"))
            line.Append(" [hidden]");
        text.Append(' ', depth * 2).AppendLine(line.ToString());
        if (node.TryGetProperty("children", out JsonElement children))
            foreach (JsonElement child in children.EnumerateArray())
                Compact(child, depth + 1, text);
    }

    private static string Short(string text)
    {
        string one = text.Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ⏎ ", StringComparison.Ordinal);
        return one.Length > 80 ? one[..77] + "..." : one;
    }

    /// <summary>Long answers cut at about 40,000 characters, saying so: a subtree or a file's part can be asked for.</summary>
    private static string Limited(string text) =>
        text.Length <= 40_000
            ? text
            : text[..40_000] + $"\n... cut: {text.Length - 40_000:N0} more characters. Ask for a target's subtree or a smaller depth.";

    // ---- Arguments ----------------------------------------------------------------------------------------------------

    private static string? Text(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Number(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
            ? (int)Math.Round(value.GetDouble())
            : null;

    private static bool Flag(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(name, out JsonElement value)
        && value.ValueKind is JsonValueKind.True;

    private static List<string> Texts(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Select(each => each.GetString() ?? "").Where(each => each.Length > 0)]
            : [];

    /// <summary>A tool's input schema: an object with these properties, of which these are required.</summary>
    private static string Schema(string properties, params string[] required) =>
        $$"""{"type":"object","properties":{{{(properties.Trim().Length == 0 ? "" : properties.Trim()[1..^1])}}}{{(required.Length == 0 ? "" : $",\"required\":[{string.Join(",", required.Select(each => $"\"{each}\""))}]")}}}""";

    public void Dispose()
    {
        Forget();
        _connecting.Dispose();
    }
}
