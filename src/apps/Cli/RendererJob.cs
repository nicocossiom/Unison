using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Unison.Cli;

// Each worker has its own job. The CLI owns the only job handle, so closing
// the CLI also tears down private designer desktops and their child processes.
internal static class RendererJob
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        internal long ProcessTime,
            JobTime;
        internal uint Flags;
        internal nuint MinWorkingSet,
            MaxWorkingSet;
        internal uint ActiveProcesses;
        internal nuint Affinity;
        internal uint Priority,
            Scheduling;
        internal ulong ReadOps,
            WriteOps,
            OtherOps,
            ReadBytes,
            WriteBytes,
            OtherBytes;
        internal nuint ProcessMemory,
            JobMemory,
            PeakProcessMemory,
            PeakJobMemory;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    internal static SafeFileHandle Attach(Process worker)
    {
        var job = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
        const uint killOnClose = 0x2000;
        var limits = new ExtendedLimits { Flags = killOnClose };
        if (
            !job.IsInvalid
            && SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>())
            && AssignProcessToJobObject(job, worker.Handle)
        )
            return job;
        var error = new Win32Exception();
        job.Dispose();
        if (!worker.HasExited)
            worker.Kill(entireProcessTree: true);
        throw new InvalidOperationException("Cannot isolate WinForms worker: " + error.Message, error);
    }
}
