# Virtual machines

A server runs tests on virtual machines from pools: each pool names a Windows template and a provider that starts its
machines. Everything after a machine is up (preparing it over SSH, starting the host, the run, recording, results) is
the same as for a lab computer.

## Providers

A provider (`IVmProvider` in `src/apps/Server/VirtualMachines`) starts a machine from a pool's template,
says how to reach it over SSH and where its host listens, takes a screenshot, and gives it back with every change
thrown away. A pool's `"provider"` chooses it:

| Provider | Runs machines with | Saved desktops | Needs |
|---|---|---|---|
| `qemu` (the default) | QEMU, with WHPX on Windows or KVM on Linux | KVM only | No administrator rights |
| `hyperv` | Hyper-V, through its PowerShell module | Checkpoints with memory | Hyper-V on, the server's account in Hyper-V Administrators |
| `libvirt` | libvirt domains through `virsh`, on the server's computer | libvirt save files | `libvirt-daemon-system`, `libvirt-clients`, `passt` |
| `proxmox` | Proxmox VE, through its REST API and an API token | Snapshots with memory | A token with the rights below |

A **saved desktop** is a machine stopped at its signed-in desktop and kept with its memory: later machines resume from
it in seconds instead of booting. Machines that boot take about 35–50 s to their desktop; resumed ones 2.5–4 s (see
Measurements).

## Pools

In `server.json`, beside the lab computers and the apps a run copies:

```json
{
  "port": 47950,
  "vms": [{ "name": "win11", "template": "templates/win11-core", "memoryMb": 4096, "cpus": 2, "max": 2 }],
  "computers": [{ "name": "lab-1" }, { "name": "lab-2", "address": "10.0.0.12", "user": "tester" }],
  "apps": [{ "name": "example", "folder": "builds/example", "executable": "Example.exe", "arguments": [] }]
}
```

A pool may be for runs only, keeping its machines out of reach of people getting one by hand. A machine got by hand
is thrown away when given back or after its time; it can be kept for up to a month, and extended by its owner. A
local server made the first time has a pool from the best template it finds (see the README, "This computer").

## Templates

A template is built once, unattended, from a Windows ISO and Microsoft's OpenSSH installer, and tried before use:

```powershell
unison vm template --iso Win11.iso --openssh OpenSSH-Win64.msi --out src\driver\Templates\win11-core --install installers --host host --core [--virtio virtio-win.iso]
unison vm try --template src\driver\Templates\win11-core --host host --check check.ps1
unison vm try --template src\driver\Templates\win11-core --provider libvirt   # or hyperv, proxmox (--connection, --node, --token)
```

- **What it has:** a test user `tester` that signs in by itself, an SSH server that accepts only the template's own
  key, the firewall off, the screen kept on and Windows Update off. The password is stored in the image for the
  automatic sign-in: right for a throwaway test machine only. Windows installs with no internet, so setup fetches no
  updates.
- **`--install folder`** runs each installer in it at the first sign-in (the .NET Desktop Runtimes 8, 10 and 11);
  **`--host folder`** places the host where runs deploy it, compiled ahead of time, so a run only compares hashes. The
  build also compiles .NET Framework's queued libraries, so PowerShell over SSH starts quickly.
- **Windows PE stage:** instead of Setup's own copy step, a script in Windows PE partitions the disk, writes Windows with
  DISM and restarts into it; Windows goes on with the answer file. No administrator rights are needed on the computer
  that builds, since Windows PE runs as SYSTEM inside the machine.
- **`--core`** strips Windows for everyday CI, in two steps. At the first sign-in, after the installers: store apps for
  the user, scheduled maintenance, telemetry and update tasks, visual effects. Then the builder starts the machine once
  more from the ISO and the Windows PE script works on the installed Windows while it is offline: Defender's services,
  Windows Update's orchestrator and repair service, provisioned store apps (except Notepad, Terminal and the package
  installer), OneDrive, unneeded packages, SmartScreen, search indexing, SysMain, error reporting and Delivery
  Optimization go, and the component store is cleaned. Edge and WebView2 stay. Defender goes only after the installers:
  with it off from the start, every Windows Installer package waits minutes. A template without `--core` is kept for
  runs that should look like the lab computers.
