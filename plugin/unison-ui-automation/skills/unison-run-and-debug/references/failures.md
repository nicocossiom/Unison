# Common failures

| Failure | Usually | Do |
|---|---|---|
| A target is not found | The control has another name, is in another window, or is not created yet | Read the step's tree or `unison app --port N tree`; fix the target, or add the name to the app |
| `No panel` for a panel that exists, or a panel call acts in the wrong window | Panel calls look in one window: the active one, the main window while the app is not active | Pass `window:` (`PanelAsync(…, window: "secondWindow")`, `app --port N panel panel=Requests action=Show window=secondWindow`) |
| A target finds the wrong control | A short target matched a control elsewhere (newest form first) | Add a container: `detailsPanel/saveButton` |
| An action times out: not visible or not enabled | The app is still busy, or the control is really disabled | Expect the state the user would wait for; wrap the app's work in `endpoint.Busy` |
| An expectation fails, showing other text | Wrong expectation, or the app really shows something else | Compare with the screenshot; decide bug or test |
| `Completed: false` and the next call fails | The action opened a modal dialog | Answer it (`AnswerAsync`, `ChooseFileAsync`) or fill it in |
| An error fails `ExpectNoErrorsAsync` | The app reported an error or threw an exception nothing caught | Read the errors file and `apps/*.log`: usually a real bug. The first test an app sees also counts the errors of its startup; later tests only their own |
| The app does not start | Wrong path or app name; the app crashed at start; the endpoint is not started (`AutomationEndpoint.Start` missing from `Main`) | Run it by hand with `--automation-port 47801`; read its log |
| `WaitForStartedAppAsync` times out | The started program does not call `AutomationEndpoint.Start`, was started by another of the app's processes, or was launched with an environment of its own without `UNISON`, or runs as another account (its entry is in that account's registry) | The failure lists the apps running and who started each; start the program's endpoint, or wait from the app that starts it |
| Passes alone, fails among others | State left from an earlier test (files, settings, a dialog) | Make each test set up what it needs |
| Passes sometimes | A race: the test reads before the app has finished | Replace reads with `Expect`; mark the app's background work `Busy` |
| A test is "not run" (the run exits 1) | With computers given: an actor with `OwnComputer` needs more computers than the run has, or a computer lacks an app, a system or an elevated host | The run's log says which; give the run enough computers |
| Skipped: needs a computer to itself, another system or administrator rights | A local run has only this computer: an `OwnComputer` actor shares it, its `Os` differs, or `Elevated` without administrator | Run on a server with more computers, or start the program as administrator |
| `The test took longer than N s.` | `TimeoutSeconds` or `--test-timeout` ran out: the test or the app is slow or stuck | Look at the last step's screenshot; fix the wait or the app. A longer limit only when the user would wait that long too. No timeout applies while a debugger is attached |
| Every test of a class fails with `The set-up of ... failed` | The class's `[UnisonBeforeAll]` failed | Fix the set-up; the tests did not run. Its error is in each test's failure |
| Passes on attempt 2 or 3 | A flaky test hidden by `Retries` | Treat it as a race (see "Passes sometimes"); retries are for known outside causes, not a cure |
| A test never runs | It is marked `Skip`, or `Explicit` and not named | Read its skip reason (`list_tests`, `--list`); name an explicit test by id or name |
| An app reacts only to real mouse input | Custom drawing that ignores the control's own events | `--automation-input messages`, or an adapter in the app |

When the app is wrong, say so with the evidence (the step, the screenshot, what was expected) rather than bending the
test to pass.
