---
name: unison-lab-computers
description: Add lab computers and virtual machine pools to a Unison server - install the host on a computer and set its host.json, make a computer reachable over SSH and check it with `unison check|prepare|clean`, list it in server.json or Studio's Computers page, build and try virtual machine templates (`unison vm template|vhdx|try|proxmox-import`), choose a provider (qemu, hyperv, libvirt, proxmox) and save setups. Use when asked to add a computer or virtual machine to the lab, build a template, or make a computer ready for tests.
---

# Lab computers and virtual machines

A server runs tests on three kinds of computer: its own desktop, lab computers (real Windows computers the team
keeps) and virtual machines from pools. Each one runs a host that launches the apps on its desktop. Setting up the
server itself is `unison-shared-server`; when a computer does not take part, see `unison-troubleshoot`.

A local run needs none of this: `dotnet run` on a test project puts every actor on the computer it runs on, with no
setup, server, host or lab computer. Only tests that need several computers, another system or a host running as
administrator need what follows.

Section 1 installs a host, 2 makes SSH work, 3 adds the computer to the server, 4 builds virtual machine templates, 5
chooses a provider, 6 saves setups.

## 1. The host on a lab computer

A host runs as the signed-in user, never as a service: tests need that user's desktop.

1. Sign in to Windows as the user tests will run as. Turn off the screen lock and sleep for that user.
2. Run `Unison.Host-Setup.exe` (`unison-get-started`'s `references/sources.md` says where it comes from). On first
   start it asks for the lab's key, the port (47900) and a folder for files. It starts at each sign-in (the user's Run
   key) and shows an icon in the notification area: idle, in use, controlled or paused. Its menu has Pause (the host changes nothing until resumed: no launches, kills, files written, faults), Restart,
   Restart as administrator (needed for network faults), Start at sign-in and Settings.
3. Let TCP 47900 in through the firewall from the server and from developers. Hosts announce themselves on UDP 47901.

Settings are in `%LocalAppData%\Unison\Automation\host.json`, read first, then the command line:

| `host.json` | Command line | What |
|---|---|---|
| `port` | `--port N` | TCP port; 47900 |
| `key` | `--key secret` | The lab's key. Without one, only drivers on the same computer are taken, with no proof; with one, those too give it (a driver of the account that runs the host finds it in `host.json`, or takes `UNISON_KEY`) |
| `files` | `--files folder` | Where files sent without a full path go |
| `catalogue` | `--app name=path` | Apps tests launch by name: `[{ "name": "demo", "executable": "C:\\Sample\\Sample.Demo.exe", "arguments": [] }]` |
| `winDivert` | `--windivert folder` | Folder with `WinDivert.dll` and `WinDivert64.sys`, for network faults |
| | `--console` | Run in a console window instead of the notification area |
| | `--settings file` | Read another settings file |

The host's log is `host.log` beside `host.json`. Use the same key on every lab computer and in the server's `hostKey`.

With an installed host and the key in the server's `hostKey`, a run uses the host as it is and copies only its apps
over SSH (listed in `deployed\apps.json` there, removed afterwards). A computer without an installed host gets one
copied over SSH for the run, with the same key.

## 2. SSH from the server

The server reaches a lab computer over SSH to check it, copy files and start a host. It uses the OpenSSH client of the
server's computer, so the server's user needs that client and its keys. The lab computer needs:

- OpenSSH server running, with the key of the server's user accepted. The server never types a password
  (`BatchMode=yes`), and accepts a new host key the first time it sees one.
- The SSH user signed in on its desktop, unlocked: tests drive that desktop. SSH's own session has no desktop, so the
  server starts the host through an interactive scheduled task of that user (as administrator for elevated runs).
- Windows PowerShell, and `tar` on Windows 10 and later. Windows 7 works with its own scripts (PowerShell 2.0) and
  `sftp`.

Try it from the server's computer, with the computer's SSH name (an alias of `~/.ssh/config`, or `user@address`):

```
unison check pc-lab-1                         # Windows, user, signed in or not, locked, free space
unison prepare pc-lab-1 --app demo=C:\Sample\Sample.Demo.exe [--host <host folder>]
unison clean pc-lab-1
```

`prepare` copies the host (from the `host` folder beside the program unless `--host` says) and the apps to
`%LocalAppData%\Unison\Automation\deployed` on that computer, starts the host with a new key, checks that its port
answers from here, and writes `--session` (`%LocalAppData%\Unison\Automation\session.json` here by default). `clean`
stops that host and removes the folder; it does nothing for a computer that has an installed host.

## 3. Add the computer to the server

An admin adds it on Studio's Computers page (add, check over SSH, change, remove), or in `server.json`:

```json
"computers": [
  { "name": "lab-1" },
  { "name": "lab-2", "address": "10.0.0.12", "user": "tester", "port": 22, "keyFile": "C:\\keys\\lab" }
],
"hostKey": "the lab's key"
```

- `name` is what setups and people call it; it is also its SSH name when `address` is empty. It cannot contain `:`,
  be `this`, or repeat another name.
- What is left out comes from the SSH configuration and keys of the server's user (port 22).
- The check on the Computers page says why SSH failed, whether a user is signed in, whether the host's port answers
  from the server, and whether an installed host takes the lab key.

The server's own desktop is "this"; a shared server running as a service leaves it off (`thisComputer`).

## 4. Virtual machine templates

