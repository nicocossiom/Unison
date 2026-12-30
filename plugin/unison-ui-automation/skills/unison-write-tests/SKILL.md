---
name: unison-write-tests
description: Write UI tests with Unison's driver for Windows Forms or Avalonia apps - a test project from dotnet new unison-uitest, declared tests with [UnisonTest], actors and parameters, steps, targets, actions, expectations that wait, dialogs, the app's own services, and turning a Studio recording into a test. Use when asked to write, extend or fix Unison UI tests, or to test a dialog, window or workflow of an app that has the Unison automation endpoint.
---

# Writing Unison UI tests

Tests drive the app as a person would and wait for what it should show. They never sleep and never use the real mouse
or keyboard, so the computer stays usable while they run.

The app must have the endpoint (skill `unison-adopt-app` of the unison-ui-automation plugin). Before writing a test, look at the real app: launch it with
`--automation-port 47801` and read its controls with `unison app --port 47801 tree` (skill `unison-run-and-debug`). Write
targets from what is there, not from guesses.

## 1. Choose the kind of project

| Kind | When | Runs with |
|---|---|---|
| **Declared suite** (`dotnet new unison-uitest`) | The default: tests that run from the IDE or `dotnet run` on this computer, and on a server's computers | `dotnet run`, F5, the IDE's Test Explorer, `dotnet test`, `unison test`, Studio |
| **A session in a program** | A quick local check | `dotnet run` |

A server, Studio and the command line run declared suites, and a plain program (one test, passed on exit code 0). They
refuse xUnit, NUnit and MSTest projects: write those tests as `[UnisonTest]` in a program.

## 2. A declared suite

```
dotnet new unison-uitest -n MyApp.UiTests --app myapp --appPath ../MyApp/MyApp.csproj --control mainTitle
```

This makes the folder `MyApp.UiTests`. Its `Program.cs` has two example tests: replace them. The second has two actors: `dotnet run` puts both on this
computer, a server run gives each its own. `--app` is the name tests launch it by, `--appPath` its project
**relative to the new project's folder** (not to where the command runs), `--control` a control the example test
reads. Without the packages on a feed, add `--driver <path to the clone's src/driver/Driver/Unison.Driver.csproj>`. The project carries the app (`<UnisonApp Include="myapp" Project="../MyApp/MyApp.csproj" />`), so every computer of a
run gets it; an app built for several frameworks runs in its newest, and `Framework="net48"` chooses another. More apps:
more `UnisonApp` items. The project references the Testing version its template came with. `--assistantNotes false`
leaves out `AGENTS.md`, `CLAUDE.md` and the skills (in Visual Studio's New Project wizard, the "Notes for coding
assistants" box). `unisontest.json` holds how its tests run (speed, apps in front, retries, parameters, named
`profiles` chosen with `--profile`), each option commented out at its default; a person's own go in
`unisontest.user.json`, which stays on their computer. See docs/writing-tests.md, "Settings: unisontest.json".

A test:

```csharp
using Unison.Driver;
using Unison.Testing;

return await UnisonTestApp.RunAsync(args);

public static class PlanTests
{
    [UnisonTest("Saves a new plan", Description = "A new plan appears in the list once saved.", Scenario = "Planning", Tags = ["smoke"])]
    [Actor("operator", Apps = ["myapp"])]
    public static async Task SavesANewPlanAsync(UnisonTestContext test)
    {
        Computer computer = await test.ComputerAsync("operator");
        await test.StepAsync("Start the app");
        AutomatedApp app = await computer.LaunchAsync("myapp");

        await test.StepAsync("Write the plan");
        await app.Ui.MenuAsync("File/New plan");
        await app.Ui.SetAsync("planName", "Exercise 1");
        await app.Ui.KeysAsync("planName", "Ctrl+S");

        await test.StepAsync("See it in the list");
        await app.Ui.Expect("plansGrid").ToShowAsync("Exercise 1");
        await app.Ui.ExpectNoErrorsAsync();
    }
}
```

