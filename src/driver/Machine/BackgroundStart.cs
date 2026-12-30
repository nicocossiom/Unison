using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Unison.Machine;

/// <summary>
/// Starts a program on Windows without activating it: <c>CreateProcess</c> with the show-window choice
/// <c>SW_SHOWNOACTIVATE</c>, which Windows applies to the program's first window, and without a console of its own. Its
/// console output, when read, goes through one pipe that only it inherits.
/// </summary>
internal static class BackgroundStart
{
    private const int UseShowWindow = 0x00000001;
    private const int UseStdHandles = 0x00000100;
    private const short ShowNoActivate = 4;
    private const short ShowMinimizedNoActivate = 7;
    private const int CreateNoWindow = 0x08000000;
    private const int CreateUnicodeEnvironment = 0x00000400;
    private const int ExtendedStartupInfoPresent = 0x00080000;
    private static readonly IntPtr HandleList = (IntPtr)0x00020002;

    public static Process Launch(
        string executable,
        string arguments,
        string folder,
        IReadOnlyDictionary<string, string>? environment,
        Action<string?>? output,
        bool minimized,
        string? desktop
    )
    {
        StringBuilder line = new("\"" + executable + "\"" + (arguments.Length > 0 ? " " + arguments : ""));
        StartupInfoEx info = new();
        info.StartupInfo.Size = Marshal.SizeOf<StartupInfoEx>();
        info.StartupInfo.Flags = desktop is null ? UseShowWindow : 0;
        info.StartupInfo.ShowWindow = minimized ? ShowMinimizedNoActivate : ShowNoActivate;
        int flags = CreateNoWindow;
        IntPtr block = environment is { Count: > 0 } ? EnvironmentBlock(environment) : IntPtr.Zero;
        if (block != IntPtr.Zero)
            flags |= CreateUnicodeEnvironment;
        AnonymousPipeServerStream? pipe = null;
        IntPtr attributes = IntPtr.Zero;
        IntPtr listed = IntPtr.Zero;
        ProcessInformation started;
        try
        {
            if (output is not null)
            {
                pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                IntPtr write = pipe.ClientSafePipeHandle.DangerousGetHandle();
                info.StartupInfo.Flags |= UseStdHandles;
                info.StartupInfo.StdOutput = write;
                info.StartupInfo.StdError = write;
                // Only the pipe is inherited, so that no other handle of this process stays open in the program.
                IntPtr size = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                attributes = Marshal.AllocHGlobal(size);
                if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                    throw new Win32Exception();
                listed = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(listed, write);
                if (!UpdateProcThreadAttribute(attributes, 0, HandleList, listed, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception();
                info.AttributeList = attributes;
                flags |= ExtendedStartupInfoPresent;
            }
            if (desktop is not null)
                info.StartupInfo.Desktop = Marshal.StringToHGlobalUni(desktop);
            if (!CreateProcess(executable, line, IntPtr.Zero, IntPtr.Zero, output is not null, flags, block, folder, ref info, out started))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"{Path.GetFileName(executable)} did not start.");
        }
        catch
        {
            pipe?.Dispose();
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(info.StartupInfo.Desktop);
            if (attributes != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
            if (listed != IntPtr.Zero)
                Marshal.FreeHGlobal(listed);
            if (block != IntPtr.Zero)
                Marshal.FreeHGlobal(block);
        }
        try
        {
            if (pipe is not null && output is not null)
            {
                pipe.DisposeLocalCopyOfClientHandle();
                _ = Task.Run(() => Read(pipe, output));
            }
            Process process;
            try
            {
                // Its handle is opened while the one CreateProcess gave is still held: the process is there to open.
                process = Process.GetProcessById(started.ProcessId);
                _ = process.Handle;
            }
            catch (ArgumentException)
            {
                GetExitCodeProcess(started.Process, out int code);
                throw new InvalidOperationException($"{Path.GetFileName(executable)} ended as it started (exit code {code}).");
            }
            return process;
        }
        finally
        {
            CloseHandle(started.Thread);
            CloseHandle(started.Process);
        }
    }

    private static void Read(AnonymousPipeServerStream pipe, Action<string?> output)
    {
        using (pipe)
        using (StreamReader reader = new(pipe, Encoding.Default))
        {
            try
            {
                while (reader.ReadLine() is { } text)
                    output(text);
            }
            catch (IOException)
            {
                // The pipe broke: the program ended.
            }
        }
        output(null);
    }

    /// <summary>This process's environment with the variables given, sorted as Windows wants it, in memory to free.</summary>
    private static IntPtr EnvironmentBlock(IReadOnlyDictionary<string, string> given)
    {
        SortedDictionary<string, string> all = new(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            all[(string)variable.Key] = (string?)variable.Value ?? "";
        foreach (KeyValuePair<string, string> variable in given)
            all[variable.Key] = variable.Value;
        StringBuilder block = new();
        foreach (KeyValuePair<string, string> variable in all.Where(each => each.Key.Length > 0))
            block.Append(variable.Key).Append('=').Append(variable.Value).Append('\0');
        block.Append('\0');
        return Marshal.StringToHGlobalUni(block.ToString());
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int CountCharsX;
        public int CountCharsY;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateProcessW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(
        string application,
        StringBuilder commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        int flags,
        IntPtr environment,
        string currentDirectory,
        ref StartupInfoEx startupInfo,
        out ProcessInformation information
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr list,
        int flags,
        IntPtr attribute,
        IntPtr value,
        IntPtr size,
        IntPtr previous,
        IntPtr returnSize
    );

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr process, out int code);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
