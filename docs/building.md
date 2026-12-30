# Building

## Build and test

```
dotnet build Unison.slnx
dotnet test tests/Unison.Tests
dotnet test tests/Unison.Tests --filter Speed=Fast
dotnet tool restore
dotnet csharpier format .
```

The tests launch the sample as a process (net48 and net10), so they need a desktop session; they never use the real
mouse or keyboard, and the computer can be used while they run. The Avalonia tests of the system's file dialog and of
the clipboard (the person's own) run only with `UNISON_UNATTENDED=1`.

**How it is built.**

- **No reflection on the wire.** JSON and JSON-RPC go through code generated at build time: the `*Json.cs` contexts of
  the Client, the Driver, the server, the command line and the Studio, `Rpc.Formatter` in the Protocol, and PolyType
  shapes for the server's and the Avalonia endpoint's targets. A record that goes over the wire is added to its
  context. An app's own services are the exception: they still go by reflection. The browser Studio uses reflection JSON
  and is not trimmed.
- **Compiled ahead of time.** The desktop Studio, `unison` and the server program published for a runtime
  (net10.0) are native programs.
- **The server program** (`Unison.Server`) is the server and does what only a server's or a lab's computer
  does: `server`, `user`, `check|prepare|clean` and `vm`. `unison` hands those commands to it, so people use one
  command. Until the server has an installer of its own, `unison` carries it in `server\` beside it, and the
  Studio's installer has both.
- **The host travels with the server.** The server program carries the host in `host\` beside it, to start on its own
  desktop for "This computer" and to copy to lab computers. That folder is built on Windows only, so a Linux server
  (the container, or `server install`) uses a server program published on Windows, as `deploy/docker/build.ps1` does.
- **A server in the foreground:** `unison server --folder <folder> [--exit-when-idle minutes]`, as the container
  starts it; `--service` is how Windows' service starts it.
- **Packages** are those `ci/gitlab/automation-repo.yml` lists. The Client and the server are not packages: the Client
  lives inside the Studio, the server and the command line. The Driver, Machine and the generator are inside the Testing package.
