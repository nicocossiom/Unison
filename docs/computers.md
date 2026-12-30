# Other computers

Both Windows x64 Hosts support application recording, live viewing and [remote desktop](remote-desktop.md). Use the Avalonia Host on modern Windows. The WinForms Host targets .NET Framework 4.8. Video on Windows 7 SP1 still needs verification on a physical machine.

Each computer that takes part runs a Host
as the logged-on user, in the notification area (or `--console`). It launches and stops apps on that user's desktop,
relays drivers' connections to the apps' endpoints (which stay on 127.0.0.1), moves files, takes pictures of the
desktop, reads the stacks of a process and starts Visual Studio's remote debugger. Any computer becomes the one that
drives by running a driver; it can take part with its own host too.

```
Unison.Host.exe --key "the lab's key" --app demo=C:\Sample\Sample.Demo.exe
```

```csharp
await using var session = new AutomationSession();
var mine = session.ThisComputer;
var theirs = await session.ConnectAsync("pc-lab-2", key: "the lab's key");   // or UNISON_KEY
var a = await mine.LaunchAsync(@"C:\Sample\Sample.Demo.exe", new LaunchOptions { Arguments = ["--local", "1"] });
var b = await theirs.LaunchAsync("demo", new LaunchOptions { Arguments = ["--local", "2"] });   // by its catalogue name, or a path there
await using (FileStream plan = File.OpenRead("plan.json"))
    await theirs.WriteFileAsync("inputs/plan.json", plan);
await b.Ui.Expect("plansGrid").ToShowAsync("Exercise 1", within: TimeSpan.FromSeconds(20));
```

