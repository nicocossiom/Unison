# UnisonUiTest

UI tests of APP_NAME with Unison: declared tests (`[UnisonTest]`) that run on this computer from the IDE or
`dotnet run`, or on the computers of a setup through an automation server. The project carries APP_NAME (`UnisonApp` in
`UnisonUiTest.csproj`), and each actor launches its own writable copy with `await (await test.ActorAsync(name)).LaunchAsync("APP_NAME")`. Only runs and `--prepare <empty-folder>` prepare apps.

## Commands

```powershell
dotnet run --project UnisonUiTest.csproj
dotnet run --project UnisonUiTest.csproj -- --test "APP_NAME opens"
dotnet run --project UnisonUiTest.csproj -- --test "APP_NAME *" --exclude-tag slow --retries 1
unison test UnisonUiTest.csproj --list
unison test UnisonUiTest.csproj --this
```

`dotnet run` (or F5 in an IDE; the profiles are in `Properties/launchSettings.json`) puts every actor on this
computer, with no server or host; apps run in the background and the program prints PASSED, FAILED, SKIPPED or NOT RUN
for each test. It exits 0 when no test failed or was not run, 1 when some did, 2 for bad arguments. A test that needs a
computer to itself (`OwnComputer`), another system or administrator rights is Skipped there. The last command runs the
tests on this computer's desktop through its own server, which it starts when needed; Studio shows the run as "This
computer".

The project references `Unison.Testing`, so the Test Explorers of Visual Studio and VS Code list
the tests and run or debug them locally, like `dotnet run`. Options other than the program's own (`--list`, `--prepare`, `--test`,
`--tag`, `--exclude-tag`, `--scenario`, `--computer`, `--actor`, `--param`, `--retries`, `--test-timeout`,
`--fail-fast`, `--profile`) go to Microsoft.Testing.Platform, for example `--filter-uid
Namespace.Type.Method` or `--report-trx`. `dotnet test` on the .NET 10 SDK needs `"test": { "runner":
"Microsoft.Testing.Platform" }` in the repository's `global.json`; the template ships none.

`unisontest.json` sets how the tests run for everyone (speed, apps in front, retries, parameters...), each option shown
commented out at its default, with named `profiles` chosen by `--profile Watchable`, `UNISON_PROFILE` or its
own `profile`. A person's own settings go in `unisontest.user.json` beside it, which git and servers never get. A run's
options and environment variables win over both files.

## Rules

- Keep the top-level entry point in `Program.cs`. Put classes in separate files with file-scoped namespaces
  starting at `ROOT_NAMESPACE` and append folder names, for example `namespace ROOT_NAMESPACE.Dialogs;` in `Dialogs/LoginTests.cs`.
- Tests never sleep: wait with `Expect(...)` / `Expect<Kind>(...)` and the built-in waits; for a value that changes, `test.WaitUntilAsync`.
- Check values with `Check` (`Check.Equal`, `Check.True`...), not an assert class of your own.
- Targets are the app's control names; add a name to the app rather than target by text or position.
- Steps (`test.StepAsync`) describe the scenario in words a tester understands. The report times each step and the long waits; tests do not time them.
- End a test with an `Expect` for its outcome and `ExpectNoErrorsAsync()`.
- To run a test over several data, use `[UnisonCase(...)]` (constants after the context); parameters (`[UnisonParameter]`) stay values a run gives.
- Mark a test `Skip = "reason"` rather than deleting or commenting it out; `Explicit = true` keeps a slow one out of runs that do not name it.
- Look at the running app (`APP_NAME --automation-port 47801`, then `unison app --port 47801 tree`) before writing targets.

The skills `unison-write-tests` and `unison-run-and-debug` (in `.agents/skills` and `.claude/skills`) explain the driver,
targets, waiting, running and reading results.
