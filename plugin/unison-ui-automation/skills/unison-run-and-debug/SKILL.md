---
name: unison-run-and-debug
description: Run Unison UI tests locally or on an automation server, read their results (report.html, failure.txt, screenshots, control trees, timeline), inspect and drive a running app by hand with `unison app`, and find out why a Unison UI test failed. Use when asked to run Unison UI tests, when one fails or is flaky, or to look at what a running app shows.
---

# Running and debugging Unison UI tests

For WinForms layouts before launching an app, use the `unison-preview-winforms` skill and the local `render_form` MCP tool.

Section 1 runs tests, section 2 reads their results, section 3 drives a running app by hand with `unison app`, section 4
finds out why a test failed.

**With the `unison` MCP tools** (this plugin's MCP server), prefer them to the commands below: `run_tests`
then `run_status` (with `wait_seconds`) to run and follow; `list_run_files` and `read_run_file` for a failure's files
(trees come back as compact text, pictures as images); `list_apps`, `app_tree` (with `find`), `describe_control`,
`app_picture` to look at a running app on any computer, and `act` to act on it. To try an app on another Windows
without a run: `get_computer` (a virtual machine), `launch_app` with `folder` (the app's build output, self-contained
when the machine has no .NET) and `app` (its executable within it), the app tools, `act close`, `release_computer`.
The commands below do the same where the tools are not available.

## 1. Run

**A declared suite** (a `dotnet new unison-uitest` project) runs on this computer with `dotnet run`, the exe or F5 in an
IDE: no server, host or lab computer is needed. Every actor goes on this computer, the apps start in the background and
the real mouse, keyboard and screen stay free. `--test <name>` and `--tag` choose tests, and `--retries n`, `--test-timeout seconds` and `--fail-fast` set how they run (options below). Such a run has no screen
recording and no desktop screenshot. Tests that need a computer to themselves, another system or administrator rights
are Skipped with the reason.

```powershell
dotnet run --project MyApp.UiTests
dotnet run --project MyApp.UiTests -- --test "Saves a new plan"
```

The same suite runs from the IDE's Test Explorer (Visual Studio, VS Code) when the project references
`Unison.Testing`: list, run one, run all, debug one, locally like `dotnet run`. Steps and notes
are the test's output; screenshots, trees and `failure.txt` are attachments, and `report.html` is attached to the run.
Options the program does not know go to Microsoft.Testing.Platform:

```powershell
dotnet run --project MyApp.UiTests -- --list-tests
dotnet run --project MyApp.UiTests -- --filter-uid Namespace.Type.Method --report-trx
dotnet test --project MyApp.UiTests
```

A test's uid is `Namespace.Type.Method`. Exit codes there are the platform's: 0 ok, 2 a test failed, 8 no test ran, 5 bad
options. `dotnet test` on the .NET 10 SDK needs `"test": { "runner": "Microsoft.Testing.Platform" }` in the repository's
`global.json`; in a solution with VSTest projects, run it per project as above.

A suite also runs through a server: this computer's own, or a shared one.

```powershell
unison test MyApp.UiTests.csproj --list
unison test MyApp.UiTests.csproj --this
```

The first lists the tests and their parameters (it builds the project and its apps first, so it takes a few seconds).
The second builds the tests and their apps, sends the suite to this computer's own server (started if it is not
running; Studio need not be open) and runs it on this desktop. Useful additions:

| Option | Does |
|---|---|
| `--test <id, name or pattern>` (repeatable) | Only these tests; a pattern has `*` for any text and `?` for one character. A test marked `Explicit` runs only when named by id or name, never by a pattern |
| `--tag smoke` | Only tests with the tag |
| `--exclude-tag slow` | Leaves out tests with the tag |
| `--scenario Planning` (repeatable) | Only tests of the scenario |
| `--retries n` | A failed test runs up to n more times, instead of the tests' own `Retries` |
| `--test-timeout seconds` | A test fails after that long, instead of the tests' own `TimeoutSeconds` |
| `--fail-fast` | Stops at the first test that fails or is not run |
| `--rerun-failed <run>` | Runs again the Failed and NotRun tests of an earlier run, instead of the tests chosen |
| `--param name=value` | A parameter's value |
| `--speed watchable` or `slow` | Shows a cursor, keys and captions in the app, paced for a person to follow |
| `--apps front` | Apps in front instead of in the background |
| `--recordings OnFailure\|Always\|Never` | Which tests keep a screen recording: failed ones, all, or none (the default) |
| `--junit file.xml` | Writes a JUnit report |