- **`[UnisonTest]`** on a `static async Task` method taking `UnisonTestContext`: name, `Description`, `Scenario`, `Tags`, and the features below.
  The build lists tests in the project's manifest, so the server and Studio show them without running anything.
- **`[Actor(name)]`** on the test or its class: a role that needs a computer. `Apps` the apps it launches, `Count`
  instances, `Placement` (`Apart` one computer each, the default; `Together` all on one; `Spread` one each when there
  are enough), `Os`, `Elevated` (a host running as administrator, for network faults), `OwnComputer = true` (each
  instance needs a computer to itself: its app cannot run twice on one computer, for a single instance, a fixed port or
  shared settings). Get computers with
  `test.ComputerAsync("operator")`, `test.ComputerAsync("node", i)` or `test.ComputersAsync("node")`.
- **`[UnisonParameter(name, default)]`** on the test (or its class), with `Choices` and `Description`: values a run gives
  with `--param name=value`, else the default. Read with `test.Parameter("name")` (a string) or
  `test.NumberParameter("name")`:
  ```csharp
  [UnisonTest("Saves the name given")]
  [Actor("operator", Apps = ["myapp"])]
  [UnisonParameter("personName", "Grace", Description = "Who is saved.")]
  public static async Task SavesTheNameGivenAsync(UnisonTestContext test)
  {
      string name = test.Parameter("personName");
      ...
  }
  ```
- **Steps** (`test.StepAsync`) name what the test does next in words a tester understands. Each step ends with a
  screenshot of every app in the report, and the report gives its duration and lists the test's steps from the longest
  with its long waits: do not time steps or waits yourself. `test.Note(text)` adds a line.
- **IDE.** The project references `Unison.Testing` (the Driver is inside it) and its `Main` is
  `UnisonTestApp.RunAsync(args)`, so Visual Studio's and VS Code's Test Explorers list the tests, run them and debug them,
  with steps, notes, skip reasons and result files shown. A `Main` that calls `UnisonTests.RunAsync(args)` runs but has no
  test explorer. `dotnet test` needs `"test": { "runner": "Microsoft.Testing.Platform" }` in the repository's
  `global.json` (on the .NET 10 SDK).
- **Running it.** `dotnet run` (or the exe, or F5 in an IDE), given no computers, puts every actor, all instances, on
  the computer it runs on: no host, no server, apps in the background, and the real mouse, keyboard and screen unused.
  Such a run has no screen recording and no desktop screenshot; app screenshots work. Given one computer (a server's
  `--this`, `--computer x`) it puts every actor on it too, except actors with `OwnComputer`. Given two or more, each
  actor gets its own computers as `Placement` says. Use `var actor = await test.ActorAsync("operator")` and
  `await actor.LaunchAsync("myapp")` for a private writable copy. Use `reset: true` to discard changes on relaunch.
- For prebuilt resources use `SourceDirectory` and a relative `Executable`. For composition use a static
  `[UnisonPrepareApp("myapp")]` method returning Task with one UnisonAppContext. Copy resources, await BuildAsync or
  PublishAsync, then set Executable and WorkingDirectory. Declare each name once. Discovery never runs preparation.
  Computer setup requires host opt-in and explicit dependencies. See docs/preparation.md.
- A test that cannot run on the computers it has (an `OwnComputer` actor sharing, an `Os` the computer lacks,
  `Elevated` when the program is not run as administrator) is Skipped with the reason in a local run, and "not run"
  with computers given: that fails the run (exit code 1). The program prints `PASSED`, `FAILED`, `SKIPPED` or
  `NOT RUN` for each test; exit code 2 is for bad arguments or no test matched.
- `test.Session.Skip(reason)` ends a test that does not apply where it runs (neither passed nor failed).

### Test features

More properties of `[UnisonTest]`:

