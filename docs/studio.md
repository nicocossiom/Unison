# Studio

Studio is a client of automation servers only, the same app on Windows, Linux, macOS, Android, iOS and in a browser.
Servers other than this computer's own are added by address and trusted by their certificate's fingerprint.

**Language.** Choose **Settings → Appearance** to follow the system language or select English or Spanish.
Restart Studio after changing this preference. The setting applies to this device. Both Hosts, the CLI and
Server use their own system UI language. Other languages default to English. Command names, machine-readable
values, test names and application output stay as supplied. Some diagnostic messages still appear in English.

**This computer.** On the desktop, "This computer" is a server of the person's own: the server program in a process of
its own, listening on the loopback address only, with its folder in `Unison/Automation/local-server` under the user's
local application data (`%LocalAppData%` on Windows, `~/.local/share` on Linux). The Studio, or any `unison`
command given no `--server` (or the folder of a local server as `--server`), starts it when it is not running and finds
it through its `server.address` when it is. It goes on when the Studio closes, so runs finish, and ends by itself after
ten minutes with no client, no unfinished run and no machine kept, removing its `server.address`. One server per folder:
it holds `server.lock` in its folder, and a second one started on the same folder stops at once. It asks nobody to sign
in, and on the loopback address it also takes plain WebSockets, so a browser page served on that computer reaches it.
Made the first time, its configuration has a pool of up to two virtual machines from the best template found in
`%LocalAppData%\Unison-VM\templates` (a "core" one first), started with QEMU from `Unison-VM\qemu` when it is there.
`UNISON_HOME` names another folder for the Studio's settings, the servers it knows and the local server's
`local-server`, and such a local server runs tests on this computer with a temporary host, never the installed one: a
Studio under test keeps apart from the person's own.

| Area | What it is for |
|---|---|
| Home | The server shown: what runs now, recent results, how many computers are ready |
| Workbench | Pick a suite, its version and tests; set retries, a test timeout and whether to stop at the first failure; combine this computer, virtual machines and connected computers, or load a saved setup; see the plan, start, and watch the tests, log and screens live |
| Suites | The suites the server keeps: versions, tests as a tree by namespace and class with their descriptions, scenarios, tags, actors, parameters, Skip and Explicit marks and, for declared tests, their source; add or remove a suite |
| History | Every run: its tests with their steps (each with its duration) and labelled pictures, the attempt of a retried test and the reason a test was skipped; **Rerun failed and not run** repeats those tests with their original launch settings; Replay, its steps beside its application video, played or gone through step by step with the app's picture and controls as they were; a timeline; its files (pictures, the start of texts in colour, any file to save, recordings to play); its output; its report to save |
| Computers | The server's own desktop, virtual machines by pool with their capacity, and connected computers; get a machine from a pool (or keep one), give it more time, give it back; (admins) add a connected computer, check it over SSH (its Windows, the signed-in user, whether a host answers), change or remove it; the chosen one's desktop live and how busy it is |
| Inspector | An app running on a computer whose host is up, or on the server's own: its controls and their properties and pictures (or pick one by clicking in the app), recording what is done in it as a `[UnisonTest]` test, and its threads' stacks or a dump, whether it answers or not |
| Admin | (admins) People, their roles and who is connected from where; its whole configuration as searchable forms by group, or as JSON with colours, completion (Ctrl+Space) and checks from the schema the server gives; turning security down asks first |
| Servers | The servers known, and those announcing themselves on the local network, to add with one press |

**Working in a smaller window.** In Suites, select a suite and then a test to open its details. Use
**All tests** and **All suites** to go back. History works the same way with **All runs**. You can reopen
the selected item without changing your selection. Wider windows show the panes side by side.

**Building a test in short sessions.** In Inspector, choose the computer and app, open **Record**, name the
test and press **Record**. Perform a few actions and press **Pause recording**. Studio adds these actions to
the draft, including the last field you edited. Pausing does not reset the running app.

1. Choose **Add verification** and select a control in the inspector.
2. Review **Expected text** and choose **Add check** beside a unique target. Prefer a stable name so a
   change to the text produces a useful failure.
3. Select a text entry, list choice, tree selection or text check to edit its value. Use **Update step** to
   apply the edit. You can duplicate, move and remove steps without replaying them.
4. Choose **Continue recording** to append more actions. Pause again and choose **Save draft**. Use **New draft**
   for another test or pick a saved name and choose **Load draft** to replace the current steps.