On a shared server: `--server name:47950 --user <name> --fingerprint <hex>` (password from
`UNISON_PASSWORD` or asked for), and computers for the run: `--this`, `--vm pool[:count]`,
`--computer <lab computer>`, `--actor operator=pc-lab-2`, or a saved `--setup name`. `--plan` shows where each test
would run without running it.

**A program** with its own `AutomationSession`: `dotnet run`. Results go to
`automation-results` in the current folder.

The program prints `PASSED`, `FAILED`, `SKIPPED` or `NOT RUN` for each test, with `(attempt n)` when it ran more than
once. The retry and timeout options are also the program's own (`dotnet run -- --retries 2 --test-timeout 60`) and the
test platform's. Exit code 0: none failed or was not run; 1:
some failed or were not run; 2: bad arguments or parameters, a wrong `unisontest.json`, or no test matched.

A test project's `unisontest.json` (and a person's `unisontest.user.json` beside it) gives the program defaults for the
options above (`speed`, `apps`, `recordings`, `retries`, `testTimeout`, `failFast`, `parameters`...) and named
`profiles`: `dotnet run -- --profile Watchable`, or `UNISON_PROFILE=Watchable` (a `.runsettings` file can set
it for Test Explorer). Options and environment variables given to a run win over the files.

Tests need a signed-in desktop; they do not use the mouse or keyboard, so the computer stays usable.

## 2. Read the results