- **`--virtio virtio-win.iso`** gives the template virtio disk and network drivers (Microsoft-signed); its machines
  then use virtio devices instead of emulated SATA and Intel ones, and boot about 4 s faster.
- **Windows 7** (`--setup <Windows 10 ISO> --edition "Windows 7 PROFESSIONAL"`): Windows 7's Windows PE cannot apply an
  image, so Windows 10's applies it. The install folder holds the servicing stack and SHA-2 updates (`.msu`, added
  offline) and the .NET Framework 4.8 offline installer; virtio-win 0.1.173 (later ones break Windows 7's boot); the
  OpenSSH 10.4 zip. Windows 7 has its own setup, core and preparing scripts, for PowerShell 2.0. Its offline strip is
  skipped (Windows 10's NTFS would make Windows 7 run CHKDSK at every start); its online strip turns off Defender,
  Windows Update, SysMain and Search.

## QEMU

The same program on a Windows laptop (WHPX, Hyper-V's hypervisor) and on a Linux server (KVM):

- **Disks:** a qcow2 overlay on the template's disk per machine, deleted when it stops.
- **Network:** user-mode; SSH and the host's port are forwarded to loopback ports chosen per machine, so nothing is
  reachable from outside the server's computer.
- **Devices:** q35, SATA, an Intel e1000e card and a standard display, all with drivers built into Windows (or virtio).
- **Processor:** `qemu64` plus the x86-64-v2 features Windows 11 requires. `-cpu max`, Skylake, AVX and XSAVE make WHPX
  stop the virtual processor.
- **Restarts under WHPX:** a guest restart stops WHPX's virtual processor, so QEMU treats a restart as a power-off and
  pauses (`-action reboot=shutdown,shutdown=pause`). The reason in QMP's SHUTDOWN event tells them apart:
  `guest-reset` quits QEMU and starts it again on the same disk. QEMU's QMP port takes one client, which the machine
  holds, so screenshots go through it.
- **Saved desktops under KVM:** WHPX cannot save a running machine, so on Windows machines boot each time. Under KVM the
  first machine of a pool boots to its desktop, settles and is saved once (memory, devices and its disk layer); every
  later one resumes from it on a layer of its own, and its clock is set to the present over SSH. Saving costs about
  107 s once per pool and template.
- **On Linux or WSL:** `qemu-system-x86`, `qemu-utils` and `openssh-client`, the user in the `kvm` group, the command
  line published for `linux-x64`, templates in the Linux file system (machines on `/mnt/c` are slow). Processes started
  by one `wsl` command do not outlive it.

## Hyper-V

A pool with `"provider": "hyperv"` uses the same template, given a VHDX copy of its disk once:

```powershell
unison vm vhdx --template src\driver\Templates\win11-core
```

This converts the disk with `qemu-img`, clears the sparse flag (Hyper-V refuses sparse disks) and names it in
`vm.json` (`"hyperVDisk"`). Each machine is a Generation 1 machine of its own on a differencing VHDX, on the Default
Switch (reachable from the server's computer only) or the pool's `"switch"`, reached at the address Hyper-V reads from
the guest. A machine boots once, settles 20 s and is checkpointed with its memory; later leases restore the checkpoint,
and giving it back restores it again. A saved state belongs to one machine, so a pool's machines are kept between
leases (`unison-<pool>-<hash>-<n>`, files under the server's `hyperv` folder); one made for another template, memory,
processor count or switch is made again. A server installed as a service gets Hyper-V Administrators for its account.

## libvirt

A pool with `"provider": "libvirt"` runs libvirt domains on the server's computer, visible in virt-manager and Cockpit.
`"connection"` is the libvirt URI (`qemu:///system` when empty; `qemu:///session` runs them as the server's user).

- Each domain has the QEMU provider's devices plus a VNC display on loopback, on a throwaway qcow2 layer. libvirt's
  `qemu64` model also asks for AMD's `svm`, so it is given with `check='none'`.
- **Network:** user-mode through passt, with SSH and the host's port forwarded from loopback; the guest always has
  10.0.2.15. A libvirt network was not used: a restored desktop keeps the address it was saved with, so every restored
  copy would claim one address on a shared network.
- **Saved desktops** are libvirt's save files (`virsh save`, `virsh restore --xml`). libvirt restores a save only under
  its own name and UUID, with the description dumped from the save itself, so a pool's machines are kept like
  Hyper-V's; each later lease restores on a fresh layer with ports of its own. (Snapshots with memory also work but
  take 8–10 s to revert against 2.5 s.)
- With the system connection, libvirt's QEMU user must reach the template and the server's work folder (a home folder
  with mode 750 is not enough); the server's user is in the `libvirt` group.

## Proxmox VE

A pool with `"provider": "proxmox"` runs machines through Proxmox's REST API; nothing reaches Proxmox over SSH. Pool
settings: `"connection"` (`https://pve:8006`), `"node"`, `"token"` (`user@realm!name`) and `"fingerprint"` (SHA-256
of Proxmox's self-signed certificate; an authority the server trusts when empty). The token's secret is never in
`server.json`: `unison vm proxmox-secret --folder <server folder> --pool <pool>` reads it from standard input
and stores it beside the server's certificate; without it the server reads `UNISON_PROXMOX_SECRET`.

The template is imported once:

```powershell
unison vm proxmox-import --template src\driver\Templates\win10-core --proxmox https://pve:8006 --node pve --token "unison@pve!automation" --fingerprint AB:CD:... --virtio virtio-win.iso [--storage local-lvm] [--upload-storage local] [--bridge vmbr0]
```

Proxmox learns a machine's address from the QEMU guest agent, which templates lack, so the first import boots a copy
of the template's disk in local QEMU, installs the virtio serial driver and the agent over SSH and flattens it into
`disk-proxmox.qcow2`. That disk is uploaded to a storage that takes imports, made into a machine on `--storage` (which
needs linked clones and snapshots) and turned into a template named after the template folder and its disk's time.

Each machine of a pool is a linked clone, kept between leases: it boots once, settles and is snapshotted with its
memory; later leases roll back to that snapshot, and giving it back stops it. The server reaches it at the address its
agent reports, so the bridge must be reachable from the server. Proxmox's API takes no screenshots: a machine that
never becomes ready is looked at in Proxmox's console.

The token needs VM.Allocate, VM.Clone, VM.Config.*, VM.PowerMgmt, VM.Snapshot, VM.Snapshot.Rollback, VM.Audit and
VM.GuestAgent.Audit on the machines, Datastore.AllocateSpace and Datastore.Audit on the storage, SDN.Use on the bridge,
and Datastore.AllocateTemplate on the upload storage for importing.

## Measurements

Laptop, 2 processors and 4 GB per machine, measured with `vm try` (start to a driver connected to the host):

| | Desktop over SSH | Host ready | In all |
|---|---|---|---|
| Windows 11 core, WHPX, boots | 36–43 s | 6.5–15 s | about 47 s |
| Windows 11 core with virtio, WHPX, boots | 32–37 s | 6–9 s | about 42 s |
| Windows 11 core, KVM in WSL, resumed from its saved desktop | 2.6–3.7 s, clock set included | 14–16 s | about 20 s |
| Windows 10 core, libvirt (KVM in WSL), restored | 2.5–2.6 s (start 1.2–3.1 s) | 8.2–8.7 s | about 13 s |
| Windows 10 core, Proxmox VE (nested in Hyper-V), rolled back | 3.4–4.1 s (start 2.5–4.0 s) | 9–15 s | about 18 s |
| Windows 7 core, WHPX, boots | 19.6–25.8 s | 7.0–8.8 s | about 30 s |

| Template (WHPX) | Build | Disk | Processes / services |
|---|---|---|---|
| Windows 11 core | 16–18 min | 17.3 GB | 112 / 80 |
| Windows 11 full | 27 min | 24.5 GB | 140 / 92 |
| Windows 7 core | 19–22 min | 12 GB | |

A smoke run through a server, submit to result with the machine thrown away: 68 s on Windows (WHPX, core); 26 s on
Linux (KVM, resumed desktop), 166 s for the run that also saved the desktop. Giving a machine back takes under 1 s
(QEMU, libvirt) to under 2 s (Proxmox). The host step is slower under KVM in WSL (its files are hashed over `/mnt/c`).

Server runs on two machines of one pool at once, started and prepared together, pass through QEMU (Windows server),
libvirt (Linux server in WSL) and Proxmox; the Windows 7, 10 and 11 core templates run on QEMU and Proxmox.