| Property | Does |
|---|---|
| `Skip = "reason"` | Never runs; recorded Skipped with the reason. For a test that is switched off. `test.Session.Skip(reason)` is for one that finds out while it runs that it does not apply |
| `Explicit = true` | Runs only when named by id or name: never with all tests, a tag, a scenario or a pattern. In Visual Studio and VS Code only when every test asked for is explicit, since Run All names every test |
| `Retries = n` | Runs again, up to n more times, after failing. The apps the failed attempt started are closed first; the results show the attempt |
| `TimeoutSeconds = n` | Fails after that long. No timeout while a debugger is attached |

```csharp
[UnisonTest("Exports a report", Retries = 2, TimeoutSeconds = 120)]
```

A run's own `--retries` and `--test-timeout` replace the tests' values.

**`[UnisonCase(args...)]`** (repeatable) makes one test for each case. The method takes the context, then the case's
arguments, which are constants: text, numbers, `bool`, `char`, enum values. A case's id is `Type.Method(args)` and its
name `Name (args)`, or the case's `Name = "..."`. Use it to run a test over data; `[UnisonParameter]` is for values a run
gives.

```csharp
[UnisonTest("Saves a plan")]
[UnisonCase("Exercise 1")]
[UnisonCase("Exercise 2", Name = "Saves a second plan")]
[Actor("operator", Apps = ["myapp"])]
public static async Task SavesAsync(UnisonTestContext test, string planName) { /* ... */ }
```

**`[UnisonBeforeAll]` / `[UnisonAfterAll]`** on a static method of a test class (taking a `UnisonTestContext`, an
`AutomationSession` or nothing) run once before the class's first test and after its last in a run. A failed set-up
fails the class's tests with its error; a failed tear-down goes into the session's timeline. Taking a `UnisonTestContext`,
the set-up gets the actors declared on the class (`[Actor]` on the class), placed once: the apps it starts, kept in
static fields, are shared by the class's tests and close after the tear-down. Use it to sign in once and split a long
flow into a test for each part, each going on from where the one before left the apps. An app a test starts closes when
the test ends; `test.KeepForClass(app)` keeps it for the class's later tests instead (started when first needed).

**Choosing tests.** `--test` takes ids, names or patterns with `*` and `?`; `--tag`, `--exclude-tag` and `--scenario`
are repeatable. Run options: `--retries n`, `--test-timeout seconds`, `--fail-fast` (stop at the first failure). They
work on the program, on `unison test` and on the test platform (`dotnet run -- ...`).

## 3. A session in a program

```csharp
await using var session = new AutomationSession();
AutomatedApp app = await session.ThisComputer.LaunchAsync(@"..\MyApp\bin\Debug\net48\MyApp.exe");
await session.TestAsync("Saves a new plan", async () =>
{
    await session.StepAsync("Write the plan");
    await app.Ui.SetAsync("planName", "Exercise 1");
    await app.Ui.ClickAsync("saveButton");
    await app.Ui.Expect("plansGrid").ToShowAsync("Exercise 1");
});
```

Results go to `automation-results` in the current folder (`SessionOptions.ResultsFolder` to change it), with
`report.html`, one folder for each session. `timeout: TimeSpan.Zero` checks once, now.

## 4. Acting, reading and waiting

All calls are on `app.Ui` and take a **target**: names joined by `/` (`detailsPanel/saveButton`), or `text=OK`,
`type=Button#2`, `@accessible name`. Items are named by their text, `key:...` or `#n`. Read `references/targets.md`
before writing targets that are not plain names.

**Waiting is built in.** Every call waits for its target to exist and, for actions, to be visible and enabled (5 s).
Expectations wait until they hold (10 s) and fail saying what is there instead. `Expect(target)` has the checks of any
control:

