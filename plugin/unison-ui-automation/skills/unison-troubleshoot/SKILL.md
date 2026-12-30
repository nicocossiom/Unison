---
name: unison-troubleshoot
description: Find out why Unison itself does not work - `unison doctor` and what each of its messages means, a server or host that is not reached, a certificate fingerprint that does not match, a refused sign-in, a virtual machine that is never ready, a locked desktop, session 0 over SSH, a PATH that was not updated, protocol numbers that do not match, and where the logs are. Use when installing, connecting, a computer or machine does not take part, or a command fails before any test runs. For why a test fails, use unison-run-and-debug.
---

# Troubleshooting Unison

This is for the tool and its setup: installing, connecting, computers, virtual machines. When a test fails, the problem
is the test or the app: `unison-run-and-debug`. Setting things up properly is `unison-get-started`, `unison-shared-server` and
`unison-lab-computers`.

## 1. Run doctor

On the computer that has the problem:

```
unison doctor
unison doctor --server name:47950 --user <name> --fingerprint <hex>
```

It changes nothing, except that it starts this computer's own server if that is not running, as any command would.
Each line starts with `ok`, a blank (a note), `warn` or `FAIL`, and every warning and problem comes with a line saying
what to do, with the command to run where there is one. It also checks protocol numbers: of the host on port 47900, of
this computer's own server and a shared one, and of each app running with an endpoint. It
ends with the count of problems and warnings, and exits with 1 when there is a `FAIL`. With `--server` (or
`UNISON_SERVER`, `UNISON_USER`, `UNISON_FINGERPRINT`) it also checks a shared server.

| Message | Cause | Do |
|---|---|---|
| `unison is on the PATH (...), but not yet for this terminal` | Installed after this terminal or assistant started | Open a new terminal; restart the coding assistant |
| `unison is not on the PATH` | Not installed, or its folder is not on the PATH; coding assistants cannot start the MCP server | Install Studio (its installer adds it) |
| `The PATH finds another unison first` (warn) | An older copy comes first; scripts and assistants use that one | Update it or put this one's folder first |
| `The Studio is not installed for this user` / `The Host is not installed` | Only a note | Install them if this computer needs them (host: only when other computers drive apps here) |
| `Studio X installed; Y is out` (warn) | Its update feed has a newer Studio | Open the Studio: it updates itself (Settings, Updates); or run the newer installer |
| `No desktop: this runs in session 0` | A service or a remote shell (such as SSH): apps show nothing | Run from the signed-in user's desktop, or through a server, which starts a host there |
| `The desktop is locked` | Screen lock or sign-in screen: tests wait | Unlock; turn off the lock and sleep for that user |
| `The .NET SDK is not installed` / `The newest .NET SDK is ...` | Test projects (`dotnet new unison-uitest`) target .NET 10 | Install the .NET 10 SDK to build tests; running tests through a server needs nothing more |
| `No host listens on port 47900` (note) | No host runs here | Start Unison Host when other computers should drive apps here |
| `... speaks protocol N, and this side needs M or newer: update X` / `... is older than protocol numbers ...: update X` / `... needs protocol N or newer ...: update X` | One side of a connection (app endpoint and driver, driver and host, Studio or command line and server) is too old for the other; versions themselves need not match | Update what the message names. For this computer's own server: it ends after 10 minutes idle, or end its `Unison.Server` process now, and the next command starts the new one |
| `This computer's own server does not start: ...` | See its message and its log | Read `server.log` in `%LocalAppData%\Unison\Automation\local-server`; another server on the same folder holds `server.lock` |
| `Its pools cannot be checked` | The server running is of another version and does not answer that question | Let it end (10 minutes idle) or end its `Unison.Server` process |
| `It has no virtual machine pool` (note) | Tests run on this desktop or lab computers only | Build a template for clean machines: `unison-lab-computers` |
| `Pool ... cannot start machines: ...` | The template, QEMU, Hyper-V or its disk is missing | Read the reason: missing `vm.json` or disk (rebuild or fix `template`); QEMU not found (`program`, or QEMU installed); Hyper-V off or no VHDX (`unison vm vhdx`) |
| `The server ... cannot be used: ...` | Address, port, VPN, name, password or fingerprint | Section 2 |
| `As a viewer you can look at runs but not start them` | The role | Ask an admin for `tester` |

libvirt and Proxmox pools are not checked until a machine starts.

## 2. A server is not reached, or refuses

| What happens | Look at |
|---|---|
| Nothing answers | The address and port (47950); that the server runs (`sc query UnisonServer`, `systemctl status unison`, `podman ps`); the firewall; the VPN; its `server.log` |
| `... is not known. Check its fingerprint with whoever runs it, then connect with it: <hex>` | First connection: no fingerprint was given. Check `<hex>` against the admin's (the second field of `server.address` in the server's folder), then use `--fingerprint <hex>` |
| `... does not have the certificate expected. It shows: <hex>` | The server's certificate changed (a new data folder, a deleted `server.pfx`, a restored backup on another Windows computer), or something answers in its place. Ask the admin; if it is the server's new certificate, connect with the new fingerprint |
| `The name or password is wrong.` | The name, the password; the person exists on the Server page; passwords have 12 characters or more |
| `Sign in first.` | The command or Studio did not sign in: give `--user` |
| `No password: set UNISON_PASSWORD.` | A command with no terminal: set the variable |
| Allowed to look but not to run | The role is `viewer`; an admin changes it |
| Web Studio shows a certificate warning | Trust the web Studio's CA once from `https://<server>:8443/unison-studio-ca.crt` |

