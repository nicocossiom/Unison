# Windows releases

The [Unison workflow](../.github/workflows/unison.yml) builds the Windows desktop, packaging and test projects and runs the fast and timeline tests on pull requests and pushes to develop and main. It targets Windows x64 for distribution. The portable Avalonia Host has limited desktop control outside Windows and has not been validated on macOS.

Start work on a branch off develop. Both protected branches require a pull request and the `verify` check. Only develop can merge into main.

## Rehearse a release

In GitHub Actions, select **Unison → Run workflow** on main. This builds everything without creating a tag, a GitHub Release or a registry package. Download the temporary `unison-windows` artifact within three days. Verify the SHA-256 checksums in its downloads folder and smoke-test both installers on a disposable Windows machine. The installers are unsigned.

| Download | Contents |
|---|---|
| Unison.Studio-Setup.exe | Studio, command line, renderer, Server and Hosts |
| Unison.Host-Setup.exe | WinForms Host for lab machines with .NET Framework 4.8 |
| Unison.Cli-win-x64.zip | Standalone command line with the renderer and complete server folder |
| Unison.Server-win-x64.zip | Standalone server with both Windows Host implementations |
| Unison.Runtime.WinForms.*.zip | Optional Loader runtime for .NET Framework 4.8 or .NET 10 Windows |

Extract ZIPs with their directory structure intact. Run `unison.exe --version` or `Unison.Server.exe --version` after extraction. For Loader deployments, download the matching runtime ZIP from the private release and set `UNISON_RUNTIME_SOURCE` to its local path.

## Publish

1. Bump Studio's project version for each release. Update changed components and their dependent packages, including Testing and Templates when the driver or runtime changes. Keep the driver's RuntimeVersion aligned with the runtime project.
2. Run the rehearsal on develop. Open a pull request from develop to main. Merging this PR starts the release. The workflow derives the tag from Studio's version, for example `v0.1.0`.
3. The workflow builds from the merge commit, tests the Loader with both archives, then uploads downloads to a draft release. It pushes the eight NuGet packages in dependency order and publishes the draft once the pushes succeed. Existing package versions are skipped. Never reuse a version for different contents. If publishing fails, check for partially published packages before retrying.

The build uses the workflow token. No personal publishing token is needed. GitHub Packages access is separate from repository visibility. The NuGet source is `https://nuget.pkg.github.com/nicocossiom/index.json`. Grant consuming repositories Actions read access to the private packages and set `packages: read` in their workflows. For local restores, use a classic personal access token with `read:packages` in user-level NuGet settings. Keep credentials out of the checkout. See [GitHub's NuGet guide](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-nuget-registry).
