using System;
using System.IO;

namespace Unison.Package;

internal static partial class Program
{
    private static void PackageAvaloniaHost(string root, bool native)
    {
        const string id = "Unison.Host.Avalonia";
        const string project = "src/apps/Host/Avalonia/Unison.Host.Avalonia.csproj";
        string version = VersionOf(root, project);
        Run(root, "dotnet", ["tool", "restore"]);
        string[] variants = native ? ["native"] : ["online", "offline"];
        foreach (string variant in variants)
        {
            bool offline = variant != "online";
            string output = Path.Combine(root, "artifacts", "host-avalonia", variant);
            string stage = Path.Combine(output, "staging");
            if (Directory.Exists(stage))
                Directory.Delete(stage, true);
            Directory.CreateDirectory(stage);
            Run(
                root,
                "dotnet",
                [
                    "publish",
                    project,
                    "-c",
                    "Release",
                    "-r",
                    "win-x64",
                    "--self-contained",
                    offline ? "true" : "false",
                    .. native
                        ? new[]
                        {
                            "-p:HostNative=true",
                            "-p:IlcOptimizationPreference=Size",
                            "--artifacts-path",
                            Path.Combine(root, "artifacts", "host-native", "build"),
                        }
                        : new[] { "-p:DebugType=none" },
                    "-p:SatelliteResourceLanguages=\"en;es\"",
                    "-o",
                    stage,
                    "--nologo",
                    "-v",
                    "q",
                ]
            );

            // The native linker emits its symbols after ComputeFilesToPublish.
            if (native)
                File.Delete(Path.Combine(stage, "Unison.Host.Avalonia.pdb"));

            // Same installed product, separate release directories. Only the small package
            // asks Velopack to check and bootstrap the Windows Desktop Runtime.
            string[] vpk = offline ? ["--skipVeloAppCheck"] : ["--skipVeloAppCheck", "--framework", "net10.0-x64-desktop"];
            var installer = new Installer(
                id,
                "Unison Host (Avalonia)",
                stage,
                "Unison.Host.Avalonia.exe",
                Path.Combine(root, "src", "apps", "Host", "host.ico"),
                "StartMenuRoot",
                output,
                vpk
            );
            PackInstaller(root, installer, version);
            File.Move(Path.Combine(output, id + "-Setup.exe"), Path.Combine(output, id + "-" + variant + "-Setup.exe"), true);
        }
    }
}