| Expectation | Holds when |
|---|---|
| `ToShowAsync(text)` | The text is anywhere in it: its text, value, items, cells or nodes |
| `ToSayAsync(text)` | Its own text is exactly that |
| `ToNotShowAsync(text)`, `ToNotSayAsync(text)` | The control exists and the opposite of the one above holds; with `orGone: true` a missing or hidden control passes too |
| `ToExistAsync`, `ToBeGoneAsync`, `ToBeVisibleAsync`, `ToBeEnabledAsync`, `ToBeDisabledAsync`, `ToBeFocusedAsync` | As named |
| `ToStayGoneAsync(during)` | It does not show at any time during that long (fails as soon as it does) |
| `ToBeInsideAsync(other)`, `ToNotOverlapAsync(other)` | Where it is on the screen, against another control |

`app.Ui.ExpectFocusOnAsync(name)` waits until the control with the focus has that name, wherever it is: use it when the
control's full target is long or not known (one of several open conversations' text box).

`Expect<Kind>(target)` (`using Unison.Driver.Controls;`) adds a kind's checks; the compiler refuses a check
the kind does not have, and a control that is not of the kind fails at once saying what it is. A kind is what the
control can do (its `Capabilities` in `DescribeAsync` or `app_tree`), not its class. Pick the kind from them: `toggle` is
`CheckBox`, `value` is `TextBox`/`NumberBox`/`DatePicker`, `items` is `ListBox` (or `ComboBox` with a value too), `grid`
is `DataGrid`, `tree` is `TreeView`, `range` is `Slider`, `invoke` is `Button`.

