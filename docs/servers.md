# Installers and servers

## Installers

The packaging project restores Velopack from the local .NET tool manifest and runs `vpk pack` for each installer.

```powershell
dotnet run --project build/Package
```

The build produces `artifacts/studio/Unison.Studio-Setup.exe` with Studio, Host and the command line,
and `artifacts/host/Unison.Host-Setup.exe` for lab computers. Use `--host-only` or `--studio-only`
for one installer. Use `--fast` for development builds without ahead-of-time compilation.

For a Windows x64 Avalonia Host, run `dotnet run --project build/Package -- --avalonia-host`. The default Avalonia installer includes its runtime through NativeAOT. See the [Host build guide](../src/apps/Host/README.md) for managed alternatives and Windows 7 compatibility.


For a silent installation on a lab computer, run `Unison.Host-Setup.exe --silent`.

`unison doctor` checks a computer once it is installed: this program and which one the PATH finds, the Studio and host installed and whether a newer Studio is out, a signed-in unlocked desktop, the .NET SDK, a host on port 47900, this computer's own server (started if needed) and whether each of its pools can start machines, the apps running with an endpoint, and with `--server` (or `UNISON_SERVER`) a shared server, signed in. It checks the protocol numbers of the host, the servers and the endpoints. Each warning and problem comes with what to do, with the command where there is one; it exits with 1 when there is a problem.

## A shared server

A team's server is a service of its computer, set up by one command (Windows: as administrator; Linux: with `sudo`):

```
unison server install [--admin name] [--port 47950] [--folder data-folder]
unison server uninstall
```

`install` copies the program to `C:\Program Files\Unison\Automation Server` or `/opt/unison`, makes the data
folder (`C:\ProgramData\Unison\Automation\Server` or `/var/lib/unison`) with its configuration and first admin
(the password from `UNISON_PASSWORD`, else asked for), and starts the service: on Windows `UnisonServer`
under the virtual account `NT SERVICE\UnisonServer`, with rights on its folder, Hyper-V's where it is installed,
and a firewall rule for its port; on Linux the systemd unit `unison` under the system user of that name.
Running it again updates the program; `uninstall` removes the service and the program and keeps the data. A service has
no desktop: runs use the server's computer through a host installed on it, added as a lab computer.

Virtual machine pools (QEMU, Hyper-V, libvirt, Proxmox VE), their templates and how fast they start:
[virtual-machines.md](virtual-machines.md).

## In containers

Build the local images before starting the services.

```powershell
pwsh deploy/docker/build.ps1
$env:UNISON_PASSWORD = '<at least 12 characters>'; podman compose -f deploy/docker/compose.yaml up -d
```

`compose.yaml` takes those images, at `UNISON_VERSION` or `latest`. On Windows behind a VPN, Podman's virtual
machine may not reach the registry at all (time-outs); `podman machine set --user-mode-networking`, with the machine
stopped, sends its traffic through Windows. It starts both, the server's folder in a volume and its first admin `admin` (or
`UNISON_ADMIN`). Docker works the same.

To build them from the repository, `pwsh deploy/docker/build.ps1` publishes the web Studio and `unison`, builds
both images and saves them to `artifacts/docker/unison-studio-web-<version>.tar` and
`unison-server-<version>.tar` (`podman load -i` on a computer that cannot reach the registry); `-Push` also
pushes them to the registry specified with `-Registry`.

- `unison-studio-web`: the web Studio served by Caddy (WebAssembly types, Brotli and gzip, hashed files cached
  for good, `/health`). A WebSocket to it goes on to `UNISON_SERVER` (`server:47950`), so the browser trusts
  only the page's own certificate, and the Studio opens on the page's own address. Plain HTTP on 8080 is for the same
  computer, `http://localhost:8080`; other computers are sent to HTTPS on 8443, with certificates from Caddy's own CA,
  which they trust from `/unison-studio-ca.crt`. `UNISON_STUDIO_SERVER=name:port` names another server instead, for a shared
  server with a certificate the browsers already trust.
- `unison-server`: a shared server on .NET 10, port 47950 for the desktop Studio and the command line. Lab
  computers are reached over SSH as from Windows: mount a folder with `config` and keys at `/ssh`, and add them on the
  Computers page.

Not in a container: virtual machine pools (Hyper-V, and QEMU without `/dev/kvm`), and the server's own desktop ("This
computer"). The server lists everyone as connected from the web Studio's container.

On Windows, Podman and Docker Desktop run the containers in WSL, which publishes their ports on `127.0.0.1` only: other
computers reach them once WSL uses mirrored networking (`networkingMode=mirrored` in `.wslconfig`) and the firewall lets
8080, 8443 and 47950 in. A Linux server publishes them on its own addresses.