Server runs: Studio's Results page (steps with pictures, replay beside the screen recording, the timeline, files),
`unison results <run> --server ...` for outcomes, and the files in
`<server folder>\runs\<run>\results\<time>\<NN>-<test>\` (this computer's own server's
folder is `%LocalAppData%\Unison\Automation\local-server`). Local sessions: the session's folder in the results folder.

**Outcomes.** Passed, Failed, Skipped and NotRun. Skipped is a test marked `Skip` or one that does not apply where it
ran (`test.Session.Skip`, a local run lacking what it needs): neither passed nor failed, with its reason. NotRun is a
test that could not run where it was to run on a server run (an actor without a computer): it fails the run.

**Attempts.** A test with retries that fails runs again; its result is its last attempt, shown as "passed on attempt 2"
or "failed on attempt 3", and `results.json` has `attempt`. The JUnit report counts the test once, with "Passed on
attempt N." or "Failed after N attempts." as its output. A test that passes on a retry is flaky: find out why.

**Set-up that failed.** When a class's `[UnisonBeforeAll]` fails, each test of the class fails with its error ("The set-up
of Type (Method) failed: ..."); a failed `[UnisonAfterAll]` is a line in the session's timeline.

Each test has a folder with:

| File | What |
|---|---|
| `failure.txt` | Why it failed: the call, the target, what was expected and what was there |
| `step-NN-<app>.png` | Every app at the end of each step |
| `step-NN-<app>.tree.json.gz` | Every window's controls at the end of each step (gzip JSON) |
| failure screenshots, errors, dialogs, stacks | What the apps showed and did when it failed |
| `apps/<app>-<process>.log` | What the apps wrote to their console |
| `report.html` (session) | Every test, step, call with timing, event, screenshot and chart; `results.json` the same as data |

**Where the time went.** Each step's `durationMs` in `results.json` (its Step entry: from its start to the next step
or the test's end) is shown beside the step in the report, in Studio and in a Test Explorer's output. Each test's report
opens with its steps from the longest and its reads and waits of 2 s or more: a long `Expect…` or wait is the app's own
time; a long step without one is the test's calls and pacing (`Speed`). Calls carry their own `durationMs`.

**Start with `failure.txt`, then the failure's screenshots, then the last step's screenshot and tree.** Step files show
each step's end, so the last step's tree is from before the failing call: what the failure screenshot shows is what the
app showed when it failed. To read a tree:

```powershell
$f = [IO.File]::OpenRead((Resolve-Path 'step-02-demo.tree.json.gz')); (New-Object IO.StreamReader (New-Object IO.Compression.GZipStream $f, ([IO.Compression.CompressionMode]::Decompress))).ReadToEnd(); $f.Close()
```
 Read `references/failures.md` for what
each kind of failure usually means.

## 3. Look at a running app by hand

`unison` comes with Studio; built from the repository it is not on the PATH (the
`unison-get-started` skill of the unison-ui-automation plugin).

Start the app with its endpoint and call it:

```
MyApp.exe --automation-port 47801
unison app --port 47801 forms                                   # the open windows
unison app --port 47801 tree                                    # their controls, names and capabilities
unison app --port 47801 describe target=resultLabel             # text, value, state, capabilities, targets that find it
unison app --port 47801 get target=resultLabel property=Text    # any property, by its exact (case-sensitive) name
unison app --port 47801 setValue target=nameBox value=Ana
unison app --port 47801 select target=colourBox item=Blue
unison app --port 47801 invoke target=saveButton + dialogs      # a click, then the dialogs it opened
unison app --port 47801 answer button=OK
unison app --port 47801 keys target=nameBox keys=Ctrl+S
unison app --port 47801 errors                                  # errors the app reported
unison app --port 47801 myapp.TrackCount                        # the app's own service: TrackCountAsync
unison app --port 47801 close                                   # closes the app
```

"No app listens on port N" means the app is not running, is still starting, or was not started with
`--automation-port` (an app started with the environment variable `UNISON=1` instead takes any free port: its
entry in `%LocalAppData%\Unison\Automation\endpoints` is named `<process>-<port>.json`).

A call is a method of the endpoint's protocol (`IUiAutomation`) without `Async`: `forms`, `tree`, `describe`, `get`,
`items`, `grid`, `nodes`, `invoke`, `setValue`, `setChecked`, `select`, `menu`, `keys`, `type`, `dialogs`, `answer`,
`errors`... These are lower level than the driver's calls (`setValue`, not `SetAsync`). Or `prefix.Method` for the
app's own service. Parameters are `name=value` (JSON when it parses as JSON; a text parameter takes text, so `value=9002` is "9002"). `+` chains calls. `unison app list` lists every
call; `unison app --port N --stdin` takes one JSON call per line (`{"call":"tree","params":{}}`) for scripts. If the app closes the connection during a call,
it prints `The app closed the connection.` and exits with 1 (a script reading `--stdin` gets `{"ok":false,…}` for that
call first).

Use it to find the right target before writing it, to see what a failing step saw, and to try an action by hand.

## 4. Debugging a failing test

1. Read `failure.txt`: which call, which target, expected what.
2. Look at the last step's screenshot and tree: is the control there, named as the test thinks, visible, enabled?
3. Reproduce by hand with `unison app` against the app at the same point.
4. Decide what is wrong: the app (a real bug: report it), the test (a wrong target, a missing wait, a wrong
   expectation) or the environment (the computer, a dialog left open, a missing file).
5. Fix the cause, never by adding a delay or a longer timeout without a reason the user would also wait for.
6. Run it again, and several times if it was intermittent.

Other help:

- `SessionOptions.KeepOnFailure = true` leaves the apps running after a failure for a person or a debugger. A test
  with retries closes the apps of a failed attempt before the next, so use it with `--retries 0`;
  `DumpOnFailure` writes a full dump.
- The app's own `--wait-for-debugger` makes it wait for Visual Studio before its first window.
- `--speed slow` runs a test slowly enough to watch it.
