---
name: unison-get-started
description: Install and set up Unison (Unison UI automation) for a person or a team - Studio, the unison command line, the host on lab computers, a shared automation server, the NuGet packages - and connect Studio or the command line to a server. Use when someone asks how to start with Unison automation, what to install, or how to connect to a server.
---

# Getting started with Unison

Unison tests Windows Forms and Avalonia apps by driving their windows and controls as a person would.
Its pieces:

| Piece | What it does | Who needs it |
|---|---|---|
| Endpoint (in the app) | Lets tests find, act on and read the app's controls; off unless the app starts with `--automation-port` or the `UNISON` environment variable | Every app under test |
| Driver (in the tests) | Launches apps, calls them, waits, keeps the timeline and the report | Every test project |
| Studio | Runs and watches tests, browses results and replays, inspects running apps, records tests; on the desktop, "This computer" is your own server, which it starts when needed | Developers and testers |
| `unison` | The command line: runs suites, manages servers, computers and virtual machines | Developers, pipelines, admins |
| Host | Serves a computer to tests on the network: launches apps on its desktop, relays to them, moves files | Every lab computer |
| Server | Keeps suites, runs them on its computers (its own desktop, lab computers, virtual machines), keeps results; people sign in with roles | A team sharing a lab |

## 1. Find out what the person needs

Ask, or infer from the request, which of these they are:

- **Previewing or iterating on WinForms layouts** → use `unison-preview-winforms` with the local `render_form` tool. No app endpoint is required.
- **Adding automation to an app** → section 3, then the `unison-adopt-app` skill.
- **Writing or running tests on their own computer** → sections 2 and 3, then `unison-write-tests`.
- **Setting up a lab computer** → section 4, then `unison-lab-computers`.
- **Setting up a shared server** → section 5, then `unison-shared-server`.
- **Connecting to a server someone else runs** → section 6.
- **Something does not work** → `unison-troubleshoot`.

Do only what their role needs and skip the other sections. Check every step's result before going on.

## 2. Prerequisites on a developer's computer

- Windows 10 or 11 with a signed-in desktop: tests drive real windows.
- The .NET SDK the test projects target (`net10.0` for the template). Check with `dotnet --list-sdks`.
- Git and a local Unison checkout.

## 3. Install for development

Read `references/sources.md` first: it says where each piece is published and what to do while it is not.

1. **Studio** (it brings its host and `unison`): run `Unison.Studio-Setup.exe`. "This computer" in Studio
   is your own server: Studio or any `unison` command without `--server` starts it when needed. It keeps runs
   going when Studio closes, listens on this computer only, and ends by itself after ten idle minutes. The installer
   puts `unison` on your PATH (new terminals see it), which this plugin's MCP server also needs.
2. **The test template**: `dotnet new install Unison.Templates`, then `dotnet new unison-uitest --help` to check.
3. **The packages**, added by the projects themselves: the app references `Unison.Endpoint.WinForms` (WinForms) or
   `Unison.Endpoint.Avalonia`; test projects reference `Unison.Testing` (the Driver, as a test application for test explorers).
4. Check: `unison doctor` checks this computer (the PATH, the Studio and host versions, the desktop, the .NET SDK, the host, this computer's own server and its virtual machine pools) and says what to do about each problem; `unison computers` lists "This computer".

## 4. A lab computer

A lab computer runs a host as the signed-in user, never as a service: tests need its desktop. Run
`Unison.Host-Setup.exe` as that user; on first start it asks for the lab's key (the same on every lab computer
and the server), the port (47900) and a folder for files, and it starts at each sign-in. Let TCP 47900 in through the
firewall. The `unison-lab-computers` skill has the rest: settings, SSH, adding the computer to a server, virtual machines.

## 5. A shared server

A shared server is a service of its computer: it starts with it and needs nobody signed in. In a terminal opened as
administrator (Linux: with `sudo`):

```
unison server install [--admin <name>] [--port 47950] [--folder <data folder>]
```

It asks for the first admin's password (or reads `UNISON_PASSWORD`, 12 characters or more) and starts the
service. The `unison-shared-server` skill has the rest: the data folder and configuration, people and roles, the
fingerprint, containers, ports, updates.

## 6. Connect to a server

- **Studio**: Servers page → add by address (`name:47950`), or pick it from those announcing themselves on the network.
  Compare the certificate fingerprint Studio shows with the one the server's admin gives, then sign in.
- **Command line**: `unison suites --server name:47950 --user <name> --fingerprint <hex>` asks for the
  password (or reads `UNISON_PASSWORD`). `--fingerprint` is the server's certificate fingerprint, which its
  admin gives (the server prints it at start); the certificate is the server's own, so it is needed.
  `--server <folder>` without `--user` uses the local server of that folder on this computer, starting it if needed;
  without `--server`, this computer's own server.
- **Browser or phone**: the web Studio's address, `https://<server>:8443`; trust the certificate from
  `https://<server>:8443/unison-studio-ca.crt` once.

## When something fails

Start with `unison doctor` (add `--server name:47950 --user <name> --fingerprint <hex>` for a shared server):
it names what is wrong and what to do. The `unison-troubleshoot` skill explains each of its messages and the common
failures, and where the logs are.
