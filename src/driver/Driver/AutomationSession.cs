using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>
/// A session of automation: the apps a test run or tool drives, on this computer for now, and what happened to them.
/// Every call and every event of its apps goes into one timeline; tests run through <see cref="TestAsync(string, Func{Task})"/> get a
/// folder of results each (their timeline, screenshots of their steps, what the apps showed and said when one failed),
/// and the session writes a report of them all (<c>report.html</c>) in <see cref="ResultsFolder"/>. Disposing it closes
/// the apps it launched (and only disconnects from those it attached to).
/// </summary>
public sealed class AutomationSession : IAsyncDisposable
{
    private readonly List<AutomatedApp> _apps = [];
    private readonly List<AppRecording> _videos = [];
    private readonly List<TimelineEntry> _timeline = [];
    private readonly List<TestResult> _tests = [];
    private readonly DateTimeOffset _started = DateTimeOffset.Now;
    private readonly object _lock = new();
    private readonly LiveFeed? _live;
    private TestResult? _test;
    private string? _step;
    private string? _results;

    /// <summary>A session.</summary>
    public AutomationSession(SessionOptions? options = null)
    {
        Options = options ?? new SessionOptions();
        ThisComputer = new Computer(this);
        _live = LiveFeed.FromEnvironment();
        _live?.Say("session", Options.Title, ResultsFolder);
    }

    /// <summary>How it behaves.</summary>
    public SessionOptions Options { get; }

    /// <summary>The computer the session runs on: its apps are launched and reached directly.</summary>
    public Computer ThisComputer { get; }

    /// <summary>The apps it drives now.</summary>
    public IReadOnlyList<AutomatedApp> Apps
    {
        get
        {
            lock (_lock)
                return [.. _apps];
        }
    }

    /// <summary>Everything that happened so far, oldest first.</summary>
    public IReadOnlyList<TimelineEntry> Timeline
    {
        get
        {
            lock (_lock)
                return [.. _timeline];
        }
    }

    /// <summary>The tests run so far, with how they ended.</summary>
    public IReadOnlyList<TestResult> Tests
    {
        get
        {
            lock (_lock)
                return [.. _tests];
        }
    }

