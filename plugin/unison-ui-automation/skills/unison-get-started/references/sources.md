# Where each piece comes from

Work from the local Unison checkout. Use a configured NuGet source or build the packages locally.

- Packages: `Unison.Endpoint.WinForms` and
  `Unison.Endpoint.Avalonia` (for apps), `Unison.Testing` (for tests, with the Driver inside), what they depend on
  (`Unison.Protocol`, `Unison.Abstractions`) and `Unison.Templates`;
- the installers and the container images.

## Build from the repository

Run these commands from the checkout root.

| Piece | How |
|---|---|
| Studio and host installers | `dotnet run --project build/Package` → `artifacts/studio/Unison.Studio-Setup.exe` and `artifacts/host/Unison.Host-Setup.exe` |
| Container images | `pwsh deploy/docker/build.ps1` → `artifacts/docker/*.tar`; `deploy/docker/compose.yaml` starts them |
| Packages | `pwsh deploy/pack-local.ps1` packs every package as the next `-dev` version into `artifacts/local-feed` and adds it as the source `unison-local`; projects reference that version as a published one |
| The template | `dotnet pack src/driver/Templates/Unison.Templates.csproj -o <folder>`, then `dotnet new install <folder>/Unison.Templates.<version>.nupkg` (the package brings the skills; installing the folder `src/driver/Templates/unison-uitest` does not) |
| `unison` (the command line, project `src/apps/Cli`) | `dotnet build src/apps/Cli` → `src/apps/Cli/bin/Debug/net10.0/unison.exe`; or `dotnet pack` it and `dotnet tool install --global Unison.Cli --add-source <folder>` |

Built this way, the programs are not on the PATH: call them by their full path or add their folders to it.

Or, without packing, an app references the endpoint's project from a clone, by any relative or absolute path to it:

```xml
<ProjectReference Include="..\external\unison\src\endpoint\WinForms\Unison.Endpoint.WinForms.csproj" />
```

The projects it needs (the protocol, the abstractions) come with it.

A test project made with `dotnet new unison-uitest --driver <path to Unison.Driver.csproj>` builds against
the Driver's and Testing's projects instead of the package.
