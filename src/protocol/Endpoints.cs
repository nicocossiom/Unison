using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PolyType;
using StreamJsonRpc;

namespace Unison.Protocol;

/// <summary>An app running with an endpoint.</summary>
/// <param name="App">Its name, as its endpoint gives it.</param>
/// <param name="ProcessId">Its process.</param>
/// <param name="Port">Its endpoint's port on the computer's loopback address.</param>
/// <param name="Executable">Its executable.</param>
/// <param name="Launched">Whether the host launched it.</param>
/// <param name="LogFile">What it writes to its console, kept in this file of the computer, each line stamped; null when not kept.</param>
/// <param name="ParentProcessId">The process that started it; null when not known.</param>
/// <param name="ProcessStart">When its process started, to tell it from another one that got the same id later; null when not known.</param>
public sealed record RunningApp(
    string App,
    int ProcessId,
    int Port,
    string Executable,
    bool Launched,
    string? LogFile = null,
    int? ParentProcessId = null,
    DateTimeOffset? ProcessStart = null
);

/// <summary>What is known of a process by its id.</summary>
public static class ProcessState
{
    /// <summary>Whether the process runs. One that cannot be read, such as an elevated one, counts as running when it exists.</summary>
    public static bool IsRunning(int processId)
    {
        try
        {
            using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>When the process started; null when it does not run or the system does not tell.</summary>
    public static DateTimeOffset? StartOf(int processId)
    {
        try
        {
            using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(processId);
            return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception exception)
            when (exception
                    is System.ComponentModel.Win32Exception
                        or ArgumentException
                        or InvalidOperationException
                        or NotSupportedException
            )
        {
            return null;
        }
    }
}

/// <summary>
/// The endpoints running on a computer, each written down in a file of a shared folder while it runs, so that its host
/// and the driver on the same computer find apps started by hand too.
/// </summary>
public static class EndpointRegistry
{
    /// <summary>The folder: <c>%LocalAppData%\Unison\Automation\endpoints</c>.</summary>
    public static string Folder =>
        Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            "Unison",
            "Automation",
            "endpoints"
        );

    /// <summary>Writes an endpoint's entry; its path, to delete when the endpoint stops.</summary>
    public static string Register(RunningApp app)
    {
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(
            Folder,
            $"{app.ProcessId.ToString(CultureInfo.InvariantCulture)}-{app.Port.ToString(CultureInfo.InvariantCulture)}.json"
        );
        RunningApp entry = app with { ProcessStart = app.ProcessStart ?? ProcessState.StartOf(app.ProcessId) };
        // Whole or not there: a reader never meets half an entry.
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entry, ProtocolJson.Default.RunningApp));
        try
        {
            File.Move(temp, path);
        }
        catch (IOException) when (File.Exists(path))
        {
            File.Replace(temp, path, null);
        }
        return path;
    }

    /// <summary>The process that started this one; null when the system does not tell.</summary>
    public static int? ParentProcessId()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                ProcessBasicInformation information = default;
                int status = NtQueryInformationProcess(
                    new IntPtr(-1),
                    0,
                    ref information,
                    Marshal.SizeOf<ProcessBasicInformation>(),
                    out _
                );
                return status == 0 ? information.InheritedFromUniqueProcessId.ToInt32() : null;
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return GetParentProcessId();
            if (File.Exists("/proc/self/stat"))
                return ParentFromStat(File.ReadAllText("/proc/self/stat"));
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            // Not known.
        }
        return null;
    }

    /// <summary>The parent in a Linux <c>stat</c> line: the fourth field, after the command's name in parentheses; null when it is not there.</summary>
    internal static int? ParentFromStat(string stat)
    {
        int end = stat.LastIndexOf(')');
        string[] fields = end < 0 ? [] : stat.Substring(end + 1).Split([' '], StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 1 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parent)
            ? parent
            : null;
    }

    [DllImport("libc", EntryPoint = "getppid")]
    private static extern int GetParentProcessId();

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr process,
        int informationClass,
        ref ProcessBasicInformation information,
        int length,
        out int returned
    );

    /// <summary>The endpoints written down whose process still runs; entries left by processes that ended are deleted.</summary>
    public static List<RunningApp> Running()
    {
        List<RunningApp> running = [];
        if (!Directory.Exists(Folder))
            return running;
        foreach (string file in Directory.GetFiles(Folder, "*.json"))
        {
            try
            {
                RunningApp? app = JsonSerializer.Deserialize(File.ReadAllText(file), ProtocolJson.Default.RunningApp);
                if (app is not null && Alive(app))
                    running.Add(app);
                else
                    File.Delete(file);
            }
            catch (Exception exception)
                when (exception is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Being written, or gone meanwhile.
            }
        }
        return running;
    }

    /// <summary>Whether the entry's process runs: not another one that got its id after it ended.</summary>
    private static bool Alive(RunningApp app)
    {
        if (!ProcessState.IsRunning(app.ProcessId))
            return false;
        // The start time is read as the system gives it: a second apart is the same process.
        return app.ProcessStart is not { } written
            || ProcessState.StartOf(app.ProcessId) is not { } actual
            || (actual - written).Duration() < TimeSpan.FromSeconds(2);
    }
}