A pool names a Windows template. Build it once, unattended, on a computer with QEMU (a build needs no administrator
rights), then try it. The full option list is `unison` without arguments; the details are in
`docs/virtual-machines.md` of the repository.

```
unison vm template --iso Win11.iso --openssh OpenSSH-Win64.msi --out src\driver\Templates\win11-core --install installers --host host --core [--virtio virtio-win.iso]
unison vm try --template src\driver\Templates\win11-core --host host --check check.ps1
```

| Option | Does |
|---|---|
| `--iso` | Windows install image |
| `--openssh` | OpenSSH installer (`.msi` or `.zip`) |
| `--out` | The template's folder |
| `--install folder` | Runs each installer in it at the first sign-in (such as the .NET Desktop Runtimes) |
| `--host folder` | Places the host in the template, compiled ahead of time, so a run only compares hashes |
| `--core` | Strips Windows (Defender, updates, store apps, search, telemetry) for quick, small machines. Leave it off for machines that should look like the lab computers |
| `--virtio file` | Virtio disk and network drivers; machines boot about 4 s faster |
| `--edition name` | The Windows edition |
| `--setup newer.iso` | Windows 7: a Windows 10 ISO applies the image |
| `--qemu folder` | Where QEMU is |

A template has a test user `tester` that signs in by itself (its password is stored in the image: for throwaway
machines only), an SSH server that accepts only the template's own key, the firewall off and updates off. A build takes
about 16 to 27 minutes.

`vm try` starts one machine from the template and reports the time to a signed-in desktop and to the host. Options:
`--provider qemu|hyperv|libvirt|proxmox`, `--memory MB`, `--cpus n`, `--switch name`, `--connection`, `--node`,
`--token`, `--fingerprint`, `--screenshot file.png`, `--program folder`.

In `server.json`, a pool:

```json
"vms": [{ "name": "win11", "template": "templates/win11-core", "memoryMb": 4096, "cpus": 2, "max": 2 }]
```

Other pool settings: `provider` (default `qemu`), `program` (where the provider's tools are), `runsOnly` (keeps its
machines for runs, out of reach of people getting one by hand), `diskGb`, and `switch`, `connection`, `node`, `token`,
`fingerprint` for the providers below. A machine got by hand is thrown away when given back or when its time ends.

A local server made for the first time gets a pool from the best template in `%LocalAppData%\Unison-VM\templates`, started
with QEMU from `Unison-VM\qemu` when it is there.

## 5. Providers

| Provider | Runs machines with | Saved desktops | Needs |
|---|---|---|---|
| `qemu` (default) | QEMU, with WHPX on Windows or KVM on Linux | KVM only | No administrator rights |
| `hyperv` | Hyper-V's PowerShell module | Checkpoints with memory | Hyper-V on; the server's account in Hyper-V Administrators (the installed service gets it) |
| `libvirt` | libvirt domains through `virsh` on the server's computer | libvirt save files | `libvirt-daemon-system`, `libvirt-clients`, `passt`; the server's user in the `libvirt` group |
| `proxmox` | Proxmox VE through its REST API and a token | Snapshots with memory | A token with the rights listed in `docs/virtual-machines.md` |

A saved desktop is a machine kept at its signed-in desktop with its memory; later machines resume from it in seconds
instead of booting (about 35 to 50 s).

- **Hyper-V** needs the template's disk as a VHDX, once: `unison vm vhdx --template src\driver\Templates\win11-core`.
  Machines use Hyper-V's Default Switch (reachable from the server's computer only) or the pool's `switch`.
- **libvirt**: `connection` is the URI, `qemu:///system` when empty. Machines use passt networking on loopback.
- **Proxmox**: pool settings `connection` (`https://pve:8006`), `node`, `token` (`user@realm!name`) and `fingerprint`
  of its certificate. Keep the token's secret out of `server.json`:
  `unison vm proxmox-secret --folder <server folder> --pool <pool>` reads it from standard input; without
  it the server reads `UNISON_PROXMOX_SECRET`. Import the template once:

  ```
  unison vm proxmox-import --template src\driver\Templates\win10-core --proxmox https://pve:8006 --node pve --token "unison@pve!automation" --fingerprint <sha256> --virtio virtio-win.iso [--storage local-lvm] [--upload-storage local] [--bridge vmbr0]
  ```

  The import boots a copy of the template in local QEMU to install the guest agent, so the computer needs QEMU too.
  The server must reach the machines' bridge.

Not in a container: Hyper-V pools, and QEMU without `/dev/kvm`. On Linux or WSL QEMU needs `qemu-system-x86`,
`qemu-utils`, `openssh-client` and the user in the `kvm` group.

## 6. Check and use

```
unison doctor        # on the server's computer: tells whether each pool can start machines
unison computers --server name:47950 --user <name> --fingerprint <hex>     # computers and pools, and their state
unison machine get win11 [--keep] [--hours n]                              # a machine by hand
unison machine screenshot <machine> file.png
unison machine release <machine>
```

A **setup** is a saved choice of computers for runs: this computer, machines of pools, lab computers, and which
actor goes where. Save one so people run with a name:

```
unison setup save lab-two --computer lab-1 --computer lab-2
unison setup save mixed --this --vm win11:2 --actor operator=lab-1
unison setups
unison test MyApp.UiTests.csproj --setup lab-two --server ...
```

`--plan` on `test`, `run` or `submit` shows where each test would run without running it.