- **Trust**: every connection to a host is TLS, with a certificate the host makes when it starts. Drivers of other
  computers prove they know the host's key (HMAC-SHA256 of a challenge and the certificate's fingerprint, never the key
  itself), and the host proves it knows it too; a driver given the fingerprint through a channel it trusts checks it
  instead. A host without a key takes drivers of its own computer only, with no proof. A host with a key wants it from
  the drivers of its own computer too: one that was not given a key (`ConnectAsync`'s `key`, `UNISON_KEY`)
  and connects to this computer (`127.0.0.1`, `localhost`) reads it from `host.json` (the file of the account running
  the driver, when its `port` is the one connected to), so the account that installed the host needs no setup. A host
  started with `--key` and no `key` in `host.json`, or a driver of another account, gives it as `UNISON_KEY`; the
  host's refusal says so and names its settings file. A host started with `--console` cannot ask the person at its
  computer to approve other computers (`requireApproval` in `host.json`), so it refuses them.
- **Finding hosts**: hosts announce themselves on the local network every 3 s (UDP 47901);
  `AutomationSession.DiscoverAsync(TimeSpan.FromSeconds(4))` lists them. Their port is 47900 (TCP) unless told
  otherwise (`--port`).
- **The same calls** on every computer: `LaunchAsync`, `AttachAsync`, `AppsAsync` (apps with an endpoint, whoever
  started them), `WriteFileAsync(path, stream)` and `ReadFileAsync(path, stream)` (streams, a few megabytes at a time, so files of any size go),
  `FilesAsync`; and on other
  computers `ScreenshotAsync` (the desktop), `CatalogueAsync`, `StartDebuggerAsync`. `ClockOffset` says how far its
  clock is from this one's.
- **Whole files** on a `Computer`. Use `ReadAllTextAsync(path)` and `WriteAllTextAsync(path, content)` for UTF-8
  text. Reads detect a byte order mark and writes omit it. Use `ReadAllBytesAsync(path)` and
  `WriteAllBytesAsync(path, content)` for binary data. Writes replace the file and create missing folders.
  Use the stream methods above for large files.
- **Copying** with `CopyFileAsync(source, destination, overwrite: false)` keeps both paths on the same computer.
  The destination folder must exist. Pass `overwrite: true` to replace an existing file. Remote copies require
  a host that supports this operation. Relative paths on a host resolve under its files folder.
  All five methods take an optional final `CancellationToken cancellation`. Cancellation can prevent a copy
  from starting but cannot interrupt an operating system copy already in progress.
- **Settings**: `%LocalAppData%\Unison\Automation\host.json` (`port`, `key`, `files`, `catalogue`, `winDivert`), then the
  command line (`--port`, `--key`, `--files`, `--app name=path`, `--windivert folder`). Its log is `host.log` there.
- **Installed**: `artifacts/host/Unison.Host-Setup.exe` installs the host for the user who runs it and starts it
  at each sign-in (the user's Run key: a host belongs in the signed-in desktop, never in a service). Its first start
  asks for the lab's key, the port and the files folder. Its icon shows whether it is idle, in use, controlled or
  paused; a click on it opens its flyout (a right click Windows' own menu with the same), which lists who is connected and has Pause (no new drivers or viewers; those connected go on, but nothing that changes the computer: launching, starting programs, killing, writing files, faults on the network, dumps, the remote debugger, starting a recording; reads and healing stay open),
  Restart, Restart as administrator (for network faults), Start at sign-in and Settings.
- **Reserved hosts**: while a run holds the host, other drivers may read (files, apps, faults, desktop) but change nothing,
  as when paused; the run's own driver is not held back.
- **Silent computers**: connections use TCP keep-alive (a computer that is switched off or cut off ends them in about a
  minute), connecting and the handshake end after `SessionOptions.ConnectTimeout` (30 s), and a host drops a client that
  sends nothing within 10 s. Closing apps, stacks, logs and recordings at the end of a session wait
  `TeardownTimeout` (30 s) and `TransferTimeout` (5 min, dumps) for a computer, then go on without it,
  and what failed is in the timeline.
- **Runs on installed hosts**: with `hostKey` in `server.json`, a run first asks each lab computer's installed host for
  that key and uses it as it is, copying only the run's apps over SSH (listed for the host in
  `deployed\apps.json`, removed afterwards); a computer without one gets a host copied over SSH as before, with the same
  key. The server's log says which way each computer took part.

## Programs without an endpoint, faults on the network, administrator

```csharp
// A program the test drives over its own port, such as a proxy the suite carries as an app.
await using HelperProgram proxy = await computer.StartProgramAsync("toxiproxy", ["-port", "8474"], waitForPort: 8474);

// Faults on the computer's own traffic, until healed: by ports, addresses, direction and transport.
await computer.ApplyNetworkFaultAsync(new NetworkFault("slow", Ports: [7447], LossPercent: 5, LatencyMs: 200, BandwidthKbps: 512));
await computer.CutNetworkAsync(7447);      // a pulled cable for those ports; no ports for all of its traffic
await computer.HealNetworkAsync();         // every fault; or one by name

AutomatedApp tool = await computer.LaunchAsync("capture", new LaunchOptions { Elevated = true });
```

- `StartProgramAsync` starts a program without an automation endpoint (by its catalogue name or path), waits until it
  listens on `waitForPort` when given, keeps its console in a log on that computer, and stops it with the processes it
  started when disposed.
- Network faults go through WinDivert (`WinDivert.dll` and `WinDivert64.sys`, as in Clumsy's folder): the host takes the
  packets a fault matches and puts back those that survive it, late when delayed, at most at the bandwidth. The host's
  own port is never touched, so a cut computer can still be healed; ending the host heals everything, and so does the
  end of the connection that put a fault on (a test that fails, or a driver that dies, does not leave the computer cut;
  faults put on this computer without a host are healed when the session ends). A fault another connection replaced
  with one of the same name stays. `Loopback`
  includes traffic between apps of the computer. The folder is the fault's `WinDivert` (a path, or a catalogue app
  whose folder has the files), else the host's `--windivert`, else the host's own folder.
- Faults need the host to run as administrator. An actor with `Elevated = true` needs such a host: the server then
  starts the hosts of the run's lab computers and virtual machines with the highest rights the account has (no prompt
  for an administrator account), and a test whose computer's host is not elevated does not run, saying why.
  `Computer.Elevated` tells. The server's own desktop gets an elevated host only when the server is.
- `elevated: true` launches an app or a program as administrator: as the host already is, or asked of Windows (which
  asks the person at the computer unless its account elevates without asking; it then gets no environment variables and
  its console is not kept).