## 3. A computer or machine does not take part

| What happens | Cause | Do |
|---|---|---|
| A host is not found | The host is not running or not signed in, or the firewall | The host's icon in the notification area; TCP 47900 and UDP 47901; the same key on every host and in `hostKey` |
| `this host has a key, which drivers of this computer give too ...` | The host has a key and the driver on its own computer gave none and could not read it from `host.json` (another account, another port, or the host was started with `--key` only) | Set `UNISON_KEY` for the driver, or put the `key` in the host's `host.json` |
| `The host of ... did not answer within 30 s.` | The computer is off, cut off or its host hangs | Check the host's icon and the network; `SessionOptions.ConnectTimeout` |
| `... changes nothing until it is resumed` | The host is paused from its tray menu, or another run has reserved it | Resume it, or wait for the run |
| The Computers page says SSH did not get through | No OpenSSH server there, no key, a wrong address, user or port | `ssh <name>` from the server's computer, as the server's user, with no password prompt; `address`, `user`, `port`, `keyFile` in `server.json` |
| `The server's computer has no SSH client (OpenSSH).` | The server's computer lacks `ssh`, `scp` or `sftp` | Install the OpenSSH client there |
| `SSH did not answer within a minute.` | The computer is off, asleep or cut off | Wake it; check the network |
| `... is not signed in on ...: apps need a desktop.` | Nobody is signed in as the SSH user | Sign in as that user, and keep the screen from locking |
| `Inbound TCP port 47900 of ... is blocked` | The host started, but the server cannot reach it | Allow TCP 47900 in that computer's firewall (a locked desktop is added to the message when it is) |
| `Port 47900 of ... is used by another program` | Another host or program holds the port; with `a host there refused the run's key (...)`, an installed host has another key | Give the installed host the lab's key (its Settings), or stop it |
| `The host installed on ... runs as X, but SSH signs in as Y` | The installed host is another user's | Sign in as the host's user, or install the host for the SSH user |
| `The host did not start on ...: no fingerprint after 60 s (...)` | The scheduled task that starts the host did not run | The task result in the message; `host.log` on that computer; a locked or signed-out desktop |
| `... was not ready in 10 minutes: <reason>` | A virtual machine never reached an unlocked, signed-in desktop. The reason is the last one seen: `it did not answer` (SSH not up: template's OpenSSH, network, too little memory), `tester is not signed in` (automatic sign-in failed), `its desktop is locked` | For a run's machine, read the picture the server keeps, `<machine>-not-ready.png`, in the run's `results` folder; try the template alone with `unison vm try --template <folder>`; Proxmox has no pictures: use its console |
| A virtual machine run is slow to start | Machines boot (35 to 50 s) instead of resuming a saved desktop | `docs/virtual-machines.md`: saved desktops work under KVM, Hyper-V, libvirt and Proxmox; WHPX boots each time |
| `A test is "not run"` (the run exits 1) | Computers were given and an `OwnComputer` actor cannot be placed, or a computer lacks an app, a system or an elevated host. A local run (`dotnet run`) Skips such a test instead | The run's log says which; give the run enough computers; an elevated actor needs administrator rights on the host |

`unison check <computer>` shows what SSH sees: Windows, user, signed in or not, locked, free space.

## 4. An app is not found

`No app listens on port N: it is not running, is still starting, or has no endpoint (started without --automation-port or UNISON).` The app
must start with `--automation-port N`, or with `UNISON=1` and then on the port its entry in
`%LocalAppData%\Unison\Automation\endpoints\<process>-<port>.json` names. It must call `AutomationEndpoint.Start` (or
`AvaloniaAutomationEndpoint.Start`) first thing; an app started by the tested app is reached with
`WaitForStartedAppAsync`, whose failure lists the apps running with an endpoint and the processes that started them. From a test, look at the app's own log in `apps\<app>-<process>.log` among the
run's files. An app on another computer is reached through that computer's host: `unison computers` and
Studio's Apps page show which computers answer.

## 5. Logs and where things are

| Log | Where |
|---|---|
| A shared server | `server.log` in its data folder (`C:\ProgramData\Unison\Automation\Server`, `/var/lib/unison`, `/data` in the container); `journalctl -u unison` on Linux; `podman logs` for a container |
| This computer's own server | `%LocalAppData%\Unison\Automation\local-server\server.log` |
| A host | `host.log` in `%LocalAppData%\Unison\Automation` of that computer |
| Installers | `%LOCALAPPDATA%\Unison\Setup\Logs\<id>` (the installer's own logs) |
| A run | `<server folder>\runs\<run>\`, and Studio's Results page |
| Servers a client trusted | `%LocalAppData%\Unison\Automation\known-servers.json`; delete the address's entry (or the file) to be asked again |

Studio's Server page shows who is connected. If a person does not see a server, check that `announce` is on and that
UDP 47962 broadcasts reach their network; they can always add it by address.
