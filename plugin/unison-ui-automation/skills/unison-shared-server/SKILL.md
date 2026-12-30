---
name: unison-shared-server
description: Set up, run and update a shared Unison server for a team - `unison server install` as a Windows service or systemd service, its data folder and server.json, adding people and roles with `unison user`, the certificate fingerprint people connect with, the container images, firewall ports and logs. Use when asked to set up, configure, secure, update or remove a shared automation server.
---

# A shared automation server

A shared server keeps a team's suites, runs them on lab computers and virtual machines, keeps the results, and lets
people sign in with roles. It is a service of its computer: it starts with it and needs nobody signed in. Lab
computers and virtual machine pools have their own skill, `unison-lab-computers`; when something does not work, see
`unison-troubleshoot`.

Section 1 installs it, 2 reads its folder and configuration, 3 adds people, 4 says how people connect, 5 covers
containers, 6 the firewall, 7 the logs and updates.

## 1. Install

Windows: in a terminal opened as administrator. Linux: with `sudo`.

```
unison server install [--admin <name>] [--port 47950] [--folder <data folder>]
```

Use the `unison` that comes with Studio (`references/sources.md` of `unison-get-started` says
where it comes from). The command copies the program, with its `host` folder, and sets up the service:

| | Windows | Linux |
|---|---|---|
| Program | `C:\Program Files\Unison\Automation Server` | `/opt/unison` |
| Data folder | `C:\ProgramData\Unison\Automation\Server` | `/var/lib/unison` |
| Service | `UnisonServer` ("Unison Server"), starts with Windows | systemd unit `unison`, enabled |
| Account | `NT SERVICE\UnisonServer`, with modify rights on the data folder and, where the group exists, in Hyper-V Administrators | system user `unison`, owner of the data folder |
| Firewall | An inbound TCP rule for the port, for the program | None: open it yourself (section 6) |

If the data folder has no `server.json`, it writes one with the port. If the folder has nobody yet, it asks for the
first admin's name (or takes `--admin`) and password: at least 12 characters, from `UNISON_PASSWORD` or typed.
With no terminal and no `--admin` it stops.

Check it:

```
sc query UnisonServer          # Windows
systemctl status unison       # Linux
unison doctor --server <name>:47950 --user <admin> --fingerprint <hex>
```

Remove it with `unison server uninstall` (same rights): it stops and deletes the service, the firewall rule
(Windows) and the program, and keeps the data folder.

A service has no desktop, so runs cannot use the server's own desktop (`thisComputer` stays off). To test on that
computer too, install the host on it and add it as a lab computer.

## 2. The data folder and server.json

| File or folder | What |
|---|---|
| `server.json` | The configuration (below) |
| `users.json` | People, their roles and their passwords as salted hashes |
| `setups.json` | Saved setups |
| `server.pfx.protected` (Windows), `server.pfx` (Linux) | The server's own certificate, made at the first start, valid five years |
| `server.address` | `127.0.0.1:<port> <fingerprint>` while the server runs |
| `server.log` | What the server did and who asked |
| `server.lock` | Held by the running server: one server per folder |
| `runs\` | Every run with its files and results |

`server.json` is JSON with camel-case names. An admin changes it on Studio's Server page (forms, or JSON checked
against the schema); it applies at once, except `port` and `listen`, which the next start reads. After editing the file
by hand, restart the service. A server cannot change between local and shared while it runs.

| Setting | What |
|---|---|
| `port` | TCP port; 47950 when 0 |
| `name` | The name people see; the computer's name when empty |
| `listen` | An address to listen on; every address when empty |
| `announce` | Announces itself on the local network (UDP 47962 broadcast); on unless `false` |
| `guests` | `true` lets people watch without signing in, as viewers; off unless set. Turn it on only on a closed network |
| `thisComputer` | Whether runs may use the server's own desktop; leave it off for a service |
| `computers` | Lab computers: `name`, and optionally `address`, `user`, `port`, `keyFile` of their SSH |
| `hostKey` | The lab's key, the same as on the installed hosts of the lab computers |
| `vms` | Virtual machine pools |
| `apps` | Apps a run copies to its computers: `name`, `folder`, `executable`, `arguments` |
| `hostFolder` | The host to copy to computers; the `host` folder beside the program when empty |
| `certificate` | A PFX file from an authority the clients trust, its password in `UNISON_CERTIFICATE_PASSWORD` in the server's environment; needed only for the web Studio when browsers do not trust the server's own certificate |
| `pushApple*`, `pushFirebase`, `pushContact`, `pushProxy` | Push notifications to the phone Studio |

Lab computers, `hostKey`, `vms` and `apps` are explained in `unison-lab-computers`.

## 3. People and roles

| Role | May |
|---|---|
| `admin` | Change the server, its people, computers and pools; anything a tester does |
| `tester` | Run tests, add suites and setups, get machines, take control of computers |
| `viewer` | Watch runs, results and desktops |

The last admin cannot be removed or lowered. The first admin comes from `server install`. Later, an admin adds people
and changes roles on Studio's Server page; the change applies at once. On the server's computer, in a terminal with
rights on the data folder:

```
unison user --folder <data folder> --name <name> --role admin|tester|viewer
```

It asks for the password (or reads `UNISON_PASSWORD`); `--keep-password` changes only the role. The role
defaults to `tester`. Passwords have at least 12 characters.

## 4. How people connect

The server makes its own certificate, so people trust it by its fingerprint. Give it to them through a channel you
trust, not the network they connect over:

- It is in `server.address` in the data folder, after the port.
- A server started in the foreground prints it as it starts. A service does not print it: read the file.
- Studio's Servers page also lists servers announcing themselves on the network; the person compares the fingerprint
  it shows with the admin's.

People connect as `unison-get-started` section 6 says: Studio by address (`name:47950`), the command line with
`--server name:47950 --user <name> --fingerprint <hex>`, the web Studio at `https://<server>:8443`. A client remembers
the fingerprint it trusted for an address. When the certificate changes (its file is deleted, or the folder is new),
clients refuse until given the new fingerprint.