Studio saves drafts in local settings for the current server, account, computer and app name. Reconnect to
the same app to resume after restarting Studio. Entered values are stored in plain text. Avoid sensitive data.
Saving over another version, loading over unsaved changes and deleting a saved draft require a second click.
Deleting a saved copy leaves the current steps in memory. Forgetting a server removes its saved drafts for that account.
Studio retains unsaved steps in memory across reconnections to the same server and account. Signing out, changing
accounts or exiting Studio clears them.

**Adding a recorded test to a project.** On desktop, set **Project app name** to the alias used in the test
project's `UnisonApp` entry. Review the method and add a check for the outcome you care about. **Save to project**
writes a separate `Recorded_*.cs` file next to the selected C# project. Projects using default SDK compile items
include it automatically. Existing files with different contents are preserved. Choose a new name to export a
different version or edit the existing file in your IDE.

**Build and run…** writes the same file, builds the trusted project and uploads its suite to the connected
server. Studio opens Workbench with the matching test selected. Check the target computers and press **Start run**.
Use **Copy** instead to place the method in an existing test class.

**Reviewing a run.** Choose the suite, version, tests and computers in Workbench. On narrow screens press
**Review run**. Expand **Selected tests** to see exactly which tests are included. The review shows custom
parameter names without displaying their values. Check the window mode, speed, recording policy and quality.
Blank or zero retries and timeout use each test’s own settings.

The footer shows the server’s plan or the problem blocking launch. After correcting a problem the plan updates
automatically. Use **Check again** to retry without changing the selections. **Start run** opens the monitor.
Use **Next run** to prepare another launch and **Monitor** to return to the current or completed run.
On a narrow screen, **Review / live** returns to the pane you last used. **Review run** always opens the launch
review. In **Steps & replay**, scroll below the step list for details of the selected step.

**Picking and rerunning tests.** Selecting a tag in Workbench replaces the current selection. Additional tags
include tests matching any active tag. Clearing the final tag selects none. Ticking individual tests switches
to manual selection and leaves the other test choices intact. **All** restores the whole suite.

In History, **Rerun failed and not run** uses the original suite version, computer setup, parameters, window
mode, speed, timeouts, retries, stop-on-failure option and video settings. A pool may assign different computers.
Changes made to speed or quality during the original run do not change its launch settings.

**People and roles.** A shared server's people sign in with a name and password (kept as salted PBKDF2 hashes) over
TLS. An admin changes the server and its people; a tester runs tests, adds suites and setups, gets machines and takes
control of computers; a viewer watches. Every call checks the role the person has at that moment, so a change or a
removal applies at once, and the last admin cannot be removed. The first admin is made on the server's computer:
`unison user --folder <server folder> --name <name> --role admin`. Guests (watching without signing in) are off
by default, and the Studio warns before an admin lets them in. A shared server announces its name, port and certificate
fingerprint on the local network unless an admin turns that off; the Studio still has the person check the fingerprint
before trusting it.

