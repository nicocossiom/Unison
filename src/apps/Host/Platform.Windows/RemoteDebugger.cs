using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

/// <summary>Visual Studio's remote debugger, started on this computer for a developer to attach to its apps.</summary>
internal static class RemoteDebugger
{
    private const int Port = 4026;
    private static Process? _running;

    public static DebuggerInfo Start()
    {
        string address = $"{Environment.MachineName}:{Port.ToString(CultureInfo.InvariantCulture)}";
        if (_running is { HasExited: false })
            return new DebuggerInfo(true, address, "Running already.");
        string? msvsmon = Find();
        if (msvsmon is null)
            return new DebuggerInfo(
                false,
                null,
                "Visual Studio's remote tools are not installed on this computer (msvsmon.exe): install \"Remote Tools for Visual Studio\"."
            );
        _running = Process.Start(
            new ProcessStartInfo(msvsmon, $"/nostatus /silent /nosecuritywarn /port {Port}") { UseShellExecute = false }
        );
        HostLog.Write($"Started the remote debugger: {msvsmon}");
        return new DebuggerInfo(
            true,
            address,
            "In Visual Studio: Debug > Attach to Process, connection type Remote (Windows), target " + address + "."
        );
    }

    private static string? Find()
    {
        List<string> roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        ];
        foreach (string root in roots.Where(Directory.Exists))
        {
            foreach (string folder in Directory.GetDirectories(root, "Microsoft Visual Studio*"))
            {
                try
                {
                    string? found = Directory
                        .GetFiles(folder, "msvsmon.exe", SearchOption.AllDirectories)
                        .Where(path => path.IndexOf(@"\x64\", StringComparison.OrdinalIgnoreCase) >= 0)
                        .OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
                    if (found is not null)
                        return found;
                }
                catch (UnauthorizedAccessException)
                {
                    // A folder the user may not read.
                }
            }
        }
        return null;
    }
}
