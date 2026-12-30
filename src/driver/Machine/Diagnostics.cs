using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Diagnostics.Runtime;
using Microsoft.Win32.SafeHandles;

namespace Unison.Machine;

/// <summary>What a process is doing, seen from outside it: its threads' stacks, a dump. On this computer only.</summary>
public static class ProcessDiagnostics
{
    /// <summary>
    /// Ends a process at once with every process it started and theirs, as a crash would; nothing when it is gone
    /// already.
    /// </summary>
    public static void KillTree(int processId)
    {
        try
        {
            using Process taskkill = Process.Start(
                new ProcessStartInfo("taskkill", $"/PID {processId} /T /F") { UseShellExecute = false, CreateNoWindow = true }
            )!;
            taskkill.WaitForExit(15000);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No taskkill: the process alone.
        }
        try
        {
            using Process process = Process.GetProcessById(processId);
            if (!process.HasExited)
                process.Kill();
            process.WaitForExit(15000);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // Gone.
        }
    }

    /// <summary>
    /// The stacks of every managed thread of a process, by method name, from a snapshot of it (the process goes on at
    /// once); the reason as text when it cannot be read (another bitness, no permission).
    /// </summary>
    public static string Stacks(int processId)
    {
        StringBuilder text = new();
        try
        {
            using DataTarget target = DataTarget.CreateSnapshotAndAttach(processId);
            foreach (ClrInfo version in target.ClrVersions)
            {
                using ClrRuntime runtime = version.CreateRuntime();
                text.AppendLine($"{version.Flavor} {version.Version}, process {processId}, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                int idle = 0;
                foreach (ClrThread thread in runtime.Threads.Where(thread => thread.IsAlive))
                {
                    // Managed frames by method; threads running no managed code are only counted.
                    string[] frames =
                    [
                        .. thread
                            .EnumerateStackTrace()
                            .Where(frame => frame.Method is not null)
                            .Take(200)
                            .Select(frame => $"    {frame.Method!.Type?.Name}.{frame.Method.Name}"),
                    ];
                    if (frames.Length == 0)
                    {
                        idle++;
                        continue;
                    }
                    string what = thread.CurrentException is { } exception ? $", throwing {exception.Type?.Name}: {exception.Message}" : "";
                    text.AppendLine();
                    text.AppendLine(
                        $"Thread {thread.ManagedThreadId} (OS {thread.OSThreadId}){(thread.IsFinalizer ? ", finalizer" : "")}{what}"
                    );
                    foreach (string frame in frames)
                        text.AppendLine(frame);
                }
                if (idle > 0)
                    text.AppendLine().AppendLine($"{idle} more threads run no managed code now.");
            }
        }
        catch (Exception exception)
            when (exception
                    is ClrDiagnosticsException
                        or IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or InvalidOperationException
                        or NotSupportedException
            )
        {
            text.AppendLine($"The stacks of process {processId} could not be read: {exception.Message}");
        }
        return text.ToString();
    }

    /// <summary>
    /// Writes a full dump of a process to a file, in a folder made as needed; why not, when it could not (the file is
    /// not left half written).
    /// </summary>
    public static string? Dump(int processId, string path)
    {
        string full = Path.GetFullPath(path);
        bool created = false;
        string? problem;
        try
        {
            if (Path.GetDirectoryName(full) is { Length: > 0 } folder)
                Directory.CreateDirectory(folder);
            using Process process = Process.GetProcessById(processId);
            using (FileStream file = new(full, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                created = true;
                // Full memory, handles, threads, unloaded modules: what a debugger needs to look at a .NET process.
                const uint Kind = 0x00000002 | 0x00000004 | 0x00000020 | 0x00001000 | 0x00000800;
                problem = MiniDumpWriteDump(
                    process.Handle,
                    (uint)processId,
                    file.SafeFileHandle,
                    Kind,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero
                )
                    ? null
                    : $"Windows refused the dump (error {Marshal.GetLastWin32Error()}).";
            }
        }
        catch (Exception exception)
            when (exception
                    is ArgumentException
                        or InvalidOperationException
                        or IOException
                        or UnauthorizedAccessException
                        or System.ComponentModel.Win32Exception
            )
        {
            problem = exception.Message;
        }
        if (problem is not null && created)
        {
            try
            {
                File.Delete(full);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Left as it is.
            }
        }
        return problem;
    }

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(
        IntPtr process,
        uint processId,
        SafeFileHandle file,
        uint type,
        IntPtr exception,
        IntPtr user,
        IntPtr callback
    );
}