    /// <summary>
    /// Where the session writes its results: <see cref="SessionOptions.ResultsFolder"/> and the time it started, made
    /// when first needed.
    /// </summary>
    public string ResultsFolder
    {
        get
        {
            lock (_lock)
            {
                if (_results is null)
                {
                    string root =
                        Options.ResultsFolder
                        ?? Environment.GetEnvironmentVariable("UNISON_RESULTS")
                        ?? Path.Combine(Environment.CurrentDirectory, "automation-results");
                    _results = NewFolder(root, _started.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
                }
                return _results;
            }
        }
    }

    private static readonly object FolderLock = new();

    /// <summary>
    /// Makes a folder for a session named by its start time: that name when it is free, else with a number after it,
    /// so that sessions that start in the same second (tests in parallel) never share one.
    /// </summary>
    internal static string NewFolder(string root, string name)
    {
        lock (FolderLock)
        {
            for (int number = 1; ; number++)
            {
                string folder = Path.Combine(root, number == 1 ? name : $"{name}-{number.ToString(CultureInfo.InvariantCulture)}");
                if (Directory.Exists(folder))
                    continue;
                Directory.CreateDirectory(folder);
                return folder;
            }
        }
    }

    internal void Add(AutomatedApp app)
    {
        lock (_lock)
        {
            _apps.Add(app);
            if (Options.Recordings != ScreenRecordings.Never && !Options.ObserveOnly)
            {
                if (app.Computer.Info?.SupportsAppVideo != true || app.Computer.Host is null)
                    Note($"Video unavailable for {app.Name} on {app.Computer.Name}. Recording requires a video-enabled Windows x64 Host.");
                else
                {
                    string name = $"{_videos.Count + 1:00}-{Slug(app.Name)}--{Slug(app.Computer.Name)}";
                    _videos.Add(new AppRecording(this, app, name));
                }
            }
        }
        _live?.Say("app", app: new LiveApp(app.Name, app.Computer.Name, app.Computer.IsThisComputer, app.ProcessId, app.Port));
    }

    private readonly HashSet<AutomatedApp> _keptForClass = [];

    /// <summary>
    /// Keeps an app a test started open after the test, for the later tests of its class: it closes after the class's
    /// tear-down instead.
    /// </summary>
    public void KeepForClass(AutomatedApp app)
    {
        lock (_lock)
            _keptForClass.Add(app);
    }

    internal bool IsKeptForClass(AutomatedApp app)
    {
        lock (_lock)
            return _keptForClass.Contains(app);
    }

    /// <summary>The apps kept for the class that ends, no longer kept.</summary>
    internal List<AutomatedApp> TakeKeptForClass()
    {
        lock (_lock)
        {
            List<AutomatedApp> kept = [.. _keptForClass];
            _keptForClass.Clear();
            return kept;
        }
    }

    internal void Remove(AutomatedApp app)
    {
        lock (_lock)
        {
            _apps.Remove(app);
            foreach (AppRecording video in _videos)
                video.Stop(app);
        }
    }

    /// <summary>A unique name for an app in this session: its own, numbered from the second of the same name on.</summary>
    internal string NameFor(string name)
    {
        lock (_lock)
        {
            if (_apps.All(app => app.Name != name))
                return name;
            for (int n = 2; ; n++)
            {
                string numbered = $"{name} {n}";
                if (_apps.All(app => app.Name != numbered))
                    return numbered;
            }
        }
    }

    /// <summary>When the session began.</summary>
    internal DateTimeOffset Started => _started;

    internal void Record(
        AutomatedApp? app,
        DateTimeOffset time,
        TimelineKind kind,
        string text,
        TimeSpan? took,
        string? error,
        string? file = null
    )
    {
        TimelineEntry entry = new(time, app?.Name ?? "", kind, text.Trim(), took?.TotalMilliseconds, error, file);
        TestResult? test;
        lock (_lock)
        {
            if (kind == TimelineKind.Step && _test is { } running)
                CloseStep(running, time);
            _timeline.Add(entry);
            _test?.Add(entry);
            test = _test;
        }
        if (test is not null && !Options.ObserveOnly)
            WriteJournal(test, entry);
        _live?.Say("entry", test: test is null ? null : Live(test), entry: entry);
    }

    /// <summary>The test's step that is still open, if any, takes its duration: from its start to <paramref name="end"/>.</summary>
    private void CloseStep(TestResult test, DateTimeOffset end)
    {
        lock (_lock)
        {
            if (test.CloseStep(end) is not ({ } open, { } closed))
                return;
            int at = _timeline.LastIndexOf(open);
            if (at >= 0)
                _timeline[at] = closed;
        }
    }

    /// <summary>
    /// Waits until a condition holds, asking it again every 100 ms; fails when <paramref name="within"/> runs out (the
    /// session's <see cref="SessionOptions.ExpectTimeout"/> when null), saying what it waited for.
    /// </summary>
    public Task WaitUntilAsync(
        Func<Task<bool>> condition,
        string what,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    ) => WaitForAsync(condition, met => met, what, within, cancellation);

    /// <summary>
    /// Runs checks (<see cref="Check"/>, expectations) until they all hold, every 100 ms; fails when <paramref name="within"/>
    /// runs out (the session's <see cref="SessionOptions.ExpectTimeout"/> when null) with the last check that failed.
    /// </summary>
    public async Task WaitUntilAsync(Func<Task> checks, string what, TimeSpan? within = null, CancellationToken cancellation = default) =>
        await WaitForAsync(
                async () =>
                {
                    await checks().ConfigureAwait(false);
                    return true;
                },
                passed => passed,
                what,
                within,
                cancellation
            )
            .ConfigureAwait(false);

    /// <summary>
    /// Reads a value until it is as wanted, every 100 ms; that value. Fails when <paramref name="within"/> runs out (the
    /// session's <see cref="SessionOptions.ExpectTimeout"/> when null) with the value it had last. A read that throws
    /// (its checks fail, the app's service is not there yet) counts as not yet, but for <see cref="Check.FailNow"/>.
    /// </summary>
    public async Task<T> WaitForAsync<T>(
        Func<Task<T>> read,
        Func<T, bool> wanted,
        string what,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
    {
        TimeSpan limit = within ?? Options.ExpectTimeout;
        DateTimeOffset start = DateTimeOffset.Now;
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        string last = "it was never read";
        while (true)
        {
            try
            {
                T value = await read().ConfigureAwait(false);
                if (wanted(value))
                {
                    Record(null, start, TimelineKind.Read, $"Wait until {what}", clock.Elapsed, null);
                    return value;
                }
                last = value is bool ? "it did not" : $"it was {Check.Show(value)}";
            }
            catch (Exception failed)
                when (failed is not CheckFailedException { Now: true }
                    && (failed is not OperationCanceledException || !cancellation.IsCancellationRequested)
                )
            {
                last = Reason(failed);
            }
            if (clock.Elapsed >= limit)
            {
                string error = FormattableString.Invariant($"Waited {limit.TotalSeconds:0.#} s for {what}; {last}");
                Record(null, start, TimelineKind.Read, $"Wait until {what}", clock.Elapsed, error);
                throw new CheckFailedException(error);
            }
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Asks a condition every 100 ms for all of <paramref name="during"/>; fails as soon as it does not hold (or its
    /// checks fail), saying when: for what must not happen, such as a notification that should not appear.
    /// </summary>
    public async Task StaysTrueAsync(Func<Task<bool>> condition, string what, TimeSpan during, CancellationToken cancellation = default)
    {
        DateTimeOffset start = DateTimeOffset.Now;
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            string? broken = null;
            try
            {
                if (!await condition().ConfigureAwait(false))
                    broken = "it stopped";
            }
            catch (Exception failed)
                when (failed is not CheckFailedException { Now: true }
                    && (failed is not OperationCanceledException || !cancellation.IsCancellationRequested)
                )
            {
                broken = Reason(failed);
            }
            if (broken is not null)
            {
                string error = FormattableString.Invariant(
                    $"Expected {what} for {during.TotalSeconds:0.#} s; after {clock.Elapsed.TotalSeconds:0.#} s {broken}"
                );
                Record(null, start, TimelineKind.Read, $"Stays {what}", clock.Elapsed, error);
                throw new CheckFailedException(error);
            }
            if (clock.Elapsed >= during)
            {
                Record(null, start, TimelineKind.Read, $"Stays {what}", clock.Elapsed, null);
                return;
            }
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs checks (<see cref="Check"/>, expectations) every 100 ms for all of <paramref name="during"/>; fails as soon
    /// as one fails.
    /// </summary>
    public Task StaysTrueAsync(Func<Task> checks, string what, TimeSpan during, CancellationToken cancellation = default) =>
        StaysTrueAsync(
            async () =>
            {
                await checks().ConfigureAwait(false);
                return true;
            },
            what,
            during,
            cancellation
        );

    /// <summary>Why a read or check failed: the message of the library's failures, the type too of any other.</summary>
    private static string Reason(Exception failed) =>
        failed is CheckFailedException or AutomationFailedException ? failed.Message : $"{failed.GetType().Name}: {failed.Message}";

    private readonly object _journalLock = new();
    private StreamWriter? _journal;

    /// <summary>Appends an entry to the run's journal as it happens, so that what ran is there even if the run dies.</summary>
    private void WriteJournal(TestResult test, TimelineEntry entry)
    {
        try
        {
            string line = System.Text.Json.JsonSerializer.Serialize(
                new JournalLine(test.Number, test.Name, test.Outcome, entry),
                DriverJson.Default.JournalLine
            );
            lock (_journalLock)
            {
                _journal ??= new StreamWriter(Path.Combine(ResultsFolder, "journal.jsonl"), append: true, new UTF8Encoding(false))
                {
                    AutoFlush = true,
                };
                _journal.WriteLine(line);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // The journal never fails a test.
        }
    }

    private static LiveTest Live(TestResult test) =>
        new(test.Number, test.Name, test.Folder, test.Outcome, test.Ended ? test.Duration.TotalMilliseconds : 0, test.Error, test.Attempt);

    /// <summary>Writes a note of the test's own into the timeline.</summary>
    public void Note(string text) => Record(null, DateTimeOffset.Now, TimelineKind.Note, text, null, null);

    /// <summary>
    /// Keeps a figure the running test measured, so that its results show it as a figure and compare it across runs.
    /// </summary>
    /// <param name="name">What it is, in words.</param>
    /// <param name="value">Its value.</param>
    /// <param name="unit">Its unit.</param>
    /// <param name="good">Whether it met what the test expects; null when the test does not judge it.</param>
    public void Metric(string name, double value, string unit = "", bool? good = null)
    {
        Current?.AddMetric(new TestMetric(name, value, unit, good));
        Note(FormattableString.Invariant($"{name}: {value:0.###}{(unit.Length > 0 ? " " + unit : "")}"));
    }

    /// <summary>The test running now, or null between tests.</summary>
    public TestResult? Current
    {
        get
        {
            lock (_lock)
                return _test;
        }
    }

    /// <summary>
    /// Where a file of evidence goes: the running test's folder, else the session's. A name may hold folders; they
    /// are made.
    /// </summary>
    public string PathFor(string name)
    {
        string path = Path.Combine(Current?.Folder ?? ResultsFolder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    /// <summary>
    /// Keeps a file of evidence (a CSV, a log, what an app answered) with the running test, linked from its timeline
    /// and the report under <paramref name="text"/>; its path.
    /// </summary>
    public string Attach(string name, byte[] content, string? text = null)
    {
        string path = PathFor(name);
        File.WriteAllBytes(path, content);
        Attached(path, text ?? name);
        return path;
    }

    /// <summary>Keeps text as a file of evidence with the running test (UTF-8); its path.</summary>
    public string Attach(string name, string content, string? text = null) => Attach(name, new UTF8Encoding(false).GetBytes(content), text);

    /// <summary>
    /// Links a file already written with <see cref="PathFor"/> into the running test's timeline and the report, or
    /// copies one from elsewhere there first; its path.
    /// </summary>
    public string AttachFile(string path, string? text = null)
    {
        string full = Path.GetFullPath(path);
        string folder = Path.GetFullPath(Current?.Folder ?? ResultsFolder);
        if (!full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            string copy = PathFor(Path.GetFileName(full));
            File.Copy(full, copy, true);
            full = copy;
        }
        Attached(full, text ?? Path.GetFileName(full));
        return full;
    }

    private void Attached(string path, string text, TimelineKind kind = TimelineKind.Note)
    {
        string folder = Path.GetFullPath(Current?.Folder ?? ResultsFolder);
        string relative = path.Substring(folder.Length).TrimStart(Path.DirectorySeparatorChar).Replace('\\', '/');
        Record(null, DateTimeOffset.Now, kind, text, null, null, relative);
    }

    /// <summary>
    /// Keeps figures the test measured as a chart in the report, a line for each series over the first column (a
    /// time, a sample number), and as a CSV file beside it; its path. A missing figure is NaN.
    /// </summary>
    /// <param name="name">The CSV file's name.</param>
    /// <param name="title">The chart's title.</param>
    /// <param name="columns">The first column's name, then each series'.</param>
    /// <param name="rows">One row per point: the first column's value, then each series'.</param>
    public string Chart(string name, string title, IReadOnlyList<string> columns, IEnumerable<IReadOnlyList<double>> rows)
    {
        StringBuilder csv = new();
        csv.AppendLine(string.Join(",", columns.Select(Csv)));
        foreach (IReadOnlyList<double> row in rows)
            csv.AppendLine(
                string.Join(",", row.Select(value => double.IsNaN(value) ? "" : value.ToString("R", CultureInfo.InvariantCulture)))
            );
        string path = PathFor(name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? name : name + ".csv");
        File.WriteAllText(path, csv.ToString(), new UTF8Encoding(false));
        Attached(path, title, TimelineKind.Chart);
        return path;
    }

    private static string Csv(string text) => text.IndexOfAny([',', '"', '\n']) < 0 ? text : $"\"{text.Replace("\"", "\"\"")}\"";

    /// <summary>
    /// Ends the running test as not applicable where it runs (no administrator, no tool it needs), saying why: it
    /// counts as neither passed nor failed.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public void Skip(string reason) => throw new TestSkippedException(reason);

    // ---- Tests and steps --------------------------------------------------------------------------------------------

    /// <summary>
    /// Runs a test: its calls and the apps' events go into its own timeline, each step (<see cref="StepAsync"/>) gets a
    /// screenshot when <see cref="SessionOptions.ScreenshotSteps"/>, and when it fails the session keeps what the apps
    /// show and said (screenshots, errors, events, the threads' stacks) in the test's folder. The report is written
    /// again after each test. What the test threw is thrown again.
    /// </summary>
    public Task TestAsync(string name, Func<Task> body) => TestAsync(name, null, null, body);

    /// <summary>Runs a declared test, its actors on the computers given: as <see cref="TestAsync(string, Func{Task})"/>.</summary>
    internal Task TestAsync(TestInfo info, IReadOnlyDictionary<string, IReadOnlyList<string>> actors, Func<Task> body) =>
        TestAsync(info.Name, info.Id, actors, body);

    /// <summary>Records a declared test that could not run where it was to run, and why.</summary>
    internal TestResult NotRun(TestInfo info, string reason, IReadOnlyDictionary<string, IReadOnlyList<string>>? actors = null) =>
        NotStarted(info, actors, test => test.MarkNotRun(reason), $"Not run: {info.Name}: {reason}", reason);

    /// <summary>Records a declared test passed over without running, as not applicable where it was to run, and why.</summary>
    internal TestResult Skipped(TestInfo info, string reason, IReadOnlyDictionary<string, IReadOnlyList<string>>? actors = null) =>
        NotStarted(info, actors, test => test.Skip(reason), $"Skipped: {info.Name}: {reason}", reason);

    /// <summary>Records a declared test that failed before it could start, such as when its class's set-up failed, and why.</summary>
    internal TestResult FailedBefore(TestInfo info, string reason) =>
        NotStarted(info, null, test => test.Fail(reason), $"Failed: {info.Name}: {reason}", reason);

    private TestResult NotStarted(
        TestInfo info,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? actors,
        Action<TestResult> end,
        string text,
        string reason
    )
    {
        TestResult test;
        lock (_lock)
        {
            test = new TestResult(
                info.Name,
                _tests.Count + 1,
                DateTimeOffset.Now,
                ResultsFolderFor(info.Name, _tests.Count + 1),
                info.Id,
                actors
            );
            _tests.Add(test);
        }
        end(test);
        Record(null, test.Started, TimelineKind.Test, text, null, reason);
        _live?.Say("tested", test: Live(test));
        Report.WriteJson(this);
        return test;
    }

    private async Task TestAsync(string name, string? id, IReadOnlyDictionary<string, IReadOnlyList<string>>? actors, Func<Task> body)
    {
        TestResult test;
        lock (_lock)
        {
            test = new TestResult(name, _tests.Count + 1, DateTimeOffset.Now, ResultsFolderFor(name, _tests.Count + 1), id, actors);
            _tests.Add(test);
            _test = test;
            _step = null;
        }
        await MarkErrorsAsync().ConfigureAwait(false);
        _live?.Say("test", test: Live(test));
        Record(null, test.Started, TimelineKind.Test, $"Test: {name}", null, null);
        try
        {
            await body().ConfigureAwait(false);
            await EndStepAsync().ConfigureAwait(false);
            test.End(null);
        }
        catch (TestSkippedException skipped)
        {
            await EndStepAsync().ConfigureAwait(false);
            test.Skip(skipped.Message);
        }
        catch (Exception exception)
        {
            test.End(exception);
            await CollectAsync(test, exception).ConfigureAwait(false);
            throw;
        }
        finally
        {
            CloseStep(test, test.Started + test.Duration);
            await CaptionAsync(null).ConfigureAwait(false);
            Record(null, DateTimeOffset.Now, TimelineKind.Test, $"{test.Outcome}: {name}", test.Duration, test.Error);
            _live?.Say("tested", test: Live(test));
            lock (_lock)
            {
                _test = null;
                _step = null;
            }
            foreach (AutomatedApp app in Apps)
                app.Ui.EndErrors();
            Report.WriteJson(this);
        }
    }

    /// <summary>The errors the apps reported before the test are not the test's, except those an app's first test takes (<see cref="AppUi.MarkErrorsAsync"/>).</summary>
    private async Task MarkErrorsAsync()
    {
        foreach (AutomatedApp app in Apps.Where(app => app.Connected))
        {
            using System.Threading.CancellationTokenSource limit = new(Options.StepCallTimeout);
            try
            {
                await app.Ui.MarkErrorsAsync(limit.Token).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // An app that does not answer fails its test where it is used.
            catch (Exception)
#pragma warning restore CA1031
            { }
        }
    }

    private string ResultsFolderFor(string name, int number)
    {
        StringBuilder slug = new();
        foreach (char each in name)
        {
            if (char.IsLetterOrDigit(each))
                slug.Append(char.ToLowerInvariant(each));
            else if (slug.Length > 0 && slug[slug.Length - 1] != '-')
                slug.Append('-');
            if (slug.Length >= 60)
                break;
        }
        string folder = Path.Combine(ResultsFolder, $"{number:00}-{slug.ToString().Trim('-')}");
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>
    /// Begins a step of the test, in words (the one before it ends): it heads the calls after it in the timeline and the
    /// report, and is the caption beside the apps' cursor when they show it.
    /// </summary>
    public async Task StepAsync(string name)
    {
        await EndStepAsync().ConfigureAwait(false);
        lock (_lock)
            _step = name;
        Record(null, DateTimeOffset.Now, TimelineKind.Step, name, null, null);
        await FollowSpeedFileAsync().ConfigureAwait(false);
        await CaptionAsync(name).ConfigureAwait(false);
        // People watching read the step's caption before its first action.
        if (Pace.Shown)
            await Task.Delay(Pace.StepMs).ConfigureAwait(false);
    }

    private readonly object _speedLock = new();
    private RunSpeed? _speed;
    private bool _speedSet;
    private DateTime _speedFileTime;

    /// <summary>
    /// How fast the session acts now: <see cref="SessionOptions.Speed"/>, or the speed it changed to since; null when
    /// it leaves each app's own.
    /// </summary>
    public RunSpeed? Speed
    {
        get
        {
            lock (_speedLock)
                return _speedSet ? _speed : Options.Speed;
        }
    }

    /// <summary>The pace of <see cref="Speed"/>; full speed when it is null.</summary>
    internal Pace Pace => Speed is { } speed ? Pace.Of(speed) : Pace.Full;

    /// <summary>
    /// Goes at another speed from the next action on: every connected app is told at once, and those that connect later
    /// when they do. In the timeline as a note.
    /// </summary>
    public async Task SetSpeedAsync(RunSpeed speed)
    {
        lock (_speedLock)
        {
            if ((_speedSet ? _speed : Options.Speed) == speed)
                return;
            _speed = speed;
            _speedSet = true;
        }
        Note($"Speed: {speed}");
        if (Options.ObserveOnly)
            return;
        AutomationSettings change = new(Pace: Pace.Of(speed).Factor);
        await Task.WhenAll(
                Apps.Where(app => app.Connected)
                    .Select(async app =>
                    {
                        using System.Threading.CancellationTokenSource limit = new(Options.StepCallTimeout);
                        try
                        {
                            await app.Raw.SettingsAsync(change, limit.Token).ConfigureAwait(false);
                        }
                        catch (Exception exception)
                            when (exception
                                    is StreamJsonRpc.RemoteRpcException
                                        or StreamJsonRpc.ConnectionLostException
                                        or ObjectDisposedException
                                        or OperationCanceledException
                            )
                        {
                            // That app is gone or does not answer; the test says so if it matters.
                        }
                    })
            )
            .ConfigureAwait(false);
    }

    /// <summary>Takes the speed in <see cref="SessionOptions.SpeedFile"/> when the file changed since it was last read.</summary>
    internal async Task FollowSpeedFileAsync()
    {
        if (Options.SpeedFile is not { } file)
            return;
        RunSpeed? named;
        try
        {
            DateTime written = File.GetLastWriteTimeUtc(file);
            lock (_speedLock)
            {
                if (written == _speedFileTime)
                    return;
                _speedFileTime = written;
            }
            named = File.Exists(file) ? Pace.Parse(File.ReadAllText(file)) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Being written: read at the next action.
            lock (_speedLock)
                _speedFileTime = default;
            return;
        }
        if (named is { } speed)
            await SetSpeedAsync(speed).ConfigureAwait(false);
    }

    /// <summary>Before an action: the speed file followed.</summary>
    internal Task BeforeActionAsync() => FollowSpeedFileAsync();

    /// <summary>After an action: a pause for people watching, at a pace slower than full speed.</summary>
    internal Task AfterActionAsync(CancellationToken cancellation = default) =>
        Pace is { Shown: true } pace ? Task.Delay(pace.AfterActionMs, cancellation) : Task.CompletedTask;

    private async Task EndStepAsync()
    {
        string? step;
        TestResult? test;
        lock (_lock)
        {
            step = _step;
            test = _test;
            _step = null;
        }
        if (step is null || test is null || (!Options.ScreenshotSteps && !Options.TreeSteps))
            return;
        string what = $"step {test.Entries.Count(entry => entry.Kind == TimelineKind.Step):00}";
        List<Task> taking = [];
        foreach (AutomatedApp app in Apps.Where(app => app.Connected))
        {
            if (Options.ScreenshotSteps)
                taking.Add(ScreenshotAsync(app, test, what));
            if (Options.TreeSteps)
                taking.Add(SaveTreeAsync(app, test, what));
        }
        await Task.WhenAll(taking).ConfigureAwait(false);
    }

    /// <summary>
    /// The app's controls as they are, every window's whole tree, into the test's folder beside the step's screenshot
    /// (<see cref="StepTrees"/>). Not in the timeline: a viewer finds it by its name. A tree that cannot be read is left out.
    /// </summary>
    private async Task SaveTreeAsync(AutomatedApp app, TestResult test, string what)
    {
        try
        {
            using System.Threading.CancellationTokenSource limit = new(Options.StepCallTimeout);
            IReadOnlyList<ControlNode> tree = await app.Raw.TreeAsync(null, 0, limit.Token).ConfigureAwait(false);
            using FileStream file = File.Create(Path.Combine(test.Folder, StepTrees.FileName(Slug(what), Slug(app.Name))));
            StepTrees.Write(tree, file);
        }
        catch (Exception exception)
            when (exception
                    is StreamJsonRpc.RemoteRpcException
                        or StreamJsonRpc.ConnectionLostException
                        or ObjectDisposedException
                        or IOException
                        or OperationCanceledException
            )
        {
            // The step goes on without it; its screenshot says what the app showed.
        }
    }

    private async Task CaptionAsync(string? text)
    {
        await Task.WhenAll(
                Apps.Where(app => app.Connected)
                    .Select(async app =>
                    {
                        using System.Threading.CancellationTokenSource limit = new(Options.StepCallTimeout);
                        try
                        {
                            await app.Raw.CaptionAsync(text, limit.Token).ConfigureAwait(false);
                        }
                        catch (Exception exception)
                            when (exception
                                    is StreamJsonRpc.RemoteRpcException
                                        or StreamJsonRpc.ConnectionLostException
                                        or ObjectDisposedException
                                        or OperationCanceledException
                            )
                        {
                            // That app is gone or does not answer; the test says so if it matters.
                        }
                    })
            )
            .ConfigureAwait(false);
    }

    /// <summary>A screenshot of an app's main window into the test's folder, kept in its timeline.</summary>
    private async Task ScreenshotAsync(AutomatedApp app, TestResult test, string what)
    {
        string file = $"{Slug(what)}-{Slug(app.Name)}.png";
        try
        {
            using System.Threading.CancellationTokenSource limit = new(Options.StepCallTimeout);
            Picture picture;
            try
            {
                picture = await app.Raw.PictureAsync(null, SmallWidth, 0, limit.Token).ConfigureAwait(false);
            }
            catch (StreamJsonRpc.RemoteMethodNotFoundException)
            {
                // An endpoint of before pictures: the PNG alone, shown in the report as a link.
                picture = new Picture(await app.Raw.ScreenshotAsync(null, 0, limit.Token).ConfigureAwait(false), []);
            }
            File.WriteAllBytes(Path.Combine(test.Folder, file), picture.Png);
            if (picture.Small.Length > 0)
                File.WriteAllBytes(Path.Combine(test.Folder, Report.SmallOf(file)), picture.Small);
            Record(app, DateTimeOffset.Now, TimelineKind.Note, $"Screenshot: {what}", null, null, file);
        }
        catch (Exception exception)
            when (exception
                    is StreamJsonRpc.RemoteRpcException
                        or StreamJsonRpc.ConnectionLostException
                        or ObjectDisposedException
                        or IOException
                        or OperationCanceledException
            )
        {
            Record(app, DateTimeOffset.Now, TimelineKind.Note, $"No screenshot: {what}", null, exception.Message);
        }
    }

    /// <summary>How wide the report's pictures are, in pixels: the JPEGs it holds, each linked to its full PNG.</summary>
    private const int SmallWidth = 560;

    /// <summary>
    /// Places the apps' windows side by side, in columns of equal width across each computer's primary screen, in the
    /// order they were launched or attached; for people watching a run, and for screenshots that show each app whole.
    /// </summary>
    public async Task TileAsync(System.Threading.CancellationToken cancellation = default)
    {
        foreach (IGrouping<Computer, AutomatedApp> computer in Apps.Where(app => app.Connected).GroupBy(app => app.Computer))
        {
            AutomatedApp[] apps = [.. computer];
            for (int i = 0; i < apps.Length; i++)
                await apps[i].Ui.PlaceAsync((double)i / apps.Length, 0, 1.0 / apps.Length, 1, -1, cancellation).ConfigureAwait(false);
        }
    }

    private static string Slug(string text) => new([.. text.ToLowerInvariant().Select(each => char.IsLetterOrDigit(each) ? each : '-')]);

    /// <summary>What the apps show and said when a test failed, into its folder.</summary>
    private async Task CollectAsync(TestResult test, Exception failure)
    {
        File.WriteAllText(Path.Combine(test.Folder, "failure.txt"), failure.ToString());
        foreach (AutomatedApp app in Apps)
        {
            if (!app.Connected)
            {
                Record(app, DateTimeOffset.Now, TimelineKind.Note, "Its connection is closed", null, null);
                continue;
            }
            await ScreenshotAsync(app, test, "failure").ConfigureAwait(false);
            StringBuilder said = new();
            using System.Threading.CancellationTokenSource limit = new(Options.StepCallTimeout);
            try
            {
                foreach (ErrorInfo error in await app.Raw.ErrorsAsync(app.Ui.ErrorsBefore, limit.Token).ConfigureAwait(false))
                    said.AppendLine(
                        $"{error.Time.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} [{error.Source}] {error.Message}"
                    );
                if (said.Length > 0)
                {
                    File.WriteAllText(Path.Combine(test.Folder, $"errors-{Slug(app.Name)}.txt"), said.ToString());
                    Record(
                        app,
                        DateTimeOffset.Now,
                        TimelineKind.Note,
                        "The errors it reported",
                        null,
                        null,
                        $"errors-{Slug(app.Name)}.txt"
                    );
                }
                IReadOnlyList<DialogInfo> dialogs = await app.Raw.DialogsAsync(limit.Token).ConfigureAwait(false);
                foreach (DialogInfo dialog in dialogs)
                    Record(
                        app,
                        DateTimeOffset.Now,
                        TimelineKind.Note,
                        $"Open dialog \"{dialog.Title}\": {dialog.Text} [{string.Join(", ", dialog.Buttons)}]",
                        null,
                        null
                    );
            }
            catch (Exception exception)
                when (exception
                        is StreamJsonRpc.RemoteRpcException
                            or StreamJsonRpc.ConnectionLostException
                            or ObjectDisposedException
                            or OperationCanceledException
                )
            {
                Record(app, DateTimeOffset.Now, TimelineKind.Note, "It does not answer", null, exception.Message);
            }
            if (Options.StacksOnFailure && app.ProcessId > 0)
            {
                string file = $"stacks-{Slug(app.Name)}.txt";
                try
                {
                    string stacks = await Limit.RunAsync(token => app.StacksAsync(token), Options.TeardownTimeout).ConfigureAwait(false);
                    File.WriteAllText(Path.Combine(test.Folder, file), stacks);
                    Record(app, DateTimeOffset.Now, TimelineKind.Note, "The stacks of its threads", null, null, file);
                }
                catch (Exception exception)
                    when (exception
                            is StreamJsonRpc.RemoteRpcException
                                or StreamJsonRpc.ConnectionLostException
                                or ObjectDisposedException
                                or OperationCanceledException
                                or TimeoutException
                    )
                {
                    Record(app, DateTimeOffset.Now, TimelineKind.Note, "No stacks", null, exception.Message);
                }
            }
            if (Options.DumpOnFailure && app.ProcessId > 0)
            {
                // On another computer the dump stays there, in its host's folder for files: hundreds of MB.
                string file = $"{Slug(app.Name)}.dmp";
                string path = app.Computer.IsThisComputer
                    ? Path.Combine(test.Folder, file)
                    : $"dumps/{Path.GetFileName(test.Folder)}/{file}";
                string? error;
                try
                {
                    error = await Limit.RunAsync(token => app.DumpAsync(path, token), Options.TransferTimeout).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // A dump that fails must not replace the failure of the test.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    error = exception.Message;
                }
                Record(
                    app,
                    DateTimeOffset.Now,
                    TimelineKind.Note,
                    app.Computer.IsThisComputer ? "A dump of its process" : $"A dump of its process, on {app.Computer.Name}: {path}",
                    null,
                    error,
                    error is null && app.Computer.IsThisComputer ? file : null
                );
            }
        }
    }

    // ---- Other computers --------------------------------------------------------------------------------------------

    private readonly List<Computer> _computers = [];

    /// <summary>
    /// Connects to another computer through its host (<c>Unison.Host</c>): by name or address, with the
    /// host's port after a colon when it is not the usual one (47900). The key is the one the host was given; a host
    /// without one takes drivers of its own computer only. The connection is TLS, and the host must prove it knows the
    /// key; given the fingerprint of its certificate, read through a channel already trusted, only that certificate is
    /// accepted.
    /// </summary>
    public async Task<Computer> ConnectAsync(
        string address,
        string? key = null,
        System.Threading.CancellationToken cancellation = default,
        string? fingerprint = null
    )
    {
        string? localRun = Environment.GetEnvironmentVariable(HostProtocol.LocalRunVariable);
        string[]? run = localRun?.Split([';'], 2);
        string? runKey = run is { Length: 2 } && string.Equals(run[0], address, StringComparison.OrdinalIgnoreCase) ? run[1] : null;
        Computer computer = await Computer
            .ConnectAsync(
                this,
                address,
                runKey ?? key ?? Environment.GetEnvironmentVariable("UNISON_KEY"),
                fingerprint ?? FingerprintGiven(address),
                cancellation
            )
            .ConfigureAwait(false);
        lock (_lock)
            _computers.Add(computer);
        if (Options.PauseWhenControlled && !Options.ObserveOnly && computer.Info?.SupportsDesktopControl == true)
            await computer.WatchControlAsync(holder => ControlChanged(computer, holder), cancellation).ConfigureAwait(false);
        return computer;
    }

    private readonly Dictionary<Computer, string> _holders = [];
    private TaskCompletionSource<bool>? _resumed;
    private long _pauses;

    /// <summary>How many times a person has taken control during the session.</summary>
    internal long Pauses => System.Threading.Interlocked.Read(ref _pauses);

    private void ControlChanged(Computer computer, string? holder)
    {
        string? note = null;
        TaskCompletionSource<bool>? resume = null;
        TestResult? test;
        lock (_lock)
        {
            test = _test;
            bool held = _holders.TryGetValue(computer, out string? before);
            if (holder is not null && before != holder)
            {
                _holders[computer] = holder;
                if (_holders.Count == 1)
                    _resumed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                System.Threading.Interlocked.Increment(ref _pauses);
                note = $"Paused: {holder} took control of {computer.Name}";
            }
            else if (holder is null && held)
            {
                _holders.Remove(computer);
                note = $"{before} gave {computer.Name} back";
                if (_holders.Count == 0)
                {
                    resume = _resumed;
                    _resumed = null;
                    note += "; the run goes on";
                }
            }
        }
        if (note is null)
            return;
        if (holder is not null)
            test?.MarkIntervened();
        Note(note);
        resume?.TrySetResult(true);
    }

    /// <summary>Waits while a person has control of one of the session's computers, up to the limit in the options.</summary>
    internal async Task WaitWhileControlledAsync(System.Threading.CancellationToken cancellation = default)
    {
        Task? resumed;
        lock (_lock)
            resumed = _resumed?.Task;
        if (resumed is null)
            return;
        // A test that was going on when control was taken cannot be trusted for timing, nor one that waits for it.
        Current?.MarkIntervened();
        // The delay ends with the wait, not half an hour later, and with the caller's token.
        using System.Threading.CancellationTokenSource waiting = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(
            cancellation
        );
        Task limit = Task.Delay(Options.ControlPauseLimit, waiting.Token);
        Task done = await Task.WhenAny(resumed, limit).ConfigureAwait(false);
        waiting.Cancel();
        cancellation.ThrowIfCancellationRequested();
        if (done != resumed)
        {
            Note($"Going on after {Options.ControlPauseLimit.TotalMinutes:0} minutes although a person still has control");
            lock (_lock)
            {
                _holders.Clear();
                _resumed?.TrySetResult(true);
                _resumed = null;
            }
        }
    }

    /// <summary>
    /// Connects to a computer's host over connections something else opens, such as a server's relay. TLS and the key's
    /// proof are still between this session and the host, so what carries the bytes cannot read or change them.
    /// </summary>
    public async Task<Computer> ConnectThroughAsync(
        string name,
        Func<System.Threading.CancellationToken, Task<(Stream Stream, IDisposable Connection)>> open,
        string key,
        string fingerprint,
        System.Threading.CancellationToken cancellation = default
    )
    {
        Computer computer = await Computer.ConnectAsync(this, name, key, fingerprint, cancellation, open).ConfigureAwait(false);
        lock (_lock)
            _computers.Add(computer);
        return computer;
    }

    /// <summary>A host's certificate as given in <c>UNISON_FINGERPRINTS</c> (<c>address=fingerprint;…</c>) by what prepared it.</summary>
    private static string? FingerprintGiven(string address)
    {
        foreach (string pair in (Environment.GetEnvironmentVariable("UNISON_FINGERPRINTS") ?? "").Split(';'))
        {
            int equals = pair.IndexOf('=');
            if (equals > 0 && string.Equals(pair.Substring(0, equals), address, StringComparison.OrdinalIgnoreCase))
                return pair.Substring(equals + 1);
        }
        return null;
    }

    /// <summary>The other computers connected to.</summary>
    public IReadOnlyList<Computer> Computers
    {
        get
        {
            lock (_lock)
                return [.. _computers];
        }
    }

    /// <summary>The hosts announcing themselves on the local network within the time given: their computers and ports.</summary>
    public static Task<IReadOnlyList<string>> DiscoverAsync(TimeSpan within) => Discovery.ListenAsync(within);

    /// <summary>Closes the apps it launched, disconnects from the others and from their computers, and writes the report when tests ran.</summary>
    public async ValueTask DisposeAsync()
    {
        bool keep = Options.KeepOnFailure && Tests.Any(test => test.Failed);
        // Each step is on its own: what fails to close is recorded, and the rest still closes and the report is written.
        foreach (AutomatedApp app in Apps.AsEnumerable().Reverse())
        {
            await TearDownAsync(
                    $"Closing {app.Name}",
                    async () =>
                    {
                        if (keep)
                            Note($"Left running for a look: {app.Name}, process {app.ProcessId} on {app.Computer.Name}");
                        await app.DisposeAsync(keep).ConfigureAwait(false);
                    }
                )
                .ConfigureAwait(false);
        }
        bool keepVideos = Options.Recordings == ScreenRecordings.Always || Tests.Any(test => test.Failed);
        await Task.WhenAll(_videos.Select(video => video.FinishAsync(keepVideos))).ConfigureAwait(false);
        foreach (Computer computer in Computers)
        {
            if (Tests.Count > 0)
            {
                await TearDownAsync(
                        $"Bringing the logs of {computer.Name}",
                        () => Limit.RunAsync(token => computer.BringLogsAsync(ResultsFolder, token), Options.TeardownTimeout)
                    )
                    .ConfigureAwait(false);
            }
            await TearDownAsync($"Disconnecting from {computer.Name}", () => computer.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
        await TearDownAsync("Healing the network of this computer", () => ThisComputer.HealAppliedFaultsAsync()).ConfigureAwait(false);
        try
        {
            lock (_journalLock)
            {
                _journal?.Dispose();
                _journal = null;
            }
            if (Tests.Count > 0)
                Report.Write(this);
        }
        finally
        {
            _live?.Say("ended", results: ResultsFolder);
            _live?.Dispose();
        }
    }

    /// <summary>Runs one step of ending the session; when it fails, the failure goes into the timeline and the report instead of stopping the rest.</summary>
    private async Task TearDownAsync(string what, Func<Task> step)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Whatever one step throws, the others still run and the report is written.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            string reason = exception.Message;
            Record(null, DateTimeOffset.Now, TimelineKind.Note, $"{what} failed: {reason}", null, reason);
        }
    }
}

/// <summary>How a test of a session went.</summary>
public sealed class TestResult
{
    private readonly List<TimelineEntry> _entries = [];

    internal TestResult(
        string name,
        int number,
        DateTimeOffset started,
        string folder,
        string? id = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? actors = null
    )
    {
        Name = name;
        Number = number;
        Started = started;
        Folder = folder;
        Id = id;
        Actors = actors;
    }

    /// <summary>Its name, in words.</summary>
    public string Name { get; }

    /// <summary>The id of a declared test (<see cref="UnisonTestAttribute"/>); null for a test run by name.</summary>
    public string? Id { get; }

    /// <summary>The computers of a declared test's actors, by actor.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Actors { get; }

    /// <summary>Whether it could not run where it was to run (too few computers, one without what it needs); why in <see cref="Error"/>.</summary>
    public bool NotRun { get; private set; }

    internal void MarkNotRun(string reason)
    {
        NotRun = true;
        Error = reason;
        Ended = true;
    }

    /// <summary>Its number in the session, from 1.</summary>
    public int Number { get; }

    /// <summary>When it began.</summary>
    public DateTimeOffset Started { get; }

    /// <summary>How long it took (so far, while it runs).</summary>
    public TimeSpan Duration { get; private set; }

    /// <summary>Whether it ran to its end without failing.</summary>
    public bool Passed { get; private set; }

    /// <summary>Whether it ended as not applicable where it ran (<see cref="AutomationSession.Skip"/>); why in <see cref="Error"/>.</summary>
    public bool Skipped { get; private set; }

    /// <summary>Whether it failed.</summary>
    public bool Failed => Ended && !Passed && !Skipped && !NotRun;

    /// <summary>How it ended, in a word: Passed, Failed, Skipped, NotRun, or Running.</summary>
    public string Outcome =>
        !Ended ? "Running"
        : Passed ? "Passed"
        : Skipped ? "Skipped"
        : NotRun ? "NotRun"
        : "Failed";

    /// <summary>Whether it has ended.</summary>
    public bool Ended { get; private set; }

    /// <summary>Whether a person took control during it: its timing and what it measured may not hold.</summary>
    public bool Intervened { get; private set; }

    internal void MarkIntervened() => Intervened = true;

    /// <summary>Why it failed.</summary>
    public string? Error { get; private set; }

    /// <summary>Its folder of results.</summary>
    public string Folder { get; }

    /// <summary>Its timeline.</summary>
    public IReadOnlyList<TimelineEntry> Entries
    {
        get
        {
            lock (_entries)
                return [.. _entries];
        }
    }

    internal void Add(TimelineEntry entry)
    {
        lock (_entries)
            _entries.Add(entry);
    }

    /// <summary>
    /// Gives its open step (the last, while it has no duration) its duration up to <paramref name="end"/>; the entry as it
    /// was and as it is now, or null when no step is open.
    /// </summary>
    internal (TimelineEntry Open, TimelineEntry Closed)? CloseStep(DateTimeOffset end)
    {
        lock (_entries)
        {
            int at = _entries.FindLastIndex(entry => entry.Kind == TimelineKind.Step);
            if (at < 0 || _entries[at].DurationMs is not null)
                return null;
            TimelineEntry open = _entries[at];
            TimelineEntry closed = open with { DurationMs = Math.Max(0, (end - open.Time).TotalMilliseconds) };
            _entries[at] = closed;
            return (open, closed);
        }
    }

    private readonly List<TestMetric> _metrics = [];

    /// <summary>The figures it measured.</summary>
    public IReadOnlyList<TestMetric> Metrics
    {
        get
        {
            lock (_metrics)
                return [.. _metrics];
        }
    }

    internal void AddMetric(TestMetric metric)
    {
        lock (_metrics)
            _metrics.Add(metric);
    }

    internal void End(Exception? failure)
    {
        Duration = DateTimeOffset.Now - Started;
        Passed = failure is null;
        Error =
            failure is null ? null
            : failure is AutomationFailedException or CheckFailedException ? failure.Message
            : $"{failure.GetType().Name}: {failure.Message}";
        Ended = true;
    }

    internal void Skip(string reason)
    {
        Duration = DateTimeOffset.Now - Started;
        Skipped = true;
        Error = reason;
        Ended = true;
    }

    internal void Fail(string reason)
    {
        Error = reason;
        Ended = true;
    }

    /// <summary>Which run of the test it is, from 1: more than 1 when it ran again after failing.</summary>
    public int Attempt { get; internal set; } = 1;
}

/// <summary>Thrown by <see cref="AutomationSession.Skip"/>: the running test does not apply where it runs.</summary>
public sealed class TestSkippedException(string reason) : Exception(reason);

/// <summary>How a session behaves.</summary>
public sealed class SessionOptions
{
    /// <summary>
    /// Whether what the apps launched on this computer write to their console (stdout and stderr) goes to
    /// <c>apps/&lt;app&gt;-&lt;process&gt;.log</c> in the results folder rather than to the session's own console; on by
    /// default.
    /// </summary>
    public bool KeepAppOutput { get; set; } = true;

    /// <summary>The report's title.</summary>
    public string Title { get; set; } = "Automation results";

    /// <summary>How long launching waits for an app's endpoint to answer; 60 s by default.</summary>
    public TimeSpan LaunchTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long closing waits for an app to exit before killing it; 15 s by default.</summary>
    public TimeSpan CloseTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a call waits for its target when it does not say; the endpoint's default (5 s) when zero.</summary>
    public TimeSpan DefaultTimeout { get; set; } = TimeSpan.Zero;

    /// <summary>How long expectations wait for what they expect; 10 s by default.</summary>
    public TimeSpan ExpectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Where results go: a folder per session in it, named by its start. Null: <c>UNISON_RESULTS</c>, else
    /// <c>automation-results</c> in the current folder.
    /// </summary>
    public string? ResultsFolder { get; set; }

    /// <summary>How the apps' endpoints act, set on each app when it connects; null leaves each app's own.</summary>
    public InputMode? Input { get; set; } =
        Environment.GetEnvironmentVariable("UNISON_INPUT") is { } mode && Enum.TryParse(mode, true, out InputMode parsed)
            ? parsed
            : null;

    /// <summary>
    /// How fast the session acts, for people watching (<see cref="RunSpeed"/>): slower than full speed, the apps show
    /// their endpoint's cursor and keys and act at a pace a person follows, and the session pauses after each action and
    /// on each step. Set on each app when it connects; null leaves each app's own and adds no pause.
    /// <c>UNISON_SPEED</c> (<c>full</c>, <c>watchable</c>, <c>slow</c>) sets it. It can change while the session
    /// runs: <see cref="AutomationSession.SetSpeedAsync"/>, or <see cref="SpeedFile"/>.
    /// </summary>
    public RunSpeed? Speed { get; set; } = Pace.Parse(Environment.GetEnvironmentVariable(SpeedVariable));

    /// <summary>The variable that sets <see cref="Speed"/>.</summary>
    public const string SpeedVariable = "UNISON_SPEED";

    /// <summary>
    /// A file holding a speed's name that the session reads before each action when it has changed, and then goes at:
    /// how a run's speed is changed from outside while it runs. <c>UNISON_SPEED_FILE</c> sets it, as a server
    /// does for a run.
    /// </summary>
    public string? SpeedFile { get; set; } = Environment.GetEnvironmentVariable(SpeedFileVariable);

    /// <summary>The variable that sets <see cref="SpeedFile"/>.</summary>
    public const string SpeedFileVariable = "UNISON_SPEED_FILE";

    /// <summary>
    /// How the apps launched on the session's computers are shown (<see cref="Protocol.AppWindows"/>): in the background
    /// by default, so a person can go on using the computer while the tests run. <c>UNISON_APPS</c> sets it
    /// (<c>background</c>, <c>front</c> or <c>headless</c>), and can give computers their own, by the address the session connects to:
    /// <c>front,pc-lab-2=background</c>. Each computer's <see cref="Computer.AppWindows"/> starts from it.
    /// </summary>
    public AppWindows AppWindows { get; set; } = ParseAppWindows(Environment.GetEnvironmentVariable(AppWindowsVariable)).All;

    /// <summary>How the apps of some computers are shown, by the address the session connects to, instead of <see cref="AppWindows"/>.</summary>
    public IDictionary<string, AppWindows> AppWindowsByComputer { get; } =
        ParseAppWindows(Environment.GetEnvironmentVariable(AppWindowsVariable)).ByComputer;

    /// <summary>The variable that sets <see cref="AppWindows"/> and <see cref="AppWindowsByComputer"/>.</summary>
    public const string AppWindowsVariable = "UNISON_APPS";

    /// <summary>How the apps of a computer are shown: its own, else the session's; this computer's when the address is null.</summary>
    public AppWindows AppWindowsOf(string? address) =>
        address is not null && AppWindowsByComputer.TryGetValue(address, out AppWindows own) ? own : AppWindows;

    /// <summary>A value for <c>UNISON_APPS</c>: how each computer's apps are shown, by its address.</summary>
    public static string AppWindowsValue(IEnumerable<KeyValuePair<string, AppWindows>> byComputer) =>
        string.Join(",", byComputer.Select(each => $"{each.Key}={each.Value.ToString().ToLowerInvariant()}"));

    /// <summary>
    /// <c>UNISON_APPS</c> read: entries separated by commas, each <c>background</c>, <c>front</c> or <c>headless</c> for every
    /// computer, or <c>address=…</c> for one. Entries that name neither are passed over.
    /// </summary>
    private static (AppWindows All, Dictionary<string, AppWindows> ByComputer) ParseAppWindows(string? value)
    {
        AppWindows all = AppWindows.Background;
        Dictionary<string, AppWindows> byComputer = new(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in (value ?? "").Split([','], StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = entry.LastIndexOf('=');
            if (
                !Enum.TryParse(entry.Substring(equals + 1).Trim(), true, out AppWindows windows)
                || !Enum.IsDefined(typeof(AppWindows), windows)
            )
                continue;
            if (equals > 0)
                byComputer[entry.Substring(0, equals).Trim()] = windows;
            else
                all = windows;
        }
        return (all, byComputer);
    }

    /// <summary>
    /// Whether the apps show a red frame with the step's name around their window while connected; null leaves each
    /// app's own (on).
    /// </summary>
    public bool? ShowFrame { get; set; }

    /// <summary>
    /// Whether the session only looks at its apps (live pictures, an inspector): they show no frame for it, and its
    /// settings above are not sent to them.
    /// </summary>
    public bool ObserveOnly { get; set; }

    /// <summary>
    /// How long a step's caption and screenshot, and what a failed test collects, wait for each app; 5 s by default,
    /// so an app that cannot be reached (its computer's cable out) does not hold the test up.
    /// </summary>
    public TimeSpan StepCallTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long connecting to a computer's host (reaching it and its handshake together) may take; 30 s by default. A
    /// host that does not answer in time is given up on instead of waited for.
    /// </summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long closing the session's apps (after <see cref="CloseTimeout"/>), reading their threads' stacks and bringing
    /// the logs of a computer wait for that computer before giving up on it; 30 s by default, so that a computer that
    /// no longer answers does not hold up the end of a run.
    /// </summary>
    public TimeSpan TeardownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long writing a dump of a process and ending a computer's recording (which brings the file over) wait for that
    /// computer; 5 minutes by default, as these take long.
    /// </summary>
    public TimeSpan TransferTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Whether each step of a test ends with a screenshot of every app, for the report; on by default.</summary>
    public bool ScreenshotSteps { get; set; } = Environment.GetEnvironmentVariable("UNISON_SCREENSHOTS") != "0";

    /// <summary>
    /// Whether each step of a test ends with the controls of every app as they are then (<see cref="StepTrees"/>), for a
    /// viewer to look at them afterwards; on by default, <c>UNISON_TREES=0</c> turns it off.
    /// </summary>
    public bool TreeSteps { get; set; } = Environment.GetEnvironmentVariable("UNISON_TREES") != "0";

    /// <summary>
    /// Whether to record each connected app's windows and when to keep the video in the session results.
    /// <see cref="ScreenRecordings.Never"/> by default; <c>UNISON_RECORDINGS</c> (<c>Always</c>,
    /// <c>OnFailure</c>, <c>Never</c>) sets it, as a server does for a run.
    /// </summary>
    public ScreenRecordings Recordings { get; set; } = RecordingsFrom(Environment.GetEnvironmentVariable(RecordingsVariable));

    /// <summary>
    /// Leave retained application recordings on a persistent Host for on-demand playback.
    /// Temporary Hosts may lose their files during cleanup. Defaults to copying retained recordings into the results.
    /// </summary>
    public bool KeepRecordingsOnHost { get; set; }

    public const string RetainedHostsVariable = "UNISON_RECORDING_HOSTS";

    internal bool RetainOn(Computer computer) =>
        VideoFile == null && (KeepRecordingsOnHost || (computer.Fingerprint is { Length: > 0 } fingerprint &&
            (Environment.GetEnvironmentVariable(RetainedHostsVariable) ?? "").Split(';')
                .Contains(fingerprint, StringComparer.OrdinalIgnoreCase)));

    /// <summary>The variable a server sets to choose the recordings of a run.</summary>
    public const string RecordingsVariable = "UNISON_RECORDINGS";

    /// <summary>Capture limits for each app, independent of the retention policy.</summary>
    public VideoSettings Video { get; set; } = VideoSettings.Parse(Environment.GetEnvironmentVariable(VideoVariable));

    internal const string VideoFileVariable = "UNISON_VIDEO_FILE";
    internal string? VideoFile { get; set; } = Environment.GetEnvironmentVariable(VideoFileVariable);

    /// <summary>Profile name or fps,width,quality.</summary>
    public const string VideoVariable = "UNISON_VIDEO";

    /// <summary>The recordings a variable's value names, by name in any case; <see cref="ScreenRecordings.Never"/> otherwise.</summary>
    public static ScreenRecordings RecordingsFrom(string? value) =>
        Enum.TryParse(value, true, out ScreenRecordings parsed) && Enum.IsDefined(typeof(ScreenRecordings), parsed)
            ? parsed
            : ScreenRecordings.Never;

    /// <summary>
    /// Whether the run waits while a person has control of one of its computers; on by default. The test is marked, since
    /// its timing no longer means anything, and the time of a call caught by the pause does not count.
    /// </summary>
    public bool PauseWhenControlled { get; set; } = true;

    /// <summary>How long a run waits for a person to give control back before going on; 30 minutes by default.</summary>
    public TimeSpan ControlPauseLimit { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Whether a failed test keeps the stacks of every thread of its apps; on by default.</summary>
    public bool StacksOnFailure { get; set; } = true;

    /// <summary>Whether a failed test keeps a full dump of its apps' processes (hundreds of MB each); off by default.</summary>
    public bool DumpOnFailure { get; set; }

    /// <summary>Whether a failed test leaves its apps running, for a person to look at or attach a debugger to.</summary>
    public bool KeepOnFailure { get; set; }
}