| Kind | Its checks |
|---|---|
| `CheckBox` | `ToBeCheckedAsync`, `ToBeUncheckedAsync` |
| `TextBox`, `NumberBox`, `DatePicker` | `ToHaveValueAsync(text)` (invariant culture), `ToNotHaveValueAsync(text)` |
| `ListBox`, `ComboBox` | `ToHaveItemAsync(text)`, `ToNotHaveItemAsync(text)`, `ToHaveItemCountAsync(n)`, `ToHaveSelectedItemAsync(text)` (an item's text, or part of it); `ComboBox` also the value's |
| `DataGrid` | `ToHaveRowCountAsync(n)`, `ToHaveCellAsync(row, column, text)`, `ToHaveRowAsync(text)` |
| `TreeView` | `ToHaveNodeAsync(path)`, `ToHaveSelectedNodeAsync(path)` |
| `Slider` | `ToHaveValueAsync(number)` |

```csharp
await app.Ui.Expect<CheckBox>("agreeBox").ToBeCheckedAsync();
await app.Ui.Expect<ListBox>("messages").ToHaveItemAsync("Hello");
await app.Ui.Expect<DataGrid>("plansGrid").ToHaveCellAsync(0, "Name", "Exercise 1");
```

**Values a test reads** are checked with `Check` (`Check.Equal(expected, actual)`, `True`, `Contains`, `Single`,
`InRange`, `Matches`…), which fails the test with what was expected and what there was. Do not write an `Assert` class
of your own. For a value that changes, wait instead: `test.WaitUntilAsync(condition, "what")`,
`test.WaitUntilAsync(async () => { /* checks */ }, "what")` (until the checks hold) or `test.WaitForAsync(read, value
=> ..., "what")` (returns the value). A failed check or a read error counts as "not yet"; `Check.FailNow(message)`
inside the condition ends the wait at once. For what must not happen, `test.StaysTrueAsync(condition, "what", during)`
fails as soon as the condition stops holding. Do not write polling loops.

Each takes `within:` for a longer wait. `WaitIdleAsync()` waits until the UI thread and the app's `Busy` work are
done. **Never** `Task.Delay` or `Thread.Sleep`: wait for what the user would see.

Common calls (all in `references/driver-calls.md`):

```csharp
await app.Ui.ClickAsync("saveButton");
await app.Ui.SetAsync("nameBox", "Ada");                  // text, numbers, dates
await app.Ui.SelectAsync("countryCombo", "Spain");        // an item by its text
await app.Ui.CheckAsync("agreeBox");
await app.Ui.MenuAsync("File/Export/PDF");
await app.Ui.KeysAsync("nameBox", "Ctrl+S");              // "Tab Tab Enter", "Alt+F4"
await app.Ui.SetCellAsync("plansGrid", 0, "Name", "Exercise 2");
string text = await app.Ui.TextAsync("statusLabel");
```

**Dialogs.** An action that opens a modal dialog returns at once (`Completed: false`, the dialog's title). Then:
`AnswerAsync("Yes")` for a message box (the button's own caption), `ChooseFileAsync(path)` for Windows'
Open/Save/folder dialogs, or fill the dialog in like any form (its controls are found first, newest form first).
`ExpectDialogAsync(title)` waits for one whose title contains that text (any case) and returns it, and
`ExpectNoDialogAsync()` checks that none is open. A message box's own text is not a control: it is the returned
`DialogInfo`'s `Text` (with `Title` and `Buttons`, in `Unison.Protocol`). `AnswerDialogAsync(title, button)`
waits for a dialog and clicks a button by its caption in any case, or by its role in English (`OK`, `Cancel`, `Yes`,
`No`…) whatever the language of Windows; its first button when none is given. `DismissDialogsAsync(during)` sends away
whatever dialogs open for a while (warnings that may or may not show):

```csharp
await app.Ui.ClickAsync("addButton");
DialogInfo dialog = await app.Ui.AnswerDialogAsync("Tasks", "OK");
Check.Equal("Task is empty", dialog.Text);
```

**Apps the app starts.** When the app under test starts another program of its own (an administration tool opened
from a menu), that program has an endpoint too if it calls `AutomationEndpoint.Start`: it inherits the environment
variable `UNISON` from the app the session launched. Wait for it and drive it like any app:

```csharp
await app.Ui.MenuAsync("Tools/Database");
AutomatedApp database = await app.WaitForStartedAppAsync("DatabaseTool");   // its app name or executable name
await database.Ui.ClickAsync("okButton");
```

It waits (the session's launch timeout, 60 s, unless given) for an endpoint whose process was started by the app's
process, tries again while its endpoint does not listen yet, and fails listing the apps that are running. The app is attached, not launched: disposing it only disconnects,
so close it through its UI or with `KillAsync()` when the test must not leave it running.

**End with checks**: an `Expect` for the outcome, and `ExpectNoErrorsAsync()` so errors the app reported during the test
fail it. The first test an app sees counts the errors since the app started (its startup's too); later tests only those
reported after they began; outside a test, all of them.
A validation message (an empty name refused with a message box) is a dialog, not an error: check the dialog as above.
Only when the app also calls `ReportError` for it does the error show in `ErrorsAsync()`; such a test checks that
instead of calling `ExpectNoErrorsAsync()`.

## 5. The app's own services

When setup or a check needs what the UI cannot do or show:

```csharp
IMyAppService myapp = app.Service<IMyAppService>("myapp");
await myapp.LoadScenarioAsync("two-tracks");
```

The prefix is the one the app registered (`AddService<IMyAppService>("myapp", ...)`). Calls go by method name, so the
tests need an interface with the same names and types: best a small project both reference (netstandard2.0 or a
framework both can use, since a Windows-only app and `net10.0` tests cannot share a `-windows` project), or else a copy
of the interface in the tests. Its calls show in the timeline.

## 6. From a recording

Studio's Apps page records what a person does in an app as a `[UnisonTest]` test. Recorded code is a draft: rename steps into
words a tester understands, replace `text=`/`type=` targets with names (add names to the app when missing), add
`Expect` checks for what should be seen, and remove clicks that only moved focus.

## 7. Before calling a test done

- It passes when run (skill `unison-run-and-debug`), and fails when the behaviour it checks is broken: break it once to see.
- No sleeps; every wait is an `Expect` or a built-in wait.
- Targets are names, not `text=`/`type=` unless nothing else exists.
- Steps read as a description of the scenario.
- It cleans up nothing by hand: the session closes the apps it launched.
