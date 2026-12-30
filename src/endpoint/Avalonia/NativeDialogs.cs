using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Unison.Endpoint.Avalonia;

/// <summary>The system's Open, Save and folder dialogs of this process, on Windows; none elsewhere.</summary>
internal static class NativeDialogs
{
    private const uint WmClose = 0x0010;
    private const uint WmSetText = 0x000C;
    private const uint BmClick = 0x00F5;
    private static readonly uint OwnProcess = (uint)Environment.ProcessId;

    /// <summary>The system's dialogs open now, top of the z-order first.</summary>
    public static List<IntPtr> Open()
    {
        List<IntPtr> dialogs = [];
        if (!OperatingSystem.IsWindows())
            return dialogs;
        EnumWindows(
            (handle, _) =>
            {
                GetWindowThreadProcessId(handle, out uint process);
                if (process == OwnProcess && IsWindowVisible(handle) && ClassOf(handle) == "#32770")
                    dialogs.Add(handle);
                return true;
            },
            IntPtr.Zero
        );
        return dialogs;
    }

    public static string Title(IntPtr dialog)
    {
        StringBuilder text = new(Math.Max(GetWindowTextLength(dialog) + 1, 16));
        GetWindowText(dialog, text, text.Capacity);
        return text.ToString();
    }

    /// <summary>The visible buttons of a dialog, with their texts and standard roles.</summary>
    public static List<(IntPtr Handle, string Text, string? Role)> Buttons(IntPtr dialog)
    {
        List<(IntPtr, string, string?)> buttons = [];
        foreach (IntPtr child in Children(dialog))
        {
            if (ClassOf(child) == "Button" && IsWindowVisible(child) && Title(child) is { Length: > 0 } text)
                buttons.Add((child, text.Replace("&", ""), RoleOf(child)));
        }
        return buttons;
    }

    /// <summary>
    /// The standard role of a dialog button by its id, in English whatever the language of Windows: OK, Cancel, Abort,
    /// Retry, Ignore, Yes, No, Close, Help, Try Again or Continue; null for other buttons.
    /// </summary>
    public static string? RoleOf(IntPtr button) =>
        GetDlgCtrlID(button) switch
        {
            1 => "OK",
            2 => "Cancel",
            3 => "Abort",
            4 => "Retry",
            5 => "Ignore",
            6 => "Yes",
            7 => "No",
            8 => "Close",
            9 => "Help",
            10 => "Try Again",
            11 => "Continue",
            _ => null,
        };

    public static void Click(IntPtr button) => PostMessage(button, BmClick, IntPtr.Zero, IntPtr.Zero);

    public static void Close(IntPtr dialog) => PostMessage(dialog, WmClose, IntPtr.Zero, IntPtr.Zero);

    /// <summary>Whether a dialog has a file name box, as Open, Save and folder dialogs do.</summary>
    public static bool IsFileDialog(IntPtr dialog) => FileNameBox(dialog) is not null;

    /// <summary>Writes the path into the dialog's file name box and confirms with its default button.</summary>
    public static void Choose(IntPtr dialog, string path)
    {
        if (FileNameBox(dialog) is not { } box)
            throw AutomationException.NotSupported($"\"{Title(dialog)}\" has no file name box.");
        SendMessage(box, WmSetText, IntPtr.Zero, path);
        IntPtr ok = GetDlgItem(dialog, 1);
        if (ok != IntPtr.Zero)
            Click(ok);
        else
            PostMessage(box, 0x0100, 0x0D, IntPtr.Zero);
    }

    private static IntPtr? FileNameBox(IntPtr dialog)
    {
        List<IntPtr> children = Children(dialog);
        foreach (IntPtr child in children)
        {
            if (GetDlgCtrlID(child) != 1148 || !IsWindowVisible(child))
                continue;
            if (ClassOf(child) == "Edit")
                return child;
            foreach (IntPtr inner in Children(child))
            {
                if (ClassOf(inner) == "Edit")
                    return inner;
            }
        }
        foreach (IntPtr child in children)
        {
            if (GetDlgCtrlID(child) == 1152 && ClassOf(child) == "Edit" && IsWindowVisible(child))
                return child;
        }
        return null;
    }

    private static List<IntPtr> Children(IntPtr parent)
    {
        List<IntPtr> children = [];
        EnumChildWindows(
            parent,
            (child, _) =>
            {
                children.Add(child);
                return true;
            },
            IntPtr.Zero
        );
        return children;
    }

    private static string ClassOf(IntPtr handle)
    {
        StringBuilder name = new(256);
        GetClassName(handle, name, name.Capacity);
        return name.ToString();
    }

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint process);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr handle, StringBuilder name, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr handle, StringBuilder text, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, string text);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr dialog, int id);

    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr window);
}