**Notifications.** The Studio tells when runs end (Settings, Notifications: the runs one starts, every run, or
none), in the system's own notifications, while it is not in front; opening one shows the run's result. Connected
Studios hear of every run as it changes (`IServerEvents.RunChangedAsync`, over their connection). While the Studio is
closed a shared server pushes to the devices that registered (`RegisterPushAsync`): through Apple's push service to
iPhones and iPads, Firebase Cloud Messaging to Android, and the browser's Web Push service to a browser. Each message
is encrypted to the device's own key (RFC 8291) and padded to one size, so those services carry it without reading it;
they see when it goes and to which device. Pushing needs the server to reach them: Apple's needs the team's push key
(`pushAppleKey`, `pushAppleKeyId`, `pushAppleTeam`, `pushAppleTopic`), Firebase a service account's key file
(`pushFirebase`) and the Android Studio built with the project's `google-services.json` beside its project; Web Push
needs nothing but the page served over HTTPS (`pushContact` is asked by Apple's). On Windows the desktop Studio's
notifications are its own, under the app identity `Unison.Studio`, and open a `unison-studio:` link.

Started with `--automation-port` or `UNISON=1`, the desktop Studio opens its own endpoint, so it is tested like any other app.

A run is followed live: the server collects what its sessions say as they run (the Driver's live feed, through a pipe
it gives the run's program) into the run's `live.jsonl`, and clients ask only for what they have not seen
(`RunEventsAsync`). Run shows each test as it starts and ends, every step with its lines (its long waits among them), pictures and, once it
ends, its duration, and a timeline
to go back to any step while the run goes on. The same view replays a run that ended. For the step chosen it shows the
selected app's video at the step's end, the app's picture, or the app's controls and their
properties as they were; Play plays the recording in real time with the steps following it. The Studio asks the server
only for the moment shown (`RecordingMomentAsync`: the frames since the moment shown, or from the key point before),
which reads the recording from the run's files, or from the computer's host while the run still uses it, or, once that
host is gone, from the run's folder when the computer's files are there (this computer's). History replays a run in
its Replay tab the same way, with a position slider; a recording file chosen in its files plays there too. Which
recordings a run keeps is chosen per run (`RunRequest.Recordings`, `--recordings`, `UNISON_RECORDINGS` for
the run's program): none at all (the default), when a test fails, or always.
Managed recordings stay on the Server. Live application video travels over a separate WebSocket through the Server even when recording is disabled.
In **Monitor → Overview**, choose **Find running apps**, select a Host-launched app and choose **Watch app**.
Studio opens the Windows decoder while the stream connects. Leaving the preview stops viewing. To watch
again, find the app and reopen it. Any recording continues independently.
In **History → Replay**, select a track and choose **Get video**. Desktop Studio shows the existing path for a file on its local Server. Otherwise it offers to save a copy. Replay itself fetches only the requested moments. Inline playback has been validated on Windows x64. See [platform receivers](video-distribution.md#platform-receivers) for Linux, macOS, browser and mobile requirements and validation status.

When the Server has [reduced previews](host-video.md#optional-reduced-previews) enabled, **My preview** selects Original, 720p, 480p or Auto for your next live view. This leaves the original and other viewers unchanged.

Choose Compact, Balanced, Smooth or Detailed before launch. To change the original for all viewers, open **Live application**, choose a quality and select **Apply to run**. This affects all application recordings in the run. History lists each part separately.
Replay follows the last app acted on in a step when there is a unique matching recording. Choosing a recording manually
overrides this for the run. See [application video](writing-tests.md#application-video) for limits and measured rates.

**Investigating failures.** Open a run in History. Failed tests appear first. For a text expectation,
Studio compares the expected text with what the control displayed. Other failures show the first line of the
error. **Steps and diagnostics** keeps the original message, actions and pictures.

**Open full-size picture** opens the latest screenshot from the failed step or a preceding step in that
attempt. **Replay failure** selects the failed step, or the last reported step if none was marked as failed.
**Test source** shows code or a file location when the suite supplies it. The rerun button applies to all
failed and unrun tests in the run.

**Monitoring a run.** The header keeps the test count, elapsed time and latest reported action visible while
you inspect a running test. Changing the live speed affects the next action. Use **Stop** to cancel the run.

- **Overview** lists the tests and their outcomes. Choose **Find running apps**, select a Host-launched app
  and choose **Watch app**. **My preview** affects your connection only. Changing quality for the whole run
  also changes recordings and other viewers' streams. **Stop watching** leaves the test running.
- **Steps & replay** lets you inspect a step’s recording, snapshot or controls. **Follow latest step** returns
  to the current step. This is separate from watching live video.
- **Output** shows recent log lines on demand.
- **Remote desktops** requires a separate opt-in. Leaving the tab stops desktop viewing.

Switching away from Overview stops the live app stream. Returning to Overview lets you start it again.
Recording retention follows the launch settings regardless of which tab you select.

**Live desktops and taking control.** The Workbench requests whole desktops only when you turn on **Show remote desktops**.
This can show unrelated programs and has no effect on recorded app video. The Computers page still provides manual access.
Windows x64 Studio and the video-enabled Windows x64 Avalonia Host exchange H.264 video over WebRTC.
The authenticated Host relay or Server carries signaling and input. A tester or administrator can take control and send pointer movements, clicks, wheel events and physical key presses. During a test, the run waits while a person has control, and its test is marked as taken over
in History. Viewers watch but cannot take control. Not there yet: a control room showing many desktops side by side. How
the pictures and the input travel, and what they cost: [remote-desktop.md](remote-desktop.md).


### Remote desktop resolution

While watching a monitor, use **Resolution** to select Auto, Native, 720p, 1080p, 1440p or 4K.
Auto follows the panel size and display scaling, then reduces resolution if the link falls behind.
Native requests the monitor's own pixels. The other options set upper bounds and preserve the aspect ratio.
Clicks still refer to the original monitor, including after resizing.