## 5. In containers

Two Linux images: the server (.NET 10) and the web Studio (Caddy).

```
pwsh deploy/docker/build.ps1                           # writes artifacts/docker/*.tar
podman load -i unison-server-<version>.tar     # and the studio-web one, on the computer that runs them
$env:UNISON_PASSWORD = '<12 characters or more>'
podman compose -f deploy/docker/compose.yaml up -d
```

| Variable | What |
|---|---|
| `UNISON_PASSWORD` | Required: the first admin's password |
| `UNISON_ADMIN` | The first admin's name; `admin` |
| `UNISON_NAME` | The server's name; "Automation server" |
| `UNISON_VERSION` | The image tag compose uses |
| `UNISON_STUDIO_SERVER` | `name:port` of another server for the web Studio, one with a certificate browsers trust |

The data folder is the volume mounted at `/data`; the first start writes `server.json` (port 47950, `thisComputer`
and `announce` off) and the first admin. To reach lab computers over SSH, mount a folder with `config` and keys at
`/ssh` (see the commented line in `compose.yaml`) and add the computers in Studio. A container has no virtual machine
pools (Hyper-V, QEMU without `/dev/kvm`) and no desktop of its own. Docker works the same as Podman.

The web Studio is on `http://localhost:8080` on the same computer and `https://<computer>:8443` for others, who trust
its certificate from `https://<computer>:8443/unison-studio-ca.crt` once. On Windows, Podman and Docker Desktop publish
ports on 127.0.0.1 only, until WSL uses mirrored networking (`networkingMode=mirrored` in `.wslconfig`).

## 6. Firewall ports

| Port | From | To | Why |
|---|---|---|---|
| TCP 47950 (or `port`) | People, Studio, command line, pipelines | The server | The server's own port, TLS |
| TCP 8443 and 8080 | Browsers | The web Studio container | Web Studio |
| TCP 22 | The server | Each lab computer | SSH |
| TCP 47900 | The server and developers | Each lab computer | Its host |
| UDP 47962 | The server, broadcast | The local network | The server announcing itself; same network only |

On Linux, open the server's port in your firewall (for example `ufw allow 47950/tcp`).

## 7. Logs and updates

- `server.log` in the data folder: one line per event, with the person who asked. The service manager has its own:
  `journalctl -u unison` on Linux.
- To update, install the new version of the program and run `unison server install` again from it: it stops
  the service, copies the new program over the old one and starts it. Data stays, and a run in progress ends as
  "Interrupted". Studio, the command line and the hosts need not be the same version: each connection checks the
  other side's protocol numbers and names what to update when one is too old.
- In containers: load the new images, set `UNISON_VERSION` and run `podman compose ... up -d` again; the volume
  keeps the data.
- A run's JUnit report (`unison test ... --junit file.xml`, for a pipeline) counts a test that was retried once,
  by its last attempt, with "Passed on attempt N." or "Failed after N attempts." as its output. The server passes a
  run's retries, test timeout and fail-fast to its program as `UNISON_RETRIES`, `UNISON_TEST_TIMEOUT`
  and `UNISON_FAIL_FAST`.
- Back up the data folder. On Windows the certificate is encrypted for the service's account, so a copy on another
  computer makes a new certificate and a new fingerprint.
